using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Execution;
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
    public sealed class RenderView {
        public static RenderView Inst => Execution.AppSession.Current.RenderView;

        const int MinIntervalMs = 16; // at most 60 Hz delivery

        private readonly object lockObj = new object();
        private readonly Dictionary<Guid, (bool IsWave, RenderProjection Projection)> projections =
            new Dictionary<Guid, (bool, RenderProjection)>();
        private readonly List<Action<RenderProjection>> observers =
            new List<Action<RenderProjection>>();
        private MixPlanner plannerForTest;
        private readonly ThrottledPump pump;
        private long revision;

        public RenderView() {
            pump = new ThrottledPump(
                MinIntervalMs,
                () => AppSession.Current.Lanes.Ui.RunAsync(DoDeliver).AsTask(),
                "Failed to deliver RenderView projection.");
        }

        private MixPlanner Planner => plannerForTest ?? PlaybackManager.Inst.MixPlanner;

        internal void SetPlannerForTest(MixPlanner planner) {
            plannerForTest = planner;
        }

        /// <summary>
        /// The part's current projection, cached until the next invalidation.
        /// </summary>
        public RenderProjection Current(Guid partId, bool isWave = false) {
            ThreadGuard.AssertUi();
            if (!projections.TryGetValue(partId, out var entry) || entry.IsWave != isWave) {
                var projection = Build(partId, isWave);
                projections[partId] = (isWave, projection);
                return projection;
            }
            return entry.Projection;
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
            pump.Request();
        }

        // ==================== internals ====================

        private RenderProjection Build(Guid partId, bool isWave) {
            if (isWave) {
                // Wave parts carry no phrases; the whole file is one placement
                // under hash 0 whose geometry comes from the store.
                if (Planner.TryGetPhrasePcm(partId, 0, out var wave)) {
                    var view = new PhraseView(0,
                        new PhraseLayout(wave.posMs, wave.posMs + wave.durMs, 0, wave.durMs), true);
                    return new RenderProjection(partId, ++revision, new[] { view }, true);
                }
                return new RenderProjection(partId, ++revision, Array.Empty<PhraseView>(), false);
            }
            var phrases = AppSession.Current.WorkGraph.TryGetRenderPhrases(partId, out var found)
                ? (IReadOnlyList<RenderPhrase>)found
                : Array.Empty<RenderPhrase>();
            var views = new PhraseView[phrases.Count];
            bool ready = phrases.Count > 0;
            for (int i = 0; i < phrases.Count; ++i) {
                var phrase = phrases[i];
                bool rendered = Planner.TryGetPhrasePcm(partId, phrase.hash, out _);
                if (!rendered) {
                    ready = false;
                }
                views[i] = new PhraseView(phrase.hash, phrase.Layout, rendered);
            }
            return new RenderProjection(partId, ++revision, views, ready);
        }

        private void DoDeliver() {
            var changed = new List<RenderProjection>();
            foreach (var (partId, entry) in projections.ToList()) {
                var projection = Build(partId, entry.IsWave);
                projections[partId] = (entry.IsWave, projection);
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
