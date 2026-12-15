using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.ViewModels {
    public class NoteSelectionViewModel : IEnumerable<UNote> {
        private readonly Func<UVoicePart?> partProvider;

        public NoteSelectionViewModel(Func<UVoicePart?> partProvider) {
            this.partProvider = partProvider;
        }

        /// <summary>
        /// Selected note UUIDs. Live UNote instances are resolved from the current part in sorted
        /// order so selection survives instance replacement (e.g. immutable snapshots).
        /// </summary>
        private readonly HashSet<Guid> _selectedIds = new HashSet<Guid>();
        private readonly HashSet<Guid> _tempSelectedIds = new HashSet<Guid>();

        /// <summary>
        /// true if the range is being resized from left side of selection rather than right
        /// </summary>
        private bool IsReversed = false;

        public IReadOnlySet<Guid> SelectedIds => _selectedIds;
        public IReadOnlySet<Guid> TempSelectedIds => _tempSelectedIds;

        private List<UNote> ResolveSelected() {
            var part = partProvider();
            if (part == null || _selectedIds.Count == 0) {
                return new List<UNote>();
            }
            return part.notes.Where(n => _selectedIds.Contains(n.Id)).ToList();
        }

        public UNote[] GetTempSelectedNotes() {
            var part = partProvider();
            if (part == null || _tempSelectedIds.Count == 0) {
                return Array.Empty<UNote>();
            }
            return part.notes.Where(n => _tempSelectedIds.Contains(n.Id)).ToArray();
        }

        /// <summary>
        /// The selection move/change point (either first/last of selection)
        /// </summary>
        public UNote? Head => IsReversed ? FirstOrDefault() : LastOrDefault();

        /// <summary>
        /// Number of selected notes present in the current part. Counts in place, without
        /// building a list.
        /// </summary>
        public int Count {
            get {
                var part = partProvider();
                if (part == null || _selectedIds.Count == 0) {
                    return 0;
                }
                int count = 0;
                foreach (var note in part.notes) {
                    if (_selectedIds.Contains(note.Id)) {
                        count++;
                    }
                }
                return count;
            }
        }

        /// <summary>
        /// True if no selected note is present in the current part. Stops at the first match.
        /// </summary>
        public bool IsEmpty => FirstOrDefault() == null;

        public bool Contains(Guid id) => _selectedIds.Contains(id);
        public bool Contains(UNote? note) => note != null && _selectedIds.Contains(note.Id);

        public UNote? FirstOrDefault() {
            var part = partProvider();
            if (part == null || _selectedIds.Count == 0) {
                return null;
            }
            foreach (var note in part.notes) {
                if (_selectedIds.Contains(note.Id)) {
                    return note;
                }
            }
            return null;
        }

        public UNote? LastOrDefault() {
            var part = partProvider();
            if (part == null || _selectedIds.Count == 0) {
                return null;
            }
            UNote? last = null;
            foreach (var note in part.notes) {
                if (_selectedIds.Contains(note.Id)) {
                    last = note;
                }
            }
            return last;
        }

        /// <summary>
        /// Drops any selected IDs that are no longer present in the current part.
        /// </summary>
        public void Cleanup() {
            var part = partProvider();
            if (part == null) {
                _selectedIds.Clear();
            } else {
                _selectedIds.IntersectWith(part.notes.Select(n => n.Id));
            }
            if (_selectedIds.Count <= 1) {
                IsReversed = false;
            }
        }

        /// <summary>
        /// Add note to selection
        /// </summary>
        public bool Add(UNote note) => _selectedIds.Add(note.Id);

        public bool Add(IEnumerable<UNote> notes) {
            bool wasChange = false;
            var initialFirstId = FirstOrDefault()?.Id;
            foreach (var note in notes) {
                if (_selectedIds.Add(note.Id)) {
                    wasChange = true;
                }
            }
            if (wasChange) {
                IsReversed = initialFirstId != FirstOrDefault()?.Id;
            }
            return wasChange;
        }

        public bool AddIds(IEnumerable<Guid> ids) {
            bool wasChange = false;
            var initialFirstId = FirstOrDefault()?.Id;
            foreach (var id in ids) {
                if (_selectedIds.Add(id)) {
                    wasChange = true;
                }
            }
            if (wasChange) {
                IsReversed = initialFirstId != FirstOrDefault()?.Id;
            }
            return wasChange;
        }

        public bool Remove(UNote note) {
            bool wasRemoved = _selectedIds.Remove(note.Id);
            if (wasRemoved && _selectedIds.Count <= 1) {
                IsReversed = false;
            }
            return wasRemoved;
        }

        public bool Remove(IEnumerable<UNote> notes) {
            bool wasChange = false;
            foreach (var note in notes) {
                wasChange |= _selectedIds.Remove(note.Id);
            }
            if (wasChange && _selectedIds.Count <= 1) {
                IsReversed = false;
            }
            return wasChange;
        }

        /// <summary>
        /// Swap out current selection with single note
        /// </summary>
        public bool Select(UNote? note) {
            if (note != null && _selectedIds.Count == 1 && _selectedIds.Contains(note.Id)) {
                return false;
            }
            SelectNone();
            if (note != null) {
                _selectedIds.Add(note.Id);
            }
            return true;
        }

        public bool Select(UVoicePart part) => Select(part.notes);

        public bool Select(IEnumerable<UNote> notes) {
            SelectNone();
            foreach (var note in notes) {
                _selectedIds.Add(note.Id);
            }
            return true;
        }

        public bool Select(UNote start, UNote end) {
            if (start.position > end.position) {
                (start, end) = (end, start);
            }
            var cursor = start;
            SelectNone();
            do {
                _selectedIds.Add(cursor.Id);
                cursor = cursor.Next;
            } while (cursor != end && cursor?.Next != null);
            return true;
        }

        public bool SelectAll() {
            var part = partProvider();
            IsReversed = false;
            _tempSelectedIds.Clear();
            if (part == null) {
                return false;
            }
            int initialCount = _selectedIds.Count;
            foreach (var note in part.notes) {
                _selectedIds.Add(note.Id);
            }
            return _selectedIds.Count != initialCount;
        }

        public bool SelectNone() {
            _tempSelectedIds.Clear();
            var ret = _selectedIds.Count > 0;
            _selectedIds.Clear();
            IsReversed = false;
            return ret;
        }

        public bool SelectToStart() {
            _tempSelectedIds.Clear();
            IsReversed = true;
            bool wasChange = false;
            var cursor = FirstOrDefault();
            while ((cursor = cursor?.Prev) != null) {
                wasChange |= _selectedIds.Add(cursor.Id);
            }
            return wasChange;
        }

        public bool SelectToEnd() {
            _tempSelectedIds.Clear();
            IsReversed = false;
            bool wasChange = false;
            var cursor = LastOrDefault();
            while ((cursor = cursor?.Next) != null) {
                wasChange |= _selectedIds.Add(cursor.Id);
            }
            return wasChange;
        }

        public bool SelectTo(UNote note) {
            if (note == null) {
                return false;
            }
            _tempSelectedIds.Clear();
            var first = FirstOrDefault();
            if (first == null) {
                return Select(note);
            }
            bool wasChange = false;
            IsReversed = note.position <= first.position;
            var cursor = IsReversed ? first : LastOrDefault();
            while ((cursor = IsReversed ? cursor?.Prev : cursor?.Next) != null) {
                wasChange |= _selectedIds.Add(cursor.Id);
                if (cursor.Id == note.Id) {
                    break;
                }
            }
            return wasChange;
        }

        /// <summary>
        /// Move selection over one, collapsing if multiple selection
        /// </summary>
        /// <param name="delta">1 for Next, -1 for Prev</param>
        public bool Move(int delta) {
            var selected = ResolveSelected();
            if (selected.Count == 0) {
                return false;
            }
            int movesRemaining = Math.Abs(delta);
            bool isForwardMove = delta > 0;
            if (selected.Count > 1) {
                return Select(isForwardMove ? selected[^1] : selected[0]);
            }
            bool wasChange = false;
            UNote? cursor = IsReversed ? selected[0] : selected[^1];
            while (
                movesRemaining-- > 0 &&
                (cursor = isForwardMove ? cursor?.Next : cursor?.Prev) != null
            ) {
                wasChange = true;
            }
            if (wasChange) {
                Select(cursor);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Expand/shrink selection in specified delta direction
        /// </summary>
        /// <param name="delta">Move selection "head" left (-1) or right (1)</param>
        public bool Resize(int delta) {
            var selected = ResolveSelected();
            if (selected.Count == 0 || delta == 0) {
                return false;
            }
            int movesRemaining = Math.Abs(delta);
            bool isForwardMove = delta > 0;
            bool wasChange = false;

            UNote head = IsReversed ? selected[0] : selected[^1];
            UNote? cursor = head;
            while (
                movesRemaining-- > 0 &&
                (cursor = isForwardMove ? cursor?.Next : cursor?.Prev) != null
            ) {
                if (_selectedIds.Count == 1) {
                    IsReversed = !isForwardMove;
                }
                bool isShrink = IsReversed ? isForwardMove : !isForwardMove;
                if (isShrink) {
                    wasChange |= _selectedIds.Remove(head.Id);
                } else {
                    wasChange |= _selectedIds.Add(cursor.Id);
                }
                head = cursor;
            }

            return wasChange;
        }

        public bool MovePrev() => Move(-1);
        public bool MoveNext() => Move(1);
        public bool Expand(int delta = 1) => Resize(IsReversed ? -delta : delta);
        public bool Shrink(int delta = 1) {
            if (Count - delta <= 0) {
                return Select(Head);
            }
            return Resize(IsReversed ? delta : -delta);
        }

        /// <summary>
        /// If multiple selection shrink to 1, otherwise clear
        /// </summary>
        public bool Cancel() {
            var selected = ResolveSelected();
            switch (selected.Count) {
                case 0:
                    return false;
                case 1:
                    SelectNone();
                    return true;
                default:
                    var singleNote = Head ?? selected[0];
                    Select(singleNote);
                    return true;
            }
        }

        public void SetTemporarySelection(IEnumerable<UNote> notes) {
            _tempSelectedIds.Clear();
            foreach (var note in notes) {
                _tempSelectedIds.Add(note.Id);
            }
        }

        public void CommitTemporarySelection() {
            var temp = _tempSelectedIds.ToArray();
            _tempSelectedIds.Clear();
            AddIds(temp);
        }

        public List<UNote> ToList() => ResolveSelected();
        public UNote[] ToArray() => ResolveSelected().ToArray();

        public IEnumerator<UNote> GetEnumerator() => ResolveSelected().GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
