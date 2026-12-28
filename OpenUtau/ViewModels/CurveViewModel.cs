using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using ReactiveUI;
using ReactiveUI.Primitives;
using ReactiveUI.SourceGenerators;

namespace OpenUtau.ViewModels {
    public class CurveCopyEvent { }
    public class CurveSelectionEvent {
        public readonly CurveSelection selection;
        public CurveSelectionEvent(CurveSelection selection) {
            this.selection = selection;
        }
    }
    public enum CurveTools {
        CurveSelectTool,
        CurvePenTool,
        CurveLineTool,
        CurveEraserTool,
        CurveVerticalStretchTool,
        CurveHorizontalStretchTool,
        CurveVerticalShiftTool,
        CurveHorizontalShiftTool
    }

    public partial class CurveViewModel : ViewModelBase, ICmdSubscriber {
        [Reactive] public partial int CurveToolIndex { get; set; } = 1;

        public CurveTools CurveTool => (CurveTools)CurveToolIndex;
        public bool IsSelected(string abbr) => selection.HasValue(abbr);
        private CurveSelection selection = new CurveSelection();

        public CurveViewModel() {
            DocManager.Inst.AddSubscriber(this);
            MessageBus.Current.Listen<NotesSelectionEvent>()
                .Subscribe(e => {
                    if (e.selectedNoteIds.Count > 0) {
                        ClearSelect();
                    }
                });
        }

        public void Select(ExpressionDescriptorDoc descriptor, int startTick, int endTick, CurveDoc? curve) {
            selection.Clear();
            (int x, int y) startPoint = (startTick, curve?.Sample(startTick, descriptor.DefaultValue) ?? (int)descriptor.CustomDefaultValue);
            (int x, int y) endPoint = (endTick, curve?.Sample(endTick, descriptor.DefaultValue) ?? (int)descriptor.CustomDefaultValue);
            var xs = new List<int>();
            var ys = new List<int>();
            int minTick = Math.Min(startTick, endTick);
            int maxTick = Math.Max(startTick, endTick);

            if (curve != null) {
                for (int i = 0; i < curve.Xs.Length; i++) {
                    var x = curve.Xs[i];
                    if (maxTick <= x) {
                        break;
                    }
                    if (minTick < x) {
                        xs.Add(x);
                        ys.Add(curve.Ys[i]);
                    }
                }
            }
            selection.Add(descriptor.Abbr, startPoint, endPoint, xs, ys);
            MessageBus.Current.SendMessage(new CurveSelectionEvent(selection));
        }

        public void ClearSelect() {
            if (selection.HasValue()) {
                selection.Clear();
                MessageBus.Current.SendMessage(new CurveSelectionEvent(selection));
            }
        }

        public void Copy(Guid partId) {
            if (partId != Guid.Empty && selection.HasValue()) {
                DocManager.Inst.CurvesClipboard = selection.Clone();
                MessageBus.Current.SendMessage(new CurveCopyEvent());
            }
        }

        public void Cut(Guid partId) {
            if (partId != Guid.Empty && selection.HasValue()) {
                DocManager.Inst.CurvesClipboard = selection.Clone();
                MessageBus.Current.SendMessage(new CurveCopyEvent());

                DocManager.Inst.StartUndoGroup("command.exp.reset");
                DocManager.Inst.ExecuteCmd(new PasteCurveCommand(partId, selection.Abbr!,
                    selection.StartPoint.x, selection.StartPoint.y,
                    selection.EndPoint.x, selection.EndPoint.y));
                DocManager.Inst.EndUndoGroup();
            }
        }

        public void Paste(Guid partId, ExpressionDescriptorDoc descriptor) {
            var paste = DocManager.Inst.CurvesClipboard;
            if (paste == null || !paste.HasValue(descriptor.Abbr) ||
                !DocManager.Inst.ProjectDoc.TryGetVoicePart(partId, out var partDoc)) {
                return;
            }
            ClearSelect();

            var playPosi = Math.Max(0, DocManager.Inst.playPosTick - partDoc.Position);
            paste.GetSelectedRange(descriptor.Abbr, out var xs, out var ys);
            int diffTick = playPosi - paste.StartPoint.x;
            xs = xs.Select(x => x + diffTick).ToList();

            DocManager.Inst.StartUndoGroup("command.exp.paste");
            DocManager.Inst.ExecuteCmd(new PasteCurveCommand(partId, paste.Abbr!, xs, ys));
            DocManager.Inst.EndUndoGroup();
        }

        public bool TryGetSelection(string abbr, out CurveSelection selection) {
            if (this.selection.HasValue(abbr)) {
                selection = this.selection.Clone();
                return true;
            }

            selection = new CurveSelection();
            return false;
        }

        public void OnNext(UCommand cmd, bool isUndo) {
            if (cmd is UNotification notif) {
                if (cmd is LoadPartNotification || cmd is LoadProjectNotification || cmd is SelectExpressionNotification) {
                    ClearSelect();
                }
            }
        }
    }
}
