using System;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Execution;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.Pipeline {
    /// <summary>
    /// Tracks whether a part's latest phrase-source build has landed; render
    /// passes wait on it without holding the project lock.
    /// </summary>
    public sealed class PhraseBuildGate {
        private readonly object lockObj = new object();
        private readonly ManualResetEventSlim done = new ManualResetEventSlim(true);
        private long pending;
        private long completed;

        public void MarkPending(long generation) {
            lock (lockObj) {
                if (generation > pending) {
                    pending = generation;
                    done.Reset();
                }
            }
        }

        public void MarkCompleted(long generation) {
            lock (lockObj) {
                if (generation > completed) {
                    completed = generation;
                    if (completed >= pending) {
                        done.Set();
                    }
                }
            }
        }

        public bool WaitFor(long generation, TimeSpan timeout) {
            if (IsCurrent(generation)) {
                return true;
            }
            bool signaled = done.Wait(timeout);
            return IsCurrent(generation);
        }

        public bool IsCurrent(long generation) {
            lock (lockObj) {
                return completed >= generation;
            }
        }
    }

    /// <summary>
    /// Builds part phrases off the UI thread, coalesced to the latest snapshot
    /// per part; results are applied on the UI thread, stale ones dropped.
    ///
    /// The worker is single-threaded on purpose: voicebank resources are not
    /// verified thread-isolated, and the lazy <c>UOto.Frq</c> load in the MOD+
    /// path mutates shared oto state.
    /// </summary>
    public sealed class PhraseBuildWorkUnit : IWorkUnit<PhraseSource, RenderPhrase[]?> {
        public static PhraseBuildWorkUnit Shared { get; } = new PhraseBuildWorkUnit();
        public WorkLaneId Lane => WorkLaneId.DocWorker;

        public ValueTask<RenderPhrase[]?> RunAsync(PhraseSource source, CancellationToken ct = default) {
            ThreadGuard.AssertDocWorker();
            ct.ThrowIfCancellationRequested();
            try {
                return ValueTask.FromResult<RenderPhrase[]?>(source.BuildPhrases());
            } catch (OperationCanceledException) {
                throw;
            } catch (Exception e) {
                Log.Error(e, "Failed to build phrase source {part}", source.PartId);
                return ValueTask.FromResult<RenderPhrase[]?>(null);
            }
        }
    }

    public sealed class PhraseSourceBuilder : IDisposable {
        private readonly TaskScheduler? mainScheduler;
        private readonly KeyedCoalescer<Guid> coalescer;
        private int disposed;

        /// <summary>
        /// The active worker, or null when the caller builds inline (test
        /// hosts).
        /// </summary>
        public static PhraseSourceBuilder? Current { get; private set; }

        public PhraseSourceBuilder(TaskScheduler? mainScheduler = null, IWorkLane? docWorker = null) {
            this.mainScheduler = mainScheduler;
            coalescer = new KeyedCoalescer<Guid>(docWorker ?? AppSession.Current.Lanes.DocWorker);
            Current = this;
        }

        public bool Push(PhraseSource source, UVoicePart part) {
            if (Volatile.Read(ref disposed) != 0) {
                return false;
            }
            _ = coalescer.EnqueueAsync(source.PartId, source.Generation, async ct => {
                var phrases = await PhraseBuildWorkUnit.Shared.RunAsync(source, ct);
                ct.ThrowIfCancellationRequested();
                if (phrases != null) {
                    SendResult(source, part, phrases);
                }
            });
            return true;
        }

        private void SendResult(PhraseSource source, UVoicePart part, RenderPhrase[] phrases) {
            void Apply() {
                if (DocManager.Inst.Project?.parts.Contains(part) != true) {
                    return;
                }
                part.ApplyPhraseSourceResult(source, phrases);
            }
            if (mainScheduler != null) {
                Task.Factory.StartNew(Apply, CancellationToken.None, TaskCreationOptions.None, mainScheduler);
            } else {
                AppSession.Current.Lanes.Ui.TryPost(Apply);
            }
        }

        /// <summary>Cancels queued builds and detaches this worker; used by tests.</summary>
        public void Dispose() {
            if (Interlocked.Exchange(ref disposed, 1) != 0) {
                return;
            }
            coalescer.Dispose();
            if (Current == this) {
                Current = null;
            }
        }
    }
}
