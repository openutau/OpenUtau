using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Doc;

namespace OpenUtau.App.Views {
    class PartEditState {
        public virtual MouseButton MouseButton => MouseButton.Left;
        public readonly Control control;
        public readonly MainWindowViewModel vm;
        public Point startPoint;
        protected virtual string? commandNameKey => null;

        public PartEditState(Control control, MainWindowViewModel vm) {
            this.control = control;
            this.vm = vm;
        }
        public virtual void Begin(IPointer pointer, Point point) {
            pointer.Capture(control);
            startPoint = point;
            DocManager.Inst.StartUndoGroup(commandNameKey);
        }
        public virtual void End(IPointer pointer, Point point) {
            pointer.Capture(null);
            DocManager.Inst.EndUndoGroup();
        }
        public virtual void Update(IPointer pointer, Point point) { }
        public static void Swap<T>(ref T a, ref T b) {
            T temp = a;
            a = b;
            b = temp;
        }
    }

    class PartSelectionEditState : PartEditState {
        private int startTick;
        private int startTrack;
        public readonly Rectangle selectionBox;

        public PartSelectionEditState(Control control, MainWindowViewModel vm, Rectangle selectionBox) : base(control, vm) {
            this.selectionBox = selectionBox;
        }
        public override void Begin(IPointer pointer, Point point) {
            pointer.Capture(control);
            startPoint = point;
            selectionBox.IsVisible = true;
            var tracksVm = vm.TracksViewModel;
            startTick = tracksVm.PointToTick(point);
            startTrack = tracksVm.PointToTrackNo(point);
        }
        public override void End(IPointer pointer, Point point) {
            pointer.Capture(null);
            selectionBox.IsVisible = false;
            var tracksVm = vm.TracksViewModel;
            tracksVm.CommitTempSelectParts();
        }
        public override void Update(IPointer pointer, Point point) {
            var tracksVm = vm.TracksViewModel;
            int tick = tracksVm.PointToTick(point);
            int track = tracksVm.PointToTrackNo(point);

            int minTick = Math.Min(tick, startTick);
            int maxTick = Math.Max(tick, startTick);
            tracksVm.TickToLineTick(minTick, out int x0, out int _);
            tracksVm.TickToLineTick(maxTick, out int _, out int x1);

            int y0 = Math.Min(track, startTrack);
            int y1 = Math.Max(track, startTrack) + 1;

            var leftTop = tracksVm.TickTrackToPoint(x0, y0);
            var Size = tracksVm.TickTrackToSize(x1 - x0, y1 - y0);
            Canvas.SetLeft(selectionBox, leftTop.X);
            Canvas.SetTop(selectionBox, leftTop.Y);
            selectionBox.Width = Size.Width + 1;
            selectionBox.Height = Size.Height;
            tracksVm.TempSelectParts(x0, x1, y0, y1);
        }
    }

    class PartMoveEditState : PartEditState {
        public readonly Guid partId;
        public readonly bool isVoice;
        private double xOffset;
        protected override string? commandNameKey => "command.part.move";

        public PartMoveEditState(Control control, MainWindowViewModel vm, Guid partId) : base(control, vm) {
            this.partId = partId;
            isVoice = DocManager.Inst.ProjectDoc.TryGetPart(partId, out var partDoc) && partDoc is VoicePartDoc;
            var tracksVm = vm.TracksViewModel;
            if (!tracksVm.SelectedPartIds.Contains(partId)) {
                tracksVm.DeselectParts();
                tracksVm.SelectPart(partId);
            }
        }
        public override void Begin(IPointer pointer, Point point) {
            base.Begin(pointer, point);
            var tracksVm = vm.TracksViewModel;
            int position = DocManager.Inst.ProjectDoc.TryGetPart(partId, out var partDoc) ? partDoc.Position : 0;
            xOffset = point.X - tracksVm.TickTrackToPoint(position, 0).X;
        }
        public override void Update(IPointer pointer, Point point) {
            var delta = point - startPoint;
            if (Math.Abs(delta.X) + Math.Abs(delta.Y) < 4) {
                return;
            }
            var doc = DocManager.Inst.ProjectDoc;
            if (!doc.TryGetPart(partId, out var part)) {
                return;
            }
            var tracksVm = vm.TracksViewModel;
            var selectedParts = new List<PartDoc>();
            foreach (var id in tracksVm.SelectedPartIds) {
                if (doc.TryGetPart(id, out var selected)) {
                    selectedParts.Add(selected);
                }
            }

            int trackCount = doc.Tracks.Length;
            int deltaTrack = tracksVm.PointToTrackNo(point) - part.TrackNo;
            int minDeltaTrack;
            int maxDeltaTrack;
            if (selectedParts.Count > 0) {
                minDeltaTrack = -selectedParts.Min(p => p.TrackNo);
                maxDeltaTrack = trackCount - 1 - selectedParts.Max(p => p.TrackNo);
            } else {
                minDeltaTrack = -part.TrackNo;
                maxDeltaTrack = trackCount - 1 - part.TrackNo;
            }
            deltaTrack = Math.Clamp(deltaTrack, minDeltaTrack, maxDeltaTrack);

            int newPos;
            if (!isVoice) {
                newPos = tracksVm.PointToTick(point - new Point(xOffset, 0));
            } else {
                tracksVm.PointToLineTick(point - new Point(xOffset, 0), out int left, out int _);
                newPos = left;
            }
            int deltaTick = newPos - part.Position;
            int minDeltaTick = selectedParts.Count > 0
                ? -selectedParts.Min(p => p.Position)
                : -part.Position;
            deltaTick = Math.Max(deltaTick, minDeltaTick);

            if (deltaTrack == 0 && deltaTick == 0) {
                return;
            }
            if (selectedParts.Count == 0) {
                DocManager.Inst.ExecuteCmd(new MovePartCommand(
                    part.Id, part.Position + deltaTick, part.TrackNo + deltaTrack));
                return;
            }
            foreach (var selected in selectedParts) {
                DocManager.Inst.ExecuteCmd(new MovePartCommand(
                    selected.Id, selected.Position + deltaTick, selected.TrackNo + deltaTrack));
            }
        }
    }

