using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using OpenUtau.Core.Doc;
using OpenUtau.Core.WorkGraph;

namespace OpenUtau.Core.Editing {
    class TickRange {
        public int start;
        public int end;

        public TickRange(int start, int end) {
            this.start = start;
            this.end = end;
        }

        public TickRange copy() => new TickRange(start, end);
    }

    static class SelectionUtils {
        /// <summary>
        /// Simplify the time selection by merging overlapping ranges.
        /// </summary>
        public static List<TickRange> SimplifyTimeSelection(List<TickRange> ranges) {
            var result = new List<TickRange>();
            if (ranges.Count == 0) {
                return result;
            }
            ranges.Sort((a, b) => a.start - b.start);
            var current = ranges[0].copy();
            for (int i = 1; i < ranges.Count; i++) {
                var next = ranges[i];
                if (next.start <= current.end) {
                    current.end = Math.Max(current.end, next.end);
                } else {
                    result.Add(current);
                    current = next;
                }
            }
            result.Add(current);
            return result;
        }

        public static List<TickRange> SelectedTickRanges(
                VoicePartDoc part,
                IReadOnlySet<Guid> selectedNoteIds,
                LivePhonemeSnapshot? livePhonemes) {
            Dictionary<Guid, int>? firstPhonemePos = null;
            if (livePhonemes != null) {
                firstPhonemePos = new Dictionary<Guid, int>();
                for (int i = 0; i < livePhonemes.Phonemes.Length; i++) {
                    var p = livePhonemes.Phonemes[i];
                    if (!firstPhonemePos.ContainsKey(p.NoteId)) {
                        firstPhonemePos[p.NoteId] = p.Position;
                    }
                }
            }
            var result = new List<TickRange>();
            for (int i = 0; i < part.Notes.Length; i++) {
                var note = part.Notes[i];
                if (!selectedNoteIds.Contains(note.Id)) {
                    continue;
                }
                int start = note.Position;
                var prev = i > 0 ? part.Notes[i - 1] : null;
                if ((prev == null || prev.End < note.Position) &&
                    firstPhonemePos != null &&
                    firstPhonemePos.TryGetValue(note.Id, out int phonemePos)) {
                    start = Math.Min(start, phonemePos);
                }
                result.Add(new TickRange(start - 1, note.End + 1));
            }
            return SimplifyTimeSelection(result);
        }
    }

