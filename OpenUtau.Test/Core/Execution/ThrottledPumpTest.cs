using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace OpenUtau.Core.Execution.Tests {
    public class ThrottledPumpTest {
        [Fact]
        public async Task CoalescesBurstAndDeliversFollowUp() {
            var ct = TestContext.Current.CancellationToken;
            int deliveries = 0;
            var firstDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource? followUpDelivered = null;

            var pump = new ThrottledPump(30, () => {
                int count = Interlocked.Increment(ref deliveries);
                if (count == 1) {
                    firstDelivered.TrySetResult();
                }
                Volatile.Read(ref followUpDelivered)?.TrySetResult();
                return Task.CompletedTask;
            });

            for (int i = 0; i < 20; i++) {
                pump.Request();
            }

            await firstDelivered.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
            await Task.Delay(80, ct);
            Assert.InRange(Volatile.Read(ref deliveries), 1, 2);

            int beforeFollowUp = Volatile.Read(ref deliveries);
            var followUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref followUpDelivered, followUp);
            pump.Request();
            await followUp.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
            Assert.True(Volatile.Read(ref deliveries) > beforeFollowUp);
        }

        [Fact]
        public async Task RecoversAfterDeliveryExceptionAndIgnoresDisposed() {
            var ct = TestContext.Current.CancellationToken;
            int attempts = 0;
            var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var pump = new ThrottledPump(10, () => {
                int n = Interlocked.Increment(ref attempts);
                if (n == 1) {
                    throw new InvalidOperationException("transient error");
                }
                if (n == 2) {
                    throw new ObjectDisposedException("UiLane");
                }
                recovered.TrySetResult();
                return Task.CompletedTask;
            });

            pump.Request();
            await Task.Delay(50, ct);
            pump.Request();
            await Task.Delay(50, ct);
            pump.Request();

            await recovered.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
            Assert.Equal(3, Volatile.Read(ref attempts));
        }
    }
}
