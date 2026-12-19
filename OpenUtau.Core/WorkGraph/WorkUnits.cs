using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Execution;
using OpenUtau.Core.Format;
using Serilog;

namespace OpenUtau.Core.WorkGraph {
    // --- Note Layout ---

    /// <summary>
    /// Per-note derived layout computed synchronously from <see cref="VoicePartDoc"/>,
    /// <see cref="TimeAxisDoc"/>, and singer load status. Stored as a flat value-type array
    /// inside <see cref="PartNoteLayout"/> for zero per-note heap allocations.
    /// </summary>
    public readonly record struct NoteLayoutEntry(
        Guid NoteId,
        int Index,
        int PrevIndex,
        int NextIndex,
        int ExtendsIndex,
        int ClampedDuration,
        int ExtendedDuration,
        double PositionMs,
        double EndMs,
        bool OverlapError,
        bool Error,
        float? SnappedFirstPitchY) {
        public double DurationMs => EndMs - PositionMs;
        public bool IsExtender => ExtendsIndex >= 0;
    }

    /// <summary>
    /// Reference-identity memoization key for <see cref="PartNoteLayout"/>.
    /// Intentionally excludes curves so curve edits always hit cache.
    /// </summary>
    public readonly struct NoteLayoutKey : IEquatable<NoteLayoutKey> {
        public readonly ImmutableArray<NoteDoc> Notes;
        public readonly int PartPosition;
        public readonly TimeAxisDoc TimeAxis;
        public readonly bool SingerReady;

        public NoteLayoutKey(ImmutableArray<NoteDoc> notes, int partPosition, TimeAxisDoc timeAxis, bool singerReady) {
            Notes = notes;
            PartPosition = partPosition;
            TimeAxis = timeAxis;
            SingerReady = singerReady;
        }

        public bool Equals(NoteLayoutKey other) {
            return Notes == other.Notes &&
                PartPosition == other.PartPosition &&
                ReferenceEquals(TimeAxis, other.TimeAxis) &&
                SingerReady == other.SingerReady;
        }

        public override bool Equals(object? obj) => obj is NoteLayoutKey other && Equals(other);

        public override int GetHashCode() {
            return HashCode.Combine(
                Notes.GetHashCode(),
                PartPosition,
                RuntimeHelpers.GetHashCode(TimeAxis),
                SingerReady);
        }
    }

    public sealed class PartNoteLayout {
        public Guid PartId { get; }
        public NoteLayoutKey Key { get; }
        public ImmutableArray<NoteLayoutEntry> Entries { get; }

        private volatile Dictionary<Guid, int>? indexByNoteId;

        private PartNoteLayout(Guid partId, NoteLayoutKey key, ImmutableArray<NoteLayoutEntry> entries) {
            PartId = partId;
            Key = key;
            Entries = entries;
        }

        public bool TryGetEntry(Guid noteId, out NoteLayoutEntry entry) {
            var map = indexByNoteId;
            if (map == null) {
                map = new Dictionary<Guid, int>(Entries.Length);
                for (int i = 0; i < Entries.Length; i++) {
                    map[Entries[i].NoteId] = i;
                }
                indexByNoteId = map;
            }
            if (map.TryGetValue(noteId, out int idx)) {
                entry = Entries[idx];
                return true;
            }
            entry = default;
            return false;
        }

        public NoteDoc? ResolveLeadingNote(VoicePartDoc part, Guid noteId) {
            if (TryGetEntry(noteId, out var entry)) {
                int idx = entry.ExtendsIndex >= 0 ? entry.ExtendsIndex : entry.Index;
                if (idx >= 0 && idx < part.Notes.Length) {
                    return part.Notes[idx];
                }
            }
            return null;
        }

