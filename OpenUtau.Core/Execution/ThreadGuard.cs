using System;
using System.Diagnostics;
using System.Threading;

namespace OpenUtau.Core.Execution {
    /// <summary>
    /// Debug-only thread-affinity and lane-affinity asserts. Every function
    /// that must run on a specific execution context calls the matching assert
    /// at its entry; in release builds the assert calls compile out entirely.
    /// </summary>
    public static class ThreadGuard {
        private static Thread? uiThread;

        // Dedicated-thread lanes (DocWorker, Audio) use [ThreadStatic] so
        // accidental Task.Run escapes from a dedicated thread do NOT inherit
        // the lane affinity.
        [ThreadStatic]
        private static WorkLaneId dedicatedLane;

        // Pooled coroutine lanes (CpuRender, Inference, Io) use AsyncLocal so
        // lane identity flows across await continuations within the lane.
        private static readonly AsyncLocal<WorkLaneId> pooledLane = new AsyncLocal<WorkLaneId>();

        /// <summary>Registers the UI thread. Call once at startup (pass null to clear).</summary>
        public static void SetUiThread(Thread? thread) {
            uiThread = thread;
        }

        /// <summary>Returns the current execution lane of the calling thread/coroutine.</summary>
        public static WorkLaneId CurrentLane {
            get {
                if (dedicatedLane != WorkLaneId.None) {
                    return dedicatedLane;
                }
                if (uiThread != null && uiThread == Thread.CurrentThread) {
                    return WorkLaneId.Ui;
                }
                return pooledLane.Value;
            }
        }

        /// <summary>
        /// Checks whether the caller is currently executing on <paramref name="lane"/>.
        /// Safe to call in both debug and release builds (e.g. from tests).
        /// </summary>
        public static bool IsOnLane(WorkLaneId lane) {
            switch (lane) {
                case WorkLaneId.Ui:
                    if (dedicatedLane != WorkLaneId.None) {
                        return false;
                    }
                    if (uiThread != null) {
                        return uiThread == Thread.CurrentThread;
                    }
                    return pooledLane.Value == WorkLaneId.None;
                case WorkLaneId.DocWorker:
                case WorkLaneId.Audio:
                    return dedicatedLane == lane;
                case WorkLaneId.CpuRender:
                case WorkLaneId.Inference:
                case WorkLaneId.Io:
                case WorkLaneId.Save:
                    return dedicatedLane == WorkLaneId.None &&
                        (uiThread == null || uiThread != Thread.CurrentThread) &&
                        pooledLane.Value == lane;
                case WorkLaneId.None:
                    return CurrentLane == WorkLaneId.None;
                default:
                    return false;
            }
        }

        [Conditional("DEBUG")]
        public static void AssertUi() {
            // Test hosts without a registered UI thread run UI-affine code inline,
            // but must still never run UI-affine code on a background work lane.
            Debug.Assert(IsOnLane(WorkLaneId.Ui),
                $"ThreadGuard: expected UI lane, but current lane is {CurrentLane}");
        }

        [Conditional("DEBUG")]
        public static void AssertDocWorker() {
            Debug.Assert(IsOnLane(WorkLaneId.DocWorker),
                $"ThreadGuard: expected DocWorker lane, but current lane is {CurrentLane}");
        }

        [Conditional("DEBUG")]
        public static void AssertAudio() {
            Debug.Assert(IsOnLane(WorkLaneId.Audio),
                $"ThreadGuard: expected Audio lane, but current lane is {CurrentLane}");
        }

        [Conditional("DEBUG")]
        public static void AssertLane(WorkLaneId expected) {
            Debug.Assert(IsOnLane(expected),
                $"ThreadGuard: expected {expected} lane, but current lane is {CurrentLane}");
        }

        [Conditional("DEBUG")]
        public static void AssertNotUi() {
            if (uiThread == null) {
                return;
            }
            Debug.Assert(uiThread != Thread.CurrentThread,
                "ThreadGuard: blocking or background work must not run on the UI thread");
        }

        [Conditional("DEBUG")]
        public static void AssertNotAudio() {
            Debug.Assert(dedicatedLane != WorkLaneId.Audio,
                "ThreadGuard: allocating or blocking work must not run on the Audio thread");
        }

        /// <summary>
        /// Zero-allocation scope for marking the real-time audio callback thread.
        /// </summary>
        public static DedicatedLaneScope EnterAudioScope() => new DedicatedLaneScope(WorkLaneId.Audio);

        internal static DedicatedLaneScope EnterDedicatedLane(WorkLaneId lane) => new DedicatedLaneScope(lane);

        internal static PooledLaneScope EnterPooledLane(WorkLaneId lane) => new PooledLaneScope(lane);

        public readonly struct DedicatedLaneScope : IDisposable {
            private readonly WorkLaneId previous;

            internal DedicatedLaneScope(WorkLaneId lane) {
                previous = dedicatedLane;
                dedicatedLane = lane;
            }

            public void Dispose() {
                dedicatedLane = previous;
            }
        }

        internal readonly struct PooledLaneScope : IDisposable {
            private readonly WorkLaneId previous;

            internal PooledLaneScope(WorkLaneId lane) {
                previous = pooledLane.Value;
                pooledLane.Value = lane;
            }

            public void Dispose() {
                pooledLane.Value = previous;
            }
        }
    }
}
