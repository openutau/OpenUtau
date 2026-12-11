using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using OpenUtau.Classic;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Pipeline {
    /// <summary>
    /// Immutable copy of a note's phrase-build inputs.
    /// </summary>
    public sealed class NoteSource {
        public readonly int Index;
        public readonly int Position;
        public readonly int Duration;
        public readonly int End;
        public readonly int ExtendedDuration;
        public readonly string Lyric;
        public readonly int Tone;
        public readonly int Tuning;
        public readonly float AdjustedTone;
        public readonly double DurationMs;
        public readonly bool OverlapError;
        // Index into PhraseSource.Notes, or -1.
        public readonly int Prev;
        public readonly int Next;
        public readonly int Extends;
        public readonly VibratoSource Vibrato;
        public readonly List<PitchPoint> PitchPoints;

        internal NoteSource(
                int index, UNote note, TimeAxis axis, int partPosition,
                int prev, int next, int extends) {
            Index = index;
            Position = note.position;
            Duration = note.duration;
            End = note.End;
            ExtendedDuration = note.ExtendedDuration;
            Lyric = note.lyric;
            Tone = note.tone;
            Tuning = note.tuning;
            AdjustedTone = note.AdjustedTone;
            DurationMs = axis.MsBetweenTickPos(partPosition + note.position, partPosition + note.End);
            OverlapError = note.OverlapError;
            Prev = prev;
            Next = next;
            Extends = extends;
            Vibrato = new VibratoSource(note.vibrato);
            PitchPoints = note.pitch.data
                .Select(p => new PitchPoint(p.X, p.Y, p.shape, p.autoCompleted))
                .ToList();
        }
    }

    /// <summary>
    /// Immutable copy of the vibrato curve; the evaluation math must stay
    /// bit-identical to the live one.
    /// </summary>
    public sealed class VibratoSource {
        public readonly float Length;
        public readonly float Period;
        public readonly float Depth;
        public readonly float In;
        public readonly float Out;
        public readonly float Shift;
        public readonly float Drift;
        public readonly float VolLink;

        public VibratoSource(UVibrato source) {
            Length = source.length;
            Period = source.period;
            Depth = source.depth;
            In = source.@in;
            Out = source.@out;
            Shift = source.shift;
            Drift = source.drift;
            VolLink = source.volLink;
        }

        public float NormalizedStart => 1f - Length / 100f;

        public Vector2 Evaluate(float nPos, float nPeriod, NoteSource note) {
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

        public float EvaluateVolume(float nPos, float nPeriod) {
            float nStart = NormalizedStart;
            float nIn = Length / 100f * In / 100f;
            float nInPos = nStart + nIn;
            float nOut = Length / 100f * Out / 100f;
            float nOutPos = 1f - nOut;
            float shift = Shift;
            float volLink = VolLink;
            if (volLink < 0) {
                shift += 50;
                if (shift > 100) {
                    shift -= 100;
                }
                volLink *= -1;
            }
            float t = (nPos - nStart) / nPeriod + Shift / 100f;
            float reduction = (-(float)Math.Sin(2 * Math.PI * t) / 2 + 0.3f) * volLink / 100;
            if (nPos < nStart) {
                reduction = 0;
            } else if (nPos < nInPos) {
                reduction *= (nPos - nStart) / nIn;
            } else if (nPos > nOutPos) {
                reduction *= (1f - nPos) / nOut;
            }
            float y = 1 - reduction;
            return y;
        }
    }

    /// <summary>
    /// Immutable copy of a part curve; <see cref="Sample"/> must stay
    /// bit-identical to <see cref="UCurve.Sample"/>.
    /// </summary>
    public sealed class CurveSource {
        public readonly string Abbr;
        public readonly int[] Xs;
        public readonly int[] Ys;
        public readonly int DefaultY;
        public readonly float Min;
        public readonly bool IsEmpty;

        internal CurveSource(UCurve curve, int defaultY) {
            Abbr = curve.abbr;
            Xs = curve.xs.ToArray();
            Ys = curve.ys.ToArray();
            DefaultY = defaultY;
            Min = (float)(curve.descriptor?.min ?? 0f);
            IsEmpty = curve.IsEmpty;
        }

        /// <summary>An absent curve: sampling always returns the default value.</summary>
        internal CurveSource(string abbr, int[] xs, int[] ys, int defaultY, float min, bool isEmpty) {
            Abbr = abbr;
            Xs = xs;
            Ys = ys;
            DefaultY = defaultY;
            Min = min;
            IsEmpty = isEmpty;
        }

        internal static CurveSource Empty(string abbr, int defaultY, float min) =>
            new CurveSource(abbr, Array.Empty<int>(), Array.Empty<int>(), defaultY, min, true);

        public static CurveSource? FromHiFiUtauNoteValues(UProject project, UTrack track, UVoicePart part,
                UExpressionDescriptor descriptor, List<int> drawnXs, List<int> drawnYs) {
            float offset = SetGlobalCurveCommand.GetGlobalOffset(part, descriptor.abbr, descriptor);
            return FromHiFiUtauNoteValues(project, track, part, descriptor, drawnXs, drawnYs, offset);
        }

        internal static CurveSource? FromHiFiUtauNoteValues(UProject project, UTrack track, UVoicePart part,
                UExpressionDescriptor descriptor, List<int> drawnXs, List<int> drawnYs, float offset) {
            var overrides = part.phonemes
                .Where(p => !p.Error && p.Parent != null && p.position < p.End)
                .Select(p => (start: p.position, end: p.End, expression: p.GetExpression(project, track, descriptor.abbr)))
                .Where(p => p.expression.Item2)
                .OrderBy(p => p.start)
                .ToArray();
            bool needsClipping = drawnYs.Any(y => y + offset < descriptor.min || y + offset > descriptor.max);
            if (overrides.Length == 0 && offset == 0 && !needsClipping) {
                return null;
            }

            var ticks = new SortedSet<int>(drawnXs);
            if (drawnXs.Count > 0) {
                ticks.Add(drawnXs[0] - 1);
                ticks.Add(drawnXs[^1] + 1);
            }
            if (needsClipping) {
                // Keep the original slope up to the tick where it crosses a limit.
                for (int i = 1; i < drawnXs.Count; i++) {
                    AddCrossing(i, descriptor.min - offset);
                    AddCrossing(i, descriptor.max - offset);
                }
            }
            foreach (var (start, end, _) in overrides) {
                ticks.Add(start - 1);
                ticks.Add(start);
                ticks.Add(end - 1);
                ticks.Add(end);
            }

            int Effective(float value) => (int)Math.Round(Math.Clamp(value + offset, descriptor.min, descriptor.max));
            var drawn = new UCurve(descriptor) { xs = drawnXs, ys = drawnYs };
            int phone = 0;
            int[] xs = ticks.ToArray();
            var ys = new int[xs.Length];
            for (int i = 0; i < xs.Length; i++) {
                int tick = xs[i];
                while (phone < overrides.Length && overrides[phone].end <= tick) {
                    phone++;
                }
                float value = descriptor.CustomDefaultValue;
                if (drawnXs.Count > 0 && drawnXs[0] <= tick && tick <= drawnXs[^1]) {
                    value = drawn.Sample(tick);
                } else if (phone < overrides.Length && overrides[phone].start <= tick) {
                    value = overrides[phone].expression.Item1;
                }
                ys[i] = Effective(value);
            }
            return new CurveSource(descriptor.abbr, xs, ys, Effective(descriptor.CustomDefaultValue), descriptor.min, false);

            void AddCrossing(int i, float limit) {
                int from = drawnYs[i - 1];
                int to = drawnYs[i];
                if (Math.Min(from, to) < limit && limit < Math.Max(from, to)) {
                    double fraction = ((double)limit - from) / ((double)to - from);
                    double tick = drawnXs[i - 1] + fraction * (drawnXs[i] - drawnXs[i - 1]);
                    ticks.Add((int)Math.Floor(tick));
                    ticks.Add((int)Math.Ceiling(tick));
                }
            }
        }

        public int Sample(int x) {
            int idx = Array.BinarySearch(Xs, x);
            if (idx >= 0) {
                return Ys[idx];
            }
            idx = ~idx;
            if (idx > 0 && idx < Xs.Length) {
                return (int)Math.Round(MusicMath.Linear(Xs[idx - 1], Xs[idx], Ys[idx - 1], Ys[idx], x));
            }
            return DefaultY;
        }
    }

    /// <summary>
    /// Immutable copy of one validated phoneme's phrase-build inputs, with
    /// expressions resolved at snapshot time.
    /// </summary>
    public sealed class PhonemeSource {
        // Geometry (part-relative ticks / absolute ms).
        public readonly int Position;
        public readonly int Duration;
        public readonly int End;
        public readonly double PositionMs;
        public readonly double DurationMs;
        public readonly double EndMs;
        public readonly double Preutter;
        public readonly double Overlap;
        public readonly double TailIntrude;
        public readonly double TailOverlap;
        public readonly int Leading;
        public readonly bool PrevAdjacent;
        public readonly bool NextAdjacent;

        // Identity.
        public readonly string Phoneme;
        public readonly int Tone;
        public readonly int NoteIndex;

        // Time.
        public readonly UTempo[] Tempos;
        public readonly UTempo[] NoteTempos;
        public readonly double Tempo;
        public readonly double AdjustedTempo;

        // Resolved render arguments (classic).
        public readonly string Resampler;
        public Tuple<string, int?, string>[] Flags { get; private set; }
        public readonly string Suffix;
        public readonly string Suffix2;
        public float Volume { get; private set; }
        public readonly float Velocity;
        public float Modulation { get; private set; }
        public readonly bool Direct;
        public readonly int ToneShift;
        public readonly float Gender;
        public readonly float Breathiness;
        public readonly float Tension;
        public readonly float Voicing;
        public Vector2[] Envelope { get; private set; }

        // MOD+ inputs (raw values; the builder applies them).
        public readonly float VelRaw;
        public float ModpRaw { get; private set; }
        /// <summary>The per-phoneme values the expression graph drove, for display; null when it drove none.</summary>
        public IReadOnlyDictionary<string, float>? Driven { get; private set; }

        /// <summary>
        /// The value of each of the track's per-phoneme expressions, as <see cref="UPhoneme.GetExpression"/>
        /// resolves it. Only copied when the track has an expression graph.
        /// </summary>
        public readonly IReadOnlyDictionary<string, float>? Values;

        // Voicebank resources, stable per singer.
        public readonly UOto Oto;
        public readonly UOto Oto2;

        internal PhonemeSource(UPhoneme phoneme, int noteIndex, TimeAxis axis,
                int partPosition, UTrack track, UProject project,
                string trackResampler, bool xsyAvailable, IReadOnlyList<UExpressionDescriptor> flagExpressions,
                IReadOnlyList<UExpressionDescriptor>? graphExpressions) {
            Position = phoneme.position;
            Duration = phoneme.Duration;
            End = phoneme.End;
            PositionMs = phoneme.PositionMs;
            DurationMs = phoneme.DurationMs;
            EndMs = phoneme.EndMs;
            Preutter = phoneme.preutter;
            Overlap = phoneme.overlap;
            TailIntrude = phoneme.tailIntrude;
            TailOverlap = phoneme.tailOverlap;
            Leading = Math.Max(0, axis.TicksBetweenMsPos(PositionMs - phoneme.preutter, PositionMs));
            PrevAdjacent = phoneme.Prev != null && phoneme.Prev.End == phoneme.position;
            NextAdjacent = phoneme.Next != null && phoneme.End == phoneme.Next.position;

            UNote note = phoneme.Parent;
            Phoneme = phoneme.phoneme;
            Tone = note?.tone ?? 0;
            NoteIndex = noteIndex;
            int absStart = partPosition + phoneme.position;
            int absEnd = partPosition + phoneme.End;
            Tempos = axis.TemposBetweenTicks(absStart - Leading, absEnd);
            NoteTempos = axis.TemposBetweenTicks(absStart, absEnd);
            double fallbackBpm = project.tempos.Count > 0 ? project.tempos[0].bpm : 120;
            Tempo = NoteTempos.Length > 0 ? NoteTempos[0].bpm : fallbackBpm;

            double actualTickDuration = 0;
            for (int i = 0; i < NoteTempos.Length; i++) {
                int tempoStart = Math.Max(absStart, NoteTempos[i].position);
                int tempoEnd = i + 1 < NoteTempos.Length ? NoteTempos[i + 1].position : absEnd;
                int tempoLength = tempoEnd - tempoStart;
                actualTickDuration += (double)(tempoLength * (Tempo / NoteTempos[i].bpm));
            }
            AdjustedTempo = Duration / actualTickDuration * Tempo;

            int eng = (int)phoneme.GetExpression(project, track, Format.Ustx.ENG).Item1;
            Resampler = trackResampler;
            if (track.TryGetExpDescriptor(project, Format.Ustx.ENG, out var engDescriptor)
                && eng >= 0 && eng < engDescriptor.options.Length
                && !string.IsNullOrEmpty(engDescriptor.options[eng])) {
                Resampler = engDescriptor.options[eng];
            }
            Flags = UPhoneme.BuildResamplerFlags(flagExpressions, abbr => phoneme.GetExpression(project, track, abbr).Item1);
            string voiceColor = phoneme.GetVoiceColor(project, track);
            Suffix = track.Singer.Subbanks
                .FirstOrDefault(subbank => subbank.Color == voiceColor)?.Suffix ?? string.Empty;
            string targetColor = xsyAvailable ? phoneme.GetVoiceColor2(project, track) : null;
            if (!string.IsNullOrEmpty(targetColor)) {
                Suffix2 = track.Singer.Subbanks
                    .FirstOrDefault(subbank => subbank.Color == targetColor)?.Suffix ?? string.Empty;
            }
            Volume = phoneme.GetExpression(project, track, Format.Ustx.VOL).Item1 * 0.01f;
            float vel = phoneme.GetExpression(project, track, Format.Ustx.VEL).Item1;
            VelRaw = vel;
            Velocity = vel * 0.01f;
            Modulation = phoneme.GetExpression(project, track, Format.Ustx.MOD).Item1 * 0.01f;
            Direct = phoneme.GetExpression(project, track, Format.Ustx.DIR).Item1 == 1;
            ToneShift = (int)phoneme.GetExpression(project, track, Format.Ustx.SHFT).Item1;
            Gender = phoneme.GetExpression(project, track, Format.Ustx.GENC).Item1;
            Breathiness = phoneme.GetExpression(project, track, Format.Ustx.BREC).Item1;
            Tension = phoneme.GetExpression(project, track, Format.Ustx.TENC).Item1;
            Voicing = phoneme.GetExpression(project, track, Format.Ustx.VOIC).Item1;
            Envelope = phoneme.envelope.data.ToArray();
            // mod+ is an optional descriptor; the original code only resolved
            // the value when the descriptor existed, so an absent one means
            // "off" (0) rather than an error.
            bool hasModp = track.TryGetExpDescriptor(project, Format.Ustx.MODP, out _);
            ModpRaw = hasModp ? phoneme.GetExpression(project, track, Format.Ustx.MODP).Item1 : 0f;

            if (graphExpressions != null) {
                var values = new Dictionary<string, float>();
                foreach (var descriptor in graphExpressions) {
                    values[descriptor.abbr] = phoneme.GetExpression(project, track, descriptor.abbr).Item1;
                }
                Values = values;
            }

            Oto = phoneme.oto;
            if (Oto != null && !string.IsNullOrEmpty(targetColor)) {
                string basePhoneme = Oto.Phonetic ?? phoneme.phoneme;
                if (track.Singer.TryGetMappedOto(basePhoneme, note.tone, targetColor, out var secondaryOto)) {
                    Oto2 = secondaryOto;
                }
            }
        }

        internal PhonemeSource(NoteSource note, TimeAxis axis, int partPosition, string phoneme) {
            Position = note.Position;
            Duration = note.Duration;
            End = note.End;
            PositionMs = axis.TickPosToMsPos(partPosition + note.Position);
            EndMs = axis.TickPosToMsPos(partPosition + note.End);
            DurationMs = EndMs - PositionMs;
            Preutter = 0;
            Overlap = 0;
            TailIntrude = 0;
            TailOverlap = 0;
            Leading = 0;
            PrevAdjacent = false;
            NextAdjacent = false;

            Phoneme = phoneme;
            Tone = note.Tone;
            NoteIndex = note.Index;
            Tempos = axis.TemposBetweenTicks(partPosition + note.Position, partPosition + note.End);
            NoteTempos = Tempos;
            Tempo = Tempos.Length > 0 ? Tempos[0].bpm : 120;
            AdjustedTempo = Tempo;

            Resampler = null;
            Flags = Array.Empty<Tuple<string, int?, string>>();
            Suffix = string.Empty;
            Suffix2 = null;
            Volume = 1;
            Velocity = 1;
            Modulation = 0;
            Direct = false;
            ToneShift = 0;
            Envelope = Array.Empty<Vector2>();
            VelRaw = 100;
            ModpRaw = 0;
            Oto = null;
            Oto2 = null;
        }

        /// <summary>
        /// A copy with graph-driven values in place of the drawn ones, recomputing what they feed: volume, modulation,
        /// MOD+, the envelope's levels and the resampler flags. Unchanged values are computed as the snapshot did.
        /// </summary>
        internal PhonemeSource WithDriven(IReadOnlyDictionary<string, float> driven, PhraseSource source) {
            float Value(string abbr) => driven.TryGetValue(abbr, out var v) ? v : Values != null && Values.TryGetValue(abbr, out v) ? v : 0;
            var copy = (PhonemeSource)MemberwiseClone();
            copy.Driven = driven;
            if (driven.ContainsKey(Format.Ustx.VOL)) {
                copy.Volume = Value(Format.Ustx.VOL) * 0.01f;
            }
            if (driven.ContainsKey(Format.Ustx.MOD)) {
                copy.Modulation = Value(Format.Ustx.MOD) * 0.01f;
            }
            if (driven.ContainsKey(Format.Ustx.MODP)) {
                copy.ModpRaw = Value(Format.Ustx.MODP);
            }
            if (driven.ContainsKey(Format.Ustx.VOL) || driven.ContainsKey(Format.Ustx.ATK) || driven.ContainsKey(Format.Ustx.DEC)) {
                // The levels as UPhoneme.ValidateEnvelope sets them; the times don't depend on these values.
                float vol = Value(Format.Ustx.VOL);
                float atk = Value(Format.Ustx.ATK);
                float dec = Value(Format.Ustx.DEC);
                var envelope = Envelope.ToArray();
                envelope[1].Y = atk * vol / 100f;
                envelope[2].Y = vol;
                envelope[3].Y = vol * (1f - dec / 100f);
                copy.Envelope = envelope;
            }
            if (source.FlagExpressions.Any(d => driven.ContainsKey(d.abbr))) {
                copy.Flags = UPhoneme.BuildResamplerFlags(source.FlagExpressions, Value);
            }
            return copy;
        }
    }

    /// <summary>
    /// Everything the phrase build reads, copied off the live document on the
    /// UI thread. The builder consumes it on a background thread and never
    /// touches the document; the document keeps its back-reference slot
    /// (<see cref="UVoicePart.renderPhrases"/>) filled from the result.
    /// </summary>
    public sealed class PhraseSource {
        public readonly PartId PartId;
        public readonly DocRevision Revision;
        /// <summary>Monotonic per-part build generation; stale results are dropped.</summary>
        public readonly long Generation;

        public readonly int PartPosition;
        /// <summary>A clone of the project time axis; never mutated after handoff.</summary>
        public readonly TimeAxis Axis;
        public readonly double DefaultBpm;

        // Stable resources, not per-keystroke document state.
        public readonly USinger Singer;
        public readonly IRenderer Renderer;
        public readonly string Resampler;
        public readonly string Wavtool;
        public readonly ClassicSinger ClassicSinger;
        public readonly bool ModpSupported;

        public readonly NoteSource[] Notes;
        public readonly CurveSource[] Curves;
        /// <summary>The supported curve descriptors in document order.</summary>
        public readonly UExpressionDescriptor[] CurveDescriptors;
        public readonly bool XsyAvailable;
        public readonly int Resolution;
        /// <summary>The default value of every curve expression, for curves the part doesn't have.</summary>
        public readonly IReadOnlyDictionary<string, int> CurveDefaults;
        /// <summary>The track's expression graph; null when it has none.</summary>
        public readonly ExpressionGraph.ExpressionGraphProgram? ExpressionGraph;
        /// <summary>The part's masked curves, by abbreviation. Only set when the track has a graph.</summary>
        public readonly IReadOnlyDictionary<string, UMaskedRun[]>? MaskedCurves;
        /// <summary>The per-phoneme values graph inputs read. Only set when the track has a graph.</summary>
        public readonly ExpressionGraph.PhonemeAnchors? PhonemeAnchors;
        /// <summary>The track's expressions in flag order.</summary>
        public readonly UExpressionDescriptor[] FlagExpressions;
        /// <summary>The per-phoneme expressions a graph can drive, by abbreviation.</summary>
        public readonly IReadOnlyDictionary<string, UExpressionDescriptor> DrivablePhonemeExpressions =
            new Dictionary<string, UExpressionDescriptor>();


        public readonly PhonemeSource[] Phonemes;
        /// <summary>Half-open [start, end) index ranges into <see cref="Phonemes"/>.</summary>
        public readonly (int Start, int End)[] PhraseGroups;
        // Shared by graph contexts for this immutable snapshot; unused graphs pay no indexing cost.
        internal readonly Lazy<int[][]> PhraseNoteIndex;

        internal PhraseSource(
                PartId partId, DocRevision revision, long generation,
                UProject project, UTrack track, UVoicePart part,
                List<UPhoneme> phonemes, (int Start, int End)[] groups) {
            PartId = partId;
            Revision = revision;
            Generation = generation;
            PartPosition = part.position;
            Axis = project.timeAxis.Clone();
            DefaultBpm = project.tempos.Count > 0 ? project.tempos[0].bpm : 120;
            Singer = track.Singer;
            Renderer = track.RendererSettings.Renderer;
            Resampler = track.RendererSettings.resampler;
            Wavtool = track.RendererSettings.wavtool;
            ClassicSinger = Singer as ClassicSinger;
            ModpSupported = track.TryGetExpDescriptor(project, Format.Ustx.MODP, out var modp)
                && Renderer.SupportsExpression(modp);
            XsyAvailable = part.curves.Any(c => c.abbr == Format.Ustx.XSY);

            var noteIndexByNote = new Dictionary<UNote, int>();
            var notes = part.notes.ToList();
            for (int i = 0; i < notes.Count; i++) {
                noteIndexByNote[notes[i]] = i;
            }
            Notes = new NoteSource[notes.Count];
            for (int i = 0; i < notes.Count; i++) {
                var n = notes[i];
                Notes[i] = new NoteSource(i, n, Axis, part.position,
                    n.Prev != null ? noteIndexByNote[n.Prev] : -1,
                    n.Next != null ? noteIndexByNote[n.Next] : -1,
                    n.Extends != null ? noteIndexByNote[n.Extends] : -1);
            }
            // The supported project curve descriptors, in document order.
            CurveDescriptors = project.expressions.Values
                .Where(d => d.type == UExpressionType.Curve && Renderer.SupportsExpression(d))
                .ToArray();
            var curves = part.curves.Select(c => new CurveSource(c, (int)(c.descriptor?.defaultValue ?? 0))).ToList();
            foreach (var descriptor in CurveDescriptors.Where(track.IsHiFiUtauNoteCurve)) {
                var drawn = part.curves.FirstOrDefault(c => c.abbr == descriptor.abbr);
                var effective = CurveSource.FromHiFiUtauNoteValues(project, track, part, descriptor,
                    drawn?.xs ?? new List<int>(), drawn?.ys ?? new List<int>());
                if (effective != null) {
                    curves.RemoveAll(c => c.Abbr == descriptor.abbr);
                    curves.Add(effective);
                }
            }
            Curves = curves.ToArray();
            Resolution = project.resolution;
            CurveDefaults = project.expressions.Values
                .Where(d => d.type == UExpressionType.Curve)
                .ToDictionary(d => d.abbr, d => (int)d.defaultValue);
            ExpressionGraph = OpenUtau.Core.ExpressionGraph.ExpressionGraphProgram.ForTrack(project, track);
            FlagExpressions = UPhoneme.GetExpressionDescriptors(project, track).ToArray();
            List<UExpressionDescriptor>? graphExpressions = null;
            if (ExpressionGraph != null) {
                graphExpressions = FlagExpressions
                    .Where(d => d.type is UExpressionType.Numerical or UExpressionType.Options)
                    .ToList();
                MaskedCurves = part.maskedCurves
                    .GroupBy(c => c.abbr)
                    .ToDictionary(g => g.Key, g => g.First().runs.Select(r => r.Clone()).ToArray());
                DrivablePhonemeExpressions = graphExpressions
                    .Where(d => OpenUtau.Core.ExpressionGraph.GraphNodeTypes.CanDrivePhonemeExpression(d, Renderer))
                    .ToDictionary(d => d.abbr);
            }

            bool sine = Renderer is SineRenderer;
            if (sine) {
                var sinePhonemes = new List<PhonemeSource>();
                var phraseGroups = new List<(int Start, int End)>();
                int groupStart = 0;
                foreach (var note in Notes.Where(n => !n.OverlapError)) {
                    if (note.Extends == -1 && sinePhonemes.Count > groupStart) {
                        phraseGroups.Add((groupStart, sinePhonemes.Count));
                        groupStart = sinePhonemes.Count;
                    }
                    sinePhonemes.Add(new PhonemeSource(note, Axis, part.position, "sine"));
                }
                if (sinePhonemes.Count > groupStart) {
                    phraseGroups.Add((groupStart, sinePhonemes.Count));
                }
                Phonemes = sinePhonemes.ToArray();
                PhraseGroups = phraseGroups.ToArray();
            } else {
                Phonemes = new PhonemeSource[phonemes.Count];
                for (int i = 0; i < phonemes.Count; i++) {
                    var p = phonemes[i];
                    Phonemes[i] = new PhonemeSource(p,
                        p.Parent != null ? noteIndexByNote[p.Parent] : -1,
                        Axis, part.position, track, project, Resampler, XsyAvailable, FlagExpressions, graphExpressions);
                }
                PhraseGroups = groups;
            }
            PhraseNoteIndex = new Lazy<int[][]>(() => PhraseGroups
                .Select(g => PhraseNotes(g.Start, g.End).ToArray()).ToArray());
            if (!sine && ExpressionGraph != null) {
                // Options expressions are indices, not values; the graph neither reads nor drives them.
                var numerical = graphExpressions!.Where(d => d.type == UExpressionType.Numerical).Select(d => d.abbr);
                PhonemeAnchors = new ExpressionGraph.PhonemeAnchors(
                    Phonemes.Select(p => p.Position).ToArray(),
                    numerical.ToDictionary(abbr => abbr, abbr => Phonemes.Select(p => p.Values![abbr]).ToArray()));
            }
        }

        /// <summary>
        /// Copies the part's phrase-build inputs on the UI thread and groups the
        /// phonemes into phrases; the heavy build is deferred to
        /// <see cref="BuildPhrases"/>.
        /// </summary>
        public static PhraseSource FromPart(UProject project, UTrack track, UVoicePart part,
                long generation) {
            var phonemes = part.phonemes
                .Where(phoneme => !phoneme.Error)
                .ToList();
            var renderer = track.RendererSettings.Renderer;
            bool sine = renderer is SineRenderer;
            if (sine ? part.notes.Count == 0 : phonemes.Count == 0) {
                return null;
            }
            float maxMergeMs = Preferences.Default.MergePhrasesSec * 1000;
            var groups = new List<(int, int)>();
            if (!sine) {
                int start = 0;
                for (int i = 1; i < phonemes.Count; ++i) {
                    if (phonemes[i - 1].End == phonemes[i].position) {
                        continue;   // No gap: same phrase
                    }
                    // A gap normally starts a new phrase, but the renderer may ask to keep
                    // adjacent phrases together when their padded audio would overlap
                    // (e.g. DiffSinger input padding). The merged phrase is capped so a run
                    // of short gaps cannot chain into one huge render unit.
                    bool merge = renderer.ShouldMergePhrases(project, track, phonemes[i - 1], phonemes[i])
                        && (maxMergeMs <= 0 || phonemes[i].EndMs - phonemes[start].PositionMs <= maxMergeMs);
                    if (!merge) {
                        groups.Add((start, i));
                        start = i;
                    }
                }
                groups.Add((start, phonemes.Count));
            }
            return new PhraseSource(
                part.Id,
                DocManager.Inst.Revision,
                generation, project, track, part, phonemes,
                groups.Select(g => (g.Item1, g.Item2)).ToArray());
        }

        // The musical notes of a phrase, including extension notes but not pitch-context neighbors.
        internal List<int> PhraseNotes(int start, int end) {
            var result = new List<int> { Phonemes[start].NoteIndex };
            int last = Phonemes[end - 1].NoteIndex;
            while (Notes[last].Next != -1 && Notes[Notes[last].Next].Extends != -1) {
                last = Notes[last].Next;
            }
            while (result.Last() != last) {
                result.Add(Notes[result.Last()].Next);
            }
            int tail = result.Last();
            int next = Notes[tail].Next;
            while (next != -1 && Notes[next].Extends == tail) {
                result.Add(next);
                next = Notes[next].Next;
            }
            return result;
        }

        public RenderPhrase[] BuildPhrases() {
            var phonemes = DrivenPhonemes();
            var phrases = new RenderPhrase[PhraseGroups.Length];
            for (int i = 0; i < PhraseGroups.Length; ++i) {
                phrases[i] = new RenderPhrase(this, phonemes, PhraseGroups[i].Start, PhraseGroups[i].End);
            }
            return phrases;
        }

        /// <summary>
        /// The phonemes with the graph's per-phoneme outputs applied. The graph runs once over the whole part,
        /// reading each phoneme's value at its own position, so no value is ever resampled.
        /// </summary>
        PhonemeSource[] DrivenPhonemes() {
            if (ExpressionGraph == null || ExpressionGraph.PhonemeOutputs.Count == 0) {
                return Phonemes;
            }
            var outputs = ExpressionGraph.EvaluatePhonemes(new ExpressionGraph.GraphContext(this))
                .Where(kv => DrivablePhonemeExpressions.ContainsKey(kv.Key))
                .ToList();
            if (outputs.Count == 0) {
                return Phonemes;
            }
            var result = new PhonemeSource[Phonemes.Length];
            for (int i = 0; i < result.Length; ++i) {
                var driven = new Dictionary<string, float>();
                foreach (var (abbr, values) in outputs) {
                    // Kept within the range the value could be set in.
                    var descriptor = DrivablePhonemeExpressions[abbr];
                    driven[abbr] = Math.Clamp(values[i], descriptor.min, descriptor.max);
                }
                result[i] = Phonemes[i].WithDriven(driven, this);
            }
            return result;
        }
    }
}
