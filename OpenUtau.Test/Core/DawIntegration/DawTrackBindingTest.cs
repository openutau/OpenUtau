using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.DawIntegration {
    /// <summary>
    /// v1.3 track identity on the wire: ids on <c>updateTracks</c>, the plugin's
    /// <c>bindingChanged</c> report, and <c>bindTrack</c> from OpenUtau.
    /// </summary>
    [Collection(DawIntegrationCollection.Name)]
    public class DawTrackBindingTest : IDisposable {
        private readonly string directory;
        private readonly UProject project;
        private readonly DawManager manager;
        private DawTestPlugin? plugin;

        public DawTrackBindingTest() {
            directory = Path.Combine(Path.GetTempPath(), "OpenUtauDawTest", Guid.NewGuid().ToString("N"));
            project = new UProject {
                FilePath = Path.Combine(Path.GetTempPath(), "track-binding-test.ustx"),
            };
            project.tracks.Clear();
            project.tracks.Add(new UTrack("Lead") { TrackNo = 0 });
            project.tracks.Add(new UTrack("Harmony") { TrackNo = 1 });
            manager = new DawManager(null, null, null) {
                UseTimerPump = false,
                ProjectSource = () => project,
            };
        }

        public void Dispose() {
            manager.Dispose();
            plugin?.Dispose();
            try {
                Directory.Delete(directory, recursive: true);
            } catch (Exception) {
                // A leftover temp directory is not worth failing a test over.
            }
        }

        private async Task<DawTestPlugin> ConnectAsync(string? apiVersion = null) {
            plugin = DawTestPlugin.Start("Plugin", directory, apiVersion);
            await manager.ConnectAsync(plugin.Advertisement);
            return plugin;
        }

        private DawConnectionInfo Info => Assert.Single(manager.Connections);

        private static async Task WaitUntil(Func<bool> condition, string what) {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!condition()) {
                if (DateTime.UtcNow > deadline) {
                    throw new TimeoutException($"Timed out waiting for {what}.");
                }
                await Task.Delay(20);
            }
        }

        [Fact]
        public async Task TracksCarryTheirIds() {
            var connected = await ConnectAsync();

            Assert.Equal(project.tracks.Select(t => t.Id), connected.Tracks.Select(t => t.Id));
            Assert.Equal(3, Info.NegotiatedMinor);
        }

        [Fact]
        public async Task IdsGoToAnOlderPluginToo() {
            // One payload serves every connection, so gating the id on the minor would strip it
            // from 1.3 plugins whenever a 1.2 plugin is connected as well.
            var connected = await ConnectAsync("1.2");

            Assert.Equal(project.tracks.Select(t => t.Id), connected.Tracks.Select(t => t.Id));
            Assert.Equal(2, Info.NegotiatedMinor);
        }

        [Fact]
        public async Task ThePluginsBindingIsReported() {
            var connected = await ConnectAsync();
            Assert.Null(Info.BoundTrackId);
            int changes = 0;
            manager.ConnectionsChanged += () => Interlocked.Increment(ref changes);

            await connected.SendBindingChangedAsync(project.tracks[1].Id, "Vocals");
            await WaitUntil(() => Info.BoundTrackId != null, "the binding");

            Assert.Equal(project.tracks[1].Id, Info.BoundTrackId);
            Assert.Equal("Vocals", Info.HostTrackName);
            // The event fires just after the state is stored, so wait for it too.
            await WaitUntil(() => Volatile.Read(ref changes) > 0, "ConnectionsChanged");

            await connected.SendBindingChangedAsync(null);
            await WaitUntil(() => Info.BoundTrackId == null, "the unbinding");
            Assert.Null(Info.HostTrackName);
        }

        [Fact]
        public async Task BindTrackAsksThePluginAndItsReportFollows() {
            var connected = await ConnectAsync();
            string harmony = project.tracks[1].Id;

            await manager.BindTrackAsync(connected.Port, harmony);

            Assert.Equal(harmony, connected.BoundTrackId);
            // BindTrackAsync returns only once the plugin has reported the binding.
            Assert.Equal(harmony, Info.BoundTrackId);
        }

        [Fact]
        public async Task BindTrackAcceptsAReportThatArrivesBeforeTheAnswer() {
            var connected = await ConnectAsync();
            connected.BindTrackReply = DawTestPlugin.BindReply.ReportFirst;
            string harmony = project.tracks[1].Id;

            await manager.BindTrackAsync(connected.Port, harmony);

            Assert.Equal(harmony, Info.BoundTrackId);
        }

        [Fact]
        public async Task ARefusedBindingThrowsAndChangesNothing() {
            var connected = await ConnectAsync();
            connected.BindTrackReply = DawTestPlugin.BindReply.Refuse;

            var error = await Assert.ThrowsAsync<DawProtocolException>(
                () => manager.BindTrackAsync(connected.Port, project.tracks[1].Id));

            Assert.Contains("refused", error.Message);
            Assert.Null(Info.BoundTrackId);
            Assert.Equal(DawConnectionState.Connected, Info.State);
        }

        [Fact]
        public async Task ABindingThatIsNeverReportedTimesOut() {
            var connected = await ConnectAsync();
            connected.BindTrackReply = DawTestPlugin.BindReply.NeverReport;
            manager.BindConfirmTimeout = TimeSpan.FromMilliseconds(200);

            var error = await Assert.ThrowsAsync<DawProtocolException>(
                () => manager.BindTrackAsync(connected.Port, project.tracks[1].Id));

            Assert.Contains("did not report", error.Message);
            Assert.Null(Info.BoundTrackId);
            // A slow report is not a broken connection.
            Assert.Equal(DawConnectionState.Connected, Info.State);
        }

        [Fact]
        public async Task OlderAndNewerPluginsShareOneProject() {
            using var older = DawTestPlugin.Start("Older", directory, "1.2");
            using var newer = DawTestPlugin.Start("Newer", directory);
            project.tracks[0].RendererSettings.renderer = "DIFFSINGER";
            await manager.ConnectAsync(older.Advertisement);
            await manager.ConnectAsync(newer.Advertisement);

            // A track edit goes out once, to both, shaped for the lowest minor (1.2): ids are
            // sent to both because they are additive, and the 1.2 fields are present.
            await manager.SyncAsync(DawSyncKind.Tracks);
            await older.WaitForCountAsync(DawMessageKind.UpdateTracks, 2);
            await newer.WaitForCountAsync(DawMessageKind.UpdateTracks, 2);
            foreach (var peer in new[] { older, newer }) {
                Assert.Equal(project.tracks.Select(t => t.Id), peer.Tracks.Select(t => t.Id));
                // A field omitted on the wire reads back as its default, the empty string,
                // so a real value is what proves the field was sent.
                Assert.Equal("DIFFSINGER", peer.Tracks[0].Engine);
            }

            // bindTrack is only for the peer that negotiated 1.3; the older one is never sent it.
            await manager.BindTrackAsync(newer.Port, project.tracks[1].Id);
            await Assert.ThrowsAsync<DawProtocolException>(
                () => manager.BindTrackAsync(older.Port, project.tracks[1].Id));
            Assert.DoesNotContain(DawMessageKind.BindTrack, older.Received);

            var infos = manager.Connections;
            Assert.Equal(2, infos.Single(i => i.Port == older.Port).NegotiatedMinor);
            Assert.Null(infos.Single(i => i.Port == older.Port).BoundTrackId);
            Assert.Equal(project.tracks[1].Id, infos.Single(i => i.Port == newer.Port).BoundTrackId);
        }

        [Fact]
        public async Task ASharedPayloadIsShapedForTheLowestMinor() {
            // With a 1.1 peer connected, the shared track list drops the 1.2 fields for every
            // peer, the 1.3 one included; the 1.3 id stays, because it is always sent.
            using var oldest = DawTestPlugin.Start("Oldest", directory, "1.1");
            using var newer = DawTestPlugin.Start("Newer", directory);
            project.tracks[0].RendererSettings.renderer = "DIFFSINGER";
            await manager.ConnectAsync(oldest.Advertisement);
            await manager.ConnectAsync(newer.Advertisement);

            await manager.SyncAsync(DawSyncKind.Tracks);
            await oldest.WaitForCountAsync(DawMessageKind.UpdateTracks, 2);
            await newer.WaitForCountAsync(DawMessageKind.UpdateTracks, 2);

            foreach (var peer in new[] { oldest, newer }) {
                Assert.Equal(project.tracks.Select(t => t.Id), peer.Tracks.Select(t => t.Id));
                // Omitted on the wire, so it reads back as the default instead of the value.
                Assert.Equal(string.Empty, peer.Tracks[0].Engine);
            }
        }

        /// <summary>A document edit, as far as the command stream is concerned.</summary>
        private sealed class FakeEdit : UCommand {
            public override void Execute() { }
            public override void Unexecute() { }
            public override string ToString() => "fake edit";
        }

        private async Task<(DawTestPlugin first, DawTestPlugin joining, Task connecting)> StartHeldHandshakeAsync() {
            var first = await ConnectAsync();
            var joining = DawTestPlugin.Start("Joining", directory, "1.2");
            joining.HoldInit = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var connecting = manager.ConnectAsync(joining.Advertisement);
            await joining.WaitForAsync(DawMessageKind.Init);
            return (first, joining, connecting);
        }

        [Fact]
        public async Task APeerStillHandshakingGetsNoBroadcast() {
            var (first, joining, connecting) = await StartHeldHandshakeAsync();
            using var _ = joining;

            // Not usable yet: it has no negotiated minor and receives no streams.
            Assert.Equal(DawConnectionState.Connecting,
                manager.Connections.Single(i => i.Port == joining.Port).State);

            // Syncs while the second peer is still in init reach only the first one. The
            // joining peer gets the state from its own post-init syncs, shaped for its minor;
            // the project did not change, so the init baseline is still current.
            await manager.SyncAsync(DawSyncKind.Ustx);
            await manager.SyncAsync(DawSyncKind.Tracks);
            await first.WaitForCountAsync(DawMessageKind.UpdateTracks, 2);
            Assert.Contains(DawMessageKind.UpdateUstx, first.Received);

            joining.HoldInit!.SetResult(true);
            await connecting;

            Assert.Equal(
                new[] { DawMessageKind.Init, DawMessageKind.UpdateTracks, DawMessageKind.UpdateProjectInfo, DawMessageKind.UpdatePartLayout },
                joining.Received.ToArray());
            var joined = manager.Connections.Single(i => i.Port == joining.Port);
            Assert.Equal(2, joined.NegotiatedMinor);
            Assert.Equal(DawConnectionState.Connected, joined.State);
        }

        [Fact]
        public async Task AnEditDuringAHandshakeIsNotLostForThatPeer() {
            var (first, joining, connecting) = await StartHeldHandshakeAsync();
            using var _ = joining;

            // The edit lands after the joining peer's baseline was serialized, and the pump
            // sends (and so consumes) the USTX stream while that peer is still in init.
            project.tracks[0].TrackName = "Lead (edited)";
            manager.OnNext(new FakeEdit(), false);
            await manager.SyncAsync(DawSyncKind.Ustx);
            await first.WaitForAsync(DawMessageKind.UpdateUstx);

            joining.HoldInit!.SetResult(true);
            await connecting;

            Assert.Equal(
                new[] { DawMessageKind.Init, DawMessageKind.UpdateUstx, DawMessageKind.UpdateTracks,
                    DawMessageKind.UpdateProjectInfo, DawMessageKind.UpdatePartLayout },
                joining.Received.ToArray());
            Assert.Contains("Lead (edited)", joining.Ustx);
        }

        [Fact]
        public async Task ADroppedNewerPeerNoLongerCountsAsRememberingIds() {
            using var older = DawTestPlugin.Start("Older", directory, "1.2");
            using var newer = DawTestPlugin.Start("Newer", directory);
            await manager.ConnectAsync(older.Advertisement);
            await manager.ConnectAsync(newer.Advertisement);
            // The newer peer dies and cannot come back; its connection waits on the ladder.
            newer.StopListening();
            newer.DropConnection();
            await WaitUntil(() => manager.Connections.Single(i => i.Port == newer.Port).State
                == DawConnectionState.Reconnecting, "the newer peer to drop");

            // As after opening a project saved before track ids existed.
            project.TrackIdsUnsaved = true;
            await manager.SyncAsync(DawSyncKind.Tracks);
            await older.WaitForCountAsync(DawMessageKind.UpdateTracks, 2);

            // Only the 1.2 peer received the ids, and it forgets them.
            Assert.False(project.TrackIdsModified);
        }

        [Fact]
        public async Task ABindingWaitEndsWhenTheConnectionDrops() {
            var connected = await ConnectAsync();
            connected.BindTrackReply = DawTestPlugin.BindReply.NeverReport;
            manager.BindConfirmTimeout = TimeSpan.FromSeconds(30);

            var binding = manager.BindTrackAsync(connected.Port, project.tracks[1].Id);
            await connected.WaitForAsync(DawMessageKind.BindTrack);
            await WaitUntil(() => connected.BoundTrackId != null, "the plugin to answer");
            connected.StopListening();
            connected.DropConnection();

            var error = await Assert.ThrowsAsync<DawProtocolException>(() => binding);
            Assert.Contains("lost", error.Message);
        }

        [Fact]
        public async Task SharingMadeUpIdsPublishesOneTitleRefresh() {
            var published = new System.Collections.Concurrent.ConcurrentQueue<UCommand>();
            manager.PublishCommand = published.Enqueue;
            project.Saved = true;
            project.TrackIdsUnsaved = true;

            await ConnectAsync();
            await manager.SyncAsync(DawSyncKind.Tracks);

            // Once, when the flag is first set; later track syncs find it already set.
            Assert.Single(published.OfType<TrackIdsModifiedNotification>());
            Assert.True(project.TrackIdsModified);
        }

        [Fact]
        public async Task BindTrackNeedsAPluginThatSpeaksIt() {
            var connected = await ConnectAsync("1.2");

            await Assert.ThrowsAsync<DawProtocolException>(
                () => manager.BindTrackAsync(connected.Port, project.tracks[0].Id));
            Assert.DoesNotContain(DawMessageKind.BindTrack, connected.Received);
        }

        [Fact]
        public async Task BindTrackRejectsAnUnknownTrack() {
            var connected = await ConnectAsync();

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => manager.BindTrackAsync(connected.Port, "tnosuchtrack"));
            Assert.DoesNotContain(DawMessageKind.BindTrack, connected.Received);
        }

        [Fact]
        public async Task IdsMadeUpOnLoadMarkTheProjectModifiedOnceSent() {
            // As after opening a project saved before track ids existed.
            project.Saved = true;
            project.TrackIdsUnsaved = true;

            await ConnectAsync();

            Assert.True(project.TrackIdsModified);
            // Saved means "has a file", which is still true; only the changes are unsaved.
            Assert.True(project.Saved);
        }

        [Fact]
        public async Task AnOlderPluginDoesNotMakeMadeUpIdsWorthSaving() {
            // A 1.2 plugin binds by position and forgets the ids it is sent.
            project.TrackIdsUnsaved = true;

            await ConnectAsync("1.2");

            Assert.False(project.TrackIdsModified);
            Assert.True(project.TrackIdsUnsaved);
        }

        [Fact]
        public async Task ASavedProjectStaysUnmodified() {
            project.Saved = true;

            await ConnectAsync();

            Assert.False(project.TrackIdsModified);
        }

        [Fact]
        public async Task ABindingIsForgottenWhenThePluginReconnects() {
            var connected = await ConnectAsync();
            await connected.SendBindingChangedAsync(project.tracks[0].Id);
            await WaitUntil(() => Info.BoundTrackId != null, "the binding");

            // The reconnect ladder reuses the connection; the plugin on the other end may be
            // another build now, and it re-reports its binding after init anyway.
            connected.ExpectReconnect();
            connected.DropConnection();
            await connected.WaitForConnectionAsync();
            await WaitUntil(() => Info.State == DawConnectionState.Connected && Info.BoundTrackId == null,
                "the reconnected, unbound connection");
        }
    }
}
