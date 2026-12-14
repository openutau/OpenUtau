using System;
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
        private readonly Task[] workers;
        private int disposed;

        public WorkLaneId Id { get; }
        public int MaxConcurrency { get; }

        public BoundedPoolLane(WorkLaneId id, int maxConcurrency) {
            if (maxConcurrency < 1) {
                throw new ArgumentOutOfRangeException(nameof(maxConcurrency), "Concurrency must be at least 1.");
            }
            Id = id;
            MaxConcurrency = maxConcurrency;
            channel = Channel.CreateUnbounded<WorkItem>(new UnboundedChannelOptions {
                SingleReader = maxConcurrency == 1,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
            });
            workers = new Task[maxConcurrency];
            for (int i = 0; i < maxConcurrency; i++) {
                workers[i] = Task.Run(WorkerLoopAsync);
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

        private async Task WorkerLoopAsync() {
            var reader = channel.Reader;
            try {
                while (await reader.WaitToReadAsync(disposeCts.Token).ConfigureAwait(false)) {
                    while (reader.TryRead(out var item)) {
                        if (disposeCts.IsCancellationRequested) {
                            item.Cancel();
                            break;
                        }
                        using (ThreadGuard.EnterPooledLane(Id)) {
                            await item.ExecuteAsync().ConfigureAwait(false);
                        }
                    }
                }
            } catch (OperationCanceledException) {
                // Normal shutdown.
            } finally {
                while (reader.TryRead(out var remaining)) {
                    remaining.Cancel();
                }
            }
        }

        public void Dispose() {
            if (Interlocked.Exchange(ref disposed, 1) != 0) {
                return;
            }
            channel.Writer.TryComplete();
            disposeCts.Cancel();
            try {
                Task.WhenAll(workers).Wait(TimeSpan.FromSeconds(5));
            } catch {
                // Best-effort drain during synchronous disposal.
            } finally {
                disposeCts.Dispose();
            }
        }

        public async ValueTask DisposeAsync() {
            if (Interlocked.Exchange(ref disposed, 1) != 0) {
                return;
            }
            channel.Writer.TryComplete();
            disposeCts.Cancel();
            try {
                await Task.WhenAll(workers).ConfigureAwait(false);
            } catch {
                // Workers swallow OperationCanceledException, but guard against unexpected faults.
            } finally {
                disposeCts.Dispose();
            }
        }
    }
}
