using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace OpenUtau.Core.Doc {
    /// <summary>
    /// Immutable snapshot entry stored on the undo/redo stack. Because <see cref="ProjectDoc"/>
    /// shares unchanged subtrees structurally, each entry stores only the root reference and label
    /// without needing per-command <c>Unexecute()</c> logic.
    /// </summary>
    public readonly record struct DocUndoEntry(ProjectDoc Before, ProjectDoc After, string? NameKey);

    /// <summary>
    /// Coalescing snapshot undo/redo stack for immutable <see cref="ProjectDoc"/> roots.
    /// Supports grouped gestures (<see cref="BeginGroup"/> / <see cref="CommitGroup"/> /
    /// <see cref="RollbackGroup"/>), bounded history, and lock-free snapshot restoration.
    /// </summary>
    public sealed class DocUndoStack {
        private readonly LinkedList<DocUndoEntry> undoEntries = new LinkedList<DocUndoEntry>();
        private readonly Stack<DocUndoEntry> redoEntries = new Stack<DocUndoEntry>();
        private readonly Func<int> undoLimitProvider;

        private ProjectDoc? activeGroupBefore;
        private string? activeGroupNameKey;

        public DocUndoStack(Func<int>? undoLimitProvider = null) {
            this.undoLimitProvider = undoLimitProvider ?? (() => Math.Max(1, Util.Preferences.Default.UndoLimit));
        }

        public bool HasOpenGroup => activeGroupBefore != null;
        public int UndoCount => undoEntries.Count;
        public int RedoCount => redoEntries.Count;

        public void BeginGroup(ProjectDoc currentDoc, string? nameKey = null) {
            ArgumentNullException.ThrowIfNull(currentDoc);
            if (activeGroupBefore != null) {
                CommitGroup(currentDoc);
            }
            activeGroupBefore = currentDoc;
            activeGroupNameKey = nameKey;
        }

        public bool CommitGroup(ProjectDoc currentDoc) {
            ArgumentNullException.ThrowIfNull(currentDoc);
            if (activeGroupBefore == null) {
                return false;
            }
            var before = activeGroupBefore;
            var nameKey = activeGroupNameKey;
            activeGroupBefore = null;
            activeGroupNameKey = null;

            if (ReferenceEquals(before, currentDoc)) {
                return false;
            }
            PushEntry(new DocUndoEntry(before, currentDoc, nameKey));
            return true;
        }

        public ProjectDoc? RollbackGroup() {
            var before = activeGroupBefore;
            activeGroupBefore = null;
            activeGroupNameKey = null;
            return before;
        }

        /// <summary>Records a single-step edit outside an explicit group.</summary>
        public bool Record(ProjectDoc before, ProjectDoc after, string? nameKey = null) {
            ArgumentNullException.ThrowIfNull(before);
            ArgumentNullException.ThrowIfNull(after);
            if (ReferenceEquals(before, after)) {
                return false;
            }
            if (activeGroupBefore != null) {
                // Coalesced into the open group; CommitGroup records the whole gesture once.
                return true;
            }
            PushEntry(new DocUndoEntry(before, after, nameKey));
            return true;
        }

        public bool TryUndo([NotNullWhen(true)] out ProjectDoc? restored) {
            if (activeGroupBefore != null || undoEntries.Count == 0) {
                restored = null;
                return false;
            }
            var entry = undoEntries.Last!.Value;
            undoEntries.RemoveLast();
            redoEntries.Push(entry);
            restored = entry.Before;
            return true;
        }

        public bool TryRedo([NotNullWhen(true)] out ProjectDoc? restored) {
            if (activeGroupBefore != null || redoEntries.Count == 0) {
                restored = null;
                return false;
            }
            var entry = redoEntries.Pop();
            undoEntries.AddLast(entry);
            TrimToLimit();
            restored = entry.After;
            return true;
        }

        public bool TryGetUndoName(out string? nameKey) {
            if (undoEntries.Count > 0) {
                nameKey = undoEntries.Last!.Value.NameKey;
                return true;
            }
            nameKey = null;
            return false;
        }

        public bool TryGetRedoName(out string? nameKey) {
            if (redoEntries.Count > 0) {
                nameKey = redoEntries.Peek().NameKey;
                return true;
            }
            nameKey = null;
            return false;
        }

        public void Clear() {
            activeGroupBefore = null;
            activeGroupNameKey = null;
            undoEntries.Clear();
            redoEntries.Clear();
        }

        private void PushEntry(DocUndoEntry entry) {
            undoEntries.AddLast(entry);
            redoEntries.Clear();
            TrimToLimit();
        }

        private void TrimToLimit() {
            int limit = Math.Max(1, undoLimitProvider());
            while (undoEntries.Count > limit) {
                undoEntries.RemoveFirst();
            }
        }
    }
}