    class PartResizeEditState : PartEditState {
        public readonly Guid partId;
        public readonly bool fromStart;
        private readonly List<Guid> selectedPartIds;
        protected override string? commandNameKey => "command.part.edit";

        public PartResizeEditState(Control control, MainWindowViewModel vm, Guid partId, bool fromStart = false) : base(control, vm) {
            this.partId = partId;
            var doc = DocManager.Inst.ProjectDoc;
            bool isVoice = doc.TryGetPart(partId, out var partDoc) && partDoc is VoicePartDoc;
            var tracksVm = vm.TracksViewModel;
            if (!tracksVm.SelectedPartIds.Contains(partId)) {
                tracksVm.DeselectParts();
            }
            selectedPartIds = new List<Guid>();
            foreach (var id in tracksVm.SelectedPartIds) {
                if (doc.TryGetPart(id, out var p) && (isVoice ? p is VoicePartDoc : p is WavePartDoc)) {
                    selectedPartIds.Add(id);
                }
            }
            if (selectedPartIds.Count == 0) {
                selectedPartIds.Add(partId);
            }
            this.fromStart = fromStart;
        }
        public override void Update(IPointer pointer, Point point) {
            var doc = DocManager.Inst.ProjectDoc;
            if (!doc.TryGetPart(partId, out var part)) {
                return;
            }
            var tracksVm = vm.TracksViewModel;

            if (part is VoicePartDoc) {
                var selectedVoiceParts = new List<VoicePartDoc>();
                foreach (var id in selectedPartIds) {
                    if (doc.TryGetPart(id, out var p) && p is VoicePartDoc vp) {
                        selectedVoiceParts.Add(vp);
                    }
                }
                if (selectedVoiceParts.Count == 0) {
                    return;
                }
                tracksVm.PointToLineTick(point, out int left, out int right);
                int deltaDuration = fromStart
                    ? part.Position - left
                    : right - part.End;
                if (deltaDuration < 0) {
                    int maxDurReduction = selectedVoiceParts.Min(p => fromStart ? p.GetMaxPosiTick(doc) - p.Position : p.Duration - p.GetMinDurTick(doc));
                    deltaDuration = Math.Max(deltaDuration, -maxDurReduction);
                }
                if (deltaDuration == 0) {
                    return;
                }
                foreach (var voicePart in selectedVoiceParts) {
                    DocManager.Inst.ExecuteCmd(new ResizeVoicePartCommand(voicePart.Id, deltaDuration, fromStart));
                }
            } else if (part is WavePartDoc) {
                var selectedWaveParts = new List<WavePartDoc>();
                foreach (var id in selectedPartIds) {
                    if (doc.TryGetPart(id, out var p) && p is WavePartDoc wp) {
                        selectedWaveParts.Add(wp);
                    }
                }
                if (selectedWaveParts.Count == 0) {
                    return;
                }
                int newPos = tracksVm.PointToTick(point);
                int deltaDuration = fromStart
                    ? part.Position - newPos
                    : newPos - part.End;
                if (deltaDuration < 0) {
                    int maxDurReduction = selectedWaveParts.Min(p => fromStart ? p.GetMaxPosiTick(doc) - p.Position : p.Duration - p.GetMinDurTick(doc));
                    deltaDuration = Math.Max(deltaDuration, -maxDurReduction);
                } else if (deltaDuration > 0) {
                    int maxDurExtension = selectedWaveParts.Min(p => fromStart ? Math.Min(p.Skip, p.Position) : p.Trim);
                    deltaDuration = Math.Min(deltaDuration, maxDurExtension);
                }
                if (deltaDuration == 0) {
                    return;
                }
                foreach (var wavePart in selectedWaveParts) {
                    DocManager.Inst.ExecuteCmd(new ResizeWavePartCommand(wavePart.Id, deltaDuration, fromStart));
                }
            }
        }
    }

