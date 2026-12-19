using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using OpenUtau.Api;
using OpenUtau.Core.ExpressionGraph;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Doc {
    /// <summary>
    /// Converts between the mutable <see cref="UProject"/> tree — the <c>.ustx</c> YAML form, imported
    /// projects, and the phonemizer API — and immutable <see cref="ProjectDoc"/> snapshots.
    /// </summary>
    public static class MutableProjectBridge {
        public static ProjectDoc FromMutable(UProject project) {
            ArgumentNullException.ThrowIfNull(project);
            var expSelectors = project.expSelectors != null && project.expSelectors.Length > 0
                ? ImmutableArray.Create(project.expSelectors)
                : ImmutableArray<string>.Empty;
            var expressions = project.expressions == null || project.expressions.Count == 0
                ? ImmutableArray<KeyValuePair<string, ExpressionDescriptorDoc>>.Empty
                : project.expressions
                    .Select(kv => new KeyValuePair<string, ExpressionDescriptorDoc>(kv.Key, FromMutable(kv.Value)))
                    .ToImmutableArray();
            var expressionGraphs = project.expressionGraphs == null || project.expressionGraphs.Count == 0
                ? ImmutableArray<ExpressionGraphDoc>.Empty
                : project.expressionGraphs.Select(FromMutable).ToImmutableArray();
            var defaultGraphs = project.defaultExpressionGraphs == null || project.defaultExpressionGraphs.Count == 0
                ? ImmutableDictionary<string, string>.Empty
                : project.defaultExpressionGraphs.ToImmutableDictionary();
            var tracks = ImmutableArray.CreateBuilder<TrackDoc>(project.tracks?.Count ?? 0);
            for (int i = 0; i < (project.tracks?.Count ?? 0); i++) {
                tracks.Add(FromMutable(project.tracks![i], i));
            }
            var parts = ImmutableArray.CreateBuilder<PartDoc>(project.parts?.Count ?? 0);
            foreach (var part in project.parts ?? Enumerable.Empty<UPart>()) {
                parts.Add(FromMutable(part));
            }
            return new ProjectDoc(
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
                TimeAxisFromMutable(project),
                tracks.MoveToImmutable(),
                parts.MoveToImmutable());
        }

        private static TimeAxisDoc TimeAxisFromMutable(UProject project) {
            var sigs = (project.timeSignatures ?? new List<UTimeSignature>())
                .Select(s => new TimeSignaturePoint(s.barPosition, s.beatPerBar, s.beatUnit))
                .OrderBy(s => s.BarPosition)
                .ToImmutableArray();
            var tempos = (project.tempos ?? new List<UTempo>())
                .Select(t => new TempoPoint(t.position, t.bpm))
                .OrderBy(t => t.Position)
                .ToImmutableArray();
            return TimeAxisDoc.Create(project.resolution, sigs, tempos);
        }

        public static TrackDoc FromMutable(UTrack track, int trackNo) {
            var renderSettings = track.RendererSettings == null
                ? RenderSettingsDoc.Empty
                : new RenderSettingsDoc(track.RendererSettings.renderer, track.RendererSettings.resampler, track.RendererSettings.wavtool);
            var trackExpressions = (track.TrackExpressions ?? new List<UExpressionDescriptor>())
                .Select(FromMutable)
                .ToImmutableArray();
            var vcNames = track.VoiceColorNames != null && track.VoiceColorNames.Length > 0
                ? ImmutableArray.Create(track.VoiceColorNames)
                : ImmutableArray<string>.Empty;
            return new TrackDoc(
                track.Id, trackNo, track.TrackName ?? string.Empty, track.TrackColor ?? string.Empty,
                track.Singer?.Id ?? track.singer, track.Phonemizer?.Id ?? track.phonemizer,
                track.PrePhonemizer?.Id ?? track.prePhonemizer, renderSettings,
                track.Mute, track.Solo, track.Muted, track.Volume, track.Pan,
                FromMutable(track.MixFx), trackExpressions, track.ExpressionGraph, vcNames);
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

        public static PartDoc FromMutable(UPart part) {
            return part switch {
                UVoicePart vp => FromMutable(vp),
                UWavePart wp => FromMutable(wp),
                _ => throw new NotSupportedException($"Unsupported part type: {part.GetType().FullName}"),
            };
        }

        private static VoicePartDoc FromMutable(UVoicePart part) {
            return new VoicePartDoc(
                part.Id, part.name ?? string.Empty, part.comment ?? string.Empty,
                part.trackNo, part.position, part.Duration,
                part.notes.Select(FromMutable).ToImmutableArray(),
                (part.curves ?? new List<UCurve>()).Select(FromMutable).ToImmutableArray(),
                (part.maskedCurves ?? new List<UMaskedCurve>()).Select(FromMutable).ToImmutableArray());
        }

        private static WavePartDoc FromMutable(UWavePart part) {
            return new WavePartDoc(
                part.Id, part.name ?? string.Empty, part.comment ?? string.Empty,
                part.trackNo, part.position, part.Duration,
                part.FilePath ?? string.Empty, part.relativePath ?? string.Empty,
                part.fileDurationMs, part.skip, part.trim, part.fadein, part.fadeout);
        }

        internal static NoteDoc FromMutable(UNote note) {
            var exps = (note.phonemeExpressions ?? new List<UExpression>())
                .Select(e => new NoteExpressionDoc(e.index, e.abbr ?? string.Empty, e.value))
                .ToImmutableArray();
            var overrides = (note.phonemeOverrides ?? new List<UPhonemeOverride>())
                .Select(o => new PhonemeOverrideDoc(
                    o.index, o.phoneme, o.offset,
                    o.preutterDelta, o.overlapDelta,
                    o.attackTimeDelta, o.releaseTimeDelta))
                .ToImmutableArray();
            return new NoteDoc(
                note.Id, note.position, note.duration, note.tone, note.tuning,
                note.lyric ?? string.Empty, FromMutable(note.pitch), FromMutable(note.vibrato), note.PhonemizerOverride,
                exps, overrides);
        }

        private static VibratoDoc FromMutable(UVibrato? v) {
            return v == null ? default : new VibratoDoc(v.length, v.period, v.depth, v.@in, v.@out, v.shift, v.drift, v.volLink);
        }

        private static PitchDoc FromMutable(UPitch? pitch) {
            if (pitch == null) {
                return PitchDoc.Empty;
            }
            var data = (pitch.data ?? new List<PitchPoint>())
                .Select(p => new PitchPointDoc(p.X, p.Y, p.shape))
                .ToImmutableArray();
            return new PitchDoc(data, pitch.snapFirst);
        }

        internal static CurveDoc FromMutable(UCurve curve) {
            var xs = curve.xs != null && curve.xs.Count > 0 ? ImmutableArray.CreateRange(curve.xs) : ImmutableArray<int>.Empty;
            var ys = curve.ys != null && curve.ys.Count > 0 ? ImmutableArray.CreateRange(curve.ys) : ImmutableArray<int>.Empty;
            var realXs = curve.realXs != null && curve.realXs.Count > 0 ? ImmutableArray.CreateRange(curve.realXs) : default;
            var realYs = curve.realYs != null && curve.realYs.Count > 0 ? ImmutableArray.CreateRange(curve.realYs) : default;
            return new CurveDoc(curve.abbr ?? string.Empty, xs, ys, realXs, realYs);
        }

        internal static MaskedCurveDoc FromMutable(UMaskedCurve curve) {
            var runs = (curve.runs ?? new List<UMaskedRun>())
                .Select(r => new MaskedRunDoc(r.x,
                    r.ys != null && r.ys.Length > 0 ? ImmutableArray.Create(r.ys) : ImmutableArray<float>.Empty))
                .ToImmutableArray();
            return new MaskedCurveDoc(curve.abbr ?? string.Empty, runs);
        }

        internal static ExpressionDescriptorDoc FromMutable(UExpressionDescriptor d) {
            var opts = d.options != null && d.options.Length > 0 ? ImmutableArray.Create(d.options) : ImmutableArray<string>.Empty;
            return new ExpressionDescriptorDoc(
                d.name ?? string.Empty, d.abbr ?? string.Empty, d.type,
                d.min, d.max, d.defaultValue, d.CustomDefaultValue,
                d.isFlag, d.flag, opts, d.skipOutputIfDefault);
        }

        internal static ExpressionGraphDoc FromMutable(UExpressionGraph g) {
            var nodes = (g.nodes ?? new List<UGraphNode>())
                .Select(n => new GraphNodeDoc(n.id, n.type,
                    n.parameters != null && n.parameters.Count > 0
                        ? n.parameters.ToImmutableDictionary()
                        : ImmutableDictionary<string, string>.Empty,
                    n.x, n.y))
                .ToImmutableArray();
            var links = (g.links ?? new List<UGraphLink>())
                .Select(l => new GraphLinkDoc(l.from, l.fromPort, l.to, l.toPort))
                .ToImmutableArray();
            return new ExpressionGraphDoc(
                g.id ?? string.Empty, g.name, g.renderer, g.preferredPitchCurve, nodes, links);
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
                prePhonemizer = trackDoc.PrePhonemizerName,
                RendererSettings = new URenderSettings {
                    renderer = trackDoc.RendererSettings.Renderer,
                    resampler = trackDoc.RendererSettings.Resampler,
                    wavtool = trackDoc.RendererSettings.Wavtool,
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
