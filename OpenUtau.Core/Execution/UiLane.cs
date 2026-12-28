using System;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace OpenUtau.Core.Execution {
    /// <summary>
    /// Execution lane for the UI thread. Uses an injected UI poster (e.g. Avalonia's
    /// <c>Dispatcher.UIThread.Post</c>) so <c>OpenUtau.Core</c> stays UI-framework agnostic.
    /// In headless/test hosts where no UI poster is configured, work executes inline.
    /// </summary>
    public sealed class UiLane : IWorkLane {
        private Thread? uiThread;
        private Action<Action>? postToUi;
        private int disposed;

        public WorkLaneId Id => WorkLaneId.Ui;
        public int MaxConcurrency => 1;

        public void Configure(Thread? uiThread, Action<Action>? postToUi) {
            Volatile.Write(ref this.uiThread, uiThread);
            Volatile.Write(ref this.postToUi, postToUi);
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
                return ValueTask.FromException<T>(new ObjectDisposedException(nameof(UiLane)));
            }

            var poster = Volatile.Read(ref postToUi);
            var thread = Volatile.Read(ref uiThread);
            if ((poster == null && ThreadGuard.IsOnLane(WorkLaneId.Ui)) ||
                    (thread != null && Thread.CurrentThread == thread)) {
                try {
                    return ValueTask.FromResult(func());
                } catch (OperationCanceledException oce) {
                    return ValueTask.FromCanceled<T>(oce.CancellationToken.CanBeCanceled ? oce.CancellationToken : ct);
                } catch (Exception e) {
                    return ValueTask.FromException<T>(e);
                }
            }

            var item = new SyncWorkItem<T>(func, ct);
            Dispatch(poster, item.ExecuteSync);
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
                return ValueTask.FromException<T>(new ObjectDisposedException(nameof(UiLane)));
            }

            var poster = Volatile.Read(ref postToUi);
            var thread = Volatile.Read(ref uiThread);
            if ((poster == null && ThreadGuard.IsOnLane(WorkLaneId.Ui)) ||
                    (thread != null && Thread.CurrentThread == thread)) {
                try {
                    return func(ct);
                } catch (OperationCanceledException oce) {
                    return ValueTask.FromCanceled<T>(oce.CancellationToken.CanBeCanceled ? oce.CancellationToken : ct);
                } catch (Exception e) {
                    return ValueTask.FromException<T>(e);
                }
            }

            var item = new AsyncWorkItem<T>(func, ct);
            Dispatch(poster, item.ExecuteSync);
            return item.Task;
        }

        public bool TryPost(Action action) {
            ArgumentNullException.ThrowIfNull(action);
            if (Volatile.Read(ref disposed) != 0) {
                return false;
            }
            var poster = Volatile.Read(ref postToUi);
            if (poster != null) {
                poster(() => SafeInvoke(action));
            } else if (ThreadGuard.IsOnLane(WorkLaneId.Ui)) {
                SafeInvoke(action);
            } else {
                // Headless/test host called from a background lane: hop off the lane
                // without flowing AsyncLocal so UI-affine code passes ThreadGuard.AssertUi().
                ThreadPool.UnsafeQueueUserWorkItem(static state => SafeInvoke((Action)state!), action, preferLocal: false);
            }
            return true;
        }

        private static void Dispatch(Action<Action>? poster, Action work) {
            if (poster != null) {
                poster(work);
            } else {
                ThreadPool.UnsafeQueueUserWorkItem(static state => ((Action)state!)(), work, preferLocal: false);
            }
        }

        private static void SafeInvoke(Action action) {
            try {
                action();
            } catch (OperationCanceledException) {
                // Cancellation is normal control flow.
            } catch (Exception e) {
                Log.Error(e, "Unhandled exception on UI work lane");
            }
        }

        public void Dispose() {
            Interlocked.Exchange(ref disposed, 1);
        }

        public ValueTask DisposeAsync() {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
