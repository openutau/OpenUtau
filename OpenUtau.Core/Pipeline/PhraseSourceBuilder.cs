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
    public sealed class PhraseSourceBuilder : IDisposable {
        private readonly TaskScheduler mainScheduler;
        private readonly KeyedCoalescer<Guid> coalescer;
        private int disposed;

        /// <summary>
        /// The active worker, or null when the caller builds inline (test
        /// hosts).
        /// </summary>
        public static PhraseSourceBuilder? Current { get; private set; }

        public PhraseSourceBuilder(TaskScheduler mainScheduler, IWorkLane? docWorker = null) {
            this.mainScheduler = mainScheduler;
            coalescer = new KeyedCoalescer<Guid>(docWorker ?? AppSession.Current.Lanes.DocWorker);
            Current = this;
        }

        public bool Push(PhraseSource source, UVoicePart part) {
            if (Volatile.Read(ref disposed) != 0) {
                return false;
            }
            _ = coalescer.EnqueueAsync(source.PartId, source.Generation, ct => {
                ThreadGuard.AssertDocWorker();
                ct.ThrowIfCancellationRequested();
                SendResult(Build(source, part));
                return ValueTask.CompletedTask;
            });
            return true;
        }

        private (PhraseSource Source, UVoicePart Part, RenderPhrase[] Phrases)? Build(PhraseSource source, UVoicePart part) {
            try {
                var phrases = source.BuildPhrases();
                return (source, part, phrases);
            } catch (Exception e) {
                Log.Error(e, "Failed to build phrase source {part}", source.PartId);
                return null;
            }
        }

        private void SendResult((PhraseSource Source, UVoicePart Part, RenderPhrase[] Phrases)? result) {
            Task.Factory.StartNew(_ => {
                if (result == null) {
                    return;
                }
                var (source, part, phrases) = result.Value;
                if (DocManager.Inst.Project?.parts.Contains(part) != true) {
                    return;
                }
                part.ApplyPhraseSourceResult(source, phrases);
            }, null, CancellationToken.None, TaskCreationOptions.None, mainScheduler);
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
