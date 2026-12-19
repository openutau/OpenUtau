using System;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtau.Core.Execution {
    public sealed class WorkLanesOptions {
        /// <summary>Max concurrent CPU synthesis jobs. Defaults to user render thread preference.</summary>
        public int CpuRenderConcurrency { get; init; } = Math.Max(1, Util.Preferences.Default.NumRenderThreads);

        /// <summary>Max concurrent ONNX/ML inference jobs. Defaults to 1 (serialized gate).</summary>
        public int InferenceConcurrency { get; init; } = 1;

        /// <summary>Max concurrent file/asset I/O jobs. Defaults to 2.</summary>
        public int IoConcurrency { get; init; } = 2;

        /// <summary>Thread name prefix for dedicated threads.</summary>
        public string NamePrefix { get; init; } = "OpenUtau";
    }

    /// <summary>
    /// Owns the named execution lanes for a <see cref="ProjectSession"/>:
    /// <list type="bullet">
    /// <item><see cref="Ui"/> — UI thread (edits, note layout, paint &amp; input)</item>
    /// <item><see cref="DocWorker"/> — single dedicated thread (phonemization and phrase/graph building)</item>
    /// <item><see cref="CpuRender"/> — bounded CPU worker pool (CPU synthesis)</item>
    /// <item><see cref="Inference"/> — serialized gate (ML/ONNX inference)</item>
    /// <item><see cref="Io"/> — bounded I/O pool (asset &amp; file I/O)</item>
    /// </list>
    /// </summary>
    public sealed class WorkLanes : IDisposable, IAsyncDisposable {
        private readonly UiLane uiLane;
        private readonly DedicatedThreadLane docWorkerLane;
        private readonly BoundedPoolLane cpuRenderLane;
        private readonly BoundedPoolLane inferenceLane;
        private readonly BoundedPoolLane ioLane;
        private readonly BoundedPoolLane saveLane;
        private int disposed;

        public IWorkLane Ui => uiLane;
        public IWorkLane DocWorker => docWorkerLane;
        public IWorkLane CpuRender => cpuRenderLane;
        public IWorkLane Inference => inferenceLane;
        public IWorkLane Io => ioLane;
        public IWorkLane Save => saveLane;

        public WorkLanes(WorkLanesOptions? options = null) {
            options ??= new WorkLanesOptions();
            uiLane = new UiLane();
            docWorkerLane = new DedicatedThreadLane(WorkLaneId.DocWorker, $"{options.NamePrefix}.DocWorker", ThreadPriority.AboveNormal);
            cpuRenderLane = new BoundedPoolLane(WorkLaneId.CpuRender, Math.Max(1, options.CpuRenderConcurrency));
            inferenceLane = new BoundedPoolLane(WorkLaneId.Inference, Math.Max(1, options.InferenceConcurrency));
            ioLane = new BoundedPoolLane(WorkLaneId.Io, Math.Max(1, options.IoConcurrency));
            saveLane = new BoundedPoolLane(WorkLaneId.Save, 1);
        }

        /// <summary>
        /// Replaces <paramref name="slot"/> with a fresh <see cref="CancellationTokenSource"/>,
        /// cancelling and disposing the previous one if present.
        /// </summary>
        public static CancellationTokenSource SwapCancellation(ref CancellationTokenSource? slot) {
            var next = new CancellationTokenSource();
            var prev = Interlocked.Exchange(ref slot, next);
            if (prev != null) {
                // Cancel only — do not Dispose here. In-flight render/async tasks still hold
                // `prev` and read `prev.Token` (which throws ObjectDisposedException if disposed);
                // an unlinked, timer-free CancellationTokenSource holds no unmanaged resources.
                prev.Cancel();
            }
            return next;
        }

        public void SetCpuRenderConcurrency(int concurrency) {
            cpuRenderLane.SetMaxConcurrency(Math.Max(1, concurrency));
        }

        /// <summary>
        /// Binds the UI thread and poster once the UI framework has initialized.
        /// </summary>
        public void ConfigureUi(Thread? uiThread, Action<Action>? postToUi) {
            uiLane.Configure(uiThread, postToUi);
        }

        /// <summary>Returns the <see cref="IWorkLane"/> corresponding to <paramref name="laneId"/>.</summary>
        public IWorkLane Get(WorkLaneId laneId) => laneId switch {
            WorkLaneId.Ui => Ui,
            WorkLaneId.DocWorker => DocWorker,
            WorkLaneId.CpuRender => CpuRender,
            WorkLaneId.Inference => Inference,
            WorkLaneId.Io => Io,
            WorkLaneId.Save => Save,
            _ => throw new ArgumentOutOfRangeException(nameof(laneId), $"No work lane for {laneId}."),
        };

        /// <summary>
        /// Runs a standardized <see cref="IWorkUnit{TInput, TOutput}"/> on its declared lane,
        /// running inline if the caller is already on that lane.
        /// </summary>
        public ValueTask<TOutput> RunAsync<TInput, TOutput>(
                IWorkUnit<TInput, TOutput> unit,
                TInput input,
                CancellationToken ct = default) {
            ArgumentNullException.ThrowIfNull(unit);
            if (ct.IsCancellationRequested) {
                return ValueTask.FromCanceled<TOutput>(ct);
            }
            if (ThreadGuard.IsOnLane(unit.Lane)) {
                return unit.RunAsync(input, ct);
            }
            var lane = Get(unit.Lane);
            return lane.RunAsync(token => {
                ThreadGuard.AssertLane(unit.Lane);
                return unit.RunAsync(input, token);
            }, ct);
        }

        /// <summary>
        /// Runs a standardized void <see cref="IWorkUnit{TInput}"/> on its declared lane,
        /// running inline if the caller is already on that lane.
        /// </summary>
        public ValueTask RunAsync<TInput>(
                IWorkUnit<TInput> unit,
                TInput input,
                CancellationToken ct = default) {
            ArgumentNullException.ThrowIfNull(unit);
            if (ct.IsCancellationRequested) {
                return ValueTask.FromCanceled(ct);
            }
            if (ThreadGuard.IsOnLane(unit.Lane)) {
                return unit.RunAsync(input, ct);
            }
            var lane = Get(unit.Lane);
            return lane.RunAsync(token => {
                ThreadGuard.AssertLane(unit.Lane);
                return unit.RunAsync(input, token);
            }, ct);
        }

        public static WorkLanes CreateForTest(
                int cpuRenderConcurrency = 2,
                int inferenceConcurrency = 1,
                int ioConcurrency = 2) {
            return new WorkLanes(new WorkLanesOptions {
                CpuRenderConcurrency = cpuRenderConcurrency,
                InferenceConcurrency = inferenceConcurrency,
                IoConcurrency = ioConcurrency,
                NamePrefix = "OpenUtau.Test",
            });
        }

        public void Dispose() {
            if (Interlocked.Exchange(ref disposed, 1) != 0) {
                return;
            }
            // Flush in-flight saves first so project/autosave writes finish cleanly.
            saveLane.Dispose(TimeSpan.FromSeconds(5));
            uiLane.Dispose();
            // Background worker lanes are best-effort on exit: cancel immediately
            // with a short drain window so an in-flight native/ONNX render cannot
            // hold process exit for seconds.
            var quickDrain = TimeSpan.FromMilliseconds(200);
            docWorkerLane.Dispose(quickDrain);
            cpuRenderLane.Dispose(quickDrain);
            inferenceLane.Dispose(quickDrain);
            ioLane.Dispose(quickDrain);
        }

        public async ValueTask DisposeAsync() {
            if (Interlocked.Exchange(ref disposed, 1) != 0) {
                return;
            }
            await saveLane.DisposeAsync().ConfigureAwait(false);
            await uiLane.DisposeAsync().ConfigureAwait(false);
            await docWorkerLane.DisposeAsync().ConfigureAwait(false);
            await cpuRenderLane.DisposeAsync().ConfigureAwait(false);
            await inferenceLane.DisposeAsync().ConfigureAwait(false);
            await ioLane.DisposeAsync().ConfigureAwait(false);
        }
    }
}
