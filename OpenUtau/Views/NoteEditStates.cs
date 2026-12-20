using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using ReactiveUI;

namespace OpenUtau.App.Views {
    class KeyboardPlayState {
        private readonly TrackBackground element;
        private readonly PianoRollViewModel vm;
        private int activeTone;

        public KeyboardPlayState(TrackBackground element, PianoRollViewModel vm) {
            this.element = element;
            this.vm = vm;
        }
        public void Begin(IPointer pointer, Point point) {
            pointer.Capture(element);
            var tone = vm.NotesViewModel.PointToTone(point);
            PlaybackManager.Inst.PlayTone(MusicMath.ToneToFreq(tone));
            activeTone = tone;
        }
        public void Update(IPointer pointer, Point point) {
            var tone = vm.NotesViewModel.PointToTone(point);
            if (activeTone != tone) {
                PlaybackManager.Inst.EndTone(MusicMath.ToneToFreq(activeTone));
                PlaybackManager.Inst.PlayTone(MusicMath.ToneToFreq(tone));
                activeTone = tone;
            }
        }
        public void End(IPointer pointer, Point point) {
            pointer.Capture(null);
            PlaybackManager.Inst.EndTone(MusicMath.ToneToFreq(activeTone));
        }
    }

    class NoteEditState {
        public virtual MouseButton MouseButton => MouseButton.Left;
        public readonly Control control;
        public readonly PianoRollViewModel vm;
        public Point startPoint;
        public IValueTip valueTip;
        protected virtual bool ShowValueTip => true;
        protected virtual string? commandNameKey => null;
        /// <summary>
        /// Whether Update should also see the pointer moves the system merged into
        /// this one. Drawing states connect each point to the last, so a fast
        /// stroke would otherwise turn into long straight segments whenever the
        /// app falls behind the pointer.
        /// </summary>
        public virtual bool UsesIntermediatePoints => false;
        public bool ctrlShiftHeld = false;
        public bool altShiftHeld = false;
        public bool shiftHeld = false;
        public bool ctrlHeld = false;
        public bool altHeld = false;

        public NoteEditState(Control control, PianoRollViewModel vm, IValueTip valueTip) {
            this.control = control;
            this.vm = vm;
            this.valueTip = valueTip;
        }
        public virtual void Begin(IPointer pointer, Point point) {
            pointer.Capture(control);
            startPoint = point;
            DocManager.Inst.StartUndoGroup(commandNameKey);
            if (ShowValueTip) {
                valueTip.ShowValueTip();
            }
        }
        public virtual void End(IPointer pointer, Point point) {
            pointer.Capture(null);
            DocManager.Inst.EndUndoGroup();
            if (ShowValueTip) {
                valueTip.HideValueTip();
            }
        }
        public virtual void Update(IPointer pointer, Point point) { }
        public static void Swap<T>(ref T a, ref T b) {
            T temp = a;
            a = b;
            b = temp;
        }
        public static double Lerp(Point p1, Point p2, double x) {
            double t = (x - p1.X) / (p2.X - p1.X);
            t = Math.Clamp(t, 0, 1);
            return p1.Y + t * (p2.Y - p1.Y);
        }
    }

    class NoteSelectionEditState : NoteEditState {
        public readonly Rectangle selectionBox;
        protected override bool ShowValueTip => false;
        private int startTick;
        private int startTone;

