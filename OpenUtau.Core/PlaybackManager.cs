using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;
using System.Collections.Concurrent;

namespace OpenUtau.Core {
    /// <summary>Phoneme conventions for the exported HTK (.lab) label files.</summary>
    public enum LabFormat {
        /// <summary>Rests are sil / pau, breaths are br.</summary>
        NNSVS,
        /// <summary>Rests are SP, breaths are AP.</summary>
        DiffSinger,
    }

    public class SineGenerator : ISampleProvider {
        public WaveFormat WaveFormat => waveFormat;
        private WaveFormat waveFormat;

        private readonly double attackSampleCount;
        private readonly double releaseSampleCount;
        private int startSampleOffset;

        public double freq { get; set; }

        private int position;
        private int releasePosition = 0;
        private float gain = 1;

        public bool isActive { get; private set; } = true;
        public bool isPlaying { get; private set; } = true;

        public SineGenerator(double freq, float gain, int attackMs = 25, int releaseMs = 25) {
            waveFormat = WaveFormat.CreateIeeeFloatWaveFormat(44100, 2);
            this.freq = freq;
            this.gain = gain;
            position = 0;

            // Number of samples the attack & release fades take
            attackSampleCount = (attackMs / 1000.0f) * waveFormat.SampleRate;
            releaseSampleCount = (releaseMs / 1000.0f) * waveFormat.SampleRate;
        }

        public SineGenerator(double freq, float gain, int attackMs, int releaseMs, int startSampleOffset)
            : this(freq, gain, attackMs, releaseMs) {
            this.startSampleOffset = Math.Max(0, startSampleOffset);
        }

        public void SetGain(float gain) {
            this.gain = gain;
        }

        public int Read(float[] buffer, int offset, int count) {
            // Duplicate sample across two channels
            for (int i = 0; i < count / 2; i++) {
                float sample = i < startSampleOffset ? 0 : GetNextSample();
                buffer[offset + (i * 2)] += (float)sample * gain;
                buffer[offset + (i * 2) + 1] += (float)sample * gain;
            }
            startSampleOffset = Math.Max(0, startSampleOffset - count / 2);
            return count;
        }

        private float GetNextSample() {
            double delta = 2 * Math.PI * freq / waveFormat.SampleRate;
            double sample = Math.Sin(position * delta);

            // Calculate attack envelope
            sample *= Math.Clamp(position / attackSampleCount, 0, 1);

            // Calculate release envelope
            double releaseEnvelope = 1;
            if (!isActive) {
                releaseEnvelope = Math.Clamp(1.0f - ((position - releasePosition) / releaseSampleCount), 0, 1);
            }
            sample *= releaseEnvelope;

            if (releaseEnvelope < double.Epsilon) {
                // Stop sampling this generator if release is completed
                // Instance will be cleaned up later
                isPlaying = false;
            }

            position++;
            return (float)sample * gain;
        }

        public void Stop() {
            if (!isActive) return;

            isActive = false;
            releasePosition = position;
        }
    }

    public class ToneGenerator : ISignalSource {
        private Dictionary<double, SineGenerator> activeFrequencies = new Dictionary<double, SineGenerator>();
        private List<SineGenerator> inactiveFrequencies = new List<SineGenerator>();
        private float gain = 0.4f;

        private readonly object _lockObj = new object();

        public ToneGenerator() {}

        public ToneGenerator(float gain) {
            this.gain = gain;
        }

        public void SetGain(float gain) {
            this.gain = gain;
            lock (_lockObj) {
                foreach (var generator in activeFrequencies.Values) {
                    generator.SetGain(gain);
                }
                foreach (var generator in inactiveFrequencies) {
                    generator.SetGain(gain);
                }
            }
        }

        public bool IsReady(int position, int count) {
            return true;
        }

        public int Mix(int position, float[] buffer, int offset, int count) {
            lock (_lockObj) {
                foreach (var freqEntry in activeFrequencies) {
                    if (freqEntry.Value.isPlaying) {
                        freqEntry.Value.Read(buffer, offset, count);
                    }
                }
                foreach (var generator in inactiveFrequencies) {
                    if (generator.isPlaying) {
                        generator.Read(buffer, offset, count);
                    }
                }
            }

            return position + count;
        }
        public void StartTone(double freq) {
            lock (_lockObj) {
                if (activeFrequencies.ContainsKey(freq)) {
                    if (activeFrequencies[freq].isActive) {
                        // Don't cut off tone to replace with the same frequency
                        // Should never happen
                        return;
                    }
                }
                activeFrequencies[freq] = new SineGenerator(freq, gain);
            }
        }

