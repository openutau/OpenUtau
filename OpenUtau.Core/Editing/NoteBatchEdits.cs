using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Editing {
    public class AddTailNote : BatchEdit {
        public string Name => name;

        private readonly string lyric;
        private readonly string name;

        public AddTailNote(string lyric, string name) {
            this.lyric = lyric;
            this.name = name;
        }

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) {
            if (!BatchEditHelpers.TryGetVoicePart(doc, partId, out var part) || part.Notes.Length == 0) {
                return;
            }
            var targetIds = BatchEditHelpers.ResolveTargetNoteIds(part, selectedNoteIds);
            docManager.ExecuteDocEdit(current => ProjectDocReducers.UpdateVoicePart(current, partId, vp => {
                var toAdd = new List<NoteDoc>();
                for (int i = 0; i < vp.Notes.Length; i++) {
                    var note = vp.Notes[i];
                    if (!targetIds.Contains(note.Id) || note.Lyric == lyric) {
                        continue;
                    }
                    var next = i + 1 < vp.Notes.Length ? vp.Notes[i + 1] : null;
                    if (next == null || next.Position > note.End + 120) {
                        var exps = ImmutableArray<NoteExpressionDoc>.Empty;
                        foreach (var exp in note.PhonemeExpressions.OrderBy(e => e.Index)) {
                            exps = BatchEditHelpers.SetNoteExpressionIndex0(exps, exp.Abbr, exp.Value);
                        }
                        toAdd.Add(NoteDoc.CreateDefault(note.Tone, note.End, 120, lyric) with {
                            PhonemeExpressions = exps,
                        });
                    }
                }
                if (toAdd.Count == 0) {
                    return vp;
                }
                var merged = new List<NoteDoc>(vp.Notes.Length + toAdd.Count);
                merged.AddRange(vp.Notes);
                merged.AddRange(toAdd);
                merged.Sort(ProjectDocReducers.CompareNotes);
                return BatchEditHelpers.EnsureDuration(vp with { Notes = merged.ToImmutableArray() }, current.Resolution);
            }), nameKey: "command.batch.note", validateOptions: BatchEditHelpers.PartValidateOptions(partId));
        }
    }

    public class RemoveTailNote : BatchEdit {
        public string Name => name;

        private readonly string lyric;
        private readonly string name;

        public RemoveTailNote(string lyric, string name) {
            this.lyric = lyric;
            this.name = name;
        }

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) {
            if (!BatchEditHelpers.TryGetVoicePart(doc, partId, out var part) || part.Notes.Length == 0) {
                return;
            }
            var targetIds = BatchEditHelpers.ResolveTargetNoteIds(part, selectedNoteIds);
            docManager.ExecuteDocEdit(current => ProjectDocReducers.UpdateVoicePart(current, partId, vp => {
                var builder = ImmutableArray.CreateBuilder<NoteDoc>(vp.Notes.Length);
                bool removed = false;
                for (int i = 0; i < vp.Notes.Length; i++) {
                    var note = vp.Notes[i];
                    var next = i + 1 < vp.Notes.Length ? vp.Notes[i + 1] : null;
                    bool shouldRemove = targetIds.Contains(note.Id)
                        && note.Lyric == lyric
                        && (next == null || next.Position > note.End);
                    if (shouldRemove) {
                        removed = true;
                    } else {
                        builder.Add(note);
                    }
                }
                return removed ? vp with { Notes = builder.ToImmutable() } : vp;
            }), nameKey: "command.batch.note", validateOptions: BatchEditHelpers.PartValidateOptions(partId));
        }
    }

    public class AddBreathNote : BatchEdit {
        public string Name => name;

        private readonly string lyric;
        private readonly string name;

        public AddBreathNote(string lyric) {
            this.lyric = lyric;
            this.name = "pianoroll.menu.notes.addbreath";
        }

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) {
            if (!BatchEditHelpers.TryGetVoicePart(doc, partId, out var part) || part.Notes.Length == 0) {
                return;
            }
            var targetIds = BatchEditHelpers.ResolveTargetNoteIds(part, selectedNoteIds);
            docManager.ExecuteDocEdit(current => ProjectDocReducers.UpdateVoicePart(current, partId, vp => {
                var toAdd = new List<NoteDoc>();
                for (int i = 0; i < vp.Notes.Length; i++) {
                    var note = vp.Notes[i];
                    if (!targetIds.Contains(note.Id) || note.Lyric == lyric) {
                        continue;
                    }
                    var prev = i > 0 ? vp.Notes[i - 1] : null;
                    int duration;
                    if (prev == null) {
                        duration = 480;
                    } else if (prev.Lyric == lyric || note.Position - 120 <= prev.End) {
                        continue;
                    } else if (prev.End < note.Position - 960) {
                        duration = 480;
                    } else {
                        duration = note.Position - prev.End;
                    }
                    var exps = ImmutableArray<NoteExpressionDoc>.Empty;
                    foreach (var exp in note.PhonemeExpressions.Where(e => e.Index == 0)) {
                        exps = BatchEditHelpers.SetNoteExpressionIndex0(exps, exp.Abbr, exp.Value);
                    }
                    toAdd.Add(NoteDoc.CreateDefault(note.Tone, note.Position - duration, duration, lyric) with {
                        PhonemeExpressions = exps,
                    });
                }
                if (toAdd.Count == 0) {
                    return vp;
                }
                var merged = new List<NoteDoc>(vp.Notes.Length + toAdd.Count);
                merged.AddRange(vp.Notes);
                merged.AddRange(toAdd);
                merged.Sort(ProjectDocReducers.CompareNotes);
                return BatchEditHelpers.EnsureDuration(vp with { Notes = merged.ToImmutableArray() }, current.Resolution);
            }), nameKey: "command.batch.note", validateOptions: BatchEditHelpers.PartValidateOptions(partId));
        }
    }

    public class Transpose : BatchEdit {
        public string Name => name;

        private readonly int deltaNoteNum;
        private readonly string name;

        public Transpose(int deltaNoteNum, string name) {
            this.deltaNoteNum = deltaNoteNum;
            this.name = name;
        }

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) {
            if (!BatchEditHelpers.TryGetVoicePart(doc, partId, out var part) || part.Notes.Length == 0) {
                return;
            }
            var targetIds = BatchEditHelpers.ResolveTargetNoteIds(part, selectedNoteIds);
            docManager.ExecuteDocEdit(
                current => ProjectDocReducers.MoveNotes(current, partId, targetIds, 0, deltaNoteNum),
                nameKey: "command.batch.note",
                validateOptions: BatchEditHelpers.PartValidateOptions(partId));
        }
    }

    public class QuantizeNotes : BatchEdit {
        public virtual string Name => name;

        private readonly int quantize;
        private readonly string name;

        public QuantizeNotes(int quantize) {
            this.quantize = quantize;
            name = $"pianoroll.menu.notes.quantize";
        }

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) {
            if (!BatchEditHelpers.TryGetVoicePart(doc, partId, out var part) || part.Notes.Length == 0) {
                return;
            }
            var targetIds = BatchEditHelpers.ResolveTargetNoteIds(part, selectedNoteIds);
            docManager.ExecuteDocEdit(current => ProjectDocReducers.UpdateVoicePart(current, partId, vp => {
                var list = new List<NoteDoc>(vp.Notes.Length);
                bool changed = false;
                for (int i = 0; i < vp.Notes.Length; i++) {
                    var note = vp.Notes[i];
                    if (targetIds.Contains(note.Id)) {
                        int pos = note.Position;
                        int end = note.End;
                        int newPos = (int)Math.Round(1.0 * pos / quantize) * quantize;
                        int newEnd = (int)Math.Round(1.0 * end / quantize) * quantize;
                        if (newPos != pos || newEnd != end) {
                            note = note with { Position = newPos, Duration = newEnd - newPos };
                            changed = true;
                        }
                    }
                    list.Add(note);
                }
                if (!changed) {
                    return vp;
                }
                list.Sort(ProjectDocReducers.CompareNotes);
                return BatchEditHelpers.EnsureDuration(vp with { Notes = list.ToImmutableArray() }, current.Resolution);
            }), nameKey: "command.batch.note", validateOptions: BatchEditHelpers.PartValidateOptions(partId));
        }
    }

    public class AutoLegato : BatchEdit {
        public virtual string Name => name;
        private readonly string name = $"pianoroll.menu.notes.autolegato";

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) {
            if (!BatchEditHelpers.TryGetVoicePart(doc, partId, out var part) || part.Notes.Length < 2) {
                return;
            }
            var targetIds = BatchEditHelpers.ResolveTargetNoteIds(part, selectedNoteIds);
            docManager.ExecuteDocEdit(current => ProjectDocReducers.UpdateVoicePart(current, partId, vp => {
                var targetIndices = new List<int>();
                for (int i = 0; i < vp.Notes.Length; i++) {
                    if (targetIds.Contains(vp.Notes[i].Id)) {
                        targetIndices.Add(i);
                    }
                }
                if (targetIndices.Count < 2) {
                    return vp;
                }
                var list = vp.Notes.ToList();
                bool changed = false;
                for (int k = 0; k < targetIndices.Count - 1; k++) {
                    int idx = targetIndices[k];
                    int nextIdx = targetIndices[k + 1];
                    int newDur = list[nextIdx].Position - list[idx].Position;
                    if (newDur != list[idx].Duration) {
                        list[idx] = list[idx] with { Duration = newDur };
                        changed = true;
                    }
                }
                if (!changed) {
                    return vp;
                }
                list.Sort(ProjectDocReducers.CompareNotes);
                return vp with { Notes = list.ToImmutableArray() };
            }), nameKey: "command.batch.note", validateOptions: BatchEditHelpers.PartValidateOptions(partId));
        }
    }

    public class FixOverlap : BatchEdit {
        /// <summary>
        /// Fix overlapping notes.
        /// If multiple notes start at the same time, only the one with the highest tone will be kept.
        /// If one note's end is overlapped by another note, the end will be moved to the start of the next note.
        /// </summary>
        public virtual string Name => name;
        private readonly string name = $"pianoroll.menu.notes.fixoverlap";

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) {
            if (!BatchEditHelpers.TryGetVoicePart(doc, partId, out var part) || part.Notes.Length == 0) {
                return;
            }
            var targetIds = BatchEditHelpers.ResolveTargetNoteIds(part, selectedNoteIds);
            docManager.ExecuteDocEdit(current => ProjectDocReducers.UpdateVoicePart(current, partId, vp => {
                var notes = new List<NoteDoc>();
                for (int i = 0; i < vp.Notes.Length; i++) {
                    if (targetIds.Contains(vp.Notes[i].Id)) {
                        notes.Add(vp.Notes[i]);
                    }
                }
                if (notes.Count == 0) {
                    return vp;
                }
                var removedIds = new HashSet<Guid>();
                var resized = new Dictionary<Guid, int>();
                var currentNote = notes[0];
                for (int i = 1; i < notes.Count; i++) {
                    var note = notes[i];
                    if (note.Position == currentNote.Position) {
                        if (note.Tone > currentNote.Tone) {
                            removedIds.Add(currentNote.Id);
                            currentNote = note;
                        } else {
                            removedIds.Add(note.Id);
                        }
                    } else if (note.Position < currentNote.End) {
                        resized[currentNote.Id] = note.Position - currentNote.Position;
                        currentNote = note;
                    } else {
                        currentNote = note;
                    }
                }
                if (removedIds.Count == 0 && resized.Count == 0) {
                    return vp;
                }
                var list = new List<NoteDoc>(vp.Notes.Length);
                for (int i = 0; i < vp.Notes.Length; i++) {
                    var n = vp.Notes[i];
                    if (removedIds.Contains(n.Id)) {
                        continue;
                    }
                    if (resized.TryGetValue(n.Id, out int newDur)) {
                        n = n with { Duration = newDur };
                    }
                    list.Add(n);
                }
                list.Sort(ProjectDocReducers.CompareNotes);
                return vp with { Notes = list.ToImmutableArray() };
            }), nameKey: "command.batch.note", validateOptions: BatchEditHelpers.PartValidateOptions(partId));
        }
    }

    public class CommonnoteCopy : BatchEdit {
        public virtual string Name => name;
        private readonly string name = $"pianoroll.menu.notes.commonnotecopy";

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) {
            if (!BatchEditHelpers.TryGetVoicePart(doc, partId, out var part)) {
                return;
            }
            var notes = BatchEditHelpers.ResolveTargetNotes(part, selectedNoteIds);
            Commonnote.CopyToClipboard(notes, doc.Resolution);
        }
    }

    public class CommonnotePaste : BatchEdit {
        public virtual string Name => name;
        private readonly string name = $"pianoroll.menu.notes.commonnotepaste";

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) {
            if (!BatchEditHelpers.TryGetVoicePart(doc, partId, out var part)) {
                return;
            }
            var notes = Commonnote.LoadFromClipboard(doc.Resolution);
            if (notes == null || notes.Count == 0) {
                return;
            }
            int left = docManager.playPosTick;
            int minPosition = notes.Select(note => note.Position).Min();
            if (left < part.Position) {
                return;
            }
            int offset = left - minPosition - part.Position;
            var shifted = notes.Select(n => n with { Position = n.Position + offset }).ToList();
            docManager.ExecuteDocEdit(current => {
                var updated = ProjectDocReducers.AddNotes(current, partId, shifted);
                return ProjectDocReducers.UpdateVoicePart(updated, partId, p => BatchEditHelpers.EnsureDuration(p, current.Resolution));
            }, nameKey: "command.batch.note", validateOptions: BatchEditHelpers.PartValidateOptions(partId));
        }
    }

    public class HanziToPinyin : BatchEdit {
        public virtual string Name => name;
        private readonly string name = "pianoroll.menu.notes.hanzitopinyin";

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) {
            if (selectedNoteIds == null || selectedNoteIds.Count == 0 ||
                !BatchEditHelpers.TryGetVoicePart(doc, partId, out var part)) {
                return;
            }
            var selected = BatchEditHelpers.ResolveTargetNotes(part, selectedNoteIds);
            if (selected.Count == 0) {
                return;
            }
            var pinyinResult = BaseChinesePhonemizer.Romanize(selected.Select(note => note.Lyric));
            var byId = new Dictionary<Guid, string>(selected.Count);
            for (int i = 0; i < selected.Count && i < pinyinResult.Length; i++) {
                byId[selected[i].Id] = pinyinResult[i];
            }
            docManager.ExecuteDocEdit(current => ProjectDocReducers.UpdateVoicePart(current, partId, vp => {
                var builder = ImmutableArray.CreateBuilder<NoteDoc>(vp.Notes.Length);
                bool changed = false;
                for (int i = 0; i < vp.Notes.Length; i++) {
                    var note = vp.Notes[i];
                    if (byId.TryGetValue(note.Id, out var pinyin) && pinyin != note.Lyric) {
                        note = note with { Lyric = pinyin };
                        changed = true;
                    }
                    builder.Add(note);
                }
                return changed ? vp with { Notes = builder.MoveToImmutable() } : vp;
            }), nameKey: "command.batch.lyric", validateOptions: BatchEditHelpers.PartValidateOptions(partId));
        }
    }

    public class LengthenCrossfade : BatchEdit {
        public virtual string Name => name;
        private readonly string name = "pianoroll.menu.notes.lengthencrossfade";
        private readonly double ratio;

        public LengthenCrossfade(double ratio) {
            this.ratio = ratio;
        }

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) {
            if (!BatchEditHelpers.TryGetVoicePart(doc, partId, out var part) || part.Notes.Length == 0) {
                return;
            }
            if (!Execution.AppSession.Current.WorkGraph.TryGetLivePhonemes(partId, out var livePhonemes)) {
                return;
            }
            var targetIds = BatchEditHelpers.ResolveTargetNoteIds(part, selectedNoteIds);
            var updates = new List<(Guid NoteId, int PhonemeIndex, float PreutterDelta, float? OverlapDelta)>();
            var phonemes = livePhonemes.Phonemes;
            for (int i = 1; i < phonemes.Length; i++) {
                var phoneme = phonemes[i];
                var prev = phonemes[i - 1];
                if (!targetIds.Contains(phoneme.NoteId) || phoneme.PositionMs != prev.EndMs) {
                    continue;
                }
                var max = Math.Min(phoneme.MaxOtoPreutter, prev.DurationMs - 5);
                float preutterDelta = (float)(max - phoneme.AutoPreutter);
                float? overlapDelta = null;
                if (phoneme.AutoOverlap > 0) {
                    var overlap = max * ratio;
                    if (overlap > phoneme.AutoOverlap) {
                        overlapDelta = (float)(overlap - phoneme.AutoOverlap);
                    }
                }
                updates.Add((phoneme.NoteId, phoneme.PhonemeIndex, preutterDelta, overlapDelta));
            }
            if (updates.Count == 0) {
                return;
            }
            docManager.ExecuteDocEdit(current => {
                var d = current;
                foreach (var (noteId, phonemeIndex, preutterDelta, overlapDelta) in updates) {
                    d = ProjectDocReducers.UpdateNotePhonemeOverride(d, partId, noteId, phonemeIndex, o => o with {
                        PreutterDelta = preutterDelta,
                        OverlapDelta = overlapDelta ?? o.OverlapDelta,
                    });
                }
                return d;
            }, nameKey: "command.batch.note", validateOptions: BatchEditHelpers.PartValidateOptions(partId, skipPhonemizer: true));
        }
    }

    public class RandomizeTiming : BatchEdit {
        public virtual string Name => name;
        private readonly string name = "pianoroll.menu.notes.randomizetiming";

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) {
            if (!BatchEditHelpers.TryGetVoicePart(doc, partId, out var part) || part.Notes.Length == 0) {
                return;
            }
            var targetIds = BatchEditHelpers.ResolveTargetNoteIds(part, selectedNoteIds);
            docManager.ExecuteDocEdit(current => ProjectDocReducers.UpdateVoicePart(current, partId, vp => {
                const int maxTick = 20;
                var random = new Random();
                var list = vp.Notes.ToList();
                bool changed = false;
                for (int i = 0; i < list.Count; i++) {
                    var note = list[i];
                    if (!targetIds.Contains(note.Id)) {
                        continue;
                    }
                    int delta;
                    bool hasAdjacentPrev = i > 0 && list[i - 1].End == note.Position;
                    if (random.Next(2) == 0) { // +
                        var max = Math.Min(maxTick, (int)Math.Round(note.Duration / 4f));
                        delta = random.Next(max / 4, max + 1);
                    } else { // -
                        var max = maxTick;
                        if (hasAdjacentPrev) {
                            max = Math.Min(maxTick, (int)Math.Round(list[i - 1].Duration / 4f));
                        }
                        delta = -random.Next(max / 4, max + 1);
                    }
                    if (delta == 0) {
                        continue;
                    }
                    if (hasAdjacentPrev) {
                        list[i - 1] = list[i - 1] with { Duration = list[i - 1].Duration + delta };
                    }
                    list[i] = note with { Position = note.Position + delta, Duration = note.Duration - delta };
                    changed = true;
                }
                if (!changed) {
                    return vp;
                }
                list.Sort(ProjectDocReducers.CompareNotes);
                return vp with { Notes = list.ToImmutableArray() };
            }), nameKey: "command.batch.note", validateOptions: BatchEditHelpers.PartValidateOptions(partId));
        }
    }

    public class RandomizePhonemeOffset : BatchEdit {
        public virtual string Name => name;
        private readonly string name = "pianoroll.menu.notes.randomizeoffset";

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) {
            if (!BatchEditHelpers.TryGetVoicePart(doc, partId, out var part) || part.Notes.Length == 0) {
                return;
            }
            if (!Execution.AppSession.Current.WorkGraph.TryGetLivePhonemes(partId, out var livePhonemes)) {
                return;
            }
            var targetIds = BatchEditHelpers.ResolveTargetNoteIds(part, selectedNoteIds);
            const int maxTick = 20;
            var random = new Random();
            var updates = new List<(Guid NoteId, int PhonemeIndex, int Offset)>();
            var phonemes = livePhonemes.Phonemes;
            for (int i = 0; i < phonemes.Length; i++) {
                var phoneme = phonemes[i];
                if (!targetIds.Contains(phoneme.NoteId)) {
                    continue;
                }
                int offset;
                if (random.Next(2) == 0) { // +
                    var tempo = doc.TimeAxis.GetBpmAtTick(phoneme.Position);
                    var max = Math.Min(maxTick, (int)Math.Round(MusicMath.TempoTickToMs(tempo, phoneme.Duration) / 4));
                    offset = random.Next(max / 4, max + 1);
                } else { // -
                    var max = maxTick;
                    if (i > 0 && phonemes[i - 1].End == phoneme.Position) {
                        var tempo = doc.TimeAxis.GetBpmAtTick(phonemes[i - 1].Position);
                        max = Math.Min(maxTick, (int)Math.Round(MusicMath.TempoTickToMs(tempo, phonemes[i - 1].Duration) / 4));
                    }
                    offset = -random.Next(max / 4, max + 1);
                }
                updates.Add((phoneme.NoteId, phoneme.PhonemeIndex, offset));
            }
            if (updates.Count == 0) {
                return;
            }
            docManager.ExecuteDocEdit(current => {
                var d = current;
                foreach (var (noteId, phonemeIndex, offset) in updates) {
                    d = ProjectDocReducers.UpdateNotePhonemeOverride(d, partId, noteId, phonemeIndex, o => o with {
                        Offset = offset,
                    });
                }
                return d;
            }, nameKey: "command.batch.note", validateOptions: BatchEditHelpers.PartValidateOptions(partId, skipPhonemizer: true));
        }
    }

    public class RandomizeTuning : BatchEdit {
        public virtual string Name => name;
        private readonly string name = "pianoroll.menu.notes.randomizetuning";
        private readonly int max;

        public RandomizeTuning(int max) {
            this.max = max;
        }

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) {
            if (!BatchEditHelpers.TryGetVoicePart(doc, partId, out var part) || part.Notes.Length == 0) {
                return;
            }
            var targetIds = BatchEditHelpers.ResolveTargetNoteIds(part, selectedNoteIds);
            docManager.ExecuteDocEdit(current => ProjectDocReducers.UpdateVoicePart(current, partId, vp => {
                var random = new Random();
                var builder = ImmutableArray.CreateBuilder<NoteDoc>(vp.Notes.Length);
                bool changed = false;
                for (int i = 0; i < vp.Notes.Length; i++) {
                    var note = vp.Notes[i];
                    if (targetIds.Contains(note.Id)) {
                        int tuning = random.Next(2) == 0
                            ? random.Next(max / 4, max + 1)
                            : -random.Next(max / 4, max + 1);
                        if (tuning != note.Tuning) {
                            note = note with { Tuning = tuning };
                            changed = true;
                        }
                    }
                    builder.Add(note);
                }
                return changed ? vp with { Notes = builder.MoveToImmutable() } : vp;
            }), nameKey: "command.batch.note", validateOptions: BatchEditHelpers.PartValidateOptions(partId, skipPhonemizer: true, skipPhoneme: true));
        }
    }

    public class LoadRenderedPitch : BatchEdit {
        public virtual string Name => name;
        public bool IsAsync => true;
        private readonly string name = "pianoroll.menu.notes.loadrenderedpitch";

        /// <summary>
        /// Crossfade length at the edges of a partial write-back for renderers without partial retake,
        /// so the new pitch joins the pitch kept on neighbouring notes without a step.
        /// </summary>
        const double WriteBackFadeMs = 50;

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) {
            RunAsync(doc, partId, selectedNoteIds, docManager, (_, _) => { }, CancellationToken.None);
        }

        public void RunAsync(
            ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager,
            Action<int, int> setProgressCallback, CancellationToken cancellationToken) {
            // The pre-render pass holds the same ONNX locks for whole audio phrases, which
            // would cost one audio render per phrase of this edit.
            using var preRenderHold = PlaybackManager.Inst.HoldPreRender();
            RunInternal(
                doc, partId, selectedNoteIds, docManager,
                setProgressCallback, cancellationToken);
        }

        /// <summary>Live pitch only; must not replace <see cref="RunAsync"/> (BatchEdit interface).</summary>
        internal void RunLive(
            ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager,
            CancellationToken cancellationToken, PitchGenerationOptions options) {
            RunInternal(
                doc, partId, selectedNoteIds, docManager,
                (_, _) => { }, cancellationToken,
                recordUndo: false,
                showUnsupportedError: false,
                options: options);
        }

        void RunInternal(
            ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager,
            Action<int, int> setProgressCallback, CancellationToken cancellationToken,
            bool recordUndo = true, bool showUnsupportedError = true,
            PitchGenerationOptions? options = null) {
            if (!BatchEditHelpers.TryGetVoicePart(doc, partId, out var part)) {
                return;
            }
            var track = doc.GetTrackByNo(part.TrackNo);
            var renderer = Renderers.ResolveRenderer(track);
            if (track == null || renderer == null || !renderer.SupportsRenderPitch) {
                if (showUnsupportedError) {
                    var e = new MessageCustomizableException(
                        "Current renderer doesn't support generating pitch curve",
                        $"<translate:errors.editing.autopitch.unsupported>",
                        new Exception());
                    docManager.Post(new ErrorMessageNotification(e));
                }
                return;
            }
            var notes = BatchEditHelpers.ResolveTargetNotes(part, selectedNoteIds);
            var positions = notes.Select(n => n.Position + part.Position).ToHashSet();
            var allPhrases = Execution.AppSession.Current.WorkGraph.TryGetRenderPhrases(partId, out var graphPhrases)
                ? graphPhrases
                : ImmutableArray<RenderPhrase>.Empty;
            var phrases = allPhrases
                .Where(phrase => phrase.notes.Any(n => positions.Contains(phrase.position + n.position)))
                .ToArray();
            float minPitD = -1200;
            ExpressionDescriptorDoc? pitdDescriptorDoc = null;
            if (doc.TryGetExpression(Format.Ustx.PITD, out var descriptor)) {
                minPitD = descriptor.Min;
                pitdDescriptorDoc = descriptor;
            }

            int finished = 0;
            setProgressCallback(0, phrases.Length);
            var points = new List<(int x, int y, int lastX, int lastY)>();
            var cleared = new List<(int from, int to)>();
            var rendered = new List<(int x, float y)>();
            bool prefersOverride = ExpressionGraph.ExpressionGraphProgram.PrefersPitchOverride(doc, track);
            for (int ph_i = phrases.Length - 1; ph_i >= 0; ph_i--) {
                var phrase = phrases[ph_i];
                RenderPitchResult result = options != null
                    ? renderer.LoadRenderedPitch(phrase, positions, options)
                    : renderer.LoadRenderedPitch(phrase, positions);
                if (result == null) {
                    continue;
                }
                // Renderers without partial retake regenerate the whole phrase;
                // write back only the selected notes so other notes' pitch is kept.
                var retakeMask = result.retakeMask;
                float[]? fadeWeights = null;
                if (retakeMask == null && !renderer.SupportsPartialRetake) {
                    retakeMask = PitchRetake.BuildWriteBackMask(
                        phrase.position, phrase.notes.Select(n => n.position).ToArray(), positions, result.ticks);
                    if (retakeMask != null) {
                        var frameMs = result.ticks
                            .Select(t => phrase.timeAxis.TickPosToMsPos(phrase.position + t))
                            .ToArray();
                        fadeWeights = PitchRetake.BuildCrossfadeWeights(
                            retakeMask, frameMs, result.voiced, WriteBackFadeMs);
                    }
                }
                CollectPhraseRenderedPitch(
                    result, phrase.position - part.Position, phrase.duration, phrase.leading,
                    cleared, rendered, retakeMask);
                if (cancellationToken.IsCancellationRequested) break;
                if (prefersOverride) {
                    finished += 1;
                    setProgressCallback(finished, phrases.Length);
                    continue;
                }
                foreach (var (start, end) in PitchRetake.GetRetakeFrameRanges(
                    retakeMask, result.tones.Length)) {
                    int? lastX = null;
                    int? lastY = null;
                    for (int i = start; i < end; i++) {
                        if (result.tones[i] < 0) {
                            continue;
                        }
                        if (result.voiced != null && i < result.voiced.Length && !result.voiced[i]) {
                            continue;
                        }
                        int x = phrase.position - part.Position + (int)result.ticks[i];
                        if (result.ticks[i] < 0) {
                            if (i + 1 < result.ticks.Length && result.ticks[i + 1] > 0) { } else
                                continue;
                        }
                        if (x >= phrase.position + phrase.duration) {
                            i = end - 1;
                        }
                        int pitchIndex = Math.Clamp((x - (phrase.position - part.Position - phrase.leading)) / 5, 0, phrase.pitches.Length - 1);
                        float basePitch = phrase.pitchesBeforeDeviation[pitchIndex];
                        int y = (int)(result.tones[i] * 100 - basePitch);
                        if (fadeWeights != null && i < fadeWeights.Length && fadeWeights[i] < 1) {
                            float existingPitD = phrase.pitches[pitchIndex] - basePitch;
                            y = (int)(existingPitD + (y - existingPitD) * fadeWeights[i]);
                        }
                        lastX ??= x;
                        lastY ??= y;
                        if (y > minPitD) {
                            points.Add((x, y, lastX.Value, lastY.Value));
                        }
                        lastX = x;
                        lastY = y;
                    }
                }
                finished += 1;
                setProgressCallback(finished, phrases.Length);
            }

            if (points.Count == 0 && cleared.Count == 0) {
                return;
            }
            if (!recordUndo && cancellationToken.IsCancellationRequested) {
                return;
            }
            var validateOptions = BatchEditHelpers.PartValidateOptions(partId, skipPhonemizer: true, skipPhoneme: true);
            Func<ProjectDoc, ProjectDoc> reducer = current => ProjectDocReducers.UpdateVoicePart(current, partId, vp => {
                var updated = vp;
                if (points.Count > 0 && pitdDescriptorDoc != null) {
                    var nextCurve = CurveDoc.WithSegments(
                        Format.Ustx.PITD, vp.FindCurve(Format.Ustx.PITD), points,
                        pitdDescriptorDoc.DefaultValue, pitdDescriptorDoc.Min, pitdDescriptorDoc.Max);
                    int idx = -1;
                    for (int i = 0; i < updated.Curves.Length; i++) {
                        if (updated.Curves[i].Abbr == Format.Ustx.PITD) {
                            idx = i;
                            break;
                        }
                    }
                    updated = idx >= 0
                        ? updated with { Curves = updated.Curves.SetItem(idx, nextCurve) }
                        : updated with { Curves = updated.Curves.Add(nextCurve) };
                }
                if (cleared.Count > 0 && current.TryGetExpression(Format.Ustx.RPIT, out _)) {
                    var nextMasked = MaskedCurveDoc.WithClearedAndValues(
                        Format.Ustx.RPIT, vp.FindMaskedCurve(Format.Ustx.RPIT), cleared, rendered);
                    updated = updated.WithMaskedCurve(Format.Ustx.RPIT, nextMasked);
                }
                return updated;
            });

            Execution.AppSession.Current.Lanes.Ui.TryPost(() => {
                if (!recordUndo && cancellationToken.IsCancellationRequested) {
                    return;
                }
                if (recordUndo) {
                    docManager.ExecuteDocEdit(reducer, nameKey: "command.batch.note", validateOptions: validateOptions);
                } else {
                    docManager.ApplyTransientDocEdit(reducer, validateOptions, preRender: options?.FastRealtime != true);
                }
            });
        }

        /// <summary>
        /// <see cref="CollectRenderedPitch"/> for one phrase, with the cleared ranges limited to the phrase's own span.
        /// The result's padding (1 s for Voicevox) overlaps the neighbouring phrases; clearing there would erase
        /// their rendered pitch. Call it once per phrase, with the mask of the frames that are written back.
        /// </summary>
        /// <param name="phraseStart">The part-relative tick of the phrase.</param>
        /// <param name="duration">The length of the phrase in ticks.</param>
        /// <param name="leading">The ticks before the phrase start that the phrase's first phoneme occupies.</param>
        internal static void CollectPhraseRenderedPitch(RenderPitchResult result, int phraseStart, int duration,
                int leading, List<(int from, int to)> cleared, List<(int x, float y)> values, bool[]? retakeMask) {
            int clearedBefore = cleared.Count;
            CollectRenderedPitch(result, phraseStart, duration, cleared, values, retakeMask);
            ClampRanges(cleared, clearedBefore, phraseStart - leading, phraseStart + duration);
        }

        /// <summary>
        /// Limits the ranges from <paramref name="startIndex"/> on to [<paramref name="min"/>, <paramref name="max"/>],
        /// dropping those left empty. A phrase's result also covers its silent padding, which overlaps the
        /// neighbouring phrases; clearing the pitch stored there would erase pitch the phrase does not own.
        /// </summary>
        internal static void ClampRanges(List<(int from, int to)> ranges, int startIndex, int min, int max) {
            for (int i = ranges.Count - 1; i >= startIndex; i--) {
                var (from, to) = ranges[i];
                from = Math.Max(from, min);
                to = Math.Min(to, max);
                if (from >= to) {
                    ranges.RemoveAt(i);
                } else {
                    ranges[i] = (from, to);
                }
            }
        }

        /// <summary>
        /// A result's pitch resampled onto the masked curve grid, in absolute cents: the part-relative tick ranges it
        /// retakes, and values on the grid between voiced frames, linear from frame to frame. Padding, unvoiced
        /// frames and rests leave gaps.
        /// </summary>
        /// <param name="offset">The part-relative tick of the result's tick 0, i.e. of the phrase.</param>
        /// <param name="limit">The last tick of the phrase, relative to it; frames after it are padding.</param>
        /// <param name="retakeMask">The frames written back, if not the result's own mask (see
        /// <see cref="PitchRetake.BuildWriteBackMask"/>).</param>
        internal static void CollectRenderedPitch(RenderPitchResult result, int offset, int limit,
                List<(int from, int to)> cleared, List<(int x, float y)> values, bool[]? retakeMask = null) {
            bool Voiced(int i) => result.tones[i] >= 0 && result.ticks[i] <= limit
                && (result.voiced == null || i >= result.voiced.Length || result.voiced[i]);
            foreach (var (start, end) in PitchRetake.GetRetakeFrameRanges(
                    retakeMask ?? result.retakeMask, result.tones.Length)) {
                cleared.Add((offset + (int)Math.Floor(result.ticks[start]), offset + (int)Math.Ceiling(result.ticks[end - 1])));
                int i = start;
                while (i < end) {
                    if (!Voiced(i)) {
                        i++;
                        continue;
                    }
                    int last = i;
                    while (last + 1 < end && Voiced(last + 1)) {
                        last++;
                    }
                    int k = i;
                    int first = (int)Math.Ceiling((offset + result.ticks[i]) / CurveDoc.Interval) * CurveDoc.Interval;
                    for (int x = first; x <= offset + result.ticks[last]; x += CurveDoc.Interval) {
                        double tick = x - offset;
                        while (k < last && result.ticks[k + 1] <= tick) {
                            k++;
                        }
                        float y = k == last || result.ticks[k + 1] == result.ticks[k]
                            ? result.tones[k]
                            : (float)(result.tones[k] + (tick - result.ticks[k]) / (result.ticks[k + 1] - result.ticks[k])
                                * (result.tones[k + 1] - result.tones[k]));
                        values.Add((x, y * 100));
                    }
                    i = last + 1;
                }
            }
        }
    }

    public class BakePitch : BatchEdit {
        public virtual string Name => name;
        private readonly string name = "pianoroll.menu.notes.bakepitch";

        struct Point {
            public int X;
            public double Y;
            public PitchPointShape shape;
            public Point(int X, double Y, PitchPointShape shape = PitchPointShape.l) {
                this.X = X;
                this.Y = Y;
                this.shape = shape;
            }

            public Point ChangeShape(PitchPointShape shape) => new Point(X, Y, shape);
        }

        double deltaY(Point pt, Point lineStart, Point lineEnd, PitchPointShape shape) {
            return pt.Y - MusicMath.InterpolateShape(lineStart.X, lineEnd.X, lineStart.Y, lineEnd.Y, pt.X, shape);
        }

        PitchPointShape DetermineShape(Point start, Point middle, Point end) {
            if (start.Y == end.Y) {
                return PitchPointShape.l;
            }
            var k = (middle.Y - start.Y) / (end.Y - start.Y);
            if (k > 0.67) {
                return PitchPointShape.o;
            }
            if (k < 0.33) {
                return PitchPointShape.i;
            }
            return PitchPointShape.l;
        }

        List<Point> simplifyShape(List<Point> pointList, double epsilon) {
            if (pointList.Count <= 2) {
                return pointList;
            }
            var middlePoint = pointList[pointList.Count / 2];
            var startPoint = pointList[0];
            var endPoint = pointList[^1];
            var shape = DetermineShape(startPoint, middlePoint, endPoint);

            var dmax = 0.0;
            var index = 0;
            var end = pointList.Count - 1;
            for (var i = 1; i < end; i++) {
                var d = Math.Abs(deltaY(pointList[i], pointList[0], pointList[end], shape));
                if (d > dmax) {
                    index = i;
                    dmax = d;
                }
            }
            var results = new List<Point>();
            if (dmax > epsilon) {
                var recResults1 = simplifyShape(pointList.GetRange(0, index + 1), epsilon);
                var recResults2 = simplifyShape(pointList.GetRange(index, pointList.Count - index), epsilon);
                results.AddRange(recResults1);
                results.AddRange(recResults2);
                if (results.Count < 2) {
                    throw new Exception("Problem assembling output");
                }
            } else {
                results.Add(pointList[0].ChangeShape(shape));
            }
            return results;
        }

        public static int LastIndexOfMin<T>(IList<T> self, Func<T, double> selector, int startIndex, int endIndex) {
            if (self == null) {
                throw new ArgumentNullException(nameof(self));
            }
            if (self.Count == 0) {
                throw new ArgumentException("List is empty.", nameof(self));
            }
            var min = selector(self[endIndex - 1]);
            int minIndex = endIndex - 1;
            for (int i = endIndex - 1; i >= startIndex; --i) {
                var value = selector(self[i]);
                if (value < min) {
                    min = value;
                    minIndex = i;
                }
            }
            return minIndex;
        }

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) {
            if (!BatchEditHelpers.TryGetVoicePart(doc, partId, out var part) || part.Notes.Length == 0) {
                return;
            }
            const int pitchInterval = 5;
            var targetNotes = BatchEditHelpers.ResolveTargetNotes(part, selectedNoteIds);
            var targetIds = targetNotes.Select(n => n.Id).ToHashSet();
            var positions = targetNotes.Select(n => n.Position + part.Position).ToHashSet();
            var allPhrases = Execution.AppSession.Current.WorkGraph.TryGetRenderPhrases(partId, out var graphPhrases)
                ? graphPhrases
                : ImmutableArray<RenderPhrase>.Empty;
            var phrases = allPhrases
                .Where(phrase => phrase.notes.Any(n => positions.Contains(phrase.position + n.position)));

            var pitchPointsPerNote = new Dictionary<int, (int StartTick, int EndTick, List<PitchPointDoc> Pitch)>();
            foreach (var phrase in phrases) {
                var pitchStart = -phrase.leading;
                var pitches = phrase.pitches;
                var points = Enumerable.Zip(
                    Enumerable.Range(0, pitches.Length),
                    pitches,
                    (i, pitch) => new Point(pitchStart + i * pitchInterval, pitch)
                ).ToList();

                var mustIncludeIndices = phrase.notes
                    .SelectMany(n => new[] {
                        n.position,
                        n.duration > 160 ? n.end - 80 : n.position + n.duration / 2 })
                    .Select(t => (t - pitchStart) / pitchInterval)
                    .Prepend(0)
                    .Append(points.Count - 1)
                    .ToList();
                points = mustIncludeIndices.Zip(mustIncludeIndices.Skip(1),
                        (a, b) => simplifyShape(points.GetRange(a, b - a), 10))
                    .SelectMany(x => x).Append(points[^1]).ToList();

                int idx = 0;
                var note_boundaries = new int[phrase.notes.Length + 1];
                note_boundaries[0] = 2;
                for (int i = 0; i < phrase.notes.Length; i++) {
                    var note = phrase.notes[i];
                    while (idx < points.Count && points[idx].X < note.end) {
                        idx++;
                    }
                    note_boundaries[i + 1] = idx;
                }
                var adjusted_boundaries = new int[phrase.notes.Length + 1];
                adjusted_boundaries[0] = 2;
                for (int i = 0; i < phrase.notes.Length - 1; i++) {
                    var note = phrase.notes[i];
                    var notePitch = note.tone * 100;
                    var zero_point = Enumerable.Range(0, note_boundaries[i + 1] - note_boundaries[i])
                        .Select(j => note_boundaries[i + 1] - 1 - j)
                        .Where(j => (points[j].Y - notePitch) * (points[j - 1].Y - notePitch) <= 0)
                        .DefaultIfEmpty(-1)
                        .First();
                    if (zero_point != -1) {
                        adjusted_boundaries[i + 1] = zero_point + 1;
                    } else {
                        adjusted_boundaries[i + 1] = LastIndexOfMin(points, p => Math.Abs(p.Y - notePitch), note_boundaries[i], note_boundaries[i + 1]) + 2;
                    }
                }
                adjusted_boundaries[^1] = note_boundaries[^1];
                for (int i = 0; i < phrase.notes.Length; i++) {
                    var note = phrase.notes[i];
                    var pitch = points.GetRange(adjusted_boundaries[i] - 2, adjusted_boundaries[i + 1] - (adjusted_boundaries[i] - 2))
                        .Select(p => new PitchPointDoc(
                            (float)doc.TimeAxis.MsBetweenTickPos(note.position + part.Position, p.X + part.Position),
                            (float)(p.Y - note.tone * 100) / 10,
                            p.shape))
                        .ToList();
                    if (pitch.Count > 0) {
                        var last = pitch[^1];
                        pitch[^1] = last with { Y = 0 };
                    }
                    pitchPointsPerNote[note.position + phrase.position - part.Position] = (
                        points[adjusted_boundaries[i] - 2].X + phrase.position,
                        points[adjusted_boundaries[i + 1] - 1].X + phrase.position,
                        pitch);
                }
            }

            docManager.ExecuteDocEdit(current => ProjectDocReducers.UpdateVoicePart(current, partId, vp => {
                var builder = ImmutableArray.CreateBuilder<NoteDoc>(vp.Notes.Length);
                var pitdRanges = new List<(int start, int end)>();
                for (int i = 0; i < vp.Notes.Length; i++) {
                    var note = vp.Notes[i];
                    if (targetIds.Contains(note.Id)) {
                        if (pitchPointsPerNote.TryGetValue(note.Position, out var tickRangeAndPitch)) {
                            note = note with {
                                Pitch = new PitchDoc(tickRangeAndPitch.Pitch.ToImmutableArray(), SnapFirst: true),
                            };
                            pitdRanges.Add((tickRangeAndPitch.StartTick - vp.Position, tickRangeAndPitch.EndTick - vp.Position));
                        }
                        if (note.Vibrato.Length > 0) {
                            note = note with { Vibrato = note.Vibrato with { Length = 0 } };
                        }
                        if (note.PhonemeExpressions.Any(e => e.Abbr == Format.Ustx.MODP)) {
                            note = note with {
                                PhonemeExpressions = note.PhonemeExpressions
                                    .Where(e => e.Abbr != Format.Ustx.MODP)
                                    .ToImmutableArray(),
                            };
                        }
                    }
                    builder.Add(note);
                }
                var updated = vp with { Notes = builder.MoveToImmutable() };
                if (pitdRanges.Count > 0) {
                    foreach (var (start, end) in pitdRanges) {
                        var patched = BatchEditHelpers.PasteCurveRange(current, updated, Format.Ustx.PITD, start, 0, end, 0);
                        int idx = -1;
                        for (int c = 0; c < updated.Curves.Length; c++) {
                            if (updated.Curves[c].Abbr == Format.Ustx.PITD) {
                                idx = c;
                                break;
                            }
                        }
                        updated = idx >= 0
                            ? updated with { Curves = updated.Curves.SetItem(idx, patched) }
                            : updated with { Curves = updated.Curves.Add(patched) };
                    }
                }
                return updated;
            }), nameKey: "command.batch.note", validateOptions: BatchEditHelpers.PartValidateOptions(partId, skipPhonemizer: true, skipPhoneme: true));
        }
    }

    public class RefreshRealCurves : BatchEdit {
        public virtual string Name => name;
        public bool IsAsync => true;
        private readonly string name = "pianoroll.menu.notes.refreshrealcurves";

        public void Run(ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager) {
            RunAsync(doc, partId, selectedNoteIds, docManager, (_, _) => { }, CancellationToken.None);
        }

        public void RunAsync(
            ProjectDoc doc, Guid partId, IReadOnlyList<Guid> selectedNoteIds, DocManager docManager,
            Action<int, int> setProgressCallback, CancellationToken cancellationToken) {
            if (!BatchEditHelpers.TryGetVoicePart(doc, partId, out var part)) {
                return;
            }
            var track = doc.GetTrackByNo(part.TrackNo);
            var renderer = Renderers.ResolveRenderer(track);
            if (renderer == null || !renderer.SupportsRealCurve) {
                docManager.Post(new ErrorMessageNotification("Not supported"));
                return;
            }

            using var preRenderHold = PlaybackManager.Inst.HoldPreRender();
            var partPhrases = Execution.AppSession.Current.WorkGraph.TryGetRenderPhrases(partId, out var graphPhrases)
                ? graphPhrases
                : ImmutableArray<RenderPhrase>.Empty;
            int finished = 0;
            setProgressCallback(0, partPhrases.Length);
            var newXsDict = new Dictionary<string, List<int>>();
            var newYsDict = new Dictionary<string, List<int>>();
            for (int ph_i = 0; ph_i < partPhrases.Length; ++ph_i) {
                var phrase = partPhrases[ph_i];
                var results = renderer.LoadRenderedRealCurves(phrase);
                if (results.Count == 0) {
                    continue;
                }
                if (cancellationToken.IsCancellationRequested) break;
                foreach (var result in results) {
                    if (!newXsDict.TryGetValue(result.abbr, out var xs)) {
                        xs = new List<int>();
                        newXsDict[result.abbr] = xs;
                        newYsDict[result.abbr] = new List<int>();
                    }
                    var ys = newYsDict[result.abbr];
                    var ticks = result.ticks.Select(t => phrase.position - part.Position + (int)t).ToArray();
                    if (ticks.Length == 0) {
                        continue;
                    }
                    while (xs.Count > 0 && xs[^1] >= ticks[0]) {
                        xs.RemoveAt(xs.Count - 1);
                        ys.RemoveAt(ys.Count - 1);
                    }
                    xs.Add(ticks[0]);
                    ys.Add(-1);
                    xs.AddRange(ticks);
                    ys.AddRange(result.values.Select(v => (int)(v * 1000.0)));
                }
                finished += 1;
                setProgressCallback(finished, partPhrases.Length);
            }

            if (newXsDict.Count == 0) {
                return;
            }
            var validateOptions = BatchEditHelpers.PartValidateOptions(partId, skipPhonemizer: true, skipPhoneme: true);
            Execution.AppSession.Current.Lanes.Ui.TryPost(() => {
                docManager.ExecuteDocEdit(current => ProjectDocReducers.UpdateVoicePart(current, partId, vp => {
                    var curves = vp.Curves;
                    foreach (var kv in newXsDict) {
                        string abbr = kv.Key;
                        var realXs = kv.Value.ToImmutableArray();
                        var realYs = newYsDict[abbr].ToImmutableArray();
                        int idx = -1;
                        for (int i = 0; i < curves.Length; i++) {
                            if (curves[i].Abbr == abbr) {
                                idx = i;
                                break;
                            }
                        }
                        if (idx >= 0) {
                            curves = curves.SetItem(idx, curves[idx] with { RealXs = realXs, RealYs = realYs });
                        } else {
                            curves = curves.Add(new CurveDoc(abbr, ImmutableArray<int>.Empty, ImmutableArray<int>.Empty, realXs, realYs));
                        }
                    }
                    return vp with { Curves = curves };
                }), nameKey: "command.batch.note", validateOptions: validateOptions);
            });
        }
    }
}
