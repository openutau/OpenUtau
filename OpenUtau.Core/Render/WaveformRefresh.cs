using System;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtau.Core.Render {
    /// <summary>
    /// Coalesced waveform refresh. Render completions call <see cref="Request"/>;
    /// a single pump task posts at most one <see cref="WaveformReadyNotification"/>
    /// per throttle window, so a 200-phrase pass repaints at ~10 Hz instead of
    /// allocating one task per phrase and posting 200 repaints.
    /// </summary>
    public static class WaveformRefresh {
        // A throttle interval, not a timestamp: int is fine, and adding it to a
        // long timestamp promotes it to long.
        const int ThrottleMs = 100;

        // Timestamps must come from a clock that cannot wrap within any
        // realistic timeframe. Environment.TickCount is a signed 32-bit
        // millisecond counter since boot: it turns negative after 2^31 ms
        // (~24.9 days of uptime) on every platform, and a deadline compared
        // against it then stays unreachable for days. TickCount64 is the
        // monotonic 64-bit counter. See
        // https://github.com/openutau/OpenUtau/issues/2605
        //
        // clockOffsetMs shifts the timebase for tests only. The source stays
        // the same 64-bit counter throughout, so no 32-bit reading can sneak
        // back in through a swapped clock.
        static long clockOffsetMs;

        static readonly object Lock = new object();
        static Task pump = null;
        static bool dirty;
        // Null until the first post, which is then immediate. A negative
        // sentinel such as -ThrottleMs cannot be used: it only means "long
        // ago" for a clock that is guaranteed non-negative, and it also breaks
        // the plain delta idiom (now - last > interval is false while both are
        // negative and far apart).
        static long? lastPostMs;

        static long ClockMs() => Environment.TickCount64 + Volatile.Read(ref clockOffsetMs);

        /// <summary>
        /// Shifts the pump's clock by ms (0 restores it) so a test can run the
        /// pump at an uptime past 2^31 ms, where the 32-bit counter this class
        /// used to read is negative.
        /// <para>
        /// A real clock crossing that boundary does not reset anything, so a test
        /// that wants to model it passes resetMark: false and keeps the mark the
        /// pump recorded on the old timebase. Tests that are finished must reset
        /// with the default: leaving a mark from a far-future timebase behind
        /// would stall the next pump exactly the way the bug this replaced did.
        /// </para>
        /// </summary>
        internal static void SetClockOffsetForTest(long ms, bool resetMark = true) {
            lock (Lock) {
                Volatile.Write(ref clockOffsetMs, ms);
                if (resetMark) {
                    lastPostMs = null;
                }
                Monitor.PulseAll(Lock);
            }
        }

        /// <summary>Call from a render thread when a phrase's PCM has been published.</summary>
        public static void Request() {
            Task start = null;
            lock (Lock) {
                dirty = true;
                if (pump == null || pump.IsCompleted) {
                    pump = new Task(Pump);
                    start = pump;
                }
            }
            start?.Start(TaskScheduler.Default);
        }

        static void Pump() {
            while (true) {
                lock (Lock) {
                    // Post as soon as the throttle window after the last post has
                    // elapsed; requests arriving in the meantime merge into it.
                    // Every value in this gate is a long timestamp: mixing the
                    // 64-bit clock with an int one would compile silently and
                    // put the wraparound bug straight back.
                    //
                    // Clock and deadline are re-read on every pass, so the wait
                    // is bounded only by the throttle window since the last
                    // post, and a deadline from a previous timebase cannot hold
                    // the pump once that timebase has moved.
                    while (true) {
                        var now = ClockMs();
                        var deadline = lastPostMs is long last
                            ? Math.Max(last + ThrottleMs, now)
                            : now;
                        if (now >= deadline) {
                            break;
                        }
                        Monitor.Wait(Lock, 10);
                    }
                    if (!dirty) {
                        // Nothing was requested in time: the pump retires.
                        pump = null;
                        return;
                    }
                    dirty = false;
                    lastPostMs = ClockMs();
                }
                DocManager.Inst.ExecuteCmd(new WaveformReadyNotification());
            }
        }
    }
}