        public void StartTone(double freq, int attackMs, int releaseMs, int startSampleOffset) {
            lock (_lockObj) {
                if (activeFrequencies.ContainsKey(freq)) {
                    if (activeFrequencies[freq].isActive) {
                        return;
                    }
                }
                activeFrequencies[freq] = new SineGenerator(freq, gain, attackMs, releaseMs, startSampleOffset);
            }
        }

        public void StartTones(int startSampleOffset, params (double freq, int attackMs, int releaseMs)[] tones) {
            foreach (var tone in tones) {
                StartTone(tone.freq, tone.attackMs, tone.releaseMs, startSampleOffset);
            }
        }

        public void EndTones(params double[] freqs) {
            foreach (var freq in freqs) {
                EndTone(freq);
            }
        }

        public void EndTone(double freq) {

            lock (_lockObj) {
                if (activeFrequencies.ContainsKey(freq)) {
                    activeFrequencies[freq].Stop();
                    // Move to inactive frequencies list
                    inactiveFrequencies.Add(activeFrequencies[freq]);
                    activeFrequencies.Remove(freq);
                }
            }
            CleanupTones();
        }

        public void EndAllTones() {
            lock (_lockObj) {
                foreach (var tone in activeFrequencies.Values) {
                    tone.Stop();
                    inactiveFrequencies.Add(tone);
                }
                activeFrequencies.Clear();
            }

            CleanupTones();
        }

        private void CleanupTones() {
            lock (_lockObj) {
                inactiveFrequencies.RemoveAll(gen => !gen.isPlaying);
            }
        }
    }

    class PlaybackMix : ISignalSource {
        private readonly ISignalSource masterSource;
        private readonly ISignalSource overlaySource;
        private volatile bool masterExhausted;

        // True once the master source stops producing audio, release tails included.
        // The overlay can always produce sound, so the mix itself never reports
        // end-of-stream and playback has to be stopped by play position instead.
        public bool MasterExhausted => masterExhausted;

        public PlaybackMix(ISignalSource masterSource, ISignalSource overlaySource) {
            this.masterSource = masterSource;
            this.overlaySource = overlaySource;
        }

        public bool IsReady(int position, int count) {
            return masterSource.IsReady(position, count) && overlaySource.IsReady(position, count);
        }

        public int Mix(int position, float[] buffer, int offset, int count) {
            int masterPos = masterSource.Mix(position, buffer, offset, count);
            int overlayPos = overlaySource.Mix(position, buffer, offset, count);
            masterExhausted = masterPos <= position;
            return Math.Max(masterPos, overlayPos);
        }
    }

    public class PlaybackManager : SingletonBase<PlaybackManager>, ICmdSubscriber {
        private PlaybackManager() {
            DocManager.Inst.AddSubscriber(this);
            try {
                Directory.CreateDirectory(PathManager.Inst.CachePath);
                RenderEngine.ReleaseSourceTemp();
            } catch (Exception e) {
                Log.Error(e, "Failed to release source temp.");
            }

            toneGenerator = new ToneGenerator();
            metronomeEngine = new MetronomeEngine();
            metronomeEngine.SetEnabled(Preferences.Default.Metronome);
            editingMix = new MasterAdapter(toneGenerator);
        }

        public readonly ToneGenerator toneGenerator;
        private readonly MetronomeEngine metronomeEngine;
        List<Fader> faders;
        MasterAdapter masterMix;
        MasterAdapter editingMix;

        /// <summary>
        /// The frozen-slot transport: phrase pcm cache (document lifetime) and the
        /// active playback session's per-track slot sources. See MixPlanner.
        /// </summary>
        public MixPlanner MixPlanner { get; } = new MixPlanner();

        double startMs;
        public int StartTick => DocManager.Inst.ProjectDoc.TimeAxis.MsPosToTickPos(startMs);
        // Playback and pre-render share one lane: both publish into MixPlanner, so a
        // newer pass simply takes over from the older one. Export renders into its own
        // planner and keeps its own lane.
        CancellationTokenSource renderCancellation;
        CancellationTokenSource exportCancellation;
        Guid? preRenderFocusPartId;
        int preRenderFocusTick = -1;

        // Interactive ONNX edits share the render lane's session (and DirectML) lock, so a
        // pre-render pass in flight makes them wait one audio phrase render per phrase.
        readonly object preRenderGate = new object();
        int preRenderHolders;
        bool preRenderDeferred;

