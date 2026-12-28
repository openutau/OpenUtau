using System;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtau.Core.Execution {
    /// <summary>
    /// An explicit execution lane for scheduling work with coroutine
    /// (<c>async</c>/<c>await</c> + <see cref="CancellationToken"/>) semantics.
    /// </summary>
    public interface IWorkLane : IDisposable, IAsyncDisposable {
        WorkLaneId Id { get; }
        int MaxConcurrency { get; }

        ValueTask RunAsync(Action action, CancellationToken ct = default);
        ValueTask<T> RunAsync<T>(Func<T> func, CancellationToken ct = default);
        ValueTask RunAsync(Func<CancellationToken, ValueTask> action, CancellationToken ct = default);
        ValueTask<T> RunAsync<T>(Func<CancellationToken, ValueTask<T>> func, CancellationToken ct = default);

        /// <summary>
        /// Fire-and-forget enqueue. Returns false if the lane has been disposed.
        /// Exceptions thrown by <paramref name="action"/> are logged rather than crashing the lane.
        /// </summary>
        bool TryPost(Action action);
    }
}
