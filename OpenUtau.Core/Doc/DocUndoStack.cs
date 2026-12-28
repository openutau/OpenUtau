using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace OpenUtau.Core.Doc {
    /// <summary>
    /// Holds either an already-materialized <see cref="ProjectDoc"/> or a lazy loader
    /// (used when restoring history entries from a <c>.ustx.history</c> file on load).
    /// </summary>
    public sealed class LazyDocRef {
        private ProjectDoc? materialized;
        private Func<ProjectDoc>? loader;
        private readonly object sync = new();

        public LazyDocRef(ProjectDoc doc) {
            materialized = doc ?? throw new ArgumentNullException(nameof(doc));
        }

        public LazyDocRef(Func<ProjectDoc> loader) {
            this.loader = loader ?? throw new ArgumentNullException(nameof(loader));
        }

        public bool IsMaterialized => System.Threading.Volatile.Read(ref materialized) != null;

        public ProjectDoc Value {
            get {
                var doc = System.Threading.Volatile.Read(ref materialized);
                if (doc != null) {
                    return doc;
                }
                lock (sync) {
                    doc = materialized;
                    if (doc != null) {
                        return doc;
                    }
                    doc = loader!();
                    System.Threading.Volatile.Write(ref materialized, doc);
                    loader = null; // Release WAL/closure references once materialized.
                    return doc;
                }
            }
        }
    }

    /// <summary>
    /// Immutable snapshot entry stored on the undo/redo stack. Because <see cref="ProjectDoc"/>
    /// shares unchanged subtrees structurally, each entry stores only the root reference (or a
    /// lazy loader when hydrated from a history file), label, monotonic entry id, parent id,
    /// and an optional caller tag (e.g. a legacy <c>UCommandGroup</c>).
    /// </summary>
    public readonly record struct DocUndoEntry(
        LazyDocRef BeforeRef,
        LazyDocRef AfterRef,
        string? NameKey,
        long Id = 0,
        object? Tag = null,
        long ParentId = 0) {
        public ProjectDoc Before => BeforeRef != null ? BeforeRef.Value : ProjectDoc.Empty;
        public ProjectDoc After => AfterRef != null ? AfterRef.Value : ProjectDoc.Empty;

        public DocUndoEntry(
            ProjectDoc before,
            ProjectDoc after,
            string? nameKey,
            long id = 0,
            object? tag = null,
            long parentId = 0)
            : this(new LazyDocRef(before), new LazyDocRef(after), nameKey, id, tag, parentId) {
        }
    }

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
        private long baseEntryId;
        private ProjectDoc? activeGroupBefore;
        private string? activeGroupNameKey;

        public DocUndoStack(Func<int>? undoLimitProvider = null) {
            this.undoLimitProvider = undoLimitProvider ?? (() => Math.Max(1, Util.Preferences.Default.UndoLimit));
        }

        public int UndoCount => undoEntries.Count;
        public int RedoCount => redoEntries.Count;
        /// <summary>
        /// Monotonic id of the top undo entry, or <see cref="baseEntryId"/> (0 for a fresh session)
        /// when the undo stack is empty. Used for O(1) save-point tracking across undo/redo.
        /// </summary>
        public long CurrentEntryId => undoEntries.Count > 0 ? undoEntries.Last!.Value.Id : baseEntryId;

        public void BeginGroup(ProjectDoc currentDoc, string? nameKey = null) {
            ArgumentNullException.ThrowIfNull(currentDoc);
            if (activeGroupBefore != null) {
                CommitGroup(currentDoc);
            }
            activeGroupBefore = currentDoc;
            activeGroupNameKey = nameKey;
        }

        public bool CommitGroup(ProjectDoc currentDoc, object? tag = null, bool recordIfUnchanged = false) {
            return CommitGroup(currentDoc, out _, tag, recordIfUnchanged);
        }

        public bool CommitGroup(
            ProjectDoc currentDoc,
            out DocUndoEntry committed,
            object? tag = null,
            bool recordIfUnchanged = false) {
            ArgumentNullException.ThrowIfNull(currentDoc);
            if (activeGroupBefore == null) {
                committed = default;
                return false;
            }
            var before = activeGroupBefore;
            var nameKey = activeGroupNameKey;
            activeGroupBefore = null;
            activeGroupNameKey = null;

            if (!recordIfUnchanged && ReferenceEquals(before, currentDoc)) {
                committed = default;
                return false;
            }
            long parentId = CurrentEntryId;
            committed = new DocUndoEntry(before, currentDoc, nameKey, ++nextEntryId, tag, parentId);
            PushEntry(committed);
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
            return Record(before, after, out _, nameKey, tag);
        }

        /// <summary>Records a single-step edit outside an explicit group and outputs the committed entry (if not inside a group).</summary>
        public bool Record(
            ProjectDoc before,
            ProjectDoc after,
            out DocUndoEntry committed,
            string? nameKey = null,
            object? tag = null) {
            ArgumentNullException.ThrowIfNull(before);
            ArgumentNullException.ThrowIfNull(after);
            if (ReferenceEquals(before, after)) {
                committed = default;
                return false;
            }
            if (activeGroupBefore != null) {
                // Coalesced into the open group; CommitGroup records the whole gesture once.
                committed = default;
                return true;
            }
            long parentId = CurrentEntryId;
            committed = new DocUndoEntry(before, after, nameKey, ++nextEntryId, tag, parentId);
            PushEntry(committed);
            return true;
        }

        public void RestoreHistory(
            long baseEntryId,
            IReadOnlyList<DocUndoEntry> undo,
            IReadOnlyList<DocUndoEntry> redo,
            long maxEntryId) {
            Clear();
            this.baseEntryId = baseEntryId;
            long maxId = Math.Max(baseEntryId, maxEntryId);
            for (int i = 0; i < undo.Count; i++) {
                undoEntries.AddLast(undo[i]);
                if (undo[i].Id > maxId) {
                    maxId = undo[i].Id;
                }
            }
            // Push redo in reverse order so redo[0] is on top of the stack (next to Redo).
            for (int i = redo.Count - 1; i >= 0; i--) {
                redoEntries.Push(redo[i]);
                if (redo[i].Id > maxId) {
                    maxId = redo[i].Id;
                }
            }
            TrimToLimit();
            if (maxId > nextEntryId) {
                nextEntryId = maxId;
            }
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
            baseEntryId = 0;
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
                var removed = undoEntries.First!.Value;
                undoEntries.RemoveFirst();
                baseEntryId = removed.Id;
            }
        }
    }
}