        // Active playback range captured when playback starts. Its end remains a stop
        // boundary even when looping is disabled.
        private int playbackRangeStartTick = 0;
        private int playbackRangeEndTick = -1;
        // Tick where the current playback must end, -1 when unbounded (empty project).
        private int playbackEndTick = -1;
        private PlaybackMix playbackMix;
        private bool loopProjectOnPlaybackEnd;

        public Audio.IAudioOutput AudioOutput { get; set; } = new Audio.DummyAudioOutput();
        public bool OutputActive => AudioOutput.PlaybackState == PlaybackState.Playing;
        public bool StartingToPlay { get; private set; }
        public bool PlayingMaster { get; private set; }
        public bool LoopPlayback { get; set; }
        public bool Metronome {
            get => metronomeEngine.Enabled;
            set {
                if (metronomeEngine.Enabled == value) {
                    return;
                }
                Preferences.Default.Metronome = value;
                Preferences.Save();
                metronomeEngine.SetEnabled(
                    value,
                    PlayingMaster ? DocManager.Inst.ProjectDoc.TimeAxis.CloneTimeAxis() : null,
                    PlayingMaster ? DocManager.Inst.playPosTick : -1);
            }
        }

        public void PlayTestSound() {
            StopPlayback();
            AudioOutput.Init(new SignalGenerator(44100, 1).Take(TimeSpan.FromSeconds(1)));
            AudioOutput.Play();
        }

        public void PlayMetronomeClick() {
            StopPlayback();
            toneGenerator.EndAllTones();
            AudioOutput.Init(new MixingSampleProvider(new[] {
                CreateMetronomePreviewTone(Preferences.Default.MetronomeHighFrequency, TimeSpan.Zero),
                CreateMetronomePreviewTone(Preferences.Default.MetronomeLowFrequency, TimeSpan.FromMilliseconds(300)),
            }) {
                ReadFully = true,
            });
            AudioOutput.Play();
        }

        private static ISampleProvider CreateMetronomePreviewTone(double frequency, TimeSpan delay) {
            return new OffsetSampleProvider(new SineGenerator(frequency, GetMetronomePreviewGain(), 5, 80)) {
                DelayBy = delay,
                Take = TimeSpan.FromMilliseconds(120),
            };
        }

        private static float GetMetronomePreviewGain() {
            return MathF.Sqrt(Math.Clamp(Preferences.Default.MetronomeVolume / 100f, 0f, 1f));
        }

        public static float GetMetronomeGain() {
            return GetMetronomePreviewGain();
        }

        public void PlayTone(double freq) {
            toneGenerator.StartTone(freq);

            // If nothing is playing, start editing mix
            if (!OutputActive) {
                StopPlayback();
                AudioOutput.Init(editingMix);
                AudioOutput.Play();
            }
        }

        public void EndTone(double freq) {
            toneGenerator.EndTone(freq);
        }

        public void EndAllTones() {
            toneGenerator.EndAllTones();
        }

        public void PlayFile(string file) {
            StopPlayback();
            try{
                var playSound = Wave.OpenFile(file);
                AudioOutput.Init(playSound.ToSampleProvider());
            } catch (Exception ex) {
                Log.Error(ex, $"Failed to load sample {file}.");
                return;
            }
            AudioOutput.Play();
        } 

        public void PlayOrPause(int tick = -1, int endTick = -1, int trackNo = -1) {
            if (PlayingMaster) {
                PausePlayback();
            } else {
                int rangeStart = DocManager.Inst.rangeStartTick;
                int rangeEnd = DocManager.Inst.rangeEndTick;
                if (endTick == -1 && rangeEnd > rangeStart) {
                    int playPos = DocManager.Inst.playPosTick;
                    playbackRangeStartTick = rangeStart;
                    playbackRangeEndTick = rangeEnd;
                    loopProjectOnPlaybackEnd = false;
                    Play(
                        DocManager.Inst.ProjectDoc,
                        tick: tick == -1
                            ? ((playPos >= rangeStart && playPos < rangeEnd) ? playPos : rangeStart)
                            : tick,
                        endTick: rangeEnd,
                        trackNo: trackNo);
                } else {
                    playbackRangeEndTick = -1;
                    // Explicit bounds are used for one-shot previews such as Alt+Space
                    // on selected notes; they must not fall through to project looping.
                    loopProjectOnPlaybackEnd = endTick == -1;
                    Play(
                        DocManager.Inst.ProjectDoc,
                        tick: tick == -1 ? DocManager.Inst.playPosTick : tick,
                        endTick: endTick,
                        trackNo: trackNo);
                }
            }
        }

