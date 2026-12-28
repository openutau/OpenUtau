using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Core.DawIntegration {
    /// <summary>
    /// "Connect all" and auto-connect: several plugin instances, one per DAW track, are
    /// connected without picking each one in the dialog.
    /// </summary>
    [Collection(DawIntegrationCollection.Name)]
    public class DawConnectAllTest : IDisposable {
        private readonly string directory;
        private readonly DawServerFinder finder;
        private readonly UProject project;
        private readonly DawManager manager;
        private readonly List<DawTestPlugin> plugins = new List<DawTestPlugin>();
        private DawAutoConnector? connector;

        public DawConnectAllTest() {
            directory = Path.Combine(Path.GetTempPath(), "OpenUtauDawTest", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            finder = new DawServerFinder(directory);
            project = new UProject {
                FilePath = Path.Combine(Path.GetTempPath(), "connect-all-test.ustx"),
            };
            manager = new DawManager(null, null, null) {
                UseTimerPump = false,
                ProjectSource = () => project,
            };
        }

        public void Dispose() {
            connector?.Dispose();
            manager.Dispose();
            foreach (var plugin in plugins) {
                plugin.Dispose();
            }
            try {
                Directory.Delete(directory, recursive: true);
            } catch (Exception) {
                // A leftover temp directory is not worth failing a test over.
            }
        }

        private DawTestPlugin StartPlugin(string name, string? apiVersion = null) {
            var plugin = DawTestPlugin.Start(name, directory, apiVersion);
            plugins.Add(plugin);
            return plugin;
        }

        private DawAutoConnector NewConnector(TimeSpan? poll = null) {
            // A long poll by default, so only the watcher, notifications and explicit passes connect.
            connector = new DawAutoConnector(manager, finder,
                TimeSpan.FromMilliseconds(20), poll ?? TimeSpan.FromHours(1));
            return connector;
        }

        private bool IsConnected(DawTestPlugin plugin) =>
            manager.Connections.Any(c => c.Port == plugin.Port && c.State == DawConnectionState.Connected);

        private static async Task WaitUntil(Func<bool> condition, string what) {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!condition()) {
                if (DateTime.UtcNow > deadline) {
                    throw new TimeoutException($"Timed out waiting for {what}.");
                }
                await Task.Delay(20);
            }
        }

        private int InitCount(DawTestPlugin plugin) =>
            plugin.Received.Count(kind => kind == DawMessageKind.Init);

        [Fact]
        public async Task ConnectAllConnectsEveryNewCompatiblePlugin() {
            var first = StartPlugin("First");
            var second = StartPlugin("Second");
            var incompatible = StartPlugin("Incompatible", "9.0");
            await manager.ConnectAsync(first.Advertisement);

            var result = await manager.ConnectAllAsync(finder.Scan());

            Assert.Equal(new[] { second.Port }, result.Connected.Select(s => s.Port));
            Assert.Equal(new[] { incompatible.Port }, result.Incompatible.Select(s => s.Port));
            Assert.Empty(result.Failed);
            Assert.True(IsConnected(first));
            Assert.True(IsConnected(second));
            Assert.Equal(2, manager.Connections.Count);
            // The connection that already existed was left alone, not replaced.
            Assert.Equal(1, InitCount(first));
        }

        [Fact]
        public async Task ConnectAllKeepsGoingPastAPluginThatFails() {
            var gone = StartPlugin("Gone");
            var advertisedGone = gone.Advertisement;
            gone.StopListening();
            var alive = StartPlugin("Alive");

            var result = await manager.ConnectAllAsync(new[] { advertisedGone, alive.Advertisement });

            Assert.Equal(new[] { gone.Port }, result.Failed.Select(f => f.Server.Port));
            Assert.Equal(new[] { alive.Port }, result.Connected.Select(s => s.Port));
            Assert.True(IsConnected(alive));
        }

        [Fact]
        public async Task ConnectAllAsksBeforeEachConnect() {
            var first = StartPlugin("First");
            var second = StartPlugin("Second");
            var asked = new List<int>();

            var result = await manager.ConnectAllAsync(finder.Scan(), default, server => {
                asked.Add(server.Port);
                return server.Port != second.Port;
            });

            Assert.Equal(new[] { first.Port }, result.Connected.Select(s => s.Port));
            Assert.Equal(2, asked.Count);
            Assert.False(IsConnected(second));
            Assert.Equal(0, InitCount(second));
        }

        [Fact]
        public async Task ConnectAllStopsOnceForAnUnsavedProject() {
            project.FilePath = string.Empty;
            StartPlugin("First");
            StartPlugin("Second");

            await Assert.ThrowsAsync<MessageCustomizableException>(
                () => manager.ConnectAllAsync(finder.Scan()));

            Assert.Empty(manager.Connections);
        }

        [Fact]
        public async Task AutoConnectPicksUpRunningAndNewlyLoadedPlugins() {
            var running = StartPlugin("Running");
            // The watcher normally sees the new file within the debounce; the poll is only a
            // backstop for platforms whose watcher is slow.
            var auto = NewConnector(TimeSpan.FromSeconds(2));

            auto.Enabled = true;
            await WaitUntil(() => IsConnected(running), "the running plugin");

            // A plugin loaded later publishes its advertisement; the watcher sees it.
            var added = StartPlugin("Added");
            await WaitUntil(() => IsConnected(added), "the newly loaded plugin");
            Assert.Equal(1, InitCount(running));
        }

        [Fact]
        public async Task AutoConnectWaitsForTheFirstSave() {
            project.FilePath = string.Empty;
            var plugin = StartPlugin("Plugin");
            var auto = NewConnector();
            auto.Enabled = true;
            var result = await auto.PassAsync();
            Assert.Empty(result.Connected);
            Assert.Empty(manager.Connections);

            project.FilePath = Path.Combine(Path.GetTempPath(), "connect-all-test.ustx");
            auto.OnNext(new SaveProjectNotification(project.FilePath), false);

            await WaitUntil(() => IsConnected(plugin), "a connection after the save");
        }

        [Fact]
        public async Task AutoConnectLeavesAManualDisconnectAlone() {
            var plugin = StartPlugin("Plugin");
            var auto = NewConnector();
            auto.Enabled = true;
            await WaitUntil(() => IsConnected(plugin), "the first connection");

            auto.Skip(plugin.Port);
            await manager.DisconnectAsync(plugin.Port);
            var result = await auto.PassAsync();
            Assert.Empty(result.Connected);
            Assert.Empty(manager.Connections);

            // "Connect all" forgets the skip.
            auto.ClearSkips();
            result = await auto.PassAsync();
            Assert.Equal(new[] { plugin.Port }, result.Connected.Select(s => s.Port));
        }

        /// <summary>
        /// Opens transports as the manager would, then runs <paramref name="afterOpen"/> with the
        /// socket up and before the manager installs it. A step that throws disposes the socket.
        /// </summary>
        private void AfterSocketOpens(Func<Task> afterOpen) {
            manager.TransportConnector = async (port, cancellation) => {
                var opened = await DawTransport.ConnectAsync(
                    port, manager.TransportOptions, manager.NowUtc, cancellation);
                try {
                    await afterOpen();
                } catch {
                    opened.Dispose();
                    throw;
                }
                return opened;
            };
        }

        private static TaskCompletionSource<bool> NewGate() =>
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        private bool PluginSideClosed(DawTestPlugin plugin) =>
            plugin.Transport == null || !plugin.Transport.IsConnected;

        [Fact]
        public async Task DisablingAutoConnectMidHandshakeDoesNotSkipThatPlugin() {
            var plugin = StartPlugin("Plugin");
            plugin.HoldInit = NewGate();
            var auto = NewConnector();
            auto.Enabled = true;
            await plugin.WaitForAsync(DawMessageKind.Init);

            // Off and on again while the first pass is still handshaking. The first pass is
            // cancelled; nothing it saw may keep the plugin from the next pass.
            auto.Enabled = false;
            auto.Enabled = true;
            plugin.HoldInit.SetResult(true);

            await WaitUntil(() => IsConnected(plugin), "the plugin to connect on the next pass");
            Assert.Single(manager.Connections);
        }

        [Fact]
        public async Task AFailureInACancelledPassIsNotRemembered() {
            // The first connect fails with an ordinary error (as a disposed token source or a
            // socket torn down by the cancellation would), after auto-connect was turned off
            // and on again. The new pass waits for the old one to finish.
            var plugin = StartPlugin("Plugin");
            var auto = NewConnector();
            int attempts = 0;
            AfterSocketOpens(() => {
                if (Interlocked.Increment(ref attempts) == 1) {
                    auto.Enabled = false;
                    auto.Enabled = true;
                    throw new IOException("torn down by the cancellation");
                }
                return Task.CompletedTask;
            });

            auto.Enabled = true;

            // The cancelled pass must not record that failure: the next pass connects.
            await WaitUntil(() => IsConnected(plugin), "the plugin to connect on the next pass");
            Assert.Equal(2, Volatile.Read(ref attempts));
        }

        [Fact]
        public async Task TheEndOfAPassKeepsASoonerRunArmed() {
            // A trigger arms a run 300 ms out; a pass that ends before then must not push that
            // run to the next poll (an hour here). Turning auto-connect back on while a pass is
            // finishing hits the same path, on a slower machine.
            var auto = new DawAutoConnector(manager, finder, TimeSpan.FromMilliseconds(300), TimeSpan.FromHours(1));
            connector = auto;
            int passes = 0;
            auto.PassCompleted += _ => Interlocked.Increment(ref passes);
            auto.Enabled = true;
            await WaitUntil(() => Volatile.Read(ref passes) == 1, "the first pass");

            auto.OnNext(new SaveProjectNotification(project.FilePath), false);
            await auto.PassAsync();
            Assert.Equal(2, Volatile.Read(ref passes));

            await WaitUntil(() => Volatile.Read(ref passes) == 3, "the run the trigger armed");
        }

        [Fact]
        public async Task AnyErrorAfterCancellationIsACancellation() {
            // The open fails with an ordinary error once the caller has cancelled, as a socket
            // torn down by the cancellation would: that is the cancellation, not a plugin failure.
            var plugin = StartPlugin("Plugin");
            var cts = new System.Threading.CancellationTokenSource();
            AfterSocketOpens(() => {
                cts.Cancel();
                throw new IOException("torn down by the cancellation");
            });

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => manager.ConnectAllAsync(finder.Scan(), cts.Token));
            Assert.Empty(manager.Connections);
        }

        [Fact]
        public async Task ACancelledConnectAllIsACancellationNotAFailure() {
            var plugin = StartPlugin("Plugin");
            plugin.HoldInit = NewGate();
            var cts = new System.Threading.CancellationTokenSource();
            var connecting = manager.ConnectAllAsync(finder.Scan(), cts.Token);
            await plugin.WaitForAsync(DawMessageKind.Init);

            cts.Cancel();
            cts.Dispose();
            plugin.HoldInit.SetResult(true);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting);
            Assert.Empty(manager.Connections);
        }

        [Fact]
        public async Task ADisconnectBeforeTheTransportIsInstalledWins() {
            var plugin = StartPlugin("Plugin");
            var socketOpen = NewGate();
            var proceed = NewGate();
            AfterSocketOpens(async () => {
                socketOpen.TrySetResult(true);
                await proceed.Task;
            });
            var connecting = manager.ConnectAllAsync(finder.Scan());
            await socketOpen.Task;

            // The disconnect finds the connection listed but without a transport to close.
            await manager.DisconnectAsync(plugin.Port);
            proceed.SetResult(true);
            var result = await connecting;

            // Neither connected nor failed: the user asked for it to go away.
            Assert.Empty(result.Connected);
            Assert.Empty(result.Failed);
            Assert.Empty(manager.Connections);
            Assert.False(manager.IsConnected);
            await WaitUntil(() => PluginSideClosed(plugin), "the plugin side of the socket to close");
            Assert.Equal(0, InitCount(plugin));
        }

        [Fact]
        public async Task ADisconnectDuringInitWins() {
            var plugin = StartPlugin("Plugin");
            plugin.HoldInit = NewGate();
            var connecting = manager.ConnectAsync(plugin.Advertisement);
            await plugin.WaitForAsync(DawMessageKind.Init);

            await manager.DisconnectAsync(plugin.Port);
            plugin.HoldInit.SetResult(true);

            await Assert.ThrowsAsync<DawConnectAbortedException>(() => connecting);
            Assert.Empty(manager.Connections);
            Assert.False(manager.IsConnected);
            // Nothing followed init: the connection never went live.
            Assert.DoesNotContain(DawMessageKind.UpdateTracks, plugin.Received);
        }

        [Fact]
        public async Task ARewrittenAdvertisementEndsAManualSkip() {
            var plugin = StartPlugin("Plugin");
            var auto = NewConnector();
            auto.Enabled = true;
            await WaitUntil(() => IsConnected(plugin), "the first connection");
            auto.Skip(plugin.Port);
            await manager.DisconnectAsync(plugin.Port);
            Assert.Empty((await auto.PassAsync()).Connected);

            // A plugin writes its advertisement only when it binds its port, so a rewrite is a
            // new instance (the old one was unloaded and the port reused), not the one the
            // user disconnected.
            File.SetLastWriteTimeUtc(plugin.DiscoveryPath, DateTime.UtcNow.AddSeconds(5));

            // The watcher's pass may get there first; either pass may connect it.
            await auto.PassAsync();
            await WaitUntil(() => IsConnected(plugin), "the new instance to connect");
        }

        [Fact]
        public async Task AFailureRecordedAfterAnOffAndOnIsNotRemembered() {
            // A pass driven without a token (the public PassAsync) cannot see the toggle in its
            // token; the pass must still notice it was switched off and on, and record nothing.
            // A long debounce keeps the watcher's own passes out of the way.
            var auto = new DawAutoConnector(manager, finder, TimeSpan.FromHours(1), TimeSpan.FromHours(1));
            connector = auto;
            var firstPass = NewGate();
            auto.PassCompleted += _ => firstPass.TrySetResult(true);
            auto.Enabled = true;
            await firstPass.Task;
            var plugin = StartPlugin("Plugin");
            int attempts = 0;
            AfterSocketOpens(() => {
                if (Interlocked.Increment(ref attempts) == 1) {
                    auto.Enabled = false;
                    auto.Enabled = true;
                    throw new IOException("failed for a reason of its own");
                }
                return Task.CompletedTask;
            });

            var result = await auto.PassAsync();

            // Recorded as a failure of that pass, which then saw the toggle and wrote no skip,
            // so the pass the toggle started connects the plugin.
            Assert.Single(result.Failed);
            await WaitUntil(() => IsConnected(plugin), "the plugin to connect on the next pass");
        }

        [Fact]
        public async Task AnUnloadedPluginTriggersAPass() {
            var plugin = StartPlugin("Plugin");
            var auto = NewConnector();
            int passes = 0;
            auto.PassCompleted += _ => Interlocked.Increment(ref passes);
            auto.Enabled = true;
            await WaitUntil(() => IsConnected(plugin), "the first connection");
            await WaitUntil(() => Volatile.Read(ref passes) > 0, "the first pass to finish");
            int before = Volatile.Read(ref passes);

            // Unloading deletes the advertisement and nothing else changes in the directory:
            // only a Deleted event can start the pass that forgets the instance.
            File.Delete(plugin.DiscoveryPath);

            await WaitUntil(() => Volatile.Read(ref passes) > before, "a pass after the deletion");
        }

        [Fact]
        public async Task DisabledAutoConnectDoesNothing() {
            var plugin = StartPlugin("Plugin");
            var auto = NewConnector();

            var result = await auto.PassAsync();

            Assert.Empty(result.Connected);
            Assert.Empty(manager.Connections);
            Assert.Equal(0, InitCount(plugin));
        }
    }
}