        /// <summary>
        /// Pure note layout computation matching <c>UVoicePart.Validate</c> and <c>UNote.Validate</c>.
        /// </summary>
        public static PartNoteLayout Build(VoicePartDoc part, TimeAxisDoc timeAxis, SingerSnapshot? singer) {
            ArgumentNullException.ThrowIfNull(part);
            ArgumentNullException.ThrowIfNull(timeAxis);

            bool singerReady = singer != null && singer.Found && singer.Loaded;
            var key = new NoteLayoutKey(part.Notes, part.Position, timeAxis, singerReady);
            int count = part.Notes.Length;
            if (count == 0) {
                return new PartNoteLayout(part.Id, key, ImmutableArray<NoteLayoutEntry>.Empty);
            }

            // First pass: clamped durations and extender chains (exact match to UVoicePart.Validate).
            var clampedDur = new int[count];
            var extendsIdx = new int[count];
            var extendedDur = new int[count];

            for (int i = 0; i < count; i++) {
                var note = part.Notes[i];
                int dur = Math.Max(10, note.Duration);
                clampedDur[i] = dur;
                extendedDur[i] = dur;

                if (i > 0) {
                    var prev = part.Notes[i - 1];
                    int prevEnd = prev.Position + clampedDur[i - 1];
                    if (prevEnd == note.Position && note.Lyric.StartsWith("+", StringComparison.Ordinal)) {
                        int head = extendsIdx[i - 1] >= 0 ? extendsIdx[i - 1] : i - 1;
                        extendsIdx[i] = head;
                        extendedDur[head] = (note.Position + dur) - part.Notes[head].Position;
                        continue;
                    }
                }
                extendsIdx[i] = -1;
            }

            // Second pass: timing, overlap/singer errors, and snapFirst pitch Y.
            var builder = ImmutableArray.CreateBuilder<NoteLayoutEntry>(count);
            for (int i = 0; i < count; i++) {
                var note = part.Notes[i];
                int prevIdx = i - 1;
                int nextIdx = i + 1 < count ? i + 1 : -1;
                int dur = clampedDur[i];
                double posMs = timeAxis.TickPosToMsPos(part.Position + note.Position);
                double endMs = timeAxis.TickPosToMsPos(part.Position + note.Position + dur);

                bool overlapError = false;
                if (prevIdx >= 0) {
                    int prevEnd = part.Notes[prevIdx].Position + clampedDur[prevIdx];
                    if (prevEnd > note.Position) {
                        overlapError = true;
                    }
                }

                bool error = overlapError || !singerReady;
                float? snappedY = null;
                if (!overlapError && note.Pitch.SnapFirst && note.Pitch.Data.Length > 0) {
                    if (prevIdx >= 0 && part.Notes[prevIdx].Position + clampedDur[prevIdx] == note.Position) {
                        snappedY = (part.Notes[prevIdx].AdjustedTone - note.AdjustedTone) * 10f;
                    } else {
                        snappedY = 0f;
                    }
                }

                builder.Add(new NoteLayoutEntry(
                    NoteId: note.Id,
                    Index: i,
                    PrevIndex: prevIdx,
                    NextIndex: nextIdx,
                    ExtendsIndex: extendsIdx[i],
                    ClampedDuration: dur,
                    ExtendedDuration: extendedDur[i],
                    PositionMs: posMs,
                    EndMs: endMs,
                    OverlapError: overlapError,
                    Error: error,
                    SnappedFirstPitchY: snappedY));
            }

            return new PartNoteLayout(part.Id, key, builder.MoveToImmutable());
        }
    }

    // --- Phoneme Data ---

