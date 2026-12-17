using System;
using Avalonia.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Ai;
using OpenUtau.Core.Doc;

namespace OpenUtau.App.Views {
    /// <summary>
    /// Gives the AI tools the app's real project: the published document for reading, and
    /// <see cref="DocManager.ExecuteDocEdit"/> for writing, wrapped in one undo group per tool
    /// call so a whole AI edit is a single Ctrl+Z, exactly like a hand edit.
    /// </summary>
    public class AiProjectHost : IAiHost {
        public ProjectDoc Doc => Core.Execution.AppSession.Current.DocStore.Doc;

        public bool CanUndo => true;
        public bool CanRedo => true;

        public string Name => "OpenUtau";

        public bool Apply(Func<ProjectDoc, ProjectDoc> reducer, string operation) {
            ArgumentNullException.ThrowIfNull(reducer);
            return RunOnUiThread(() => {
                DocManager.Inst.StartUndoGroup("ai.edit");
                try {
                    return DocManager.Inst.ExecuteDocEdit(reducer, operation);
                } finally {
                    DocManager.Inst.EndUndoGroup();
                }
            });
        }

        public bool Undo() {
            RunOnUiThread(() => {
                DocManager.Inst.Undo();
                return true;
            });
            return true;
        }

        public bool Redo() {
            RunOnUiThread(() => {
                DocManager.Inst.Redo();
                return true;
            });
            return true;
        }

        public bool Save() {
            return RunOnUiThread(() => {
                var path = DocManager.Inst.Project?.FilePath;
                if (string.IsNullOrEmpty(path)) {
                    return false;
                }
                DocManager.Inst.ExecuteCmd(new SaveProjectNotification(path));
                return true;
            });
        }

        /// <summary>
        /// Commands assert the UI thread. The tool loop may continue on a worker thread after an
        /// HTTP round trip, so every host call hops back before touching the document.
        /// </summary>
        static T RunOnUiThread<T>(Func<T> action) {
            if (Dispatcher.UIThread.CheckAccess()) {
                return action();
            }
            return Dispatcher.UIThread.Invoke(action);
        }
    }
}
