using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Numerics;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Doc {
    // --- Project Root ---

    /// <summary>
    /// Immutable authored project document root. Safe to read lock-free from any execution lane.
    /// </summary>
    public sealed record ProjectDoc(
            Guid Id,
            string Name,
            string Comment,
            string OutputDir,
            string CacheDir,
            string FilePath,
            bool Saved,
            int Key,
            int ExpPrimary,
            int ExpSecondary,
            ImmutableArray<string> ExpSelectors,
            ImmutableArray<KeyValuePair<string, ExpressionDescriptorDoc>> Expressions,
            ImmutableArray<ExpressionGraphDoc> ExpressionGraphs,
            ImmutableDictionary<string, string> DefaultExpressionGraphs,
            TimeAxisDoc TimeAxis,
            ImmutableArray<TrackDoc> Tracks,
            ImmutableArray<PartDoc> Parts) {
        private sealed class IndexCache<T> {
            public readonly ImmutableArray<T> Source;
            public readonly Dictionary<Guid, T> Map;

            public IndexCache(ImmutableArray<T> source, Dictionary<Guid, T> map) {
                Source = source;
                Map = map;
            }
        }

        public static ProjectDoc Empty { get; } = new ProjectDoc(
            Id: Guid.Empty,
            Name: "New Project",
            Comment: string.Empty,
            OutputDir: "Vocal",
            CacheDir: "UCache",
            FilePath: string.Empty,
            Saved: false,
            Key: 0,
            ExpPrimary: 0,
            ExpSecondary: 1,
            ExpSelectors: ImmutableArray<string>.Empty,
            Expressions: ImmutableArray<KeyValuePair<string, ExpressionDescriptorDoc>>.Empty,
            ExpressionGraphs: ImmutableArray<ExpressionGraphDoc>.Empty,
            DefaultExpressionGraphs: ImmutableDictionary<string, string>.Empty,
            TimeAxis: TimeAxisDoc.Default,
            Tracks: ImmutableArray<TrackDoc>.Empty,
            Parts: ImmutableArray<PartDoc>.Empty);

        public int Resolution => TimeAxis.Resolution;

        public int EndTick {
            get {
                int end = 0;
                for (int i = 0; i < Parts.Length; i++) {
                    int partEnd = Parts[i].End;
                    if (partEnd > end) {
                        end = partEnd;
                    }
                }
                return end;
            }
        }

        // Self-validating lazy lookup caches: reused across `with` expressions
        // and incremental edits whenever Tracks/Parts didn't change.
        private volatile IndexCache<TrackDoc>? tracksIndex;
        private volatile IndexCache<PartDoc>? partsIndex;

        public bool TryGetTrack(Guid id, [NotNullWhen(true)] out TrackDoc? track) {
            var cache = tracksIndex;
            if (cache == null || cache.Source != Tracks) {
                var map = new Dictionary<Guid, TrackDoc>(Tracks.Length);
                for (int i = 0; i < Tracks.Length; i++) {
                    map[Tracks[i].Id] = Tracks[i];
                }
                cache = new IndexCache<TrackDoc>(Tracks, map);
                tracksIndex = cache;
            }
            return cache.Map.TryGetValue(id, out track);
        }

        public bool TryGetPart(Guid id, [NotNullWhen(true)] out PartDoc? part) {
            var cache = partsIndex;
            if (cache == null || cache.Source != Parts) {
                var map = new Dictionary<Guid, PartDoc>(Parts.Length);
                for (int i = 0; i < Parts.Length; i++) {
                    map[Parts[i].Id] = Parts[i];
                }
                cache = new IndexCache<PartDoc>(Parts, map);
                partsIndex = cache;
            }
            return cache.Map.TryGetValue(id, out part);
        }

        public bool TryGetVoicePart(Guid id, [NotNullWhen(true)] out VoicePartDoc? part) {
            if (TryGetPart(id, out var p) && p is VoicePartDoc vp) {
                part = vp;
                return true;
            }
            part = null;
            return false;
        }

        public TrackDoc? GetTrackByNo(int trackNo) {
            return trackNo >= 0 && trackNo < Tracks.Length ? Tracks[trackNo] : null;
        }

        public bool TryGetExpression(string abbr, [NotNullWhen(true)] out ExpressionDescriptorDoc? expression) {
            for (int i = 0; i < Expressions.Length; i++) {
                if (Expressions[i].Key == abbr) {
                    expression = Expressions[i].Value;
                    return true;
                }
            }
            expression = null;
            return false;
        }

        public bool TryGetTrackExpression(int trackNo, string abbr, [NotNullWhen(true)] out ExpressionDescriptorDoc? expression) {
            var track = GetTrackByNo(trackNo);
            if (track != null) {
                if ((abbr == Format.Ustx.CLR || abbr == Format.Ustx.CLRY) &&
                    TryGetExpression(abbr, out var baseClr)) {
                    ImmutableArray<string> colors = default;
                    if (!string.IsNullOrEmpty(track.SingerId)) {
                        var singer = SingerManager.Inst.GetSinger(track.SingerId);
                        if (singer != null && singer.Found && singer.Loaded && singer.Subbanks.Count > 0) {
                            colors = singer.Subbanks.Select(s => s.Color).Distinct().OrderBy(c => c).ToImmutableArray();
                        }
                    }
                    if (colors.IsDefaultOrEmpty) {
                        colors = track.VoiceColorNames;
                    }
                    if (!colors.IsDefaultOrEmpty) {
                        int max = colors.Length - 1;
                        expression = baseClr with {
                            Options = colors,
                            Max = max,
                            CustomDefaultValue = Math.Clamp(baseClr.CustomDefaultValue, baseClr.Min, max),
                        };
                        return true;
                    }
                }
                if (!track.TrackExpressions.IsDefaultOrEmpty) {
                    for (int i = 0; i < track.TrackExpressions.Length; i++) {
                        if (track.TrackExpressions[i].Abbr == abbr) {
                            expression = track.TrackExpressions[i];
                            return true;
                        }
                    }
                }
            }
            return TryGetExpression(abbr, out expression);
        }
    }

    // --- TimeAxis ---

    public readonly record struct TempoPoint(int Position, double Bpm);

    public readonly record struct TimeSignaturePoint(int BarPosition, int BeatPerBar, int BeatUnit);

    /// <summary>
    /// Immutable snapshot of a project's tempo map and time signatures, holding a
    /// pre-built read-only <see cref="TimeAxis"/> for lock-free tick/ms conversion.
    /// </summary>
    public sealed class TimeAxisDoc {
        public static TimeAxisDoc Default { get; } = Create(
            480,
            ImmutableArray.Create(new TimeSignaturePoint(0, 4, 4)),
            ImmutableArray.Create(new TempoPoint(0, 120)));

        public int Resolution { get; }
        public ImmutableArray<TimeSignaturePoint> TimeSignatures { get; }
        public ImmutableArray<TempoPoint> Tempos { get; }

        private readonly TimeAxis axis;

        internal TimeAxisDoc(
                int resolution,
                ImmutableArray<TimeSignaturePoint> timeSignatures,
                ImmutableArray<TempoPoint> tempos,
                TimeAxis axis) {
            Resolution = resolution;
            TimeSignatures = timeSignatures;
            Tempos = tempos;
            this.axis = axis;
        }

        public static TimeAxisDoc Create(
                int resolution,
                ImmutableArray<TimeSignaturePoint> timeSignatures,
                ImmutableArray<TempoPoint> tempos) {
            var tempProject = new UProject {
                timeSignatures = new List<UTimeSignature>(timeSignatures.Length),
                tempos = new List<UTempo>(tempos.Length),
            };
            foreach (var ts in timeSignatures) {
                tempProject.timeSignatures.Add(new UTimeSignature(ts.BarPosition, ts.BeatPerBar, ts.BeatUnit));
            }
            foreach (var t in tempos) {
                tempProject.tempos.Add(new UTempo(t.Position, t.Bpm));
            }
            var built = new TimeAxis();
            built.BuildSegments(tempProject);
            return new TimeAxisDoc(resolution, timeSignatures, tempos, built);
        }

        public double TickPosToMsPos(double tick) => axis.TickPosToMsPos(tick);
        public int MsPosToTickPos(double ms) => axis.MsPosToTickPos(ms);
        public double MsBetweenTickPos(double tickPos, double tickEnd) => axis.MsBetweenTickPos(tickPos, tickEnd);
        public int TicksBetweenMsPos(double msPos, double msEnd) => axis.TicksBetweenMsPos(msPos, msEnd);
        public double GetBpmAtTick(int tick) => axis.GetBpmAtTick(tick);
        public void TickPosToBarBeat(int tick, out int bar, out int beat, out int remainingTicks)
            => axis.TickPosToBarBeat(tick, out bar, out beat, out remainingTicks);
        public int BarBeatToTickPos(int bar, int beat) => axis.BarBeatToTickPos(bar, beat);
        public TimeSignaturePoint TimeSignatureAtBar(int bar) {
            var ts = axis.TimeSignatureAtBar(bar);
            return new TimeSignaturePoint(ts.barPosition, ts.beatPerBar, ts.beatUnit);
        }
        public TimeSignaturePoint TimeSignatureAtTick(int tick) {
            var ts = axis.TimeSignatureAtTick(tick);
            return new TimeSignaturePoint(ts.barPosition, ts.beatPerBar, ts.beatUnit);
        }
        public TimeAxis CloneTimeAxis() => axis.Clone();
    }

    // --- Tracks ---

    public sealed record RenderSettingsDoc(
        string? Renderer,
        string? Resampler,
        string? Wavtool,
        ImmutableDictionary<string, string>? RendererSettings = null) {
        public static RenderSettingsDoc Empty { get; } = new RenderSettingsDoc(null, null, null);
        /// <summary>Per-renderer settings; empty when absent.</summary>
        public ImmutableDictionary<string, string> Settings =>
            RendererSettings ?? ImmutableDictionary<string, string>.Empty;
    }

    public sealed record MixFxDoc(
        bool Enabled,
        bool EqEnabled,
        bool CompEnabled,
        bool ReverbEnabled,
        string EqPreset,
        string CompPreset,
        string ReverbPreset,
        double EqLowDb,
        double EqMidFreq,
        double EqMidDb,
        double EqHighDb,
        double CompThresholdDb,
        double CompRatio,
        double CompMakeupDb,
        double ReverbSize,
        double ReverbDamp,
        double ReverbWet,
        double ReverbPreDelayMs) {
        public static MixFxDoc CreateDefault(bool enabled = false) => new MixFxDoc(
            Enabled: enabled,
            EqEnabled: true,
            CompEnabled: true,
            ReverbEnabled: true,
            EqPreset: "vocal_air",
            CompPreset: "gentle",
            ReverbPreset: "small_room",
            EqLowDb: 0.0,
            EqMidFreq: 3000.0,
            EqMidDb: 1.5,
            EqHighDb: 3.0,
            CompThresholdDb: -18.0,
            CompRatio: 2.0,
            CompMakeupDb: 2.5,
            ReverbSize: 0.30,
            ReverbDamp: 0.7,
            ReverbWet: 1.0,
            ReverbPreDelayMs: 0.0);
    }

    public sealed record TrackDoc(
        Guid Id,
        int TrackNo,
        string TrackName,
        string TrackColor,
        string? SingerId,
        string? PhonemizerName,
        RenderSettingsDoc RendererSettings,
        bool Mute,
        bool Solo,
        bool Muted,
        double Volume,
        double Pan,
        MixFxDoc? MixFx,
        ImmutableArray<ExpressionDescriptorDoc> TrackExpressions,
        string? ExpressionGraph,
        ImmutableArray<string> VoiceColorNames) {
        public static TrackDoc CreateDefault(ProjectDoc doc, int trackNo, string? trackName = null) {
            string name = trackName ?? NextDefaultTrackName(doc, trackNo);
            return new TrackDoc(
                Id: Guid.NewGuid(),
                TrackNo: trackNo,
                TrackName: name,
                TrackColor: "Blue",
                SingerId: null,
                PhonemizerName: typeof(DefaultPhonemizer).FullName,
                RendererSettings: RenderSettingsDoc.Empty,
                Mute: false,
                Solo: false,
                Muted: false,
                Volume: 0,
                Pan: 0,
                MixFx: null,
                TrackExpressions: ImmutableArray<ExpressionDescriptorDoc>.Empty,
                ExpressionGraph: null,
                VoiceColorNames: ImmutableArray.Create(""));
        }

        private static string NextDefaultTrackName(ProjectDoc doc, int trackNo) {
            int maxNum = 0;
            for (int i = 0; i < doc.Tracks.Length; i++) {
                var n = doc.Tracks[i].TrackName;
                if (n != null && int.TryParse(n.Replace("Track", ""), out int parsed) && parsed > maxNum) {
                    maxNum = parsed;
                }
            }
            if (trackNo > maxNum) {
                maxNum = trackNo;
            }
            return $"Track{maxNum + 1}";
        }

        /// <summary>
        /// Whether a curve expression looks like a vocal mode carried over from another editor, which is offered for
        /// remapping onto a DiffSinger voice color when a project is opened. Voice color curves and any curve the
        /// track's renderer supports (e.g. DiffSinger's velc) are this track's own expressions, not imported modes.
        /// </summary>
        public static bool IsImportedVocalModeCurve(ExpressionDescriptorDoc? descriptor, Render.IRenderer? renderer) {
            if (descriptor == null || string.IsNullOrEmpty(descriptor.Abbr)) {
                return false;
            }
            string abbr = descriptor.Abbr;
            // Voice color curves are cl01, cl02, ...; an imported mode such as "Clear" (abbr "clear") is not one.
            if (abbr.Length > 2 && abbr.StartsWith("cl", StringComparison.OrdinalIgnoreCase)
                && abbr.Substring(2).All(char.IsDigit)) {
                return false;
            }
            if (renderer?.SupportsExpression(descriptor) == true) {
                return false;
            }
            return abbr != Format.Ustx.DYN && abbr != Format.Ustx.PITD && abbr != Format.Ustx.TENC &&
                abbr != Format.Ustx.BREC && abbr != Format.Ustx.GENC && abbr != Format.Ustx.VOIC &&
                abbr != Format.Ustx.SHFC && abbr != Format.Ustx.CLR && abbr != Format.Ustx.CLRY &&
                abbr != Format.Ustx.XSY && abbr != Format.Ustx.GRWC && abbr != "opec";
        }
    }

    // --- Parts ---

    public abstract record PartDoc(
            Guid Id,
            string Name,
            string Comment,
            int TrackNo,
            int Position,
            int Duration) {
        public int End => Position + Duration;
        public abstract int GetMinDurTick(ProjectDoc doc);
        public abstract int GetMaxPosiTick(ProjectDoc doc);

        /// <summary>
        /// Limits a line of curve values from (x0, y0) to (x1, y1) to the ticks of the part, from its
        /// start to its end, cutting the line where it crosses them. False when the line lies wholly
        /// outside the part, where values would have no effect.
        /// </summary>
        public bool ClipToPart(ref int x0, ref double y0, ref int x1, ref double y1) =>
            ClipToSpan(Duration, ref x0, ref y0, ref x1, ref y1);

        /// <summary>Whether a tick of the part lies within it.</summary>
        public bool ContainsTick(int x) => 0 <= x && x <= Duration;

        internal static bool ClipToSpan(int duration, ref int x0, ref double y0, ref int x1, ref double y1) {
            int start = 0;
            int end = duration;
            if (Math.Max(x0, x1) < start || Math.Min(x0, x1) > end) {
                return false;
            }
            (int ax, double ay, int bx, double by) = (x0, y0, x1, y1);
            double At(int x) => ax == bx ? ay : ay + (by - ay) * (x - ax) / (bx - ax);
            if (x0 < start) {
                (x0, y0) = (start, At(start));
            } else if (x0 > end) {
                (x0, y0) = (end, At(end));
            }
            if (x1 < start) {
                (x1, y1) = (start, At(start));
            } else if (x1 > end) {
                (x1, y1) = (end, At(end));
            }
            return true;
        }
    }

    public sealed record VoicePartDoc(
            Guid Id,
            string Name,
            string Comment,
            int TrackNo,
            int Position,
            int Duration,
            ImmutableArray<NoteDoc> Notes,
            ImmutableArray<CurveDoc> Curves,
            ImmutableArray<MaskedCurveDoc> MaskedCurves)
        : PartDoc(Id, Name, Comment, TrackNo, Position, Duration) {
        public override int GetMinDurTick(ProjectDoc doc) {
            int endTicks = Position + (Notes.Length > 0 ? Notes[^1].End : 1);
            doc.TimeAxis.TickPosToBarBeat(endTicks, out int bar, out int beat, out _);
            return doc.TimeAxis.BarBeatToTickPos(bar, beat + 1) - Position;
        }

        public override int GetMaxPosiTick(ProjectDoc doc) {
            int maxStartTick = Position + (Notes.Length > 0 ? Notes[0].Position : Duration);
            doc.TimeAxis.TickPosToBarBeat(maxStartTick, out int bar, out int beat, out _);
            return doc.TimeAxis.BarBeatToTickPos(bar, beat - 1);
        }

        public NoteDoc? FindNote(Guid noteId) {
            for (int i = 0; i < Notes.Length; i++) {
                if (Notes[i].Id == noteId) {
                    return Notes[i];
                }
            }
            return null;
        }

        public CurveDoc? FindCurve(string abbr) {
            for (int i = 0; i < Curves.Length; i++) {
                if (Curves[i].Abbr == abbr) {
                    return Curves[i];
                }
            }
            return null;
        }

        public VoicePartDoc WithCurve(CurveDoc curve) {
            int idx = -1;
            for (int i = 0; i < Curves.Length; i++) {
                if (Curves[i].Abbr == curve.Abbr) {
                    idx = i;
                    break;
                }
            }
            return idx >= 0
                ? this with { Curves = Curves.SetItem(idx, curve) }
                : this with { Curves = Curves.Add(curve) };
        }

        public MaskedCurveDoc? FindMaskedCurve(string abbr) {
            for (int i = 0; i < MaskedCurves.Length; i++) {
                if (MaskedCurves[i].Abbr == abbr) {
                    return MaskedCurves[i];
                }
            }
            return null;
        }

        public VoicePartDoc WithMaskedCurve(string abbr, MaskedCurveDoc? curve) {
            int idx = -1;
            for (int i = 0; i < MaskedCurves.Length; i++) {
                if (MaskedCurves[i].Abbr == abbr) {
                    idx = i;
                    break;
                }
            }
            if (curve == null || curve.IsEmpty) {
                return idx >= 0 ? this with { MaskedCurves = MaskedCurves.RemoveAt(idx) } : this;
            }
            var normalized = curve.Abbr == abbr ? curve : curve with { Abbr = abbr };
            return idx >= 0
                ? this with { MaskedCurves = MaskedCurves.SetItem(idx, normalized) }
                : this with { MaskedCurves = MaskedCurves.Add(normalized) };
        }
    }

    public sealed record WavePartDoc(
            Guid Id,
            string Name,
            string Comment,
            int TrackNo,
            int Position,
            int Duration,
            string FilePath,
            string RelativePath,
            double FileDurationMs,
            int Skip,
            int Trim,
            int FadeIn,
            int FadeOut)
        : PartDoc(Id, Name, Comment, TrackNo, Position, Duration) {
        public override int GetMinDurTick(ProjectDoc doc) => doc.Resolution;
        public double GetSkipMs(ProjectDoc doc) => doc.TimeAxis.MsBetweenTickPos(Position - Skip, Position);
        public override int GetMaxPosiTick(ProjectDoc doc) => End - doc.Resolution;

        /// <summary>The ticks the part takes at its position, for the length of its file less the trim.</summary>
        public int GetFileDurationTicks(ProjectDoc doc) {
            double fileStartMs = doc.TimeAxis.TickPosToMsPos(Position - Skip);
            int ticks = doc.TimeAxis.MsPosToTickPos(fileStartMs + FileDurationMs) - Trim - Position;
            return ticks > 0 ? ticks : GetMinDurTick(doc);
        }

        /// <summary>A new part that plays the whole of an audio file.</summary>
        public static WavePartDoc FromFile(ProjectDoc doc, string filePath, int trackNo, int position = 0) {
            var part = new WavePartDoc(
                Id: Guid.NewGuid(),
                Name: System.IO.Path.GetFileName(filePath),
                Comment: string.Empty,
                TrackNo: trackNo,
                Position: position,
                Duration: 0,
                FilePath: filePath,
                RelativePath: string.Empty,
                FileDurationMs: Format.Wave.GetDurationMs(filePath),
                Skip: 0,
                Trim: 0,
                FadeIn: 0,
                FadeOut: 0);
            return part with { Duration = part.GetFileDurationTicks(doc) };
        }
    }

    // --- Notes, Expressions & Curves ---

    public sealed record NoteDoc(
            Guid Id,
            int Position,
            int Duration,
            int Tone,
            int Tuning,
            string Lyric,
            PitchDoc Pitch,
            VibratoDoc Vibrato,
            string? PhonemizerOverride,
            ImmutableArray<NoteExpressionDoc> PhonemeExpressions,
            ImmutableArray<PhonemeOverrideDoc> PhonemeOverrides) {
        public int End => Position + Duration;
        public float AdjustedTone => Tone + Tuning / 100f;

        public static NoteDoc CreateDefault(int tone, int position, int duration, string? lyric = null) {
            return new NoteDoc(
                Id: Guid.NewGuid(),
                Position: position,
                Duration: duration,
                Tone: tone,
                Tuning: 0,
                Lyric: lyric ?? Util.NotePresets.Default.DefaultLyric,
                Pitch: PitchDoc.CreateDefault(),
                Vibrato: VibratoDoc.CreateDefault(duration),
                PhonemizerOverride: null,
                PhonemeExpressions: ImmutableArray<NoteExpressionDoc>.Empty,
                PhonemeOverrides: ImmutableArray<PhonemeOverrideDoc>.Empty);
        }
    }

    public sealed record ExpressionDescriptorDoc(
        string Name,
        string Abbr,
        UExpressionType Type,
        float Min,
        float Max,
        float DefaultValue,
        float CustomDefaultValue,
        bool IsFlag,
        string? Flag,
        ImmutableArray<string> Options,
        bool SkipOutputIfDefault) {
        /// <summary>The resampler flags of the given expressions, from each expression's value.</summary>
        public static Tuple<string, int?, string>[] BuildResamplerFlags(
                IEnumerable<ExpressionDescriptorDoc> expressions, Func<string, float> getValue) {
            var flags = new List<Tuple<string, int?, string>>();
            foreach (var descriptor in expressions) {
                if (descriptor.Type == UExpressionType.Numerical) {
                    if (!string.IsNullOrEmpty(descriptor.Flag)) {
                        int value = (int)getValue(descriptor.Abbr);
                        if (descriptor.SkipOutputIfDefault && value == (int)descriptor.DefaultValue) {
                            continue;
                        }
                        flags.Add(Tuple.Create<string, int?, string>(descriptor.Flag, value, descriptor.Abbr));
                    }
                } else if (descriptor.Type == UExpressionType.Options) {
                    if (descriptor.IsFlag && !descriptor.Options.IsDefault) {
                        int value = (int)getValue(descriptor.Abbr);
                        if (value >= 0 && value < descriptor.Options.Length) {
                            flags.Add(Tuple.Create<string, int?, string>(descriptor.Options[value], null, descriptor.Abbr));
                        }
                    }
                }
            }
            return flags.ToArray();
        }

        public static ExpressionDescriptorDoc CreateCurve(string name, string abbr, float min, float max, float defaultValue) =>
            new ExpressionDescriptorDoc(
                Name: name,
                Abbr: abbr,
                Type: UExpressionType.Curve,
                Min: min,
                Max: max,
                DefaultValue: defaultValue,
                CustomDefaultValue: defaultValue,
                IsFlag: false,
                Flag: string.Empty,
                Options: ImmutableArray<string>.Empty,
                SkipOutputIfDefault: false);

        public static ExpressionDescriptorDoc CreateNumerical(string name, string abbr, float min, float max, float defaultValue, string flag = "") {
            float clampedDefault = Math.Clamp(defaultValue, min, max);
            return new ExpressionDescriptorDoc(
                Name: name,
                Abbr: abbr.ToLower(),
                Type: UExpressionType.Numerical,
                Min: min,
                Max: max,
                DefaultValue: clampedDefault,
                CustomDefaultValue: clampedDefault,
                IsFlag: !string.IsNullOrEmpty(flag),
                Flag: flag,
                Options: ImmutableArray<string>.Empty,
                SkipOutputIfDefault: false);
        }

        public override string ToString() => $"{Abbr.ToUpper()}: {Name}";
    }

    public sealed record ExpressionGraphDoc(
        string Id,
        string? Name,
        string? Renderer,
        string? PreferredPitchCurve,
        ImmutableArray<GraphNodeDoc> Nodes,
        ImmutableArray<GraphLinkDoc> Links);

    public sealed record GraphNodeDoc(
        int Id,
        string? Type,
        ImmutableDictionary<string, string> Parameters,
        float X,
        float Y) {
        public string? GetString(string key) =>
            Parameters != null && Parameters.TryGetValue(key, out var value) ? value : null;

        public bool TryGetFloat(string key, out float value) {
            value = 0;
            return Parameters != null
                && Parameters.TryGetValue(key, out var text)
                && float.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value);
        }
    }

    public readonly record struct GraphLinkDoc(
        int From,
        string? FromPort,
        int To,
        string? ToPort);

    public readonly record struct NoteExpressionDoc(int? Index, string Abbr, float Value);

    public readonly record struct PhonemeOverrideDoc(
        int Index,
        string? Phoneme,
        int? Offset,
        float? PreutterDelta,
        float? OverlapDelta,
        float? AttackTimeDelta,
        float? ReleaseTimeDelta) {
        public bool IsEmpty => string.IsNullOrWhiteSpace(Phoneme) && !Offset.HasValue
            && !PreutterDelta.HasValue && !OverlapDelta.HasValue && !AttackTimeDelta.HasValue && !ReleaseTimeDelta.HasValue;
    }

    public readonly record struct PitchPointDoc(float X, float Y, PitchPointShape Shape);

    public readonly record struct VibratoDoc(
        float Length,
        float Period,
        float Depth,
        float In,
        float Out,
        float Shift,
        float Drift,
        float VolLink) {
        public float NormalizedStart => 1f - Length / 100f;

        public Vector2 Evaluate(float nPos, float nPeriod, NoteDoc note) {
            float nStart = NormalizedStart;
            float nIn = Length / 100f * In / 100f;
            float nInPos = nStart + nIn;
            float nOut = Length / 100f * Out / 100f;
            float nOutPos = 1f - nOut;
            float t = (nPos - nStart) / nPeriod + Shift / 100f;
            float y = (float)Math.Sin(2 * Math.PI * t) * Depth + (Depth / 100 * Drift);
            if (nPos < nStart) {
                y = 0;
            } else if (nPos < nInPos) {
                y *= (nPos - nStart) / nIn;
            } else if (nPos > nOutPos) {
                y *= (1f - nPos) / nOut;
            }
            return new Vector2(note.Position + note.Duration * nPos, note.AdjustedTone + y / 100f);
        }

        public Vector2 GetEnvelopeStart(NoteDoc note) =>
            new Vector2(note.Position + note.Duration * NormalizedStart, note.Tone - 3f);

        public Vector2 GetEnvelopeFadeIn(NoteDoc note) =>
            new Vector2(note.Position + note.Duration * (NormalizedStart + Length / 100f * In / 100f), note.Tone - 3f + Depth / 50f);

        public Vector2 GetEnvelopeFadeOut(NoteDoc note) =>
            new Vector2(note.Position + note.Duration * (1f - Length / 100f * Out / 100f), note.Tone - 3f + Depth / 50f);

        public Vector2 GetEnvelopeEnd(NoteDoc note) =>
            new Vector2(note.Position + note.Duration, note.Tone - 3f);

        public Vector2 GetToggle(NoteDoc note) =>
            new Vector2(note.Position + note.Duration, note.Tone - 1.5f);

        public void GetPeriodStartEnd(TimeAxisDoc timeAxis, NoteDoc note, double notePositionMs, out Vector2 start, out Vector2 end) {
            float periodTick = timeAxis.TicksBetweenMsPos(notePositionMs, notePositionMs + Period);
            float shiftTick = periodTick * Shift / 100f;
            start = new Vector2(note.Position + note.Duration * NormalizedStart + shiftTick, note.Tone - 3.5f);
            end = new Vector2(note.Position + note.Duration * NormalizedStart + shiftTick + periodTick, note.Tone - 3.5f);
        }

        public static VibratoDoc CreateDefault(int noteDuration = 0) {
            var preset = Util.NotePresets.Default.DefaultVibrato;
            float length = Util.NotePresets.Default.AutoVibratoToggle &&
                noteDuration >= Util.NotePresets.Default.AutoVibratoNoteDuration
                ? preset.VibratoLength
                : 0f;
            return new VibratoDoc(
                Length: length,
                Period: preset.VibratoPeriod,
                Depth: preset.VibratoDepth,
                In: preset.VibratoIn,
                Out: preset.VibratoOut,
                Shift: preset.VibratoShift,
                Drift: preset.VibratoDrift,
                VolLink: preset.VibratoVolLink);
        }
    }

    public sealed record PitchDoc(ImmutableArray<PitchPointDoc> Data, bool SnapFirst) {
        public static PitchDoc Empty { get; } = new PitchDoc(ImmutableArray<PitchPointDoc>.Empty, SnapFirst: true);

        public static PitchDoc CreateDefault() {
            int start = Util.NotePresets.Default.DefaultPortamento.PortamentoStart;
            int length = Util.NotePresets.Default.DefaultPortamento.PortamentoLength;
            var shape = Util.NotePresets.Default.DefaultPitchShape;
            return new PitchDoc(
                ImmutableArray.Create(
                    new PitchPointDoc(start, 0, shape),
                    new PitchPointDoc(start + length, 0, shape)),
                SnapFirst: true);
        }

        public double? Sample(TimeAxisDoc timeAxis, int partPosition, double notePositionMs, float? snappedFirstY, double tick) {
            if (Data.Length == 0) {
                return null;
            }
            float GetY(int idx) => idx == 0 && snappedFirstY.HasValue ? snappedFirstY.Value : Data[idx].Y;
            for (int i = 0; i < Data.Length - 1; i++) {
                var p1 = Data[i];
                int t1 = timeAxis.MsPosToTickPos(notePositionMs + p1.X) - partPosition;
                var p2 = Data[i + 1];
                int t2 = timeAxis.MsPosToTickPos(notePositionMs + p2.X) - partPosition;
                if (t1 <= tick && tick <= t2) {
                    return MusicMath.InterpolateShape(t1, t2, GetY(i), GetY(i + 1), tick, p1.Shape) * 10;
                }
            }
            var pFirst = Data[0];
            int tFirst = timeAxis.MsPosToTickPos(notePositionMs + pFirst.X) - partPosition;
            if (tick < tFirst) {
                return GetY(0) * 10;
            }
            var pLast = Data[^1];
            int tLast = timeAxis.MsPosToTickPos(notePositionMs + pLast.X) - partPosition;
            if (tick > tLast) {
                return GetY(Data.Length - 1) * 10;
            }
            return null;
        }
    }

    public sealed record CurveDoc(
        string Abbr,
        ImmutableArray<int> Xs,
        ImmutableArray<int> Ys,
        ImmutableArray<int> RealXs = default,
        ImmutableArray<int> RealYs = default) {
        public const int Interval = 5;

        public bool IsEmpty {
            get {
                if (Xs.IsDefaultOrEmpty) {
                    return true;
                }
                for (int i = 0; i < Ys.Length; i++) {
                    if (Ys[i] != 0) {
                        return false;
                    }
                }
                return true;
            }
        }

        public int Sample(int x, float defaultValue) {
            if (Xs.IsDefaultOrEmpty) {
                return (int)defaultValue;
            }
            int idx = Xs.BinarySearch(x);
            if (idx >= 0) {
                return Ys[idx];
            }
            idx = ~idx;
            if (idx > 0 && idx < Xs.Length) {
                return (int)Math.Round(MusicMath.Linear(Xs[idx - 1], Xs[idx], Ys[idx - 1], Ys[idx], x));
            }
            return (int)defaultValue;
        }

        public static CurveDoc WithSegment(
                string abbr, CurveDoc? existing, int x, int y, int lastX, int lastY,
                float defaultValue, float min, float max, bool clamp = true) {
            var xs = existing != null && !existing.Xs.IsDefault ? existing.Xs.ToList() : new List<int>();
            var ys = existing != null && !existing.Ys.IsDefault ? existing.Ys.ToList() : new List<int>();
            if (clamp) {
                y = (int)Math.Clamp(y, min, max);
                lastY = (int)Math.Clamp(lastY, min, max);
            }
            ApplySegment(xs, ys, x, y, lastX, lastY, (int)defaultValue);
            return new CurveDoc(
                abbr,
                xs.ToImmutableArray(),
                ys.ToImmutableArray(),
                existing?.RealXs ?? default,
                existing?.RealYs ?? default);
        }

        public static CurveDoc WithSegments(
                string abbr, CurveDoc? existing, IEnumerable<(int x, int y, int lastX, int lastY)> segments,
                float defaultValue, float min, float max, bool clamp = true) {
            var xs = existing != null && !existing.Xs.IsDefault ? existing.Xs.ToList() : new List<int>();
            var ys = existing != null && !existing.Ys.IsDefault ? existing.Ys.ToList() : new List<int>();
            int def = (int)defaultValue;
            foreach (var (x, y, lastX, lastY) in segments) {
                int y1 = clamp ? (int)Math.Clamp(y, min, max) : y;
                int lastY1 = clamp ? (int)Math.Clamp(lastY, min, max) : lastY;
                ApplySegment(xs, ys, x, y1, lastX, lastY1, def);
            }
            return new CurveDoc(
                abbr,
                xs.ToImmutableArray(),
                ys.ToImmutableArray(),
                existing?.RealXs ?? default,
                existing?.RealYs ?? default);
        }

        public static CurveDoc WithPaste(
                string abbr, CurveDoc? existing, IReadOnlyList<int> pasteXsIn, IReadOnlyList<int> pasteYsIn,
                float defaultValue, float min, float max) {
            if (pasteXsIn.Count == 0) {
                return existing ?? new CurveDoc(abbr, ImmutableArray<int>.Empty, ImmutableArray<int>.Empty);
            }
            var xs = existing != null && !existing.Xs.IsDefault ? existing.Xs.ToList() : new List<int>();
            var ys = existing != null && !existing.Ys.IsDefault ? existing.Ys.ToList() : new List<int>();
            int def = (int)defaultValue;
            var pasteXs = new List<int>(pasteXsIn.Count + 2);
            var pasteYs = new List<int>(pasteYsIn.Count + 2);
            int firstX = pasteXsIn[0] - Interval;
            pasteXs.Add(firstX);
            pasteYs.Add((int)Math.Clamp(SampleList(xs, ys, firstX, def), min, max));
            for (int i = 0; i < pasteXsIn.Count; i++) {
                pasteXs.Add(pasteXsIn[i]);
                pasteYs.Add((int)Math.Clamp(pasteYsIn[i], min, max));
            }
            int lastX = pasteXsIn[pasteXsIn.Count - 1] + Interval;
            pasteXs.Add(lastX);
            pasteYs.Add((int)Math.Clamp(SampleList(xs, ys, lastX, def), min, max));

            ApplySegment(xs, ys, pasteXs[0], pasteYs[0], pasteXs[0], pasteYs[0], def);
            ApplySegment(xs, ys, pasteXs[^1], pasteYs[^1], pasteXs[^1], pasteYs[^1], def);
            for (int i = 0; i < pasteXs.Count - 1; i++) {
                ApplySegment(xs, ys, pasteXs[i + 1], pasteYs[i + 1], pasteXs[i], pasteYs[i], def);
            }
            return new CurveDoc(
                abbr,
                xs.ToImmutableArray(),
                ys.ToImmutableArray(),
                existing?.RealXs ?? default,
                existing?.RealYs ?? default);
        }

        public (int[] Xs, int[] Ys) SimplifyToArrays(float min, float max) {
            if (Xs.IsDefaultOrEmpty) {
                return (Array.Empty<int>(), Array.Empty<int>());
            }
            return SimplifyToArrays(Xs, Ys, min, max);
        }

        public static (int[] Xs, int[] Ys) SimplifyToArrays(IReadOnlyList<int> xs, IReadOnlyList<int> ys, float min, float max) {
            if (xs.Count < 3) {
                return (xs.ToArray(), ys.ToArray());
            }
            int first = 0;
            int last = xs.Count - 1;
            var toKeep = new List<int> { first, last };
            double tolerance = Math.Min(5, (max - min) * 0.005);
            SimplifyRange(xs, ys, first, last, tolerance, toKeep);
            toKeep.Sort();
            var newXs = new int[toKeep.Count];
            var newYs = new int[toKeep.Count];
            for (int i = 0; i < toKeep.Count; i++) {
                int idx = toKeep[i];
                newXs[i] = xs[idx];
                newYs[i] = ys[idx];
            }
            return (newXs, newYs);
        }

        public static (int[] xs, int[] ys) ReplaceRange(
                IReadOnlyList<int> xs,
                IReadOnlyList<int> ys,
                int clearMinX,
                int clearMaxX,
                IEnumerable<(int x, int y)> points,
                ExpressionDescriptorDoc descriptor) =>
            ReplaceRange(xs, ys, clearMinX, clearMaxX, points, descriptor.DefaultValue, descriptor.Min, descriptor.Max);

        public static (int[] xs, int[] ys) ReplaceRange(
                IReadOnlyList<int> xs,
                IReadOnlyList<int> ys,
                int clearMinX,
                int clearMaxX,
                IEnumerable<(int x, int y)> points,
                float defaultValue,
                float min,
                float max) {
            var baseXs = xs as List<int> ?? xs.ToList();
            var baseYs = ys as List<int> ?? ys.ToList();
            int def = (int)defaultValue;
            var newXs = new List<int>(xs.Count);
            var newYs = new List<int>(ys.Count);
            int leftIdx = -1;
            int rightIdx = xs.Count;
            for (int i = 0; i < xs.Count; i++) {
                if (clearMinX <= xs[i] && xs[i] <= clearMaxX) {
                    continue;
                }
                if (xs[i] < clearMinX) {
                    leftIdx = i;
                } else if (rightIdx == xs.Count) {
                    rightIdx = i;
                }
                newXs.Add(xs[i]);
                newYs.Add(ys[i]);
            }

            // A side without points still gets an anchor, so the edited points always
            // return to the default value there (as UCurve.Set does).
            var anchors = new List<int>();
            int leftAnchor = clearMinX - Interval;
            if (leftIdx < 0 || xs[leftIdx] < leftAnchor) {
                if (leftIdx >= 0 && leftIdx == xs.Count - 1) {
                    // The curve is at its default value after its last point. Keep it flat.
                    anchors.Add(xs[leftIdx] + 1);
                }
                anchors.Add(leftAnchor);
            }
            int rightAnchor = clearMaxX + Interval;
            if (rightIdx == xs.Count || rightAnchor < xs[rightIdx]) {
                anchors.Add(rightAnchor);
                if (rightIdx == 0 && xs.Count > 0) {
                    // The curve is at its default value before its first point. Keep it flat.
                    anchors.Add(xs[rightIdx] - 1);
                }
            }

            foreach (int x in anchors) {
                InsertList(newXs, newYs, x, SampleList(baseXs, baseYs, x, def));
            }
            foreach (var (x, y) in points) {
                InsertList(newXs, newYs, x, (int)Math.Clamp(y, min, max));
            }
            return (newXs.ToArray(), newYs.ToArray());
        }

        private static int SampleList(List<int> xs, List<int> ys, int x, int defaultValue) {
            int idx = xs.BinarySearch(x);
            if (idx >= 0) {
                return ys[idx];
            }
            idx = ~idx;
            if (idx > 0 && idx < xs.Count) {
                return (int)Math.Round(MusicMath.Linear(xs[idx - 1], xs[idx], ys[idx - 1], ys[idx], x));
            }
            return defaultValue;
        }

        private static void InsertList(List<int> xs, List<int> ys, int x, int y) {
            int idx = xs.BinarySearch(x);
            if (idx >= 0) {
                ys[idx] = y;
                return;
            }
            idx = ~idx;
            xs.Insert(idx, x);
            ys.Insert(idx, y);
        }

        private static void DeleteBetweenExclusive(List<int> xs, List<int> ys, int x1, int x2) {
            int li = xs.BinarySearch(x1);
            li = li >= 0 ? li + 1 : ~li;
            int ri = xs.BinarySearch(x2);
            ri = ri >= 0 ? ri - 1 : ~ri - 1;
            if (ri >= li) {
                xs.RemoveRange(li, ri - li + 1);
                ys.RemoveRange(li, ri - li + 1);
            }
        }

        public static void ApplySegment(List<int> xs, List<int> ys, int x, int y, int lastX, int lastY, int defaultValue) {
            x = (int)Math.Round((float)x / Interval) * Interval;
            lastX = (int)Math.Round((float)lastX / Interval) * Interval;
            if (x == lastX) {
                int leftY = SampleList(xs, ys, x - Interval, defaultValue);
                int rightY = SampleList(xs, ys, x + Interval, defaultValue);
                InsertList(xs, ys, x - Interval, leftY);
                InsertList(xs, ys, x, y);
                InsertList(xs, ys, x + Interval, rightY);
            } else if (x < lastX) {
                int leftY = SampleList(xs, ys, x - Interval, defaultValue);
                DeleteBetweenExclusive(xs, ys, x, lastX);
                InsertList(xs, ys, x - Interval, leftY);
                InsertList(xs, ys, x, y);
            } else {
                int rightY = SampleList(xs, ys, x + Interval, defaultValue);
                DeleteBetweenExclusive(xs, ys, lastX, x);
                InsertList(xs, ys, x, y);
                InsertList(xs, ys, x + Interval, rightY);
            }
        }

        private static void SimplifyRange(
                IReadOnlyList<int> xs, IReadOnlyList<int> ys, int first, int last, double tolerance, List<int> toKeep) {
            double maxHeight = 0;
            int maxHeightIdx = 0;
            for (int index = first; index < last; index++) {
                double area = 0.5 * Math.Abs(xs[last] * (ys[index] - ys[first]) + xs[index] * (ys[first] - ys[last]) + xs[first] * (ys[last] - ys[index]));
                double bottom = Math.Sqrt(Math.Pow(xs[last] - xs[index], 2) + Math.Pow(ys[last] - ys[index], 2));
                double height = area / bottom * 2;
                if (height > maxHeight) {
                    maxHeight = height;
                    maxHeightIdx = index;
                }
            }
            if (maxHeight > tolerance && maxHeightIdx != 0) {
                toKeep.Add(maxHeightIdx);
                SimplifyRange(xs, ys, first, maxHeightIdx, tolerance, toKeep);
                SimplifyRange(xs, ys, maxHeightIdx, last, tolerance, toKeep);
            }
        }
    }

    public sealed record MaskedRunDoc(int X, ImmutableArray<float> Ys) {
        public int End => X + (Ys.Length - 1) * CurveDoc.Interval;
    }

    public sealed record MaskedCurveDoc(string Abbr, ImmutableArray<MaskedRunDoc> Runs) {
        public bool IsEmpty {
            get {
                for (int i = 0; i < Runs.Length; i++) {
                    if (Runs[i].Ys.Length > 0) {
                        return false;
                    }
                }
                return true;
            }
        }

        public bool TrySample(double tick, out float value) {
            value = 0;
            int lo = 0, hi = Runs.Length - 1, found = -1;
            while (lo <= hi) {
                int mid = (lo + hi) / 2;
                if (Runs[mid].X <= tick) {
                    found = mid;
                    lo = mid + 1;
                } else {
                    hi = mid - 1;
                }
            }
            if (found < 0 || Runs[found].Ys.Length == 0 || tick > Runs[found].End) {
                return false;
            }
            var run = Runs[found];
            double pos = (tick - run.X) / CurveDoc.Interval;
            int i = Math.Min((int)Math.Floor(pos), run.Ys.Length - 1);
            value = i == run.Ys.Length - 1
                ? run.Ys[i]
                : (float)(run.Ys[i] + (pos - i) * (run.Ys[i + 1] - run.Ys[i]));
            return true;
        }

        public static int Snap(double tick) => (int)Math.Round(tick / CurveDoc.Interval) * CurveDoc.Interval;

        public static MaskedCurveDoc WithLine(string abbr, MaskedCurveDoc? existing, int x0, float y0, int x1, float y1) {
            x0 = Snap(x0);
            x1 = Snap(x1);
            if (x1 < x0) {
                (x0, y0, x1, y1) = (x1, y1, x0, y0);
            }
            var steps = ToSteps(existing);
            for (int x = x0; x <= x1; x += CurveDoc.Interval) {
                steps[x] = x1 == x0 ? y1 : y0 + (y1 - y0) * (x - x0) / (float)(x1 - x0);
            }
            return FromSteps(abbr, steps);
        }

        public static MaskedCurveDoc WithValues(string abbr, MaskedCurveDoc? existing, IEnumerable<(int x, float y)> values) {
            var steps = ToSteps(existing);
            foreach (var (x, y) in values) {
                steps[Snap(x)] = y;
            }
            return FromSteps(abbr, steps);
        }

        public static MaskedCurveDoc WithCleared(string abbr, MaskedCurveDoc? existing, int x0, int x1) {
            if (existing == null || existing.IsEmpty) {
                return new MaskedCurveDoc(abbr, ImmutableArray<MaskedRunDoc>.Empty);
            }
            var steps = ToSteps(existing);
            RemoveRange(steps, x0, x1);
            return FromSteps(abbr, steps);
        }

        public static MaskedCurveDoc WithClearedAndValues(
            string abbr,
            MaskedCurveDoc? existing,
            IEnumerable<(int from, int to)> cleared,
            IEnumerable<(int x, float y)> values) {
            var steps = ToSteps(existing);
            foreach (var (from, to) in cleared) {
                RemoveRange(steps, from, to);
            }
            foreach (var (x, y) in values) {
                steps[Snap(x)] = y;
            }
            return FromSteps(abbr, steps);
        }

        private static SortedDictionary<int, float> ToSteps(MaskedCurveDoc? existing) {
            var steps = new SortedDictionary<int, float>();
            if (existing == null || existing.Runs.IsDefaultOrEmpty) {
                return steps;
            }
            for (int r = 0; r < existing.Runs.Length; r++) {
                var run = existing.Runs[r];
                if (run.Ys.IsDefaultOrEmpty) {
                    continue;
                }
                for (int i = 0; i < run.Ys.Length; i++) {
                    steps[run.X + i * CurveDoc.Interval] = run.Ys[i];
                }
            }
            return steps;
        }

        private static void RemoveRange(SortedDictionary<int, float> steps, int x0, int x1) {
            x0 = Snap(x0);
            x1 = Snap(x1);
            if (x1 < x0) {
                (x0, x1) = (x1, x0);
            }
            if (steps.Count == 0) {
                return;
            }
            var toRemove = new List<int>();
            foreach (var x in steps.Keys) {
                if (x > x1) {
                    break;
                }
                if (x >= x0) {
                    toRemove.Add(x);
                }
            }
            for (int i = 0; i < toRemove.Count; i++) {
                steps.Remove(toRemove[i]);
            }
        }

        private static MaskedCurveDoc FromSteps(string abbr, SortedDictionary<int, float> steps) {
            if (steps.Count == 0) {
                return new MaskedCurveDoc(abbr, ImmutableArray<MaskedRunDoc>.Empty);
            }
            var runs = ImmutableArray.CreateBuilder<MaskedRunDoc>();
            int runStart = 0;
            bool hasRun = false;
            var values = ImmutableArray.CreateBuilder<float>();
            foreach (var (x, y) in steps) {
                if (!hasRun || x != runStart + values.Count * CurveDoc.Interval) {
                    if (hasRun) {
                        runs.Add(new MaskedRunDoc(runStart, values.ToImmutable()));
                        values.Clear();
                    }
                    runStart = x;
                    hasRun = true;
                }
                values.Add(y);
            }
            if (hasRun) {
                runs.Add(new MaskedRunDoc(runStart, values.ToImmutable()));
            }
            return new MaskedCurveDoc(abbr, runs.ToImmutable());
        }
    }
}