    public sealed record PhonemeDoc(
        Guid NoteId,
        int NoteIndex,
        int PhonemeIndex,
        string Phoneme,
        string PhonemeMapped,
        int Position,
        int Duration,
        double PositionMs,
        double DurationMs,
        double Preutter,
        double Overlap,
        double TailIntrude,
        double TailOverlap,
        bool Error,
        OtoSnapshot? Oto,
        int RawPosition = 0,
        bool IsOverridden = false,
        bool ParentOverlapError = false,
        bool Adjacent = false,
        bool HasPreutterDelta = false,
        bool HasAttackTimeDelta = false,
        bool HasReleaseTimeDelta = false,
        bool HasOverlapDelta = false,
        ImmutableArray<Vector2> Envelope = default,
        string RawPhoneme = "",
        double AutoPreutter = 0,
        double AutoOverlap = 0,
        double MaxOtoPreutter = 0,
        ImmutableArray<NoteExpressionDoc> PhonemizerExpressions = default,
        double FadeIn = 5,
        double FadeOut = 35,
        double MaxFilePreutter = 0,
        double? PreutterDelta = null,
        double? OverlapDelta = null,
        double? AttackTimeDelta = null,
        double? ReleaseTimeDelta = null,
        Exception? ErrorException = null) {
        public int End => Position + Duration;
        public double EndMs => PositionMs + DurationMs;

        public (float Value, bool IsUserSet) GetExpression(
            ProjectDoc doc, TrackDoc track, VoicePartDoc part, PartNoteLayout? layout, string abbr) {
            NoteDoc? ownerNote = layout?.ResolveLeadingNote(part, NoteId);
            if (ownerNote == null) {
                for (int i = 0; i < part.Notes.Length; i++) {
                    if (part.Notes[i].Id == NoteId) {
                        ownerNote = part.Notes[i];
                        break;
                    }
                }
            }
            if (ownerNote != null) {
                var exps = ownerNote.PhonemeExpressions;
                for (int i = 0; i < exps.Length; i++) {
                    if (exps[i].Abbr == abbr && exps[i].Index == PhonemeIndex) {
                        return (exps[i].Value, true);
                    }
                }
            }
            if (!PhonemizerExpressions.IsDefaultOrEmpty) {
                for (int i = 0; i < PhonemizerExpressions.Length; i++) {
                    if (PhonemizerExpressions[i].Abbr == abbr && PhonemizerExpressions[i].Index == PhonemeIndex) {
                        return (PhonemizerExpressions[i].Value, false);
                    }
                }
            }
            return doc.TryGetTrackExpression(track.TrackNo, abbr, out var descriptor)
                ? (descriptor.CustomDefaultValue, false)
                : (0f, false);
        }
    }

    /// <summary>
    /// Immutable snapshot of a part's validated phonemes with O(1) per-note error lookup
    /// for UI canvases (<see cref="PhonemeDoc"/> list + per-note status map).
    /// </summary>
    public sealed class LivePhonemeSnapshot {
        private readonly Dictionary<Guid, (int Count, bool HasError)> noteStatus;

        public Guid PartId { get; }
        public ImmutableArray<PhonemeDoc> Phonemes { get; }

        public LivePhonemeSnapshot(Guid partId, ImmutableArray<PhonemeDoc> phonemes) {
            PartId = partId;
            Phonemes = phonemes.IsDefault ? ImmutableArray<PhonemeDoc>.Empty : phonemes;
            noteStatus = new Dictionary<Guid, (int Count, bool HasError)>();
            for (int i = 0; i < Phonemes.Length; i++) {
                var p = Phonemes[i];
                if (noteStatus.TryGetValue(p.NoteId, out var cur)) {
                    noteStatus[p.NoteId] = (cur.Count + 1, cur.HasError || p.Error);
                } else {
                    noteStatus[p.NoteId] = (1, p.Error);
                }
            }
        }

        public bool TryGetNoteStatus(Guid noteId, out int count, out bool hasError) {
            if (noteStatus.TryGetValue(noteId, out var status)) {
                count = status.Count;
                hasError = status.HasError;
                return true;
            }
            count = 0;
            hasError = false;
            return false;
        }

        public int IndexOf(Guid noteId, int phonemeIndex) {
            for (int i = 0; i < Phonemes.Length; i++) {
                var p = Phonemes[i];
                if (p.NoteId == noteId && p.PhonemeIndex == phonemeIndex) {
                    return i;
                }
            }
            return -1;
        }

        public bool TryGetPhoneme(Guid noteId, int phonemeIndex, out PhonemeDoc phoneme, out PhonemeDoc? prev, out PhonemeDoc? next) {
            int idx = IndexOf(noteId, phonemeIndex);
            if (idx >= 0) {
                phoneme = Phonemes[idx];
                prev = idx > 0 ? Phonemes[idx - 1] : null;
                next = idx + 1 < Phonemes.Length ? Phonemes[idx + 1] : null;
                return true;
            }
            phoneme = null!;
            prev = null;
            next = null;
            return false;
        }

