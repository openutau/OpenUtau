using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace OpenUtau.Core.Doc {
    /// <summary>
    /// Immutable snapshot entry stored on the undo/redo stack. Because <see cref="ProjectDoc"/>
    /// shares unchanged subtrees structurally, each entry stores only the root reference, label,
    /// monotonic entry id, and an optional caller tag (e.g. a legacy <c>UCommandGroup</c>).
    /// </summary>
    public readonly record struct DocUndoEntry(
        ProjectDoc Before,
        ProjectDoc After,
        string? NameKey,
        long Id = 0,
        object? Tag = null);

    /// <summary>
    /// Coalescing snapshot undo/redo stack for immutable <see cref="ProjectDoc"/> roots.
    /// Supports grouped gestures (<see cref="BeginGroup"/> / <see cref="CommitGroup"/> /
    /// <see cref="RollbackGroup"/>), bounded history, and lock-free snapshot restoration.
    /// </summary>
    public sealed class DocUndoStack {
        private readonly LinkedList<DocUndoEntry> undoEntries = new LinkedList<DocUndoEntry>();
        private readonly Stack<DocUndoEntry> redoEntries = new Stack<DocUndoEntry>();
        private readonly Func<int> undoLimitProvider;

        private long nextEntryId;
        private ProjectDoc? activeGroupBefore;
        private string? activeGroupNameKey;

        public DocUndoStack(Func<int>? undoLimitProvider = null) {
            this.undoLimitProvider = undoLimitProvider ?? (() => Math.Max(1, Util.Preferences.Default.UndoLimit));
        }

        public bool HasOpenGroup => activeGroupBefore != null;
        public int UndoCount => undoEntries.Count;
        public int RedoCount => redoEntries.Count;
        /// <summary>
        /// Monotonic id of the top undo entry, or <c>0</c> when the undo stack is empty.
        /// Used for O(1) save-point and autosave-point tracking across undo/redo.
        /// </summary>
        public long CurrentEntryId => undoEntries.Count > 0 ? undoEntries.Last!.Value.Id : 0;

        public void BeginGroup(ProjectDoc currentDoc, string? nameKey = null) {
            ArgumentNullException.ThrowIfNull(currentDoc);
            if (activeGroupBefore != null) {
                CommitGroup(currentDoc);
            }
            activeGroupBefore = currentDoc;
            activeGroupNameKey = nameKey;
        }

        public bool CommitGroup(ProjectDoc currentDoc, object? tag = null, bool recordIfUnchanged = false) {
            ArgumentNullException.ThrowIfNull(currentDoc);
            if (activeGroupBefore == null) {
                return false;
            }
            var before = activeGroupBefore;
            var nameKey = activeGroupNameKey;
            activeGroupBefore = null;
            activeGroupNameKey = null;

            if (!recordIfUnchanged && ReferenceEquals(before, currentDoc)) {
                return false;
            }
            PushEntry(new DocUndoEntry(before, currentDoc, nameKey, ++nextEntryId, tag));
            return true;
        }

        public ProjectDoc? RollbackGroup() {
            var before = activeGroupBefore;
            activeGroupBefore = null;
            activeGroupNameKey = null;
            return before;
        }

        /// <summary>Records a single-step edit outside an explicit group.</summary>
        public bool Record(ProjectDoc before, ProjectDoc after, string? nameKey = null, object? tag = null) {
            ArgumentNullException.ThrowIfNull(before);
            ArgumentNullException.ThrowIfNull(after);
            if (ReferenceEquals(before, after)) {
                return false;
            }
            if (activeGroupBefore != null) {
                // Coalesced into the open group; CommitGroup records the whole gesture once.
                return true;
            }
            PushEntry(new DocUndoEntry(before, after, nameKey, ++nextEntryId, tag));
            return true;
        }

        public bool TryUndo([NotNullWhen(true)] out ProjectDoc? restored) {
            if (TryUndoEntry(out var entry)) {
                restored = entry.Before;
                return true;
            }
            restored = null;
            return false;
        }

        public bool TryUndoEntry(out DocUndoEntry entry) {
            if (activeGroupBefore != null || undoEntries.Count == 0) {
                entry = default;
                return false;
            }
            entry = undoEntries.Last!.Value;
            undoEntries.RemoveLast();
            redoEntries.Push(entry);
            return true;
        }

        public bool TryRedo([NotNullWhen(true)] out ProjectDoc? restored) {
            if (TryRedoEntry(out var entry)) {
                restored = entry.After;
                return true;
            }
            restored = null;
            return false;
        }

        public bool TryRedoEntry(out DocUndoEntry entry) {
            if (activeGroupBefore != null || redoEntries.Count == 0) {
                entry = default;
                return false;
            }
            entry = redoEntries.Pop();
            undoEntries.AddLast(entry);
            TrimToLimit();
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
