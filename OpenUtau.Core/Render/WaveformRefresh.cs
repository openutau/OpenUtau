using System.Threading.Tasks;
using OpenUtau.Core.Execution;

namespace OpenUtau.Core.Render {
    /// <summary>
    /// Coalesced waveform refresh. Render completions call <see cref="Request"/>;
    /// a throttled pump posts at most one <see cref="WaveformReadyNotification"/>
    /// per throttle window, so a 200-phrase pass repaints at ~10 Hz instead of
    /// allocating one task per phrase and posting 200 repaints.
    /// </summary>
    public static class WaveformRefresh {
        const int ThrottleMs = 100;

        static readonly ThrottledPump Pump = new ThrottledPump(
            ThrottleMs,
            static () => {
                DocManager.Inst.Post(new WaveformReadyNotification());
                return Task.CompletedTask;
            },
            "Failed to post WaveformReadyNotification.");

        /// <summary>Call from a render thread when a phrase's PCM has been published.</summary>
        public static void Request() => Pump.Request();
    }
}
