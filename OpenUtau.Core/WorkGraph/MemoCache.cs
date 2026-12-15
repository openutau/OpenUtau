using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace OpenUtau.Core.WorkGraph {
    /// <summary>
    /// Thread-safe per-part bounded LRU memoization cache.
    /// Keeps the latest published value per <c>partId</c> plus up to <c>maxEntriesPerPart</c>
    /// recent <c>(inputKey, value)</c> pairs so Undo/Redo hits cache immediately while
    /// continuous drags never leak memory.
    /// </summary>
    public sealed class PartMemoCache<TKey, TValue>
            where TKey : IEquatable<TKey>
            where TValue : class {
        private sealed class PartSlot {
            public TValue? Latest;
            public readonly List<(TKey Key, TValue Value)> Entries;

            public PartSlot(int capacity) {
                Entries = new List<(TKey, TValue)>(capacity);
            }
        }

        private readonly object lockObj = new object();
        private readonly Dictionary<Guid, PartSlot> slots = new Dictionary<Guid, PartSlot>();
        private readonly int maxEntriesPerPart;

        public PartMemoCache(int maxEntriesPerPart = 8) {
            if (maxEntriesPerPart < 1) {
                throw new ArgumentOutOfRangeException(nameof(maxEntriesPerPart));
            }
            this.maxEntriesPerPart = maxEntriesPerPart;
        }

        public bool TryGet(Guid partId, TKey key, [NotNullWhen(true)] out TValue? value) {
            lock (lockObj) {
                if (slots.TryGetValue(partId, out var slot)) {
                    for (int i = slot.Entries.Count - 1; i >= 0; i--) {
                        if (slot.Entries[i].Key.Equals(key)) {
                            var entry = slot.Entries[i];
                            if (i != slot.Entries.Count - 1) {
                                slot.Entries.RemoveAt(i);
                                slot.Entries.Add(entry);
                            }
                            value = entry.Value;
                            return true;
                        }
                    }
                }
            }
            value = null;
            return false;
        }

        public bool TryGetLatest(Guid partId, [NotNullWhen(true)] out TValue? value) {
            lock (lockObj) {
                if (slots.TryGetValue(partId, out var slot) && slot.Latest != null) {
                    value = slot.Latest;
                    return true;
                }
            }
            value = null;
            return false;
        }

        public void SetLatest(Guid partId, TValue value) {
            ArgumentNullException.ThrowIfNull(value);
            lock (lockObj) {
                if (slots.TryGetValue(partId, out var slot)) {
                    slot.Latest = value;
                }
            }
        }

        public void Set(Guid partId, TKey key, TValue value) {
            ArgumentNullException.ThrowIfNull(value);
            lock (lockObj) {
                if (!slots.TryGetValue(partId, out var slot)) {
                    slot = new PartSlot(maxEntriesPerPart);
                    slots[partId] = slot;
                }
                for (int i = slot.Entries.Count - 1; i >= 0; i--) {
                    if (slot.Entries[i].Key.Equals(key)) {
                        slot.Entries.RemoveAt(i);
                        break;
                    }
                }
                if (slot.Entries.Count >= maxEntriesPerPart) {
                    slot.Entries.RemoveAt(0);
                }
                slot.Entries.Add((key, value));
                slot.Latest = value;
            }
        }

        public void Remove(Guid partId) {
            lock (lockObj) {
                slots.Remove(partId);
            }
        }

        public void Prune(HashSet<Guid> activePartIds) {
            lock (lockObj) {
                if (slots.Count == 0) {
                    return;
                }
                List<Guid>? toRemove = null;
                foreach (var id in slots.Keys) {
                    if (!activePartIds.Contains(id)) {
                        toRemove ??= new List<Guid>();
                        toRemove.Add(id);
                    }
                }
                if (toRemove != null) {
                    for (int i = 0; i < toRemove.Count; i++) {
                        slots.Remove(toRemove[i]);
                    }
                }
            }
        }

        public void Clear() {
            lock (lockObj) {
                slots.Clear();
            }
        }
    }

    /// <summary>
    /// Thread-safe bounded LRU cache for content-addressed values (e.g. rendered phrase PCM).
    /// </summary>
    public sealed class BoundedLruCache<TKey, TValue>
            where TKey : notnull
            where TValue : class {
        private readonly object lockObj = new object();
        private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> map;
        private readonly LinkedList<(TKey Key, TValue Value)> lru = new LinkedList<(TKey, TValue)>();
        private readonly int capacity;

        public BoundedLruCache(int capacity = 512) {
            if (capacity < 1) {
                throw new ArgumentOutOfRangeException(nameof(capacity));
            }
            this.capacity = capacity;
            map = new Dictionary<TKey, LinkedListNode<(TKey, TValue)>>(capacity);
        }

        public int Count {
            get {
                lock (lockObj) {
                    return map.Count;
                }
            }
        }

        public bool TryGet(TKey key, [NotNullWhen(true)] out TValue? value) {
            lock (lockObj) {
                if (map.TryGetValue(key, out var node)) {
                    lru.Remove(node);
                    lru.AddLast(node);
                    value = node.Value.Value;
                    return true;
                }
            }
            value = null;
            return false;
        }

        public void Set(TKey key, TValue value) {
            ArgumentNullException.ThrowIfNull(value);
            lock (lockObj) {
                if (map.TryGetValue(key, out var existing)) {
                    lru.Remove(existing);
                    existing.Value = (key, value);
                    lru.AddLast(existing);
                    return;
                }
                if (map.Count >= capacity && lru.First != null) {
                    var oldest = lru.First;
                    lru.RemoveFirst();
                    map.Remove(oldest.Value.Key);
                }
                var node = new LinkedListNode<(TKey, TValue)>((key, value));
                lru.AddLast(node);
                map[key] = node;
            }
        }

        public void Clear() {
            lock (lockObj) {
                map.Clear();
                lru.Clear();
            }
        }
    }
}