        public static LivePhonemeSnapshot FromPart(Ustx.UVoicePart part) {
            ArgumentNullException.ThrowIfNull(part);
            var builder = ImmutableArray.CreateBuilder<PhonemeDoc>(part.phonemes.Count);
            for (int i = 0; i < part.phonemes.Count; i++) {
                var p = part.phonemes[i];
                var note = p.Parent;
                if (note == null) {
                    continue;
                }
                var envData = p.envelope?.data;
                var env = envData != null && envData.Count >= 5
                    ? ImmutableArray.Create(envData[0], envData[1], envData[2], envData[3], envData[4])
                    : ImmutableArray<Vector2>.Empty;
                ImmutableArray<NoteExpressionDoc> phonemizerExps = ImmutableArray<NoteExpressionDoc>.Empty;
                var ownerNote = note.Extends ?? note;
                if (ownerNote.phonemizerExpressions.Count > 0) {
                    var expBuilder = ImmutableArray.CreateBuilder<NoteExpressionDoc>();
                    for (int e = 0; e < ownerNote.phonemizerExpressions.Count; e++) {
                        var exp = ownerNote.phonemizerExpressions[e];
                        if (exp.index == p.index && exp.descriptor != null) {
                            expBuilder.Add(new NoteExpressionDoc(exp.index, exp.descriptor.abbr, exp.value));
                        }
                    }
                    if (expBuilder.Count > 0) {
                        phonemizerExps = expBuilder.ToImmutable();
                    }
                }
                builder.Add(new PhonemeDoc(
                    NoteId: note.Id,
                    NoteIndex: 0,
                    PhonemeIndex: p.index,
                    Phoneme: p.phoneme ?? string.Empty,
                    PhonemeMapped: p.phonemeMapped ?? string.Empty,
                    Position: p.position,
                    Duration: p.Duration,
                    PositionMs: p.PositionMs,
                    DurationMs: p.DurationMs,
                    Preutter: p.preutter,
                    Overlap: p.overlap,
                    TailIntrude: p.tailIntrude,
                    TailOverlap: p.tailOverlap,
                    Error: p.Error,
                    Oto: null,
                    RawPosition: p.rawPosition,
                    IsOverridden: p.phoneme != p.rawPhoneme,
                    ParentOverlapError: note.OverlapError,
                    Adjacent: p.adjacent,
                    HasPreutterDelta: p.preutterDelta.HasValue,
                    HasAttackTimeDelta: p.attackTimeDelta.HasValue,
                    HasReleaseTimeDelta: p.releaseTimeDelta.HasValue,
                    HasOverlapDelta: p.overlapDelta.HasValue,
                    Envelope: env,
                    RawPhoneme: p.rawPhoneme ?? string.Empty,
                    AutoPreutter: p.autoPreutter,
                    AutoOverlap: p.autoOverlap,
                    MaxOtoPreutter: p.maxOtoPreutter,
                    PhonemizerExpressions: phonemizerExps,
                    FadeIn: p.GetFadeIn(),
                    FadeOut: p.GetFadeOut(),
                    MaxFilePreutter: p.maxFilePreutter,
                    PreutterDelta: p.preutterDelta,
                    OverlapDelta: p.overlapDelta,
                    AttackTimeDelta: p.attackTimeDelta,
                    ReleaseTimeDelta: p.releaseTimeDelta,
                    ErrorException: p.ErrorException));
            }
            return new LivePhonemeSnapshot(part.Id, builder.ToImmutable());
        }
    }

    /// <summary>
    /// The project-wide expression definitions — descriptors (defaults, options, flags) and
    /// expression graphs — by reference: unchanged by any edit that doesn't touch them.
    /// </summary>
    public readonly struct ProjectExpressionsKey : IEquatable<ProjectExpressionsKey> {
        public readonly ImmutableArray<KeyValuePair<string, ExpressionDescriptorDoc>> Expressions;
        public readonly ImmutableArray<ExpressionGraphDoc> ExpressionGraphs;
        public readonly ImmutableDictionary<string, string>? DefaultExpressionGraphs;

        public ProjectExpressionsKey(ProjectDoc doc) {
            Expressions = doc.Expressions;
            ExpressionGraphs = doc.ExpressionGraphs;
            DefaultExpressionGraphs = doc.DefaultExpressionGraphs;
        }

        public bool Equals(ProjectExpressionsKey other) =>
            Expressions == other.Expressions &&
            ExpressionGraphs == other.ExpressionGraphs &&
            ReferenceEquals(DefaultExpressionGraphs, other.DefaultExpressionGraphs);

        public override bool Equals(object? obj) => obj is ProjectExpressionsKey other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(
            Expressions.GetHashCode(),
            ExpressionGraphs.GetHashCode(),
            DefaultExpressionGraphs != null ? RuntimeHelpers.GetHashCode(DefaultExpressionGraphs) : 0);
    }

