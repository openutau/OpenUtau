using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Editing {
    public interface BatchEdit {
        string Name { get; }
        bool IsAsync => false;
        void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager);

        void RunAsync(
            ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager,
            Action<int, int> setProgressCallback, CancellationToken cancellationToken) {
            Run(doc, partId, selectedNoteIds, docManager);
        }
    }

    internal static class BatchEditHelpers {
        public static bool TryGetVoicePart(ProjectDoc doc, Guid partId, out VoicePartDoc part) {
            if (doc.TryGetPart(partId, out var found) && found is VoicePartDoc vp) {
                part = vp;
                return true;
            }
            part = null!;
            return false;
        }

        public static HashSet<Guid> ResolveTargetNoteIds(VoicePartDoc part, IReadOnlyList<Guid> selectedNoteIds) {
            if (selectedNoteIds != null && selectedNoteIds.Count > 0) {
                return new HashSet<Guid>(selectedNoteIds);
            }
            var all = new HashSet<Guid>(part.Notes.Length);
            for (int i = 0; i < part.Notes.Length; i++) {
                all.Add(part.Notes[i].Id);
            }
            return all;
        }

        public static List<NoteDoc> ResolveTargetNotes(VoicePartDoc part, IReadOnlyList<Guid> selectedNoteIds) {
            if (selectedNoteIds == null || selectedNoteIds.Count == 0) {
                return part.Notes.ToList();
            }
            var selected = new HashSet<Guid>(selectedNoteIds);
            var list = new List<NoteDoc>(selected.Count);
            for (int i = 0; i < part.Notes.Length; i++) {
                if (selected.Contains(part.Notes[i].Id)) {
                    list.Add(part.Notes[i]);
                }
            }
            return list;
        }

        public static ValidateOptions PartValidateOptions(Guid partId, bool skipPhonemizer = false, bool skipPhoneme = false) {
            return new ValidateOptions {
                SkipTiming = true,
                PartId = partId,
                SkipPhonemizer = skipPhonemizer,
                SkipPhoneme = skipPhoneme,
            };
        }

        public static bool TryGetExpression(
                ProjectDoc doc,
                VoicePartDoc part,
                string abbr,
                [NotNullWhen(true)] out ExpressionDescriptorDoc? expression) {
            var track = doc.GetTrackByNo(part.TrackNo);
            if (track != null && !track.TrackExpressions.IsDefaultOrEmpty) {
                for (int i = 0; i < track.TrackExpressions.Length; i++) {
                    if (track.TrackExpressions[i].Abbr == abbr) {
                        expression = track.TrackExpressions[i];
                        return true;
                    }
                }
            }
            return doc.TryGetExpression(abbr, out expression);
        }

        public static VoicePartDoc EnsureDuration(VoicePartDoc vp, int resolution) {
            int maxEnd = 0;
            for (int i = 0; i < vp.Notes.Length; i++) {
                if (vp.Notes[i].End > maxEnd) {
                    maxEnd = vp.Notes[i].End;
                }
            }
            int minDur = Math.Max(resolution, maxEnd);
            return vp.Duration < minDur ? vp with { Duration = minDur } : vp;
        }

        public static IRenderer? ResolveRenderer(TrackDoc? track) {
            if (track == null) {
                return null;
            }
            var rendererName = track.RendererSettings.Renderer;
            if (string.IsNullOrEmpty(rendererName) &&
                !string.IsNullOrEmpty(track.SingerId) &&
                Execution.AppSession.Current.Singers.TryGet(track.SingerId, out var singerSnap)) {
                rendererName = Renderers.GetDefaultRenderer(singerSnap.SingerType);
            }
            return Renderers.GetOrCreate(rendererName);
        }

        public static CurveDoc PasteCurveRange(
                ProjectDoc doc,
                VoicePartDoc part,
                string abbr,
                int x1, int y1,
                int x2, int y2) {
            var existing = part.FindCurve(abbr);
            var descriptor = TryGetExpression(doc, part, abbr, out var exp)
                ? MutableProjectBridge.ToMutable(exp)
                : new UExpressionDescriptor(abbr, abbr, 0, 0, 0);
            var curve = existing != null
                ? MutableProjectBridge.ToMutable(existing, descriptor)
                : new UCurve(descriptor);
            curve.Set(x1, y1, x2, y2);
            return MutableProjectBridge.FromMutable(curve);
        }

        public static ImmutableArray<NoteExpressionDoc> SetNoteExpressionIndex0(
                ImmutableArray<NoteExpressionDoc> existing,
                string abbr,
                float? value) {
            var builder = ImmutableArray.CreateBuilder<NoteExpressionDoc>(existing.Length + 1);
            for (int i = 0; i < existing.Length; i++) {
                if (existing[i].Abbr == abbr && existing[i].Index == 0) {
                    continue;
                }
                builder.Add(existing[i]);
            }
            if (value.HasValue) {
                builder.Add(new NoteExpressionDoc(0, abbr, value.Value));
            }
            return builder.ToImmutable();
        }
    }
}
