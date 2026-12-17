using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.Core {
    public abstract class ExpCommand : DocEditCommand {
        public UVoicePart? Part;
        public Guid PartId { get; }
        public UNote? Note;
        public string Key;
        public override ValidateOptions ValidateOptions
            => new ValidateOptions {
                SkipTiming = true,
                Part = Part,
                PartId = PartId,
                SkipPhonemizer = true,
            };
        public ExpCommand(UVoicePart part) {
            Part = part;
            PartId = part.Id;
        }
        protected ExpCommand(Guid partId) {
            PartId = partId;
        }

        internal static ProjectDoc SetNoteExpressionInDoc(
            ProjectDoc doc, Guid partId, Guid noteId, string abbr, float?[] values) {
            if (!doc.TryGetVoicePart(partId, out var vp) ||
                !doc.TryGetTrackExpression(vp.TrackNo, abbr, out _) ||
                values.Length == 0) {
                return doc;
            }
            var phonemeIndexes = new HashSet<int>();
            int maxIndex = 0;
            if (Execution.AppSession.Current.WorkGraph.TryGetLivePhonemes(partId, out var live) && live != null) {
                for (int i = 0; i < live.Phonemes.Length; i++) {
                    if (live.Phonemes[i].NoteId == noteId) {
                        int idx = live.Phonemes[i].PhonemeIndex;
                        phonemeIndexes.Add(idx);
                        if (idx > maxIndex) {
                            maxIndex = idx;
                        }
                    }
                }
            }
            return ProjectDocReducers.UpdateNote(doc, partId, noteId, n => {
                var builder = ImmutableArray.CreateBuilder<NoteExpressionDoc>();
                for (int i = 0; i < n.PhonemeExpressions.Length; i++) {
                    if (n.PhonemeExpressions[i].Abbr != abbr) {
                        builder.Add(n.PhonemeExpressions[i]);
                    }
                }
                for (int i = 0; i <= maxIndex; i++) {
                    if (i == 0 || phonemeIndexes.Contains(i)) {
                        float? value = values.Length > i ? values[i] : values[values.Length - 1];
                        if (value == null) {
                            continue;
                        }
                        builder.Add(new NoteExpressionDoc(i, abbr, value.Value));
                    }
                }
                return n with { PhonemeExpressions = builder.ToImmutable() };
            });
        }

        internal static ProjectDoc SetNoteExpressionInDoc(
            ProjectDoc doc, UProject project, UTrack track, Guid partId, UNote note, string abbr, float?[] values) {
            if (!track.TryGetExpDescriptor(project, abbr, out _) || values.Length == 0) {
                return doc;
            }
            if (Execution.AppSession.Current.WorkGraph.TryGetLivePhonemes(partId, out var live) && live != null) {
                return SetNoteExpressionInDoc(doc, partId, note.Id, abbr, values);
            }
            var phonemeIndexes = note.phonemeIndexes;
            return ProjectDocReducers.UpdateNote(doc, partId, note.Id, n => {
                var builder = ImmutableArray.CreateBuilder<NoteExpressionDoc>();
                for (int i = 0; i < n.PhonemeExpressions.Length; i++) {
                    if (n.PhonemeExpressions[i].Abbr != abbr) {
                        builder.Add(n.PhonemeExpressions[i]);
                    }
                }
                int indexes = phonemeIndexes.LastOrDefault() + 1;
                for (int i = 0; i < indexes; i++) {
                    if (i == 0 || phonemeIndexes.Contains(i)) {
                        float? value = values.Length > i ? values[i] : values[values.Length - 1];
                        if (value == null) {
                            continue;
                        }
                        builder.Add(new NoteExpressionDoc(i, abbr, value.Value));
                    }
                }
                return n with { PhonemeExpressions = builder.ToImmutable() };
            });
        }
    }

    public class SetNoteExpressionCommand : ExpCommand {
        static readonly HashSet<string> needsPhonemizer = new HashSet<string> {
            Format.Ustx.ALT, Format.Ustx.CLR, Format.Ustx.SHFT, Format.Ustx.VEL
        };

        public readonly UProject? project;
        public readonly UTrack? track;
        public readonly Guid noteId;
        public readonly float?[] newValue;
        public override ValidateOptions ValidateOptions
            => new ValidateOptions {
                SkipTiming = true,
                Part = Part,
                PartId = PartId,
                SkipPhonemizer = !needsPhonemizer.Contains(Key),
            };
        public SetNoteExpressionCommand(UProject project, UTrack track, UVoicePart part, UNote note, string abbr, float?[] values) : base(part) {
            this.project = project;
            this.track = track;
            this.Note = note;
            noteId = note.Id;
            Key = abbr;
            newValue = values;
        }
        public SetNoteExpressionCommand(Guid partId, Guid noteId, string abbr, float?[] values) : base(partId) {
            this.noteId = noteId;
            Key = abbr;
            newValue = values;
        }
        public override string ToString() => $"Set note expression {Key}";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            project != null && track != null && Note != null
                ? SetNoteExpressionInDoc(doc, project, track, PartId, Note, Key, newValue)
                : SetNoteExpressionInDoc(doc, PartId, noteId, Key, newValue);
    }

    public class SetNotesSameExpressionCommand : ExpCommand {
        static readonly HashSet<string> needsPhonemizer = new HashSet<string> {
            Format.Ustx.ALT, Format.Ustx.CLR, Format.Ustx.SHFT, Format.Ustx.VEL
        };

        public readonly UProject? project;
        public readonly UTrack? track;
        public readonly UNote[] notes;
        public readonly Guid[] noteIds;
        public readonly float? newValue;
        public override ValidateOptions ValidateOptions
            => new ValidateOptions {
                SkipTiming = true,
                Part = Part,
                PartId = PartId,
                SkipPhonemizer = !needsPhonemizer.Contains(Key),
            };
        public SetNotesSameExpressionCommand(UProject project, UTrack track, UVoicePart part, IEnumerable<UNote> notes, string abbr, float? value) : base(part) {
            this.project = project;
            this.track = track;
            Key = abbr;
            this.notes = notes.ToArray();
            noteIds = this.notes.Select(n => n.Id).ToArray();
            newValue = value;
        }
        public SetNotesSameExpressionCommand(Guid partId, IEnumerable<Guid> noteIds, string abbr, float? value) : base(partId) {
            Key = abbr;
            notes = Array.Empty<UNote>();
            this.noteIds = noteIds.ToArray();
            newValue = value;
        }
        public override string ToString() => $"Set note expression {Key}";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            var next = doc;
            var singleValue = new float?[] { newValue };
            if (project != null && track != null && notes.Length > 0) {
                for (int i = 0; i < notes.Length; i++) {
                    next = SetNoteExpressionInDoc(next, project, track, PartId, notes[i], Key, singleValue);
                }
            } else {
                for (int i = 0; i < noteIds.Length; i++) {
                    next = SetNoteExpressionInDoc(next, PartId, noteIds[i], Key, singleValue);
                }
            }
            return next;
        }
    }

    public class SetPhonemeExpressionCommand : ExpCommand {
        static readonly HashSet<string> needsPhonemizer = new HashSet<string> {
            Format.Ustx.ALT, Format.Ustx.CLR, Format.Ustx.SHFT, Format.Ustx.VEL
        };

        public readonly UProject? project;
        public readonly UTrack? track;
        public readonly UPhoneme? phoneme;
        public readonly Guid noteId;
        public readonly int phonemeIndex;
        public readonly float? newValue;
        public override ValidateOptions ValidateOptions
            => new ValidateOptions {
                SkipTiming = true,
                Part = Part,
                PartId = PartId,
                SkipPhonemizer = !needsPhonemizer.Contains(Key),
            };
        public SetPhonemeExpressionCommand(UProject project, UTrack track, UVoicePart part, UPhoneme phoneme, string abbr, float? value) : base(part) {
            this.project = project;
            this.track = track;
            this.phoneme = phoneme;
            var targetNote = phoneme.Parent.Extends ?? phoneme.Parent;
            noteId = targetNote.Id;
            phonemeIndex = phoneme.index;
            Key = abbr;
            newValue = value;
        }
        public SetPhonemeExpressionCommand(Guid partId, Guid noteId, int phonemeIndex, string abbr, float? value) : base(partId) {
            this.noteId = noteId;
            this.phonemeIndex = phonemeIndex;
            Key = abbr;
            newValue = value;
        }
        public override string ToString() => $"Set phoneme expression {Key}";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            if (project != null && track != null) {
                if (!track.TryGetExpDescriptor(project, Key, out _)) {
                    return doc;
                }
            } else {
                if (!doc.TryGetPart(PartId, out var partDoc) ||
                    !doc.TryGetTrackExpression(partDoc.TrackNo, Key, out _)) {
                    return doc;
                }
            }
            Guid targetNoteId = phoneme != null ? (phoneme.Parent.Extends ?? phoneme.Parent).Id : noteId;
            int phonemeIdx = phoneme != null ? phoneme.index : phonemeIndex;
            var validIndexes = phoneme != null ? (phoneme.Parent.Extends ?? phoneme.Parent).phonemeIndexes : null;
            return ProjectDocReducers.UpdateNote(doc, PartId, targetNoteId, n => {
                if (newValue == null) {
                    var builder = ImmutableArray.CreateBuilder<NoteExpressionDoc>(n.PhonemeExpressions.Length);
                    bool removed = false;
                    for (int i = 0; i < n.PhonemeExpressions.Length; i++) {
                        var exp = n.PhonemeExpressions[i];
                        if ((exp.Abbr == Key && exp.Index == phonemeIdx) ||
                            (validIndexes != null && exp.Index != null && !validIndexes.Contains(exp.Index.Value))) {
                            removed = true;
                        } else {
                            builder.Add(exp);
                        }
                    }
                    return removed ? n with { PhonemeExpressions = builder.ToImmutable() } : n;
                }
                for (int i = 0; i < n.PhonemeExpressions.Length; i++) {
                    var exp = n.PhonemeExpressions[i];
                    if (exp.Abbr == Key && exp.Index == phonemeIdx) {
                        var updated = exp with { Value = newValue.Value };
                        return updated == exp ? n : n with { PhonemeExpressions = n.PhonemeExpressions.SetItem(i, updated) };
                    }
                }
                return n with {
                    PhonemeExpressions = n.PhonemeExpressions.Add(new NoteExpressionDoc(phonemeIdx, Key, newValue.Value)),
                };
            });
        }
    }

    public class ResetExpressionsCommand : ExpCommand {
        public ResetExpressionsCommand(UVoicePart part, UNote note) : base(part) {
            Note = note;
        }
        public override string ToString() => "Reset expressions.";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.UpdateNote(doc, Part.Id, Note.Id,
                n => n.PhonemeExpressions.IsDefaultOrEmpty
                    ? n
                    : n with { PhonemeExpressions = ImmutableArray<NoteExpressionDoc>.Empty });
    }

    public abstract class PitchExpCommand : ExpCommand {
        public PitchExpCommand(UVoicePart part) : base(part) { }
        public PitchExpCommand(Guid partId) : base(partId) { }
        public override ValidateOptions ValidateOptions => new ValidateOptions {
            SkipTiming = true,
            Part = Part,
            PartId = PartId,
            SkipPhonemizer = true,
            SkipPhoneme = true,
        };

        protected static (Guid noteId, int pointIndex) FindPitchPoint(UVoicePart part, PitchPoint point) {
            foreach (var note in part.notes) {
                int idx = note.pitch.data.IndexOf(point);
                if (idx >= 0) {
                    return (note.Id, idx);
                }
            }
            return (Guid.Empty, -1);
        }
    }

    public class DeletePitchPointCommand : PitchExpCommand {
        readonly Guid noteId;
        public int Index;
        public DeletePitchPointCommand(UVoicePart part, UNote note, int index) : base(part) {
            this.Note = note;
            noteId = note.Id;
            this.Index = index;
        }
        public DeletePitchPointCommand(Guid partId, Guid noteId, int index) : base(partId) {
            this.noteId = noteId;
            this.Index = index;
        }
        public override string ToString() => "Delete pitch point";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.UpdateNote(doc, PartId, noteId, n =>
                Index >= 0 && Index < n.Pitch.Data.Length
                    ? n with { Pitch = n.Pitch with { Data = n.Pitch.Data.RemoveAt(Index) } }
                    : n);
    }

    public class ChangePitchPointShapeCommand : PitchExpCommand {
        public PitchPointShape NewShape;
        readonly Guid noteId;
        readonly int pointIndex;
        public ChangePitchPointShapeCommand(UVoicePart part, PitchPoint point, PitchPointShape shape) : base(part) {
            this.NewShape = shape;
            (noteId, pointIndex) = FindPitchPoint(part, point);
        }
        public ChangePitchPointShapeCommand(Guid partId, Guid noteId, int pointIndex, PitchPointShape shape) : base(partId) {
            this.noteId = noteId;
            this.pointIndex = pointIndex;
            this.NewShape = shape;
        }
        public override string ToString() => "Change pitch point shape";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            if (noteId == Guid.Empty || pointIndex < 0) {
                return doc;
            }
            return ProjectDocReducers.UpdateNote(doc, PartId, noteId, n => {
                if (pointIndex >= n.Pitch.Data.Length) {
                    return n;
                }
                var pt = n.Pitch.Data[pointIndex];
                if (pt.Shape == NewShape) {
                    return n;
                }
                return n with { Pitch = n.Pitch with { Data = n.Pitch.Data.SetItem(pointIndex, pt with { Shape = NewShape }) } };
            });
        }
    }

    public class SetPitchPointShapeCommand : PitchExpCommand {
        public UNote[] Notes;
        public PitchPointShape NewShape;
        public SetPitchPointShapeCommand(UVoicePart part, IEnumerable<UNote> notes, PitchPointShape shape) : base(part) {
            this.Notes = notes.ToArray();
            this.NewShape = shape;
        }
        public override string ToString() => "Change pitch point shape";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            if (Notes.Length == 0) {
                return doc;
            }
            NoteDoc ApplyShape(NoteDoc n) {
                var builder = ImmutableArray.CreateBuilder<PitchPointDoc>(n.Pitch.Data.Length);
                bool changed = false;
                for (int p = 0; p < n.Pitch.Data.Length; p++) {
                    var pt = n.Pitch.Data[p];
                    if (pt.Shape != NewShape) {
                        builder.Add(pt with { Shape = NewShape });
                        changed = true;
                    } else {
                        builder.Add(pt);
                    }
                }
                return changed ? n with { Pitch = n.Pitch with { Data = builder.MoveToImmutable() } } : n;
            }
            if (Notes.Length == 1) {
                return ProjectDocReducers.UpdateNote(doc, PartId, Notes[0].Id, ApplyShape);
            }
            var ids = new HashSet<Guid>(Notes.Length);
            for (int i = 0; i < Notes.Length; i++) {
                ids.Add(Notes[i].Id);
            }
            return ProjectDocReducers.UpdateNotes(doc, PartId, ids, ApplyShape);
        }
    }

    public class SnapPitchPointCommand : PitchExpCommand {
        readonly Guid noteId;
        readonly float X, Y;
        public SnapPitchPointCommand(UVoicePart part, UNote note) : base(part) {
            Note = note;
            noteId = note.Id;
            X = Note.pitch.data.First().X;
            Y = Note.pitch.data.First().Y;
        }
        public SnapPitchPointCommand(Guid partId, Guid noteId, float x, float y) : base(partId) {
            this.noteId = noteId;
            X = x;
            Y = y;
        }
        public override string ToString() => "Toggle pitch snap";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.UpdateNote(doc, PartId, noteId, n => {
                bool nextSnap = !n.Pitch.SnapFirst;
                var data = n.Pitch.Data;
                if (!nextSnap && data.Length > 0) {
                    data = data.SetItem(0, data[0] with { X = X, Y = Y });
                }
                return n with { Pitch = new PitchDoc(data, nextSnap) };
            });
    }

    public class AddPitchPointCommand : PitchExpCommand {
        readonly Guid noteId;
        public int Index;
        public PitchPoint Point;
        public AddPitchPointCommand(UVoicePart part, UNote note, PitchPoint point, int index) : base(part) {
            this.Note = note;
            noteId = note.Id;
            this.Index = index;
            this.Point = point;
        }
        public AddPitchPointCommand(Guid partId, Guid noteId, PitchPoint point, int index) : base(partId) {
            this.noteId = noteId;
            this.Index = index;
            this.Point = point;
        }
        public override string ToString() => "Add pitch point";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.UpdateNote(doc, PartId, noteId, n => {
                int insertAt = Math.Clamp(Index, 0, n.Pitch.Data.Length);
                var pt = new PitchPointDoc(Point.X, Point.Y, Point.shape);
                return n with { Pitch = n.Pitch with { Data = n.Pitch.Data.Insert(insertAt, pt) } };
            });
    }

    public class MovePitchPointCommand : PitchExpCommand {
        readonly Guid noteId;
        readonly int pointIndex;
        readonly float deltaX;
        readonly float deltaY;
        public MovePitchPointCommand(UVoicePart part, PitchPoint point, float deltaX, float deltaY) : base(part) {
            (noteId, pointIndex) = FindPitchPoint(part, point);
            this.deltaX = deltaX;
            this.deltaY = deltaY;
        }
        public MovePitchPointCommand(Guid partId, Guid noteId, int pointIndex, float deltaX, float deltaY) : base(partId) {
            this.noteId = noteId;
            this.pointIndex = pointIndex;
            this.deltaX = deltaX;
            this.deltaY = deltaY;
        }
        public override string ToString() => "Move pitch point";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            if (noteId == Guid.Empty || pointIndex < 0 || (deltaX == 0 && deltaY == 0)) {
                return doc;
            }
            return ProjectDocReducers.UpdateNote(doc, PartId, noteId, n => {
                if (pointIndex >= n.Pitch.Data.Length) {
                    return n;
                }
                var pt = n.Pitch.Data[pointIndex];
                var updated = pt with { X = pt.X + deltaX, Y = pt.Y + deltaY };
                return n with { Pitch = n.Pitch with { Data = n.Pitch.Data.SetItem(pointIndex, updated) } };
            });
        }
    }

    public class ResetPitchPointsCommand : PitchExpCommand {
        readonly PitchDoc newPitch;
        public ResetPitchPointsCommand(UVoicePart part, UNote note) : base(part) {
            Note = note;
            int start = NotePresets.Default.DefaultPortamento.PortamentoStart;
            int length = NotePresets.Default.DefaultPortamento.PortamentoLength;
            var shape = NotePresets.Default.DefaultPitchShape;
            newPitch = new PitchDoc(
                ImmutableArray.Create(
                    new PitchPointDoc(start, 0, shape),
                    new PitchPointDoc(start + length, 0, shape)),
                SnapFirst: true);
        }
        public override string ToString() => "Reset pitch points";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.UpdateNote(doc, Part.Id, Note.Id, n => n with { Pitch = newPitch });
    }

    public class SetPitchPointsCommand : PitchExpCommand {
        readonly UNote[] Notes;
        readonly PitchDoc newPitch;
        public SetPitchPointsCommand(UVoicePart part, UNote note, UPitch pitch) : base(part) {
            Notes = new UNote[] { note };
            newPitch = ToPitchDoc(pitch);
        }

        public SetPitchPointsCommand(UVoicePart part, IEnumerable<UNote> notes, UPitch pitch) : base(part) {
            Notes = notes.ToArray();
            newPitch = ToPitchDoc(pitch);
        }
        static PitchDoc ToPitchDoc(UPitch pitch) => new PitchDoc(
            pitch.data.Select(p => new PitchPointDoc(p.X, p.Y, p.shape)).ToImmutableArray(),
            pitch.snapFirst);
        public override string ToString() => "Set pitch points";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            var next = doc;
            for (int i = 0; i < Notes.Length; i++) {
                next = ProjectDocReducers.UpdateNote(next, Part.Id, Notes[i].Id, n => n with { Pitch = newPitch });
            }
            return next;
        }
    }

    public class SetCurveCommand : ExpCommand {
        readonly UProject? project;
        readonly string abbr;
        readonly int x;
        readonly int y;
        readonly int lastX;
        readonly int lastY;
        readonly bool withinPart;
        public override ValidateOptions ValidateOptions
            => new ValidateOptions {
                SkipTiming = true,
                Part = Part,
                PartId = PartId,
                SkipPhonemizer = true,
                SkipPhoneme = true,
            };
        /// <param name="withinPart">
        /// Cut the line to the part's ticks, as for drawing in the piano roll, which shows the track around the part.
        /// </param>
        public SetCurveCommand(UProject project, UVoicePart part, string abbr, int x, int y, int lastX, int lastY, bool withinPart = false) : base(part) {
            this.project = project;
            this.abbr = abbr;
            Key = abbr;
            this.x = x;
            this.y = y;
            this.lastX = lastX;
            this.lastY = lastY;
            this.withinPart = withinPart;
        }
        public SetCurveCommand(Guid partId, string abbr, int x, int y, int lastX, int lastY, bool withinPart = false) : base(partId) {
            this.abbr = abbr;
            Key = abbr;
            this.x = x;
            this.y = y;
            this.lastX = lastX;
            this.lastY = lastY;
            this.withinPart = withinPart;
        }
        public override string ToString() => "Edit Curve";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            if (!doc.TryGetVoicePart(PartId, out var partDoc)) {
                return doc;
            }
            UExpressionDescriptor? descriptor = null;
            if (project != null && project.expressions.TryGetValue(abbr, out var projDesc)) {
                descriptor = projDesc;
            } else if (doc.TryGetTrackExpression(partDoc.TrackNo, abbr, out var docDesc)) {
                descriptor = MutableProjectBridge.ToMutable(docDesc);
            }
            if (descriptor == null) {
                return doc;
            }
            int cx = x;
            int clastX = lastX;
            double cy = y;
            double clastY = lastY;
            if (withinPart && !ClipToDuration(partDoc.Duration, ref cx, ref cy, ref clastX, ref clastY)) {
                return doc;
            }
            int rx = cx;
            int ry = (int)Math.Round(cy);
            int rlastX = clastX;
            int rlastY = (int)Math.Round(clastY);
            return ProjectDocReducers.UpdateVoicePart(doc, PartId, vp => {
                var existing = vp.FindCurve(abbr);
                var working = new UCurve(descriptor) {
                    xs = existing != null ? existing.Xs.ToList() : new List<int>(),
                    ys = existing != null ? existing.Ys.ToList() : new List<int>(),
                };
                int y1 = (int)Math.Clamp(ry, descriptor.min, descriptor.max);
                int lastY1 = (int)Math.Clamp(rlastY, descriptor.min, descriptor.max);
                working.Set(rx, y1, rlastX, lastY1);
                var nextCurve = new CurveDoc(
                    abbr,
                    working.xs.ToImmutableArray(),
                    working.ys.ToImmutableArray(),
                    existing?.RealXs ?? default,
                    existing?.RealYs ?? default);
                for (int i = 0; i < vp.Curves.Length; i++) {
                    if (vp.Curves[i].Abbr == abbr) {
                        return vp with { Curves = vp.Curves.SetItem(i, nextCurve) };
                    }
                }
                return vp with { Curves = vp.Curves.Add(nextCurve) };
            });
        }
        public static bool ClipToDuration(int duration, ref int x0, ref double y0, ref int x1, ref double y1) {
            if (duration <= 0) {
                return false;
            }
            if (x0 == x1) {
                return x0 >= 0 && x0 <= duration;
            }
            double t0 = 0;
            double t1 = 1;
            double dx = x1 - x0;
            double dy = y1 - y0;
            if (dx > 0) {
                t0 = Math.Max(t0, (0 - x0) / dx);
                t1 = Math.Min(t1, (duration - x0) / dx);
            } else {
                t0 = Math.Max(t0, (duration - x0) / dx);
                t1 = Math.Min(t1, (0 - x0) / dx);
            }
            if (t0 > t1) {
                return false;
            }
            int nx0 = (int)Math.Round(x0 + t0 * dx);
            double ny0 = y0 + t0 * dy;
            int nx1 = (int)Math.Round(x0 + t1 * dx);
            double ny1 = y0 + t1 * dy;
            x0 = Math.Clamp(nx0, 0, duration);
            y0 = ny0;
            x1 = Math.Clamp(nx1, 0, duration);
            y1 = ny1;
            return true;
        }
        public override bool CanMerge(IList<UCommand> commands) {
            return commands.All(c => c is SetCurveCommand);
        }
        public override UCommand Merge(IList<UCommand> commands) {
            var last = (SetCurveCommand)commands.Last();
            var doc = DocManager.Inst.ProjectDoc;
            int[]? newXs = null;
            int[]? newYs = null;
            if (doc.TryGetVoicePart(last.PartId, out var vp) && vp.FindCurve(last.abbr) is { } curveDoc) {
                if (doc.TryGetTrackExpression(vp.TrackNo, last.abbr, out var descDoc)) {
                    var working = new UCurve(MutableProjectBridge.ToMutable(descDoc)) {
                        xs = curveDoc.Xs.ToList(),
                        ys = curveDoc.Ys.ToList(),
                    };
                    working.Simplify();
                    newXs = working.xs.ToArray();
                    newYs = working.ys.ToArray();
                } else {
                    newXs = curveDoc.Xs.ToArray();
                    newYs = curveDoc.Ys.ToArray();
                }
            }
            return new MergedSetCurveCommand(last.PartId, last.abbr, newXs, newYs);
        }
    }

    public class MergedSetCurveCommand : ExpCommand {
        readonly UProject? project;
        readonly string abbr;
        readonly int[]? newXs;
        readonly int[]? newYs;
        readonly bool setReal;
        // Curve-only edit: same options as the SetCurveCommand it replaces in batch writes.
        public override ValidateOptions ValidateOptions
            => new ValidateOptions {
                SkipTiming = true,
                Part = Part,
                PartId = PartId,
                SkipPhonemizer = true,
                SkipPhoneme = true,
            };
        public MergedSetCurveCommand(UProject project, UVoicePart part,
            string abbr, int[]? newXs, int[]? newYs, bool setReal = false) : base(part) {
            this.project = project;
            this.abbr = abbr;
            Key = setReal ? string.Empty : abbr;
            this.newXs = newXs;
            this.newYs = newYs;
            this.setReal = setReal;
        }
        public MergedSetCurveCommand(Guid partId, string abbr, int[]? newXs, int[]? newYs, bool setReal = false) : base(partId) {
            this.abbr = abbr;
            Key = setReal ? string.Empty : abbr;
            this.newXs = newXs;
            this.newYs = newYs;
            this.setReal = setReal;
        }
        public override string ToString() => "Edit Curve";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            return ProjectDocReducers.UpdateVoicePart(doc, PartId, vp => {
                var existing = vp.FindCurve(abbr);
                bool hasDescriptor = existing != null ||
                    doc.TryGetTrackExpression(vp.TrackNo, abbr, out _) ||
                    (project != null && project.expressions.ContainsKey(abbr));
                if (!hasDescriptor) {
                    return vp;
                }
                var xs = newXs != null && newXs.Length > 0 ? ImmutableArray.Create(newXs) : ImmutableArray<int>.Empty;
                var ys = newYs != null && newYs.Length > 0 ? ImmutableArray.Create(newYs) : ImmutableArray<int>.Empty;
                CurveDoc nextCurve = setReal
                    ? new CurveDoc(abbr, existing?.Xs ?? ImmutableArray<int>.Empty, existing?.Ys ?? ImmutableArray<int>.Empty, xs, ys)
                    : new CurveDoc(abbr, xs, ys, existing?.RealXs ?? default, existing?.RealYs ?? default);
                for (int i = 0; i < vp.Curves.Length; i++) {
                    if (vp.Curves[i].Abbr == abbr) {
                        return vp with { Curves = vp.Curves.SetItem(i, nextCurve) };
                    }
                }
                return vp with { Curves = vp.Curves.Add(nextCurve) };
            });
        }
    }

    public class PasteCurveCommand : ExpCommand {
        readonly string abbr;
        readonly int[] xs;
        readonly int[] ys;
        public PasteCurveCommand(UProject project, UVoicePart part, string abbr, IEnumerable<int> xs, IEnumerable<int> ys) : base(part) {
            this.abbr = abbr;
            Key = abbr;
            this.xs = xs.ToArray();
            this.ys = ys.ToArray();
        }
        public PasteCurveCommand(UProject project, UVoicePart part, string abbr, int startX, int startY, int endX, int endY) : base(part) {
            this.abbr = abbr;
            Key = abbr;
            this.xs = new int[] { startX, endX };
            this.ys = new int[] { startY, endY };
        }
        public PasteCurveCommand(Guid partId, string abbr, IEnumerable<int> xs, IEnumerable<int> ys) : base(partId) {
            this.abbr = abbr;
            Key = abbr;
            this.xs = xs.ToArray();
            this.ys = ys.ToArray();
        }
        public PasteCurveCommand(Guid partId, string abbr, int startX, int startY, int endX, int endY) : base(partId) {
            this.abbr = abbr;
            Key = abbr;
            this.xs = new int[] { startX, endX };
            this.ys = new int[] { startY, endY };
        }
        public override string ToString() => "Edit Curve";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            if (!doc.TryGetVoicePart(PartId, out var partDoc) ||
                !doc.TryGetTrackExpression(partDoc.TrackNo, abbr, out var descDoc)) {
                return doc;
            }
            var descriptor = MutableProjectBridge.ToMutable(descDoc);
            return ProjectDocReducers.UpdateVoicePart(doc, PartId, vp => {
                var existing = vp.FindCurve(abbr);
                var working = new UCurve(descriptor) {
                    xs = existing != null ? existing.Xs.ToList() : new List<int>(),
                    ys = existing != null ? existing.Ys.ToList() : new List<int>(),
                };
                var pasteXs = this.xs.ToList();
                var pasteYs = this.ys.ToList();
                pasteXs.Insert(0, pasteXs[0] - UCurve.interval);
                pasteYs.Insert(0, working.Sample(pasteXs[0]));
                pasteXs.Add(pasteXs.Last() + UCurve.interval);
                pasteYs.Add(working.Sample(pasteXs.Last()));
                pasteYs = pasteYs.Select(y => (int)Math.Clamp(y, descriptor.min, descriptor.max)).ToList();

                working.Set(pasteXs.First(), pasteYs.First(), pasteXs.First(), pasteYs.First());
                working.Set(pasteXs.Last(), pasteYs.Last(), pasteXs.Last(), pasteYs.Last());
                for (int i = 0; i < pasteXs.Count - 1; i++) {
                    working.Set(pasteXs[i + 1], pasteYs[i + 1], pasteXs[i], pasteYs[i]);
                }
                var nextCurve = new CurveDoc(
                    abbr,
                    working.xs.ToImmutableArray(),
                    working.ys.ToImmutableArray(),
                    existing?.RealXs ?? default,
                    existing?.RealYs ?? default);
                for (int i = 0; i < vp.Curves.Length; i++) {
                    if (vp.Curves[i].Abbr == abbr) {
                        return vp with { Curves = vp.Curves.SetItem(i, nextCurve) };
                    }
                }
                return vp with { Curves = vp.Curves.Add(nextCurve) };
            });
        }
    }

    public class ClearCurveCommand : ExpCommand {
        readonly string abbr;
        public ClearCurveCommand(UVoicePart part, string abbr) : base(part) {
            this.abbr = abbr;
            Key = abbr;
        }
        public override string ToString() => "Clear Curve";
        public override ProjectDoc Reduce(ProjectDoc doc) =>
            ProjectDocReducers.UpdateVoicePart(doc, Part.Id, vp => {
                for (int i = 0; i < vp.Curves.Length; i++) {
                    var c = vp.Curves[i];
                    if (c.Abbr == abbr) {
                        if (c.Xs.IsDefaultOrEmpty && c.Ys.IsDefaultOrEmpty) {
                            return vp;
                        }
                        var cleared = c with { Xs = ImmutableArray<int>.Empty, Ys = ImmutableArray<int>.Empty };
                        return vp with { Curves = vp.Curves.SetItem(i, cleared) };
                    }
                }
                return vp;
            });
    }
}
