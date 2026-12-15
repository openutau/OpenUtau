using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtau.Core.Execution {
    /// <summary>
    /// Latest-wins per-key coalescer on top of an <see cref="IWorkLane"/>.
    /// Supports monotonic publish versions so stale submissions (<c>version &lt; current</c>)
    /// are dropped without cancelling newer work, and duplicate submissions
    /// (<c>version == current</c>) reuse the in-flight work instead of restarting it.
    /// </summary>
    public sealed class KeyedCoalescer<TKey> : IDisposable where TKey : notnull {
        private sealed class Slot {
            public long Version = long.MinValue;
            public CancellationTokenSource? Cts;
            public Task? CurrentTask;
        }

        private readonly IWorkLane lane;
        private readonly object lockObj = new object();
        private readonly Dictionary<TKey, Slot> slots;
        private bool disposed;

        public KeyedCoalescer(IWorkLane lane, IEqualityComparer<TKey>? comparer = null) {
            this.lane = lane ?? throw new ArgumentNullException(nameof(lane));
            slots = new Dictionary<TKey, Slot>(comparer);
        }

        /// <summary>
        /// Schedules <paramref name="work"/> for <paramref name="key"/> at a monotonic
        /// publish <paramref name="version"/> (e.g. <see cref="ProjectSession.StateVersion"/>):
        /// <list type="bullet">
        /// <item><c>version &lt; latest</c>: ignored immediately (stale).</item>
        /// <item><c>version == latest</c>: deduplicated (returns existing in-flight task).</item>
        /// <item><c>version &gt; latest</c>: cancels prior work for <paramref name="key"/> and schedules this one.</item>
        /// </list>
        /// </summary>
        public Task EnqueueAsync(TKey key, long version, Func<CancellationToken, ValueTask> work) {
            ArgumentNullException.ThrowIfNull(work);
            return EnqueueCore(key, version, autoIncrement: false, work);
        }

        /// <summary>
        /// Convenience overload for single-producer callers that always want to
        /// supersede prior work for <paramref name="key"/> without tracking a version.
        /// </summary>
        public Task EnqueueAsync(TKey key, Func<CancellationToken, ValueTask> work) {
            ArgumentNullException.ThrowIfNull(work);
            return EnqueueCore(key, version: 0, autoIncrement: true, work);
        }

        private Task EnqueueCore(
                TKey key, long version, bool autoIncrement,
                Func<CancellationToken, ValueTask> work) {
            CancellationTokenSource newCts;
            CancellationTokenSource? oldCts;
            TaskCompletionSource tcs;

            lock (lockObj) {
                if (disposed) {
                    return Task.FromCanceled(new CancellationToken(canceled: true));
                }
                if (!slots.TryGetValue(key, out var slot)) {
                    slot = new Slot();
                    slots[key] = slot;
                }

                if (autoIncrement) {
                    version = slot.Version == long.MinValue ? 1 : slot.Version + 1;
                } else {
                    if (version < slot.Version) {
                        return Task.CompletedTask;
                    }
                    if (version == slot.Version) {
                        return slot.CurrentTask ?? Task.CompletedTask;
                    }
                }

                oldCts = slot.Cts;
                slot.Version = version;
                newCts = new CancellationTokenSource();
                tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                slot.Cts = newCts;
                slot.CurrentTask = tcs.Task;
            }

            if (oldCts != null) {
                try {
                    oldCts.Cancel();
                } catch (ObjectDisposedException) {
                    // Already completed and disposed.
                }
            }

            _ = RunAndCleanupAsync(key, newCts, tcs, work);
            return tcs.Task;
        }

        private async Task RunAndCleanupAsync(
                TKey key, CancellationTokenSource cts,
                TaskCompletionSource tcs,
                Func<CancellationToken, ValueTask> work) {
            try {
                await lane.RunAsync(work, cts.Token).ConfigureAwait(false);
                tcs.TrySetResult();
            } catch (OperationCanceledException) {
                // Superseded or explicitly cancelled.
                tcs.TrySetResult();
            } catch (Exception ex) {
                tcs.TrySetException(ex);
            } finally {
                lock (lockObj) {
                    if (slots.TryGetValue(key, out var slot) && ReferenceEquals(slot.Cts, cts)) {
                        slot.Cts = null;
                        slot.CurrentTask = null;
                    }
                }
                cts.Dispose();
            }
        }

        public void Cancel(TKey key) {
            CancellationTokenSource? oldCts = null;
            lock (lockObj) {
                if (slots.TryGetValue(key, out var slot)) {
                    oldCts = slot.Cts;
                    slot.Cts = null;
                    slot.CurrentTask = null;
                }
            }
            if (oldCts != null) {
                try {
                    oldCts.Cancel();
                } catch (ObjectDisposedException) {
                    // Already disposed.
                }
            }
        }

        public void CancelAll() {
            List<CancellationTokenSource> toCancel;
            lock (lockObj) {
                toCancel = new List<CancellationTokenSource>(slots.Count);
                foreach (var slot in slots.Values) {
                    if (slot.Cts != null) {
                        toCancel.Add(slot.Cts);
                        slot.Cts = null;
                        slot.CurrentTask = null;
                    }
                }
            }
            foreach (var cts in toCancel) {
                try {
                    cts.Cancel();
                } catch (ObjectDisposedException) {
                    // Already disposed.
                }
            }
        }

        public long GetVersion(TKey key) {
            lock (lockObj) {
                return slots.TryGetValue(key, out var slot) && slot.Version != long.MinValue
                    ? slot.Version
                    : 0;
            }
        }

        public void Dispose() {
            lock (lockObj) {
                if (disposed) {
                    return;
                }
                disposed = true;
            }
            CancelAll();
        }
    }
}