        public void Play(Doc.ProjectDoc doc, int tick, int endTick = -1, int trackNo = -1) {
            playbackEndTick = endTick == -1 ? doc.EndTick : endTick;
            if (AudioOutput.PlaybackState == PlaybackState.Paused) {
                PlayingMaster = true;
                metronomeEngine.StartPlayback(doc.TimeAxis.CloneTimeAxis(), DocManager.Inst.playPosTick);
                AudioOutput.Play();
                // No pre-render here: the pass deferred during the pause must not replace the
                // session this resume is reading from. It runs when playback stops.
                return;
            }
            AudioOutput.Stop();
            StartingToPlay = true;
            PlayingMaster = true;
            _ = RenderAsync(doc, tick, endTick, trackNo);
        }

        public void StopPlayback() {
            StopPlaybackCore(runDeferredPreRender: true);
        }

        private void StopPlaybackCore(bool runDeferredPreRender) {
            AudioOutput.Stop();
            StartingToPlay = false;
            masterMix = null;
            PlayingMaster = false;
            metronomeEngine.Stop();
            playbackRangeEndTick = -1;
            playbackEndTick = -1;
            playbackMix = null;
            loopProjectOnPlaybackEnd = false;
            if (runDeferredPreRender) {
                // A pass deferred while playback was paused has nothing to protect any more.
                RunDeferredPreRender();
            } else {
                lock (preRenderGate) {
                    preRenderDeferred = false;
                }
            }
        }

        public void PausePlayback() {
            AudioOutput.Pause();
            StartingToPlay = false;
            PlayingMaster = false;
            metronomeEngine.Stop();
            playbackRangeEndTick = -1;
            loopProjectOnPlaybackEnd = false;
        }

        private void StartPlayback(double startMs, MasterAdapter masterAdapter) {
            toneGenerator.EndAllTones();
            this.startMs = startMs;
            metronomeEngine.StartPlayback(DocManager.Inst.ProjectDoc.TimeAxis.CloneTimeAxis(), StartTick);
            var start = TimeSpan.FromMilliseconds(startMs);
            Log.Information($"StartPlayback at {start}");
            masterMix = masterAdapter;
            AudioOutput.Stop();
            AudioOutput.Init(masterMix);
            AudioOutput.Play();
            // Cleared only after playback actually starts. Until then UpdatePlayPos
            // would see Stopped + PlayingMaster and stop the playback it is starting.
            StartingToPlay = false;
        }

        public void CancelAllRenders() {
            try { renderCancellation?.Cancel(); } catch (ObjectDisposedException) { }
            try { exportCancellation?.Cancel(); } catch (ObjectDisposedException) { }
        }

        private async Task RenderAsync(Doc.ProjectDoc doc, int tick, int endTick, int trackNo) {
            CancellationToken passCt = default;
            try {
                DocManager.Inst.Post(new WaveformReadyNotification());

                var cts = Execution.WorkLanes.SwapCancellation(ref renderCancellation);
                passCt = cts.Token;
                RenderEngine engine = new RenderEngine(doc, startTick: tick, endTick: endTick, trackNo: trackNo);
                var (mix, trackFaders) = await Task.Run(() =>
                    engine.RenderMixdownAsync(cts, wait: false, applyMixFx: true, planner: MixPlanner)).ConfigureAwait(false);
                if (passCt.IsCancellationRequested) {
                    return;
                }
                playbackMix = new PlaybackMix(mix, metronomeEngine);
                var playbackAdapter = new MasterAdapter(playbackMix);
                // Hold mode: wait for pending phrases (today's behaviour), except
                // in loop mode where a pending phrase must not stall the clock.
                // Failed phrases never hold in either mode.
                playbackAdapter.HoldWhenUnready = !LoopPlayback;
                double tickMs = doc.TimeAxis.TickPosToMsPos(tick);
                playbackAdapter.SetPosition((int)(tickMs * 44100 / 1000) * 2);
                faders = trackFaders;
                StartPlayback(tickMs, playbackAdapter);

                DocManager.Inst.Post(new WaveformReadyNotification());
            } catch (OperationCanceledException) when (passCt.IsCancellationRequested) {
                // Superseded by a newer play/pre-render pass.
            } catch (Exception e) {
                if (passCt.IsCancellationRequested) {
                    return;
                }
                Log.Error(e, "Failed to render.");
                StopPlayback();
                var customEx = new MessageCustomizableException("Failed to render.", "<translate:errors.failed.render>", e);
                DocManager.Inst.Post(new ErrorMessageNotification(customEx));
            }
        }

