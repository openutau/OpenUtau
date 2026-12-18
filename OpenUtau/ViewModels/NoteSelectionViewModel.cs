using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.ViewModels {
    public class NoteSelectionViewModel : IEnumerable<UNote> {
        private readonly Func<Guid?> partIdProvider;

        public NoteSelectionViewModel(Func<Guid?> partIdProvider) {
            this.partIdProvider = partIdProvider;
        }

        private VoicePartDoc? CurrentPartDoc =>
            partIdProvider() is Guid id && DocManager.Inst.ProjectDoc.TryGetVoicePart(id, out var vp)
                ? vp
                : null;

        private UVoicePart? CurrentMutablePart =>
            partIdProvider() is Guid id
                ? DocManager.Inst.ExportMutableProject().parts.FirstOrDefault(p => p.Id == id) as UVoicePart
                : null;

        /// <summary>
        /// Selected note UUIDs. Resolved against the current VoicePartDoc in sorted order
        /// so selection survives immutable snapshot replacement.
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
            var part = CurrentMutablePart;
            if (part == null || _selectedIds.Count == 0) {
                return new List<UNote>();
            }
            return part.notes.Where(n => _selectedIds.Contains(n.Id)).ToList();
        }

        public List<NoteDoc> ResolveSelectedDocs() {
            var part = CurrentPartDoc;
            if (part == null || _selectedIds.Count == 0) {
                return new List<NoteDoc>();
            }
            var list = new List<NoteDoc>(_selectedIds.Count);
            for (int i = 0; i < part.Notes.Length; i++) {
                if (_selectedIds.Contains(part.Notes[i].Id)) {
                    list.Add(part.Notes[i]);
                }
            }
            return list;
        }

        private int FindFirstSelectedIndex(VoicePartDoc part) {
            for (int i = 0; i < part.Notes.Length; i++) {
                if (_selectedIds.Contains(part.Notes[i].Id)) {
                    return i;
                }
            }
            return -1;
        }

        private int FindLastSelectedIndex(VoicePartDoc part) {
            for (int i = part.Notes.Length - 1; i >= 0; i--) {
                if (_selectedIds.Contains(part.Notes[i].Id)) {
                    return i;
                }
            }
            return -1;
        }

        public NoteDoc? FirstDocOrDefault() {
            var part = CurrentPartDoc;
            if (part == null || _selectedIds.Count == 0) {
                return null;
            }
            int idx = FindFirstSelectedIndex(part);
            return idx >= 0 ? part.Notes[idx] : null;
        }

        public NoteDoc? LastDocOrDefault() {
            var part = CurrentPartDoc;
            if (part == null || _selectedIds.Count == 0) {
                return null;
            }
            int idx = FindLastSelectedIndex(part);
            return idx >= 0 ? part.Notes[idx] : null;
        }

        /// <summary>
        /// The selection move/change point (either first/last of selection)
        /// </summary>
        public NoteDoc? HeadDoc => IsReversed ? FirstDocOrDefault() : LastDocOrDefault();
        public UNote? Head => IsReversed ? FirstOrDefault() : LastOrDefault();

        /// <summary>
        /// Number of selected notes present in the current part. Counts in place, without
        /// building a list.
        /// </summary>
        public int Count {
            get {
                var part = CurrentPartDoc;
                if (part == null || _selectedIds.Count == 0) {
                    return 0;
                }
                int count = 0;
                for (int i = 0; i < part.Notes.Length; i++) {
                    if (_selectedIds.Contains(part.Notes[i].Id)) {
                        count++;
                    }
                }
                return count;
            }
        }

        /// <summary>
        /// True if no selected note is present in the current part. Stops at the first match.
        /// </summary>
        public bool IsEmpty => FirstDocOrDefault() == null;

        public bool Contains(Guid id) => _selectedIds.Contains(id);
        public bool Contains(UNote? note) => note != null && _selectedIds.Contains(note.Id);

        public List<NoteDoc> ToDocList() {
            var part = CurrentPartDoc;
            var result = new List<NoteDoc>();
            if (part == null || _selectedIds.Count == 0) {
                return result;
            }
            for (int i = 0; i < part.Notes.Length; i++) {
                if (_selectedIds.Contains(part.Notes[i].Id)) {
                    result.Add(part.Notes[i]);
                }
            }
            return result;
        }

        public UNote? FirstOrDefault() {
            var part = CurrentMutablePart;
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
            var part = CurrentMutablePart;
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
            var part = CurrentPartDoc;
            if (part == null) {
                _selectedIds.Clear();
            } else {
                var present = new HashSet<Guid>(part.Notes.Length);
                for (int i = 0; i < part.Notes.Length; i++) {
                    present.Add(part.Notes[i].Id);
                }
                _selectedIds.IntersectWith(present);
            }
            if (_selectedIds.Count <= 1) {
                IsReversed = false;
            }
        }

        /// <summary>
        /// Add note to selection
        /// </summary>
        public bool Add(UNote note) => _selectedIds.Add(note.Id);
        public bool Add(Guid noteId) => _selectedIds.Add(noteId);

        public bool Add(IEnumerable<UNote> notes) => AddIds(notes.Select(n => n.Id));

        public bool AddIds(IEnumerable<Guid> ids) {
            bool wasChange = false;
            var initialFirstId = FirstDocOrDefault()?.Id;
            foreach (var id in ids) {
                if (_selectedIds.Add(id)) {
                    wasChange = true;
                }
            }
            if (wasChange) {
                IsReversed = initialFirstId != FirstDocOrDefault()?.Id;
            }
            return wasChange;
        }

        public bool Remove(UNote note) => Remove(note.Id);

        public bool Remove(Guid noteId) {
            bool wasRemoved = _selectedIds.Remove(noteId);
            if (wasRemoved && _selectedIds.Count <= 1) {
                IsReversed = false;
            }
            return wasRemoved;
        }

        public bool Remove(IEnumerable<UNote> notes) => RemoveIds(notes.Select(n => n.Id));

        public bool RemoveIds(IEnumerable<Guid> ids) {
            bool wasChange = false;
            foreach (var id in ids) {
                wasChange |= _selectedIds.Remove(id);
            }
            if (wasChange && _selectedIds.Count <= 1) {
                IsReversed = false;
            }
            return wasChange;
        }

        /// <summary>
        /// Swap out current selection with single note
        /// </summary>
        public bool Select(UNote? note) => Select(note?.Id);

        public bool Select(Guid? noteId) {
            if (noteId is Guid id && _selectedIds.Count == 1 && _selectedIds.Contains(id)) {
                return false;
            }
            SelectNone();
            if (noteId is Guid idToAdd) {
                _selectedIds.Add(idToAdd);
            }
            return true;
        }

        public bool SelectIds(IEnumerable<Guid> ids) {
            SelectNone();
            foreach (var id in ids) {
                _selectedIds.Add(id);
            }
            return true;
        }

        public bool Select(UVoicePart part) => Select(part.notes);

        public bool Select(IEnumerable<UNote> notes) => SelectIds(notes.Select(n => n.Id));

        public bool Select(UNote start, UNote end) => SelectRange(start.Id, end.Id);

        public bool SelectRange(Guid startId, Guid endId) {
            var part = CurrentPartDoc;
            if (part == null) {
                return false;
            }
            int i0 = -1, i1 = -1;
            for (int i = 0; i < part.Notes.Length; i++) {
                if (part.Notes[i].Id == startId) i0 = i;
                if (part.Notes[i].Id == endId) i1 = i;
            }
            if (i0 < 0 || i1 < 0) {
                return false;
            }
            if (i0 > i1) {
                (i0, i1) = (i1, i0);
            }
            SelectNone();
            for (int i = i0; i <= i1; i++) {
                _selectedIds.Add(part.Notes[i].Id);
            }
            return true;
        }

        public bool SelectAll() {
            var part = CurrentPartDoc;
            IsReversed = false;
            _tempSelectedIds.Clear();
            if (part == null) {
                return false;
            }
            int initialCount = _selectedIds.Count;
            for (int i = 0; i < part.Notes.Length; i++) {
                _selectedIds.Add(part.Notes[i].Id);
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
            var part = CurrentPartDoc;
            _tempSelectedIds.Clear();
            IsReversed = true;
            if (part == null) {
                return false;
            }
            int firstIdx = FindFirstSelectedIndex(part);
            if (firstIdx <= 0) {
                return false;
            }
            bool wasChange = false;
            for (int i = firstIdx - 1; i >= 0; i--) {
                wasChange |= _selectedIds.Add(part.Notes[i].Id);
            }
            return wasChange;
        }

        public bool SelectToEnd() {
            var part = CurrentPartDoc;
            _tempSelectedIds.Clear();
            IsReversed = false;
            if (part == null) {
                return false;
            }
            int lastIdx = FindLastSelectedIndex(part);
            if (lastIdx < 0 || lastIdx >= part.Notes.Length - 1) {
                return false;
            }
            bool wasChange = false;
            for (int i = lastIdx + 1; i < part.Notes.Length; i++) {
                wasChange |= _selectedIds.Add(part.Notes[i].Id);
            }
            return wasChange;
        }

        public bool SelectTo(UNote? note) => note != null && SelectTo(note.Id);

        public bool SelectTo(Guid noteId) {
            var part = CurrentPartDoc;
            if (part == null) {
                return false;
            }
            int targetIdx = -1;
            for (int i = 0; i < part.Notes.Length; i++) {
                if (part.Notes[i].Id == noteId) {
                    targetIdx = i;
                    break;
                }
            }
            if (targetIdx < 0) {
                return false;
            }
            _tempSelectedIds.Clear();
            int firstIdx = FindFirstSelectedIndex(part);
            if (firstIdx < 0) {
                return Select(noteId);
            }
            bool wasChange = false;
            IsReversed = targetIdx < firstIdx;
            if (IsReversed) {
                for (int i = firstIdx - 1; i >= targetIdx; i--) {
                    wasChange |= _selectedIds.Add(part.Notes[i].Id);
                }
            } else {
                int lastIdx = FindLastSelectedIndex(part);
                for (int i = lastIdx + 1; i <= targetIdx; i++) {
                    wasChange |= _selectedIds.Add(part.Notes[i].Id);
                }
            }
            return wasChange;
        }

        /// <summary>
        /// Move selection over one, collapsing if multiple selection
        /// </summary>
        /// <param name="delta">1 for Next, -1 for Prev</param>
        public bool Move(int delta) {
            var part = CurrentPartDoc;
            if (part == null || _selectedIds.Count == 0) {
                return false;
            }
            int firstIdx = FindFirstSelectedIndex(part);
            if (firstIdx < 0) {
                return false;
            }
            int lastIdx = FindLastSelectedIndex(part);
            bool isForwardMove = delta > 0;
            if (firstIdx != lastIdx) {
                return Select(part.Notes[isForwardMove ? lastIdx : firstIdx].Id);
            }
            int nextIdx = Math.Clamp(firstIdx + delta, 0, part.Notes.Length - 1);
            if (nextIdx != firstIdx) {
                return Select(part.Notes[nextIdx].Id);
            }
            return false;
        }

        /// <summary>
        /// Expand/shrink selection in specified delta direction
        /// </summary>
        /// <param name="delta">Move selection "head" left (-1) or right (1)</param>
        public bool Resize(int delta) {
            var part = CurrentPartDoc;
            if (part == null || _selectedIds.Count == 0 || delta == 0) {
                return false;
            }
            int headIdx = IsReversed ? FindFirstSelectedIndex(part) : FindLastSelectedIndex(part);
            if (headIdx < 0) {
                return false;
            }
            int movesRemaining = Math.Abs(delta);
            bool isForwardMove = delta > 0;
            int step = isForwardMove ? 1 : -1;
            bool wasChange = false;

            while (movesRemaining-- > 0) {
                int nextIdx = headIdx + step;
                if (nextIdx < 0 || nextIdx >= part.Notes.Length) {
                    break;
                }
                if (_selectedIds.Count == 1) {
                    IsReversed = !isForwardMove;
                }
                bool isShrink = IsReversed ? isForwardMove : !isForwardMove;
                if (isShrink) {
                    wasChange |= _selectedIds.Remove(part.Notes[headIdx].Id);
                } else {
                    wasChange |= _selectedIds.Add(part.Notes[nextIdx].Id);
                }
                headIdx = nextIdx;
            }

            return wasChange;
        }

        public bool MovePrev() => Move(-1);
        public bool MoveNext() => Move(1);
        public bool Expand(int delta = 1) => Resize(IsReversed ? -delta : delta);
        public bool Shrink(int delta = 1) {
            if (Count - delta <= 0) {
                return Select(HeadDoc?.Id);
            }
            return Resize(IsReversed ? delta : -delta);
        }

        /// <summary>
        /// If multiple selection shrink to 1, otherwise clear
        /// </summary>
        public bool Cancel() {
            int count = Count;
            switch (count) {
                case 0:
                    return false;
                case 1:
                    SelectNone();
                    return true;
                default:
                    var singleId = HeadDoc?.Id ?? FirstDocOrDefault()?.Id;
                    Select(singleId);
                    return true;
            }
        }

        public void SetTemporarySelection(IEnumerable<UNote> notes) => SetTemporarySelectionIds(notes.Select(n => n.Id));

        public void SetTemporarySelectionIds(IEnumerable<Guid> ids) {
            _tempSelectedIds.Clear();
            foreach (var id in ids) {
                _tempSelectedIds.Add(id);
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
