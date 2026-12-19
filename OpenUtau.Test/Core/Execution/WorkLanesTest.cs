using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Execution;
using OpenUtau.Core.Pipeline;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Execution.Tests {
    [Collection(RenderSingletonCollection.Name)]
    public class WorkLanesTest {
        [Fact]
        public async Task DocWorkerRunsSequentiallyOnSingleDedicatedThread() {
            var ct = TestContext.Current.CancellationToken;
            await using var lanes = WorkLanes.CreateForTest();

            var callerThreadId = Environment.CurrentManagedThreadId;
            var threadIds = new ConcurrentBag<int>();
            var executionOrder = new List<int>();
            bool escapedTaskHadDocWorkerAffinity = true;

            var tasks = new List<Task>();
            for (int i = 0; i < 20; i++) {
                int index = i;
                tasks.Add(lanes.DocWorker.RunAsync(() => {
                    Assert.True(ThreadGuard.IsOnLane(WorkLaneId.DocWorker));
                    Assert.False(ThreadGuard.IsOnLane(WorkLaneId.Ui));
                    Assert.Equal(WorkLaneId.DocWorker, ThreadGuard.CurrentLane);
                    threadIds.Add(Environment.CurrentManagedThreadId);
                    executionOrder.Add(index);
                }, ct).AsTask());
            }

            // Verify an accidental Task.Run spawned from DocWorker does NOT inherit DocWorker affinity.
            tasks.Add(lanes.DocWorker.RunAsync(async token => {
                Assert.True(ThreadGuard.IsOnLane(WorkLaneId.DocWorker));
                escapedTaskHadDocWorkerAffinity = await Task.Run(
                    () => ThreadGuard.IsOnLane(WorkLaneId.DocWorker), token);
            }, ct).AsTask());

            await Task.WhenAll(tasks);

            var distinctThreads = threadIds.Distinct().ToArray();
            Assert.Single(distinctThreads);
            Assert.NotEqual(callerThreadId, distinctThreads[0]);
            Assert.Equal(Enumerable.Range(0, 20), executionOrder);
            Assert.False(escapedTaskHadDocWorkerAffinity);
        }

        [Fact]
        public async Task InferenceLaneSerializesConcurrencyToOne() {
            var ct = TestContext.Current.CancellationToken;
            await using var lanes = WorkLanes.CreateForTest(inferenceConcurrency: 1);

            int active = 0;
            int maxActive = 0;

            var tasks = Enumerable.Range(0, 8).Select(_ => lanes.Inference.RunAsync(async token => {
                Assert.True(ThreadGuard.IsOnLane(WorkLaneId.Inference));
                int current = Interlocked.Increment(ref active);
                InterlockedMax(ref maxActive, current);
                await Task.Delay(5, token);
                // Pooled lane affinity must survive across awaits.
                Assert.True(ThreadGuard.IsOnLane(WorkLaneId.Inference));
                Interlocked.Decrement(ref active);
            }, ct).AsTask()).ToArray();

            await Task.WhenAll(tasks);
            Assert.Equal(1, maxActive);
        }

        [Fact]
        public async Task CpuRenderLaneCapsConcurrencyAtConfiguredLimit() {
            var ct = TestContext.Current.CancellationToken;
            await using var lanes = WorkLanes.CreateForTest(cpuRenderConcurrency: 3);

            int active = 0;
            int maxActive = 0;
            var gate = new ManualResetEventSlim(false);
            int startedCount = 0;

            var tasks = Enumerable.Range(0, 9).Select(_ => lanes.CpuRender.RunAsync(async token => {
                Assert.True(ThreadGuard.IsOnLane(WorkLaneId.CpuRender));
                int current = Interlocked.Increment(ref active);
                InterlockedMax(ref maxActive, current);
                if (Interlocked.Increment(ref startedCount) >= 3) {
                    gate.Set();
                }
                await Task.Delay(15, token);
                Assert.True(ThreadGuard.IsOnLane(WorkLaneId.CpuRender));
                Interlocked.Decrement(ref active);
            }, ct).AsTask()).ToArray();

            await Task.WhenAll(tasks);
            Assert.InRange(maxActive, 2, 3);
        }

        [Fact]
        public async Task CancelledQueuedWorkIsSkippedAndPromptlyCancelsCaller() {
            var ct = TestContext.Current.CancellationToken;
            await using var lanes = WorkLanes.CreateForTest(inferenceConcurrency: 1);

            var blocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blockerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var first = lanes.Inference.RunAsync(async token => {
                blockerStarted.TrySetResult();
                await blocker.Task.WaitAsync(token);
            }, ct).AsTask();

            await blockerStarted.Task.WaitAsync(ct);

            using var itemCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bool secondRan = false;
            var second = lanes.Inference.RunAsync(() => {
                secondRan = true;
            }, itemCts.Token).AsTask();

            // Cancel while queued behind blocker; caller should observe cancellation immediately.
            itemCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);

            // Release blocker and ensure skipped item never ran.
            blocker.TrySetResult();
            await first;
            await lanes.Inference.RunAsync(() => { }, ct);
            Assert.False(secondRan);
        }

        [Fact]
        public async Task PreCancelledTokenDoesNotExecuteWork() {
            await using var lanes = WorkLanes.CreateForTest();
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            bool ran = false;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => lanes.Io.RunAsync(() => { ran = true; }, cts.Token).AsTask());
            Assert.False(ran);
        }

        [Fact]
        public void AudioScopeMarksAndRestoresCurrentLane() {
            Assert.False(ThreadGuard.IsOnLane(WorkLaneId.Audio));
            using (ThreadGuard.EnterAudioScope()) {
                Assert.True(ThreadGuard.IsOnLane(WorkLaneId.Audio));
                Assert.Equal(WorkLaneId.Audio, ThreadGuard.CurrentLane);
            }
            Assert.False(ThreadGuard.IsOnLane(WorkLaneId.Audio));
        }

        [Fact]
        public async Task UiLaneDispatchesViaConfiguredPoster() {
            var ct = TestContext.Current.CancellationToken;
            int postedCount = 0;
            await using var uiLane = new UiLane();
            uiLane.Configure(
                uiThread: new Thread(() => { }), // distinct thread so caller is off-UI
                postToUi: action => {
                    Interlocked.Increment(ref postedCount);
                    Task.Run(action, ct);
                });

            int result = await uiLane.RunAsync(() => 42, ct);
            Assert.Equal(42, result);
            Assert.Equal(1, postedCount);
        }

        [Fact]
        public async Task KeyedCoalescerRunsLatestVersionAndDropsStaleOrDuplicate() {
            var ct = TestContext.Current.CancellationToken;
            await using var lanes = WorkLanes.CreateForTest();
            using var coalescer = new KeyedCoalescer<Guid>(lanes.DocWorker);

            var keyA = Guid.NewGuid();
            var keyB = Guid.NewGuid();
            var blocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blockerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            // Hold DocWorker briefly so queued submissions for keyA coalesce.
            var holdTask = lanes.DocWorker.RunAsync(() => {
                blockerStarted.TrySetResult();
                blocker.Task.Wait(ct);
            }, ct).AsTask();
            await blockerStarted.Task.WaitAsync(ct);

            var executedA = new ConcurrentBag<long>();
            var executedB = new ConcurrentBag<long>();

            var a1 = coalescer.EnqueueAsync(keyA, version: 1, _ => {
                executedA.Add(1);
                return ValueTask.CompletedTask;
            });
            var a3 = coalescer.EnqueueAsync(keyA, version: 3, _ => {
                executedA.Add(3);
                return ValueTask.CompletedTask;
            });
            // Stale out-of-order submission (v2 after v3) must be dropped without cancelling v3.
            var a2Stale = coalescer.EnqueueAsync(keyA, version: 2, _ => {
                executedA.Add(2);
                return ValueTask.CompletedTask;
            });
            // Duplicate submission (v3 again) must reuse v3 instead of restarting it.
            var a3Dup = coalescer.EnqueueAsync(keyA, version: 3, _ => {
                executedA.Add(300);
                return ValueTask.CompletedTask;
            });
            var b1 = coalescer.EnqueueAsync(keyB, _ => {
                executedB.Add(1);
                return ValueTask.CompletedTask;
            });

            Assert.Same(a3, a3Dup);

            blocker.TrySetResult();
            await Task.WhenAll(holdTask, a1, a2Stale, a3, a3Dup, b1);

            Assert.Equal(new[] { 3L }, executedA.ToArray());
            Assert.Equal(new[] { 1L }, executedB.ToArray());
            Assert.Equal(3L, coalescer.GetVersion(keyA));
            Assert.Equal(1L, coalescer.GetVersion(keyB));
        }

        [Fact]
        public async Task ProjectSessionsAreIsolatedAndEmitStateChanged() {
            await using var sessionA = ProjectSession.CreateForTest();
            await using var sessionB = ProjectSession.CreateForTest();

            Assert.NotEqual(sessionA.Id, sessionB.Id);
            Assert.NotSame(sessionA.DocStore, sessionB.DocStore);
            Assert.NotSame(sessionA.WorkGraph, sessionB.WorkGraph);
            Assert.NotSame(sessionA.RenderView, sessionB.RenderView);

            var partId = Guid.NewGuid();
            sessionA.WorkGraph.TryPublishRenderPhrases(partId, 1, System.Collections.Immutable.ImmutableArray<Render.RenderPhrase>.Empty);
            Assert.True(sessionA.WorkGraph.TryGetRenderPhrases(partId, out _));
            Assert.False(sessionB.WorkGraph.TryGetRenderPhrases(partId, out _));

            long observed = 0;
            sessionA.StateChanged += _ => throw new InvalidOperationException("bad listener");
            sessionA.StateChanged += v => observed = v;

            long before = sessionA.StateVersion;
            long version = sessionA.NotifyStateChanged();
            Assert.Equal(before + 1, version);
            Assert.Equal(before + 1, sessionA.StateVersion);
            Assert.Equal(before + 1, observed);
            Assert.Equal(0, sessionB.StateVersion);
        }

        [Fact]
        public async Task WaitForStateChangeAsyncResolvesOnNotifyAndCancelsOnDispose() {
            var ct = TestContext.Current.CancellationToken;
            var session = ProjectSession.CreateForTest();

            // Waiting for the next change wakes up when NotifyStateChanged fires.
            var waitTask = session.WaitForStateChangeAsync(0, ct).AsTask();
            Assert.False(waitTask.IsCompleted);
            session.NotifyStateChanged();
            Assert.Equal(1, await waitTask);

            // Already ahead of afterVersion -> completes synchronously.
            var immediate = session.WaitForStateChangeAsync(0, ct);
            Assert.True(immediate.IsCompletedSuccessfully);
            Assert.Equal(1, await immediate);

            // Waiting for a future version > current does not wake up on lower versions.
            var futureWait = session.WaitForStateChangeAsync(2, ct).AsTask();
            session.NotifyStateChanged(); // version = 2 (still <= 2)
            Assert.False(futureWait.IsCompleted);
            session.NotifyStateChanged(); // version = 3 (> 2)
            Assert.Equal(3, await futureWait);

            // Waiting when session is disposed cancels cleanly.
            var disposedWait = session.WaitForStateChangeAsync(3, ct).AsTask();
            await session.DisposeAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => disposedWait);
        }

        [Fact]
        public async Task DedicatedThreadLaneKeepsSingleThreadAffinityAcrossAwait() {
            var ct = TestContext.Current.CancellationToken;
            await using var lanes = WorkLanes.CreateForTest();

            int active = 0;
            int maxActive = 0;
            int threadBefore = 0;
            int threadAfter = 0;
            int secondItemThread = 0;

            var t1 = lanes.DocWorker.RunAsync(async token => {
                Assert.True(ThreadGuard.IsOnLane(WorkLaneId.DocWorker));
                int cur = Interlocked.Increment(ref active);
                InterlockedMax(ref maxActive, cur);
                threadBefore = Environment.CurrentManagedThreadId;
                await Task.Delay(25, token);
                Assert.True(ThreadGuard.IsOnLane(WorkLaneId.DocWorker));
                threadAfter = Environment.CurrentManagedThreadId;
                Interlocked.Decrement(ref active);
            }, ct).AsTask();

            var t2 = lanes.DocWorker.RunAsync(() => {
                Assert.True(ThreadGuard.IsOnLane(WorkLaneId.DocWorker));
                int cur = Interlocked.Increment(ref active);
                InterlockedMax(ref maxActive, cur);
                secondItemThread = Environment.CurrentManagedThreadId;
                Interlocked.Decrement(ref active);
            }, ct).AsTask();

            await Task.WhenAll(t1, t2);
            Assert.Equal(1, maxActive);
            Assert.Equal(threadBefore, threadAfter);
            Assert.Equal(threadBefore, secondItemThread);
        }

        [Fact]
        public async Task UiThreadWinsOverCapturedPooledLaneAsyncLocal() {
            var ct = TestContext.Current.CancellationToken;
            await using var lanes = WorkLanes.CreateForTest();

            // Capture ExecutionContext from inside CpuRender (as Task.Start(MainScheduler) does).
            ExecutionContext? captured = await lanes.CpuRender.RunAsync(() => {
                Assert.True(ThreadGuard.IsOnLane(WorkLaneId.CpuRender));
                return ExecutionContext.Capture();
            }, ct);

            Assert.NotNull(captured);
            ThreadGuard.SetUiThread(Thread.CurrentThread);
            try {
                bool onUi = false;
                bool onCpuRender = true;
                ExecutionContext.Run(captured!, _ => {
                    onUi = ThreadGuard.IsOnLane(WorkLaneId.Ui);
                    onCpuRender = ThreadGuard.IsOnLane(WorkLaneId.CpuRender);
                    ThreadGuard.AssertUi();
                }, null);

                Assert.True(onUi);
                Assert.False(onCpuRender);
            } finally {
                ThreadGuard.SetUiThread(null);
            }
        }

        [Fact]
        public async Task HeadlessUiLaneHopsOffBackgroundLanes() {
            var ct = TestContext.Current.CancellationToken;
            await using var lanes = WorkLanes.CreateForTest();

            var docPostDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await lanes.DocWorker.RunAsync(() => {
                Assert.True(ThreadGuard.IsOnLane(WorkLaneId.DocWorker));
                lanes.Ui.TryPost(() => {
                    ThreadGuard.AssertUi();
                    docPostDone.TrySetResult(ThreadGuard.IsOnLane(WorkLaneId.Ui));
                });
            }, ct);
            Assert.True(await docPostDone.Task.WaitAsync(TimeSpan.FromSeconds(2), ct));

            bool ioRunOnUi = await lanes.Io.RunAsync(async token => {
                Assert.True(ThreadGuard.IsOnLane(WorkLaneId.Io));
                return await lanes.Ui.RunAsync(() => {
                    ThreadGuard.AssertUi();
                    return ThreadGuard.IsOnLane(WorkLaneId.Ui);
                }, token);
            }, ct);
            Assert.True(ioRunOnUi);
        }

        [Fact]
        public async Task DedicatedThreadLaneQuickDrainTimeoutDoesNotThrowOnCompletion() {
            var ct = TestContext.Current.CancellationToken;
            var lane = new DedicatedThreadLane(WorkLaneId.DocWorker, "OpenUtau.Test.QuickDrain");
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new ManualResetEventSlim(false);
            var itemTask = lane.RunAsync(() => {
                started.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(2));
            }, ct).AsTask();

            await started.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
            // Drain times out while item is still running; releasing the item must exit cleanly.
            lane.Dispose(TimeSpan.FromMilliseconds(20));
            release.Set();
            await itemTask.WaitAsync(TimeSpan.FromSeconds(2), ct);
            release.Dispose();
        }

        private static void InterlockedMax(ref int location, int value) {
            int initial;
            do {
                initial = Volatile.Read(ref location);
                if (value <= initial) {
                    return;
                }
            } while (Interlocked.CompareExchange(ref location, value, initial) != initial);
        }
    }
}