    /// <summary>
    /// Reference-identity memoization key for <see cref="PartPhonemeData"/>.
    /// Intentionally excludes curves and mix parameters (Volume/Pan/Mute) so those edits
    /// never re-phonemize. Includes the expression definitions and voice colours phonemizer
    /// notes are built from.
    /// </summary>
    public readonly struct PhonemeKey : IEquatable<PhonemeKey> {
        public readonly PartNoteLayout Layout;
        public readonly string? PhonemizerName;
        /// <summary>First-stage phonemizer, part of the key because it changes the phonemes.</summary>
        public readonly string? PrePhonemizerName;
        public readonly SingerSnapshot? Singer;
        public readonly ProjectExpressionsKey ProjectExpressions;
        public readonly ImmutableArray<ExpressionDescriptorDoc> TrackExpressions;
        public readonly ImmutableArray<string> VoiceColorNames;

        public PhonemeKey(PartNoteLayout layout, string? phonemizerName, SingerSnapshot? singer,
                ProjectDoc? doc = null, TrackDoc? track = null) {
            Layout = layout;
            PhonemizerName = phonemizerName;
            PrePhonemizerName = track?.PrePhonemizerName;
            Singer = singer;
            ProjectExpressions = doc != null ? new ProjectExpressionsKey(doc) : default;
            TrackExpressions = track?.TrackExpressions ?? default;
            VoiceColorNames = track?.VoiceColorNames ?? default;
        }

        public bool Equals(PhonemeKey other) {
            return ReferenceEquals(Layout, other.Layout) &&
                string.Equals(PhonemizerName, other.PhonemizerName, StringComparison.Ordinal) &&
                string.Equals(PrePhonemizerName, other.PrePhonemizerName, StringComparison.Ordinal) &&
                ReferenceEquals(Singer, other.Singer) &&
                ProjectExpressions.Equals(other.ProjectExpressions) &&
                TrackExpressions == other.TrackExpressions &&
                VoiceColorNames == other.VoiceColorNames;
        }

        public override bool Equals(object? obj) => obj is PhonemeKey other && Equals(other);

        public override int GetHashCode() {
            return HashCode.Combine(
                RuntimeHelpers.GetHashCode(Layout),
                PhonemizerName != null ? StringComparer.Ordinal.GetHashCode(PhonemizerName) : 0,
                PrePhonemizerName != null ? StringComparer.Ordinal.GetHashCode(PrePhonemizerName) : 0,
                Singer != null ? RuntimeHelpers.GetHashCode(Singer) : 0,
                ProjectExpressions,
                TrackExpressions.GetHashCode(),
                VoiceColorNames.GetHashCode());
        }
    }

    public sealed class PartPhonemeData {
        public Guid PartId { get; }
        public PhonemeKey Key { get; }
        public ImmutableArray<PhonemeDoc> Phonemes { get; }
        public ImmutableArray<ImmutableArray<int>> NotePhonemeIndexes { get; }

        public PartPhonemeData(
                Guid partId,
                PhonemeKey key,
                ImmutableArray<PhonemeDoc> phonemes,
                ImmutableArray<ImmutableArray<int>> notePhonemeIndexes) {
            PartId = partId;
            Key = key;
            Phonemes = phonemes.IsDefault ? ImmutableArray<PhonemeDoc>.Empty : phonemes;
            NotePhonemeIndexes = notePhonemeIndexes.IsDefault
                ? ImmutableArray<ImmutableArray<int>>.Empty
                : notePhonemeIndexes;
        }

        public static PartPhonemeData Empty(Guid partId, PhonemeKey key) =>
            new PartPhonemeData(partId, key, ImmutableArray<PhonemeDoc>.Empty, ImmutableArray<ImmutableArray<int>>.Empty);
    }

    // --- Render Phrases ---

