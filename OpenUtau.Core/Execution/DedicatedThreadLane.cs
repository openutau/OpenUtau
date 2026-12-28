using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace OpenUtau.Core.Execution {
    /// <summary>
    /// A single dedicated background OS thread pumping an unbounded <see cref="Channel{T}"/>
    /// sequentially. Guarantees strict OS-thread affinity for thread-confined state
    /// (such as stateful <c>Phonemizer</c> instances on the Doc-Worker lane).
    /// </summary>
    public sealed class DedicatedThreadLane : IWorkLane {
        private readonly Channel<WorkItem> channel;
        private readonly CancellationTokenSource disposeCts = new CancellationTokenSource();
        private readonly Thread workerThread;
        private int disposed;

        public WorkLaneId Id { get; }
        public int MaxConcurrency => 1;

        public DedicatedThreadLane(WorkLaneId id, string threadName, ThreadPriority priority = ThreadPriority.Normal) {
            Id = id;
            channel = Channel.CreateUnbounded<WorkItem>(new UnboundedChannelOptions {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
            });
            workerThread = new Thread(RunLoop) {
                Name = threadName,
                IsBackground = true,
                Priority = priority,
                CurrentCulture = CultureInfo.InvariantCulture,
                CurrentUICulture = CultureInfo.InvariantCulture,
            };
            workerThread.Start();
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
                return ValueTask.FromException<T>(new ObjectDisposedException(nameof(DedicatedThreadLane)));
            }
            var item = new SyncWorkItem<T>(func, ct);
            if (!channel.Writer.TryWrite(item)) {
                item.Cancel();
                return ValueTask.FromException<T>(new ObjectDisposedException(nameof(DedicatedThreadLane)));
            }
            return item.Task;
        }

        public ValueTask RunAsync(Func<CancellationToken, ValueTask> action, CancellationToken ct = default) {
            ArgumentNullException.ThrowIfNull(action);
            return RunAsync(async token => {
                await action(token);
                return true;
            }, ct).AsVoidValueTask();
        }

        public ValueTask<T> RunAsync<T>(Func<CancellationToken, ValueTask<T>> func, CancellationToken ct = default) {
            ArgumentNullException.ThrowIfNull(func);
            if (ct.IsCancellationRequested) {
                return ValueTask.FromCanceled<T>(ct);
            }
            if (Volatile.Read(ref disposed) != 0) {
                return ValueTask.FromException<T>(new ObjectDisposedException(nameof(DedicatedThreadLane)));
            }
            var item = new AsyncWorkItem<T>(func, ct);
            if (!channel.Writer.TryWrite(item)) {
                item.Cancel();
                return ValueTask.FromException<T>(new ObjectDisposedException(nameof(DedicatedThreadLane)));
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

        private void RunLoop() {
            using var syncCtx = new DedicatedLaneSyncContext();
            var prevCtx = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncCtx);
            using (ThreadGuard.EnterDedicatedLane(Id)) {
                var reader = channel.Reader;
                var disposeToken = disposeCts.Token;
                try {
                    while (reader.WaitToReadAsync(disposeToken).AsTask().GetAwaiter().GetResult()) {
                        while (reader.TryRead(out var item)) {
                            if (disposeToken.IsCancellationRequested) {
                                item.Cancel();
                                break;
                            }
                            var exec = item.ExecuteAsync();
                            if (!exec.IsCompleted) {
                                syncCtx.PumpUntilCompleted(exec.AsTask());
                            } else {
                                exec.GetAwaiter().GetResult();
                            }
                        }
                    }
                } catch (OperationCanceledException) {
                    // Normal shutdown.
                } finally {
                    while (reader.TryRead(out var remaining)) {
                        remaining.Cancel();
                    }
                    SynchronizationContext.SetSynchronizationContext(prevCtx);
                }
            }
        }

        /// <summary>
        /// Single-threaded <see cref="SynchronizationContext"/> that pumps async continuations
        /// on the dedicated OS thread so async work items complete sequentially without losing
        /// thread affinity or overlapping with subsequent channel items.
        /// </summary>
        private sealed class DedicatedLaneSyncContext : SynchronizationContext, IDisposable {
            private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> queue = new();
            private readonly AutoResetEvent signal = new AutoResetEvent(false);

            public override void Post(SendOrPostCallback d, object? state) {
                queue.Enqueue((d, state));
                signal.Set();
            }

            public override void Send(SendOrPostCallback d, object? state) => d(state);

            public void Wake() => signal.Set();

            public void PumpUntilCompleted(Task task) {
                _ = task.ContinueWith(
                    static (_, state) => ((DedicatedLaneSyncContext)state!).Wake(),
                    this,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);

                while (!task.IsCompleted) {
                    while (queue.TryDequeue(out var work)) {
                        work.Callback(work.State);
                    }
                    if (!task.IsCompleted) {
                        signal.WaitOne();
                    }
                }
                while (queue.TryDequeue(out var remaining)) {
                    remaining.Callback(remaining.State);
                }
                task.GetAwaiter().GetResult();
            }

            public void Dispose() => signal.Dispose();
        }

        public void Dispose() => Dispose(TimeSpan.FromSeconds(5));

        internal void Dispose(TimeSpan drainTimeout) {
            if (Interlocked.Exchange(ref disposed, 1) != 0) {
                return;
            }
            channel.Writer.TryComplete();
            disposeCts.Cancel();
            bool joined = Thread.CurrentThread == workerThread
                || !workerThread.IsAlive
                || workerThread.Join(drainTimeout);
            if (joined) {
                disposeCts.Dispose();
            }
        }

        public ValueTask DisposeAsync() {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    internal static class ValueTaskExtensions {
        public static ValueTask AsVoidValueTask<T>(this ValueTask<T> task) {
            if (task.IsCompletedSuccessfully) {
                _ = task.Result;
                return ValueTask.CompletedTask;
            }
            return new ValueTask(task.AsTask());
        }
    }
}
