using System;
using System.Threading;
using OpenUtau.Core.Render;
using Xunit;

namespace OpenUtau.Core {
    [Collection(RenderSingletonCollection.Name)]
    public class WaveformRefreshTest : IDisposable {
        int posts;

        public WaveformRefreshTest() {
            posts = 0;
            DocManager.Inst.CommandSink = cmd => {
                if (cmd is WaveformReadyNotification) {
                    Interlocked.Increment(ref posts);
                }
            };
            // Let a pump left over from an earlier test in the collection retire.
            Thread.Sleep(300);
        }

        public void Dispose() => DocManager.Inst.CommandSink = null;

        static bool WaitUntil(Func<bool> condition, int timeoutMs) {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (!condition()) {
                if (Environment.TickCount64 > deadline) {
                    return false;
                }
                Thread.Sleep(10);
            }
            return true;
        }

        [Fact]
        public void CoalescesBurstsAndPostsPromptly() {
            var baseline = posts;
            for (int i = 0; i < 50; ++i) {
                WaveformRefresh.Request();
            }
            Assert.True(WaitUntil(() => posts >= baseline + 1, 2000), "first post did not arrive");
            Thread.Sleep(300); // the burst window has passed; the pump retires
            var afterBurst = posts;
            Assert.InRange(afterBurst, baseline + 1, baseline + 3);

            // A single later request must still be posted promptly.
            WaveformRefresh.Request();
            Assert.True(WaitUntil(() => posts > afterBurst, 2000), "follow-up post did not arrive");
        }

        [Fact]
        public void PostsWhenUptimeIsPastTheInt32Boundary() {
            // A machine up for more than 2^31 ms: the 32-bit counter this pump
            // used to read is negative there. The old gate turned its "post
            // immediately" sentinel into a deadline of 0 and then waited for the
            // counter to climb back, so the first pump of a process never posted.
            var offset = TestUptime.PastBoundary();
            Assert.True(TestUptime.NegativeAsInt32(offset),
                "test premise: the clock must sit where a 32-bit tick counter is negative");
            WaveformRefresh.SetClockOffsetForTest(offset);
            try {
                var baseline = posts;
                WaveformRefresh.Request();
                Assert.True(WaitUntil(() => posts >= baseline + 1, 2000),
                    "the pump did not post at an uptime past the 32-bit boundary");
            } finally {
                WaveformRefresh.SetClockOffsetForTest(0);
            }
        }

        [Fact]
        public void PostsAfterTheClockCrossesTheBoundaryWhileIdle() {
            // The pump retires when nothing is requested, so an idle period
            // spanning the wrap leaves a mark from before it. The old gate then
            // waited on that mark as if it were still in the future, and the
            // stuck pump blocked every replacement for the process lifetime.
            // resetMark: false is what a real wrap does: the clock moves, the
            // mark does not.
            var offset = TestUptime.JustBeforeBoundary();
            Assert.False(TestUptime.NegativeAsInt32(offset),
                "test premise: the clock must start where a 32-bit tick counter is positive");
            WaveformRefresh.SetClockOffsetForTest(offset);
            try {
                var baseline = posts;
                WaveformRefresh.Request();
                Assert.True(WaitUntil(() => posts >= baseline + 1, 2000), "first post did not arrive");
                Thread.Sleep(300); // the pump retires: the idle period spans the wrap
                offset += 120_000;
                WaveformRefresh.SetClockOffsetForTest(offset, resetMark: false);
                Assert.True(TestUptime.NegativeAsInt32(offset),
                    "test premise: the clock must have crossed into the negative range");
                var afterIdle = posts;
                WaveformRefresh.Request();
                Assert.True(WaitUntil(() => posts > afterIdle, 2000),
                    "the pump did not post after the clock crossed the 32-bit boundary while idle");
            } finally {
                WaveformRefresh.SetClockOffsetForTest(0);
            }
        }
    }
}