        public NoteSelectionEditState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            Rectangle selectionBox) : base(control, vm, valueTip) {
            this.selectionBox = selectionBox;
        }
        public override void Begin(IPointer pointer, Point point) {
            pointer.Capture(control);
            startPoint = point;
            selectionBox.IsVisible = true;
            var notesVm = vm.NotesViewModel;
            startTick = notesVm.PointToTick(point);
            startTone = notesVm.PointToTone(point);
        }
        public override void End(IPointer pointer, Point point) {
            pointer.Capture(null);
            selectionBox.IsVisible = false;
            var notesVm = vm.NotesViewModel;
            notesVm.CommitTempSelectNotes();
        }
        public override void Update(IPointer pointer, Point point) {
            var notesVm = vm.NotesViewModel;
            int tick = notesVm.PointToTick(point);
            int lastTone = notesVm.PointToTone(point);
            int tone = startTone;
            if (shiftHeld) {
                lastTone = 0;
                tone = ViewConstants.MaxTone;
            }

            int minTick = Math.Min(tick, startTick);
            int maxTick = Math.Max(tick, startTick);
            notesVm.TickToLineTick(minTick, out int x0, out int _);
            notesVm.TickToLineTick(maxTick, out int _, out int x1);

            int y0 = Math.Min(lastTone, tone) - 1;
            int y1 = Math.Max(lastTone, tone);

            var leftTop = notesVm.TickToneToPoint(x0, y1);
            var Size = notesVm.TickToneToSize(x1 - x0, y1 - y0);
            Canvas.SetLeft(selectionBox, leftTop.X);
            Canvas.SetTop(selectionBox, leftTop.Y);
            selectionBox.Width = Size.Width + 1;
            selectionBox.Height = Size.Height;
            notesVm.TempSelectNotes(x0, x1, y0, y1);
        }
    }

    class NoteMoveEditState : NoteEditState {
        public Guid noteId;
        private double xOffset;
        private bool duplicated = true;
        private bool playTone;
        private int activeTone;
        protected override bool ShowValueTip => false;
        protected override string? commandNameKey => commandNameKeyLocal;
        private string commandNameKeyLocal = "command.note.move";

        public NoteMoveEditState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            Guid noteId,
            bool duplicate = false) : base(control, vm, valueTip) {
            this.noteId = noteId;
            this.playTone = vm.NotesViewModel.PlayTone;
            if (duplicate) {
                this.duplicated = false;
                commandNameKeyLocal = "command.note.duplicate";
            }
            var notesVm = vm.NotesViewModel;
            if (!notesVm.Selection.Contains(noteId)) {
                notesVm.SelectNote(noteId);
            }
        }
        public override void Begin(IPointer pointer, Point point) {
            base.Begin(pointer, point);
            var notesVm = vm.NotesViewModel;
            var doc = DocManager.Inst.ProjectDoc;
            if (notesVm.PartId is not Guid partId || !doc.TryGetVoicePart(partId, out var partDoc) ||
                partDoc.FindNote(noteId) is not { } noteDoc) {
                return;
            }
            xOffset = point.X - notesVm.TickToneToPoint(noteDoc.Position, 0).X;
            if (playTone) {
                if (PlaybackManager.Inst.PlayingMaster) {
                    PlaybackManager.Inst.StopPlayback();
                }
                activeTone = noteDoc.Tone;
                PlaybackManager.Inst.PlayTone(MusicMath.ToneToFreq(noteDoc.Tone));
            }
        }
        public override void Update(IPointer pointer, Point point) {
            var delta = point - startPoint;
            if (Math.Abs(delta.X) + Math.Abs(delta.Y) < 4) {
                return;
            }
            var doc = DocManager.Inst.ProjectDoc;
            var notesVm = vm.NotesViewModel;
            if (notesVm.PartId is not Guid partId || !doc.TryGetVoicePart(partId, out var partDoc) ||
                partDoc.FindNote(noteId) is not { } noteDoc) {
                return;
            }

            int deltaTone = notesVm.PointToTone(point) - noteDoc.Tone;
            int minDeltaTone;
            int maxDeltaTone;
            var selectedDocs = notesVm.Selection.ToDocList();
            if (selectedDocs.Count > 0) {
                minDeltaTone = -selectedDocs.Min(p => p.Tone);
                maxDeltaTone = ViewConstants.MaxTone - 1 - selectedDocs.Max(p => p.Tone);
            } else {
                minDeltaTone = -noteDoc.Tone;
                maxDeltaTone = ViewConstants.MaxTone - 1 - noteDoc.Tone;
            }
            deltaTone = Math.Clamp(deltaTone, minDeltaTone, maxDeltaTone);

            int snapUnit = doc.Resolution * 4 / notesVm.SnapDiv;
            int newPos = notesVm.PointToTick(point - new Point(xOffset, 0));
            if (notesVm.IsSnapOn) {
                newPos = (int)Math.Floor((double)newPos / snapUnit) * snapUnit;
            }
            int deltaTick = newPos - noteDoc.Position;
            int minDeltaTick;
            int maxDeltaTick;
            if (selectedDocs.Count > 0) {
                minDeltaTick = -selectedDocs.Min(n => n.Position);
                maxDeltaTick = partDoc.Duration - selectedDocs.Max(n => n.End);
            } else {
                minDeltaTick = -noteDoc.Position;
                maxDeltaTick = partDoc.Duration - noteDoc.End;
            }
            deltaTick = Math.Clamp(deltaTick, minDeltaTick, maxDeltaTick);

            if (playTone) {
                int tone = notesVm.PointToTone(point);
                if (activeTone != tone) {
                    PlaybackManager.Inst.EndTone(MusicMath.ToneToFreq(activeTone));
                    PlaybackManager.Inst.PlayTone(MusicMath.ToneToFreq(tone));
                    activeTone = tone;
                }
            }

            if (deltaTone == 0 && deltaTick == 0) {
                return;
            }

            List<Guid> targetIds;
            if (!duplicated) {
                var clones = new List<NoteDoc>(Math.Max(1, selectedDocs.Count));
                Guid clonedLeadId = Guid.NewGuid();
                for (int i = 0; i < selectedDocs.Count; i++) {
                    var n = selectedDocs[i];
                    if (n.Id == noteId) {
                        clones.Add(n with { Id = clonedLeadId });
                    } else {
                        clones.Add(n with { Id = Guid.NewGuid() });
                    }
                }
                if (selectedDocs.All(n => n.Id != noteId)) {
                    clones.Add(noteDoc with { Id = clonedLeadId });
                }
                noteId = clonedLeadId;
                targetIds = clones.Select(n => n.Id).ToList();
                DocManager.Inst.ExecuteCmd(new AddNoteCommand(partId, clones));
                notesVm.Selection.SelectIds(targetIds);
                MessageBus.Current.SendMessage(new NotesSelectionEvent(notesVm.Selection));
                duplicated = true;
            } else {
                targetIds = selectedDocs.Count > 0
                    ? selectedDocs.Select(n => n.Id).ToList()
                    : new List<Guid> { noteId };
            }
            if (targetIds.Count == 1) {
                DocManager.Inst.ExecuteCmd(new MoveNoteCommand(partId, targetIds[0], deltaTick, deltaTone));
            } else {
                DocManager.Inst.ExecuteCmd(new MoveNoteCommand(partId, targetIds, deltaTick, deltaTone));
            }
        }
        public override void End(IPointer pointer, Point point) {
            base.End(pointer, point);
            if (playTone) {
                PlaybackManager.Inst.EndTone(MusicMath.ToneToFreq(activeTone));
            }
        }
    }

    class NoteDrawEditState : NoteEditState {
        private Guid? noteId;
        private bool playTone;
        private int activeTone;
        protected override string? commandNameKey => "command.note.add";

        public NoteDrawEditState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            bool playTone) : base(control, vm, valueTip) {
            this.playTone = playTone;
        }
        public override void Begin(IPointer pointer, Point point) {
            base.Begin(pointer, point);
            var added = vm.NotesViewModel.MaybeAddNote(point, false);
            noteId = added?.Id;
            var doc = DocManager.Inst.ProjectDoc;
            if (noteId is not Guid id || vm.NotesViewModel.PartId is not Guid partId ||
                !doc.TryGetVoicePart(partId, out var partDoc) || partDoc.FindNote(id) is not { } noteDoc) {
                return;
            }
            if (playTone) {
                if (PlaybackManager.Inst.PlayingMaster) {
                    // Stop playback if playing project
                    PlaybackManager.Inst.StopPlayback();
                }
                activeTone = noteDoc.Tone;
                PlaybackManager.Inst.PlayTone(MusicMath.ToneToFreq(noteDoc.Tone));
            }
            for (int i = 0; i < partDoc.Notes.Length; i++) {
                var prev = partDoc.Notes[i];
                if (prev.Position < noteDoc.Position && noteDoc.Position < prev.End) {
                    DocManager.Inst.ExecuteCmd(new ResizeNoteCommand(partId, prev.Id, noteDoc.Position - prev.End));
                    break;
                }
            }
        }
        public override void Update(IPointer pointer, Point point) {
            var notesVm = vm.NotesViewModel;
            var doc = DocManager.Inst.ProjectDoc;
            if (noteId is not Guid id || notesVm.PartId is not Guid partId ||
                !doc.TryGetVoicePart(partId, out var partDoc) || partDoc.FindNote(id) is not { } noteDoc) {
                return;
            }
            int tone = notesVm.PointToTone(point);
            if (playTone && activeTone != tone) {
                // Tone has changed
                PlaybackManager.Inst.EndTone(MusicMath.ToneToFreq(activeTone));
                PlaybackManager.Inst.PlayTone(MusicMath.ToneToFreq(tone));
                activeTone = tone;
            }
            int deltaTone = tone - noteDoc.Tone;
            int snapUnit = doc.Resolution * 4 / notesVm.SnapDiv;
            int newEnd = notesVm.PointToTick(point);
            if (notesVm.IsSnapOn) {
                newEnd = (int)Math.Floor((double)newEnd / snapUnit + 1) * snapUnit;
            }
            int deltaDuration = newEnd - noteDoc.End;
            int minNoteTicks = notesVm.IsSnapOn ? snapUnit : 15;
            if (deltaDuration < 0) {
                int maxNegDelta = noteDoc.Duration - minNoteTicks;
                var selDocs = notesVm.Selection.ToDocList();
                if (selDocs.Count > 0) {
                    maxNegDelta = selDocs.Min(n => n.Duration - minNoteTicks);
                }
                if (notesVm.IsSnapOn && snapUnit > 0) {
                    maxNegDelta = (int)Math.Floor((double)maxNegDelta / snapUnit) * snapUnit;
                }
                deltaDuration = Math.Max(deltaDuration, -maxNegDelta);
            }
            if (deltaTone != 0) {
                DocManager.Inst.ExecuteCmd(new MoveNoteCommand(partId, id, 0, deltaTone));
            }
            int updatedDuration = noteDoc.Duration + deltaDuration;
            if (deltaDuration != 0) {
                DocManager.Inst.ExecuteCmd(new ResizeNoteCommand(partId, id, deltaDuration));
                if (NotePresets.Default.AutoVibratoToggle && updatedDuration >= NotePresets.Default.AutoVibratoNoteDuration) {
                    DocManager.Inst.ExecuteCmd(new VibratoLengthCommand(partId, id, NotePresets.Default.DefaultVibrato.VibratoLength));
                } else {
                    DocManager.Inst.ExecuteCmd(new VibratoLengthCommand(partId, id, 0));
                }
            }
            valueTip.UpdateValueTip(updatedDuration.ToString());
        }
        public override void End(IPointer pointer, Point point) {
            base.End(pointer, point);
            if (playTone) {
                PlaybackManager.Inst.EndTone(MusicMath.ToneToFreq(activeTone));
            }
        }
    }

    class NoteResizeEditState : NoteEditState {
        public readonly Guid noteId;
        public readonly Guid? neighborNoteId;
        public readonly int neighborNoteLength;
        public readonly bool fromStart;
        public bool resizeNeighbor;
        protected override string? commandNameKey => "command.note.edit";

        public NoteResizeEditState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            Guid noteId,
            bool fromStart = false) : base(control, vm, valueTip) {
            this.noteId = noteId;
            var notesVm = vm.NotesViewModel;
            if (!notesVm.Selection.Contains(noteId)) {
                notesVm.DeselectNotes();
            }
            var doc = DocManager.Inst.ProjectDoc;
            if (notesVm.PartId is Guid partId && doc.TryGetVoicePart(partId, out var partDoc)) {
                var layout = Core.Execution.AppSession.Current.WorkGraph.GetOrBuildNoteLayout(doc, partId);
                if (layout != null && layout.TryGetEntry(noteId, out var entry)) {
                    int neighborIdx = fromStart ? entry.PrevIndex : entry.NextIndex;
                    if (neighborIdx >= 0 && neighborIdx < partDoc.Notes.Length) {
                        neighborNoteId = partDoc.Notes[neighborIdx].Id;
                        neighborNoteLength = partDoc.Notes[neighborIdx].Duration;
                    }
                }
            }
            this.fromStart = fromStart;
        }
        public override void Update(IPointer pointer, Point point) {
            var notesVm = vm.NotesViewModel;
            var doc = DocManager.Inst.ProjectDoc;
            this.resizeNeighbor = altHeld;
            if (notesVm.PartId is not Guid partId || !doc.TryGetVoicePart(partId, out var partDoc) ||
                partDoc.FindNote(noteId) is not { } noteDoc) {
                return;
            }
            NoteDoc? neighborDoc = neighborNoteId is Guid nid ? partDoc.FindNote(nid) : null;
            int snapUnit = doc.Resolution * 4 / notesVm.SnapDiv;
            int newTick = notesVm.PointToTick(point);
            if (notesVm.IsSnapOn) {
                newTick = fromStart
                    ? (int)Math.Floor((double)newTick / snapUnit) * snapUnit
                    : (int)Math.Floor((double)newTick / snapUnit) * snapUnit + snapUnit;
            }

            int deltaDuration = fromStart
                ? noteDoc.Position - newTick
                : newTick - noteDoc.End;
            int minNoteTicks = notesVm.IsSnapOn ? snapUnit : 15;
            var selectedDocs = notesVm.Selection.ToDocList();
            if (deltaDuration < 0) {
                int maxNegDelta = noteDoc.Duration - minNoteTicks;
                if (selectedDocs.Count > 0) {
                    maxNegDelta = selectedDocs.Min(n => n.Duration - minNoteTicks);
                }
                if (notesVm.IsSnapOn && snapUnit > 0) {
                    maxNegDelta = (int)Math.Floor((double)maxNegDelta / snapUnit) * snapUnit;
                }
                deltaDuration = Math.Max(deltaDuration, -maxNegDelta);
            }

            var adjacent = neighborDoc != null && ((!fromStart && neighborDoc.Position == noteDoc.End) || (fromStart && neighborDoc.End == noteDoc.Position));
            if (deltaDuration > 0 && neighborDoc != null) {
                if (!fromStart && neighborDoc.Position < noteDoc.End + deltaDuration) adjacent = true;
                if (fromStart && noteDoc.Position - deltaDuration < neighborDoc.End) adjacent = true;
            }
            var resizeNeighbor = selectedDocs.Count <= 1
                && neighborDoc != null
                && (this.resizeNeighbor || deltaDuration > 0 || neighborDoc.Duration < neighborNoteLength)
                && adjacent;
            if (resizeNeighbor && neighborDoc != null) {
                var maxDelta = Math.Max(0, neighborDoc.Duration - minNoteTicks);
                deltaDuration = Math.Min(deltaDuration, maxDelta);
            }
            // Prevent note from moving past part start (position < 0)
            if (fromStart) {
                deltaDuration = Math.Min(deltaDuration, noteDoc.Position);
            }
            if (deltaDuration == 0) {
                valueTip.UpdateValueTip(noteDoc.Duration.ToString());
                return;
            }
            // Resize neighbor note
            if (resizeNeighbor && neighborDoc != null) {
                int cutDuration = deltaDuration;
                if (!this.resizeNeighbor && deltaDuration < 0) {
                    cutDuration = Math.Max(deltaDuration, neighborDoc.Duration - neighborNoteLength);
                }
                if (!fromStart && neighborDoc.Position != noteDoc.End) {
                    cutDuration = noteDoc.End + deltaDuration - neighborDoc.Position;
                } else if (fromStart && neighborDoc.End != noteDoc.Position) {
                    cutDuration = neighborDoc.End - (noteDoc.Position - deltaDuration);
                }
                if (!fromStart) {
                    DocManager.Inst.ExecuteCmd(new MoveNoteCommand(partId, neighborDoc.Id, cutDuration, 0));
                }
                DocManager.Inst.ExecuteCmd(new ResizeNoteCommand(partId, neighborDoc.Id, -cutDuration));
            }
            // Resize current note
            if (selectedDocs.Count <= 1) {
                if (fromStart) {
                    DocManager.Inst.ExecuteCmd(new MoveNoteCommand(partId, noteId, -deltaDuration, 0));
                }
                DocManager.Inst.ExecuteCmd(new ResizeNoteCommand(partId, noteId, deltaDuration));
            } else {
                var ids = selectedDocs.Select(n => n.Id).ToList();
                if (fromStart) {
                    DocManager.Inst.ExecuteCmd(new MoveNoteCommand(partId, ids, -deltaDuration, 0));
                }
                DocManager.Inst.ExecuteCmd(new ResizeNoteCommand(partId, ids, deltaDuration));
            }
            valueTip.UpdateValueTip((noteDoc.Duration + deltaDuration).ToString());
        }
    }

    class NoteSplitEditState : NoteEditState {
        public readonly Guid noteId;
        private Guid? newNoteId;
        private int oldDur;
        private float oldVibLength;
        private float oldVibFadeIn;
        private float oldVibFadeOut;
        private float oldVibShift;
        private float vibPeriod;
        private float oldVibLengthTicks => oldVibLength * oldDur / 100;
        private float oldVibFadeInTicks => oldVibFadeIn * oldVibLengthTicks / 100;
        private float oldVibFadeOutTicks => oldVibFadeOut * oldVibLengthTicks / 100;
        protected override string? commandNameKey => "command.note.split";

        public NoteSplitEditState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            Guid noteId) : base(control, vm, valueTip) {
            this.noteId = noteId;
            var notesVm = vm.NotesViewModel;
            if (!notesVm.Selection.Contains(noteId)) {
                notesVm.DeselectNotes();
            }
            var doc = DocManager.Inst.ProjectDoc;
            if (notesVm.PartId is Guid partId && doc.TryGetVoicePart(partId, out var partDoc) &&
                partDoc.FindNote(noteId) is { } noteDoc) {
                oldDur = noteDoc.Duration;
                oldVibLength = noteDoc.Vibrato.Length;
                oldVibFadeIn = noteDoc.Vibrato.In;
                oldVibFadeOut = noteDoc.Vibrato.Out;
                oldVibShift = noteDoc.Vibrato.Shift;
                vibPeriod = noteDoc.Vibrato.Period;
            }
        }

        public override void Begin(IPointer pointer, Point point) {
            base.Begin(pointer, point);   // mouse-specific: capture the pointer, open the undo group
            BeginSplit(point);            // the actual split logic
        }

        public override void Update(IPointer pointer, Point point) {
            UpdateSplit(point);
        }

        /// <summary>
        /// Starts a keyboard-driven split. Returns false if nothing could be split
        /// (e.g. the note is too short), in which case no new note was created.
        /// </summary>
        public bool BeginKeyboardSplit(Point point) {
            DocManager.Inst.StartUndoGroup(commandNameKey);
            BeginSplit(point);
            UpdateSplit(point);
            return newNoteId != null;
        }

        /// <summary>Moves the cut of an ongoing keyboard split to the given point.</summary>
        public void MoveKeyboardSplit(Point point) {
            UpdateSplit(point);
        }

        /// <summary>Ends the keyboard split by closing the undo group.</summary>
        public void EndKeyboardSplit() {
            DocManager.Inst.EndUndoGroup();
        }

        private void BeginSplit(Point point) {
            var notesVm = vm.NotesViewModel;
            var doc = DocManager.Inst.ProjectDoc;
            if (notesVm.PartId is not Guid partId || !doc.TryGetVoicePart(partId, out var partDoc) ||
                partDoc.FindNote(noteId) is not { } noteDoc) {
                return;
            }
            int snapUnit = doc.Resolution * 4 / notesVm.SnapDiv;
            if (noteDoc.Duration <= snapUnit) {
                return;
            }
            int minNoteTicks = notesVm.IsSnapOn ? snapUnit : 15;
            int maxLeftNoteTicks = notesVm.IsSnapOn && snapUnit > 0
                ? (noteDoc.Duration - 1) / snapUnit * snapUnit
                : noteDoc.Duration - 15;
            if (maxLeftNoteTicks < minNoteTicks) {
                return;
            }
            var added = notesVm.MaybeAddNote(point, false);
            if (added == null) {
                return;
            }
            newNoteId = added.Id;
            foreach (var exp in noteDoc.PhonemeExpressions.OrderBy(exp => exp.Index)) {
                DocManager.Inst.ExecuteCmd(new SetNoteExpressionCommand(partId, newNoteId.Value, exp.Abbr, new float?[] { exp.Value }));
            }
            DocManager.Inst.ExecuteCmd(new ChangeNoteLyricCommand(partId, newNoteId.Value, NotePresets.Default.SplittedLyric));
        }

        private void UpdateSplit(Point point) {
            var notesVm = vm.NotesViewModel;
            var doc = DocManager.Inst.ProjectDoc;
            if (notesVm.PartId is not Guid partId || newNoteId is not Guid addedId ||
                !doc.TryGetVoicePart(partId, out var partDoc) ||
                partDoc.FindNote(noteId) is not { } noteDoc ||
                partDoc.FindNote(addedId) is not { } newNoteDoc) {
                return;
            }
            int snapUnit = doc.Resolution * 4 / notesVm.SnapDiv;
            int tick = notesVm.PointToTick(point);
            int roundedSnappedTick = (int)Math.Round((double)tick / snapUnit) * snapUnit;
            int deltaDuration = notesVm.IsSnapOn
                ? roundedSnappedTick - noteDoc.End
                : tick - noteDoc.End;
            int minNoteTicks = notesVm.IsSnapOn ? snapUnit : 15;

            int maxNegDelta = noteDoc.Duration - minNoteTicks;
            if (notesVm.IsSnapOn && snapUnit > 0) {
                maxNegDelta = (int)Math.Floor((double)maxNegDelta / snapUnit) * snapUnit;
            }

            int maxNoteTicks = (notesVm.IsSnapOn && snapUnit > 0)
                ? (oldDur - 1) / snapUnit * snapUnit
                : oldDur - 15;
            int maxDelta = maxNoteTicks - noteDoc.Duration;
            if (maxDelta < -maxNegDelta) {
                maxNegDelta = -maxDelta;
            }

            deltaDuration = Math.Clamp(deltaDuration, -maxNegDelta, maxDelta);

            if (deltaDuration == 0) {
                valueTip.UpdateValueTip(noteDoc.Duration.ToString());
                return;
            }
            if (noteDoc.Duration + deltaDuration < oldDur) {
                DocManager.Inst.ExecuteCmd(new ResizeNoteCommand(partId, addedId, -deltaDuration));
                DocManager.Inst.ExecuteCmd(new ResizeNoteCommand(partId, noteId, deltaDuration));
                // Re-read fresh note durations after resize commands.
                doc = DocManager.Inst.ProjectDoc;
                if (doc.TryGetVoicePart(partId, out partDoc) &&
                    partDoc.FindNote(noteId) is { } curNote &&
                    partDoc.FindNote(addedId) is { } curNewNote) {
                    noteDoc = curNote;
                    newNoteDoc = curNewNote;
                }
                if (noteDoc.Duration > oldDur - 10) {
                    DocManager.Inst.ExecuteCmd(new ResizeNoteCommand(partId, noteId, oldDur - noteDoc.Duration - 10));
                }
                doc = DocManager.Inst.ProjectDoc;
                if (doc.TryGetVoicePart(partId, out partDoc) &&
                    partDoc.FindNote(noteId) is { } curNote2 &&
                    partDoc.FindNote(addedId) is { } curNewNote2) {
                    noteDoc = curNote2;
                    newNoteDoc = curNewNote2;
                }
                if (noteDoc.Duration + newNoteDoc.Duration > oldDur) {
                    DocManager.Inst.ExecuteCmd(new ResizeNoteCommand(partId, addedId, -(noteDoc.Duration + newNoteDoc.Duration - oldDur)));
                }
                doc = DocManager.Inst.ProjectDoc;
                if (doc.TryGetVoicePart(partId, out partDoc) &&
                    partDoc.FindNote(noteId) is { } curNote3 &&
                    partDoc.FindNote(addedId) is { } curNewNote3) {
                    noteDoc = curNote3;
                    newNoteDoc = curNewNote3;
                }
                DocManager.Inst.ExecuteCmd(new MoveNoteCommand(partId, addedId, noteDoc.End - newNoteDoc.Position, 0));
                doc = DocManager.Inst.ProjectDoc;
                if (doc.TryGetVoicePart(partId, out partDoc) &&
                    partDoc.FindNote(noteId) is { } curNote4 &&
                    partDoc.FindNote(addedId) is { } curNewNote4) {
                    noteDoc = curNote4;
                    newNoteDoc = curNewNote4;
                }
            }

            if (oldVibLength > 0) {
                DocManager.Inst.ExecuteCmd(new VibratoDepthCommand(partId, addedId, noteDoc.Vibrato.Depth));
                DocManager.Inst.ExecuteCmd(new VibratoPeriodCommand(partId, addedId, noteDoc.Vibrato.Period));

                if (oldVibLengthTicks > newNoteDoc.Duration) {
                    float newVibLengthTicks = oldVibLengthTicks - newNoteDoc.Duration;
                    DocManager.Inst.ExecuteCmd(new VibratoLengthCommand(partId, addedId, 100));
                    DocManager.Inst.ExecuteCmd(new VibratoLengthCommand(partId, noteId, newVibLengthTicks * 100 / noteDoc.Duration));
                    DocManager.Inst.ExecuteCmd(new VibratoFadeInCommand(partId, noteId, oldVibFadeInTicks * 100 / newVibLengthTicks));
                    DocManager.Inst.ExecuteCmd(new VibratoFadeOutCommand(partId, noteId, 0));
                    DocManager.Inst.ExecuteCmd(new VibratoFadeInCommand(partId, addedId, 0));
                    DocManager.Inst.ExecuteCmd(new VibratoFadeOutCommand(partId, addedId, oldVibFadeOutTicks * 100 / newNoteDoc.Duration));
                    double newVibLengthMs = doc.TimeAxis.MsBetweenTickPos(newNoteDoc.Position, newNoteDoc.Position + newVibLengthTicks);
                    float newVibShift = (float)(100 * (newVibLengthMs % vibPeriod / vibPeriod)) + oldVibShift;
                    if (newVibShift > 100) newVibShift -= 100;
                    DocManager.Inst.ExecuteCmd(new VibratoShiftCommand(partId, addedId, newVibShift));
                } else {
                    DocManager.Inst.ExecuteCmd(new VibratoLengthCommand(partId, noteId, 0));
                    DocManager.Inst.ExecuteCmd(new VibratoLengthCommand(partId, addedId, oldVibLengthTicks * 100 / newNoteDoc.Duration));
                    DocManager.Inst.ExecuteCmd(new VibratoFadeInCommand(partId, addedId, oldVibFadeIn));
                    DocManager.Inst.ExecuteCmd(new VibratoFadeOutCommand(partId, addedId, oldVibFadeOut));
                    DocManager.Inst.ExecuteCmd(new VibratoShiftCommand(partId, addedId, oldVibShift));
                }
            }

            valueTip.UpdateValueTip(noteDoc.Duration.ToString());
        }
    }

    class NoteEraseEditState : NoteEditState {
        public override MouseButton MouseButton => mouseButton;
        private MouseButton mouseButton;
        protected override bool ShowValueTip => false;
        protected override string? commandNameKey => "command.note.delete";

        public NoteEraseEditState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            MouseButton mouseButton) : base(control, vm, valueTip) {
            this.mouseButton = mouseButton;
        }
        public override void Update(IPointer pointer, Point point) {
            var notesVm = vm.NotesViewModel;
            var noteHitInfo = notesVm.HitTest.HitTestNote(point);
            if (noteHitInfo.hitBody && notesVm.PartId is Guid partId && noteHitInfo.NoteId != Guid.Empty) {
                DocManager.Inst.ExecuteCmd(new RemoveNoteCommand(partId, noteHitInfo.NoteId));
            }
        }
    }

    class NotePanningState : NoteEditState {
        public override MouseButton MouseButton => MouseButton.Middle;
        protected override bool ShowValueTip => false;
        public NotePanningState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip) : base(control, vm, valueTip) { }
        public override void Begin(IPointer pointer, Point point) {
            pointer.Capture(control);
            startPoint = point;
        }
        public override void End(IPointer pointer, Point point) {
            pointer.Capture(null);
        }
        public override void Update(IPointer pointer, Point point) {
            var notesVm = vm.NotesViewModel;
            double deltaX = (point.X - startPoint.X) / notesVm.TickWidth;
            double deltaY = (point.Y - startPoint.Y) / notesVm.TrackHeight;
            startPoint = point;
            notesVm.TickOffset = notesVm.ClampTickOffset(notesVm.TickOffset - deltaX);
            notesVm.TrackOffset = Math.Max(0, notesVm.TrackOffset - deltaY);
        }
    }

    class PitchPointEditState : NoteEditState {
        public readonly Guid noteId;
        private bool onPoint;
        private float x;
        private float y;
        private int index;
        protected override string? commandNameKey => "command.pitch.editpoint";

        public PitchPointEditState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            Guid noteId,
            int index, bool onPoint, float x, float y) : base(control, vm, valueTip) {
            this.noteId = noteId;
            this.index = index;
            this.onPoint = onPoint;
            this.x = x;
            this.y = y;
        }
        public override void Begin(IPointer pointer, Point point) {
            base.Begin(pointer, point);
            if (!onPoint && vm.NotesViewModel.PartId is Guid partId) {
                var newPt = new PitchPoint(x, y, NotePresets.Default.DefaultPitchShape);
                index++;
                DocManager.Inst.ExecuteCmd(new AddPitchPointCommand(partId, noteId, newPt, index));
            }
        }
        public override void End(IPointer pointer, Point point) {
            var notesVm = vm.NotesViewModel;
            var doc = DocManager.Inst.ProjectDoc;
            if (notesVm.PartId is Guid partId && doc.TryGetVoicePart(partId, out var partDoc) &&
                partDoc.FindNote(noteId) is { } noteDoc && noteDoc.Pitch.Data.Length > 2 &&
                index > 0 && index < noteDoc.Pitch.Data.Length - 1) {
                var pitchPoint = noteDoc.Pitch.Data[index];
                var prev = noteDoc.Pitch.Data[index - 1];
                var delta = notesVm.TickToneToSize(prev.X - pitchPoint.X, (prev.Y - pitchPoint.Y) * 0.1);
                bool removed = false;
                if (delta.Width * delta.Width + delta.Height * delta.Height < 64) {
                    DocManager.Inst.ExecuteCmd(new DeletePitchPointCommand(partId, noteId, index));
                    removed = true;
                }
                if (!removed) {
                    var next = noteDoc.Pitch.Data[index + 1];
                    delta = notesVm.TickToneToSize(next.X - pitchPoint.X, (next.Y - pitchPoint.Y) * 0.1);
                    if (delta.Width * delta.Width + delta.Height * delta.Height < 64) {
                        DocManager.Inst.ExecuteCmd(new DeletePitchPointCommand(partId, noteId, index));
                    }
                }
            }
            base.End(pointer, point);
        }
        public override void Update(IPointer pointer, Point point) {
            var notesVm = vm.NotesViewModel;
            var doc = DocManager.Inst.ProjectDoc;
            if (notesVm.PartId is not Guid partId || !doc.TryGetVoicePart(partId, out var partDoc) ||
                partDoc.FindNote(noteId) is not { } noteDoc || index < 0 || index >= noteDoc.Pitch.Data.Length) {
                return;
            }
            var pitchPoint = noteDoc.Pitch.Data[index];
            double notePosMs = doc.TimeAxis.TickPosToMsPos(partDoc.Position + noteDoc.Position);
            double x = doc.TimeAxis.TickPosToMsPos(notesVm.PointToTick(point) + partDoc.Position);
            double deltaX = x - (notePosMs + pitchPoint.X);
            bool isFirst = index == 0;
            bool isLast = index == noteDoc.Pitch.Data.Length - 1;
            if (!isFirst) {
                deltaX = Math.Max(deltaX, noteDoc.Pitch.Data[index - 1].X - pitchPoint.X);
            }
            if (!isLast) {
                deltaX = Math.Min(deltaX, noteDoc.Pitch.Data[index + 1].X - pitchPoint.X);
            }
            double deltaY;
            if (isLast) {
                deltaY = -pitchPoint.Y;
            } else if (isFirst && noteDoc.Pitch.SnapFirst) {
                float snapTone = noteDoc.AdjustedTone;
                var layout = Core.Execution.AppSession.Current.WorkGraph.GetOrBuildNoteLayout(doc, partDoc.Id);
                if (layout != null && layout.TryGetEntry(noteId, out var entry) && entry.PrevIndex >= 0 && entry.PrevIndex < partDoc.Notes.Length) {
                    var prevDoc = partDoc.Notes[entry.PrevIndex];
                    if (prevDoc.End == noteDoc.Position) {
                        snapTone = prevDoc.AdjustedTone;
                    }
                }
                deltaY = (snapTone - noteDoc.AdjustedTone) * 10 - pitchPoint.Y;
            } else if (ctrlHeld) {
                var snappedSemitone = Math.Round(notesVm.PointToToneDouble(point) - noteDoc.AdjustedTone, MidpointRounding.AwayFromZero);
                deltaY = snappedSemitone * 10 - pitchPoint.Y;
            } else if (altShiftHeld && noteDoc.Pitch.Data.Length > 2 && !isLast) {
                deltaY = noteDoc.Pitch.Data[index + 1].Y - pitchPoint.Y;
            } else if (shiftHeld && noteDoc.Pitch.Data.Length > 2 && !isFirst) {
                deltaY = noteDoc.Pitch.Data[index - 1].Y - pitchPoint.Y;
            } else {
                deltaY = (notesVm.PointToToneDouble(point) - noteDoc.AdjustedTone) * 10 - pitchPoint.Y;
            }
            if (deltaX == 0 && deltaY == 0) {
                return;
            }
            DocManager.Inst.ExecuteCmd(new MovePitchPointCommand(partId, noteId, index, (float)deltaX, (float)deltaY));
            valueTip.UpdateValueTip($"{pitchPoint.X + deltaX:0.0}ms, {(pitchPoint.Y + deltaY) * 10:0}cent");
        }
    }

    /// <summary>
    /// UI-local stroke buffer for continuous curve drawing/resetting. Accumulates
    /// pointer segments into a cloned <see cref="UCurve"/> preview at pointer rate
    /// (zero document allocations or work-graph runs) and commits a single
    /// <see cref="MergedSetCurveCommand"/> on pointer release.
    /// </summary>
    sealed class CurveStrokeBuffer {
        private readonly Guid partId;
        private readonly ExpressionDescriptorDoc descriptor;
        private readonly string key;
        private readonly List<int> xs;
        private readonly List<int> ys;
        private readonly NotesViewModel notesVm;
        private readonly Control control;
        private bool dirty;

        public CurveStrokeBuffer(
                NotesViewModel notesVm,
                Control control,
                Guid partId,
                ExpressionDescriptorDoc descriptor,
                string key) {
            this.notesVm = notesVm;
            this.control = control;
            this.partId = partId;
            this.descriptor = descriptor;
            this.key = key;
            IReadOnlyList<int>? realXs = null;
            IReadOnlyList<int>? realYs = null;
            if (DocManager.Inst.ProjectDoc.TryGetVoicePart(partId, out var partDoc) &&
                partDoc.FindCurve(key) is { } existing) {
                xs = existing.Xs.ToList();
                ys = existing.Ys.ToList();
                realXs = existing.RealXs.IsDefault ? null : existing.RealXs;
                realYs = existing.RealYs.IsDefault ? null : existing.RealYs;
            } else {
                xs = new List<int>();
                ys = new List<int>();
            }
            notesVm.SetActiveCurvePreview(key, new NotesViewModel.CurvePreview(xs, ys, realXs, realYs));
        }

        public void AddSegment(int x, double y, int lastX, double lastY) {
            if (!DocManager.Inst.ProjectDoc.TryGetVoicePart(partId, out var partDoc)) {
                return;
            }
            int x0 = lastX;
            double y0 = lastY;
            int x1 = x;
            double y1 = y;
            if (!SetCurveCommand.ClipToDuration(partDoc.Duration, ref x0, ref y0, ref x1, ref y1)) {
                return;
            }
            int clampedY0 = (int)Math.Clamp(Math.Round(y0), descriptor.Min, descriptor.Max);
            int clampedY1 = (int)Math.Clamp(Math.Round(y1), descriptor.Min, descriptor.Max);
            CurveDoc.ApplySegment(xs, ys, x1, clampedY1, x0, clampedY0, (int)descriptor.DefaultValue);
            dirty = true;
            control.InvalidateVisual();
        }

        public void Commit() {
            notesVm.ClearActiveCurvePreview();
            if (!dirty) {
                control.InvalidateVisual();
                return;
            }
            var (simplifiedXs, simplifiedYs) = CurveDoc.SimplifyToArrays(xs, ys, descriptor.Min, descriptor.Max);
            DocManager.Inst.ExecuteCmd(new MergedSetCurveCommand(
                partId, key,
                simplifiedXs, simplifiedYs));
        }
    }

    class ExpSetValueState : NoteEditState {
        public override bool UsesIntermediatePoints => true;
        private Point firstPoint;
        private Point lastPoint;
        private ExpressionDescriptorDoc? descriptor;
        private readonly USinger? singer;
        private double startValue = 0;
        private bool shiftWasHeld = false;
        private CurveStrokeBuffer? strokeBuffer;
        protected override string? commandNameKey => "command.exp.edit";

        public ExpSetValueState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            ExpressionDescriptorDoc descriptor) : base(control, vm, valueTip) {
            var notesVm = vm.NotesViewModel;
            var doc = DocManager.Inst.ProjectDoc;
            if (notesVm.PartId is Guid partId && doc.TryGetVoicePart(partId, out var partDoc) &&
                doc.GetTrackByNo(partDoc.TrackNo) is { } trackDoc &&
                !string.IsNullOrEmpty(trackDoc.SingerId)) {
                singer = SingerManager.Inst.GetSinger(trackDoc.SingerId);
            }
            this.descriptor = descriptor;
        }
        public override void Begin(IPointer pointer, Point point) {
            base.Begin(pointer, point);
            firstPoint = point;
            lastPoint = point;
            startValue = 0;
            var notesVm = vm.NotesViewModel;
            if (descriptor?.Type == UExpressionType.Curve && notesVm.PartId is Guid pid) {
                strokeBuffer = new CurveStrokeBuffer(notesVm, control, pid, descriptor, notesVm.PrimaryKey);
            }
        }
        public override void End(IPointer pointer, Point point) {
            strokeBuffer?.Commit();
            strokeBuffer = null;
            base.End(pointer, point);
        }
        public override void Update(IPointer pointer, Point point) {
            if (descriptor == null) {
                return;
            }
            if (descriptor.Type == UExpressionType.MaskedCurve) {
                UpdateCurveExp(pointer, point, masked: true);
            } else if (descriptor.Type != UExpressionType.Curve) {
                UpdatePhonemeExp(pointer, point);
            } else {
                UpdateCurveExp(pointer, point);
            }
            bool typeOptions = descriptor.Type == UExpressionType.Options;
            double viewMax = descriptor.Max + (typeOptions ? 1 : 0);
            double displayValue;
            if (shiftHeld) {
                displayValue = startValue;
            } else {
                displayValue = descriptor.Min + (viewMax - descriptor.Min) * (1 - point.Y / control.Bounds.Height);
                displayValue = Math.Max(descriptor.Min, Math.Min(descriptor.Max, displayValue));
            }
            string valueTipText = string.Empty;
            if (typeOptions) {
                int index = (int)displayValue;
                if (!descriptor.Options.IsDefault && index >= 0 && index < descriptor.Options.Length) {
                    var value = string.IsNullOrWhiteSpace(descriptor.Options[index]) ? "(Default)" : descriptor.Options[index];
                    if (descriptor.Abbr == Ustx.CLR && singer is ClassicSinger classicSinger) {
                        var subbanks = classicSinger.Subbanks
                            .Where(bank => bank.Color == descriptor.Options[index])
                            .OrderBy(bank => bank.toneSet.FirstOrDefault());
                        if (subbanks.Count() > 1) {
                            var low = string.IsNullOrWhiteSpace(subbanks.First().Prefix) ? subbanks.First().Suffix : subbanks.First().Prefix;
                            var high = string.IsNullOrWhiteSpace(subbanks.Last().Prefix) ? subbanks.Last().Suffix : subbanks.Last().Prefix;
                            valueTipText = $"{value}: \"{low}\" - \"{high}\"";
                        } else if (subbanks.Count() == 1) {
                            var suffix = string.IsNullOrWhiteSpace(subbanks.First().Prefix) ? subbanks.First().Suffix : subbanks.First().Prefix;
                            if (string.IsNullOrWhiteSpace(suffix)) {
                                valueTipText = value;
                            } else {
                                valueTipText = $"{value}: \"{suffix}\"";
                            }
                        }
                    } else {
                        valueTipText = value;
                    }
                } else {
                    valueTipText = "Error: out of range";
                }
                if (string.IsNullOrEmpty(valueTipText)) {
                    valueTipText = "\"\"";
                }
            } else {
                valueTipText = ((int)displayValue).ToString();
            }
            valueTip.UpdateValueTip(valueTipText);
            lastPoint = point;
            shiftWasHeld = shiftHeld;
        }
        private void UpdatePhonemeExp(IPointer pointer, Point point) {
            if (descriptor == null) {
                return;
            }
            var notesVm = vm.NotesViewModel;
            var doc = DocManager.Inst.ProjectDoc;
            if (notesVm.PartId is not Guid partId || !doc.TryGetVoicePart(partId, out var partDoc) ||
                doc.GetTrackByNo(partDoc.TrackNo) is not { } trackDoc) {
                return;
            }
            var layout = Core.Execution.AppSession.Current.WorkGraph.GetOrBuildNoteLayout(doc, partId);
            var p1 = lastPoint;
            var p2 = point;
            if (p1.X > p2.X) {
                Swap(ref p1, ref p2);
            }
            string key = notesVm.PrimaryKey;
            var hits = notesVm.HitTest.HitTestExpRange(p1, p2);
            double viewMax = descriptor.Max + (descriptor.Type == UExpressionType.Options ? 1 : 0);
            if (shiftHeld != shiftWasHeld) {
                startValue = descriptor.Min + (viewMax - descriptor.Min) * (1 - point.Y / control.Bounds.Height);
                startValue = Math.Max(descriptor.Min, Math.Min(descriptor.Max, startValue));
            }
            foreach (var hit in hits) {
                if (hit.PhonemeDoc == null || hit.NoteDoc == null) {
                    continue;
                }
                if (Preferences.Default.LockUnselectedNotesExpressions && notesVm.Selection.Count > 0 && !notesVm.Selection.Contains(hit.PhonemeDoc.NoteId)) {
                    continue;
                }
                var valuePoint = notesVm.TickToneToPoint(hit.NoteDoc.Position + hit.PhonemeDoc.Position, 0);
                double y = Lerp(p1, p2, valuePoint.X);
                double newValue = descriptor.Min + (viewMax - descriptor.Min) * (1 - y / control.Bounds.Height);
                newValue = Math.Max(descriptor.Min, Math.Min(descriptor.Max, newValue));

                float value = hit.PhonemeDoc.GetExpression(doc, trackDoc, partDoc, layout, key).Value;
                double finalValue = shiftHeld ? startValue : newValue;
                if ((int)finalValue == (int)value) {
                    continue;
                }
                Guid leadingNoteId = layout?.ResolveLeadingNote(partDoc, hit.PhonemeDoc.NoteId)?.Id ?? hit.PhonemeDoc.NoteId;
                DocManager.Inst.ExecuteCmd(new SetPhonemeExpressionCommand(
                    partId, leadingNoteId, hit.PhonemeDoc.PhonemeIndex, key, (int)finalValue));
            }
        }
        private void UpdateCurveExp(IPointer pointer, Point point, bool masked = false) {
            var notesVm = vm.NotesViewModel;
            if (descriptor == null || notesVm.CurrentPartDoc is not { } openPart) {
                return;
            }
            // Masked curves keep fractional values; curves round to integers.
            double Value(Point p) {
                double value = descriptor.Min + (descriptor.Max - descriptor.Min) * (1 - p.Y / control.Bounds.Height);
                return masked ? value : Math.Round(value);
            }
            int lastX = notesVm.PointToTick(lastPoint);
            int x = notesVm.PointToTick(point);
            double lastY = Value(lastPoint);
            double y = Value(point);
            if (shiftHeld != shiftWasHeld) {
                firstPoint = point;
            }
            if (ctrlShiftHeld) {
                lastX = notesVm.PointToTick(firstPoint);
                x = notesVm.PointToTick(lastPoint);
                lastY = Value(lastPoint);
                y = Value(lastPoint);
            } else if (shiftHeld) {
                lastX = notesVm.PointToTick(lastPoint);
                x = notesVm.PointToTick(point);
                lastY = Value(firstPoint);
                y = Value(firstPoint);
                startValue = y;
            }
            if (masked) {
                DocManager.Inst.ExecuteCmd(new SetMaskedCurveCommand(openPart, notesVm.PrimaryKey, lastX, (float)lastY, x, (float)y, withinPart: true));
            } else if (strokeBuffer != null) {
                strokeBuffer.AddSegment(x, y, lastX, lastY);
            } else if (notesVm.PartId is Guid partId) {
                DocManager.Inst.ExecuteCmd(new SetCurveCommand(partId, notesVm.PrimaryKey, x, (int)y, lastX, (int)lastY, withinPart: true));
            }
        }
    }

    class ExpResetValueState : NoteEditState {
        public override bool UsesIntermediatePoints => true;
        private Point lastPoint;
        private ExpressionDescriptorDoc? descriptor;
        private CurveStrokeBuffer? strokeBuffer;
        public override MouseButton MouseButton => mouseButton;
        private MouseButton mouseButton;
        protected override string? commandNameKey => "command.exp.reset";

        public ExpResetValueState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            ExpressionDescriptorDoc descriptor,
            MouseButton mouseButton = MouseButton.Right) : base(control, vm, valueTip) {
            this.descriptor = descriptor;
            this.mouseButton = mouseButton;
        }
        public override void Begin(IPointer pointer, Point point) {
            base.Begin(pointer, point);
            lastPoint = point;
            var notesVm = vm.NotesViewModel;
            if (descriptor?.Type == UExpressionType.Curve && notesVm.PartId is Guid pid) {
                strokeBuffer = new CurveStrokeBuffer(notesVm, control, pid, descriptor, notesVm.PrimaryKey);
            }
        }
        public override void End(IPointer pointer, Point point) {
            strokeBuffer?.Commit();
            strokeBuffer = null;
            base.End(pointer, point);
        }
        public override void Update(IPointer pointer, Point point) {
            if (descriptor == null) {
                return;
            }
            if (descriptor.Type == UExpressionType.MaskedCurve) {
                // Erasing removes the values: a masked curve has no default to reset to.
                var notesVm = vm.NotesViewModel;
                if (notesVm.PartId is Guid clearPartId) {
                    DocManager.Inst.ExecuteCmd(new ClearMaskedCurveCommand(
                        clearPartId, notesVm.PrimaryKey, notesVm.PointToTick(lastPoint), notesVm.PointToTick(point)));
                }
                lastPoint = point;
                return;
            }
            if (descriptor.Type != UExpressionType.Curve) {
                ResetPhonemeExp(pointer, point);
            } else {
                ResetCurveExp(pointer, point);
            }
            valueTip.UpdateValueTip(descriptor.CustomDefaultValue.ToString());
        }
        private void ResetPhonemeExp(IPointer pointer, Point point) {
            var notesVm = vm.NotesViewModel;
            var doc = DocManager.Inst.ProjectDoc;
            if (descriptor == null || notesVm.PartId is not Guid partId ||
                !doc.TryGetVoicePart(partId, out var partDoc) ||
                doc.GetTrackByNo(partDoc.TrackNo) is not { } trackDoc) {
                return;
            }
            var layout = Core.Execution.AppSession.Current.WorkGraph.GetOrBuildNoteLayout(doc, partId);
            var p1 = lastPoint;
            var p2 = point;
            if (p1.X > p2.X) {
                Swap(ref p1, ref p2);
            }
            string key = notesVm.PrimaryKey;
            var hits = notesVm.HitTest.HitTestExpRange(p1, p2);
            foreach (var hit in hits) {
                if (hit.PhonemeDoc == null) {
                    continue;
                }
                if (Preferences.Default.LockUnselectedNotesExpressions && notesVm.Selection.Count > 0 && !notesVm.Selection.Contains(hit.PhonemeDoc.NoteId)) {
                    continue;
                }
                if (!hit.PhonemeDoc.GetExpression(doc, trackDoc, partDoc, layout, key).IsUserSet) {
                    continue;
                }
                Guid leadingNoteId = layout?.ResolveLeadingNote(partDoc, hit.PhonemeDoc.NoteId)?.Id ?? hit.PhonemeDoc.NoteId;
                DocManager.Inst.ExecuteCmd(new SetPhonemeExpressionCommand(
                    partId, leadingNoteId, hit.PhonemeDoc.PhonemeIndex, key, null));
            }
        }
        private void ResetCurveExp(IPointer pointer, Point point) {
            var notesVm = vm.NotesViewModel;
            int lastX = notesVm.PointToTick(lastPoint);
            int x = notesVm.PointToTick(point);
            if (descriptor != null && notesVm.PartId is Guid partId) {
                if (strokeBuffer != null) {
                    strokeBuffer.AddSegment(x, descriptor.DefaultValue, lastX, descriptor.DefaultValue);
                } else {
                    DocManager.Inst.ExecuteCmd(new SetCurveCommand(
                        partId, notesVm.PrimaryKey,
                        x, (int)descriptor.DefaultValue, lastX, (int)descriptor.DefaultValue, withinPart: true));
                }
            }
        }
    }

    class CurveSelectionState : NoteEditState {
        private int startTick;
        private int? endTick;
        private ExpressionDescriptorDoc? descriptor;
        protected override bool ShowValueTip => false;

        public CurveSelectionState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            ExpressionDescriptorDoc descriptor) : base(control, vm, valueTip) {
            this.descriptor = descriptor;
        }
        public override void Begin(IPointer pointer, Point point) {
            pointer.Capture(control);
            startPoint = point;
            var notesVm = vm.NotesViewModel;
            int snapUnit = DocManager.Inst.ProjectDoc.Resolution * 4 / notesVm.SnapDiv;
            int tick = notesVm.PointToTick(point);
            if (Preferences.Default.DefaultSnapCurve) {
            if (notesVm.IsSnapOn) {
                tick = (int)Math.Floor((double)tick / snapUnit) * snapUnit;
            }
            }
            startTick = tick;
        }
        public override void End(IPointer pointer, Point point) {
            pointer.Capture(null);
        }
        public override void Update(IPointer pointer, Point point) {
            var notesVm = vm.NotesViewModel;
            if (descriptor == null || notesVm.PartId is not Guid partId ||
                !DocManager.Inst.ProjectDoc.TryGetVoicePart(partId, out var partDoc)) {
                return;
            }
            int snapUnit = DocManager.Inst.ProjectDoc.Resolution * 4 / notesVm.SnapDiv;
            int tick = notesVm.PointToTick(point);
            if (notesVm.IsSnapOn) {
                tick = (int)Math.Floor((double)tick / snapUnit) * snapUnit;
            }
            if (endTick == tick) return;
            endTick = tick;
            if (startTick == tick) {
                vm.CurveViewModel.ClearSelect();
                return;
            }
            // Only the open part's ticks can be selected; the lanes show the track around it too.
            int minTick = Math.Max(0, Math.Min(tick, startTick));
            int maxTick = Math.Min(partDoc.Duration, Math.Max(tick, startTick));
            if (minTick >= maxTick) {
                vm.CurveViewModel.ClearSelect();
                return;
            }
            vm.CurveViewModel.Select(descriptor, minTick, maxTick, partDoc.FindCurve(descriptor.Abbr));
        }
    }
    abstract class CurveTransformState : NoteEditState {
        protected readonly ExpressionDescriptorDoc descriptor;
        protected CurveSelection? initialSelection;
        protected string abbr = string.Empty;

        protected int[] baseXs = Array.Empty<int>();
        protected int[] baseYs = Array.Empty<int>();

        protected int lastStartTick;
        protected int lastEndTick;

        protected override bool ShowValueTip => true;
        protected override string? commandNameKey => "command.exp.edit";

        public CurveTransformState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            ExpressionDescriptorDoc descriptor) : base(control, vm, valueTip) {
            this.descriptor = descriptor;
        }

        public override void Begin(IPointer pointer, Point point) {
            base.Begin(pointer, point);

            abbr = descriptor.Abbr;

            if (!vm.CurveViewModel.TryGetSelection(abbr, out var selection)) {
                initialSelection = null;
                return;
            }

            initialSelection = selection;

            CurveDoc? curveDoc = vm.NotesViewModel.PartId is Guid pid &&
                DocManager.Inst.ProjectDoc.TryGetVoicePart(pid, out var partDoc)
                ? partDoc.FindCurve(abbr)
                : null;
            baseXs = curveDoc != null ? curveDoc.Xs.ToArray() : Array.Empty<int>();
            baseYs = curveDoc != null ? curveDoc.Ys.ToArray() : Array.Empty<int>();

            lastStartTick = initialSelection.StartPoint.x;
            lastEndTick = initialSelection.EndPoint.x;
        }

        public override void Update(IPointer pointer, Point point) {
            if (!CanEdit(out var partId, out var curveDoc)) {
                return;
            }

            var oldXs = curveDoc.Xs.ToArray();
            var oldYs = curveDoc.Ys.ToArray();
            var (newXs, newYs) = BuildEditedCurve(point);

            if (!oldXs.SequenceEqual(newXs) || !oldYs.SequenceEqual(newYs)) {
                DocManager.Inst.ExecuteCmd(new MergedSetCurveCommand(
                    partId,
                    abbr,
                    newXs,
                    newYs));

                // Keep the displayed selection in sync with the edited curve while dragging.
                if (DocManager.Inst.ProjectDoc.TryGetVoicePart(partId, out var partDoc) &&
                    DocManager.Inst.ProjectDoc.TryGetTrackExpression(partDoc.TrackNo, abbr, out var descDoc)) {
                    vm.CurveViewModel.Select(
                        descDoc,
                        lastStartTick,
                        lastEndTick,
                        partDoc.FindCurve(abbr));
                }
            }
        }

        public override void End(IPointer pointer, Point point) {
            base.End(pointer, point);
            initialSelection = null;
        }

        private bool CanEdit(out Guid partId, out CurveDoc curve) {
            partId = Guid.Empty;
            curve = null!;

            if (initialSelection == null || !initialSelection.HasValue(abbr)) {
                return false;
            }

            var notesVm = vm.NotesViewModel;
            if (notesVm.PartId is not Guid pid || !DocManager.Inst.ProjectDoc.TryGetVoicePart(pid, out var partDoc)) {
                return false;
            }

            var targetCurve = partDoc.FindCurve(abbr);
            if (targetCurve == null) {
                return false;
            }

            partId = pid;
            curve = targetCurve;
            return true;
        }

        private (int[] xs, int[] ys) BuildEditedCurve(Point point) {
            if (initialSelection == null || !initialSelection.HasValue(abbr)) {
                return (baseXs, baseYs);
            }

            initialSelection.GetSelectedRange(abbr, out var selectedXs, out var selectedYs);

            var start = initialSelection.StartPoint;
            var end = initialSelection.EndPoint;
            int movedStartTick = TransformX(start.x, start.y, point);
            int movedEndTick = TransformX(end.x, end.y, point);

            int originalMinTick = Math.Min(start.x, end.x);
            int originalMaxTick = Math.Max(start.x, end.x);
            int movedMinTick = Math.Min(movedStartTick, movedEndTick);
            int movedMaxTick = Math.Max(movedStartTick, movedEndTick);

            var points = new List<(int x, int y)>(selectedXs.Count);
            for (int i = 0; i < selectedXs.Count; i++) {
                points.Add((
                    TransformX(selectedXs[i], selectedYs[i], point),
                    TransformY(selectedXs[i], selectedYs[i], point)));
            }

            lastStartTick = movedStartTick;
            lastEndTick = movedEndTick;

            if (movedMaxTick < originalMinTick || originalMaxTick < movedMinTick) {
                // The selection no longer overlaps its original range: clear the original range and
                // overwrite the destination separately, leaving the curve in between untouched.
                var (clearedXs, clearedYs) = CurveDoc.ReplaceRange(
                    baseXs, baseYs, originalMinTick, originalMaxTick, Array.Empty<(int x, int y)>(), descriptor);
                return CurveDoc.ReplaceRange(
                    clearedXs, clearedYs, movedMinTick, movedMaxTick, points, descriptor);
            }
            // Clear both the original range and the destination range as one range.
            return CurveDoc.ReplaceRange(
                baseXs, baseYs,
                Math.Min(originalMinTick, movedMinTick), Math.Max(originalMaxTick, movedMaxTick),
                points, descriptor);
        }

        protected virtual int TransformX(int x, int y, Point point) {
            return x;
        }

        protected virtual int TransformY(int x, int y, Point point) {
            return y;
        }

        protected int PointToTick(Point point) {
            var notesVm = vm.NotesViewModel;

            int tick = notesVm.PointToTick(point);
            if (notesVm.IsSnapOn) {
                int snapUnit = DocManager.Inst.ProjectDoc.Resolution * 4 / notesVm.SnapDiv;
                tick = (int)Math.Floor((double)tick / snapUnit) * snapUnit;
            }

            return tick;
        }

        protected int PointToCurveValue(Point point) {
            if (control.Bounds.Height <= 0) {
                return ClampY(descriptor.CustomDefaultValue);
            }

            return ClampY(Math.Round(
                descriptor.Min + (descriptor.Max - descriptor.Min) * (1 - point.Y / control.Bounds.Height)));
        }

        protected int ClampTick(int tick) {
            return Math.Max(0, tick);
        }

        protected int ClampY(double y) {
            return (int)Math.Round(Math.Clamp(y, descriptor.Min, descriptor.Max));
        }
    }

    class CurveVerticalShiftState : CurveTransformState {
        public CurveVerticalShiftState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            ExpressionDescriptorDoc descriptor) : base(control, vm, valueTip, descriptor) {
        }

        protected override int TransformY(int x, int y, Point point) {
            int deltaY = PointToCurveValue(point) - PointToCurveValue(startPoint);
            valueTip.UpdateValueTip($"add:{deltaY:0}");
            return y + deltaY;
        }
    }

    class CurveVerticalStretchState : CurveTransformState {
        private int centerY;

        public CurveVerticalStretchState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            ExpressionDescriptorDoc descriptor) : base(control, vm, valueTip, descriptor) {
        }

        public override void Begin(IPointer pointer, Point point) {
            base.Begin(pointer, point);
            centerY = GetSelectionCenterY();
        }

        protected override int TransformY(int x, int y, Point point) {
            if (initialSelection == null || !initialSelection.HasValue(abbr)) {
                return y;
            }

            int deltaY = PointToCurveValue(point) - PointToCurveValue(startPoint);
            double range = descriptor.Max - descriptor.Min;
            if (range <= 0) {
                return y;
            }

            double scale = 1.0 + deltaY / range;
            valueTip.UpdateValueTip($"scale:{scale:0.00}");

            double stretchedY = Math.Round(centerY + (y - centerY) * scale);

            return ClampY(stretchedY);
        }

        private int GetSelectionCenterY() {
            if (initialSelection == null || !initialSelection.HasValue(abbr)) {
                return ClampY(descriptor.CustomDefaultValue);
            }

            initialSelection.GetSelectedRange(abbr, out _, out var ys);

            if (ys.Count == 0) {
                return ClampY(descriptor.CustomDefaultValue);
            }

            int minY = ys.Min();
            int maxY = ys.Max();
            return (minY + maxY) / 2;
        }
    }

    abstract class PhonemeExpTransformState : NoteEditState {
        protected readonly ExpressionDescriptorDoc descriptor;
        // Each target keeps the phoneme as it was at Begin and its value then.
        // The phoneme is only used to find its note and index; the current value
        // is read from the latest ProjectDoc on every update.
        private readonly List<(Core.WorkGraph.PhonemeDoc phoneme, int value)> targets =
            new List<(Core.WorkGraph.PhonemeDoc, int)>();

        protected override bool ShowValueTip => targets.Count > 0;
        protected override string? commandNameKey => "command.exp.edit";

        public PhonemeExpTransformState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            ExpressionDescriptorDoc descriptor) : base(control, vm, valueTip) {
            this.descriptor = descriptor;
        }

        public override void Begin(IPointer pointer, Point point) {
            targets.Clear();
            var notesVm = vm.NotesViewModel;
            if (notesVm.Selection.Count > 0 && TryGetPart(out var doc, out var partId, out var partDoc, out var trackDoc) &&
                Core.Execution.AppSession.Current.WorkGraph.TryGetLivePhonemes(partId, out var live) && live != null) {
                var layout = Core.Execution.AppSession.Current.WorkGraph.GetOrBuildNoteLayout(doc, partId);
                foreach (var phoneme in live.Phonemes) {
                    if (notesVm.Selection.Contains(phoneme.NoteId)) {
                        float value = phoneme.GetExpression(doc, trackDoc, partDoc, layout, descriptor.Abbr).Value;
                        targets.Add((phoneme, (int)value));
                    }
                }
            }
            base.Begin(pointer, point);
            if (targets.Count > 0) {
                OnBegin(targets.Select(t => t.value).ToList());
            }
        }

        public override void End(IPointer pointer, Point point) {
            base.End(pointer, point);
            targets.Clear();
        }

        public override void Update(IPointer pointer, Point point) {
            if (targets.Count == 0 || !TryGetPart(out var doc, out var partId, out var partDoc, out var trackDoc)) {
                return;
            }
            var layout = Core.Execution.AppSession.Current.WorkGraph.GetOrBuildNoteLayout(doc, partId);
            double deltaValue = PointToValue(point) - PointToValue(startPoint);
            foreach (var (phoneme, value) in targets) {
                int newValue = (int)Math.Round(Math.Clamp(
                    TransformValue(value, deltaValue), descriptor.Min, descriptor.Max));
                int currentValue = (int)phoneme.GetExpression(doc, trackDoc, partDoc, layout, descriptor.Abbr).Value;
                if (newValue == currentValue) {
                    continue;
                }
                Guid leadingNoteId = layout?.ResolveLeadingNote(partDoc, phoneme.NoteId)?.Id ?? phoneme.NoteId;
                DocManager.Inst.ExecuteCmd(new SetPhonemeExpressionCommand(
                    partId, leadingNoteId, phoneme.PhonemeIndex, descriptor.Abbr, newValue));
            }
            valueTip.UpdateValueTip(GetValueTip(deltaValue));
        }

        protected virtual void OnBegin(IReadOnlyList<int> values) { }
        protected abstract double TransformValue(int value, double deltaValue);
        protected abstract string GetValueTip(double deltaValue);

        private bool TryGetPart(out ProjectDoc doc, out Guid partId, out VoicePartDoc partDoc, out TrackDoc trackDoc) {
            doc = DocManager.Inst.ProjectDoc;
            partId = Guid.Empty;
            partDoc = null!;
            trackDoc = null!;
            if (vm.NotesViewModel.PartId is not Guid id || !doc.TryGetVoicePart(id, out var part) ||
                doc.GetTrackByNo(part.TrackNo) is not { } track) {
                return false;
            }
            partId = id;
            partDoc = part;
            trackDoc = track;
            return true;
        }

        private double PointToValue(Point point) {
            if (control.Bounds.Height <= 0) {
                return Math.Clamp(descriptor.CustomDefaultValue, descriptor.Min, descriptor.Max);
            }
            return Math.Clamp(
                Math.Round(descriptor.Min + (descriptor.Max - descriptor.Min) * (1 - point.Y / control.Bounds.Height)),
                descriptor.Min, descriptor.Max);
        }
    }

    class PhonemeExpVerticalShiftState : PhonemeExpTransformState {
        public PhonemeExpVerticalShiftState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            ExpressionDescriptorDoc descriptor) : base(control, vm, valueTip, descriptor) {
        }

        protected override double TransformValue(int value, double deltaValue) => value + deltaValue;
        protected override string GetValueTip(double deltaValue) => $"add:{deltaValue:0}";
    }

    class PhonemeExpVerticalStretchState : PhonemeExpTransformState {
        private double center;

        public PhonemeExpVerticalStretchState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            ExpressionDescriptorDoc descriptor) : base(control, vm, valueTip, descriptor) {
        }

        protected override void OnBegin(IReadOnlyList<int> values) {
            center = values.Count == 0
                ? descriptor.CustomDefaultValue
                : (values.Min() + values.Max()) / 2.0;
        }

        protected override double TransformValue(int value, double deltaValue) {
            double range = descriptor.Max - descriptor.Min;
            if (range <= 0) {
                return value;
            }
            double scale = 1.0 + deltaValue / range;
            return center + (value - center) * scale;
        }

        protected override string GetValueTip(double deltaValue) {
            double range = descriptor.Max - descriptor.Min;
            double scale = range <= 0 ? 1.0 : 1.0 + deltaValue / range;
            return $"scale:{scale:0.00}";
        }
    }

    class CurveHorizontalShiftState : CurveTransformState {
        public CurveHorizontalShiftState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            ExpressionDescriptorDoc descriptor) : base(control, vm, valueTip, descriptor) {
        }

        protected override int TransformX(int x, int y, Point point) {
            int deltaTick = PointToTick(point) - PointToTick(startPoint);
            return ClampTick(x + deltaTick);
        }
    }

    class CurveHorizontalStretchState : CurveTransformState {
        public CurveHorizontalStretchState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            ExpressionDescriptorDoc descriptor) : base(control, vm, valueTip, descriptor) {
        }

        protected override int TransformX(int x, int y, Point point) {
            if (initialSelection == null || !initialSelection.HasValue(abbr)) {
                return x;
            }

            int deltaTick = PointToTick(point) - PointToTick(startPoint);

            int startTick = initialSelection.StartPoint.x;
            int endTick = initialSelection.EndPoint.x;

            int minTick = Math.Min(startTick, endTick);
            int maxTick = Math.Max(startTick, endTick);

            int width = maxTick - minTick;
            if (width <= 0) {
                return x;
            }

            double centerTick = (minTick + maxTick) / 2.0;

            double scale = 1.0 + (double)deltaTick / width;
            scale = Math.Max(0.01, scale);

            int stretchedX = (int)Math.Round(centerTick + (x - centerTick) * scale);

            return ClampTick(stretchedX);
        }
    }

    class VibratoChangeStartState : NoteEditState {
        public readonly Guid noteId;
        protected override string? commandNameKey => "command.vibrato.edit";

        public VibratoChangeStartState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            Guid noteId) : base(control, vm, valueTip) {
            this.noteId = noteId;
        }
        public override void Update(IPointer pointer, Point point) {
            var notesVm = vm.NotesViewModel;
            var doc = DocManager.Inst.ProjectDoc;
            if (notesVm.PartId is not Guid partId || !doc.TryGetVoicePart(partId, out var partDoc) ||
                partDoc.FindNote(noteId) is not { } noteDoc) {
                return;
            }
            int tick = notesVm.PointToTick(point);
            float newLength = 100f - 100f * (tick - noteDoc.Position) / noteDoc.Duration;
            if (newLength != noteDoc.Vibrato.Length) {
                DocManager.Inst.ExecuteCmd(new VibratoLengthCommand(partId, noteId, newLength));
            }
            float display = Math.Clamp(newLength, 0, 100);
            valueTip.UpdateValueTip($"{display:0}%");
        }
    }

    class VibratoChangeInState : NoteEditState {
        public readonly Guid noteId;
        protected override string? commandNameKey => "command.vibrato.edit";

        public VibratoChangeInState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            Guid noteId) : base(control, vm, valueTip) {
            this.noteId = noteId;
        }
        public override void Update(IPointer pointer, Point point) {
            var notesVm = vm.NotesViewModel;
            var doc = DocManager.Inst.ProjectDoc;
            if (notesVm.PartId is not Guid partId || !doc.TryGetVoicePart(partId, out var partDoc) ||
                partDoc.FindNote(noteId) is not { } noteDoc) {
                return;
            }
            int tick = notesVm.PointToTick(point);
            float vibratoTick = noteDoc.Vibrato.Length / 100f * noteDoc.Duration;
            float startTick = noteDoc.Position + noteDoc.Duration - vibratoTick;
            float newIn = (tick - startTick) / vibratoTick * 100f;
            if (newIn != noteDoc.Vibrato.In) {
                if (newIn + noteDoc.Vibrato.Out > 100) {
                    DocManager.Inst.ExecuteCmd(new VibratoFadeOutCommand(partId, noteId, 100 - newIn));
                }
                DocManager.Inst.ExecuteCmd(new VibratoFadeInCommand(partId, noteId, newIn));
            }
            float display = Math.Clamp(newIn, 0, 100);
            valueTip.UpdateValueTip($"{display:0}%");
        }
    }

    class VibratoChangeOutState : NoteEditState {
        public readonly Guid noteId;
        protected override string? commandNameKey => "command.vibrato.edit";

        public VibratoChangeOutState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            Guid noteId) : base(control, vm, valueTip) {
            this.noteId = noteId;
        }
        public override void Update(IPointer pointer, Point point) {
            var notesVm = vm.NotesViewModel;
            var doc = DocManager.Inst.ProjectDoc;
            if (notesVm.PartId is not Guid partId || !doc.TryGetVoicePart(partId, out var partDoc) ||
                partDoc.FindNote(noteId) is not { } noteDoc) {
                return;
            }
            int tick = notesVm.PointToTick(point);
            float vibratoTick = noteDoc.Vibrato.Length / 100f * noteDoc.Duration;
            float newOut = (noteDoc.Position + noteDoc.Duration - tick) / vibratoTick * 100f;
            if (newOut != noteDoc.Vibrato.Out) {
                if (newOut + noteDoc.Vibrato.In > 100) {
                    DocManager.Inst.ExecuteCmd(new VibratoFadeInCommand(partId, noteId, 100 - newOut));
                }
                DocManager.Inst.ExecuteCmd(new VibratoFadeOutCommand(partId, noteId, newOut));
            }
            float display = Math.Clamp(newOut, 0, 100);
            valueTip.UpdateValueTip($"{display:0}%");
        }
    }

    class VibratoChangeDepthState : NoteEditState {
        public readonly Guid noteId;
        protected override string? commandNameKey => "command.vibrato.edit";

        public VibratoChangeDepthState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            Guid noteId) : base(control, vm, valueTip) {
            this.noteId = noteId;
        }
        public override void Update(IPointer pointer, Point point) {
            var notesVm = vm.NotesViewModel;
            var doc = DocManager.Inst.ProjectDoc;
            if (notesVm.PartId is not Guid partId || !doc.TryGetVoicePart(partId, out var partDoc) ||
                partDoc.FindNote(noteId) is not { } noteDoc) {
                return;
            }
            float tone = (float)notesVm.PointToToneDouble(point) - 0.5f;
            float newDepth = (tone - (noteDoc.Tone - 3f)) * 50f;
            if (newDepth != noteDoc.Vibrato.Depth) {
                DocManager.Inst.ExecuteCmd(new VibratoDepthCommand(partId, noteId, newDepth));
            }
            float display = Math.Clamp(newDepth, 5, 200);
            valueTip.UpdateValueTip($"{display:0.0}");
        }
    }

    class VibratoChangePeriodState : NoteEditState {
        public readonly Guid noteId;
        protected override string? commandNameKey => "command.vibrato.edit";

        public VibratoChangePeriodState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            Guid noteId) : base(control, vm, valueTip) {
            this.noteId = noteId;
        }
        public override void Update(IPointer pointer, Point point) {
            var notesVm = vm.NotesViewModel;
            var doc = DocManager.Inst.ProjectDoc;
            if (notesVm.PartId is not Guid partId || !doc.TryGetVoicePart(partId, out var partDoc) ||
                partDoc.FindNote(noteId) is not { } noteDoc) {
                return;
            }
            float vibratoTick = noteDoc.Vibrato.Length / 100f * noteDoc.Duration;
            float startTick = noteDoc.Position + noteDoc.Duration - vibratoTick;
            double startMs = doc.TimeAxis.TickPosToMsPos(startTick + partDoc.Position);
            double pointerMs = doc.TimeAxis.TickPosToMsPos(notesVm.PointToTick(point) + partDoc.Position);
            float newPeriod = (float)((pointerMs - startMs) / (1 + noteDoc.Vibrato.Shift / 100f));
            if (newPeriod != noteDoc.Vibrato.Period) {
                DocManager.Inst.ExecuteCmd(new VibratoPeriodCommand(partId, noteId, newPeriod));
            }
            float display = Math.Clamp(newPeriod, 5, 500);
            valueTip.UpdateValueTip($"{display:0.0}ms");
        }
    }

    class VibratoChangeShiftState : NoteEditState {
        public readonly Guid noteId;
        public readonly Point hitPoint;
        public readonly float initialShift;
        protected override string? commandNameKey => "command.vibrato.edit";

        public VibratoChangeShiftState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            Guid noteId,
            Point hitPoint,
            float initialShift) : base(control, vm, valueTip) {
            this.noteId = noteId;
            this.hitPoint = hitPoint;
            this.initialShift = initialShift;
        }
        public override void Update(IPointer pointer, Point point) {
            var notesVm = vm.NotesViewModel;
            var doc = DocManager.Inst.ProjectDoc;
            if (notesVm.PartId is not Guid partId || !doc.TryGetVoicePart(partId, out var partDoc) ||
                partDoc.FindNote(noteId) is not { } noteDoc) {
                return;
            }
            double notePosMs = doc.TimeAxis.TickPosToMsPos(partDoc.Position + noteDoc.Position);
            float periodTick = doc.TimeAxis.TicksBetweenMsPos(notePosMs, notePosMs + noteDoc.Vibrato.Period);
            float deltaTick = notesVm.PointToTick(point) - notesVm.PointToTick(hitPoint);
            float deltaShift = deltaTick / periodTick * 100f;
            float newShift = initialShift + deltaShift;
            if (newShift != noteDoc.Vibrato.Shift) {
                DocManager.Inst.ExecuteCmd(new VibratoShiftCommand(partId, noteId, newShift));
            }
            float display = Math.Clamp(newShift, 0, 100);
            valueTip.UpdateValueTip($"{display:0}%");
        }
    }

    class PhonemeMoveState : NoteEditState {
        public readonly Guid partId;
        public readonly Guid leadingNoteId;
        public readonly Guid phonemeNoteId;
        public readonly int index;
        public int startOffset;
        protected override string? commandNameKey => "command.phoneme.edit";

        public PhonemeMoveState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            Guid partId,
            Guid leadingNoteId,
            Guid phonemeNoteId,
            int index) : base(control, vm, valueTip) {
            this.partId = partId;
            this.leadingNoteId = leadingNoteId;
            this.phonemeNoteId = phonemeNoteId;
            this.index = index;
        }
        public override void Begin(IPointer pointer, Point point) {
            base.Begin(pointer, point);
            var doc = DocManager.Inst.ProjectDoc;
            if (doc.TryGetVoicePart(partId, out var partDoc)) {
                for (int i = 0; i < partDoc.Notes.Length; i++) {
                    if (partDoc.Notes[i].Id == leadingNoteId) {
                        var overrides = partDoc.Notes[i].PhonemeOverrides;
                        for (int j = 0; j < overrides.Length; j++) {
                            if (overrides[j].Index == index) {
                                startOffset = overrides[j].Offset ?? 0;
                                break;
                            }
                        }
                        break;
                    }
                }
            }
        }
        public override void Update(IPointer pointer, Point point) {
            var notesVm = vm.NotesViewModel;
            var doc = DocManager.Inst.ProjectDoc;
            if (!doc.TryGetVoicePart(partId, out var partDoc)) {
                return;
            }
            int partPos = partDoc.Position;
            int offset = startOffset + notesVm.PointToTick(point) - notesVm.PointToTick(startPoint);
            DocManager.Inst.ExecuteCmd(new PhonemeOffsetCommand(partId, leadingNoteId, index, offset));
            if (Core.Execution.AppSession.Current.WorkGraph.TryGetLivePhonemes(partId, out var live) && live != null &&
                live.TryGetPhoneme(phonemeNoteId, index, out var phoneme, out _, out _)) {
                double offsetMs = doc.TimeAxis.TickPosToMsPos(phoneme.Position + offset + partPos) - phoneme.PositionMs;
                valueTip.UpdateValueTip($"{offsetMs:0.0}ms");
            }
        }
    }

    class PhonemeChangePreutterState : NoteEditState {
        public readonly Guid partId;
        public readonly Guid leadingNoteId;
        public readonly Guid phonemeNoteId;
        public readonly int index;
        protected override string? commandNameKey => "command.phoneme.edit";

        public PhonemeChangePreutterState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            Guid partId,
            Guid leadingNoteId,
            Guid phonemeNoteId,
            int index) : base(control, vm, valueTip) {
            this.partId = partId;
            this.leadingNoteId = leadingNoteId;
            this.phonemeNoteId = phonemeNoteId;
            this.index = index;
        }
        public override void Update(IPointer pointer, Point point) {
            var notesVm = vm.NotesViewModel;
            var doc = DocManager.Inst.ProjectDoc;
            var workGraph = Core.Execution.AppSession.Current.WorkGraph;
            if (!workGraph.TryGetLivePhonemes(partId, out var live) || live == null ||
                !live.TryGetPhoneme(phonemeNoteId, index, out var phoneme, out var prevPhoneme, out _)) {
                return;
            }
            double preutter = doc.TimeAxis.MsBetweenTickPos(notesVm.PointToTick(point), phoneme.Position);
            double preutterDelta = preutter - phoneme.AutoPreutter;
            DocManager.Inst.ExecuteCmd(new PhonemePreutterCommand(partId, leadingNoteId, index, phoneme, prevPhoneme, (float)preutterDelta));
            if (workGraph.TryGetLivePhonemes(partId, out live) && live != null &&
                live.TryGetPhoneme(phonemeNoteId, index, out var updated, out _, out _)) {
                valueTip.UpdateValueTip($"{ThemeManager.GetString("pianoroll.tooltip.preutter")}: {updated.Preutter:0.0}ms ({updated.PreutterDelta ?? 0:+0.0;-0.0;0}ms)");
            }
        }
    }

    class PhonemeChangeAttackTimeState : NoteEditState {
        public readonly Guid partId;
        public readonly Guid leadingNoteId;
        public readonly Guid phonemeNoteId;
        public readonly int index;
        public PhonemeChangeAttackTimeState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            Guid partId,
            Guid leadingNoteId,
            Guid phonemeNoteId,
            int index) : base(control, vm, valueTip) {
            this.partId = partId;
            this.leadingNoteId = leadingNoteId;
            this.phonemeNoteId = phonemeNoteId;
            this.index = index;
        }
        public override void Update(IPointer pointer, Point point) {
            var notesVm = vm.NotesViewModel;
            var doc = DocManager.Inst.ProjectDoc;
            var workGraph = Core.Execution.AppSession.Current.WorkGraph;
            if (!doc.TryGetVoicePart(partId, out var partDoc) ||
                !workGraph.TryGetLivePhonemes(partId, out var live) || live == null ||
                !live.TryGetPhoneme(phonemeNoteId, index, out var phoneme, out _, out _)) {
                return;
            }
            double p1x = phoneme.PositionMs + Math.Max(-phoneme.Preutter + 5, -phoneme.Preutter + phoneme.FadeIn);
            double attackTimeDelta = doc.TimeAxis.TickPosToMsPos(notesVm.PointToTick(point) + partDoc.Position) - p1x;
            DocManager.Inst.ExecuteCmd(new PhonemeAttackTimeCommand(partId, leadingNoteId, index, phoneme, (float)attackTimeDelta));
            if (workGraph.TryGetLivePhonemes(partId, out live) && live != null &&
                live.TryGetPhoneme(phonemeNoteId, index, out var updated, out _, out _)) {
                valueTip.UpdateValueTip($"{ThemeManager.GetString("pianoroll.tooltip.attack")}: {updated.AttackTimeDelta ?? 0:+0.0;-0.0;0}ms");
            }
        }
    }

    class PhonemeChangeReleaseTimeState : NoteEditState {
        public readonly Guid partId;
        public readonly Guid leadingNoteId;
        public readonly Guid phonemeNoteId;
        public readonly int index;
        public PhonemeChangeReleaseTimeState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            Guid partId,
            Guid leadingNoteId,
            Guid phonemeNoteId,
            int index) : base(control, vm, valueTip) {
            this.partId = partId;
            this.leadingNoteId = leadingNoteId;
            this.phonemeNoteId = phonemeNoteId;
            this.index = index;
        }
        public override void Update(IPointer pointer, Point point) {
            var notesVm = vm.NotesViewModel;
            var doc = DocManager.Inst.ProjectDoc;
            var workGraph = Core.Execution.AppSession.Current.WorkGraph;
            if (!doc.TryGetVoicePart(partId, out var partDoc) ||
                !workGraph.TryGetLivePhonemes(partId, out var live) || live == null ||
                !live.TryGetPhoneme(phonemeNoteId, index, out var phoneme, out _, out _) ||
                phoneme.Envelope.IsDefault || phoneme.Envelope.Length < 5) {
                return;
            }
            double p3x = phoneme.PositionMs + Math.Max(phoneme.Envelope[2].X, phoneme.Envelope[4].X - phoneme.FadeOut);
            double releaseTimeDelta = p3x - doc.TimeAxis.TickPosToMsPos(notesVm.PointToTick(point) + partDoc.Position);
            DocManager.Inst.ExecuteCmd(new PhonemeReleaseTimeCommand(partId, leadingNoteId, index, phoneme, (float)releaseTimeDelta));
            if (workGraph.TryGetLivePhonemes(partId, out live) && live != null &&
                live.TryGetPhoneme(phonemeNoteId, index, out var updated, out _, out _)) {
                valueTip.UpdateValueTip($"{ThemeManager.GetString("pianoroll.tooltip.release")}: {updated.ReleaseTimeDelta ?? 0:+0.0;-0.0;0}ms");
            }
        }
    }

    class PhonemeChangeOverlapState : NoteEditState {
        public readonly Guid partId;
        public readonly Guid leadingNoteId;
        public readonly Guid phonemeNoteId;
        public readonly int index;
        protected override string? commandNameKey => "command.phoneme.edit";

        public PhonemeChangeOverlapState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            Guid partId,
            Guid leadingNoteId,
            Guid phonemeNoteId,
            int index) : base(control, vm, valueTip) {
            this.partId = partId;
            this.leadingNoteId = leadingNoteId;
            this.phonemeNoteId = phonemeNoteId;
            this.index = index;
        }
        public override void Update(IPointer pointer, Point point) {
            var notesVm = vm.NotesViewModel;
            var doc = DocManager.Inst.ProjectDoc;
            var workGraph = Core.Execution.AppSession.Current.WorkGraph;
            if (!workGraph.TryGetLivePhonemes(partId, out var live) || live == null ||
                !live.TryGetPhoneme(phonemeNoteId, index, out var phoneme, out var prevPhoneme, out _)) {
                return;
            }
            double overlap = -phoneme.Preutter + phoneme.AutoOverlap;
            double overlapDelta = doc.TimeAxis.TickPosToMsPos(notesVm.PointToTick(point) - phoneme.Position) - overlap;
            DocManager.Inst.ExecuteCmd(new PhonemeOverlapCommand(partId, leadingNoteId, index, phoneme, prevPhoneme, (float)overlapDelta));
            if (workGraph.TryGetLivePhonemes(partId, out live) && live != null &&
                live.TryGetPhoneme(phonemeNoteId, index, out var updated, out _, out _)) {
                valueTip.UpdateValueTip($"{ThemeManager.GetString("pianoroll.tooltip.overlap")}: {updated.Overlap:0.0}ms ({updated.OverlapDelta ?? 0:+0.0;-0.0;0}ms)");
            }
        }
    }

    class PhonemeResetState : NoteEditState {
        public override MouseButton MouseButton => MouseButton.Right;
        protected override bool ShowValueTip => false;
        protected override string? commandNameKey => "command.phoneme.reset";

        public PhonemeResetState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip) : base(control, vm, valueTip) { }
        public override void Update(IPointer pointer, Point point) {
            var notesVm = vm.NotesViewModel;
            var doc = DocManager.Inst.ProjectDoc;
            if (notesVm.PartId is not Guid partId || !doc.TryGetVoicePart(partId, out var partDoc)) {
                return;
            }
            var workGraph = Core.Execution.AppSession.Current.WorkGraph;
            var layout = workGraph.GetOrBuildNoteLayout(doc, partId);
            Guid ResolveLeadingId(Guid noteId) => layout?.ResolveLeadingNote(partDoc, noteId)?.Id ?? noteId;
            var hitInfo = notesVm.HitTest.HitTestPhoneme(point);
            if (hitInfo.hit && hitInfo.PhonemeDoc != null) {
                var phoneme = hitInfo.PhonemeDoc;
                var leadingNoteId = ResolveLeadingId(phoneme.NoteId);
                int index = phoneme.PhonemeIndex;
                workGraph.TryGetLivePhonemes(partId, out var live);
                Core.WorkGraph.PhonemeDoc? prevPhoneme = null;
                Core.WorkGraph.PhonemeDoc? nextPhoneme = null;
                live?.TryGetPhoneme(phoneme.NoteId, phoneme.PhonemeIndex, out _, out prevPhoneme, out nextPhoneme);
                if (hitInfo.hitPosition) {
                    DocManager.Inst.ExecuteCmd(new PhonemeOffsetCommand(partId, leadingNoteId, index, 0));
                } else if (hitInfo.hitPreutter) {
                    DocManager.Inst.ExecuteCmd(new PhonemePreutterCommand(partId, leadingNoteId, index, phoneme, prevPhoneme, 0));
                } else if (hitInfo.hitOverlap) {
                    if (nextPhoneme == null) {
                        return;
                    }
                    var nextLeadingId = ResolveLeadingId(nextPhoneme.NoteId);
                    DocManager.Inst.ExecuteCmd(new PhonemeOverlapCommand(partId, nextLeadingId, nextPhoneme.PhonemeIndex, nextPhoneme, phoneme, 0));
                } else if (hitInfo.hitAttackTime) {
                    DocManager.Inst.ExecuteCmd(new PhonemeAttackTimeCommand(partId, leadingNoteId, index, phoneme, 0));
                } else if (hitInfo.hitReleaseTime) {
                    DocManager.Inst.ExecuteCmd(new PhonemeReleaseTimeCommand(partId, leadingNoteId, index, phoneme, 0));
                }
                return;
            }
            var aliasHitInfo = notesVm.HitTest.HitTestAlias(point);
            if (aliasHitInfo.hit && aliasHitInfo.PhonemeDoc != null) {
                var phoneme = aliasHitInfo.PhonemeDoc;
                if (phoneme.RawPhoneme != phoneme.Phoneme) {
                    var leadingNoteId = ResolveLeadingId(phoneme.NoteId);
                    DocManager.Inst.ExecuteCmd(
                        new ChangePhonemeAliasCommand(partId, leadingNoteId, phoneme.PhonemeIndex, null));
                }
            }
        }
    }

    /// <summary>Where the pitch tools draw: PITD, or the pitch override (PITO) when the track's graph prefers it.</summary>
    static class PitchTarget {
        public static bool DrawsOverride(NotesViewModel notesVm) {
            var doc = DocManager.Inst.ProjectDoc;
            return notesVm.PartId is Guid partId
                && doc.TryGetVoicePart(partId, out var partDoc)
                && doc.GetTrackByNo(partDoc.TrackNo) is { } trackDoc
                && Core.ExpressionGraph.ExpressionGraphProgram.PrefersPitchOverride(doc, trackDoc);
        }
    }

    class DrawPitchState : NoteEditState {
        public override bool UsesIntermediatePoints => true;
        protected override bool ShowValueTip => false;
        protected override string? commandNameKey => "command.pitch.draw";
        private readonly bool overwrite;
        private readonly bool drawsOverride;
        double? lastPitch;
        Point lastPoint;

        public DrawPitchState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            bool overwrite = false) : base(control, vm, valueTip) {
            this.overwrite = overwrite;
            drawsOverride = PitchTarget.DrawsOverride(vm.NotesViewModel);
        }
        public override void Begin(IPointer pointer, Point point) {
            base.Begin(pointer, point);
            lastPoint = point;
        }
        public override void Update(IPointer pointer, Point point) {
            if (drawsOverride) {
                // The pitch itself, in cents, wherever it's drawn.
                if (vm.NotesViewModel.CurrentPartDoc is { } openPart) {
                    DocManager.Inst.ExecuteCmd(new SetMaskedCurveCommand(
                        openPart,
                        Core.Format.Ustx.PITO,
                        vm.NotesViewModel.PointToTick(lastPoint),
                        (float)(vm.NotesViewModel.PointToToneDouble(lastPoint) * 100),
                        vm.NotesViewModel.PointToTick(point),
                        (float)(vm.NotesViewModel.PointToToneDouble(point) * 100), withinPart: true));
                }
                lastPoint = point;
                return;
            }
            int tick = vm.NotesViewModel.PointToTick(point);
            var samplePoint = vm.NotesViewModel.TickToneToPoint(
                (int)Math.Round(tick / 5.0) * 5,
                vm.NotesViewModel.PointToToneDouble(point));
            double? pitch = overwrite
                ? vm.NotesViewModel.HitTest.SampleOverwritePitch(samplePoint)
                : vm.NotesViewModel.HitTest.SamplePitch(samplePoint);
            if (pitch == null || vm.NotesViewModel.PartId is not Guid partId) {
                lastPitch = null;
                return;
            }
            double tone = vm.NotesViewModel.PointToToneDouble(point);
            DocManager.Inst.ExecuteCmd(new SetCurveCommand(
                partId,
                Core.Format.Ustx.PITD,
                vm.NotesViewModel.PointToTick(point),
                (int)Math.Round(tone * 100 - pitch.Value),
                vm.NotesViewModel.PointToTick(lastPitch == null ? point : lastPoint),
                (int)Math.Round(tone * 100 - (lastPitch ?? pitch.Value)), withinPart: true));
            lastPitch = pitch;
            lastPoint = point;
        }
    }

    class PitchCurveState : NoteEditState {
        protected override bool ShowValueTip => true;
        protected override string? commandNameKey => "command.pitch.draw";
        protected const int step = 5;
        public enum CurveMode { Line, Sine, SCurve }

        enum Phase { Drawing, Adjusting }

        private readonly CurveMode mode;
        private readonly bool overwrite;
        private readonly bool drawsOverride;
        private readonly Polyline previewLine;

        private Phase phase = Phase.Drawing;
        private bool curveApplied = false;
        private Point firstPoint;
        private Point endPoint;
        private Point prevPoint;

        // Curve parameters
        private double spacingTicks;
        private double amplitudeCents;
        private double scurveStrength;

        public CurveMode Mode => mode;
        public bool IsInAdjustingPhase => phase == Phase.Adjusting;

        public PitchCurveState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            Polyline previewLine,
            CurveMode mode,
            bool overwrite) : base(control, vm, valueTip) {
            this.mode = mode;
            this.overwrite = overwrite;
            drawsOverride = PitchTarget.DrawsOverride(vm.NotesViewModel);
            this.previewLine = previewLine;
        }

        public override void Begin(IPointer pointer, Point point) {
            pointer.Capture(control);
            firstPoint = point;
            endPoint = point;
            prevPoint = point;
            phase = Phase.Drawing;
            InitDefaultParams();
            DocManager.Inst.StartUndoGroup(commandNameKey);
            valueTip.ShowValueTip();
            ShowPreview();
        }

        public override void Update(IPointer pointer, Point point) {
            var notesVm = vm.NotesViewModel;
            if (notesVm.PartId == null) {
                prevPoint = point;
                return;
            }

            if (phase == Phase.Drawing) {
                UpdateDrawingParams(point);
                if (mode == CurveMode.Line) {
                    endPoint = point;
                }
                UpdatePreview(firstPoint, point);
            } else { // Phase.Adjusting
                UpdateAdjustingParams(point);
                UpdatePreview(firstPoint, endPoint);
            }
            prevPoint = point;
        }

        public override void End(IPointer pointer, Point point) {
            if (!curveApplied) {
                if (IsSignificantDrag(firstPoint, endPoint)) {
                    ApplyCurve();
                }
                curveApplied = true;
            }
            HidePreview();
            pointer.Capture(null);
            DocManager.Inst.EndUndoGroup();
            valueTip.HideValueTip();
        }

        /// <summary>
        /// Called by PianoRoll on first mouse-up for S-curve/Sine to enter adjusting phase.
        /// Returns false if the drag was not significant (click without drag), signaling cancellation.
        /// </summary>
        public bool TransitionToAdjusting(Point point) {
            if (!IsSignificantDrag(firstPoint, point)) {
                // Click without drag — cancel the edit
                Cancel(null);
                return false;
            }
            endPoint = point;
            phase = Phase.Adjusting;
            UpdatePreview(firstPoint, endPoint);
            return true;
        }

        private bool IsSignificantDrag(Point a, Point b) {
            double dx = a.X - b.X;
            double dy = a.Y - b.Y;
            return dx * dx + dy * dy > 25; // minimum 5px drag
        }

        /// <summary>Called by PianoRoll to apply the curve edit.</summary>
        public void Apply() {
            ApplyCurve();
            curveApplied = true;
        }

        /// <summary>Called by PianoRoll to apply the curve as it is and end the edit, as when another tool is picked.</summary>
        public void Finish() {
            Apply();
            Cancel(null);
        }

        /// <summary>Called by PianoRoll to hide the preview after finalization.</summary>
        public void HidePreview() {
            previewLine.IsVisible = false;
            previewLine.Points.Clear();
        }

        /// <summary>Called by PianoRoll to cancel the edit (e.g. right-click during adjusting).</summary>
        public void Cancel(IPointer? pointer) {
            HidePreview();
            pointer?.Capture(null);
            DocManager.Inst.EndUndoGroup();
            valueTip.HideValueTip();
        }

        private void ShowPreview() {
            previewLine.IsVisible = true;
        }

        private void InitDefaultParams() {
            spacingTicks = 120;
            amplitudeCents = 100; // 1 tone
            scurveStrength = 2.0;
        }

        private void UpdateDrawingParams(Point point) {
            var notesVm = vm.NotesViewModel;
            switch (mode) {
                case CurveMode.Sine:
                    valueTip.UpdateValueTip($"\u03BB:{spacingTicks:0} ticks, amp:{amplitudeCents / 100:0.00}tone");
                    break;
                case CurveMode.SCurve:
                    valueTip.UpdateValueTip($"S:{scurveStrength:0.00}");
                    break;
                case CurveMode.Line:
                default:
                    valueTip.UpdateValueTip("line");
                    break;
            }
        }

        private void UpdateAdjustingParams(Point point) {
            var notesVm = vm.NotesViewModel;
            double dx = point.X - prevPoint.X;
            double dy = point.Y - prevPoint.Y;
            switch (mode) {
                case CurveMode.Sine: {
                        int startTick = notesVm.PointToTick(firstPoint);
                        int endTick = notesVm.PointToTick(endPoint);
                        if (startTick > endTick) (startTick, endTick) = (endTick, startTick);
                        int maxSpacing = Math.Max(step, endTick - startTick);
                        // Horizontal: adjust wavelength, Vertical: adjust amplitude
                        spacingTicks = Math.Clamp(spacingTicks + dx, step, maxSpacing);
                        amplitudeCents = Math.Clamp(amplitudeCents - dy * 2, 0, 1200);
                        valueTip.UpdateValueTip($"\u03BB:{spacingTicks:0} ticks, amp:{amplitudeCents / 100:0.00}tone");
                        break;
                    }
                case CurveMode.SCurve: {
                        // Both directions adjust S-curve strength
                        scurveStrength = Math.Clamp(scurveStrength - dy * 0.05, 1.0, 8.0);
                        valueTip.UpdateValueTip($"S:{scurveStrength:0.00}");
                        break;
                    }
            }
        }

        private void UpdatePreview(Point start, Point end) {
            var notesVm = vm.NotesViewModel;
            if (notesVm.PartId == null) return;

            var pts = new Points();
            foreach (var (tick, tone) in ComputeSamples(start, end, 1)) {
                pts.Add(notesVm.TickToneToPoint(tick, tone - 0.5));
            }
            previewLine.Points = pts;
        }

        private void ApplyCurve() {
            var notesVm = vm.NotesViewModel;
            if (notesVm.CurrentPartDoc is not { } openPart) return;

            int startTick = notesVm.PointToTick(firstPoint);
            int endTick = notesVm.PointToTick(endPoint);

            if (startTick == endTick) {
                ApplySinglePoint(notesVm, endPoint, endPoint);
                return;
            }
            if (startTick > endTick) {
                (startTick, endTick) = (endTick, startTick);
                (firstPoint, endPoint) = (endPoint, firstPoint);
            }
            if (mode == CurveMode.Sine) {
                spacingTicks = Math.Min(Math.Max(step, spacingTicks), Math.Max(step, endTick - startTick));
            }
            if (drawsOverride) {
                // The pitch itself, in cents: no base pitch to subtract, no anchors to keep far points away.
                var values = ComputeSamples(firstPoint, endPoint, step)
                    .Select(s => (s.tick, (float)(s.tone * 100)))
                    .ToList();
                if (values.Count > 0) {
                    DocManager.Inst.ExecuteCmd(new SetMaskedCurveValuesCommand(openPart, Core.Format.Ustx.PITO, values, withinPart: true));
                }
                return;
            }

            var curveSamples = new List<(int x, int y)>();
            foreach (var (tick, tone) in ComputeSamples(firstPoint, endPoint, step)) {
                var sp = notesVm.TickToneToPoint(tick, tone);
                double? basePitch = overwrite
                    ? notesVm.HitTest.SampleOverwritePitch(sp)
                    : notesVm.HitTest.SamplePitch(sp);
                if (basePitch == null) continue;
                curveSamples.Add((tick, (int)Math.Round(tone * 100 - basePitch.Value)));
            }
            if (curveSamples.Count == 0) return;

            // Compute boundary anchor points to avoid interpolation from far-away points
            var (startAnchor, endAnchor) = ComputeBoundaryAnchors(notesVm, startTick, endTick, curveSamples);

            if (notesVm.PartId is not Guid partId ||
                !DocManager.Inst.ProjectDoc.TryGetVoicePart(partId, out var partDoc)) {
                return;
            }
            bool ContainsTick(int t) => 0 <= t && t <= partDoc.Duration;
            if (overwrite) {
                var curve = partDoc.FindCurve(Core.Format.Ustx.PITD);
                var oldXs = curve != null ? curve.Xs.ToArray() : Array.Empty<int>();
                var oldYs = curve != null ? curve.Ys.ToArray() : Array.Empty<int>();
                var newXs = new List<int>();
                var newYs = new List<int>();
                for (int i = 0; i < oldXs.Length; i++) {
                    if (oldXs[i] < startTick) { newXs.Add(oldXs[i]); newYs.Add(oldYs[i]); }
                }
                // Insert start boundary anchor if there's a gap
                if (startAnchor.HasValue && ContainsTick(startAnchor.Value.Item1)) {
                    var (ax, ay) = startAnchor.Value;
                    if (newXs.Count == 0 || newXs[newXs.Count - 1] < ax) {
                        newXs.Add(ax); newYs.Add(ay);
                    }
                }
                // The piano roll shows the track around the part, where the curve has no effect.
                foreach (var (x, y) in curveSamples.Where(sample => ContainsTick(sample.Item1))) { newXs.Add(x); newYs.Add(y); }
                // Insert end boundary anchor if there's a gap
                if (endAnchor.HasValue && ContainsTick(endAnchor.Value.Item1)) {
                    var (ax, ay) = endAnchor.Value;
                    newXs.Add(ax); newYs.Add(ay);
                }
                for (int i = 0; i < oldXs.Length; i++) {
                    if (oldXs[i] > endTick) { newXs.Add(oldXs[i]); newYs.Add(oldYs[i]); }
                }
                DocManager.Inst.ExecuteCmd(new MergedSetCurveCommand(partId, Core.Format.Ustx.PITD, newXs.ToArray(), newYs.ToArray()));
            } else {
                // Insert start boundary anchor if there's a gap
                if (startAnchor.HasValue) {
                    var (ax, ay) = startAnchor.Value;
                    DocManager.Inst.ExecuteCmd(new SetCurveCommand(partId, Core.Format.Ustx.PITD, ax, ay, ax, ay, withinPart: true));
                }
                foreach (var (x, y) in curveSamples)
                    DocManager.Inst.ExecuteCmd(new SetCurveCommand(partId, Core.Format.Ustx.PITD, x, y, x, y, withinPart: true));
                // Insert end boundary anchor if there's a gap
                if (endAnchor.HasValue) {
                    var (ax, ay) = endAnchor.Value;
                    DocManager.Inst.ExecuteCmd(new SetCurveCommand(partId, Core.Format.Ustx.PITD, ax, ay, ax, ay, withinPart: true));
                }
            }
        }

        /// <summary>
        /// Computes anchor points at the curve boundaries to prevent interpolation
        /// from far-away existing points. Returns (tick, deviation) or null if no anchor needed.
        /// </summary>
        private ((int x, int y)? startAnchor, (int x, int y)? endAnchor) ComputeBoundaryAnchors(
                NotesViewModel notesVm, int startTick, int endTick, List<(int x, int y)> samples) {
            CurveDoc? curve = notesVm.PartId is Guid pid &&
                DocManager.Inst.ProjectDoc.TryGetVoicePart(pid, out var partDoc)
                ? partDoc.FindCurve(Core.Format.Ustx.PITD)
                : null;
            int[] oldXs = curve != null ? curve.Xs.ToArray() : Array.Empty<int>();
            int[] oldYs = curve != null ? curve.Ys.ToArray() : Array.Empty<int>();

            (int x, int y)? startAnchor = null;
            (int x, int y)? endAnchor = null;

            int firstSampleTick = samples[0].x;
            int lastSampleTick = samples[samples.Count - 1].x;

            // Find nearest existing point before the curve start
            int nearestBeforeStart = -1;
            for (int i = 0; i < oldXs.Length; i++) {
                if (oldXs[i] < firstSampleTick) nearestBeforeStart = i;
                else break;
            }

            // Find nearest existing point after the curve end
            int nearestAfterEnd = -1;
            for (int i = oldXs.Length - 1; i >= 0; i--) {
                if (oldXs[i] > lastSampleTick) nearestAfterEnd = i;
                else break;
            }

            // Compute anchor at start boundary: one step before first sample
            int anchorStartTick = firstSampleTick - step;
            if (nearestBeforeStart >= 0) {
                // There's an existing point before - use its value at the anchor position
                if (oldXs[nearestBeforeStart] <= anchorStartTick) {
                    // Existing point is at or before anchor - use its deviation value
                    startAnchor = (anchorStartTick, oldYs[nearestBeforeStart]);
                }
                // If existing point is between anchor and first sample, no anchor needed
                // (the existing point will serve as the bridge)
            } else {
                // No existing point before - anchor at zero deviation
                startAnchor = (anchorStartTick, 0);
            }

            // Compute anchor at end boundary: one step after last sample
            int anchorEndTick = lastSampleTick + step;
            if (nearestAfterEnd >= 0) {
                // There's an existing point after - use its value at the anchor position
                if (oldXs[nearestAfterEnd] >= anchorEndTick) {
                    // Existing point is at or after anchor - use its deviation value
                    endAnchor = (anchorEndTick, oldYs[nearestAfterEnd]);
                }
                // If existing point is between last sample and anchor, no anchor needed
            } else {
                // No existing point after - anchor at zero deviation
                endAnchor = (anchorEndTick, 0);
            }

            return (startAnchor, endAnchor);
        }

        private void ApplySinglePoint(NotesViewModel notesVm, Point point, Point lastPoint) {
            var part = notesVm.CurrentPartDoc;
            if (part == null) return;
            if (drawsOverride) {
                float cents = (float)(notesVm.PointToToneDouble(point) * 100);
                DocManager.Inst.ExecuteCmd(new SetMaskedCurveCommand(
                    part, Core.Format.Ustx.PITO, notesVm.PointToTick(lastPoint), cents, notesVm.PointToTick(point), cents, withinPart: true));
                return;
            }
            int tick = notesVm.PointToTick(point);
            var sp = notesVm.TickToneToPoint((int)Math.Round(tick / (double)step) * step, notesVm.PointToToneDouble(point));
            double? pitch = overwrite
                ? notesVm.HitTest.SampleOverwritePitch(sp)
                : notesVm.HitTest.SamplePitch(sp);
            if (pitch == null) return;
            double tone = notesVm.PointToToneDouble(point);
            int y = (int)Math.Round(tone * 100 - pitch.Value);
            if (overwrite) {
                if (notesVm.PartId is not Guid partId ||
                    !DocManager.Inst.ProjectDoc.TryGetVoicePart(partId, out var partDoc)) return;
                // The piano roll shows the track around the part, where the curve has no effect.
                if (tick < 0 || tick > partDoc.Duration) return;
                var curve = partDoc.FindCurve(Core.Format.Ustx.PITD);
                var oldXs = curve != null ? curve.Xs.ToArray() : Array.Empty<int>();
                var oldYs = curve != null ? curve.Ys.ToArray() : Array.Empty<int>();
                var newXs = new List<int>();
                var newYs = new List<int>();
                for (int i = 0; i < oldXs.Length; i++) {
                    if (oldXs[i] != tick) { newXs.Add(oldXs[i]); newYs.Add(oldYs[i]); }
                }
                newXs.Add(tick);
                newYs.Add(y);
                DocManager.Inst.ExecuteCmd(new MergedSetCurveCommand(
                    partId, Core.Format.Ustx.PITD,
                    newXs.ToArray(), newYs.ToArray()));
            } else {
                if (notesVm.PartId is not Guid partId) return;
                DocManager.Inst.ExecuteCmd(new SetCurveCommand(
                    partId, Core.Format.Ustx.PITD,
                    notesVm.PointToTick(point), y,
                    notesVm.PointToTick(lastPoint), y, withinPart: true));
            }
        }

        /// <summary>
        /// Computes samples along the curve from start to end point, snapping to step boundaries.
        /// Returns (tick, tone) pairs. Handles tick swapping internally.
        /// </summary>
        private IEnumerable<(int tick, double tone)> ComputeSamples(Point start, Point end, int sampleStep) {
            var notesVm = vm.NotesViewModel;
            int startTick = notesVm.PointToTick(start);
            int endTick = notesVm.PointToTick(end);
            double startTone = notesVm.PointToToneDouble(start);
            double endTone = notesVm.PointToToneDouble(end);

            if (startTick == endTick) {
                yield return (startTick, notesVm.PointToToneDouble(end));
                yield break;
            }
            if (startTick > endTick) {
                (startTick, endTick) = (endTick, startTick);
                (startTone, endTone) = (endTone, startTone);
            }

            int firstSample = (int)Math.Round(startTick / (double)step) * step;
            int lastSample = (int)Math.Round(endTick / (double)step) * step;
            if (firstSample < startTick) firstSample += step;
            if (lastSample > endTick) lastSample -= step;

            double total = endTick - startTick;
            int effectiveSpacing = mode == CurveMode.Sine
                ? Math.Min(Math.Max(step, (int)spacingTicks), Math.Max(step, (int)total))
                : 0;

            for (int x = firstSample; x <= lastSample; x += sampleStep) {
                double t = (x - startTick) / total;
                double tone = ComputeTone(startTone, endTone, t, x, (int)total, startTick, effectiveSpacing);
                yield return (x, tone);
            }
        }

        private double ComputeTone(double startTone, double endTone, double t, int tick, int totalTicks, int sineStartTick = 0, int? spacingOverride = null) {
            switch (mode) {
                case CurveMode.Sine:
                    double center = startTone + (endTone - startTone) * t;
                    double sp = spacingOverride ?? spacingTicks;
                    double fadeTicks = Math.Max(step, Math.Min(totalTicks * 0.1, sp));
                    double fadeIn = Math.Clamp((tick - sineStartTick) / fadeTicks, 0, 1);
                    double fadeOut = Math.Clamp((sineStartTick + totalTicks - tick) / fadeTicks, 0, 1);
                    double envelope = Math.Min(fadeIn, fadeOut);
                    double phase = 2 * Math.PI * (tick - sineStartTick) / sp;
                    return center + Math.Sin(phase) * amplitudeCents / 100.0 * envelope;
                case CurveMode.SCurve:
                    double a = Math.Pow(t, scurveStrength);
                    double b = Math.Pow(1 - t, scurveStrength);
                    return startTone + (endTone - startTone) * (a / (a + b));
                default:
                    return startTone + (endTone - startTone) * t;
            }
        }
    }
    class SmoothenPitchState : NoteEditState {
        protected override bool ShowValueTip => false;
        protected override string? commandNameKey => "command.pitch.edit";
        private readonly bool overwrite;
        private readonly bool drawsOverride;
        int brushRadius = 10;
        int kernelRadius = 3;
        double kernelWeight = 1.0 / (2 * 3 + 1);

        public SmoothenPitchState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip,
            bool overwrite = false) : base(control, vm, valueTip) {
            this.overwrite = overwrite;
            drawsOverride = PitchTarget.DrawsOverride(vm.NotesViewModel);
        }
        public override void Begin(IPointer pointer, Point point) {
            base.Begin(pointer, point);
        }
        /// <summary>Averages the pitch override's values under the brush with their neighbours that have values.</summary>
        private void SmoothenOverride(Point point) {
            var part = vm.NotesViewModel.CurrentPartDoc;
            var curve = part?.FindMaskedCurve(Core.Format.Ustx.PITO);
            if (part == null || curve == null) return;
            int center = (int)Math.Round(vm.NotesViewModel.PointToTick(point) / 5.0) * 5;
            var values = new List<(int x, float y)>();
            for (int tick = center - brushRadius * 5; tick <= center + brushRadius * 5; tick += 5) {
                if (!curve.TrySample(tick, out _)) continue;
                double total = 0;
                int count = 0;
                for (int i = -kernelRadius; i <= kernelRadius; i++) {
                    if (curve.TrySample(tick + i * 5, out float y)) {
                        total += y;
                        count++;
                    }
                }
                values.Add((tick, (float)(total / count)));
            }
            if (values.Count > 0) {
                DocManager.Inst.ExecuteCmd(new SetMaskedCurveValuesCommand(part, Core.Format.Ustx.PITO, values, withinPart: true));
            }
        }
        private double GetPitch(int tick, CurveDoc? curve = null) {
            var point = vm.NotesViewModel.TickToneToPoint(tick, 0);
            var pitch = overwrite
                ? vm.NotesViewModel.HitTest.SampleOverwritePitch(point)
                : vm.NotesViewModel.HitTest.SamplePitch(point);
            if (pitch == null) return 0;
            if (curve == null) return pitch.Value;
            return pitch.Value + curve.Sample(tick, 0);
        }
        public override void Update(IPointer pointer, Point point) {
            if (vm.NotesViewModel.PartId is not Guid partId ||
                !DocManager.Inst.ProjectDoc.TryGetVoicePart(partId, out var partDoc)) return;
            if (drawsOverride) {
                SmoothenOverride(point);
                return;
            }
            var curve = partDoc.FindCurve(Core.Format.Ustx.PITD);
            if (curve == null) return;
            double total = 0;
            List<(int tick, int pitch)> newPoints = new List<(int tick, int pitch)>();
            int baseTick = ((int)Math.Round(vm.NotesViewModel.PointToTick(point) / 5.0) - brushRadius) * 5;
            for (int i = -kernelRadius; i <= kernelRadius; i++) total += GetPitch(baseTick + i * 5, curve);
            newPoints.Add((baseTick, (int)Math.Round(total * kernelWeight - GetPitch(baseTick))));
            total -= GetPitch(baseTick - kernelRadius * 5, curve);
            for (int i = -brushRadius + 1; i <= brushRadius; i++) {
                baseTick += 5;
                total += GetPitch(baseTick + kernelRadius * 5, curve);
                newPoints.Add((baseTick, (int)Math.Round(total * kernelWeight - GetPitch(baseTick))));
                total -= GetPitch(baseTick - kernelRadius * 5, curve);
            }
            foreach (var (tick, pitch) in newPoints)
                DocManager.Inst.ExecuteCmd(new SetCurveCommand(
                    partId,
                    Core.Format.Ustx.PITD,
                    tick, pitch,
                    tick, pitch, withinPart: true));
        }
    }

    class ResetPitchState : NoteEditState {
        public override bool UsesIntermediatePoints => true;
        public override MouseButton MouseButton => MouseButton.Right;
        protected override bool ShowValueTip => false;
        protected override string? commandNameKey => "command.pitch.reset";
        Point lastPoint;

        private readonly bool drawsOverride;

        public ResetPitchState(
            Control control,
            PianoRollViewModel vm,
            IValueTip valueTip) : base(control, vm, valueTip) {
            drawsOverride = PitchTarget.DrawsOverride(vm.NotesViewModel);
        }
        public override void Begin(IPointer pointer, Point point) {
            base.Begin(pointer, point);
            lastPoint = point;
        }
        public override void Update(IPointer pointer, Point point) {
            if (vm.NotesViewModel.PartId is not Guid partId) {
                return;
            }
            if (drawsOverride) {
                // The override has no value where it's erased: the graph's fallback shows through.
                DocManager.Inst.ExecuteCmd(new ClearMaskedCurveCommand(
                    partId,
                    Core.Format.Ustx.PITO,
                    vm.NotesViewModel.PointToTick(lastPoint),
                    vm.NotesViewModel.PointToTick(point)));
                lastPoint = point;
                return;
            }
            DocManager.Inst.ExecuteCmd(new SetCurveCommand(
                partId,
                Core.Format.Ustx.PITD,
                vm.NotesViewModel.PointToTick(point),
                0,
                vm.NotesViewModel.PointToTick(lastPoint),
                0, withinPart: true));
            lastPoint = point;
        }
    }
}