    /// <summary>
    /// Synthesis-affecting subset of <see cref="TrackDoc"/> so mix-only edits
    /// (Volume, Pan, Mute, Solo, TrackName, TrackColor) never invalidate phrases or PCM.
    /// </summary>
    public readonly struct TrackRenderConfigKey : IEquatable<TrackRenderConfigKey> {
        public readonly RenderSettingsDoc RendererSettings;
        public readonly string? ExpressionGraph;
        public readonly ImmutableArray<ExpressionDescriptorDoc> TrackExpressions;
        public readonly ImmutableArray<string> VoiceColorNames;

        public TrackRenderConfigKey(TrackDoc track) {
            RendererSettings = track.RendererSettings;
            ExpressionGraph = track.ExpressionGraph;
            TrackExpressions = track.TrackExpressions;
            VoiceColorNames = track.VoiceColorNames;
        }

        public bool Equals(TrackRenderConfigKey other) {
            return Equals(RendererSettings, other.RendererSettings) &&
                string.Equals(ExpressionGraph, other.ExpressionGraph, StringComparison.Ordinal) &&
                TrackExpressions == other.TrackExpressions &&
                VoiceColorNames == other.VoiceColorNames;
        }

        public override bool Equals(object? obj) => obj is TrackRenderConfigKey other && Equals(other);

        public override int GetHashCode() {
            return HashCode.Combine(
                RendererSettings,
                ExpressionGraph != null ? StringComparer.Ordinal.GetHashCode(ExpressionGraph) : 0,
                TrackExpressions.GetHashCode(),
                VoiceColorNames.GetHashCode());
        }
    }

    /// <summary>
    /// Reference-identity memoization key for <see cref="PartRenderData"/>.
    /// </summary>
    public readonly struct PhraseKey : IEquatable<PhraseKey> {
        public readonly PartPhonemeData Phonemes;
        public readonly ImmutableArray<CurveDoc> Curves;
        public readonly ImmutableArray<MaskedCurveDoc> MaskedCurves;
        public readonly TrackRenderConfigKey TrackConfig;
        public readonly TimeAxisDoc TimeAxis;
        public readonly SingerSnapshot? Singer;
        public readonly ProjectExpressionsKey ProjectExpressions;

        public PhraseKey(
                PartPhonemeData phonemes,
                VoicePartDoc part,
                TrackDoc track,
                TimeAxisDoc timeAxis,
                SingerSnapshot? singer,
                ProjectDoc? doc = null) {
            Phonemes = phonemes;
            Curves = part.Curves;
            MaskedCurves = part.MaskedCurves;
            TrackConfig = new TrackRenderConfigKey(track);
            TimeAxis = timeAxis;
            Singer = singer;
            ProjectExpressions = doc != null ? new ProjectExpressionsKey(doc) : default;
        }

        public bool Equals(PhraseKey other) {
            return ReferenceEquals(Phonemes, other.Phonemes) &&
                Curves == other.Curves &&
                MaskedCurves == other.MaskedCurves &&
                TrackConfig.Equals(other.TrackConfig) &&
                ReferenceEquals(TimeAxis, other.TimeAxis) &&
                ReferenceEquals(Singer, other.Singer) &&
                ProjectExpressions.Equals(other.ProjectExpressions);
        }

        public override bool Equals(object? obj) => obj is PhraseKey other && Equals(other);

        public override int GetHashCode() {
            return HashCode.Combine(
                RuntimeHelpers.GetHashCode(Phonemes),
                Curves.GetHashCode(),
                MaskedCurves.GetHashCode(),
                TrackConfig,
                RuntimeHelpers.GetHashCode(TimeAxis),
                Singer != null ? RuntimeHelpers.GetHashCode(Singer) : 0,
                ProjectExpressions);
        }
    }

    public sealed record RenderPhraseDoc(
        ulong ContentHash,
        int Position,
        int Duration,
        double PositionMs,
        double DurationMs,
        ImmutableArray<PhonemeDoc> Phonemes);

    public sealed class PartRenderData {
        public Guid PartId { get; }
        public PhraseKey Key { get; }
        public ImmutableArray<RenderPhraseDoc> Phrases { get; }

        public PartRenderData(Guid partId, PhraseKey key, ImmutableArray<RenderPhraseDoc> phrases) {
            PartId = partId;
            Key = key;
            Phrases = phrases.IsDefault ? ImmutableArray<RenderPhraseDoc>.Empty : phrases;
        }

