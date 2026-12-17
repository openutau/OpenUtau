using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core {
    public abstract class NoteCommand : DocEditCommand {
        public readonly UNote[] Notes;
        public readonly UVoicePart? Part;
        public Guid PartId { get; }
        public Guid[] TargetNoteIds { get; }
        public override ValidateOptions ValidateOptions => new ValidateOptions {
            SkipTiming = true,
            Part = Part,
            PartId = PartId,
        };
        public NoteCommand(UVoicePart part, UNote note) {
            Part = part;
            PartId = part.Id;
            Notes = new UNote[] { note };
            TargetNoteIds = new Guid[] { note.Id };
        }
        public NoteCommand(UVoicePart part, IEnumerable<UNote> notes) {
            Part = part;
            PartId = part.Id;
            Notes = notes.ToArray();
            TargetNoteIds = new Guid[Notes.Length];
            for (int i = 0; i < Notes.Length; i++) {
                TargetNoteIds[i] = Notes[i].Id;
            }
        }
        protected NoteCommand(Guid partId, Guid noteId) {
            PartId = partId;
            Notes = Array.Empty<UNote>();
            TargetNoteIds = new Guid[] { noteId };
        }
        protected NoteCommand(Guid partId, IEnumerable<Guid> noteIds) {
            PartId = partId;
            Notes = Array.Empty<UNote>();
            TargetNoteIds = noteIds.ToArray();
        }
        protected HashSet<Guid> NoteIds() {
            var ids = new HashSet<Guid>(TargetNoteIds.Length);
            for (int i = 0; i < TargetNoteIds.Length; i++) {
                ids.Add(TargetNoteIds[i]);
            }
            return ids;
        }
        protected static ProjectDoc EnsurePartDurationForLastNote(ProjectDoc doc, Guid partId, Guid lastNoteId) {
            if (!doc.TryGetPart(partId, out var part) || part is not VoicePartDoc vp) {
                return doc;
            }
            for (int i = vp.Notes.Length - 1; i >= 0; i--) {
                if (vp.Notes[i].Id == lastNoteId) {
                    doc.TimeAxis.TickPosToBarBeat(vp.Position + vp.Notes[i].End - 1, out int bar, out int _, out int _);
                    int minDurTick = doc.TimeAxis.BarBeatToTickPos(bar + 2, 0) - vp.Position;
                    return vp.Duration < minDurTick ? ProjectDocReducers.ResizePart(doc, partId, minDurTick) : doc;
                }
            }
            return doc;
        }
    }

    public class AddNoteCommand : NoteCommand {
        readonly UProject? project;
        readonly NoteDoc[]? docNotes;
        public AddNoteCommand(UVoicePart part, UNote note, UProject? project = null) : base(part, note) {
            this.project = project;
        }
        public AddNoteCommand(UVoicePart part, List<UNote> notes, UProject? project = null) : base(part, notes) {
            this.project = project;
        }
        public AddNoteCommand(Guid partId, NoteDoc note) : base(partId, note.Id) {
            docNotes = new[] { note };
        }
        public AddNoteCommand(Guid partId, IReadOnlyList<NoteDoc> notes) : base(partId, notes.Select(n => n.Id)) {
            docNotes = notes.ToArray();
        }
        public override string ToString() => "Add note";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            var existingIds = new HashSet<Guid>();
            for (int p = 0; p < doc.Parts.Length; p++) {
                if (doc.Parts[p] is VoicePartDoc vp) {
                    for (int i = 0; i < vp.Notes.Length; i++) {
                        existingIds.Add(vp.Notes[i].Id);
                    }
                }
            }
            NoteDoc[] noteDocs;
            if (docNotes != null) {
                noteDocs = new NoteDoc[docNotes.Length];
                for (int i = 0; i < docNotes.Length; i++) {
                    var n = docNotes[i];
                    if (n.Id == Guid.Empty || !existingIds.Add(n.Id)) {
                        Guid next;
                        do {
                            next = Guid.NewGuid();
                        } while (!existingIds.Add(next));
                        n = n with { Id = next };
                        TargetNoteIds[i] = next;
                    }
                    noteDocs[i] = n;
                }
            } else {
                foreach (var note in Notes) {
                    if (note.Id == Guid.Empty || !existingIds.Add(note.Id)) {
                        Guid next;
                        do {
                            next = Guid.NewGuid();
                        } while (!existingIds.Add(next));
                        note.Id = next;
                    }
                }
                noteDocs = new NoteDoc[Notes.Length];
                for (int i = 0; i < Notes.Length; i++) {
                    noteDocs[i] = MutableProjectBridge.FromMutable(Notes[i]);
                    TargetNoteIds[i] = Notes[i].Id;
                }
            }
            var nextDoc = ProjectDocReducers.AddNotes(doc, PartId, noteDocs);
            if (noteDocs.Length > 0) {
                nextDoc = EnsurePartDurationForLastNote(nextDoc, PartId, noteDocs[^1].Id);
            }
            return nextDoc;
        }
    }

    public class RemoveNoteCommand : NoteCommand {
        public RemoveNoteCommand(UVoicePart part, UNote note, UProject? project = null) : base(part, note) { }
        public RemoveNoteCommand(UVoicePart part, List<UNote> notes, UProject? project = null) : base(part, notes) { }
        public RemoveNoteCommand(Guid partId, Guid noteId) : base(partId, noteId) { }
        public RemoveNoteCommand(Guid partId, IEnumerable<Guid> noteIds) : base(partId, noteIds) { }
        public override string ToString() => "Remove note";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.RemoveNotes(doc, PartId, NoteIds());
    }

    public class MoveNoteCommand : NoteCommand {
        readonly int DeltaPos, DeltaNoteNum;
        public MoveNoteCommand(UVoicePart part, UNote note, int deltaPos, int deltaNoteNum) : base(part, note) {
            DeltaPos = deltaPos;
            DeltaNoteNum = deltaNoteNum;
        }
        public MoveNoteCommand(UVoicePart part, List<UNote> notes, int deltaPos, int deltaNoteNum) : base(part, notes) {
            DeltaPos = deltaPos;
            DeltaNoteNum = deltaNoteNum;
        }
        public MoveNoteCommand(Guid partId, Guid noteId, int deltaPos, int deltaNoteNum) : base(partId, noteId) {
            DeltaPos = deltaPos;
            DeltaNoteNum = deltaNoteNum;
        }
        public MoveNoteCommand(Guid partId, IEnumerable<Guid> noteIds, int deltaPos, int deltaNoteNum) : base(partId, noteIds) {
            DeltaPos = deltaPos;
            DeltaNoteNum = deltaNoteNum;
        }
        public override string ToString() => $"Move {TargetNoteIds.Length} notes";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            var next = ProjectDocReducers.MoveNotes(doc, PartId, NoteIds(), DeltaPos, DeltaNoteNum);
            if (TargetNoteIds.Length > 0) {
                next = EnsurePartDurationForLastNote(next, PartId, TargetNoteIds[^1]);
            }
            return next;
        }
    }

    public class ResizeNoteCommand : NoteCommand {
        readonly int DeltaDur;
        public ResizeNoteCommand(UVoicePart part, UNote note, int deltaDur) : base(part, note) {
            DeltaDur = deltaDur;
        }
        public ResizeNoteCommand(UVoicePart part, List<UNote> notes, int deltaDur) : base(part, notes) {
            DeltaDur = deltaDur;
        }
        public ResizeNoteCommand(Guid partId, Guid noteId, int deltaDur) : base(partId, noteId) {
            DeltaDur = deltaDur;
        }
        public ResizeNoteCommand(Guid partId, IEnumerable<Guid> noteIds, int deltaDur) : base(partId, noteIds) {
            DeltaDur = deltaDur;
        }
        public override string ToString() => $"Change {TargetNoteIds.Length} notes duration";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            var next = ProjectDocReducers.ResizeNotes(doc, PartId, NoteIds(), DeltaDur);
            if (TargetNoteIds.Length > 0) {
                next = EnsurePartDurationForLastNote(next, PartId, TargetNoteIds[^1]);
            }
            return next;
        }
    }

    public class ChangeNoteLyricCommand : NoteCommand {
        readonly string[] NewLyrics;
        public ChangeNoteLyricCommand(UVoicePart part, UNote note, string newLyric) : base(part, note) {
            NewLyrics = new string[] { newLyric };
        }
        public ChangeNoteLyricCommand(UVoicePart part, UNote[] notes, string[] newLyrics) : base(part, notes) {
            if (notes.Length != newLyrics.Length) {
                throw new ArgumentException($"notes count {notes.Length} and lyrics count {newLyrics.Length} does not match.");
            }
            NewLyrics = newLyrics;
        }
        public ChangeNoteLyricCommand(Guid partId, Guid noteId, string newLyric) : base(partId, noteId) {
            NewLyrics = new string[] { newLyric };
        }
        public ChangeNoteLyricCommand(Guid partId, Guid[] noteIds, string[] newLyrics) : base(partId, noteIds) {
            if (noteIds.Length != newLyrics.Length) {
                throw new ArgumentException($"notes count {noteIds.Length} and lyrics count {newLyrics.Length} does not match.");
            }
            NewLyrics = newLyrics;
        }
        public override string ToString() => "Change notes lyric";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            if (TargetNoteIds.Length == 0) {
                return doc;
            }
            if (TargetNoteIds.Length == 1) {
                string lyric = NewLyrics[0];
                return ProjectDocReducers.UpdateNote(doc, PartId, TargetNoteIds[0],
                    n => n.Lyric == lyric ? n : n with { Lyric = lyric });
            }
            var map = new Dictionary<Guid, string>(TargetNoteIds.Length);
            var ids = new HashSet<Guid>(TargetNoteIds.Length);
            for (int i = 0; i < TargetNoteIds.Length; i++) {
                map[TargetNoteIds[i]] = NewLyrics[i];
                ids.Add(TargetNoteIds[i]);
            }
            return ProjectDocReducers.UpdateNotes(doc, PartId, ids,
                n => map.TryGetValue(n.Id, out var lyric) && n.Lyric != lyric ? n with { Lyric = lyric } : n);
        }
    }

    public class ChangeNoteTuningCommand : NoteCommand {
        readonly int[] NewTuning;
        public ChangeNoteTuningCommand(UVoicePart part, UNote note, int newTuning) : base(part, note) {
            NewTuning = new int[] { newTuning };
        }
        public ChangeNoteTuningCommand(UVoicePart part, UNote[] notes, int[] newTuning) : base(part, notes) {
            if (notes.Length != newTuning.Length) {
                throw new ArgumentException($"notes count {notes.Length} and Tunings count {newTuning.Length} does not match.");
            }
            NewTuning = newTuning;
        }
        public override string ToString() => "Change notes Tuning";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            if (TargetNoteIds.Length == 0) {
                return doc;
            }
            if (TargetNoteIds.Length == 1) {
                int tuning = NewTuning[0];
                return ProjectDocReducers.UpdateNote(doc, PartId, TargetNoteIds[0],
                    n => n.Tuning == tuning ? n : n with { Tuning = tuning });
            }
            var map = new Dictionary<Guid, int>(TargetNoteIds.Length);
            var ids = new HashSet<Guid>(TargetNoteIds.Length);
            for (int i = 0; i < TargetNoteIds.Length; i++) {
                map[TargetNoteIds[i]] = NewTuning[i];
                ids.Add(TargetNoteIds[i]);
            }
            return ProjectDocReducers.UpdateNotes(doc, PartId, ids,
                n => map.TryGetValue(n.Id, out var tuning) && n.Tuning != tuning ? n with { Tuning = tuning } : n);
        }
    }

    public abstract class VibratoCommand : NoteCommand {
        protected readonly UNote? note;
        protected readonly Guid noteId;
        public VibratoCommand(UVoicePart part, UNote note) : base(part, note) {
            this.note = note;
            noteId = note.Id;
        }
        protected VibratoCommand(Guid partId, Guid noteId) : base(partId, noteId) {
            this.noteId = noteId;
        }
        public override ValidateOptions ValidateOptions => new ValidateOptions {
            SkipTiming = true,
            Part = Part,
            PartId = PartId,
            SkipPhonemizer = true,
            SkipPhoneme = true,
        };
    }

    public class SetVibratoCommand : VibratoCommand {
        readonly VibratoDoc newVibrato;
        public SetVibratoCommand(UVoicePart part, UNote note, UVibrato vibrato) : base(part, note) {
            newVibrato = new VibratoDoc(
                vibrato.length, vibrato.period, vibrato.depth,
                vibrato.@in, vibrato.@out, vibrato.shift, vibrato.drift, vibrato.volLink);
        }
        public override string ToString() => "Change vibrato";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.UpdateNote(doc, PartId, noteId,
                n => n.Vibrato == newVibrato ? n : n with { Vibrato = newVibrato });
    }

    public class VibratoLengthCommand : VibratoCommand {
        readonly float newLength;
        public VibratoLengthCommand(UVoicePart part, UNote note, float length) : base(part, note) {
            newLength = Math.Clamp(length, 0, 100);
        }
        public VibratoLengthCommand(Guid partId, Guid noteId, float length) : base(partId, noteId) {
            newLength = Math.Clamp(length, 0, 100);
        }
        public override string ToString() => "Change vibrato length";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.UpdateNote(doc, PartId, noteId,
                n => n.Vibrato.Length == newLength ? n : n with { Vibrato = n.Vibrato with { Length = newLength } });
    }

    public class VibratoFadeInCommand : VibratoCommand {
        readonly float newFadeIn;
        public VibratoFadeInCommand(UVoicePart part, UNote note, float fadeIn) : base(part, note) {
            newFadeIn = Math.Clamp(fadeIn, 0, 100);
        }
        public VibratoFadeInCommand(Guid partId, Guid noteId, float fadeIn) : base(partId, noteId) {
            newFadeIn = Math.Clamp(fadeIn, 0, 100);
        }
        public override string ToString() => "Change vibrato fade in";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.UpdateNote(doc, PartId, noteId, n => {
                float outVal = Math.Min(n.Vibrato.Out, 100 - newFadeIn);
                var nextVib = n.Vibrato with { In = newFadeIn, Out = outVal };
                return nextVib == n.Vibrato ? n : n with { Vibrato = nextVib };
            });
    }

    public class VibratoFadeOutCommand : VibratoCommand {
        readonly float newFadeOut;
        public VibratoFadeOutCommand(UVoicePart part, UNote note, float fadeOut) : base(part, note) {
            newFadeOut = Math.Clamp(fadeOut, 0, 100);
        }
        public VibratoFadeOutCommand(Guid partId, Guid noteId, float fadeOut) : base(partId, noteId) {
            newFadeOut = Math.Clamp(fadeOut, 0, 100);
        }
        public override string ToString() => "Change vibrato fade out";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.UpdateNote(doc, PartId, noteId, n => {
                float inVal = Math.Min(n.Vibrato.In, 100 - newFadeOut);
                var nextVib = n.Vibrato with { Out = newFadeOut, In = inVal };
                return nextVib == n.Vibrato ? n : n with { Vibrato = nextVib };
            });
    }

    public class VibratoDepthCommand : VibratoCommand {
        readonly float newDepth;
        public VibratoDepthCommand(UVoicePart part, UNote note, float depth) : base(part, note) {
            newDepth = Math.Clamp(depth, 5, 200);
        }
        public VibratoDepthCommand(Guid partId, Guid noteId, float depth) : base(partId, noteId) {
            newDepth = Math.Clamp(depth, 5, 200);
        }
        public override string ToString() => "Change vibrato depth";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.UpdateNote(doc, PartId, noteId,
                n => n.Vibrato.Depth == newDepth ? n : n with { Vibrato = n.Vibrato with { Depth = newDepth } });
    }

    public class VibratoPeriodCommand : VibratoCommand {
        readonly float newPeriod;
        public VibratoPeriodCommand(UVoicePart part, UNote note, float period) : base(part, note) {
            newPeriod = Math.Clamp(period, 5, 500);
        }
        public VibratoPeriodCommand(Guid partId, Guid noteId, float period) : base(partId, noteId) {
            newPeriod = Math.Clamp(period, 5, 500);
        }
        public override string ToString() => "Change vibrato period";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.UpdateNote(doc, PartId, noteId,
                n => n.Vibrato.Period == newPeriod ? n : n with { Vibrato = n.Vibrato with { Period = newPeriod } });
    }

    public class VibratoShiftCommand : VibratoCommand {
        readonly float newShift;
        public VibratoShiftCommand(UVoicePart part, UNote note, float shift) : base(part, note) {
            newShift = Math.Clamp(shift, 0, 100);
        }
        public VibratoShiftCommand(Guid partId, Guid noteId, float shift) : base(partId, noteId) {
            newShift = Math.Clamp(shift, 0, 100);
        }
        public override string ToString() => "Change vibrato shift";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.UpdateNote(doc, PartId, noteId,
                n => n.Vibrato.Shift == newShift ? n : n with { Vibrato = n.Vibrato with { Shift = newShift } });
    }

    public class VibratoDriftCommand : VibratoCommand {
        readonly float newDrift;
        public VibratoDriftCommand(UVoicePart part, UNote note, float drift) : base(part, note) {
            newDrift = Math.Clamp(drift, -100, 100);
        }
        public VibratoDriftCommand(Guid partId, Guid noteId, float drift) : base(partId, noteId) {
            newDrift = Math.Clamp(drift, -100, 100);
        }
        public override string ToString() => "Change vibrato drift";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.UpdateNote(doc, PartId, noteId,
                n => n.Vibrato.Drift == newDrift ? n : n with { Vibrato = n.Vibrato with { Drift = newDrift } });
    }

    public class VibratoVolumeLinkCommand : VibratoCommand {
        readonly float newVolLink;
        public VibratoVolumeLinkCommand(UVoicePart part, UNote note, float volLink) : base(part, note) {
            newVolLink = Math.Clamp(volLink, -100, 100);
        }
        public VibratoVolumeLinkCommand(Guid partId, Guid noteId, float volLink) : base(partId, noteId) {
            newVolLink = Math.Clamp(volLink, -100, 100);
        }
        public override string ToString() => "Change vibrato volume link";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.UpdateNote(doc, PartId, noteId,
                n => n.Vibrato.VolLink == newVolLink ? n : n with { Vibrato = n.Vibrato with { VolLink = newVolLink } });
    }

    public class PhonemeOffsetCommand : NoteCommand {
        readonly Guid noteId;
        readonly int index;
        readonly int newOffset;
        public override ValidateOptions ValidateOptions => new ValidateOptions {
            SkipTiming = true,
            Part = Part,
            PartId = PartId,
            SkipPhonemizer = true,
        };
        public PhonemeOffsetCommand(UVoicePart part, UNote note, int index, int offset) : base(part, note) {
            noteId = note.Id;
            this.index = index;
            newOffset = offset;
        }
        public PhonemeOffsetCommand(Guid partId, Guid noteId, int index, int offset) : base(partId, noteId) {
            this.noteId = noteId;
            this.index = index;
            newOffset = offset;
        }
        public override ProjectDoc Reduce(ProjectDoc doc) {
            int? offsetVal = newOffset == 0 ? null : newOffset;
            return ProjectDocReducers.UpdateNotePhonemeOverride(doc, PartId, noteId, index,
                o => o with { Offset = offsetVal });
        }
        public override string ToString() => "Set phoneme offset";
    }

    public class PhonemePreutterCommand : NoteCommand {
        readonly Guid noteId;
        readonly int index;
        readonly float newDelta;
        public override ValidateOptions ValidateOptions => new ValidateOptions {
            SkipTiming = true,
            Part = Part,
            PartId = PartId,
            SkipPhonemizer = true,
        };
        public PhonemePreutterCommand(UVoicePart part, UNote note, int index, UPhoneme phoneme, float delta) : base(part, note) {
            noteId = note.Id;
            this.index = index;
            double max = phoneme.maxFilePreutter - phoneme.autoPreutter;
            if (phoneme.Prev != null) {
                if (phoneme.adjacent) {
                    if (phoneme.Prev.preutter < 5) {
                        max = Math.Min(max, phoneme.Prev.DurationMs + phoneme.Prev.preutter - 5 - phoneme.autoPreutter);
                    } else {
                        max = Math.Min(max, phoneme.Prev.DurationMs - phoneme.autoPreutter);
                    }
                } else {
                    max = Math.Min(max, phoneme.PositionMs - phoneme.Prev.EndMs - phoneme.autoPreutter);
                }
            }
            max = Math.Max(0, max);
            double min = -phoneme.autoPreutter;
            newDelta = (float)Math.Max(Math.Min(delta, max), min);
        }
        public PhonemePreutterCommand(Guid partId, Guid noteId, int index, WorkGraph.PhonemeDoc phoneme, WorkGraph.PhonemeDoc? prevPhoneme, float delta) : base(partId, noteId) {
            this.noteId = noteId;
            this.index = index;
            double max = phoneme.MaxFilePreutter - phoneme.AutoPreutter;
            if (prevPhoneme != null) {
                if (phoneme.Adjacent) {
                    if (prevPhoneme.Preutter < 5) {
                        max = Math.Min(max, prevPhoneme.DurationMs + prevPhoneme.Preutter - 5 - phoneme.AutoPreutter);
                    } else {
                        max = Math.Min(max, prevPhoneme.DurationMs - phoneme.AutoPreutter);
                    }
                } else {
                    max = Math.Min(max, phoneme.PositionMs - prevPhoneme.EndMs - phoneme.AutoPreutter);
                }
            }
            max = Math.Max(0, max);
            double min = -phoneme.AutoPreutter;
            newDelta = (float)Math.Max(Math.Min(delta, max), min);
        }
        public override ProjectDoc Reduce(ProjectDoc doc) {
            float? deltaVal = newDelta == 0 ? null : newDelta;
            return ProjectDocReducers.UpdateNotePhonemeOverride(doc, PartId, noteId, index,
                o => o with { PreutterDelta = deltaVal });
        }
        public override string ToString() => "Set phoneme preutter";
    }

    public class PhonemeOverlapCommand : NoteCommand {
        readonly Guid noteId;
        readonly int index;
        readonly float newDelta;
        public override ValidateOptions ValidateOptions => new ValidateOptions {
            SkipTiming = true,
            Part = Part,
            PartId = PartId,
            SkipPhonemizer = true,
        };
        public PhonemeOverlapCommand(UVoicePart part, UNote note, int index, UPhoneme phoneme, float delta) : base(part, note) {
            noteId = note.Id;
            this.index = index;
            double overlap = phoneme.preutter - phoneme.autoOverlap;
            double max = phoneme.envelope.data[3].X + overlap;
            double min = -phoneme.Prev?.DurationMs + 5 + overlap ?? 0;
            newDelta = (float)Math.Max(Math.Min(delta, max), min);
        }
        public PhonemeOverlapCommand(Guid partId, Guid noteId, int index, WorkGraph.PhonemeDoc phoneme, WorkGraph.PhonemeDoc? prevPhoneme, float delta) : base(partId, noteId) {
            this.noteId = noteId;
            this.index = index;
            double overlap = phoneme.Preutter - phoneme.AutoOverlap;
            double env3X = !phoneme.Envelope.IsDefault && phoneme.Envelope.Length > 3 ? phoneme.Envelope[3].X : 0;
            double max = env3X + overlap;
            double min = prevPhoneme != null ? -prevPhoneme.DurationMs + 5 + overlap : 0;
            newDelta = (float)Math.Max(Math.Min(delta, max), min);
        }
        public override ProjectDoc Reduce(ProjectDoc doc) {
            float? deltaVal = newDelta == 0 ? null : newDelta;
            return ProjectDocReducers.UpdateNotePhonemeOverride(doc, PartId, noteId, index,
                o => o with { OverlapDelta = deltaVal });
        }
        public override string ToString() => "Set phoneme overlap";
    }

    public class PhonemeAttackTimeCommand : NoteCommand {
        readonly Guid noteId;
        readonly int index;
        readonly float newDelta;
        public override ValidateOptions ValidateOptions => new ValidateOptions {
            SkipTiming = true,
            Part = Part,
            PartId = PartId,
            SkipPhonemizer = true,
        };
        public PhonemeAttackTimeCommand(UVoicePart part, UNote note, int index, UPhoneme phoneme, float delta) : base(part, note) {
            noteId = note.Id;
            this.index = index;
            double max = phoneme.autoPreutter - phoneme.GetFadeIn() + phoneme.envelope.data[3].X;
            double min = -phoneme.GetFadeIn() + 5;
            newDelta = (float)Math.Max(Math.Min(delta, max), min);
        }
        public PhonemeAttackTimeCommand(Guid partId, Guid noteId, int index, WorkGraph.PhonemeDoc phoneme, float delta) : base(partId, noteId) {
            this.noteId = noteId;
            this.index = index;
            double env3X = !phoneme.Envelope.IsDefault && phoneme.Envelope.Length > 3 ? phoneme.Envelope[3].X : 0;
            double max = phoneme.AutoPreutter - phoneme.FadeIn + env3X;
            double min = -phoneme.FadeIn + 5;
            newDelta = (float)Math.Max(Math.Min(delta, max), min);
        }
        public override ProjectDoc Reduce(ProjectDoc doc) {
            float? deltaVal = newDelta == 0 ? null : newDelta;
            return ProjectDocReducers.UpdateNotePhonemeOverride(doc, PartId, noteId, index,
                o => o with { AttackTimeDelta = deltaVal });
        }
        public override string ToString() => "Set phoneme attack time";
    }

    public class PhonemeReleaseTimeCommand : NoteCommand {
        readonly Guid noteId;
        readonly int index;
        readonly float newDelta;
        public override ValidateOptions ValidateOptions => new ValidateOptions {
            SkipTiming = true,
            Part = Part,
            PartId = PartId,
            SkipPhonemizer = true,
        };
        public PhonemeReleaseTimeCommand(UVoicePart part, UNote note, int index, UPhoneme phoneme, float delta) : base(part, note) {
            noteId = note.Id;
            this.index = index;
            var p3x = phoneme.envelope.data[4].X - phoneme.GetFadeOut();
            double max = p3x - phoneme.envelope.data[2].X;
            double min = -phoneme.GetFadeOut() + 5;
            newDelta = (float)Math.Max(Math.Min(delta, max), min);
        }
        public PhonemeReleaseTimeCommand(Guid partId, Guid noteId, int index, WorkGraph.PhonemeDoc phoneme, float delta) : base(partId, noteId) {
            this.noteId = noteId;
            this.index = index;
            double env2X = !phoneme.Envelope.IsDefault && phoneme.Envelope.Length > 2 ? phoneme.Envelope[2].X : 0;
            double env4X = !phoneme.Envelope.IsDefault && phoneme.Envelope.Length > 4 ? phoneme.Envelope[4].X : 0;
            double p3x = env4X - phoneme.FadeOut;
            double max = p3x - env2X;
            double min = -phoneme.FadeOut + 5;
            newDelta = (float)Math.Max(Math.Min(delta, max), min);
        }
        public override ProjectDoc Reduce(ProjectDoc doc) {
            float? deltaVal = newDelta == 0 ? null : newDelta;
            return ProjectDocReducers.UpdateNotePhonemeOverride(doc, PartId, noteId, index,
                o => o with { ReleaseTimeDelta = deltaVal });
        }
        public override string ToString() => "Set phoneme release time";
    }

    public class ClearPhonemeTimingCommand : NoteCommand {
        readonly Guid noteId;
        public override ValidateOptions ValidateOptions => new ValidateOptions {
            SkipTiming = true,
            Part = Part,
            PartId = PartId,
            SkipPhonemizer = true,
        };
        public ClearPhonemeTimingCommand(UVoicePart part, UNote note) : base(part, note) {
            noteId = note.Id;
        }
        public ClearPhonemeTimingCommand(Guid partId, Guid noteId) : base(partId, noteId) {
            this.noteId = noteId;
        }
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.UpdateNote(doc, PartId, noteId, n => {
                if (n.PhonemeOverrides.IsDefaultOrEmpty) {
                    return n;
                }
                var builder = ImmutableArray.CreateBuilder<PhonemeOverrideDoc>(n.PhonemeOverrides.Length);
                bool changed = false;
                for (int i = 0; i < n.PhonemeOverrides.Length; i++) {
                    var o = n.PhonemeOverrides[i];
                    var cleared = o with {
                        Offset = null,
                        PreutterDelta = null,
                        OverlapDelta = null,
                        AttackTimeDelta = null,
                        ReleaseTimeDelta = null,
                    };
                    if (cleared != o) {
                        changed = true;
                    }
                    builder.Add(cleared);
                }
                return changed ? n with { PhonemeOverrides = builder.MoveToImmutable() } : n;
            });
        public override string ToString() => "Clear phoneme timing";
    }

    public class ChangePhonemeAliasCommand : NoteCommand {
        readonly Guid noteId;
        readonly int index;
        readonly string? newAlias;
        public override ValidateOptions ValidateOptions => new ValidateOptions {
            SkipTiming = true,
            Part = Part,
            PartId = PartId,
        };
        public ChangePhonemeAliasCommand(UVoicePart part, UNote note, int index, string? alias) : base(part, note) {
            noteId = note.Id;
            this.index = index;
            newAlias = alias;
        }
        public ChangePhonemeAliasCommand(Guid partId, Guid noteId, int index, string? alias) : base(partId, noteId) {
            this.noteId = noteId;
            this.index = index;
            newAlias = alias;
        }
        public override ProjectDoc Reduce(ProjectDoc doc) {
            string? aliasVal = string.IsNullOrWhiteSpace(newAlias) ? null : newAlias;
            return ProjectDocReducers.UpdateNotePhonemeOverride(doc, PartId, noteId, index,
                o => o with { Phoneme = aliasVal });
        }
        public override string ToString() => "Change phoneme alias";
    }
}
