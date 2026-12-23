using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Serilog;
using OpenUtau.Api;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Execution;
using OpenUtau.Core.Pipeline;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.WorkGraph {
    /// <summary>
    /// Input-keyed memoized work graph engine consuming only immutable <see cref="ProjectDoc"/>
    /// and <see cref="SingerSnapshot"/> inputs:
    /// <list type="bullet">
    /// <item><see cref="PartNoteLayout"/>: synchronous fast path on UI thread.</item>
    /// <item><see cref="PartPhonemeData"/> → <see cref="PartRenderData"/>: unified sequential on <c>DocWorker</c>, coalesced per part.</item>
    /// <item><see cref="PhrasePcmData"/>: content-addressed on <c>CpuRender</c> or serialized <c>Inference</c>.</item>
    /// <item><see cref="WavePartData"/>: async on <c>Io</c>, coalesced per part.</item>
    /// </list>
    /// </summary>
    public sealed class WorkGraphEngine : IDisposable {
        private readonly ProjectSession session;
        private readonly PartMemoCache<NoteLayoutKey, PartNoteLayout> layoutCache;
        private readonly PartMemoCache<PhonemeKey, PartPhonemeData> phonemeCache;
        private readonly PartMemoCache<PhraseKey, PartRenderData> phraseCache;
        private readonly PartMemoCache<WavePartKey, WavePartData> waveCache;
        private readonly BoundedLruCache<ulong, PhrasePcmData> pcmCache;
        private readonly ConcurrentDictionary<ulong, Lazy<Task<PhrasePcmData>>> inFlightPcm =
            new ConcurrentDictionary<ulong, Lazy<Task<PhrasePcmData>>>();

        private readonly KeyedCoalescer<Guid> docWorkerCoalescer;
        private readonly KeyedCoalescer<Guid> phonemizeCoalescer;
        private readonly KeyedCoalescer<Guid> phraseBuildCoalescer;
        private readonly KeyedCoalescer<Guid> waveCoalescer;
        private readonly ConcurrentDictionary<(Guid TrackId, string PhonemizerId), Phonemizer> trackPhonemizers =
            new ConcurrentDictionary<(Guid TrackId, string PhonemizerId), Phonemizer>();
        private readonly ConcurrentDictionary<(Guid PartId, string Name), Phonemizer> overridePhonemizers =
            new ConcurrentDictionary<(Guid PartId, string Name), Phonemizer>();
        private readonly ConcurrentDictionary<Guid, ImmutableArray<RenderPhrase>> liveRenderPhrases =
            new ConcurrentDictionary<Guid, ImmutableArray<RenderPhrase>>();
        private readonly object liveRenderLock = new object();
        private readonly Dictionary<Guid, long> liveRenderGenerations = new Dictionary<Guid, long>();
        private readonly ConcurrentDictionary<Guid, PhraseBuildGate> phraseGates =
            new ConcurrentDictionary<Guid, PhraseBuildGate>();
        private readonly ConcurrentDictionary<Guid, LivePhonemeSnapshot> livePhonemes =
            new ConcurrentDictionary<Guid, LivePhonemeSnapshot>();
        private readonly ConcurrentDictionary<Guid, PartPhonemeState> partStates =
            new ConcurrentDictionary<Guid, PartPhonemeState>();
        private int disposed;

        /// <summary>
        /// Enables asynchronous DocWorker scheduling for live edits. Enabled by
        /// <see cref="DocManager.Initialize"/> in desktop sessions; left false in
        /// headless unit tests that expect synchronous inline validation.
        /// </summary>
        public bool BackgroundDocWorkerEnabled { get; set; }

        public WorkGraphEngine(ProjectSession session, int maxHistoryPerPart = 8, int maxCachedPhrases = 512) {
            this.session = session ?? throw new ArgumentNullException(nameof(session));
            layoutCache = new PartMemoCache<NoteLayoutKey, PartNoteLayout>(maxHistoryPerPart);
            phonemeCache = new PartMemoCache<PhonemeKey, PartPhonemeData>(maxHistoryPerPart);
            phraseCache = new PartMemoCache<PhraseKey, PartRenderData>(maxHistoryPerPart);
            waveCache = new PartMemoCache<WavePartKey, WavePartData>(maxEntriesPerPart: 4);
            pcmCache = new BoundedLruCache<ulong, PhrasePcmData>(maxCachedPhrases);
            docWorkerCoalescer = new KeyedCoalescer<Guid>(session.Lanes.DocWorker);
            phonemizeCoalescer = new KeyedCoalescer<Guid>(session.Lanes.DocWorker);
            phraseBuildCoalescer = new KeyedCoalescer<Guid>(session.Lanes.DocWorker);
            waveCoalescer = new KeyedCoalescer<Guid>(session.Lanes.Io);
        }

        // --- Synchronous Note Layout (UI fast path) ---

        public PartNoteLayout? GetOrBuildNoteLayout(ProjectDoc doc, Guid partId, SingerSnapshot? singer = null) {
            ArgumentNullException.ThrowIfNull(doc);
            if (!doc.TryGetPart(partId, out var part) || part is not VoicePartDoc voicePart) {
                return null;
            }
            singer ??= ResolveSinger(doc, voicePart.TrackNo);
            bool singerReady = singer != null && singer.Found && singer.Loaded;
            var key = new NoteLayoutKey(voicePart.Notes, voicePart.Position, doc.TimeAxis, singerReady);

            if (layoutCache.TryGet(partId, key, out var cached)) {
                return cached;
            }
            var built = PartNoteLayout.Build(voicePart, doc.TimeAxis, singer);
            layoutCache.Set(partId, key, built);
            return built;
        }

        // --- Pure ProjectDoc Validation Pipeline ---

        internal PartPhonemeState GetOrCreatePartState(Guid partId) =>
            partStates.GetOrAdd(partId, _ => new PartPhonemeState());

        public void ValidateProject(ProjectDoc doc, ValidateOptions options) {
            DocValidationPipeline.ValidateProject(this, session, doc, options);
        }

        // --- Live DocWorker Phonemization ---

        internal bool SchedulePhonemize(PhonemizerRequest request, Action<PhonemizerResponse> onCompleted) {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(onCompleted);
            if (!BackgroundDocWorkerEnabled || Volatile.Read(ref disposed) != 0) {
                return false;
            }
            var partId = request.partId;
            request.resolveTrackPhonemizer = () => GetOrCreateTrackPhonemizer(request.trackId, request.trackPhonemizerId);
            // Shares the per-track pool: the key already includes the phonemizer id, so two stages of
            // one track are two entries and never the same instance twice.
            request.resolveTrackPrePhonemizer = () => string.IsNullOrEmpty(request.trackPrePhonemizerId)
                ? null
                : GetOrCreateTrackPhonemizer(request.trackId, request.trackPrePhonemizerId);
            request.resolveOverridePhonemizer = name => GetOrCreateOverridePhonemizer(partId, name);
            _ = phonemizeCoalescer.EnqueueAsync(partId, async ct => {
                var response = await PhonemizeWorkUnit.Shared.RunAsync(request, ct);
                ct.ThrowIfCancellationRequested();
                session.Lanes.Ui.TryPost(() => onCompleted(response));
            });
            return true;
        }

        internal void ResetPhonemizers() {
            trackPhonemizers.Clear();
            overridePhonemizers.Clear();
        }

        public bool TryGetTrackPhonemizer(Guid trackId, string? phonemizerId, out Phonemizer? phonemizer) {
            return trackPhonemizers.TryGetValue((trackId, phonemizerId ?? string.Empty), out phonemizer);
        }

        private Phonemizer? GetOrCreateTrackPhonemizer(Guid trackId, string? phonemizerId) {
            ThreadGuard.AssertDocWorker();
            string keyId = phonemizerId ?? string.Empty;
            if (trackPhonemizers.TryGetValue((trackId, keyId), out var existing)) {
                return existing;
            }
            Phonemizer? created = null;
            var factory = (!string.IsNullOrEmpty(phonemizerId) ? PhonemizerFactory.Get(phonemizerId) : null)
                ?? PhonemizerFactory.Get(typeof(DefaultPhonemizer));
            if (factory != null) {
                try {
                    created = factory.Create();
                } catch (Exception e) {
                    Serilog.Log.Error(e, "Failed to create phonemizer {PhonemizerId}; falling back to DefaultPhonemizer.", phonemizerId);
                    created = PhonemizerFactory.Get(typeof(DefaultPhonemizer))?.Create();
                }
            }
            if (created != null) {
                trackPhonemizers[(trackId, keyId)] = created;
            }
            return created;
        }

        private Phonemizer? GetOrCreateOverridePhonemizer(Guid partId, string name) {
            ThreadGuard.AssertDocWorker();
            if (overridePhonemizers.TryGetValue((partId, name), out var existing)) {
                return existing;
            }
            var factory = PhonemizerFactory.GetAll().FirstOrDefault(f => f.name == name);
            var created = factory?.Create();
            if (created != null) {
                overridePhonemizers[(partId, name)] = created;
            }
            return created;
        }

        internal void MarkPhraseBuildPending(Guid partId, long generation) {
            phraseGates.GetOrAdd(partId, _ => new PhraseBuildGate()).MarkPending(generation);
        }

        internal void MarkPhraseBuildCompleted(Guid partId, long generation) {
            if (phraseGates.TryGetValue(partId, out var gate)) {
                gate.MarkCompleted(generation);
            }
        }

        internal bool WaitPhraseBuild(Guid partId, TimeSpan timeout) {
            return !phraseGates.TryGetValue(partId, out var gate) || gate.WaitForLatest(timeout);
        }

        internal long GetAppliedPhraseGeneration(Guid partId) {
            lock (liveRenderLock) {
                return liveRenderGenerations.TryGetValue(partId, out long gen) ? gen : 0;
            }
        }

        internal bool SchedulePhraseBuild(PhraseSource source, Action<PhraseSource, RenderPhrase[]?> onCompleted) {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(onCompleted);
            if (!BackgroundDocWorkerEnabled || Volatile.Read(ref disposed) != 0) {
                return false;
            }
            _ = phraseBuildCoalescer.EnqueueAsync(source.PartId, source.Generation, async ct => {
                var phrases = await PhraseBuildWorkUnit.Shared.RunAsync(source, ct);
                ct.ThrowIfCancellationRequested();
                session.Lanes.Ui.TryPost(() => onCompleted(source, phrases));
            });
            return true;
        }

        public void PublishRenderPhrases(Guid partId, ImmutableArray<RenderPhrase> phrases) {
            lock (liveRenderLock) {
                liveRenderPhrases[partId] = phrases.IsDefault ? ImmutableArray<RenderPhrase>.Empty : phrases;
            }
            session.NotifyStateChanged();
        }

        public bool TryPublishRenderPhrases(Guid partId, long generation, ImmutableArray<RenderPhrase>? phrases, bool cancelPending = false) {
            bool changed;
            lock (liveRenderLock) {
                if (liveRenderGenerations.TryGetValue(partId, out long applied) && generation <= applied) {
                    return false;
                }
                liveRenderGenerations[partId] = generation;
                if (phrases.HasValue) {
                    liveRenderPhrases[partId] = phrases.Value.IsDefault ? ImmutableArray<RenderPhrase>.Empty : phrases.Value;
                    changed = true;
                } else {
                    changed = liveRenderPhrases.TryRemove(partId, out _);
                }
            }
            if (cancelPending) {
                phraseBuildCoalescer.Cancel(partId);
            }
            if (changed) {
                session.NotifyStateChanged();
            }
            return true;
        }

        public void ClearRenderPhrases(Guid partId, bool cancelPending = true) {
            if (cancelPending) {
                phraseBuildCoalescer.Cancel(partId);
            }
            bool removed;
            lock (liveRenderLock) {
                liveRenderGenerations.Remove(partId);
                removed = liveRenderPhrases.TryRemove(partId, out _);
            }
            if (removed) {
                session.NotifyStateChanged();
            }
        }

        public bool TryGetRenderPhrases(Guid partId, out ImmutableArray<RenderPhrase> phrases) {
            return liveRenderPhrases.TryGetValue(partId, out phrases);
        }

        public IReadOnlyList<RenderPhrase> GetRenderPhrases(UVoicePart part) {
            ArgumentNullException.ThrowIfNull(part);
            return liveRenderPhrases.TryGetValue(part.Id, out var phrases)
                ? phrases
                : ImmutableArray<RenderPhrase>.Empty;
        }

        public void PublishLivePhonemes(Guid partId, LivePhonemeSnapshot snapshot) {
            ArgumentNullException.ThrowIfNull(snapshot);
            livePhonemes[partId] = snapshot;
            session.NotifyStateChanged();
        }

        public bool TryGetLivePhonemes(Guid partId, [NotNullWhen(true)] out LivePhonemeSnapshot? snapshot) {
            return livePhonemes.TryGetValue(partId, out snapshot);
        }

        // --- Unified DocWorker Phonemize -> Phrase Build ---

        public async Task<PartRenderData?> SchedulePartAsync(
                PublishedDoc published,
                Guid partId,
                IWorkUnit<PhonemizeInput, PartPhonemeData> phonemizeWorkUnit,
                IWorkUnit<PhraseBuildInput, PartRenderData> phraseBuildWorkUnit,
                SingerSnapshot? singerOverride = null,
                CancellationToken ct = default) {
            ArgumentNullException.ThrowIfNull(published);
            ArgumentNullException.ThrowIfNull(phonemizeWorkUnit);
            ArgumentNullException.ThrowIfNull(phraseBuildWorkUnit);
            ct.ThrowIfCancellationRequested();

            var doc = published.Doc;
            if (!doc.TryGetPart(partId, out var part) || part is not VoicePartDoc voicePart) {
                return null;
            }
            var track = doc.GetTrackByNo(voicePart.TrackNo);
            if (track == null) {
                return null;
            }
            var singer = singerOverride ?? ResolveSinger(doc, voicePart.TrackNo);
            var layout = GetOrBuildNoteLayout(doc, partId, singer);
            if (layout == null) {
                return null;
            }

            // Fast-path cache check before touching DocWorker:
            // if both phoneme and phrase caches already hit for this exact input tuple, return immediately.
            var phonemeKey = new PhonemeKey(layout, track.PhonemizerName, singer, doc, track);
            if (phonemeCache.TryGet(partId, phonemeKey, out var cachedPhonemes)) {
                var phraseKey = new PhraseKey(cachedPhonemes, voicePart, track, doc.TimeAxis, singer, doc);
                if (phraseCache.TryGet(partId, phraseKey, out var cachedRender)) {
                    if (published.Version >= session.DocStore.Current.Version) {
                        phonemeCache.SetLatest(partId, cachedPhonemes);
                        phraseCache.SetLatest(partId, cachedRender);
                    }
                    return cachedRender;
                }
            }

            PartRenderData? result = null;
            var task = docWorkerCoalescer.EnqueueAsync(partId, published.Version, async token => {
                ThreadGuard.AssertDocWorker();
                token.ThrowIfCancellationRequested();

                // Phonemize (skipped automatically on curve-only edits via phonemeKey cache hit).
                if (!phonemeCache.TryGet(partId, phonemeKey, out var phonemes)) {
                    phonemes = await session.Lanes.RunAsync(phonemizeWorkUnit, new PhonemizeInput(voicePart, layout, track, doc.TimeAxis, singer), token);
                    token.ThrowIfCancellationRequested();
                    phonemeCache.Set(partId, phonemeKey, phonemes);
                }

                // Phrase & Graph (runs immediately on the same DocWorker thread; zero tearing).
                var phraseKey = new PhraseKey(phonemes, voicePart, track, doc.TimeAxis, singer, doc);
                if (!phraseCache.TryGet(partId, phraseKey, out var renderData)) {
                    renderData = await session.Lanes.RunAsync(phraseBuildWorkUnit, new PhraseBuildInput(voicePart, layout, phonemes, track, doc.TimeAxis, singer), token);
                    token.ThrowIfCancellationRequested();
                    phraseCache.Set(partId, phraseKey, renderData);
                }

                result = renderData;
                session.NotifyStateChanged();
            });

            await (ct.CanBeCanceled ? task.WaitAsync(ct) : task).ConfigureAwait(false);
            if (result == null && phonemeCache.TryGet(partId, phonemeKey, out var cachedPhonemesAfter)) {
                var phraseKey = new PhraseKey(cachedPhonemesAfter, voicePart, track, doc.TimeAxis, singer, doc);
                phraseCache.TryGet(partId, phraseKey, out result);
            }
            return result;
        }

        // --- Content-Addressed Phrase Synthesis (CpuRender / Inference) ---

        public ValueTask<PhrasePcmData> GetOrRenderPhraseAsync(
                RenderPhraseDoc phrase,
                IWorkUnit<RenderPhraseDoc, PhrasePcmData> renderWorkUnit,
                CancellationToken ct = default) {
            ArgumentNullException.ThrowIfNull(phrase);
            ArgumentNullException.ThrowIfNull(renderWorkUnit);

            if (pcmCache.TryGet(phrase.ContentHash, out var cached)) {
                return ValueTask.FromResult(cached);
            }

            var entry = inFlightPcm.GetOrAdd(phrase.ContentHash, hash => {
                Lazy<Task<PhrasePcmData>>? created = null;
                created = new Lazy<Task<PhrasePcmData>>(
                    () => RenderAndCacheAsync(hash, phrase, renderWorkUnit, created!),
                    LazyThreadSafetyMode.ExecutionAndPublication);
                return created;
            });
            var task = entry.Value;
            return new ValueTask<PhrasePcmData>(ct.CanBeCanceled ? task.WaitAsync(ct) : task);
        }

        private async Task<PhrasePcmData> RenderAndCacheAsync(
                ulong hash,
                RenderPhraseDoc phrase,
                IWorkUnit<RenderPhraseDoc, PhrasePcmData> renderWorkUnit,
                Lazy<Task<PhrasePcmData>> entry) {
            try {
                var pcm = await session.Lanes.RunAsync(renderWorkUnit, phrase).ConfigureAwait(false);
                pcmCache.Set(hash, pcm);
                session.NotifyStateChanged();
                return pcm;
            } finally {
                inFlightPcm.TryRemove(new KeyValuePair<ulong, Lazy<Task<PhrasePcmData>>>(hash, entry));
            }
        }

        // --- Wave Part Load (Io Lane) ---

        public async Task<WavePartData?> ScheduleWaveLoadAsync(
                PublishedDoc published,
                Guid partId,
                IWorkUnit<WavePartDoc, WavePartData>? waveLoadWorkUnit = null,
                CancellationToken ct = default) {
            ArgumentNullException.ThrowIfNull(published);
            ct.ThrowIfCancellationRequested();

            var doc = published.Doc;
            if (!doc.TryGetPart(partId, out var part) || part is not WavePartDoc wavePart) {
                return null;
            }

            var key = WavePartKey.FromPart(wavePart);
            if (waveCache.TryGet(partId, key, out var cached)) {
                if (published.Version >= session.DocStore.Current.Version) {
                    waveCache.SetLatest(partId, cached);
                }
                return cached;
            }

            var workUnit = waveLoadWorkUnit ?? WaveLoadWorkUnit.Shared;
            WavePartData? result = null;
            var task = waveCoalescer.EnqueueAsync(partId, published.Version, async token => {
                ThreadGuard.AssertLane(WorkLaneId.Io);
                token.ThrowIfCancellationRequested();

                if (!waveCache.TryGet(partId, key, out var loaded)) {
                    loaded = await session.Lanes.RunAsync(workUnit, wavePart, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    waveCache.Set(partId, key, loaded);
                }

                result = loaded;
                session.NotifyStateChanged();
            });

            await (ct.CanBeCanceled ? task.WaitAsync(ct) : task).ConfigureAwait(false);
            if (result == null) {
                waveCache.TryGet(partId, key, out result);
            }
            return result;
        }

        private readonly ConcurrentDictionary<Guid, Task> waveLoads = new ConcurrentDictionary<Guid, Task>();

        /// <summary>
        /// Starts loading a wave part's audio unless it is loaded or loading. Every validate asks for this,
        /// so a part gets its audio however it came into the document: loaded, imported, added or undone.
        /// </summary>
        internal void EnsureWaveLoaded(WavePartDoc part) {
            if (waveCache.TryGetLatest(part.Id, out var latest) && latest.Key.FilePath == part.FilePath) {
                return;
            }
            if (waveLoads.TryGetValue(part.Id, out var running) && !running.IsCompleted) {
                return;
            }
            waveLoads[part.Id] = LoadAsync();

            async Task LoadAsync() {
                try {
                    await ScheduleWaveLoadAsync(session.DocStore.Current, part.Id).ConfigureAwait(false);
                } catch (OperationCanceledException) {
                    // The project was closed.
                } catch (Exception e) {
                    Log.Error(e, $"Failed to load wave part {part.FilePath}");
                }
            }
        }

        // --- Lock-Free / Fast Read Accessors ---

        public bool TryGetPhrasePcm(ulong phraseHash, [NotNullWhen(true)] out PhrasePcmData? pcm) =>
            pcmCache.TryGet(phraseHash, out pcm);

        public void PublishPhrasePcm(ulong phraseHash, int sampleRate, int channels, float[]? samples) {
            if (samples == null) {
                return;
            }
            pcmCache.Set(phraseHash, new PhrasePcmData(
                phraseHash,
                sampleRate,
                channels,
                samples));
            session.NotifyStateChanged();
        }

        public bool TryGetWaveData(Guid partId, [NotNullWhen(true)] out WavePartData? wave) =>
            waveCache.TryGetLatest(partId, out wave);

        /// <summary>
        /// Publishes a completed immutable <see cref="WavePartData"/> into the work graph cache
        /// and signals state change.
        /// </summary>
        public void PublishWaveData(WavePartData data) {
            ArgumentNullException.ThrowIfNull(data);
            waveCache.Set(data.PartId, data.Key, data);
            session.NotifyStateChanged();
        }

        public void PruneMissingParts(ProjectDoc doc) {
            ArgumentNullException.ThrowIfNull(doc);
            var active = new HashSet<Guid>(doc.Parts.Length);
            for (int i = 0; i < doc.Parts.Length; i++) {
                active.Add(doc.Parts[i].Id);
            }
            layoutCache.Prune(active);
            phonemeCache.Prune(active);
            phraseCache.Prune(active);
            waveCache.Prune(active);
            var activeTrackPhonemizers = new HashSet<(Guid, string)>(doc.Tracks.Length);
            for (int i = 0; i < doc.Tracks.Length; i++) {
                activeTrackPhonemizers.Add((doc.Tracks[i].Id, doc.Tracks[i].PhonemizerName ?? string.Empty));
                if (!string.IsNullOrEmpty(doc.Tracks[i].PrePhonemizerName)) {
                    activeTrackPhonemizers.Add((doc.Tracks[i].Id, doc.Tracks[i].PrePhonemizerName!));
                }
            }
            foreach (var key in trackPhonemizers.Keys) {
                if (!activeTrackPhonemizers.Contains(key)) {
                    trackPhonemizers.TryRemove(key, out _);
                }
            }
            var pruned = new HashSet<Guid>();
            foreach (var key in overridePhonemizers.Keys) {
                if (!active.Contains(key.PartId)) {
                    overridePhonemizers.TryRemove(key, out _);
                    pruned.Add(key.PartId);
                }
            }
            lock (liveRenderLock) {
                var staleGenKeys = liveRenderGenerations.Keys.Where(id => !active.Contains(id)).ToList();
                foreach (var partId in staleGenKeys) {
                    liveRenderGenerations.Remove(partId);
                    pruned.Add(partId);
                }
                foreach (var partId in liveRenderPhrases.Keys) {
                    if (!active.Contains(partId)) {
                        liveRenderPhrases.TryRemove(partId, out _);
                        pruned.Add(partId);
                    }
                }
            }
            foreach (var partId in livePhonemes.Keys) {
                if (!active.Contains(partId)) {
                    livePhonemes.TryRemove(partId, out _);
                    pruned.Add(partId);
                }
            }
            foreach (var partId in partStates.Keys) {
                if (!active.Contains(partId)) {
                    partStates.TryRemove(partId, out _);
                    pruned.Add(partId);
                }
            }
            foreach (var partId in phraseGates.Keys) {
                if (!active.Contains(partId)) {
                    pruned.Add(partId);
                }
            }
            foreach (var partId in pruned) {
                phonemizeCoalescer.Cancel(partId);
                phraseBuildCoalescer.Cancel(partId);
                if (phraseGates.TryRemove(partId, out var gate)) {
                    gate.MarkCompleted(long.MaxValue);
                }
            }
        }

        private void ClearPhraseGates() {
            foreach (var kv in phraseGates) {
                if (phraseGates.TryRemove(kv.Key, out var gate)) {
                    gate.MarkCompleted(long.MaxValue);
                }
            }
        }

        /// <summary>
        /// Resets graph caches and cancels in-flight work for a newly loaded project,
        /// preserving any <see cref="WavePartData"/> already loaded for parts in <paramref name="doc"/>.
        /// </summary>
        public void ClearForProject(ProjectDoc doc) {
            ArgumentNullException.ThrowIfNull(doc);
            docWorkerCoalescer.CancelAll();
            phonemizeCoalescer.CancelAll();
            phraseBuildCoalescer.CancelAll();
            waveCoalescer.CancelAll();
            waveLoads.Clear();
            trackPhonemizers.Clear();
            overridePhonemizers.Clear();
            lock (liveRenderLock) {
                liveRenderGenerations.Clear();
                liveRenderPhrases.Clear();
            }
            ClearPhraseGates();
            livePhonemes.Clear();
            partStates.Clear();
            layoutCache.Clear();
            phonemeCache.Clear();
            phraseCache.Clear();
            pcmCache.Clear();

            var active = new HashSet<Guid>(doc.Parts.Length);
            for (int i = 0; i < doc.Parts.Length; i++) {
                active.Add(doc.Parts[i].Id);
            }
            waveCache.Prune(active);
        }

        public void ClearAll() {
            docWorkerCoalescer.CancelAll();
            phonemizeCoalescer.CancelAll();
            phraseBuildCoalescer.CancelAll();
            waveCoalescer.CancelAll();
            waveLoads.Clear();
            trackPhonemizers.Clear();
            overridePhonemizers.Clear();
            lock (liveRenderLock) {
                liveRenderGenerations.Clear();
                liveRenderPhrases.Clear();
            }
            ClearPhraseGates();
            livePhonemes.Clear();
            partStates.Clear();
            layoutCache.Clear();
            phonemeCache.Clear();
            phraseCache.Clear();
            waveCache.Clear();
            pcmCache.Clear();
        }

        private SingerSnapshot? ResolveSinger(ProjectDoc doc, int trackNo) {
            var track = doc.GetTrackByNo(trackNo);
            if (track == null || string.IsNullOrEmpty(track.SingerId)) {
                return null;
            }
            return session.Singers.TryGet(track.SingerId, out var snap) ? snap : null;
        }

        public void Dispose() {
            if (Interlocked.Exchange(ref disposed, 1) != 0) {
                return;
            }
            docWorkerCoalescer.Dispose();
            phonemizeCoalescer.Dispose();
            phraseBuildCoalescer.Dispose();
            waveCoalescer.Dispose();
            trackPhonemizers.Clear();
            overridePhonemizers.Clear();
            lock (liveRenderLock) {
                liveRenderGenerations.Clear();
                liveRenderPhrases.Clear();
            }
            ClearPhraseGates();
            livePhonemes.Clear();
            partStates.Clear();
        }
    }
}