    class PartFadeInState : PartEditState {
        public readonly Guid partId;
        protected override string? commandNameKey => "command.part.fadein";

        public PartFadeInState(Control control, MainWindowViewModel vm, Guid partId) : base(control, vm) {
            this.partId = partId;
        }
        public override void Update(IPointer pointer, Point point) {
            if (!DocManager.Inst.ProjectDoc.TryGetPart(partId, out var partDoc) || partDoc is not WavePartDoc part) {
                return;
            }
            var tracksVm = vm.TracksViewModel;
            int pointerTick = tracksVm.PointToTick(point);
            int fadeTick = Math.Max(0, pointerTick - part.Position);
            fadeTick = Math.Min(fadeTick, part.Duration - part.FadeOut - 120);
            DocManager.Inst.ExecuteCmd(new PartFadeInCommand(part.Id, fadeTick));
        }
    }

    class PartFadeOutState : PartEditState {
        public readonly Guid partId;
        protected override string? commandNameKey => "command.part.fadeout";

        public PartFadeOutState(Control control, MainWindowViewModel vm, Guid partId) : base(control, vm) {
            this.partId = partId;
        }
        public override void Update(IPointer pointer, Point point) {
            if (!DocManager.Inst.ProjectDoc.TryGetPart(partId, out var partDoc) || partDoc is not WavePartDoc part) {
                return;
            }
            var tracksVm = vm.TracksViewModel;
            int pointerTick = tracksVm.PointToTick(point);
            int fadeTick = Math.Max(0, part.End - pointerTick);
            fadeTick = Math.Min(fadeTick, part.Duration - part.FadeIn - 120);
            DocManager.Inst.ExecuteCmd(new PartFadeOutCommand(part.Id, fadeTick));
        }
    }

    class PartEraseEditState : PartEditState {
        public override MouseButton MouseButton => MouseButton.Right;
        protected override string? commandNameKey => "command.part.delete";

        public PartEraseEditState(Control control, MainWindowViewModel vm) : base(control, vm) { }
        public override void Update(IPointer pointer, Point point) {
            var control = base.control.InputHitTest(point);
            if (control is PartControl partControl && DocManager.Inst.ProjectDoc.TryGetPart(partControl.PartId, out _)) {
                DocManager.Inst.ExecuteCmd(new RemovePartCommand(partControl.PartId));
            }
        }
    }

    /// <summary>
    /// Dragging the handle of the piano roll viewport indicator on the open part
    /// scrolls the piano roll.
    /// </summary>
    class PianoRollViewportDragState : PartEditState {
        private readonly NotesViewModel notesVm;
        private double startTickOffset;

        public PianoRollViewportDragState(Control control, MainWindowViewModel vm, NotesViewModel notesVm) : base(control, vm) {
            this.notesVm = notesVm;
        }
        public override void Begin(IPointer pointer, Point point) {
            pointer.Capture(control);
            startPoint = point;
            startTickOffset = notesVm.TickOffset;
        }
        public override void End(IPointer pointer, Point point) {
            pointer.Capture(null);
        }
        public override void Update(IPointer pointer, Point point) {
            double deltaTicks = (point.X - startPoint.X) / vm.TracksViewModel.TickWidth;
            notesVm.TickOffset = notesVm.ClampTickOffset(startTickOffset + deltaTicks);
        }
    }

    class PartPanningState : PartEditState {
        public override MouseButton MouseButton => MouseButton.Middle;
        public PartPanningState(Control control, MainWindowViewModel vm) : base(control, vm) { }
        public override void Begin(IPointer pointer, Point point) {
            pointer.Capture(control);
            startPoint = point;
        }
        public override void End(IPointer pointer, Point point) {
            pointer.Capture(null);
        }
        public override void Update(IPointer pointer, Point point) {
            var tracksVm = vm.TracksViewModel;
            double deltaX = (point.X - startPoint.X) / tracksVm.TickWidth;
            double deltaY = (point.Y - startPoint.Y) / tracksVm.TrackHeight;
            startPoint = point;
            tracksVm.TickOffset = Math.Max(0, tracksVm.TickOffset - deltaX);
            tracksVm.TrackOffset = Math.Max(0, tracksVm.TrackOffset - deltaY);
        }
    }
}
