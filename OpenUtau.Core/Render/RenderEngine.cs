using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using K4os.Hash.xxHash;
using OpenUtau.Classic;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Execution;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtau.Core.WorkGraph;
using Serilog;

namespace OpenUtau.Core.Render {
    public class Progress {
        readonly int total;
        int completed = 0;

        // Coalesced dispatch: at most one UI post is in flight; pings that
        // arrive while it is running only update the pending values.
        bool dispatchInFlight = false;
        readonly object dispatchLock = new object();
        double pendingProgress;
        string pendingInfo = string.Empty;

        internal bool DispatchInFlight {
            get {
                lock (dispatchLock) {
                    return dispatchInFlight;
                }
            }
        }

        public Progress(int total) {
            this.total = total;
        }

        public void Complete(int n, string info) {
            Interlocked.Add(ref completed, n);
            Notify(completed * 100.0 / total, info);
        }

        public void Clear() {
            Notify(0, string.Empty);
        }

        private void Notify(double progress, string info) {
            lock (dispatchLock) {
                pendingProgress = progress;
                pendingInfo = info;
                if (!dispatchInFlight) {
                    StartPending();
                }
            }
        }

        // Under lock.
        private void StartPending() {
            dispatchInFlight = true;
            if (DocManager.Inst.HasUiHost) {
                if (!AppSession.Current.Lanes.Ui.TryPost(Dispatch)) {
                    dispatchInFlight = false;
                }
            } else {
                _ = Task.Run(Dispatch);
            }
        }

        private void Dispatch() {
            double progress;
            string info;
            lock (dispatchLock) {
                progress = pendingProgress;
                info = pendingInfo;
            }
            try {
                DocManager.Inst.ExecuteCmd(new ProgressBarNotification(progress, info));
            } finally {
                lock (dispatchLock) {
                    // A newer update piled up while dispatching: this task's work is
                    // done, hand the slot to a follow-up. The restart decision lives
                    // here — inside the task — so no update can be lost in the
                    // window between task completion and the next notify.
                    if (progress != pendingProgress || info != pendingInfo) {
                        StartPending();
                    } else {
                        dispatchInFlight = false;
                    }
                }
            }
        }
    }

    class RenderPartRequest {
        public Guid partId;
        public int partPosition;
        public int trackNo;
        public RenderPhrase[] phrases;
        // Parallel to phrases: the phrase placement in the 44.1 kHz transport domain.
        public double[] phraseOffsetMs;
        public double[] phraseEstimatedLengthMs;
        // Phrases finished in the current render pass. The request is freshly created
        // per pass, so plain per-pass state is safe.
        public int completedPhrases = 0;
    }

    class RenderEngine {
        readonly ProjectDoc doc;
        readonly int startTick;
        readonly int endTick;
        readonly int trackNo;
        readonly Guid? focusPartId;
        readonly int focusTick;

        private static string GetMorphCachePath(string morphKey) {
            ulong hash = XXH64.DigestOf(Encoding.UTF8.GetBytes(morphKey));
            return Path.Combine(PathManager.Inst.CachePath, $"morph-{hash:x16}.bin");
        }

        private static float[] TryLoadMorphCache(string morphKey) {
            string cachePath = GetMorphCachePath(morphKey);
            if (!File.Exists(cachePath)) {
                return null;
            }
            try {
                byte[] bytes = File.ReadAllBytes(cachePath);
                float[] samples = new float[bytes.Length / sizeof(float)];
                Buffer.BlockCopy(bytes, 0, samples, 0, bytes.Length);
                return samples;
            } catch (Exception e) {
                Log.Warning(e, $"Failed to load morph cache: {cachePath}");
                return null;
            }
        }

        private static void SaveMorphCache(string morphKey, float[] blended) {
            if (blended == null || blended.Length == 0) return;
            string cachePath = GetMorphCachePath(morphKey);
            try {
                byte[] bytes = new byte[blended.Length * sizeof(float)];
                Buffer.BlockCopy(blended, 0, bytes, 0, bytes.Length);
                File.WriteAllBytes(cachePath, bytes);
            } catch (Exception e) {
                Log.Warning(e, $"Failed to save morph cache: {cachePath}");
            }
        }

        [ThreadStatic]
        private static int currentCpuBatchConcurrency;
        internal static int CurrentCpuBatchConcurrency => Math.Max(1, currentCpuBatchConcurrency);

        internal static BatchConcurrencyScope EnterCpuBatchConcurrency(int concurrency) {
            int previous = currentCpuBatchConcurrency;
            currentCpuBatchConcurrency = Math.Max(1, concurrency);
            return new BatchConcurrencyScope(previous);
        }

        internal readonly struct BatchConcurrencyScope : IDisposable {
            private readonly int previous;
            public BatchConcurrencyScope(int previous) => this.previous = previous;
            public void Dispose() => currentCpuBatchConcurrency = previous;
        }

        public RenderEngine(
            ProjectDoc doc,
            int startTick = 0,
            int endTick = -1,
            int trackNo = -1,
            Guid? focusPartId = null,
            int focusTick = -1) {
            this.doc = doc ?? throw new ArgumentNullException(nameof(doc));
            this.startTick = startTick;
            this.endTick = endTick;
            this.trackNo = trackNo;
            this.focusPartId = focusPartId;
            this.focusTick = focusTick;
        }