        public void UpdatePlayPos() {
            if (AudioOutput != null && AudioOutput.PlaybackState == PlaybackState.Playing && PlayingMaster && masterMix != null) {

                double ms = (AudioOutput.GetPosition() / sizeof(float) - masterMix.Waited / 2) * 1000.0 / 44100;
                int tick = DocManager.Inst.ProjectDoc.TimeAxis.MsPosToTickPos(startMs + ms);
                if (playbackRangeEndTick > 0 && tick >= playbackRangeEndTick) {
                    HandlePlaybackBoundary(hasPlaybackRange: true);
                    return;
                }
                if (playbackRangeEndTick <= 0 &&
                    playbackEndTick > 0 &&
                    tick >= playbackEndTick &&
                    (playbackMix == null || playbackMix.MasterExhausted)) {
                    HandlePlaybackBoundary(hasPlaybackRange: false);
                    return;
                }
                DocManager.Inst.ExecuteCmd(new SetPlayPosTickNotification(tick, masterMix.IsWaiting));
            } else if (AudioOutput != null &&
                AudioOutput.PlaybackState == PlaybackState.Stopped &&
                PlayingMaster &&
                !StartingToPlay) {
                HandlePlaybackBoundary(hasPlaybackRange: playbackRangeEndTick > 0);
            }
        }

        private void HandlePlaybackBoundary(bool hasPlaybackRange) {
            if (LoopPlayback) {
                if (hasPlaybackRange) {
                    Play(
                        DocManager.Inst.ProjectDoc,
                        tick: playbackRangeStartTick,
                        endTick: playbackRangeEndTick);
                    return;
                }
                if (loopProjectOnPlaybackEnd && DocManager.Inst.ProjectDoc.EndTick > 0) {
                    Play(DocManager.Inst.ProjectDoc, tick: 0);
                    return;
                }
            }
            if (hasPlaybackRange) {
                int endTick = playbackRangeEndTick;
                StopPlayback();
                DocManager.Inst.ExecuteCmd(new SetPlayPosTickNotification(endTick));
            } else {
                StopPlayback();
            }
        }

        public static float DecibelToVolume(double db) {
            return (db <= -24) ? 0 : (float)MusicMath.DecibelToLinear((db < -16) ? db * 2 + 16 : db);
        }

        // Exporting mixdown
        public async Task RenderMixdown(Doc.ProjectDoc doc, string exportPath, int startTick = 0, int endTick = -1) {
            try {
                var cts = Execution.WorkLanes.SwapCancellation(ref exportCancellation);
                RenderEngine engine = new RenderEngine(doc, startTick, endTick);
                var (startMs, endMs) = ExportRangeMs(doc, startTick, endTick);
                // A throwaway planner: the export session must not clobber a live
                // playback session on the shared planner.
                var planner = new MixPlanner();
                var (projectMix, _) = await Task.Run(() =>
                    engine.RenderMixdownAsync(cts, wait: true, applyMixFx: true, planner)).ConfigureAwait(false);
                DocManager.Inst.Post(new ProgressBarNotification(0, $"Exporting to {exportPath}."));

                await Execution.AppSession.Current.Lanes.Io.RunAsync(() => {
                    CheckFileWritable(exportPath);
                    WaveFileWriter.CreateWaveFile16(exportPath, new ExportAdapter(projectMix, startMs, endMs));
                }).ConfigureAwait(false);
                DocManager.Inst.Post(new ProgressBarNotification(0, $"Exported to {exportPath}."));
            } catch (IOException ioe) {
                var customEx = new MessageCustomizableException($"Failed to export {exportPath}.", $"<translate:errors.failed.export>: {exportPath}", ioe);
                DocManager.Inst.Post(new ErrorMessageNotification(customEx));
                DocManager.Inst.Post(new ProgressBarNotification(0, $"Failed to export {exportPath}."));
            } catch (Exception e) {
                var customEx = new MessageCustomizableException("Failed to render.", $"<translate:errors.failed.render>: {exportPath}", e);
                DocManager.Inst.Post(new ErrorMessageNotification(customEx));
                DocManager.Inst.Post(new ProgressBarNotification(0, $"Failed to render."));
            }
        }

