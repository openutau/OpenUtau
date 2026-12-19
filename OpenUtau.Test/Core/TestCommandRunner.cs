using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using OpenUtau.Core;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Test.Core {
    internal static class TestCommandRunner {
        private sealed class Pool {
            public readonly Dictionary<Guid, UTrack> Tracks = new Dictionary<Guid, UTrack>();
            public readonly Dictionary<Guid, UPart> Parts = new Dictionary<Guid, UPart>();
            public readonly Dictionary<Guid, UNote> Notes = new Dictionary<Guid, UNote>();
        }

        private static readonly ConditionalWeakTable<UProject, Pool> pools = new ConditionalWeakTable<UProject, Pool>();

        public static (ProjectDoc before, ProjectDoc after) Apply(UProject project, DocEditCommand cmd) {
            var before = MutableProjectBridge.FromMutable(project);
            var after = cmd.Reduce(before);
            if (!ReferenceEquals(before, after)) {
                SyncFromDoc(project, after);
            }
            return (before, after);
        }

        public static void Revert(UProject project, (ProjectDoc before, ProjectDoc after) step) {
            if (!ReferenceEquals(step.before, step.after)) {
                SyncFromDoc(project, step.before);
            }
        }

        private static void SyncFromDoc(UProject target, ProjectDoc doc) {
            var pool = pools.GetOrCreateValue(target);
            foreach (var t in target.tracks) {
                pool.Tracks[t.Id] = t;
            }
            foreach (var p in target.parts) {
                pool.Parts[p.Id] = p;
                if (p is UVoicePart vp) {
                    foreach (var n in vp.notes) {
                        pool.Notes[n.Id] = n;
                    }
                }
            }

            var projected = MutableProjectBridge.ToMutable(doc);
            target.name = projected.name;
            target.comment = projected.comment;
            target.key = projected.key;
            target.expressions = projected.expressions;
            target.expressionGraphs = projected.expressionGraphs;
            target.defaultExpressionGraphs = projected.defaultExpressionGraphs;
            target.timeSignatures = projected.timeSignatures;
            target.tempos = projected.tempos;
            target.timeAxis.BuildSegments(target);

            target.tracks.Clear();
            foreach (var pt in projected.tracks) {
                if (pool.Tracks.TryGetValue(pt.Id, out var et)) {
                    et.TrackNo = pt.TrackNo;
                    et.TrackName = pt.TrackName;
                    et.TrackColor = pt.TrackColor;
                    et.ExpressionGraph = pt.ExpressionGraph;
                    target.tracks.Add(et);
                } else {
                    pool.Tracks[pt.Id] = pt;
                    target.tracks.Add(pt);
                }
            }

            target.parts.Clear();
            foreach (var pp in projected.parts) {
                if (pool.Parts.TryGetValue(pp.Id, out var ep)) {
                    ep.name = pp.name;
                    ep.comment = pp.comment;
                    ep.trackNo = pp.trackNo;
                    ep.position = pp.position;
                    ep.Duration = pp.Duration;
                    if (ep is UVoicePart evp && pp is UVoicePart pvp) {
                        var existingCurves = evp.curves.ToDictionary(c => c.abbr);
                        var nextCurves = new List<UCurve>(pvp.curves.Count);
                        foreach (var c in pvp.curves) {
                            if (existingCurves.TryGetValue(c.abbr, out var ec)) {
                                ec.xs = c.xs;
                                ec.ys = c.ys;
                                ec.realXs = c.realXs;
                                ec.realYs = c.realYs;
                                nextCurves.Add(ec);
                            } else {
                                if (c.descriptor == null && target.expressions.TryGetValue(c.abbr, out var desc)) {
                                    c.descriptor = desc;
                                }
                                nextCurves.Add(c);
                            }
                        }
                        evp.curves = nextCurves;
                        evp.maskedCurves = pvp.maskedCurves;
                        evp.notes.Clear();
                        foreach (var pn in pvp.notes) {
                            if (pool.Notes.TryGetValue(pn.Id, out var en)) {
                                en.position = pn.position;
                                en.duration = pn.duration;
                                en.tone = pn.tone;
                                en.lyric = pn.lyric;
                                en.pitch = pn.pitch;
                                en.vibrato = pn.vibrato;
                                en.phonemeExpressions = pn.phonemeExpressions;
                                en.phonemeOverrides = pn.phonemeOverrides;
                                evp.notes.Add(en);
                            } else {
                                pool.Notes[pn.Id] = pn;
                                evp.notes.Add(pn);
                            }
                        }
                    }
                    target.parts.Add(ep);
                } else {
                    pool.Parts[pp.Id] = pp;
                    target.parts.Add(pp);
                }
            }
        }
    }
}
