using System;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace OpenUtau.Core.Execution {
    /// <summary>
    /// Internal queued work unit shared by channel-backed lanes.
    /// </summary>
    internal abstract class WorkItem {
        public abstract void ExecuteSync();
        public abstract ValueTask ExecuteAsync();
        public abstract void Cancel();
    }

    internal sealed class FireAndForgetWorkItem : WorkItem {
        private readonly Action action;
        private readonly WorkLaneId laneId;

        public FireAndForgetWorkItem(Action action, WorkLaneId laneId) {
            this.action = action;
            this.laneId = laneId;
        }

        public override void ExecuteSync() {
            try {
                action();
            } catch (OperationCanceledException) {
                // Cancellation is normal control flow.
            } catch (Exception e) {
                Log.Error(e, "Unhandled exception on work lane {Lane}", laneId);
            }
        }

        public override ValueTask ExecuteAsync() {
            ExecuteSync();
            return ValueTask.CompletedTask;
        }

        public override void Cancel() {
            // Fire-and-forget; nobody is awaiting.
        }
    }

    internal sealed class SyncWorkItem<T> : WorkItem {
        private readonly Func<T> func;
        private readonly TaskCompletionSource<T> tcs;
        private readonly CancellationToken ct;
        private readonly CancellationTokenRegistration ctr;

        public SyncWorkItem(Func<T> func, CancellationToken ct) {
            this.func = func;
            this.ct = ct;
            tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (ct.CanBeCanceled) {
                ctr = ct.Register(static state => {
                    var self = (SyncWorkItem<T>)state!;
                    self.tcs.TrySetCanceled(self.ct);
                }, this);
            }
        }

        public ValueTask<T> Task => new ValueTask<T>(tcs.Task);

        public override void ExecuteSync() {
            try {
                if (ct.IsCancellationRequested || tcs.Task.IsCompleted) {
                    tcs.TrySetCanceled(ct);
                    return;
                }
                var result = func();
                tcs.TrySetResult(result);
            } catch (OperationCanceledException oce) {
                tcs.TrySetCanceled(oce.CancellationToken.CanBeCanceled ? oce.CancellationToken : ct);
            } catch (Exception e) {
                tcs.TrySetException(e);
            } finally {
                ctr.Dispose();
            }
        }

        public override ValueTask ExecuteAsync() {
            ExecuteSync();
            return ValueTask.CompletedTask;
        }

        public override void Cancel() {
            ctr.Dispose();
            tcs.TrySetCanceled();
        }
    }

    internal sealed class AsyncWorkItem<T> : WorkItem {
        private readonly Func<CancellationToken, ValueTask<T>> func;
        private readonly TaskCompletionSource<T> tcs;
        private readonly CancellationToken ct;
        private readonly CancellationTokenRegistration ctr;

        public AsyncWorkItem(Func<CancellationToken, ValueTask<T>> func, CancellationToken ct) {
            this.func = func;
            this.ct = ct;
            tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (ct.CanBeCanceled) {
                ctr = ct.Register(static state => {
                    var self = (AsyncWorkItem<T>)state!;
                    self.tcs.TrySetCanceled(self.ct);
                }, this);
            }
        }

        public ValueTask<T> Task => new ValueTask<T>(tcs.Task);

        public override void ExecuteSync() {
            if (ct.IsCancellationRequested || tcs.Task.IsCompleted) {
                ctr.Dispose();
                tcs.TrySetCanceled(ct);
                return;
            }
            ValueTask<T> vt;
            try {
                vt = func(ct);
            } catch (OperationCanceledException oce) {
                ctr.Dispose();
                tcs.TrySetCanceled(oce.CancellationToken.CanBeCanceled ? oce.CancellationToken : ct);
                return;
            } catch (Exception e) {
                ctr.Dispose();
                tcs.TrySetException(e);
                return;
            }

            if (vt.IsCompleted) {
                CompleteFromValueTask(vt);
            } else {
                _ = AwaitAndCompleteAsync(vt);
            }
        }

        public override async ValueTask ExecuteAsync() {
            try {
                if (ct.IsCancellationRequested || tcs.Task.IsCompleted) {
                    tcs.TrySetCanceled(ct);
                    return;
                }
                var result = await func(ct);
                tcs.TrySetResult(result);
            } catch (OperationCanceledException oce) {
                tcs.TrySetCanceled(oce.CancellationToken.CanBeCanceled ? oce.CancellationToken : ct);
            } catch (Exception e) {
                tcs.TrySetException(e);
            } finally {
                ctr.Dispose();
            }
        }

        private void CompleteFromValueTask(ValueTask<T> vt) {
            try {
                tcs.TrySetResult(vt.GetAwaiter().GetResult());
            } catch (OperationCanceledException oce) {
                tcs.TrySetCanceled(oce.CancellationToken.CanBeCanceled ? oce.CancellationToken : ct);
            } catch (Exception e) {
                tcs.TrySetException(e);
            } finally {
                ctr.Dispose();
            }
        }

        private async Task AwaitAndCompleteAsync(ValueTask<T> vt) {
            try {
                var result = await vt.ConfigureAwait(false);
                tcs.TrySetResult(result);
            } catch (OperationCanceledException oce) {
                tcs.TrySetCanceled(oce.CancellationToken.CanBeCanceled ? oce.CancellationToken : ct);
            } catch (Exception e) {
                tcs.TrySetException(e);
            } finally {
                ctr.Dispose();
            }
        }

        public override void Cancel() {
            ctr.Dispose();
            tcs.TrySetCanceled();
        }
    }
}
