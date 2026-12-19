using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace OpenUtau.Core.Execution {
    /// <summary>
    /// A bounded-concurrency coroutine lane backed by a <see cref="Channel{T}"/> and
    /// <see cref="MaxConcurrency"/> async worker loops on the .NET thread pool.
    /// Holds zero OS threads while idle, enforces a strict concurrency cap, and sets
    /// <see cref="ThreadGuard"/> pooled lane identity across awaits.
    /// </summary>
    public sealed class BoundedPoolLane : IWorkLane {
        private readonly Channel<WorkItem> channel;
        private readonly CancellationTokenSource disposeCts = new CancellationTokenSource();
        private readonly object workerLock = new object();
        private readonly List<(CancellationTokenSource Cts, Task Task)> activeWorkers = new();
        private readonly List<Task> retiringWorkers = new();
        private int maxConcurrency;
        private int disposed;

        public WorkLaneId Id { get; }
        public int MaxConcurrency => Volatile.Read(ref maxConcurrency);

        public BoundedPoolLane(WorkLaneId id, int maxConcurrency) {
            if (maxConcurrency < 1) {
                throw new ArgumentOutOfRangeException(nameof(maxConcurrency), "Concurrency must be at least 1.");
            }
            Id = id;
            channel = Channel.CreateUnbounded<WorkItem>(new UnboundedChannelOptions {
                SingleReader = false,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
            });
            SetMaxConcurrency(maxConcurrency);
        }

        public void SetMaxConcurrency(int newMax) {
            if (newMax < 1) {
                throw new ArgumentOutOfRangeException(nameof(newMax), "Concurrency must be at least 1.");
            }
            List<CancellationTokenSource>? toCancel = null;
            lock (workerLock) {
                if (Volatile.Read(ref disposed) != 0) {
                    return;
                }
                Volatile.Write(ref maxConcurrency, newMax);
                retiringWorkers.RemoveAll(t => t.IsCompleted);
                while (activeWorkers.Count < newMax) {
                    var cts = CancellationTokenSource.CreateLinkedTokenSource(disposeCts.Token);
                    var task = Task.Run(() => WorkerLoopAsync(cts));
                    activeWorkers.Add((cts, task));
                }
                while (activeWorkers.Count > newMax) {
                    int last = activeWorkers.Count - 1;
                    var entry = activeWorkers[last];
                    activeWorkers.RemoveAt(last);
                    retiringWorkers.Add(entry.Task);
                    toCancel ??= new List<CancellationTokenSource>();
                    toCancel.Add(entry.Cts);
                }
            }
            if (toCancel != null) {
                for (int i = 0; i < toCancel.Count; i++) {
                    try {
                        toCancel[i].Cancel();
                    } catch (ObjectDisposedException) { }
                }
            }
        }

        public ValueTask RunAsync(Action action, CancellationToken ct = default) {
            ArgumentNullException.ThrowIfNull(action);
            return RunAsync(() => {
                action();
                return true;
            }, ct).AsVoidValueTask();
        }

        public ValueTask<T> RunAsync<T>(Func<T> func, CancellationToken ct = default) {
            ArgumentNullException.ThrowIfNull(func);
            if (ct.IsCancellationRequested) {
                return ValueTask.FromCanceled<T>(ct);
            }
            if (Volatile.Read(ref disposed) != 0) {
                return ValueTask.FromException<T>(new ObjectDisposedException(nameof(BoundedPoolLane)));
            }
            var item = new SyncWorkItem<T>(func, ct);
            if (!channel.Writer.TryWrite(item)) {
                item.Cancel();
                return ValueTask.FromException<T>(new ObjectDisposedException(nameof(BoundedPoolLane)));
            }
            return item.Task;
        }

        public ValueTask RunAsync(Func<CancellationToken, ValueTask> action, CancellationToken ct = default) {
            ArgumentNullException.ThrowIfNull(action);
            return RunAsync(async token => {
                await action(token).ConfigureAwait(false);
                return true;
            }, ct).AsVoidValueTask();
        }

        public ValueTask<T> RunAsync<T>(Func<CancellationToken, ValueTask<T>> func, CancellationToken ct = default) {
            ArgumentNullException.ThrowIfNull(func);
            if (ct.IsCancellationRequested) {
                return ValueTask.FromCanceled<T>(ct);
            }
            if (Volatile.Read(ref disposed) != 0) {
                return ValueTask.FromException<T>(new ObjectDisposedException(nameof(BoundedPoolLane)));
            }
            var item = new AsyncWorkItem<T>(func, ct);
            if (!channel.Writer.TryWrite(item)) {
                item.Cancel();
                return ValueTask.FromException<T>(new ObjectDisposedException(nameof(BoundedPoolLane)));
            }
            return item.Task;
        }

        public bool TryPost(Action action) {
            ArgumentNullException.ThrowIfNull(action);
            if (Volatile.Read(ref disposed) != 0) {
                return false;
            }
            return channel.Writer.TryWrite(new FireAndForgetWorkItem(action, Id));
        }

        private async Task WorkerLoopAsync(CancellationTokenSource workerCts) {
            var reader = channel.Reader;
            var token = workerCts.Token;
            var disposeToken = disposeCts.Token;
            try {
                while (await reader.WaitToReadAsync(token).ConfigureAwait(false)) {
                    while (!token.IsCancellationRequested && reader.TryRead(out var item)) {
                        if (disposeToken.IsCancellationRequested) {
                            item.Cancel();
                            break;
                        }
                        using (ThreadGuard.EnterPooledLane(Id)) {
                            await item.ExecuteAsync().ConfigureAwait(false);
                        }
                    }
                }
            } catch (OperationCanceledException) {
                // Normal shutdown or concurrency scale-down.
            } finally {
                if (disposeToken.IsCancellationRequested) {
                    while (reader.TryRead(out var remaining)) {
                        remaining.Cancel();
                    }
                }
                workerCts.Dispose();
            }
        }

        private Task[] SnapshotWorkers() {
            lock (workerLock) {
                var all = new List<Task>(activeWorkers.Count + retiringWorkers.Count);
                for (int i = 0; i < activeWorkers.Count; i++) {
                    all.Add(activeWorkers[i].Task);
                }
                all.AddRange(retiringWorkers);
                return all.ToArray();
            }
        }

        public void Dispose() => Dispose(TimeSpan.FromSeconds(5));

        internal void Dispose(TimeSpan drainTimeout) {
            if (Interlocked.Exchange(ref disposed, 1) != 0) {
                return;
            }
            channel.Writer.TryComplete();
            disposeCts.Cancel();
            bool drained = false;
            try {
                drained = Task.WhenAll(SnapshotWorkers()).Wait(drainTimeout);
            } catch {
                // Best-effort drain during synchronous disposal.
            } finally {
                if (drained) {
                    disposeCts.Dispose();
                }
            }
        }

        public async ValueTask DisposeAsync() {
            if (Interlocked.Exchange(ref disposed, 1) != 0) {
                return;
            }
            channel.Writer.TryComplete();
            disposeCts.Cancel();
            try {
                await Task.WhenAll(SnapshotWorkers()).ConfigureAwait(false);
            } catch {
                // Workers swallow OperationCanceledException, but guard against unexpected faults.
            } finally {
                disposeCts.Dispose();
            }
        }
    }
}
