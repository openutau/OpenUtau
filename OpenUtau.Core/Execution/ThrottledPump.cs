using System;
using System.Threading.Tasks;
using Serilog;

namespace OpenUtau.Core.Execution {
    /// <summary>
    /// Coalesces rapid invalidation/refresh requests into at most one delivery
    /// per <see cref="minIntervalMs"/> window without holding a thread-pool thread
    /// between deliveries.
    /// </summary>
    public sealed class ThrottledPump {
        private readonly int minIntervalMs;
        private readonly Func<Task> deliverAsync;
        private readonly string errorMessage;
        private readonly object lockObj = new object();
        private bool pumpRunning;
        private bool dirty;
        // -minIntervalMs so the very first request delivers immediately.
        private long lastDeliver;

        public ThrottledPump(int minIntervalMs, Func<Task> deliverAsync, string errorMessage = "Failed in throttled pump delivery.") {
            this.minIntervalMs = Math.Max(0, minIntervalMs);
            this.deliverAsync = deliverAsync ?? throw new ArgumentNullException(nameof(deliverAsync));
            this.errorMessage = errorMessage;
            lastDeliver = -this.minIntervalMs;
        }

        public void Request() {
            bool start = false;
            lock (lockObj) {
                dirty = true;
                if (!pumpRunning) {
                    pumpRunning = true;
                    start = true;
                }
            }
            if (start) {
                _ = PumpAsync();
            }
        }

        private async Task PumpAsync() {
            await Task.Yield();
            bool cleared = false;
            try {
                while (true) {
                    long waitMs;
                    lock (lockObj) {
                        waitMs = lastDeliver + minIntervalMs - Environment.TickCount64;
                    }
                    if (waitMs > 0) {
                        await Task.Delay((int)waitMs).ConfigureAwait(false);
                    }
                    lock (lockObj) {
                        if (!dirty) {
                            pumpRunning = false;
                            cleared = true;
                            return;
                        }
                        dirty = false;
                        lastDeliver = Environment.TickCount64;
                    }
                    try {
                        await deliverAsync().ConfigureAwait(false);
                    } catch (OperationCanceledException) {
                        // Normal shutdown.
                    } catch (ObjectDisposedException) {
                        // Normal shutdown (e.g. UiLane disposed during exit).
                    } catch (Exception e) {
                        Log.Error(e, errorMessage);
                    }
                }
            } finally {
                if (!cleared) {
                    lock (lockObj) {
                        pumpRunning = false;
                    }
                }
            }
        }
    }
}
