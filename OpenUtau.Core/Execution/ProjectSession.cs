using System;
using System.Collections.Generic;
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
        private long phraseGeneration;
        private int disposed;
        private readonly object waitLock = new object();
        private readonly List<(long AfterVersion, TaskCompletionSource<long> Tcs)> stateWaiters = new();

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

        internal long NextPhraseGeneration() => Interlocked.Increment(ref phraseGeneration);

        internal void EmitStateChanged(long version) {
            List<TaskCompletionSource<long>>? toComplete = null;
            lock (waitLock) {
                for (int i = stateWaiters.Count - 1; i >= 0; i--) {
                    if (version > stateWaiters[i].AfterVersion) {
                        toComplete ??= new List<TaskCompletionSource<long>>();
                        toComplete.Add(stateWaiters[i].Tcs);
                        stateWaiters.RemoveAt(i);
                    }
                }
            }
            if (toComplete != null) {
                for (int i = 0; i < toComplete.Count; i++) {
                    toComplete[i].TrySetResult(version);
                }
            }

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

        /// <summary>
        /// Coroutine-friendly waiter that resolves as soon as <see cref="StateVersion"/>
        /// exceeds <paramref name="afterVersion"/>. Returns synchronously without allocating
        /// when a newer version has already been published.
        /// </summary>
        public ValueTask<long> WaitForStateChangeAsync(long afterVersion, CancellationToken ct = default) {
            long current = Volatile.Read(ref stateVersion);
            if (current > afterVersion) {
                return ValueTask.FromResult(current);
            }
            if (ct.IsCancellationRequested) {
                return ValueTask.FromCanceled<long>(ct);
            }

            TaskCompletionSource<long> tcs;
            lock (waitLock) {
                current = Volatile.Read(ref stateVersion);
                if (current > afterVersion) {
                    return ValueTask.FromResult(current);
                }
                if (Volatile.Read(ref disposed) != 0) {
                    return ValueTask.FromCanceled<long>(new CancellationToken(canceled: true));
                }
                tcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
                stateWaiters.Add((afterVersion, tcs));
            }

            if (ct.CanBeCanceled) {
                return new ValueTask<long>(WaitWithCancellationAsync(tcs, ct));
            }
            return new ValueTask<long>(tcs.Task);
        }

        private async Task<long> WaitWithCancellationAsync(TaskCompletionSource<long> tcs, CancellationToken ct) {
            using var reg = ct.Register(static state => {
                var (self, target, token) = ((ProjectSession, TaskCompletionSource<long>, CancellationToken))state!;
                lock (self.waitLock) {
                    for (int i = self.stateWaiters.Count - 1; i >= 0; i--) {
                        if (ReferenceEquals(self.stateWaiters[i].Tcs, target)) {
                            self.stateWaiters.RemoveAt(i);
                            break;
                        }
                    }
                }
                target.TrySetCanceled(token);
            }, (this, tcs, ct));
            return await tcs.Task.ConfigureAwait(false);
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
            CancelStateWaiters();
            StateChanged = null;
            WorkGraph.Dispose();
            Lanes.Dispose();
        }

        public async ValueTask DisposeAsync() {
            if (Interlocked.Exchange(ref disposed, 1) != 0) {
                return;
            }
            CancelStateWaiters();
            StateChanged = null;
            WorkGraph.Dispose();
            await Lanes.DisposeAsync().ConfigureAwait(false);
        }

        private void CancelStateWaiters() {
            List<TaskCompletionSource<long>> toCancel;
            lock (waitLock) {
                toCancel = new List<TaskCompletionSource<long>>(stateWaiters.Count);
                for (int i = 0; i < stateWaiters.Count; i++) {
                    toCancel.Add(stateWaiters[i].Tcs);
                }
                stateWaiters.Clear();
            }
            for (int i = 0; i < toCancel.Count; i++) {
                toCancel[i].TrySetCanceled();
            }
        }
    }
}