        // Exporting each tracks
        public async Task RenderToFiles(Doc.ProjectDoc doc, string exportPath, int startTick = 0, int endTick = -1, LabFormat? labFormat = null) {
            string file = "";
            try {
                var cts = Execution.WorkLanes.SwapCancellation(ref exportCancellation);
                RenderEngine engine = new RenderEngine(doc, startTick, endTick);
                var (startMs, endMs) = ExportRangeMs(doc, startTick, endTick);
                // A throwaway planner: the export session must not clobber a live
                // playback session on the shared planner.
                var planner = new MixPlanner();
                var trackMixes = await Task.Run(() =>
                    engine.RenderTracksAsync(cts, planner)).ConfigureAwait(false);
                for (int i = 0; i < trackMixes.Count; ++i) {
                    if (trackMixes[i] == null || i >= doc.Tracks.Length || doc.Tracks[i].Muted) {
                        continue;
                    }
                    file = PathManager.Inst.GetExportPath(exportPath, doc.Tracks[i], doc);
                    var trackMix = trackMixes[i];
                    var trackFile = file;
                    DocManager.Inst.Post(new ProgressBarNotification(0, $"Exporting to {trackFile}."));

                    await Execution.AppSession.Current.Lanes.Io.RunAsync(() => {
                        CheckFileWritable(trackFile);
                        WaveFileWriter.CreateWaveFile16(trackFile, new ExportAdapter(trackMix, startMs, endMs).ToMono(1, 0));
                    }).ConfigureAwait(false);
                    DocManager.Inst.Post(new ProgressBarNotification(0, $"Exported to {trackFile}."));
                    if (labFormat != null) {
                        var labFile = Path.ChangeExtension(trackFile, ".lab");
                        double totalMs = 0;
                        await Execution.AppSession.Current.Lanes.Io.RunAsync(() => {
                            CheckFileWritable(labFile);
                            using (var reader = new WaveFileReader(trackFile)) {
                                totalMs = reader.TotalTime.TotalMilliseconds;
                            }
                        }).ConfigureAwait(false);
                        WriteHtsLab(doc, i, labFile, labFormat.Value, totalMs);
                        DocManager.Inst.Post(new ProgressBarNotification(0, $"Exported to {labFile}."));
                    }
                }
            } catch (IOException ioe) {
                var customEx = new MessageCustomizableException($"Failed to export {file}.", $"<translate:errors.failed.export>: {file}", ioe);
                DocManager.Inst.Post(new ErrorMessageNotification(customEx));
                DocManager.Inst.Post(new ProgressBarNotification(0, $"Failed to export {file}."));
            } catch (Exception e) {
                var customEx = new MessageCustomizableException("Failed to render.", "<translate:errors.failed.render>", e);
                DocManager.Inst.Post(new ErrorMessageNotification(customEx));
                DocManager.Inst.Post(new ProgressBarNotification(0, $"Failed to render."));
            }
        }

        private static (double startMs, double endMs) ExportRangeMs(Doc.ProjectDoc doc, int startTick, int endTick) {
            if (endTick == -1) {
                return (0, double.PositiveInfinity);
            }
            return (doc.TimeAxis.TickPosToMsPos(startTick), doc.TimeAxis.TickPosToMsPos(endTick));
        }