        public static PartRenderData Empty(Guid partId, PhraseKey key) =>
            new PartRenderData(partId, key, ImmutableArray<RenderPhraseDoc>.Empty);
    }

    // --- Rendered PCM ---

    /// <summary>
    /// Immutable content-addressed PCM buffer produced by CPU synthesis or ML inference.
    /// </summary>
    public sealed class PhrasePcmData {
        public ulong PhraseHash { get; }
        public int SampleRate { get; }
        public int Channels { get; }
        public ReadOnlyMemory<float> Samples { get; }

        public PhrasePcmData(ulong phraseHash, int sampleRate, int channels, ReadOnlyMemory<float> samples) {
            PhraseHash = phraseHash;
            SampleRate = sampleRate;
            Channels = channels;
            Samples = samples;
        }
    }

    // --- Wave Part Data ---

    public readonly record struct WavePartKey(
        string FilePath,
        int Skip,
        int Trim,
        int FadeIn,
        int FadeOut,
        double FileDurationMs) {
        public static WavePartKey FromPart(WavePartDoc part) =>
            new WavePartKey(part.FilePath, part.Skip, part.Trim, part.FadeIn, part.FadeOut, part.FileDurationMs);
    }

    public sealed class WavePartData {
        public Guid PartId { get; }
        public WavePartKey Key { get; }
        public int SampleRate { get; }
        public int Channels { get; }
        public ReadOnlyMemory<float> Samples { get; }
        public WavePeaks? Peaks { get; }
        public bool Missing { get; }

        public WavePartData(
                Guid partId,
                WavePartKey key,
                int sampleRate,
                int channels,
                ReadOnlyMemory<float> samples,
                WavePeaks? peaks,
                bool missing) {
            PartId = partId;
            Key = key;
            SampleRate = sampleRate;
            Channels = channels;
            Samples = samples;
            Peaks = peaks;
            Missing = missing;
        }
    }

    // --- Standardized Work Units ---

    public readonly record struct PhonemizeInput(
        VoicePartDoc Part,
        PartNoteLayout Layout,
        TrackDoc Track,
        TimeAxisDoc TimeAxis,
        SingerSnapshot? Singer);

    public readonly record struct PhraseBuildInput(
        VoicePartDoc Part,
        PartNoteLayout Layout,
        PartPhonemeData Phonemes,
        TrackDoc Track,
        TimeAxisDoc TimeAxis,
        SingerSnapshot? Singer);

    public sealed class WaveLoadWorkUnit : IWorkUnit<WavePartDoc, WavePartData> {
        public static WaveLoadWorkUnit Shared { get; } = new WaveLoadWorkUnit();
        public WorkLaneId Lane => WorkLaneId.Io;

        public ValueTask<WavePartData> RunAsync(WavePartDoc part, CancellationToken ct = default) {
            return ValueTask.FromResult(Load(part.Id, part.FilePath, WavePartKey.FromPart(part), ct).Data);
        }

        public static (WavePartData Data, float[]? Samples) Load(
                Guid partId,
                string? filePath,
                WavePartKey key,
                CancellationToken ct = default) {
            ThreadGuard.AssertLane(WorkLaneId.Io);
            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrEmpty(filePath)) {
                return (new WavePartData(partId, key, 0, 0, ReadOnlyMemory<float>.Empty, null, missing: true), null);
            }
            try {
                var stopwatch = Stopwatch.StartNew();
                var audio = Format.Wave.LoadStereoSamples(filePath);
                ct.ThrowIfCancellationRequested();
                stopwatch.Stop();
                Log.Information($"Loaded {filePath} {stopwatch.Elapsed}");

                stopwatch.Restart();
                var peaks = new WavePeaks(audio.Samples, audio.Channels, audio.SampleRate);
                stopwatch.Stop();
                Log.Information($"Built peaks {filePath} {stopwatch.Elapsed}");
                return (new WavePartData(partId, key, audio.SampleRate, audio.Channels, audio.Samples, peaks, missing: false), audio.Samples);
            } catch (OperationCanceledException) {
                throw;
            } catch (Exception e) {
                Log.Error(e, $"Failed to load wave part {filePath}");
                return (new WavePartData(partId, key, 0, 0, ReadOnlyMemory<float>.Empty, null, missing: true), null);
            }
        }
    }
}