        /// <summary>
        /// For playback or export. The track tree is built over <paramref name="planner"/>'s
        /// per-track slot sources and the render pass publishes each finished phrase into
        /// the planner. Export passes its own throwaway planner so a long export does not
        /// clobber the live playback session.
        /// </summary>
        public async Task<(WaveMix Mix, List<Fader> Faders)> RenderMixdownAsync(
                CancellationTokenSource cancellation, bool wait, bool applyMixFx, MixPlanner planner) {
            double startMs = TickPosToMsPos(startTick);
            double endMs = endTick == -1 ? double.PositiveInfinity : TickPosToMsPos(endTick);
            var faders = new List<Fader>();
            // Each track is wrapped with its own UMixFx (no global FX bus).
            // Tracks with MixFx == null or Enabled = false pass through unchanged
            // (zero-overhead bypass).  All tracks sum into a single mix.
            var trackOutputs = new List<ISignalSource>();
            var requests = PrepareRequests()
                .Where(request => request.phrases.Length > 0
                    && request.phraseOffsetMs.Zip(request.phraseEstimatedLengthMs, (o, l) => o + l).Max() > startMs
                    && (double.IsPositiveInfinity(endMs) || request.phraseOffsetMs.Min() < endMs))
                .ToArray();
            // Session: specs for every voice phrase plus every loaded wave part.
            var specs = new List<MixPlanner.SlotSpec>();
            foreach (var request in requests) {
                for (int i = 0; i < request.phrases.Length; ++i) {
                    specs.Add(new MixPlanner.SlotSpec(
                        request.partId, request.trackNo, request.phrases[i].hash,
                        request.phraseOffsetMs[i], request.phraseEstimatedLengthMs[i], 1));
                }
            }
            var workGraph = AppSession.Current.WorkGraph;
            Dictionary<Guid, (int trackNo, double offsetMs, double estimatedLengthMs, int channels, float[] pcm)>? waveTrims = null;
            foreach (var part in doc.Parts) {
                if (part is not WavePartDoc wavePart) {
                    continue;
                }
                if (trackNo != -1 && wavePart.TrackNo != trackNo) {
                    continue;
                }
                if (!workGraph.TryGetWaveData(wavePart.Id, out var waveData) || waveData.Missing || waveData.Samples.IsEmpty) {
                    continue;
                }
                var trim = BuildTrimmedWaveSamples(wavePart, waveData, doc.TimeAxis);
                waveTrims ??= new Dictionary<Guid, (int, double, double, int, float[])>();
                waveTrims[wavePart.Id] = (wavePart.TrackNo, trim.offsetMs, trim.estimatedLengthMs, trim.channels, trim.pcm);
                specs.Add(new MixPlanner.SlotSpec(wavePart.Id, wavePart.TrackNo, 0, trim.offsetMs, trim.estimatedLengthMs, trim.channels));
            }
            planner.BeginSession(specs);
            for (int i = 0; i < doc.Tracks.Length; ++i) {
                if (trackNo != -1 && trackNo != i) {
                    continue;
                }
                var track = doc.Tracks[i];
                // Publish this track's wave parts on the setup thread, before
                // playback can read the slots.
                if (waveTrims != null) {
                    foreach (var kv in waveTrims) {
                        if (kv.Value.trackNo != i) {
                            continue;
                        }
                        var trim = kv.Value;
                        planner.RegisterWavePcm(kv.Key, trim.offsetMs, trim.estimatedLengthMs, trim.channels, trim.pcm);
                    }
                }
                var fader = new Fader(planner.GetTrackSource(i));
                fader.Scale = PlaybackManager.DecibelToVolume(track.Muted ? -24 : track.Volume);
                fader.Pan = (float)track.Pan;
                fader.SetScaleToTarget();
                faders.Add(fader);

                // Playback follows the track's MixFx live so Track Polish
                // edits are heard while playing; export uses a fixed snapshot.
                ISignalSource trackOut = !applyMixFx ? fader
                    : wait ? MixFxSource.WrapWith(fader, track.MixFx)
                    : MixFxSource.WrapLive(fader, track.Id);
                trackOutputs.Add(trackOut);
            }
            var task = RenderRequestsAsync(requests, cancellation, playing: !wait, planner);
            if (wait) {
                await task.ConfigureAwait(false);
            } else {
                _ = HandleRenderFaultAsync(task, cancellation.Token);
            }
            // Build the final mix.  All tracks (FX-wrapped or dry) sum into
            // a single WaveMix.  Bypass-as-pointer-identity in WrapWith keeps
            // disabled tracks zero-cost on export.
            var resultMix = new WaveMix(trackOutputs);
            return (resultMix, faders);
        }

