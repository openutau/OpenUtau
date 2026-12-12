using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Render {
    /// <summary>
    /// The UI-thread read seam for render-derived data: one immutable
    /// <see cref="RenderProjection"/> per part, built from the document's
    /// current phrases and the planner's content-keyed pcm store. Projections
    /// are cached until invalidated, and observers are delivered coalesced to a
    /// repaint rate instead of one notification per phrase.
    ///
    /// UI thread only: projections read the document. Render-pass and playback
    /// invalidations are marshalled here through the command path.
    /// </summary>
    public sealed class RenderView : SingletonBase<RenderView> {
        // A delivery interval, not a timestamp: it is fine as an int, and adding
        // it to a long timestamp promotes it to long.
        const int MinIntervalMs = 16; // at most 60 Hz delivery

        // Timestamps must come from a clock that cannot wrap within any
        // realistic timeframe. Environment.TickCount is a signed 32-bit
        // millisecond counter since boot: it turns negative after 2^31 ms
        // (~24.9 days of uptime) on every platform, and a deadline compared
        // against it then stays unreachable for days. TickCount64 is the
        // monotonic 64-bit counter. See
        // https://github.com/openutau/OpenUtau/issues/2605
        //
        // clockOffsetMs shifts the timebase for tests only. The source stays the
        // same 64-bit counter throughout, so no 32-bit reading can sneak back in
        // through a swapped clock.
        private long clockOffsetMs;

        private long ClockMs() => Environment.TickCount64 + Volatile.Read(ref clockOffsetMs);

        private readonly object lockObj = new object();
        private readonly Dictionary<UPart, RenderProjection> projections =
            new Dictionary<UPart, RenderProjection>();
        private readonly List<Action<RenderProjection>> observers =
            new List<Action<RenderProjection>>();
        private MixPlanner plannerForTest;
        private Task pump = null;
        private bool dirty;
        // Null until the first delivery, which is then immediate. A negative
        // sentinel such as -MinIntervalMs cannot be used: it only means "long
        // ago" for a clock that is guaranteed non-negative, and it also breaks
        // the plain delta idiom (now - last > interval is false while both are
        // negative and far apart).
        private long? lastDeliverMs;
        private long revision;

        private MixPlanner Planner => plannerForTest ?? PlaybackManager.Inst.MixPlanner;

        internal void SetPlannerForTest(MixPlanner planner) {
            plannerForTest = planner;
        }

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
        internal void SetClockOffsetForTest(long ms, bool resetMark = true) {
            lock (lockObj) {
                Volatile.Write(ref clockOffsetMs, ms);
                if (resetMark) {
                    lastDeliverMs = null;
                }
                Monitor.PulseAll(lockObj);
            }
        }

        /// <summary>
        /// The part's current projection, cached until the next invalidation.
        /// </summary>
        public RenderProjection Current(UPart part) {
            ThreadGuard.AssertUi();
            if (!projections.TryGetValue(part, out var projection)) {
                projection = Build(part);
                projections[part] = projection;
            }
            return projection;
        }

        /// <summary>
        /// Delivers each part's fresh projection after invalidations, coalesced
        /// to at most one delivery per interval, on the UI thread.
        /// </summary>
        public IDisposable Observe(Action<RenderProjection> onChange) {
            ThreadGuard.AssertUi();
            lock (lockObj) {
                observers.Add(onChange);
            }
            return new Unsubscriber(this, onChange);
        }

        /// <summary>
        /// Drops every cached projection. Project load replaces the part objects
        /// wholesale, so the old projections would leak.
        /// </summary>
        public void ForgetAll() {
            ThreadGuard.AssertUi();
            projections.Clear();
        }

        /// <summary>
        /// Marks every cached projection stale and schedules a coalesced
        /// delivery.
        /// </summary>
        public void InvalidateAll() {
            ThreadGuard.AssertUi();
            Task start = null;
            lock (lockObj) {
                dirty = true;
                if (pump == null || pump.IsCompleted) {
                    pump = new Task(Pump);
                    start = pump;
                }
            }
            start?.Start(TaskScheduler.Default);
        }

        // ==================== internals ====================

        private RenderProjection Build(UPart part) {
            if (part is UWavePart) {
                // Wave parts carry no phrases; the whole file is one placement
                // under hash 0 whose geometry comes from the store.
                if (Planner.TryGetPhrasePcm(part, 0, out var wave)) {
                    var view = new PhraseView(0,
                        new PhraseLayout(wave.posMs, wave.posMs + wave.durMs, 0, wave.durMs), true);
                    return new RenderProjection(part, ++revision, new[] { view }, true);
                }
                return new RenderProjection(part, ++revision, Array.Empty<PhraseView>(), false);
            }
            var phrases = ((UVoicePart)part).renderPhrases;
            var views = new PhraseView[phrases.Count];
            bool ready = phrases.Count > 0;
            for (int i = 0; i < phrases.Count; ++i) {
                var phrase = phrases[i];
                bool rendered = Planner.TryGetPhrasePcm(part, phrase.hash, out _);
                if (!rendered) {
                    ready = false;
                }
                views[i] = new PhraseView(phrase.hash, phrase.Layout, rendered);
            }
            return new RenderProjection(part, ++revision, views, ready);
        }

        private void Pump() {
            while (true) {
                lock (lockObj) {
                    // Every value in this gate is a long timestamp: mixing the
                    // 64-bit clock with an int one would compile silently and
                    // put the wraparound bug straight back.
                    //
                    // Clock and deadline are re-read on every pass, so the wait
                    // is bounded only by the interval since the last delivery,
                    // and a deadline from a previous timebase cannot hold the
                    // pump once that timebase has moved.
                    while (true) {
                        var now = ClockMs();
                        var deadline = lastDeliverMs is long last
                            ? Math.Max(last + MinIntervalMs, now)
                            : now;
                        if (now >= deadline) {
                            break;
                        }
                        Monitor.Wait(lockObj, 10);
                    }
                    if (!dirty) {
                        // Nothing was invalidated in time: the pump retires.
                        pump = null;
                        return;
                    }
                    dirty = false;
                    lastDeliverMs = ClockMs();
                }
                Deliver();
            }
        }

        // Deliver reads the document: it must run on the UI thread. Test hosts
        // without a scheduler run it inline.
        private void Deliver() {
            var scheduler = DocManager.Inst.MainScheduler;
            if (scheduler != null && TaskScheduler.Current != scheduler) {
                Task.Factory.StartNew(
                    _ => DoDeliver(), null, CancellationToken.None, TaskCreationOptions.None, scheduler);
            } else {
                DoDeliver();
            }
        }

        private void DoDeliver() {
            var changed = new List<RenderProjection>();
            foreach (var part in projections.Keys.ToList()) {
                var projection = Build(part);
                projections[part] = projection;
                changed.Add(projection);
            }
            List<Action<RenderProjection>> snapshot;
            lock (lockObj) {
                snapshot = observers.ToList();
            }
            for (int p = 0; p < changed.Count; ++p) {
                for (int o = 0; o < snapshot.Count; ++o) {
                    snapshot[o](changed[p]);
                }
            }
            // An invalidation that landed while delivering just sets dirty under
            // the lock; the pump loop's next iteration picks it up.
        }

        private sealed class Unsubscriber : IDisposable {
            private readonly RenderView view;
            private readonly Action<RenderProjection> onChange;

            public Unsubscriber(RenderView view, Action<RenderProjection> onChange) {
                this.view = view;
                this.onChange = onChange;
            }

            public void Dispose() {
                lock (view.lockObj) {
                    view.observers.Remove(onChange);
                }
            }
        }
    }
}
