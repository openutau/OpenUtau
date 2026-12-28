using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.DawIntegration {
    /// <summary>
    /// Connects plugin instances as soon as they are advertised, so a DAW project with several
    /// OpenUtau Bridge instances needs no trip to the DAW Integration dialog. Off by default;
    /// the dialog's checkbox turns it on and stores the choice in the preferences.
    /// </summary>
    /// <remarks>
    /// A pass scans the discovery directory and hands every new compatible advertisement to
    /// <see cref="DawManager.ConnectAllAsync"/>. Passes run when an advertisement is written
    /// (a <see cref="FileSystemWatcher"/>, debounced), when the project is saved or loaded,
    /// and on a slow poll that covers events the watcher drops. Nothing here shows a dialog:
    /// an unsaved project simply waits for its first save, and failures are logged.
    /// <para>
    /// A plugin is not retried after it fails until it rewrites its advertisement, so one
    /// that keeps refusing is not hammered. A plugin the user disconnects by hand is left
    /// alone until its advertisement goes away (the instance is unloaded), so a manual
    /// disconnect sticks.
    /// </para>
    /// <para>
    /// Scans delete stale advertisements, as the dialog's Refresh does. That is safe because
    /// a plugin publishes its file only once its port is bound (PROTOCOL.md §4).
    /// </para>
    /// </remarks>
    public sealed class DawAutoConnector : SingletonBase<DawAutoConnector>, ICmdSubscriber, IDisposable {
        public static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(250);
        public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(5);

        /// <summary>An advertisement passes leave alone.</summary>
        private sealed class SkipEntry {
            /// <summary>The advertisement file, when known.</summary>
            public string? FilePath;
            /// <summary>The file's write time when it failed or was disconnected; a rewrite
            /// ends the skip. <see cref="DateTime.MinValue"/> when unknown.</summary>
            public DateTime WriteTime;
            /// <summary>A manual disconnect: skipped until the advertisement goes away, or is
            /// rewritten by a new plugin instance on the same port.</summary>
            public bool UntilGone;
        }

        private readonly DawManager manager;
        private readonly DawServerFinder finder;
        private readonly TimeSpan debounce;
        private readonly TimeSpan pollInterval;
        private readonly object lockObj = new object();
        /// <summary>
        /// Guards the DocManager subscription only, so DocManager's subscriber lock is never
        /// taken while <see cref="lockObj"/> is held. <see cref="OnNext"/> runs under that
        /// subscriber lock and takes <see cref="lockObj"/>; the reverse order never happens.
        /// </summary>
        private readonly object subscriptionLock = new object();
        private readonly SemaphoreSlim passGate = new SemaphoreSlim(1, 1);

        /// <summary>By port.</summary>
        private readonly Dictionary<int, SkipEntry> skipped = new Dictionary<int, SkipEntry>();

        /// <summary>Port → advertisement, from the last successful scan.</summary>
        private Dictionary<int, DawServer> lastSeen = new Dictionary<int, DawServer>();

        private FileSystemWatcher? watcher;
        private Timer? timer;
        private CancellationTokenSource? running;
        private bool enabled;
        private bool subscribed;
        private bool disposed;
        /// <summary>A trigger arrived after the running pass scanned; run again soon, not at
        /// the next poll.</summary>
        private bool rerunRequested;
        /// <summary>Bumped every time auto-connect is turned on. A pass that started under an
        /// older value was switched off meanwhile, whatever token it was given.</summary>
        private int generation;
        /// <summary>When the timer is set to fire next (UTC); <see cref="DateTime.MaxValue"/>
        /// once it fired or was stopped. Lets the end of a pass keep a sooner run armed.</summary>
        private DateTime armedFor = DateTime.MaxValue;

        private DawAutoConnector() : this(DawManager.Inst, DawServerFinder.Default) { }

        public DawAutoConnector(DawManager manager, DawServerFinder finder,
            TimeSpan? debounce = null, TimeSpan? pollInterval = null) {
            this.manager = manager;
            this.finder = finder;
            this.debounce = debounce ?? DefaultDebounce;
            this.pollInterval = pollInterval ?? DefaultPollInterval;
        }

        /// <summary>Raised after every pass that ran while enabled, on a pool thread.</summary>
        public event Action<DawConnectAllResult>? PassCompleted;

        /// <summary>Turning it on runs a pass right away; turning it off leaves existing
        /// connections alone and abandons the plugins a running pass had not reached.</summary>
        public bool Enabled {
            get {
                lock (lockObj) {
                    return enabled;
                }
            }
            set {
                lock (lockObj) {
                    if (disposed || enabled == value) {
                        return;
                    }
                    enabled = value;
                    if (value) {
                        Start();
                    } else {
                        Stop();
                    }
                }
                // Outside lockObj: DocManager takes its own lock in Add/RemoveSubscriber.
                SyncSubscription();
            }
        }

        /// <summary>Brings the DocManager subscription in line with <see cref="Enabled"/>.
        /// Safe to race: each call applies the latest state.</summary>
        private void SyncSubscription() {
            lock (subscriptionLock) {
                bool want;
                lock (lockObj) {
                    want = enabled && !disposed;
                }
                if (want && !subscribed) {
                    DocManager.Inst.AddSubscriber(this);
                    subscribed = true;
                } else if (!want && subscribed) {
                    DocManager.Inst.RemoveSubscriber(this);
                    subscribed = false;
                }
            }
        }

        /// <summary>
        /// Keeps passes from reconnecting what the user just disconnected, for as long as that
        /// plugin instance stays advertised.
        /// </summary>
        public void Skip(int port) {
            DawServer? server;
            lock (lockObj) {
                lastSeen.TryGetValue(port, out server);
            }
            if (server == null) {
                // Connected by hand before any pass saw it: look the advertisement up now, so
                // the skip ends with this instance rather than whenever the port goes away.
                server = Scan()?.FirstOrDefault(s => s.Port == port);
            }
            if (server != null) {
                Skip(server);
                return;
            }
            lock (lockObj) {
                skipped[port] = new SkipEntry { UntilGone = true, WriteTime = DateTime.MinValue };
            }
        }

        /// <summary>
        /// Keeps passes from reconnecting this plugin instance: until its advertisement goes
        /// away, or is rewritten by a new instance that bound the same port.
        /// </summary>
        public void Skip(DawServer server) {
            var entry = new SkipEntry {
                FilePath = server.FilePath,
                WriteTime = WriteTimeOf(server),
                UntilGone = true,
            };
            lock (lockObj) {
                skipped[server.Port] = entry;
            }
        }

        /// <summary>Forgets every skip, e.g. when the user asks to connect all.</summary>
        public void ClearSkips() {
            lock (lockObj) {
                skipped.Clear();
            }
        }

        // Called with lockObj held.
        private void Start() {
            // Disconnects made while this was off were not about auto-connect.
            skipped.Clear();
            generation++;
            running = new CancellationTokenSource();
            timer ??= new Timer(_ => {
                lock (lockObj) {
                    armedFor = DateTime.MaxValue;
                }
                FireAndForget(PassAsync(CurrentToken()));
            });
            try {
                if (OperatingSystem.IsWindows()) {
                    Directory.CreateDirectory(finder.Directory);
                } else {
                    // Owner-only from the start, as DawServerFinder requires (§11).
                    Directory.CreateDirectory(finder.Directory,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
                watcher = new FileSystemWatcher(finder.Directory, "*.json") {
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
                };
                watcher.Created += OnDirectoryChanged;
                watcher.Changed += OnDirectoryChanged;
                watcher.Renamed += OnDirectoryChanged;
                // An unloaded plugin deletes its advertisement; a pass then ends its skip.
                watcher.Deleted += OnDirectoryChanged;
                watcher.Error += OnWatcherError;
                watcher.EnableRaisingEvents = true;
            } catch (Exception e) {
                // The poll still finds plugins, only later.
                Log.Warning(e, $"DAW: cannot watch '{finder.Directory}'; falling back to polling.");
                watcher?.Dispose();
                watcher = null;
            }
            Arm(TimeSpan.Zero, onlyIfSooner: false);
            Log.Information("DAW: auto-connect on.");
        }

        // Called with lockObj held.
        private void Stop() {
            // Cancelled, not disposed: a pass still in flight holds this token, and a disposed
            // source can surface as an ObjectDisposedException instead of a cancellation, which
            // a pass would record as a plugin failure. Without a timer, the source holds nothing
            // that needs disposing.
            running?.Cancel();
            running = null;
            watcher?.Dispose();
            watcher = null;
            timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            armedFor = DateTime.MaxValue;
            Log.Information("DAW: auto-connect off.");
        }

        private CancellationToken CurrentToken() {
            lock (lockObj) {
                return running?.Token ?? new CancellationToken(canceled: true);
            }
        }

        private void OnDirectoryChanged(object sender, FileSystemEventArgs e) => Schedule(debounce);

        private void OnWatcherError(object sender, ErrorEventArgs e) {
            Log.Warning(e.GetException(), "DAW: discovery watcher overflowed; rescanning.");
            Schedule(debounce);
        }

        /// <summary>A save gives an unsaved project the path a connection needs; a load is a
        /// new project that may have been waiting for one.</summary>
        public void OnNext(UCommand cmd, bool isUndo) {
            if (cmd is SaveProjectNotification || cmd is LoadProjectNotification) {
                Schedule(debounce);
            }
        }

        private void Schedule(TimeSpan delay) {
            lock (lockObj) {
                rerunRequested = true;
                if (enabled && !disposed) {
                    // A debounce: every trigger restarts the wait.
                    Arm(delay, onlyIfSooner: false);
                }
            }
        }

        private void ScheduleNext() {
            lock (lockObj) {
                if (enabled && !disposed) {
                    // Only ever sooner: turning auto-connect back on (or a trigger) may have armed
                    // a run while this pass was finishing, and pushing that run out to the next
                    // poll would leave new plugins waiting for it.
                    Arm(rerunRequested ? debounce : pollInterval, onlyIfSooner: true);
                }
            }
        }

        // Called with lockObj held.
        private void Arm(TimeSpan delay, bool onlyIfSooner) {
            if (timer == null) {
                return;
            }
            var due = DateTime.UtcNow + delay;
            if (onlyIfSooner && armedFor <= due) {
                return;
            }
            armedFor = due;
            timer.Change(delay, Timeout.InfiniteTimeSpan);
        }

        /// <summary>
        /// One scan-and-connect pass. Public so tests can drive it; overlapping calls run one
        /// after the other.
        /// </summary>
        public async Task<DawConnectAllResult> PassAsync(CancellationToken cancellation = default) {
            var result = new DawConnectAllResult();
            await passGate.WaitAsync(cancellation);
            int startedIn;
            try {
                lock (lockObj) {
                    if (!enabled) {
                        return result;
                    }
                    rerunRequested = false;
                    startedIn = generation;
                }
                // DawUstx refuses an unsaved project, and the error is the user's to see only
                // when they connect by hand. Here the save notification brings us back.
                if (string.IsNullOrEmpty(manager.ProjectSource()?.FilePath)) {
                    return result;
                }
                var found = Scan();
                if (found == null) {
                    return result;
                }
                lock (lockObj) {
                    // Not ToDictionary: two advertisements may name one port (a stale file whose
                    // port was reused), and that must not fail every pass.
                    lastSeen = new Dictionary<int, DawServer>();
                    foreach (var server in found) {
                        lastSeen[server.Port] = server;
                    }
                    foreach (var (port, entry) in skipped.ToList()) {
                        bool gone = entry.FilePath != null
                            ? !File.Exists(entry.FilePath)
                            : !lastSeen.ContainsKey(port);
                        if (gone) {
                            skipped.Remove(port);
                        }
                    }
                }
                // Asked again right before each connect: the user may disconnect a plugin while
                // an earlier one is still handshaking.
                result = await manager.ConnectAllAsync(found, cancellation, server => !IsSkipped(server));
                lock (lockObj) {
                    // A pass that was switched off while connecting did not finish its work, so
                    // nothing it saw may hold a plugin back once auto-connect is on again. The
                    // generation catches an off-and-on that a caller's token does not show.
                    if (cancellation.IsCancellationRequested || !enabled || generation != startedIn) {
                        return result;
                    }
                    foreach (var server in result.Failed.Select(f => f.Server).Concat(result.Incompatible)) {
                        if (skipped.TryGetValue(server.Port, out var existing) && existing.UntilGone) {
                            continue;
                        }
                        skipped[server.Port] = new SkipEntry {
                            FilePath = server.FilePath,
                            WriteTime = WriteTimeOf(server),
                        };
                    }
                }
                foreach (var server in result.Connected) {
                    Log.Information($"DAW: auto-connected to {server}.");
                }
            } catch (MessageCustomizableException e) {
                Log.Information($"DAW: auto-connect waits: {e.Message}");
            } catch (OperationCanceledException) when (cancellation.IsCancellationRequested) {
                throw;
            } catch (Exception e) {
                Log.Warning(e, "DAW: auto-connect pass failed.");
            } finally {
                passGate.Release();
                ScheduleNext();
            }
            PassCompleted?.Invoke(result);
            return result;
        }

        private bool IsSkipped(DawServer server) {
            lock (lockObj) {
                if (!skipped.TryGetValue(server.Port, out var entry)) {
                    return false;
                }
                if (entry.FilePath != null && entry.FilePath != server.FilePath) {
                    // A different advertisement now holds the port.
                    skipped.Remove(server.Port);
                    return false;
                }
                if (entry.WriteTime == DateTime.MinValue && entry.UntilGone) {
                    // Disconnected before any scan saw it: skipped until the port goes away.
                    return true;
                }
                if (entry.WriteTime == WriteTimeOf(server)) {
                    return true;
                }
                skipped.Remove(server.Port);
                return false;
            }
        }

        /// <summary>Null when the scan itself failed, so no skip is dropped on bad data.</summary>
        private List<DawServer>? Scan() {
            try {
                return finder.Scan();
            } catch (Exception e) {
                Log.Warning(e, $"DAW: scanning '{finder.Directory}' failed.");
                return null;
            }
        }

        private static DateTime WriteTimeOf(DawServer server) {
            try {
                return File.GetLastWriteTimeUtc(server.FilePath);
            } catch (Exception) {
                return DateTime.MinValue;
            }
        }

        private static void FireAndForget(Task task) {
            task.ContinueWith(t => Log.Warning(t.Exception, "DAW: auto-connect pass faulted."),
                TaskContinuationOptions.OnlyOnFaulted);
        }

        public void Dispose() {
            lock (lockObj) {
                if (disposed) {
                    return;
                }
                if (enabled) {
                    Stop();
                }
                enabled = false;
                disposed = true;
                timer?.Dispose();
                timer = null;
            }
            SyncSubscription();
        }
    }
}