    public class ResetPitchBends : BatchEdit {
        public virtual string Name => name;
        private readonly string name = "pianoroll.menu.notes.reset.pitchbends";

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) {
            if (!BatchEditHelpers.TryGetVoicePart(doc, partId, out var part) || part.Notes.Length == 0) {
                return;
            }
            var targetIds = BatchEditHelpers.ResolveTargetNoteIds(part, selectedNoteIds);
            docManager.ExecuteDocEdit(current => ProjectDocReducers.UpdateVoicePart(current, partId, vp => {
                var defaultPitch = PitchDoc.CreateDefault();
                var builder = ImmutableArray.CreateBuilder<NoteDoc>(vp.Notes.Length);
                for (int i = 0; i < vp.Notes.Length; i++) {
                    var note = vp.Notes[i];
                    builder.Add(targetIds.Contains(note.Id) ? note with { Pitch = defaultPitch } : note);
                }
                return vp with { Notes = builder.MoveToImmutable() };
            }), nameKey: "command.batch.reset", validateOptions: BatchEditHelpers.PartValidateOptions(partId, skipPhonemizer: true, skipPhoneme: true));
        }
    }

    public class ResetAllExpressions : BatchEdit {
        public virtual string Name => name;
        private readonly string name = "pianoroll.menu.notes.reset.exps";

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) {
            if (!BatchEditHelpers.TryGetVoicePart(doc, partId, out var part) || part.Notes.Length == 0) {
                return;
            }
            var targetIds = BatchEditHelpers.ResolveTargetNoteIds(part, selectedNoteIds);
            Execution.AppSession.Current.WorkGraph.TryGetLivePhonemes(partId, out var livePhonemes);
            docManager.ExecuteDocEdit(current => ProjectDocReducers.UpdateVoicePart(current, partId, vp => {
                var builder = ImmutableArray.CreateBuilder<NoteDoc>(vp.Notes.Length);
                for (int i = 0; i < vp.Notes.Length; i++) {
                    var note = vp.Notes[i];
                    if (targetIds.Contains(note.Id) && note.PhonemeExpressions.Length > 0) {
                        note = note with { PhonemeExpressions = ImmutableArray<NoteExpressionDoc>.Empty };
                    }
                    builder.Add(note);
                }
                var updated = vp with { Notes = builder.MoveToImmutable() };
                if (vp.Curves.Length == 0) {
                    return updated;
                }
                if (selectedNoteIds == null || selectedNoteIds.Count == 0 || vp.Notes.All(n => targetIds.Contains(n.Id))) {
                    return updated with { Curves = ImmutableArray<CurveDoc>.Empty };
                }
                var selectedTickRanges = SelectionUtils.SelectedTickRanges(vp, targetIds, livePhonemes);
                var curves = vp.Curves;
                for (int c = 0; c < curves.Length; c++) {
                    string abbr = curves[c].Abbr;
                    int defaultValue = BatchEditHelpers.TryGetExpression(current, vp, abbr, out var exp) ? (int)exp.DefaultValue : 0;
                    var cur = updated;
                    foreach (var range in selectedTickRanges) {
                        var patched = BatchEditHelpers.PasteCurveRange(current, cur, abbr, range.start, defaultValue, range.end, defaultValue);
                        cur = cur with { Curves = cur.Curves.SetItem(c, patched) };
                    }
                    updated = cur;
                }
                return updated;
            }), nameKey: "command.batch.reset", validateOptions: BatchEditHelpers.PartValidateOptions(partId, skipPhonemizer: true));
        }
    }

    public class ClearVibratos : BatchEdit {
        public virtual string Name => name;
        private readonly string name = "pianoroll.menu.notes.clear.vibratos";

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) {
            if (!BatchEditHelpers.TryGetVoicePart(doc, partId, out var part) || part.Notes.Length == 0) {
                return;
            }
            var targetIds = BatchEditHelpers.ResolveTargetNoteIds(part, selectedNoteIds);
            docManager.ExecuteDocEdit(current => ProjectDocReducers.UpdateVoicePart(current, partId, vp => {
                var builder = ImmutableArray.CreateBuilder<NoteDoc>(vp.Notes.Length);
                bool changed = false;
                for (int i = 0; i < vp.Notes.Length; i++) {
                    var note = vp.Notes[i];
                    if (targetIds.Contains(note.Id) && note.Vibrato.Length > 0) {
                        note = note with { Vibrato = note.Vibrato with { Length = 0 } };
                        changed = true;
                    }
                    builder.Add(note);
                }
                return changed ? vp with { Notes = builder.MoveToImmutable() } : vp;
            }), nameKey: "command.batch.reset", validateOptions: BatchEditHelpers.PartValidateOptions(partId, skipPhonemizer: true, skipPhoneme: true));
        }
    }

    public class ResetVibratos : BatchEdit {
        public virtual string Name => name;
        private readonly string name = "pianoroll.menu.notes.reset.vibratos";

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) {
            if (!BatchEditHelpers.TryGetVoicePart(doc, partId, out var part) || part.Notes.Length == 0) {
                return;
            }
            var targetIds = BatchEditHelpers.ResolveTargetNoteIds(part, selectedNoteIds);
            docManager.ExecuteDocEdit(current => ProjectDocReducers.UpdateVoicePart(current, partId, vp => {
                var builder = ImmutableArray.CreateBuilder<NoteDoc>(vp.Notes.Length);
                for (int i = 0; i < vp.Notes.Length; i++) {
                    var note = vp.Notes[i];
                    if (targetIds.Contains(note.Id)) {
                        note = note with { Vibrato = VibratoDoc.CreateDefault(note.Duration) };
                    }
                    builder.Add(note);
                }
                return vp with { Notes = builder.MoveToImmutable() };
            }), nameKey: "command.batch.reset", validateOptions: BatchEditHelpers.PartValidateOptions(partId, skipPhonemizer: true, skipPhoneme: true));
        }
    }

    public class ClearTimings : BatchEdit {
        public virtual string Name => name;
        private readonly string name = "pianoroll.menu.notes.reset.phonemetimings";

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) {
            if (!BatchEditHelpers.TryGetVoicePart(doc, partId, out var part) || part.Notes.Length == 0) {
                return;
            }
            var targetIds = BatchEditHelpers.ResolveTargetNoteIds(part, selectedNoteIds);
            docManager.ExecuteDocEdit(current => ProjectDocReducers.UpdateVoicePart(current, partId, vp => {
                var builder = ImmutableArray.CreateBuilder<NoteDoc>(vp.Notes.Length);
                bool changed = false;
                for (int i = 0; i < vp.Notes.Length; i++) {
                    var note = vp.Notes[i];
                    if (targetIds.Contains(note.Id) && note.PhonemeOverrides.Length > 0) {
                        var ovBuilder = ImmutableArray.CreateBuilder<PhonemeOverrideDoc>(note.PhonemeOverrides.Length);
                        bool noteChanged = false;
                        for (int j = 0; j < note.PhonemeOverrides.Length; j++) {
                            var o = note.PhonemeOverrides[j];
                            if (o.Offset != null || o.PreutterDelta != null || o.OverlapDelta != null ||
                                o.AttackTimeDelta != null || o.ReleaseTimeDelta != null) {
                                o = o with {
                                    Offset = null,
                                    PreutterDelta = null,
                                    OverlapDelta = null,
                                    AttackTimeDelta = null,
                                    ReleaseTimeDelta = null,
                                };
                                noteChanged = true;
                            }
                            if (o.Phoneme != null) {
                                ovBuilder.Add(o);
                            }
                        }
                        if (noteChanged) {
                            note = note with { PhonemeOverrides = ovBuilder.ToImmutable() };
                            changed = true;
                        }
                    }
                    builder.Add(note);
                }
                return changed ? vp with { Notes = builder.MoveToImmutable() } : vp;
            }), nameKey: "command.batch.reset", validateOptions: BatchEditHelpers.PartValidateOptions(partId, skipPhonemizer: true));
        }
    }

    public class ResetAliases : BatchEdit {
        public virtual string Name => name;
        private readonly string name = "pianoroll.menu.notes.reset.aliases";

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) {
            if (!BatchEditHelpers.TryGetVoicePart(doc, partId, out var part) || part.Notes.Length == 0) {
                return;
            }
            var targetIds = BatchEditHelpers.ResolveTargetNoteIds(part, selectedNoteIds);
            docManager.ExecuteDocEdit(current => ProjectDocReducers.UpdateVoicePart(current, partId, vp => {
                var builder = ImmutableArray.CreateBuilder<NoteDoc>(vp.Notes.Length);
                bool changed = false;
                for (int i = 0; i < vp.Notes.Length; i++) {
                    var note = vp.Notes[i];
                    if (targetIds.Contains(note.Id) && note.PhonemeOverrides.Length > 0) {
                        var ovBuilder = ImmutableArray.CreateBuilder<PhonemeOverrideDoc>(note.PhonemeOverrides.Length);
                        bool noteChanged = false;
                        for (int j = 0; j < note.PhonemeOverrides.Length; j++) {
                            var o = note.PhonemeOverrides[j];
                            if (o.Phoneme != null) {
                                o = o with { Phoneme = null };
                                noteChanged = true;
                            }
                            if (o.Offset != null || o.PreutterDelta != null || o.OverlapDelta != null ||
                                o.AttackTimeDelta != null || o.ReleaseTimeDelta != null) {
                                ovBuilder.Add(o);
                            }
                        }
                        if (noteChanged) {
                            note = note with { PhonemeOverrides = ovBuilder.ToImmutable() };
                            changed = true;
                        }
                    }
                    builder.Add(note);
                }
                return changed ? vp with { Notes = builder.MoveToImmutable() } : vp;
            }), nameKey: "command.batch.reset", validateOptions: BatchEditHelpers.PartValidateOptions(partId, skipPhonemizer: true));
        }
    }

    public class ResetAll : BatchEdit {
        public virtual string Name => name;
        private readonly string name = "pianoroll.menu.notes.reset.all";

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) {
            if (!BatchEditHelpers.TryGetVoicePart(doc, partId, out var part) || part.Notes.Length == 0) {
                return;
            }
            var targetIds = BatchEditHelpers.ResolveTargetNoteIds(part, selectedNoteIds);
            Execution.AppSession.Current.WorkGraph.TryGetLivePhonemes(partId, out var livePhonemes);
            docManager.ExecuteDocEdit(current => ProjectDocReducers.UpdateVoicePart(current, partId, vp => {
                var defaultPitch = PitchDoc.CreateDefault();
                var builder = ImmutableArray.CreateBuilder<NoteDoc>(vp.Notes.Length);
                for (int i = 0; i < vp.Notes.Length; i++) {
                    var note = vp.Notes[i];
                    if (targetIds.Contains(note.Id)) {
                        note = note with {
                            Pitch = defaultPitch,
                            PhonemeExpressions = ImmutableArray<NoteExpressionDoc>.Empty,
                            Vibrato = note.Vibrato.Length > 0 ? note.Vibrato with { Length = 0 } : note.Vibrato,
                            PhonemeOverrides = ImmutableArray<PhonemeOverrideDoc>.Empty,
                        };
                    }
                    builder.Add(note);
                }
                var updated = vp with { Notes = builder.MoveToImmutable() };
                if (vp.Curves.Length == 0) {
                    return updated;
                }
                if (selectedNoteIds == null || selectedNoteIds.Count == 0 || vp.Notes.All(n => targetIds.Contains(n.Id))) {
                    return updated with { Curves = ImmutableArray<CurveDoc>.Empty };
                }
                var selectedTickRanges = SelectionUtils.SelectedTickRanges(vp, targetIds, livePhonemes);
                var curves = vp.Curves;
                for (int c = 0; c < curves.Length; c++) {
                    string abbr = curves[c].Abbr;
                    int defaultValue = BatchEditHelpers.TryGetExpression(current, vp, abbr, out var exp) ? (int)exp.DefaultValue : 0;
                    var cur = updated;
                    foreach (var range in selectedTickRanges) {
                        var patched = BatchEditHelpers.PasteCurveRange(current, cur, abbr, range.start, defaultValue, range.end, defaultValue);
                        cur = cur with { Curves = cur.Curves.SetItem(c, patched) };
                    }
                    updated = cur;
                }
                return updated;
            }), nameKey: "command.batch.reset", validateOptions: BatchEditHelpers.PartValidateOptions(partId, skipPhonemizer: true));
        }
    }
}
