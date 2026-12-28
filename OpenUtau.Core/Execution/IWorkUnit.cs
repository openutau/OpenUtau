using System.Threading;
using System.Threading.Tasks;

namespace OpenUtau.Core.Execution {
    /// <summary>
    /// Standardized unit of work with an explicit target <see cref="WorkLaneId"/>
    /// and coroutine execution contract. Used for both memoized work-graph units
    /// and standalone background operations (e.g. file save, audio decode).
    /// </summary>
    public interface IWorkUnit<in TInput, TOutput> {
        WorkLaneId Lane { get; }
        ValueTask<TOutput> RunAsync(TInput input, CancellationToken ct = default);
    }

    /// <summary>
    /// Standardized void (side-effecting) unit of work with an explicit target <see cref="WorkLaneId"/>.
    /// </summary>
    public interface IWorkUnit<in TInput> {
        WorkLaneId Lane { get; }
        ValueTask RunAsync(TInput input, CancellationToken ct = default);
    }
}
