using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenUtau.Api;
using OpenUtau.Core.ExpressionGraph;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Doc {
    /// <summary>
    /// Bridge projecting mutable <see cref="UProject"/> trees into immutable
    /// <see cref="ProjectDoc"/> snapshots with structural sharing.
    /// </summary>
    public static class MutableProjectBridge {
        public static ProjectDoc FromMutable(UProject project, ProjectDoc? previous = null) {
            ArgumentNullException.ThrowIfNull(project);

            if (previous != null && previous.Id != project.Id) {
                previous = null;
            }

            bool headerSame = previous != null &&
                previous.Id == project.Id &&
                previous.Name == (project.name ?? string.Empty) &&
                previous.Comment == (project.comment ?? string.Empty) &&
                previous.OutputDir == (project.outputDir ?? string.Empty) &&
                previous.CacheDir == (project.cacheDir ?? string.Empty) &&
                previous.FilePath == (project.FilePath ?? string.Empty) &&
                previous.Saved == project.Saved &&
                previous.Key == project.key &&
                previous.ExpPrimary == project.expPrimary &&
                previous.ExpSecondary == project.expSecondary;

            int selLen = project.expSelectors?.Length ?? 0;
            bool selectorsSame = previous != null && previous.ExpSelectors.Length == selLen;
            if (selectorsSame && previous != null) {
                for (int i = 0; i < selLen; i++) {
                    if (previous.ExpSelectors[i] != project.expSelectors![i]) {
                        selectorsSame = false;
                        break;
                    }
                }
            }
            var expSelectors = selectorsSame && previous != null
                ? previous.ExpSelectors
                : (selLen > 0 ? ImmutableArray.Create(project.expSelectors!) : ImmutableArray<string>.Empty);

            var expressions = ProjectExpressions(project.expressions, previous?.Expressions, out bool expressionsSame);
            var expressionGraphs = ProjectExpressionGraphs(project.expressionGraphs, previous?.ExpressionGraphs, out bool exprGraphsSame);
            var defaultGraphs = ProjectStringDict(project.defaultExpressionGraphs, previous?.DefaultExpressionGraphs, out bool graphsSame);

            var timeAxis = FromMutable(project, previous?.TimeAxis);
            bool timeAxisSame = previous != null && ReferenceEquals(timeAxis, previous.TimeAxis);

            int trackCount = project.tracks?.Count ?? 0;
            bool tracksSame = previous != null && previous.Tracks.Length == trackCount;
            var trackBuilder = ImmutableArray.CreateBuilder<TrackDoc>(trackCount);
            for (int i = 0; i < trackCount; i++) {
                var uTrack = project.tracks![i];
                TrackDoc? prevTrack = null;
                previous?.TryGetTrack(uTrack.Id, out prevTrack);
                var nextTrack = FromMutable(uTrack, i, prevTrack);
                trackBuilder.Add(nextTrack);
                if (tracksSame && (previous == null || !ReferenceEquals(nextTrack, previous.Tracks[i]))) {
                    tracksSame = false;
                }
            }
            var tracks = tracksSame && previous != null ? previous.Tracks : trackBuilder.MoveToImmutable();

            int partCount = project.parts?.Count ?? 0;
            bool partsSame = previous != null && previous.Parts.Length == partCount;
            var partBuilder = ImmutableArray.CreateBuilder<PartDoc>(partCount);
            for (int i = 0; i < partCount; i++) {
                var uPart = project.parts![i];
                PartDoc? prevPart = null;
                previous?.TryGetPart(uPart.Id, out prevPart);
                var nextPart = FromMutable(uPart, prevPart);
                partBuilder.Add(nextPart);
                if (partsSame && (previous == null || !ReferenceEquals(nextPart, previous.Parts[i]))) {
                    partsSame = false;
                }
            }
            var parts = partsSame && previous != null ? previous.Parts : partBuilder.MoveToImmutable();

            if (headerSame && selectorsSame && expressionsSame && exprGraphsSame && graphsSame &&
                timeAxisSame && tracksSame && partsSame && previous != null) {
                return previous;
            }

            var next = new ProjectDoc(
                project.Id,
                project.name ?? string.Empty,
                project.comment ?? string.Empty,
                project.outputDir ?? string.Empty,
                project.cacheDir ?? string.Empty,
                project.FilePath ?? string.Empty,
                project.Saved,
                project.key,
                project.expPrimary,
                project.expSecondary,
                expSelectors,
                expressions,
                expressionGraphs,
                defaultGraphs,
                timeAxis,
                tracks,
                parts);

            if (previous != null) {
                next.CarryIndexCachesFrom(previous, tracksSame, partsSame);
            }
            return next;
        }

        private static TimeAxisDoc FromMutable(UProject project, TimeAxisDoc? previous) {
            var sigs = project.timeSignatures;
            var tempos = project.tempos;
            if (previous != null && TimeAxisEquals(previous, project.resolution, sigs, tempos)) {
                return previous;
            }

            var sigBuilder = ImmutableArray.CreateBuilder<TimeSignaturePoint>(sigs?.Count ?? 0);
            if (sigs != null) {
                for (int i = 0; i < sigs.Count; i++) {
                    var s = sigs[i];
                    sigBuilder.Add(new TimeSignaturePoint(s.barPosition, s.beatPerBar, s.beatUnit));
                }
                if (sigBuilder.Count > 1) {
                    sigBuilder.Sort(static (a, b) => a.BarPosition.CompareTo(b.BarPosition));
                }
            }
            var tempoBuilder = ImmutableArray.CreateBuilder<TempoPoint>(tempos?.Count ?? 0);
            if (tempos != null) {
                for (int i = 0; i < tempos.Count; i++) {
                    var t = tempos[i];
                    tempoBuilder.Add(new TempoPoint(t.position, t.bpm));
                }
                if (tempoBuilder.Count > 1) {
                    tempoBuilder.Sort(static (a, b) => a.Position.CompareTo(b.Position));
                }
            }
            var sortedSigs = sigBuilder.MoveToImmutable();
            var sortedTempos = tempoBuilder.MoveToImmutable();
            if (previous != null && TimeAxisEquals(previous, project.resolution, sortedSigs, sortedTempos)) {
                return previous;
            }
            return TimeAxisDoc.Create(project.resolution, sortedSigs, sortedTempos);
        }

        private static bool TimeAxisEquals(
                TimeAxisDoc doc,
                int resolution,
                ImmutableArray<TimeSignaturePoint> sigs,
                ImmutableArray<TempoPoint> tempos) {
            if (doc.Resolution != resolution || doc.TimeSignatures.Length != sigs.Length || doc.Tempos.Length != tempos.Length) {
                return false;
            }
            for (int i = 0; i < sigs.Length; i++) {
                if (doc.TimeSignatures[i] != sigs[i]) {
                    return false;
                }
            }
            for (int i = 0; i < tempos.Length; i++) {
                if (doc.Tempos[i] != tempos[i]) {
                    return false;
                }
            }
            return true;
        }

        private static bool TimeAxisEquals(TimeAxisDoc doc, int resolution, IReadOnlyList<UTimeSignature>? sigs, IReadOnlyList<UTempo>? tempos) {
            if (doc.Resolution != resolution || doc.TimeSignatures.Length != (sigs?.Count ?? 0) || doc.Tempos.Length != (tempos?.Count ?? 0)) {
                return false;
            }
            for (int i = 0; i < doc.TimeSignatures.Length; i++) {
                var a = doc.TimeSignatures[i];
                var b = sigs![i];
                if (a.BarPosition != b.barPosition || a.BeatPerBar != b.beatPerBar || a.BeatUnit != b.beatUnit) {
                    return false;
                }
            }
            for (int i = 0; i < doc.Tempos.Length; i++) {
                var a = doc.Tempos[i];
                var b = tempos![i];
                if (a.Position != b.position || a.Bpm != b.bpm) {
                    return false;
                }
            }
            return true;
        }

        public static TrackDoc FromMutable(UTrack track, int trackNo, TrackDoc? previous = null) {
            string? singerId = track.Singer?.Id ?? track.singer;
            string? phonemizerName = track.Phonemizer?.Id ?? track.phonemizer;
            var renderSettings = track.RendererSettings == null
                ? RenderSettingsDoc.Empty
                : new RenderSettingsDoc(
                    track.RendererSettings.renderer,
                    track.RendererSettings.resampler,
                    track.RendererSettings.wavtool,
                    track.RendererSettings.rendererSettings is { Count: > 0 }
                        ? ImmutableDictionary.CreateRange(track.RendererSettings.rendererSettings)
                        : null);
            var mixFx = FromMutable(track.MixFx);

            if (previous != null && TrackEquals(previous, track, trackNo, singerId, phonemizerName, renderSettings, mixFx)) {
                return previous;
            }

            int expCount = track.TrackExpressions?.Count ?? 0;
            var expBuilder = ImmutableArray.CreateBuilder<ExpressionDescriptorDoc>(expCount);
            for (int i = 0; i < expCount; i++) {
                var prevExp = previous != null && i < previous.TrackExpressions.Length ? previous.TrackExpressions[i] : null;
                expBuilder.Add(FromMutable(track.TrackExpressions![i], prevExp));
            }
            var vcNames = track.VoiceColorNames != null && track.VoiceColorNames.Length > 0
                ? ImmutableArray.Create(track.VoiceColorNames)
                : ImmutableArray<string>.Empty;

            return new TrackDoc(
                track.Id, trackNo, track.TrackName ?? string.Empty, track.TrackColor ?? string.Empty,
                singerId, phonemizerName, renderSettings,
                track.Mute, track.Solo, track.Muted, track.Volume, track.Pan,
                mixFx, expBuilder.MoveToImmutable(), track.ExpressionGraph, vcNames);
        }

        private static bool TrackEquals(TrackDoc doc, UTrack track, int trackNo, string? singerId, string? phonemizerName, RenderSettingsDoc renderSettings, MixFxDoc? mixFx) {
            if (doc.Id != track.Id || doc.TrackNo != trackNo ||
                doc.TrackName != (track.TrackName ?? string.Empty) || doc.TrackColor != (track.TrackColor ?? string.Empty) ||
                doc.SingerId != singerId || doc.PhonemizerName != phonemizerName ||
                !doc.RendererSettings.Equals(renderSettings) ||
                doc.Mute != track.Mute || doc.Solo != track.Solo || doc.Muted != track.Muted ||
                doc.Volume != track.Volume || doc.Pan != track.Pan ||
                !Equals(doc.MixFx, mixFx) || doc.ExpressionGraph != track.ExpressionGraph) {
                return false;
            }
            int expCount = track.TrackExpressions?.Count ?? 0;
            if (doc.TrackExpressions.Length != expCount) {
                return false;
            }
            for (int i = 0; i < expCount; i++) {
                if (!ExpressionDescriptorEquals(doc.TrackExpressions[i], track.TrackExpressions![i])) {
                    return false;
                }
            }
            int vcLen = track.VoiceColorNames?.Length ?? 0;
            if (doc.VoiceColorNames.Length != vcLen) {
                return false;
            }
            for (int i = 0; i < vcLen; i++) {
                if (doc.VoiceColorNames[i] != track.VoiceColorNames![i]) {
                    return false;
                }
            }
            return true;
        }

        public static MixFxDoc? FromMutable(UMixFx? fx) {
            if (fx == null) {
                return null;
            }
            return new MixFxDoc(
                fx.Enabled, fx.EqEnabled, fx.CompEnabled, fx.ReverbEnabled,
                fx.EqPreset ?? string.Empty, fx.CompPreset ?? string.Empty, fx.ReverbPreset ?? string.Empty,
                fx.EqLowDb, fx.EqMidFreq, fx.EqMidDb, fx.EqHighDb,
                fx.CompThresholdDb, fx.CompRatio, fx.CompMakeupDb,
                fx.ReverbSize, fx.ReverbDamp, fx.ReverbWet, fx.ReverbPreDelayMs);
        }

        public static PartDoc FromMutable(UPart part, PartDoc? previous = null) {
            return part switch {
                UVoicePart vp => FromMutable(vp, previous as VoicePartDoc),
                UWavePart wp => FromMutable(wp, previous as WavePartDoc),
                _ => throw new NotSupportedException($"Unsupported part type: {part.GetType().FullName}"),
            };
        }

        private static bool PartHeaderEquals(PartDoc doc, UPart part) {
            return doc.Id == part.Id &&
                doc.Name == (part.name ?? string.Empty) &&
                doc.Comment == (part.comment ?? string.Empty) &&
                doc.TrackNo == part.trackNo &&
                doc.Position == part.position &&
                doc.Duration == part.Duration;
        }

        private static VoicePartDoc FromMutable(UVoicePart part, VoicePartDoc? previous) {
            bool headerSame = previous != null && PartHeaderEquals(previous, part);

            bool notesSame = previous != null && previous.Notes.Length == part.notes.Count;
            if (notesSame && previous != null) {
                int idx = 0;
                foreach (var n in part.notes) {
                    if (!NoteEquals(previous.Notes[idx], n)) {
                        notesSame = false;
                        break;
                    }
                    idx++;
                }
            }

            ImmutableArray<NoteDoc> notes;
            if (notesSame && previous != null) {
                notes = previous.Notes;
            } else {
                Dictionary<Guid, NoteDoc>? prevNoteMap = null;
                if (previous != null && previous.Notes.Length > 0) {
                    prevNoteMap = new Dictionary<Guid, NoteDoc>(previous.Notes.Length);
                    for (int i = 0; i < previous.Notes.Length; i++) {
                        prevNoteMap[previous.Notes[i].Id] = previous.Notes[i];
                    }
                }
                var noteBuilder = ImmutableArray.CreateBuilder<NoteDoc>(part.notes.Count);
                foreach (var n in part.notes) {
                    NoteDoc? prevNote = null;
                    prevNoteMap?.TryGetValue(n.Id, out prevNote);
                    noteBuilder.Add(FromMutable(n, prevNote));
                }
                notes = noteBuilder.MoveToImmutable();
            }

            int curveCount = part.curves?.Count ?? 0;
            bool curvesSame = previous != null && previous.Curves.Length == curveCount;
            if (curvesSame && previous != null) {
                for (int i = 0; i < curveCount; i++) {
                    if (!CurveEquals(previous.Curves[i], part.curves![i])) {
                        curvesSame = false;
                        break;
                    }
                }
            }
            ImmutableArray<CurveDoc> curves;
            if (curvesSame && previous != null) {
                curves = previous.Curves;
            } else {
                var curveBuilder = ImmutableArray.CreateBuilder<CurveDoc>(curveCount);
                for (int i = 0; i < curveCount; i++) {
                    var c = part.curves![i];
                    curveBuilder.Add(FromMutable(c, previous?.FindCurve(c.abbr)));
                }
                curves = curveBuilder.MoveToImmutable();
            }

            int maskedCount = part.maskedCurves?.Count ?? 0;
            bool maskedSame = previous != null && previous.MaskedCurves.Length == maskedCount;
            if (maskedSame && previous != null) {
                for (int i = 0; i < maskedCount; i++) {
                    if (!MaskedCurveEquals(previous.MaskedCurves[i], part.maskedCurves![i])) {
                        maskedSame = false;
                        break;
                    }
                }
            }
            ImmutableArray<MaskedCurveDoc> maskedCurves;
            if (maskedSame && previous != null) {
                maskedCurves = previous.MaskedCurves;
            } else {
                var maskedBuilder = ImmutableArray.CreateBuilder<MaskedCurveDoc>(maskedCount);
                for (int i = 0; i < maskedCount; i++) {
                    var mc = part.maskedCurves![i];
                    maskedBuilder.Add(FromMutable(mc, previous?.FindMaskedCurve(mc.abbr)));
                }
                maskedCurves = maskedBuilder.MoveToImmutable();
            }

            if (headerSame && notesSame && curvesSame && maskedSame && previous != null) {
                return previous;
            }

            return new VoicePartDoc(
                part.Id, part.name ?? string.Empty, part.comment ?? string.Empty,
                part.trackNo, part.position, part.Duration,
                notes, curves, maskedCurves);
        }

        private static WavePartDoc FromMutable(UWavePart part, WavePartDoc? previous) {
            if (previous != null &&
                PartHeaderEquals(previous, part) &&
                previous.FilePath == (part.FilePath ?? string.Empty) &&
                previous.RelativePath == (part.relativePath ?? string.Empty) &&
                previous.FileDurationMs == part.fileDurationMs &&
                previous.Skip == part.skip &&
                previous.Trim == part.trim &&
                previous.FadeIn == part.fadein &&
                previous.FadeOut == part.fadeout) {
                return previous;
            }
            return new WavePartDoc(
                part.Id, part.name ?? string.Empty, part.comment ?? string.Empty,
                part.trackNo, part.position, part.Duration,
                part.FilePath ?? string.Empty, part.relativePath ?? string.Empty,
                part.fileDurationMs, part.skip, part.trim, part.fadein, part.fadeout);
        }

        internal static NoteDoc FromMutable(UNote note, NoteDoc? previous = null) {
            if (previous != null && NoteEquals(previous, note)) {
                return previous;
            }
            var pitch = FromMutable(note.pitch, previous?.Pitch);
            var vibrato = FromMutable(note.vibrato);

            var exps = note.phonemeExpressions;
            var expBuilder = ImmutableArray.CreateBuilder<NoteExpressionDoc>(exps?.Count ?? 0);
            if (exps != null) {
                for (int i = 0; i < exps.Count; i++) {
                    var e = exps[i];
                    expBuilder.Add(new NoteExpressionDoc(e.index, e.abbr ?? string.Empty, e.value));
                }
            }
            var overrides = note.phonemeOverrides;
            var ovBuilder = ImmutableArray.CreateBuilder<PhonemeOverrideDoc>(overrides?.Count ?? 0);
            if (overrides != null) {
                for (int i = 0; i < overrides.Count; i++) {
                    var o = overrides[i];
                    ovBuilder.Add(new PhonemeOverrideDoc(
                        o.index, o.phoneme, o.offset,
                        o.preutterDelta, o.overlapDelta,
                        o.attackTimeDelta, o.releaseTimeDelta));
                }
            }

            return new NoteDoc(
                note.Id, note.position, note.duration, note.tone, note.tuning,
                note.lyric ?? string.Empty, pitch, vibrato, note.PhonemizerOverride,
                expBuilder.MoveToImmutable(), ovBuilder.MoveToImmutable());
        }

        private static bool NoteEquals(NoteDoc doc, UNote note) {
            if (doc.Id != note.Id || doc.Position != note.position || doc.Duration != note.duration ||
                doc.Tone != note.tone || doc.Tuning != note.tuning ||
                doc.Lyric != (note.lyric ?? string.Empty) || doc.PhonemizerOverride != note.PhonemizerOverride ||
                !doc.Vibrato.Equals(FromMutable(note.vibrato)) || !PitchEquals(doc.Pitch, note.pitch)) {
                return false;
            }
            int expCount = note.phonemeExpressions?.Count ?? 0;
            if (doc.PhonemeExpressions.Length != expCount) {
                return false;
            }
            for (int i = 0; i < expCount; i++) {
                var a = doc.PhonemeExpressions[i];
                var b = note.phonemeExpressions![i];
                if (a.Index != b.index || a.Abbr != (b.abbr ?? string.Empty) || a.Value != b.value) {
                    return false;
                }
            }
            int ovCount = note.phonemeOverrides?.Count ?? 0;
            if (doc.PhonemeOverrides.Length != ovCount) {
                return false;
            }
            for (int i = 0; i < ovCount; i++) {
                var a = doc.PhonemeOverrides[i];
                var b = note.phonemeOverrides![i];
                if (a.Index != b.index || a.Phoneme != b.phoneme || a.Offset != b.offset ||
                    a.PreutterDelta != b.preutterDelta || a.OverlapDelta != b.overlapDelta ||
                    a.AttackTimeDelta != b.attackTimeDelta || a.ReleaseTimeDelta != b.releaseTimeDelta) {
                    return false;
                }
            }
            return true;
        }

        private static VibratoDoc FromMutable(UVibrato? v) {
            return v == null ? default : new VibratoDoc(v.length, v.period, v.depth, v.@in, v.@out, v.shift, v.drift, v.volLink);
        }

        private static PitchDoc FromMutable(UPitch? pitch, PitchDoc? previous) {
            if (pitch == null) {
                return PitchDoc.Empty;
            }
            if (previous != null && PitchEquals(previous, pitch)) {
                return previous;
            }
            var data = pitch.data;
            var builder = ImmutableArray.CreateBuilder<PitchPointDoc>(data?.Count ?? 0);
            if (data != null) {
                for (int i = 0; i < data.Count; i++) {
                    var p = data[i];
                    builder.Add(new PitchPointDoc(p.X, p.Y, p.shape));
                }
            }
            return new PitchDoc(builder.MoveToImmutable(), pitch.snapFirst);
        }

        private static bool PitchEquals(PitchDoc doc, UPitch? pitch) {
            if (pitch == null) {
                return doc.Data.Length == 0 && doc.SnapFirst;
            }
            int count = pitch.data?.Count ?? 0;
            if (doc.SnapFirst != pitch.snapFirst || doc.Data.Length != count) {
                return false;
            }
            for (int i = 0; i < count; i++) {
                var a = doc.Data[i];
                var b = pitch.data![i];
                if (a.X != b.X || a.Y != b.Y || a.Shape != b.shape) {
                    return false;
                }
            }
            return true;
        }

        internal static CurveDoc FromMutable(UCurve curve, CurveDoc? previous = null) {
            if (previous != null && CurveEquals(previous, curve)) {
                return previous;
            }
            var xs = curve.xs != null && curve.xs.Count > 0 ? ImmutableArray.CreateRange(curve.xs) : ImmutableArray<int>.Empty;
            var ys = curve.ys != null && curve.ys.Count > 0 ? ImmutableArray.CreateRange(curve.ys) : ImmutableArray<int>.Empty;
            var realXs = curve.realXs != null && curve.realXs.Count > 0 ? ImmutableArray.CreateRange(curve.realXs) : default;
            var realYs = curve.realYs != null && curve.realYs.Count > 0 ? ImmutableArray.CreateRange(curve.realYs) : default;
            return new CurveDoc(curve.abbr ?? string.Empty, xs, ys, realXs, realYs);
        }

        private static bool CurveEquals(CurveDoc doc, UCurve curve) {
            if (doc.Abbr != (curve.abbr ?? string.Empty)) {
                return false;
            }
            int xCount = curve.xs?.Count ?? 0;
            int yCount = curve.ys?.Count ?? 0;
            if (doc.Xs.Length != xCount || doc.Ys.Length != yCount) {
                return false;
            }
            if (xCount > 0 && !doc.Xs.AsSpan().SequenceEqual(CollectionsMarshal.AsSpan(curve.xs))) {
                return false;
            }
            if (yCount > 0 && !doc.Ys.AsSpan().SequenceEqual(CollectionsMarshal.AsSpan(curve.ys))) {
                return false;
            }
            int rxCount = curve.realXs?.Count ?? 0;
            int ryCount = curve.realYs?.Count ?? 0;
            int docRxCount = doc.RealXs.IsDefault ? 0 : doc.RealXs.Length;
            int docRyCount = doc.RealYs.IsDefault ? 0 : doc.RealYs.Length;
            if (docRxCount != rxCount || docRyCount != ryCount) {
                return false;
            }
            if (rxCount > 0 && !doc.RealXs.AsSpan().SequenceEqual(CollectionsMarshal.AsSpan(curve.realXs))) {
                return false;
            }
            if (ryCount > 0 && !doc.RealYs.AsSpan().SequenceEqual(CollectionsMarshal.AsSpan(curve.realYs))) {
                return false;
            }
            return true;
        }

        internal static MaskedCurveDoc FromMutable(UMaskedCurve curve, MaskedCurveDoc? previous = null) {
            if (previous != null && MaskedCurveEquals(previous, curve)) {
                return previous;
            }
            var runs = curve.runs;
            var builder = ImmutableArray.CreateBuilder<MaskedRunDoc>(runs?.Count ?? 0);
            if (runs != null) {
                for (int i = 0; i < runs.Count; i++) {
                    var r = runs[i];
                    var prevRun = previous != null && i < previous.Runs.Length ? previous.Runs[i] : null;
                    if (prevRun != null && MaskedRunEquals(prevRun, r)) {
                        builder.Add(prevRun);
                    } else {
                        var ys = r.ys != null && r.ys.Length > 0 ? ImmutableArray.Create(r.ys) : ImmutableArray<float>.Empty;
                        builder.Add(new MaskedRunDoc(r.x, ys));
                    }
                }
            }
            return new MaskedCurveDoc(curve.abbr ?? string.Empty, builder.MoveToImmutable());
        }

        private static bool MaskedRunEquals(MaskedRunDoc doc, UMaskedRun run) {
            int len = run.ys?.Length ?? 0;
            return doc.X == run.x && doc.Ys.Length == len && (len == 0 || doc.Ys.AsSpan().SequenceEqual(run.ys.AsSpan()));
        }

        private static bool MaskedCurveEquals(MaskedCurveDoc doc, UMaskedCurve curve) {
            int count = curve.runs?.Count ?? 0;
            if (doc.Abbr != (curve.abbr ?? string.Empty) || doc.Runs.Length != count) {
                return false;
            }
            for (int i = 0; i < count; i++) {
                if (!MaskedRunEquals(doc.Runs[i], curve.runs![i])) {
                    return false;
                }
            }
            return true;
        }

        internal static ExpressionDescriptorDoc FromMutable(UExpressionDescriptor d, ExpressionDescriptorDoc? previous = null) {
            if (previous != null && ExpressionDescriptorEquals(previous, d)) {
                return previous;
            }
            var opts = d.options != null && d.options.Length > 0 ? ImmutableArray.Create(d.options) : ImmutableArray<string>.Empty;
            return new ExpressionDescriptorDoc(
                d.name ?? string.Empty, d.abbr ?? string.Empty, d.type,
                d.min, d.max, d.defaultValue, d.CustomDefaultValue,
                d.isFlag, d.flag, opts, d.skipOutputIfDefault);
        }

        private static bool ExpressionDescriptorEquals(ExpressionDescriptorDoc doc, UExpressionDescriptor? d) {
            if (d == null ||
                doc.Name != (d.name ?? string.Empty) || doc.Abbr != (d.abbr ?? string.Empty) ||
                doc.Type != d.type || doc.Min != d.min || doc.Max != d.max ||
                doc.DefaultValue != d.defaultValue || doc.CustomDefaultValue != d.CustomDefaultValue ||
                doc.IsFlag != d.isFlag || doc.Flag != d.flag ||
                doc.SkipOutputIfDefault != d.skipOutputIfDefault) {
                return false;
            }
            int optLen = d.options?.Length ?? 0;
            if (doc.Options.Length != optLen) {
                return false;
            }
            for (int i = 0; i < optLen; i++) {
                if (doc.Options[i] != d.options![i]) {
                    return false;
                }
            }
            return true;
        }

        private static ImmutableArray<KeyValuePair<string, ExpressionDescriptorDoc>> ProjectExpressions(
                Dictionary<string, UExpressionDescriptor>? source,
                ImmutableArray<KeyValuePair<string, ExpressionDescriptorDoc>>? previous,
                out bool same) {
            int count = source?.Count ?? 0;
            if (previous.HasValue && previous.Value.Length == count) {
                bool allSame = true;
                if (source != null) {
                    int idx = 0;
                    foreach (var kv in source) {
                        var prev = previous.Value[idx++];
                        if (prev.Key != kv.Key || !ExpressionDescriptorEquals(prev.Value, kv.Value)) {
                            allSame = false;
                            break;
                        }
                    }
                }
                if (allSame) {
                    same = true;
                    return previous.Value;
                }
            }
            same = false;
            if (source == null || source.Count == 0) {
                return ImmutableArray<KeyValuePair<string, ExpressionDescriptorDoc>>.Empty;
            }
            Dictionary<string, ExpressionDescriptorDoc>? prevMap = null;
            if (previous.HasValue && previous.Value.Length > 0) {
                prevMap = new Dictionary<string, ExpressionDescriptorDoc>(previous.Value.Length);
                for (int i = 0; i < previous.Value.Length; i++) {
                    prevMap[previous.Value[i].Key] = previous.Value[i].Value;
                }
            }
            var builder = ImmutableArray.CreateBuilder<KeyValuePair<string, ExpressionDescriptorDoc>>(count);
            foreach (var kv in source) {
                ExpressionDescriptorDoc? prevDesc = null;
                prevMap?.TryGetValue(kv.Key, out prevDesc);
                builder.Add(new KeyValuePair<string, ExpressionDescriptorDoc>(kv.Key, FromMutable(kv.Value, prevDesc)));
            }
            return builder.MoveToImmutable();
        }

        private static ImmutableArray<ExpressionGraphDoc> ProjectExpressionGraphs(
                List<UExpressionGraph>? source,
                ImmutableArray<ExpressionGraphDoc>? previous,
                out bool same) {
            int count = source?.Count ?? 0;
            if (count == 0) {
                same = previous.HasValue && previous.Value.Length == 0;
                return ImmutableArray<ExpressionGraphDoc>.Empty;
            }
            if (previous.HasValue && previous.Value.Length == count) {
                bool allSame = true;
                for (int i = 0; i < count; i++) {
                    if (!ExpressionGraphEquals(previous.Value[i], source![i])) {
                        allSame = false;
                        break;
                    }
                }
                if (allSame) {
                    same = true;
                    return previous.Value;
                }
            }
            same = false;
            var builder = ImmutableArray.CreateBuilder<ExpressionGraphDoc>(count);
            for (int i = 0; i < count; i++) {
                var prev = previous.HasValue && i < previous.Value.Length ? previous.Value[i] : null;
                builder.Add(FromMutable(source![i], prev));
            }
            return builder.MoveToImmutable();
        }

        internal static ExpressionGraphDoc FromMutable(UExpressionGraph g, ExpressionGraphDoc? previous = null) {
            if (previous != null && ExpressionGraphEquals(previous, g)) {
                return previous;
            }
            var nodeBuilder = ImmutableArray.CreateBuilder<GraphNodeDoc>(g.nodes?.Count ?? 0);
            if (g.nodes != null) {
                for (int i = 0; i < g.nodes.Count; i++) {
                    var n = g.nodes[i];
                    var parameters = n.parameters != null && n.parameters.Count > 0
                        ? n.parameters.ToImmutableDictionary()
                        : ImmutableDictionary<string, string>.Empty;
                    nodeBuilder.Add(new GraphNodeDoc(n.id, n.type, parameters, n.x, n.y));
                }
            }
            var linkBuilder = ImmutableArray.CreateBuilder<GraphLinkDoc>(g.links?.Count ?? 0);
            if (g.links != null) {
                for (int i = 0; i < g.links.Count; i++) {
                    var l = g.links[i];
                    linkBuilder.Add(new GraphLinkDoc(l.from, l.fromPort, l.to, l.toPort));
                }
            }
            return new ExpressionGraphDoc(
                g.id ?? string.Empty,
                g.name,
                g.renderer,
                g.preferredPitchCurve,
                nodeBuilder.MoveToImmutable(),
                linkBuilder.MoveToImmutable());
        }

        private static bool ExpressionGraphEquals(ExpressionGraphDoc doc, UExpressionGraph g) {
            if (doc.Id != (g.id ?? string.Empty) ||
                doc.Name != g.name ||
                doc.Renderer != g.renderer ||
                doc.PreferredPitchCurve != g.preferredPitchCurve) {
                return false;
            }
            int nodeCount = g.nodes?.Count ?? 0;
            if (doc.Nodes.Length != nodeCount) {
                return false;
            }
            for (int i = 0; i < nodeCount; i++) {
                var a = doc.Nodes[i];
                var b = g.nodes![i];
                if (a.Id != b.id || a.Type != b.type || a.X != b.x || a.Y != b.y) {
                    return false;
                }
                int paramCount = b.parameters?.Count ?? 0;
                if (a.Parameters.Count != paramCount) {
                    return false;
                }
                if (b.parameters != null) {
                    foreach (var kv in b.parameters) {
                        if (!a.Parameters.TryGetValue(kv.Key, out var val) || val != kv.Value) {
                            return false;
                        }
                    }
                }
            }
            int linkCount = g.links?.Count ?? 0;
            if (doc.Links.Length != linkCount) {
                return false;
            }
            for (int i = 0; i < linkCount; i++) {
                var a = doc.Links[i];
                var b = g.links![i];
                if (a.From != b.from || a.FromPort != b.fromPort || a.To != b.to || a.ToPort != b.toPort) {
                    return false;
                }
            }
            return true;
        }

        public static UExpressionGraph ToMutable(ExpressionGraphDoc doc) {
            return new UExpressionGraph {
                id = doc.Id,
                name = doc.Name,
                renderer = doc.Renderer,
                preferredPitchCurve = doc.PreferredPitchCurve,
                nodes = doc.Nodes.Select(n => new UGraphNode {
                    id = n.Id,
                    type = n.Type,
                    parameters = new Dictionary<string, string>(n.Parameters),
                    x = n.X,
                    y = n.Y,
                }).ToList(),
                links = doc.Links.Select(l => new UGraphLink {
                    from = l.From,
                    fromPort = l.FromPort,
                    to = l.To,
                    toPort = l.ToPort,
                }).ToList(),
            };
        }

        /// <summary>
        /// Materializes an isolated mutable <see cref="UProject"/> from an immutable
        /// <see cref="ProjectDoc"/> for serialization (Save / AutoSave / CrashSave)
        /// without touching the live project instance.
        /// </summary>
        public static UProject ToMutable(ProjectDoc doc) {
            ArgumentNullException.ThrowIfNull(doc);

            var project = new UProject {
                Id = doc.Id,
                name = doc.Name,
                comment = doc.Comment,
                outputDir = doc.OutputDir,
                cacheDir = doc.CacheDir,
                FilePath = doc.FilePath,
                Saved = doc.Saved,
                key = doc.Key,
                expPrimary = doc.ExpPrimary,
                expSecondary = doc.ExpSecondary,
                expSelectors = doc.ExpSelectors.Length > 0 ? doc.ExpSelectors.ToArray() : Array.Empty<string>(),
                expressions = new Dictionary<string, UExpressionDescriptor>(doc.Expressions.Length),
                expressionGraphs = doc.ExpressionGraphs.Length > 0
                    ? doc.ExpressionGraphs.Select(ToMutable).ToList()
                    : null,
                defaultExpressionGraphs = doc.DefaultExpressionGraphs.Count > 0
                    ? new Dictionary<string, string>(doc.DefaultExpressionGraphs)
                    : null,
                timeSignatures = doc.TimeAxis.TimeSignatures
                    .Select(ts => new UTimeSignature(ts.BarPosition, ts.BeatPerBar, ts.BeatUnit))
                    .ToList(),
                tempos = doc.TimeAxis.Tempos
                    .Select(t => new UTempo(t.Position, t.Bpm))
                    .ToList(),
                tracks = new List<UTrack>(doc.Tracks.Length),
                parts = new List<UPart>(doc.Parts.Length),
            };

            foreach (var kv in doc.Expressions) {
                project.expressions[kv.Key] = ToMutable(kv.Value);
            }

            foreach (var trackDoc in doc.Tracks) {
                project.tracks.Add(CreateTrackFromDoc(trackDoc));
            }

            foreach (var partDoc in doc.Parts) {
                project.parts.Add(CreatePartFromDoc(partDoc, project));
            }

            project.voiceParts = project.parts
                .OfType<UVoicePart>()
                .OrderBy(p => p.trackNo)
                .ThenBy(p => p.position)
                .ToList();
            project.waveParts = project.parts
                .OfType<UWavePart>()
                .OrderBy(p => p.trackNo)
                .ThenBy(p => p.position)
                .ToList();
            project.timeAxis.BuildSegments(project);
            return project;
        }

        /// <summary>
        /// Builds a minimal <see cref="UProject"/> + <see cref="UTrack"/> shell for <see cref="Api.Phonemizer.SetUp"/>:
        /// includes project timing/expressions, the target track at its index, and only the single target voice part's notes
        /// (no other tracks, no other parts, no curves).
        /// </summary>
        internal static (UProject Project, UTrack? Track) ToPhonemizerShell(
                ProjectDoc doc, Guid partId, int trackNo) {
            ArgumentNullException.ThrowIfNull(doc);
            var project = new UProject {
                Id = doc.Id,
                FilePath = doc.FilePath,
                key = doc.Key,
                expressions = new Dictionary<string, UExpressionDescriptor>(doc.Expressions.Length),
                timeSignatures = doc.TimeAxis.TimeSignatures
                    .Select(ts => new UTimeSignature(ts.BarPosition, ts.BeatPerBar, ts.BeatUnit))
                    .ToList(),
                tempos = doc.TimeAxis.Tempos
                    .Select(t => new UTempo(t.Position, t.Bpm))
                    .ToList(),
                tracks = new List<UTrack>(Math.Max(0, trackNo + 1)),
                parts = new List<UPart>(1),
                voiceParts = new List<UVoicePart>(),
                waveParts = new List<UWavePart>(),
            };
            foreach (var kv in doc.Expressions) {
                project.expressions[kv.Key] = ToMutable(kv.Value);
            }
            UTrack? targetTrack = null;
            var trackDoc = doc.GetTrackByNo(trackNo);
            if (trackDoc != null && trackNo >= 0) {
                for (int i = 0; i < trackNo; i++) {
                    project.tracks.Add(new UTrack { TrackNo = i });
                }
                targetTrack = CreateTrackFromDoc(trackDoc);
                if (project.expressions.TryGetValue(Format.Ustx.CLR, out var clrDesc)) {
                    var voiceColorExp = clrDesc.Clone();
                    voiceColorExp.options = targetTrack.VoiceColorNames;
                    voiceColorExp.max = Math.Max(0, voiceColorExp.options.Length - 1);
                    voiceColorExp.CustomDefaultValue = Math.Clamp(voiceColorExp.CustomDefaultValue, voiceColorExp.min, voiceColorExp.max);
                    targetTrack.VoiceColorExp = voiceColorExp;
                }
                project.tracks.Add(targetTrack);
            }
            if (doc.TryGetVoicePart(partId, out var vp)) {
                var voicePart = new UVoicePart {
                    Id = vp.Id,
                    name = vp.Name,
                    comment = vp.Comment,
                    trackNo = vp.TrackNo,
                    position = vp.Position,
                    Duration = vp.Duration,
                };
                foreach (var n in vp.Notes) {
                    voicePart.notes.Add(CreateNoteFromDoc(n, project, vp.TrackNo));
                }
                project.parts.Add(voicePart);
                project.voiceParts = new List<UVoicePart> { voicePart };
            }
            project.timeAxis.BuildSegments(project);
            return (project, targetTrack);
        }


        private static UTrack CreateTrackFromDoc(TrackDoc trackDoc) {
            var singer = !string.IsNullOrEmpty(trackDoc.SingerId)
                ? SingerManager.Inst.GetSinger(trackDoc.SingerId)
                : null;
            var track = new UTrack {
                Id = trackDoc.Id,
                TrackNo = trackDoc.TrackNo,
                TrackName = trackDoc.TrackName,
                TrackColor = trackDoc.TrackColor,
                singer = trackDoc.SingerId,
                Singer = singer,
                phonemizer = trackDoc.PhonemizerName,
                RendererSettings = new URenderSettings {
                    renderer = trackDoc.RendererSettings.Renderer,
                    resampler = trackDoc.RendererSettings.Resampler,
                    wavtool = trackDoc.RendererSettings.Wavtool,
                    rendererSettings = new Dictionary<string, string>(trackDoc.RendererSettings.Settings),
                    Renderer = Render.Renderers.ResolveRenderer(trackDoc),
                },
                Mute = trackDoc.Mute,
                Solo = trackDoc.Solo,
                Muted = trackDoc.Muted,
                Volume = trackDoc.Volume,
                Pan = trackDoc.Pan,
                MixFx = ToMutable(trackDoc.MixFx),
                TrackExpressions = trackDoc.TrackExpressions.Select(ToMutable).ToList(),
                ExpressionGraph = trackDoc.ExpressionGraph,
                VoiceColorNames = trackDoc.VoiceColorNames.Length > 0
                    ? trackDoc.VoiceColorNames.ToArray()
                    : new[] { "" },
            };
            return track;
        }

        private static UMixFx? ToMutable(MixFxDoc? mixFx) {
            if (mixFx == null) {
                return null;
            }
            return new UMixFx {
                Enabled = mixFx.Enabled,
                EqEnabled = mixFx.EqEnabled,
                CompEnabled = mixFx.CompEnabled,
                ReverbEnabled = mixFx.ReverbEnabled,
                EqPreset = mixFx.EqPreset,
                CompPreset = mixFx.CompPreset,
                ReverbPreset = mixFx.ReverbPreset,
                EqLowDb = mixFx.EqLowDb,
                EqMidFreq = mixFx.EqMidFreq,
                EqMidDb = mixFx.EqMidDb,
                EqHighDb = mixFx.EqHighDb,
                CompThresholdDb = mixFx.CompThresholdDb,
                CompRatio = mixFx.CompRatio,
                CompMakeupDb = mixFx.CompMakeupDb,
                ReverbSize = mixFx.ReverbSize,
                ReverbDamp = mixFx.ReverbDamp,
                ReverbWet = mixFx.ReverbWet,
                ReverbPreDelayMs = mixFx.ReverbPreDelayMs,
            };
        }

        private static UExpressionDescriptor? ResolveExpressionDescriptor(UProject? project, int trackNo, string abbr) {
            if (project == null || string.IsNullOrEmpty(abbr)) {
                return null;
            }
            if (trackNo >= 0 && trackNo < project.tracks.Count &&
                project.tracks[trackNo].TryGetExpDescriptor(project, abbr, out var trackDesc)) {
                return trackDesc;
            }
            return project.expressions.TryGetValue(abbr, out var projDesc) ? projDesc : null;
        }

        private static UExpression CreateExpressionFromDoc(NoteExpressionDoc e, UProject? project, int trackNo) {
            return new UExpression {
                index = e.Index,
                abbr = e.Abbr,
                value = e.Value,
                descriptor = ResolveExpressionDescriptor(project, trackNo, e.Abbr),
            };
        }

        private static UPart CreatePartFromDoc(PartDoc partDoc, UProject? project = null) {
            if (partDoc is VoicePartDoc vp) {
                var voicePart = new UVoicePart {
                    Id = vp.Id,
                    name = vp.Name,
                    comment = vp.Comment,
                    trackNo = vp.TrackNo,
                    position = vp.Position,
                    Duration = vp.Duration,
                };
                foreach (var n in vp.Notes) {
                    voicePart.notes.Add(CreateNoteFromDoc(n, project, vp.TrackNo));
                }
                foreach (var c in vp.Curves) {
                    voicePart.curves.Add(new UCurve(c.Abbr) {
                        descriptor = ResolveExpressionDescriptor(project, vp.TrackNo, c.Abbr),
                        xs = c.Xs.ToList(),
                        ys = c.Ys.ToList(),
                    });
                }
                foreach (var mc in vp.MaskedCurves) {
                    voicePart.maskedCurves.Add(new UMaskedCurve(mc.Abbr) {
                        runs = mc.Runs.Select(r => new UMaskedRun { x = r.X, ys = r.Ys.ToArray() }).ToList(),
                    });
                }
                return voicePart;
            }
            var wp = (WavePartDoc)partDoc;
            var wavePart = new UWavePart {
                Id = wp.Id,
                name = wp.Name,
                comment = wp.Comment,
                trackNo = wp.TrackNo,
                position = wp.Position,
                relativePath = wp.RelativePath,
                fileDurationMs = wp.FileDurationMs,
                skip = wp.Skip,
                trim = wp.Trim,
                fadein = wp.FadeIn,
                fadeout = wp.FadeOut,
            };
            if (!string.IsNullOrEmpty(wp.FilePath)) {
                wavePart.FilePath = wp.FilePath;
            }
            return wavePart;
        }

        private static UNote CreateNoteFromDoc(NoteDoc n, UProject? project = null, int trackNo = -1) {
            return new UNote {
                Id = n.Id,
                position = n.Position,
                duration = n.Duration,
                tone = n.Tone,
                tuning = n.Tuning,
                lyric = n.Lyric,
                PhonemizerOverride = n.PhonemizerOverride,
                pitch = new UPitch {
                    snapFirst = n.Pitch.SnapFirst,
                    data = n.Pitch.Data.Select(p => new PitchPoint(p.X, p.Y, p.Shape)).ToList(),
                },
                vibrato = new UVibrato {
                    length = n.Vibrato.Length,
                    period = n.Vibrato.Period,
                    depth = n.Vibrato.Depth,
                    @in = n.Vibrato.In,
                    @out = n.Vibrato.Out,
                    shift = n.Vibrato.Shift,
                    drift = n.Vibrato.Drift,
                    volLink = n.Vibrato.VolLink,
                },
                phonemeExpressions = n.PhonemeExpressions
                    .OrderBy(e => e.Index)
                    .ThenBy(e => e.Abbr)
                    .Select(e => CreateExpressionFromDoc(e, project, trackNo))
                    .ToList(),
                phonemeOverrides = n.PhonemeOverrides
                    .Select(o => new UPhonemeOverride {
                        index = o.Index,
                        phoneme = o.Phoneme,
                        offset = o.Offset,
                        preutterDelta = o.PreutterDelta,
                        overlapDelta = o.OverlapDelta,
                        attackTimeDelta = o.AttackTimeDelta,
                        releaseTimeDelta = o.ReleaseTimeDelta,
                    })
                    .ToList(),
            };
        }

        public static UExpressionDescriptor ToMutable(ExpressionDescriptorDoc d) {
            return new UExpressionDescriptor {
                name = d.Name,
                abbr = d.Abbr,
                type = d.Type,
                min = d.Min,
                max = d.Max,
                defaultValue = d.DefaultValue,
                CustomDefaultValue = d.CustomDefaultValue,
                isFlag = d.IsFlag,
                flag = d.Flag,
                options = d.Options.Length > 0 ? d.Options.ToArray()
                    : d.Type == UExpressionType.Options ? Array.Empty<string>() : null,
                skipOutputIfDefault = d.SkipOutputIfDefault,
            };
        }

        internal static UCurve ToMutable(CurveDoc c, UExpressionDescriptor descriptor) {
            return new UCurve(descriptor) {
                xs = c.Xs.ToList(),
                ys = c.Ys.ToList(),
                realXs = c.RealXs.IsDefaultOrEmpty ? new List<int>() : c.RealXs.ToList(),
                realYs = c.RealYs.IsDefaultOrEmpty ? new List<int>() : c.RealYs.ToList(),
            };
        }

        internal static UMaskedCurve ToMutable(MaskedCurveDoc mc) {
            var curve = new UMaskedCurve(mc.Abbr);
            foreach (var r in mc.Runs) {
                curve.runs.Add(new UMaskedRun { x = r.X, ys = r.Ys.ToArray() });
            }
            return curve;
        }

        private static ImmutableDictionary<string, string> ProjectStringDict(
                Dictionary<string, string>? source,
                ImmutableDictionary<string, string>? previous,
                out bool same) {
            int count = source?.Count ?? 0;
            if (previous != null && previous.Count == count) {
                bool allSame = true;
                if (source != null) {
                    foreach (var kv in source) {
                        if (!previous.TryGetValue(kv.Key, out var prevVal) || prevVal != kv.Value) {
                            allSame = false;
                            break;
                        }
                    }
                }
                if (allSame) {
                    same = true;
                    return previous;
                }
            }
            same = false;
            return source == null || source.Count == 0
                ? ImmutableDictionary<string, string>.Empty
                : source.ToImmutableDictionary();
        }

        /// <summary>
        /// Legacy bridge for tests and mutable callers that hold <see cref="UProject"/>/<see cref="UTrack"/>/<see cref="UVoicePart"/>
        /// and need a <see cref="Pipeline.PhraseSource"/> built through the <see cref="ProjectDoc"/> pipeline.
        /// </summary>
        public static Pipeline.PhraseSource? BuildPhraseSource(
                UProject project, UTrack track, UVoicePart part, long generation = 0) {
            var doc = FromMutable(project);
            int trackIdx = project.tracks?.IndexOf(track) ?? -1;
            TrackDoc trackDoc;
            if (trackIdx >= 0 && trackIdx < doc.Tracks.Length) {
                trackDoc = doc.Tracks[trackIdx];
            } else {
                int trackNo = track.TrackNo >= 0 ? track.TrackNo : doc.Tracks.Length;
                trackDoc = FromMutable(track, trackNo);
                doc = doc with { Tracks = doc.Tracks.Add(trackDoc) };
            }
            var partDoc = doc.TryGetPart(part.Id, out var found) && found is VoicePartDoc vp
                ? vp
                : (VoicePartDoc)FromMutable(part);
            var singerSnap = track.Singer != null ? SingerSnapshot.FromSinger(track.Singer) : null;
            var layout = WorkGraph.PartNoteLayout.Build(partDoc, doc.TimeAxis, singerSnap);
            var livePhonemes = WorkGraph.LivePhonemeSnapshot.FromPart(part);
            return Pipeline.PhraseSource.FromDoc(
                doc, trackDoc, partDoc, layout, livePhonemes, generation,
                singerOverride: track.Singer,
                rendererOverride: track.RendererSettings?.Renderer,
                resamplerOverride: track.RendererSettings?.resampler,
                wavtoolOverride: track.RendererSettings?.wavtool,
                voiceColorsOverride: track.VoiceColorExp?.options ?? track.VoiceColor2Exp?.options);
        }
    }
}