        /// <summary>
        /// Writes an HTK/HTS-style .lab file (start end phoneme, times in 100 ns units)
        /// with the phonemes the phonemizer produced for every voice part on the track.
        /// Gaps between phonemes (and before the first / after the last one, up to the end of
        /// the exported wav) are filled with a rest label so the timeline matches the wav,
        /// which starts at project time 0. The format decides how rests and breaths are named.
        /// </summary>
        private void WriteHtsLab(Doc.ProjectDoc doc, int trackNo, string labPath, LabFormat format, double totalMs) {
            const double MsToHts = 10000.0; // 1 ms = 10000 * 100 ns
            var workGraph = Execution.AppSession.Current.WorkGraph;
            var phones = doc.Parts
                .OfType<Doc.VoicePartDoc>()
                .Where(part => part.TrackNo == trackNo)
                .SelectMany(part => workGraph.TryGetRenderPhrases(part.Id, out var phrases)
                    ? phrases
                    : System.Collections.Immutable.ImmutableArray<RenderPhrase>.Empty)
                .SelectMany(phrase => phrase.phones)
                .OrderBy(phone => phone.positionMs)
                .ToList();
            var sb = new System.Text.StringBuilder();
            double cursorMs = 0;
            bool wroteAny = false;
            void AddLine(double startMs, double endMs, string label) {
                long start = (long)Math.Round(startMs * MsToHts);
                long end = (long)Math.Round(endMs * MsToHts);
                if (end <= start) {
                    return;
                }
                sb.Append(start).Append(' ').Append(end).Append(' ').Append(label).Append('\n');
                wroteAny = true;
            }
            // DiffSinger: every rest is SP.
            // NNSVS: silence at the start and end of the file is sil, pauses in between are pau.
            string RestLabel(bool atEdge) {
                if (format == LabFormat.DiffSinger) {
                    return "SP";
                }
                return atEdge ? "sil" : "pau";
            }
            foreach (var phone in phones) {
                double startMs = Math.Max(phone.positionMs, cursorMs); // avoid overlaps
                double endMs = phone.endMs;
                if (endMs <= startMs) {
                    continue;
                }
                if (startMs > cursorMs) {
                    AddLine(cursorMs, startMs, RestLabel(!wroteAny));
                }
                AddLine(startMs, endMs, MapLabLabel(phone.phoneme, format));
                cursorMs = endMs;
            }
            if (totalMs > cursorMs) {
                AddLine(cursorMs, totalMs, RestLabel(true));
            }
            File.WriteAllText(labPath, sb.ToString(), new System.Text.UTF8Encoding(false));
        }

        /// <summary>Renames rest and breath phonemes to the chosen format's convention.</summary>
        private static string MapLabLabel(string phoneme, LabFormat format) {
            switch (phoneme.ToLowerInvariant()) {
                case "sp":
                case "sil":
                case "pau":
                    return format == LabFormat.DiffSinger ? "SP" : "pau";
                case "ap":
                case "br":
                    return format == LabFormat.DiffSinger ? "AP" : "br";
                default:
                    return phoneme;
            }
        }

        private void CheckFileWritable(string filePath) {
            if (!File.Exists(filePath)) {
                return;
            }
            using (FileStream fp = File.Open(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)) {
                return;
            }
        }

        /// <summary>
        /// Keeps the background pre-render off the ONNX locks until the token is disposed:
        /// the pass in flight is cancelled and a fresh one is scheduled on release.
        /// </summary>
        public IDisposable HoldPreRender() {
            lock (preRenderGate) {
                preRenderHolders++;
                // A pass this gate cancels is owed a replacement. A paused playback session
                // keeps its own task, and with nothing in flight there is nothing to restart.
                if (!PlayingMaster && playbackMix == null && renderCancellation != null) {
                    preRenderDeferred = true;
                    CancelPreRender(renderCancellation);
                }
            }
            return new PreRenderHold(this);
        }

        /// <summary>
        /// Cancels cooperatively: the render lane checks the token between phrases and before
        /// each inference, never inside a Run or a session teardown.
        /// </summary>
        static void CancelPreRender(CancellationTokenSource? cancellation) {
            try {
                cancellation?.Cancel();
            } catch (ObjectDisposedException) {
                // A newer pass already replaced and disposed this one.
            }
        }

        void ReleasePreRender() {
            lock (preRenderGate) {
                if (preRenderHolders > 0) {
                    preRenderHolders--;
                }
            }
            RunDeferredPreRender();
        }

        /// <summary>
        /// Starts the pass a hold or a notification left owed. Only a stopped transport has
        /// nothing to protect: a live session asks for its own pass through
        /// <see cref="PreRenderNotification"/>.
        /// </summary>
        void RunDeferredPreRender() {
            lock (preRenderGate) {
                if (preRenderHolders > 0 || !preRenderDeferred || playbackMix != null) {
                    return;
                }
                preRenderDeferred = false;
            }
            if (Preferences.Default.PreRender) {
                SchedulePreRender();
            }
        }

        sealed class PreRenderHold : IDisposable {
            PlaybackManager owner;

            public PreRenderHold(PlaybackManager owner) {
                this.owner = owner;
            }

            public void Dispose() {
                Interlocked.Exchange(ref owner, null)?.ReleasePreRender();
            }
        }

