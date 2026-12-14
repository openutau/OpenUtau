using System;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.WorkGraph;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Pipeline;
using OpenUtau.Core.Render;
using Serilog;

namespace OpenUtau.Core.Execution {
    /// <summary>
    /// Explicit per-project runtime container replacing process-wide singletons.
    /// Owns execution lanes and session-scoped stores so tests and future
    /// multi-document hosts can run completely isolated in parallel.
    /// </summary>
    public sealed class ProjectSession : IDisposable, IAsyncDisposable {
        private long stateVersion;
        private int disposed;

        public Guid Id { get; } = Guid.NewGuid();
        public WorkLanes Lanes { get; }
        public DocStore DocStore { get; }
        public WorkGraphEngine WorkGraph { get; }
        public SingerSnapshotStore Singers { get; }
        public DocumentSnapshotStore Snapshots { get; }
        public RenderView RenderView { get; }

        /// <summary>
        /// Monotonic version bumped whenever Core publishes new state
        /// (document commits, work graph results, asset loads).
        /// </summary>
        public long StateVersion => Volatile.Read(ref stateVersion);

        /// <summary>
        /// UI-agnostic signal emitted when Core state changes.
        /// Subscribers (e.g. Avalonia UI) pull snapshots and coalesce repaints
        /// at their own frame rate.
        /// </summary>
        public event Action<long>? StateChanged;

        public ProjectSession(WorkLanesOptions? laneOptions = null) {
            Lanes = new WorkLanes(laneOptions);
            DocStore = new DocStore(this);
            WorkGraph = new WorkGraphEngine(this);
            Singers = new SingerSnapshotStore();
            Snapshots = new DocumentSnapshotStore();
            RenderView = new RenderView();
        }

        public static ProjectSession CreateForTest(
                int cpuRenderConcurrency = 2,
                int inferenceConcurrency = 1,
                int ioConcurrency = 2) {
            return new ProjectSession(new WorkLanesOptions {
                CpuRenderConcurrency = cpuRenderConcurrency,
                InferenceConcurrency = inferenceConcurrency,
                IoConcurrency = ioConcurrency,
                NamePrefix = "OpenUtau.Test",
            });
        }

        internal long NextStateVersion() => Interlocked.Increment(ref stateVersion);

        internal void EmitStateChanged(long version) {
            var handlers = StateChanged;
            if (handlers != null) {
                foreach (Action<long> handler in handlers.GetInvocationList()) {
                    try {
                        handler(version);
                    } catch (Exception e) {
                        Log.Error(e, "Unhandled exception in ProjectSession.StateChanged subscriber");
                    }
                }
            }
        }

        public long NotifyStateChanged() {
            long version = NextStateVersion();
            EmitStateChanged(version);
            return version;
        }

        public void Dispose() {
            if (Interlocked.Exchange(ref disposed, 1) != 0) {
                return;
            }
            StateChanged = null;
            WorkGraph.Dispose();
            Lanes.Dispose();
        }

        public async ValueTask DisposeAsync() {
            if (Interlocked.Exchange(ref disposed, 1) != 0) {
                return;
            }
            StateChanged = null;
            WorkGraph.Dispose();
            await Lanes.DisposeAsync().ConfigureAwait(false);
        }
    }
}