        private static async Task HandleRenderFaultAsync(Task renderTask, CancellationToken passCt) {
            try {
                await renderTask.ConfigureAwait(false);
            } catch (OperationCanceledException) when (passCt.IsCancellationRequested) {
                // Normal cancellation when superseded or stopped.
            } catch (Exception ex) {
                Log.Error(ex, "Failed to render.");
                await AppSession.Current.Lanes.Ui.RunAsync(() => {
                    PlaybackManager.Inst.StopPlayback();
                    var flatEx = ex is AggregateException ae ? ae.Flatten() : null;
                    var innerEx = flatEx != null ? flatEx.InnerExceptions.ToList() : new List<Exception> { ex };
                    if (innerEx.Count == 1 && innerEx[0] is MessageCustomizableException mce) {
                        DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(mce));
                    } else if (innerEx.Any(e => e is DllNotFoundException)) {
                        DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(
                            new MessageCustomizableException("Failed to render.", "<translate:errors.failed.render>: <translate:errors.install.cpp>", flatEx ?? ex)));
                    } else if (innerEx.Any(e => e is ResamplerFailedException)) {
                        DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(
                            new MessageCustomizableException("Failed to render.", "<translate:errors.resampler.failed.message>", flatEx ?? ex)));
                    } else {
                        DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(
                            new MessageCustomizableException("Failed to render.", "<translate:errors.failed.render>", flatEx ?? ex)));
                    }
                }).ConfigureAwait(false);
            }
        }

        // for export
        public async Task<List<SlotMixSource>> RenderTracksAsync(CancellationTokenSource cancellation, MixPlanner planner) {
            var trackMixes = new List<SlotMixSource>();
            var requests = PrepareRequests();
            if (requests.Length == 0) {
                return trackMixes;
            }
            var specs = new List<MixPlanner.SlotSpec>();
            foreach (var request in requests) {
                for (int i = 0; i < request.phrases.Length; ++i) {
                    specs.Add(new MixPlanner.SlotSpec(
                        request.partId, request.trackNo, request.phrases[i].hash,
                        request.phraseOffsetMs[i], request.phraseEstimatedLengthMs[i], 1));
                }
            }
            planner.BeginSession(specs);
            int maxTrackNo = requests.Max(req => req.trackNo);
            for (int t = 0; t <= maxTrackNo; t++) {
                var trackRequests = requests.Where(req => req.trackNo == t).ToArray();
                if (trackRequests.Length == 0) {
                    trackMixes.Add(null);
                } else {
                    await RenderRequestsAsync(trackRequests, cancellation, false, planner).ConfigureAwait(false);
                    trackMixes.Add(planner.GetTrackSource(trackRequests[0].trackNo));
                }
            }
            return trackMixes;
        }

        // for pre render
        public void PreRenderProject(ref CancellationTokenSource cancellation, MixPlanner planner) {
            var newCancellation = WorkLanes.SwapCancellation(ref cancellation);
            _ = PreRenderProjectAsync(newCancellation, planner);
        }

        private async Task PreRenderProjectAsync(CancellationTokenSource newCancellation, MixPlanner planner) {
            var ct = newCancellation.Token;
            try {
                await Task.Delay(200, ct).ConfigureAwait(false);
                var requests = PrepareRequests();
                await RenderRequestsAsync(requests, newCancellation, false, planner).ConfigureAwait(false);
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                // Superseded by a newer pre-render pass.
            } catch (Exception e) {
                if (!ct.IsCancellationRequested) {
                    Log.Error(e, "Failed to pre-render.");
                    // During playback this pass is what feeds the session, so a
                    // failure ends playback just like a failed playback pass.
                    if (PlaybackManager.Inst.PlayingMaster) {
                        PlaybackManager.Inst.StopPlayback();
                    }
                    DocManager.Inst.Post(new ToastNotification("Pianoroll", "Failed to pre-render.", "errors.failed.prerender", e));
                }
            }
        }

        private double TickPosToMsPos(double tick) => doc.TimeAxis.TickPosToMsPos(tick);

        private static (double offsetMs, double estimatedLengthMs, int channels, float[] pcm) BuildTrimmedWaveSamples(
                WavePartDoc part, WavePartData waveData, TimeAxisDoc timeAxis) {
            double offsetMs = timeAxis.TickPosToMsPos(part.Position);
            double estimatedLengthMs = timeAxis.TickPosToMsPos(part.End) - offsetMs;
            int channels = waveData.Channels;
            int sampleRate = waveData.SampleRate;
            var samples = waveData.Samples.Span;
            double skipMs = timeAxis.MsBetweenTickPos(part.Position - part.Skip, part.Position);
            double trimMs = timeAxis.MsBetweenTickPos(part.End, part.End + part.Trim);
            int skipCount = Math.Max(0, (int)(skipMs * sampleRate / 1000) * channels);
            int trimCount = Math.Max(0, (int)(trimMs * sampleRate / 1000) * channels);
            int remainingCount = samples.Length - skipCount - trimCount;
            if (remainingCount <= 0 || channels <= 0) {
                return (offsetMs, estimatedLengthMs, channels, Array.Empty<float>());
            }
            float[] trimmedSamples = new float[remainingCount];
            samples.Slice(skipCount, remainingCount).CopyTo(trimmedSamples);

            int fadeinFrames = (int)(timeAxis.MsBetweenTickPos(part.Position, part.Position + part.FadeIn) * sampleRate / 1000);
            for (int i = 0; i < fadeinFrames && i * channels < remainingCount; i++) {
                float gain = (float)i / fadeinFrames;
                for (int j = 0; j < channels; j++) {
                    trimmedSamples[i * channels + j] *= gain;
                }
            }
            int fadeoutFrames = (int)(timeAxis.MsBetweenTickPos(part.End - part.FadeOut, part.End) * sampleRate / 1000);
            for (int i = 0; i < fadeoutFrames && i * channels < remainingCount; i++) {
                float gain = (float)i / fadeoutFrames;
                for (int j = 0; j < channels; j++) {
                    int targetIdx = remainingCount - 1 - (i * channels + (channels - 1 - j));
                    if (targetIdx >= 0) {
                        trimmedSamples[targetIdx] *= gain;
                    }
                }
            }
            return (offsetMs, estimatedLengthMs, channels, trimmedSamples);
        }

        private RenderPartRequest[] PrepareRequests() {
            var workGraph = AppSession.Current.WorkGraph;
            var selected = new List<(Guid partId, int partPosition, int trackNo)>();
            foreach (var p in doc.Parts) {
                if (p is not VoicePartDoc vpDoc) {
                    continue;
                }
                if (trackNo != -1 && vpDoc.TrackNo != trackNo) {
                    continue;
                }
                if (Preferences.Default.SkipRenderingMutedTracks &&
                    doc.GetTrackByNo(vpDoc.TrackNo)?.Muted == true) {
                    continue;
                }
                selected.Add((vpDoc.Id, vpDoc.Position, vpDoc.TrackNo));
            }
            var parts = selected.ToArray();
            // Wait for each part's latest phrase build so the pass renders the newest phrases.
            foreach (var (partId, _, _) in parts) {
                workGraph.WaitPhraseBuild(partId, TimeSpan.FromSeconds(10));
            }
            var requests = new List<RenderPartRequest>(parts.Length);
            foreach (var (partId, partPosition, partTrackNo) in parts) {
                var phrases = workGraph.TryGetRenderPhrases(partId, out var graphPhrases)
                    ? graphPhrases.ToArray()
                    : Array.Empty<RenderPhrase>();
                requests.Add(new RenderPartRequest() {
                    partId = partId,
                    partPosition = partPosition,
                    trackNo = partTrackNo,
                    phrases = phrases,
                });
            }
            foreach (var request in requests) {
                if (endTick != -1) {
                    request.phrases = request.phrases
                        .Where(phrase => phrase.end > startTick && (endTick == -1 || phrase.position < endTick))
                        .ToArray();
                }
                request.phraseOffsetMs = new double[request.phrases.Length];
                request.phraseEstimatedLengthMs = new double[request.phrases.Length];
                for (var i = 0; i < request.phrases.Length; i++) {
                    var layout = request.phrases[i].renderer.Layout(request.phrases[i]);
                    request.phraseOffsetMs[i] = layout.positionMs - layout.leadingMs;
                    request.phraseEstimatedLengthMs[i] = layout.estimatedLengthMs;
                }
            }
            return requests.ToArray();
        }

        private async Task RenderRequestsAsync(
            RenderPartRequest[] requests,
            CancellationTokenSource cancellation,
            bool playing,
            MixPlanner planner) {
            if (requests.Length == 0 || cancellation.IsCancellationRequested) {
                return;
            }
            var tuples = new List<(RenderPhrase phrase, double offsetMs, double estimatedLengthMs, RenderPartRequest request)>();
            foreach (var req in requests) {
                // Account for first load, which has no RenderPhrases.
                if (req.phrases.Length > 0) {
                    DocManager.Inst.Post(new RebuildPhraseBlocksNotification(req.partId));
                }
                for (int i = 0; i < req.phrases.Length; ++i) {
                    tuples.Add((req.phrases[i], req.phraseOffsetMs[i], req.phraseEstimatedLengthMs[i], req));
                }
            }
            var tupleArray = tuples.ToArray();
            if (tupleArray.Length == 0) {
                return;
            }
            if (playing) {
                tupleArray = OrderForPlayback(tupleArray);
            } else if (focusPartId != null || focusTick >= 0) {
                tupleArray = OrderForPreRender(tupleArray);
            }
            var progress = new Progress(tupleArray.Sum(t => t.phrase.phones.Length));
            // Only full-project passes (pre-render / export) maintain the real-curve coverage
            // invariant. Partial playback passes must not trim curves outside their tick window.
            bool maintainCoverage = startTick == 0 && endTick == -1;
            var coverageRanges = maintainCoverage
                ? new Dictionary<Guid, List<(int start, int end)>>()
                : null;
            var lanes = AppSession.Current.Lanes;
            var ct = cancellation.Token;
            var cpuTuples = new List<(RenderPhrase phrase, double offsetMs, double estimatedLengthMs, RenderPartRequest request)>();
            var inferenceTuples = new List<(RenderPhrase phrase, double offsetMs, double estimatedLengthMs, RenderPartRequest request)>();
            for (int i = 0; i < tupleArray.Length; i++) {
                var lane = ((IWorkUnit<RenderPhraseWorkInput, RenderResult>)tupleArray[i].phrase.renderer).Lane;
                if (lane == WorkLaneId.Inference) {
                    inferenceTuples.Add(tupleArray[i]);
                } else {
                    cpuTuples.Add(tupleArray[i]);
                }
            }

            using var passCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Exception? firstError = null;
            var workerTasks = new List<Task>();

            void RecordFailure(Exception ex) {
                if (Interlocked.CompareExchange(ref firstError, ex, null) == null) {
                    try {
                        passCts.Cancel();
                    } catch (ObjectDisposedException) { }
                }
            }

            void StartWorkers(
                    List<(RenderPhrase phrase, double offsetMs, double estimatedLengthMs, RenderPartRequest request)> batch,
                    int workerCount) {
                if (batch.Count == 0) {
                    return;
                }
                int nextIndex = -1;
                for (int w = 0; w < workerCount; w++) {
                    workerTasks.Add(RunWorkerAsync());
                }

                async Task RunWorkerAsync() {
                    while (!passCts.Token.IsCancellationRequested) {
                        int idx = Interlocked.Increment(ref nextIndex);
                        if (idx >= batch.Count) {
                            break;
                        }
                        try {
                            await RenderSinglePhraseAsync(
                                batch[idx], progress, passCts, passCts.Token, planner, coverageRanges, lanes, workerCount)
                                .ConfigureAwait(false);
                        } catch (OperationCanceledException) when (passCts.Token.IsCancellationRequested) {
                            break;
                        } catch (Exception ex) {
                            RecordFailure(ex);
                            break;
                        }
                    }
                }
            }

            StartWorkers(cpuTuples, Math.Min(cpuTuples.Count, Math.Max(1, lanes.CpuRender.MaxConcurrency)));
            StartWorkers(inferenceTuples, 1);

            await Task.WhenAll(workerTasks).ConfigureAwait(false);
            progress.Clear();
            // Immediate final refresh once the pass is done.
            DocManager.Inst.Post(new WaveformReadyNotification());
            if (firstError != null) {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstError).Throw();
            }
        }

        private async Task RenderSinglePhraseAsync(
                (RenderPhrase phrase, double offsetMs, double estimatedLengthMs, RenderPartRequest request) tuple,
                Progress progress,
                CancellationTokenSource cancellation,
                CancellationToken ct,
                MixPlanner planner,
                Dictionary<Guid, List<(int start, int end)>>? coverageRanges,
                WorkLanes lanes,
                int cpuBatchConcurrency = 1) {
            if (ct.IsCancellationRequested) {
                return;
            }
            var phrase = tuple.phrase;
            var request = tuple.request;
            RealCurveUpdate[]? publishedUpdates = null;
            var renderEvents = phrase.renderer.SupportsRealCurve
                ? new RenderPhraseEvents(realCurves => {
                    publishedUpdates = PublishRealCurveUpdates(request.partId, request.partPosition, phrase, realCurves);
                })
                : null;

            ValueTask<RenderResult> RenderPhraseAsync(RenderPhrase target, RenderPhraseEvents? events = null) {
                return lanes.RunAsync(
                    target.renderer,
                    new RenderPhraseWorkInput(target, progress, request.trackNo, cancellation, true, events, cpuBatchConcurrency),
                    ct);
            }

            var morphTracks = GetActiveMorphTracks(phrase, request.trackNo);
            if (morphTracks.Count == 0) {
                phrase.renderSalt = 0;
                RenderResult renderResult;
                try {
                    renderResult = await RenderPhraseAsync(phrase, renderEvents).ConfigureAwait(false);
                } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                    return;
                }
                if (ct.IsCancellationRequested) {
                    return;
                }
                planner.RegisterPcm(request.partId, phrase.hash, tuple.offsetMs, tuple.estimatedLengthMs, 1, renderResult.samples);
                AppSession.Current.WorkGraph.PublishPhrasePcm(phrase.hash, 44100, 1, renderResult.samples);
            } else {
                string morphKey = $"{phrase.hash:x16}|" +
                    string.Join(",", morphTracks.Select(t => $"{t.TargetColor}:{t.Flag}:{t.Abbr}"));

                float[] blended = TryLoadMorphCache(morphKey);
                if (blended == null) {
                    phrase.renderSalt = 0;
                    RenderResult resultA;
                    try {
                        resultA = await RenderPhraseAsync(phrase, renderEvents).ConfigureAwait(false);
                    } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                        return;
                    }
                    if (ct.IsCancellationRequested) {
                        return;
                    }
                    float[] samplesA = resultA.samples;
                    if (samplesA == null || samplesA.Length == 0) {
                        return;
                    }

                    var otoProp = typeof(RenderPhone).GetProperty("oto", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    var hashProp = typeof(RenderPhone).GetProperty("hash", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    var flagsField = typeof(RenderPhone).GetField("flags", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    var phraseHashProp = typeof(RenderPhrase).GetProperty("hash", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                    var originalOtos = phrase.phones.Select(p => p.oto).ToArray();
                    var originalHashes = phrase.phones.Select(p => p.hash).ToArray();
                    var originalFlags = phrase.phones.Select(p => p.flags).ToArray();
                    ulong originalPhraseHash = phrase.hash;

                    var singer = GetTrackSinger(request.trackNo);
                    var colorAudios = new List<float[]>();
                    var tempAuxCacheFiles = new List<string>();
                    int pitchStart = phrase.position - phrase.leading;

                    try {
                        for (int t = 0; t < morphTracks.Count; t++) {
                            var track = morphTracks[t];
                            ulong salt = (ulong)(t + 1) * 0x5858585858585858UL;
                            float[] samplesB;

                            try {
                                phrase.renderSalt = salt;

                                for (int i = 0; i < phrase.phones.Length; i++) {
                                    var phone = phrase.phones[i];

                                    int pStartTick = phrase.position + phone.position - phone.leading;
                                    int pEndTick = phrase.position + phone.position + phone.duration;
                                    int idxStart = Math.Max(0, (pStartTick - pitchStart) / 5);
                                    int idxEnd = Math.Min(track.RawCurve.Length - 1, (pEndTick - pitchStart) / 5);

                                    bool isPhoneActive = false;
                                    for (int k = idxStart; k <= idxEnd; k++) {
                                        if (track.WeightFunc(track.RawCurve[k]) > 0.001f) {
                                            isPhoneActive = true;
                                            break;
                                        }
                                    }

                                    if (!isPhoneActive) continue;

                                    if (!string.IsNullOrEmpty(track.TargetColor)) {
                                        if (TryHijackOto(singer, phone, track.TargetColor, out var secondaryOto)) {
                                            otoProp?.SetValue(phone, secondaryOto);
                                        }
                                    }

                                    if (!string.IsNullOrEmpty(track.Flag)) {
                                        var currentFlags = originalFlags[i]?.ToList() ?? new List<Tuple<string, int?, string>>();
                                        currentFlags.RemoveAll(f =>
                                            (!string.IsNullOrEmpty(track.Abbr) && f.Item3 == track.Abbr) ||
                                            (!string.IsNullOrEmpty(track.FlagBase) && (f.Item1 == track.FlagBase || f.Item1.StartsWith(track.FlagBase))));
                                        currentFlags.Add(Tuple.Create<string, int?, string>(track.Flag, null, track.Abbr));
                                        flagsField?.SetValue(phone, currentFlags.ToArray());
                                    }

                                    hashProp?.SetValue(phone, phone.hash ^ salt);
                                }
                                phraseHashProp?.SetValue(phrase, phrase.hash ^ salt);

                                ulong saltedHash = phrase.hash;
                                tempAuxCacheFiles.Add(Path.Join(PathManager.Inst.CachePath, $"wdl-v1-{saltedHash:x16}.wav"));
                                tempAuxCacheFiles.Add(Path.Join(PathManager.Inst.CachePath, $"wdl-v2-{saltedHash:x16}.wav"));
                                tempAuxCacheFiles.Add(Path.Join(PathManager.Inst.CachePath, $"cat-{saltedHash:x16}.wav"));

                                foreach (var phone in phrase.phones) {
                                    var item = new ResamplerItem(phrase, phone);
                                    tempAuxCacheFiles.Add(item.outputFile);
                                }

                                RenderResult resultB;
                                try {
                                    resultB = await RenderPhraseAsync(phrase).ConfigureAwait(false);
                                } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                                    return;
                                }
                                samplesB = resultB.samples;
                            } finally {
                                phrase.renderSalt = 0;
                                for (int i = 0; i < phrase.phones.Length; i++) {
                                    otoProp?.SetValue(phrase.phones[i], originalOtos[i]);
                                    hashProp?.SetValue(phrase.phones[i], originalHashes[i]);
                                    flagsField?.SetValue(phrase.phones[i], originalFlags[i]);
                                }
                                phraseHashProp?.SetValue(phrase, originalPhraseHash);
                            }

                            if (ct.IsCancellationRequested) return;

                            float[] alignedB = new float[samplesA.Length];
                            if (samplesB != null) {
                                int copyLen = Math.Min(samplesA.Length, samplesB.Length);
                                Array.Copy(samplesB, alignedB, copyLen);
                            } else {
                                Array.Copy(samplesA, alignedB, samplesA.Length);
                            }
                            colorAudios.Add(alignedB);
                        }

                        if (ct.IsCancellationRequested) return;

                        const int fftSize = 2048;
                        const int hopSize = 512;
                        int targetLength = samplesA.Length;
                        int frameCount = Math.Max(1, (targetLength - fftSize) / hopSize + 1);

                        var colorCurves = new List<float[]>();
                        for (int t = 0; t < morphTracks.Count; t++) {
                            colorCurves.Add(new float[frameCount]);
                        }

                        for (int f = 0; f < frameCount; f++) {
                            double timeMs = phrase.positionMs - phrase.leadingMs
                                + (double)(f * hopSize + fftSize / 2) / 44100.0 * 1000.0;
                            double tick = doc.TimeAxis.MsPosToTickPos(timeMs);
                            int curveIndex = (int)Math.Max(0, (tick - pitchStart) / 5.0);

                            float totalWeight = 0f;
                            for (int t = 0; t < morphTracks.Count; t++) {
                                var track = morphTracks[t];
                                float weight = 0f;
                                if (track.RawCurve.Length > 0 && curveIndex < track.RawCurve.Length) {
                                    weight = track.WeightFunc(track.RawCurve[curveIndex]);
                                }
                                colorCurves[t][f] = weight;
                                totalWeight += weight;
                            }

                            if (totalWeight > 100f) {
                                float scale = 100f / totalWeight;
                                for (int t = 0; t < morphTracks.Count; t++) {
                                    colorCurves[t][f] *= scale;
                                }
                            }
                        }

                        blended = CrossSynthDSP.MorphN(samplesA, colorAudios, colorCurves);

                        if (blended.Length != targetLength) {
                            Array.Resize(ref blended, targetLength);
                        }

                        SaveMorphCache(morphKey, blended);
                    } finally {
                        if (Preferences.Default.AutoDeleteMorphCache) {
                            Task.Run(() => {
                                foreach (var auxFile in tempAuxCacheFiles) {
                                    CleanUpIntermediateAudio(auxFile);
                                }
                            });
                        }
                    }
                }
                planner.RegisterPcm(request.partId, phrase.hash, tuple.offsetMs, tuple.estimatedLengthMs, 1, blended);
                AppSession.Current.WorkGraph.PublishPhrasePcm(phrase.hash, 44100, 1, blended);
            }
            // Progressive waveform: coalesced to a ~10 Hz repaint rate.
            WaveformRefresh.Request();
            if (publishedUpdates == null) {
                publishedUpdates = PublishRealCurveUpdates(request.partId, request.partPosition, phrase);
            }
            if (coverageRanges != null && publishedUpdates != null) {
                lock (coverageRanges) {
                    AccumulateCoverage(coverageRanges, request.partId, publishedUpdates);
                }
            }
            DocManager.Inst.Post(new PhraseRenderStateNotification(request.partId, phrase, true));
            if (Interlocked.Increment(ref request.completedPhrases) == request.phrases.Length) {
                planner.MarkPartComplete(request.partId, request.phrases.Select(p => p.hash));
                if (coverageRanges != null && phrase.renderer.SupportsRealCurve) {
                    List<(int start, int end)>? ranges = null;
                    lock (coverageRanges) {
                        if (coverageRanges.TryGetValue(request.partId, out var found) && found.Count > 0) {
                            ranges = new List<(int start, int end)>(found);
                        }
                    }
                    if (ranges != null) {
                        DocManager.Inst.Post(new RealCurveCoverageNotification(request.partId, ranges));
                    }
                }
                DocManager.Inst.Post(new PartRenderedNotification(request.partId));
            }
        }

        private RealCurveUpdate[]? PublishRealCurveUpdates(Guid partId, int partPosition, RenderPhrase phrase) {
            if (!phrase.renderer.SupportsRealCurve) {
                return null;
            }
            try {
                var updates = RealCurveUpdater.LoadPhraseUpdates(partPosition, phrase);
                if (updates.Length > 0) {
                    DocManager.Inst.Post(new RealCurvesUpdatedNotification(partId, updates));
                    return updates;
                }
            } catch (Exception e) {
                Log.Debug(e, "Failed to refresh rendered real curves.");
            }
            return null;
        }

        private RealCurveUpdate[]? PublishRealCurveUpdates(
            Guid partId,
            int partPosition,
            RenderPhrase phrase,
            IReadOnlyList<RenderRealCurveResult> realCurves) {
            if (realCurves.Count == 0) {
                return null;
            }
            try {
                var updates = RealCurveUpdater.BuildUpdates(partPosition, phrase.position, phrase.hash, realCurves);
                if (updates.Length > 0) {
                    DocManager.Inst.Post(new RealCurvesUpdatedNotification(partId, updates));
                    return updates;
                }
            } catch (Exception e) {
                Log.Debug(e, "Failed to publish rendered real curves.");
            }
            return null;
        }

        private static void AccumulateCoverage(
            Dictionary<Guid, List<(int start, int end)>> coverage,
            Guid partId,
            RealCurveUpdate[] updates) {
            if (!coverage.TryGetValue(partId, out var ranges)) {
                ranges = new List<(int start, int end)>();
                coverage[partId] = ranges;
            }
            foreach (var update in updates) {
                if (update.IsValid) {
                    ranges.Add((update.startTick, update.endTick));
                }
            }
        }

        private (RenderPhrase phrase, double offsetMs, double estimatedLengthMs, RenderPartRequest request)[] OrderForPlayback(
            (RenderPhrase phrase, double offsetMs, double estimatedLengthMs, RenderPartRequest request)[] tuples) {
            double playbackStartMs = TickPosToMsPos(startTick);
            return tuples
                .Select((tuple, index) => (tuple, index))
                .OrderBy(item => RenderPriority.PlaybackBucket(
                    item.tuple.offsetMs, item.tuple.offsetMs + item.tuple.estimatedLengthMs, playbackStartMs))
                .ThenBy(item => RenderPriority.PlaybackDistance(
                    item.tuple.offsetMs, item.tuple.offsetMs + item.tuple.estimatedLengthMs, playbackStartMs))
                .ThenBy(item => item.index)
                .Select(item => item.tuple)
                .ToArray();
        }

        private (RenderPhrase phrase, double offsetMs, double estimatedLengthMs, RenderPartRequest request)[] OrderForPreRender(
            (RenderPhrase phrase, double offsetMs, double estimatedLengthMs, RenderPartRequest request)[] tuples) {
            return tuples
                .Select((tuple, index) => (tuple, index))
                .OrderBy(item => PreRenderAttentionBucket(item.tuple))
                .ThenBy(item => PreRenderAttentionDistance(item.tuple.phrase))
                .ThenBy(item => item.index)
                .Select(item => item.tuple)
                .ToArray();
        }

        private int PreRenderAttentionBucket(
            (RenderPhrase phrase, double offsetMs, double estimatedLengthMs, RenderPartRequest request) tuple) {
            bool isPriorityPart = focusPartId.HasValue && tuple.request.partId == focusPartId.Value;
            bool overlapsPriority = focusTick >= 0 &&
                tuple.phrase.position <= focusTick &&
                tuple.phrase.end > focusTick;
            bool isAfterPriorityStart = focusTick < 0 || tuple.phrase.end > focusTick;
            return RenderPriority.PreRenderBucket(
                isPriorityPart,
                overlapsPriority,
                isAfterPriorityStart);
        }

        private int PreRenderAttentionDistance(RenderPhrase phrase) {
            return focusTick >= 0
                ? RenderPriority.PreRenderDistance(phrase.position, phrase.end, focusTick)
                : 0;
        }

        private USinger? GetTrackSinger(int trackNo) {
            if (trackNo < 0 || trackNo >= doc.Tracks.Length) {
                return null;
            }
            string singerId = doc.Tracks[trackNo].SingerId;
            return !string.IsNullOrEmpty(singerId) ? SingerManager.Inst.GetSinger(singerId) : null;
        }

        private List<ActiveMorphTrack> GetActiveMorphTracks(RenderPhrase phrase, int trackNo) {
            var list = new List<ActiveMorphTrack>();
            if (phrase.curves == null || trackNo < 0 || trackNo >= doc.Tracks.Length) return list;

            var singer = GetTrackSinger(trackNo);
            var uniqueColors = singer?.Subbanks?.Select(s => s.Color).Where(c => !string.IsNullOrEmpty(c)).Distinct().ToList() ?? new List<string>();

            foreach (var tuple in phrase.curves) {
                string abbr = tuple.Item1;
                float[] curveSamples = tuple.Item2;
                if (curveSamples == null || curveSamples.Length == 0) continue;

                doc.TryGetTrackExpression(trackNo, abbr, out var exp);
                string matchedColor = null;

                if (abbr.StartsWith("cl", StringComparison.OrdinalIgnoreCase) && int.TryParse(abbr.Substring(2), out int idx)) {
                    if (idx > 0 && idx <= uniqueColors.Count) {
                        matchedColor = uniqueColors[idx - 1];
                    }
                } else if (exp != null && exp.Type == UExpressionType.MorphingCurve && !string.IsNullOrEmpty(exp.Name)) {
                    matchedColor = uniqueColors.FirstOrDefault(c => exp.Name.IndexOf(c, StringComparison.OrdinalIgnoreCase) >= 0);
                }

                if (matchedColor != null) {
                    if (!curveSamples.Any(v => v > 0.001f)) continue;
                    list.Add(new ActiveMorphTrack {
                        Abbr = abbr,
                        TargetColor = matchedColor,
                        FlagBase = null,
                        Flag = "",
                        RawCurve = curveSamples,
                        WeightFunc = val => Math.Clamp(val, 0f, 100f)
                    });
                    continue;
                }

                if (exp != null && exp.Type == UExpressionType.MorphingCurve && (exp.IsFlag || !string.IsNullOrEmpty(exp.Flag))) {
                    string flagBase = string.IsNullOrEmpty(exp.Flag) ? exp.Abbr : exp.Flag;
                    float defVal = exp.DefaultValue;
                    float cMax = curveSamples.Max();
                    float cMin = curveSamples.Min();

                    if (cMax > defVal + 0.5f) {
                        int posFlagVal = (int)Math.Round(cMax);
                        string posFlag = $"{flagBase}{posFlagVal}";
                        float rangePos = cMax - defVal;

                        list.Add(new ActiveMorphTrack {
                            Abbr = abbr,
                            FlagBase = flagBase,
                            TargetColor = null,
                            Flag = posFlag,
                            RawCurve = curveSamples,
                            WeightFunc = val => val > defVal ? Math.Clamp((val - defVal) / rangePos * 100f, 0f, 100f) : 0f
                        });
                    }

                    if (cMin < defVal - 0.5f) {
                        int negFlagVal = (int)Math.Round(cMin);
                        string negFlag = $"{flagBase}{negFlagVal}";
                        float rangeNeg = defVal - cMin;

                        list.Add(new ActiveMorphTrack {
                            Abbr = abbr,
                            FlagBase = flagBase,
                            TargetColor = null,
                            Flag = negFlag,
                            RawCurve = curveSamples,
                            WeightFunc = val => val < defVal ? Math.Clamp((defVal - val) / rangeNeg * 100f, 0f, 100f) : 0f
                        });
                    }
                }
            }

            return list;
        }

        private static bool TryHijackOto(USinger singer, RenderPhone phone, string targetColor, out UOto targetOto) {
            targetOto = null;
            if (singer == null || singer.Subbanks == null || phone.oto == null) return false;

            string basePhoneme = phone.oto.Phonetic ?? phone.phoneme;

            if (singer.TryGetMappedOto(basePhoneme, phone.tone, targetColor, out targetOto)) {
                return true;
            }

            var targetSubbanks = singer.Subbanks
                .Where(b => string.Equals(b.Color, targetColor, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (targetSubbanks.Count == 0) return false;

            foreach (var sub in targetSubbanks) {
                string candidate = (sub.Prefix ?? "") + phone.phoneme + (sub.Suffix ?? "");
                if (singer.TryGetOto(candidate, out targetOto)) return true;
            }

            string rawAlias = phone.oto.Alias;
            var baseSub = singer.Subbanks.FirstOrDefault(b =>
                (!string.IsNullOrEmpty(b.Prefix) && rawAlias.StartsWith(b.Prefix)) ||
                (!string.IsNullOrEmpty(b.Suffix) && rawAlias.EndsWith(b.Suffix)));

            string root = rawAlias;
            if (baseSub != null) {
                if (!string.IsNullOrEmpty(baseSub.Prefix) && root.StartsWith(baseSub.Prefix)) root = root.Substring(baseSub.Prefix.Length);
                if (!string.IsNullOrEmpty(baseSub.Suffix) && root.EndsWith(baseSub.Suffix)) root = root.Substring(0, root.Length - baseSub.Suffix.Length);
            }

            foreach (var sub in targetSubbanks) {
                string candidate = (sub.Prefix ?? "") + root + (sub.Suffix ?? "");
                if (singer.TryGetOto(candidate, out targetOto)) return true;
            }

            return false;
        }

        private static void CleanUpIntermediateAudio(string wavPath) {
            if (string.IsNullOrEmpty(wavPath)) return;
            try {
                if (File.Exists(wavPath)) {
                    File.Delete(wavPath);
                }
            } catch { }
            CleanUpMetaFiles(wavPath);
        }

        private static void CleanUpMetaFiles(string filePath) {
            if (string.IsNullOrEmpty(filePath)) return;
            try {
                string ext = Path.GetExtension(filePath);
                string noExt = filePath.Substring(0, filePath.Length - ext.Length);
                string frqExt = ext.Replace('.', '_') + ".frq";

                string[] sidecarFiles = new string[] {
                    noExt + frqExt,
                    filePath + ".llsm",
                    filePath + ".uspec",
                    filePath + ".dio",
                    filePath + ".star",
                    filePath + ".platinum",
                    filePath + ".frc",
                    filePath + ".pmk",
                    filePath + ".vs4ufrq",
                    noExt + ".rudb",
                    noExt + ".sc.npz",
                    noExt + ".sc",
                    noExt + ".hifi.npz"
                };

                foreach (string p in sidecarFiles) {
                    try {
                        if (File.Exists(p)) {
                            File.Delete(p);
                        }
                    } catch { }
                }
            } catch { }
        }

        public static void ReleaseSourceTemp() {
            VoicebankFiles.Inst.ReleaseSourceTemp();
        }

        class ActiveMorphTrack {
            public string Abbr;
            public string FlagBase;
            public string TargetColor;
            public string Flag;
            public float[] RawCurve;
            public Func<float, float> WeightFunc;
        }
    }
}