        void SchedulePreRender() {
            lock (preRenderGate) {
                if (preRenderHolders > 0) {
                    preRenderDeferred = true;
                    return;
                }
                // Starting a pass swaps the cancellation source, and a paused session is still
                // filling slots whose hashes a new pass would not match. Wait for stop or resume.
                if (!PlayingMaster && playbackMix != null) {
                    preRenderDeferred = true;
                    return;
                }
                Log.Information("SchedulePreRender");
                // While playing, this pass takes over from the playback pass, so it has to
                // render from the playhead, not from the part being edited.
                // Install the new cancellation source under the gate too, or a holder arriving
                // in between would cancel only the old one and leave this pass running.
                var engine = new RenderEngine(
                    DocManager.Inst.ProjectDoc,
                    focusPartId: PlayingMaster ? null : preRenderFocusPartId,
                    focusTick: PlayingMaster ? DocManager.Inst.playPosTick : preRenderFocusTick);
                engine.PreRenderProject(ref renderCancellation, MixPlanner);
            }
        }

        #region ICmdSubscriber

        public void OnNext(UCommand cmd, bool isUndo) {
            if (cmd is SeekPlayPosTickNotification) {
                var _cmd = cmd as SeekPlayPosTickNotification;
                StopPlayback();
                int tick = _cmd!.playPosTick;
                DocManager.Inst.ExecuteCmd(new SetPlayPosTickNotification(tick, false, _cmd.pause));
            } else if (cmd is VolumeChangeNotification) {
                var _cmd = cmd as VolumeChangeNotification;
                if (faders != null && faders.Count > _cmd.TrackNo) {
                    faders[_cmd.TrackNo].Scale = DecibelToVolume(_cmd.Volume);
                }
            } else if (cmd is PanChangeNotification) {
                var _cmd = cmd as PanChangeNotification;
                if (faders != null && faders.Count > _cmd!.TrackNo) {
                    faders[_cmd.TrackNo].Pan = (float)_cmd.Pan;
                }
            } else if (cmd is BpmCommand ||
                cmd is TimeSignatureCommand ||
                cmd is AddTempoChangeCommand ||
                cmd is DelTempoChangeCommand ||
                cmd is AddTimeSigCommand ||
                cmd is DelTimeSigCommand ||
                cmd is ValidateProjectNotification) {
                if (PlayingMaster && Metronome) {
                    metronomeEngine.UpdateSchedule(DocManager.Inst.ProjectDoc.TimeAxis.CloneTimeAxis(), DocManager.Inst.playPosTick);
                }
            } else if (cmd is LoadProjectNotification) {
                StopPlaybackCore(runDeferredPreRender: false);
                CancelAllRenders();
                MixPlanner.Clear();
                DocManager.Inst.ExecuteCmd(new WaveformReadyNotification());
                preRenderFocusPartId = null;
                preRenderFocusTick = -1;
                DocManager.Inst.ExecuteCmd(new SetPlayPosTickNotification(0));
            } else if (cmd is LoadPartNotification loadPart) {
                preRenderFocusPartId = loadPart.PartId;
                preRenderFocusTick = loadPart.tick;
            } else if (cmd is FocusNoteNotification focusNote) {
                if (DocManager.Inst.ProjectDoc.TryGetVoicePart(focusNote.PartId, out var focusPart)) {
                    preRenderFocusPartId = focusPart.Id;
                    for (int i = 0; i < focusPart.Notes.Length; i++) {
                        if (focusPart.Notes[i].Id == focusNote.NoteId) {
                            preRenderFocusTick = focusPart.Position + focusPart.Notes[i].Position;
                            break;
                        }
                    }
                } else {
                    preRenderFocusPartId = null;
                }
            } else if (cmd is SetPlayPosTickNotification setPlayPosTick) {
                preRenderFocusTick = setPlayPosTick.playPosTick;
            } else if (cmd is PreRenderNotification preRender) {
                if (preRender.PartId.HasValue) {
                    preRenderFocusPartId = preRender.PartId.Value;
                }
                if (preRender.focusTick >= 0) {
                    preRenderFocusTick = preRender.focusTick;
                }
                if (!PlayingMaster && playbackMix != null) {
                    // An edit invalidates a paused playback session; drop it so pre-render
                    // runs for the updated document and resuming plays the edited audio.
                    StopPlaybackCore(runDeferredPreRender: false);
                }
            }
            if (cmd is PreRenderNotification ||
                cmd is LoadProjectNotification ||
                (cmd is PhonemizedNotification && !DocManager.Inst.HasOpenUndoGroup)) {
                if (Util.Preferences.Default.PreRender) {
                    SchedulePreRender();
                }
            }
        }

        #endregion
    }
    public class WaveformReadyNotification : UNotification {
        public override string ToString() => "Waveform rendered and ready";
    }
}
