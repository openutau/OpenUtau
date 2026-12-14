using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Api;
using OpenUtau.Classic;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Lib;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core {
    public struct ValidateOptions {
        public bool SkipTiming;
        public UPart Part;
        public bool SkipPhonemizer;
        public bool SkipPhoneme;
    }

    public class DocManager : SingletonBase<DocManager> {
        DocManager() {
            Project = new UProject();
        }

        private Thread mainThread;
        private TaskScheduler mainScheduler;

        public int playPosTick = 0;
        public int rangeStartTick = 0;
        public int rangeEndTick = 0;

        private readonly List<WarningNotification> warnings = new List<WarningNotification>();
        public IReadOnlyList<WarningNotification> Warnings => warnings;

        private Action<Action>? postOnUIThread;
        public TaskScheduler MainScheduler => mainScheduler;
        public Action<Action>? PostOnUIThread {
            get => postOnUIThread;
            set {
                postOnUIThread = value;
                Execution.AppSession.Current.Lanes.ConfigureUi(mainThread, value);
            }
        }
        /// <summary>
        /// Set by the app to run an action at the start of the next frame, so
        /// commands validate once per frame (see <see cref="QueueValidate"/>).
        /// </summary>
        public Action<Action>? RequestFrame { get; set; }

        /// <summary>
        /// Monotonic revision of the mutable document; bumped by every
        /// committed write on the UI thread.
        /// </summary>
        public Pipeline.DocRevision Revision { get; private set; } = new Pipeline.DocRevision(0);
        private void BumpRevision() {
            Revision = new Pipeline.DocRevision(Revision.Value + 1);
            Pipeline.DocumentSnapshotStore.Inst.SetRevision(Revision);
        }

        private void PublishProjectDoc() {
            var session = Execution.AppSession.Current;
            var singers = session.Singers;
            foreach (var track in Project.tracks) {
                if (track.Singer != null) {
                    singers.GetOrCapture(track.Singer);
                }
            }
            var previousParts = session.DocStore.Doc.Parts;
            var published = session.DocStore.PublishFromMutable(Project);
            if (published.Doc.Parts != previousParts && previousParts.Length > 0) {
                session.WorkGraph.PruneMissingParts(published.Doc);
            }
        }

        private void RefreshSingerSnapshots() {
            var store = Execution.AppSession.Current.Singers;
            store.Clear();
            foreach (var track in Project.tracks) {
                if (track.Singer != null) {
                    store.GetOrCapture(track.Singer);
                }
            }
        }

        /// <summary>
        /// Test seam: when set, commands are routed here instead of the normal
        /// main-thread post/execute path.
        /// </summary>
        internal Action<UCommand> CommandSink { get; set; }

        /// <summary>
        /// Test seam: installs a project without the load notification; returns the
        /// previous one for restoration.
        /// </summary>
        internal UProject TakeProjectForTest(UProject project) {
            var previous = Project;
            Project = project;
            return previous;
        }
        public Plugin[] Plugins { get; private set; }
        public PhonemizerFactory[] PhonemizerFactories { get; private set; }
        public UProject Project { get; private set; }
        public bool HasOpenUndoGroup => undoGroup != null;
        public List<UPart>? PartsClipboard { get; set; }
        public List<UNote>? NotesClipboard { get; set; }
        public CurveSelection? CurvesClipboard { get; set; }
        internal PhonemizerRunner PhonemizerRunner { get; private set; }

        /// <summary>
        /// Test seam: installs a phonemizer runner for the duration of a test.
        /// </summary>
        internal void SetPhonemizerRunnerForTest(PhonemizerRunner runner) {
            PhonemizerRunner = runner;
        }
        public List<Type> ExternalBatchEditTypes { get; private set; } = new List<Type>();

        public void Initialize(Thread mainThread, TaskScheduler mainScheduler) {
            AppDomain.CurrentDomain.UnhandledException += new UnhandledExceptionEventHandler((sender, args) => {
                CrashSave();
            });
            SearchAllPlugins();
            SearchAllLegacyPlugins();
            this.mainThread = mainThread;
            this.mainScheduler = mainScheduler;
            Execution.ThreadGuard.SetUiThread(mainThread);
            Execution.AppSession.Current.Lanes.ConfigureUi(mainThread, postOnUIThread);
            PhonemizerRunner = new PhonemizerRunner();
            // The phrase source builder installs itself as the current worker;
            // without one, parts build their phrases inline.
            new Pipeline.PhraseSourceBuilder();
            RealTimePitchGenerationService.Inst.Initialize();
        }

        public void SearchAllLegacyPlugins() {
            try {
                var stopWatch = Stopwatch.StartNew();
                Plugins = PluginLoader.LoadAll(PathManager.Inst.PluginsPath);
                stopWatch.Stop();
                Log.Information($"Search all legacy plugins: {stopWatch.Elapsed}");
            } catch (Exception e) {
                Log.Error(e, "Failed to search legacy plugins.");
                Plugins = new Plugin[0];
            }
        }

        public void SearchAllPlugins() {
            const string kBuiltin = "OpenUtau.Plugin.Builtin.dll";
            var stopWatch = Stopwatch.StartNew();
            var files = new List<string>();
            try {
                files.Add(Path.Combine(Path.GetDirectoryName(AppContext.BaseDirectory), kBuiltin));
                Directory.CreateDirectory(PathManager.Inst.PluginsPath);
                string oldBuiltin = Path.Combine(PathManager.Inst.PluginsPath, kBuiltin);
                if (File.Exists(oldBuiltin)) {
                    File.Delete(oldBuiltin);
                }
                SearchPluginInternal(PathManager.Inst.PluginsPath, files);
            } catch (Exception e) {
                Log.Error(e, "Failed to search plugins.");
            }
            foreach (var file in files) {
                Assembly assembly;
                try {
                    if (!LibraryLoader.IsManagedAssembly(file)) {
                        Log.Information($"Skipping {file}");
                        continue;
                    }
                    assembly = Assembly.LoadFile(file);
                    foreach (var type in assembly.GetExportedTypes()) {
                        if (!type.IsAbstract && type.IsSubclassOf(typeof(Phonemizer))) {
                            PhonemizerFactory.Get(type);
                        }
                        if (Path.GetFileName(file) != kBuiltin
                            && typeof(BatchEdit).IsAssignableFrom(type)
                            && !type.IsInterface
                            && !type.IsAbstract
                            && type.GetConstructor(Type.EmptyTypes) != null) {
                            ExternalBatchEditTypes.Add(type);
                        }
                    }
                } catch (Exception e) {
                    Log.Warning(e, $"Failed to load {file}.");
                    continue;
                }
            }
            foreach (var type in GetType().Assembly.GetExportedTypes()) {
                if (!type.IsAbstract && type.IsSubclassOf(typeof(Phonemizer))) {
                    PhonemizerFactory.Get(type);
                }
            }
            try {
                Js.JsPhonemizerFactory.RegisterInstalled();
            } catch (Exception e) {
                Log.Error(e, "Failed to search JavaScript phonemizers.");
            }
            PhonemizerFactory.BuildList();
            stopWatch.Stop();
            Log.Information($"Search all plugins: {stopWatch.Elapsed}");
        }

        /// <summary>
        /// Loads the JavaScript phonemizers of the installed packages again, and gives the tracks
        /// using one a new instance, so edits to a script take effect without a restart.
        /// A track whose phonemizer no longer loads keeps its old instance.
        /// </summary>
        private void ReloadJsPhonemizers() {
            try {
                Js.JsPhonemizerFactory.RegisterInstalled();
            } catch (Exception e) {
                Log.Error(e, "Failed to search JavaScript phonemizers.");
            }
            PhonemizerFactory.BuildList();
            foreach (var track in Project.tracks) {
                if (track.Phonemizer is Js.JsPhonemizer && PhonemizerFactory.Get(track.Phonemizer.Id) is PhonemizerFactory factory) {
                    track.Phonemizer = factory.Create();
                }
            }
            foreach (var part in Project.parts.OfType<UVoicePart>()) {
                part.ResetOverridePhonemizers();
            }
        }

        private void SearchPluginInternal(string path, List<string> result) {
            if (Directory.EnumerateFiles(path, "plugin.txt", SearchOption.TopDirectoryOnly).Any()) {
                return;
            }
            result.AddRange(Directory.EnumerateFiles(path, "*.dll", SearchOption.TopDirectoryOnly));
            var directories = Directory.EnumerateDirectories(path, "*", SearchOption.TopDirectoryOnly);
            foreach (var directory in directories) {
                SearchPluginInternal(directory, result);
            }
        }

        #region Command Queue

        readonly Deque<UCommandGroup> undoQueue = new Deque<UCommandGroup>();
        readonly Deque<UCommandGroup> redoQueue = new Deque<UCommandGroup>();
        UCommandGroup? undoGroup = null;
        // Validation owed by the commands since the last frame, merged into one.
        ValidateOptions? pendingValidate;
        UCommandGroup? savedPoint = null;
        UCommandGroup? autosavedPoint = null;
        public bool Recovered { get; set; } = false; // Flag to not overwrite backup file

        public bool ChangesSaved {
            get {
                return (Project.Saved || (Project.tracks.Count <= 1 && Project.parts.Count == 0)) &&
                    (undoQueue.Count > 0 && savedPoint == undoQueue.Last() || undoQueue.Count == 0 && savedPoint == null) &&
                    !Recovered;
            }
        }


        private readonly Lazy<Execution.KeyedCoalescer<string>> autoSaveCoalescer =
            new Lazy<Execution.KeyedCoalescer<string>>(
                () => new Execution.KeyedCoalescer<string>(Execution.AppSession.Current.Lanes.Save));

        private static string ResolveBackupPath(Doc.ProjectDoc doc, string suffix, out string filename) {
            bool untitled = string.IsNullOrEmpty(doc.FilePath);
            if (untitled) {
                Directory.CreateDirectory(PathManager.Inst.BackupsPath);
            }
            string dir = untitled
                ? PathManager.Inst.BackupsPath
                : Path.GetDirectoryName(doc.FilePath);
            filename = untitled
                ? "Untitled"
                : Path.GetFileNameWithoutExtension(doc.FilePath);
            return Path.Join(dir, filename + suffix);
        }

        public async Task<bool> SaveProjectAsync(string? path = null) {
            Execution.ThreadGuard.AssertUi();
            string targetPath = string.IsNullOrEmpty(path) ? Project.FilePath : path;
            if (string.IsNullOrEmpty(targetPath)) {
                return false;
            }
            var capturedUndo = undoQueue.Count > 0 ? undoQueue.Last() : null;
            var published = Execution.AppSession.Current.DocStore.PublishFromMutable(Project);
            var docToSave = published.Doc.FilePath == targetPath
                ? published.Doc
                : published.Doc with { FilePath = targetPath };
            try {
                await Execution.AppSession.Current.Lanes.RunAsync(Format.Ustx.SaveProjectWorkUnit.Shared, (targetPath, docToSave)).ConfigureAwait(false);
            } catch (Exception ex) {
                var e = new MessageCustomizableException($"Failed to save ustx: {targetPath}", $"<translate:errors.failed.save>: {targetPath}", ex);
                ExecuteCmd(new ErrorMessageNotification(e));
                return false;
            }

            await Execution.AppSession.Current.Lanes.Ui.RunAsync(() => {
                Execution.ThreadGuard.AssertUi();
                Project.FilePath = targetPath;
                Project.Saved = true;
                Recovered = false;
                if (capturedUndo != null) {
                    savedPoint = capturedUndo;
                    autosavedPoint = capturedUndo;
                }
                Preferences.Default.RecoveryPath = string.Empty;
                Preferences.Save();
                PublishProjectDoc();
                Publish(new SaveProjectNotification(targetPath));
            }).ConfigureAwait(false);
            return true;
        }

        private void CrashSave() {
            try {
                var doc = Execution.AppSession.Current.DocStore.Doc;
                if (doc.Id == Guid.Empty) {
                    if (Project == null) {
                        Log.Warning("Crash save project is null.");
                        return;
                    }
                    doc = Doc.MutableProjectBridge.FromMutable(Project);
                }
                string backup = ResolveBackupPath(doc, "-backup.ustx", out _);
                Log.Information($"Saving backup {backup}.");
                Format.Ustx.Save(backup, doc);
                Preferences.Default.RecoveryPath = backup;
                Preferences.Save();
                Log.Information($"Saved backup {backup}.");
            } catch (Exception e) {
                Log.Error(e, "Save backup failed.");
            }
        }

        /// <returns>Returns translatable key for progress bar, or empty string.</returns>
        public string AutoSave() {
            if (Project == null || undoQueue.LastOrDefault() == autosavedPoint) {
                return string.Empty;
            }
            Doc.PublishedDoc published;
            string backup;
            UCommandGroup? capturedUndo;
            try {
                published = Execution.AppSession.Current.DocStore.Current;
                if (published.Doc.Id != Project.Id) {
                    published = Execution.AppSession.Current.DocStore.PublishFromMutable(Project);
                }
                backup = ResolveBackupPath(published.Doc, "-autosave.ustx", out string filename);
                if (filename.EndsWith("-autosave")) {
                    Log.Information("Editing autosave file, not autosaving.");
                    return "errors.failed.autosave.isautosavefile";
                }
                capturedUndo = undoQueue.LastOrDefault();
            } catch (Exception e) {
                Log.Error(e, "Failed to prepare autosave.");
                return string.Empty;
            }

            var doc = published.Doc;
            var capturedProjectId = doc.Id;
            _ = autoSaveCoalescer.Value.EnqueueAsync("autosave", published.Version, async ct => {
                try {
                    Log.Information($"Autosave {backup}.");
                    await Execution.AppSession.Current.Lanes.RunAsync(Format.Ustx.SaveProjectWorkUnit.Shared, (backup, doc), ct).ConfigureAwait(false);
                    if (Execution.AppSession.Current.DocStore.Doc.Id != capturedProjectId) {
                        return;
                    }
                    Preferences.Default.RecoveryPath = backup;
                    Preferences.Save();
                    Log.Information($"Autosaved {backup}.");
                    await Execution.AppSession.Current.Lanes.Ui.RunAsync(() => {
                        if (Project?.Id == capturedProjectId) {
                            autosavedPoint = capturedUndo;
                        }
                    }).ConfigureAwait(false);
                } catch (OperationCanceledException) {
                    throw;
                } catch (Exception e) {
                    Log.Error(e, $"Failed to autosave: {backup}");
                }
            });
            return string.Empty;
        }

        // Every validate path: rebuild derived data, release unused singers,
        // mark the render projections stale.
        private void ValidateAndRefresh() {
            // A full validate covers anything pending.
            pendingValidate = null;
            Project.ValidateFull();
            SingerManager.Inst.ReleaseSingersNotInUse(Project);
            RenderView.Inst.InvalidateAll();
        }

        public void Post(UCommand cmd) {
            if (CommandSink != null) {
                CommandSink(cmd);
                return;
            }
            Execution.AppSession.Current.Lanes.Ui.TryPost(() => ExecuteCmd(cmd));
        }

        public void ExecuteCmd(UCommand cmd) {
            if (CommandSink != null) {
                CommandSink(cmd);
                return;
            }
            if (mainThread != null && mainThread != Thread.CurrentThread && postOnUIThread != null) {
                if (!(cmd is ProgressBarNotification or PhraseRenderStateNotification)) {
                    Log.Warning($"{cmd} not on main thread");
                }
                Execution.AppSession.Current.Lanes.Ui.TryPost(() => ExecuteCmd(cmd));
                return;
            }
            Execution.ThreadGuard.AssertUi();
            if (cmd is UNotification) {
                if (cmd is SaveProjectNotification saveProjectNotif) {
                    _ = SaveProjectAsync(saveProjectNotif.Path);
                    return;
                } else if (cmd is LoadProjectNotification notification) {
                    undoQueue.Clear();
                    redoQueue.Clear();
                    undoGroup = null;
                    pendingValidate = null;
                    savedPoint = null;
                    autosavedPoint = null;
                    if (autoSaveCoalescer.IsValueCreated) {
                        autoSaveCoalescer.Value.CancelAll();
                    }
                    Project = notification.project;
                    playPosTick = 0;
                    rangeStartTick = 0;
                    rangeEndTick = 0;
                    SingerManager.Inst.ReleaseSingersNotInUse(Project);
                    RenderView.Inst.ForgetAll();
                    Pipeline.DocumentSnapshotStore.Inst.ForgetAll();
                    Execution.AppSession.Current.WorkGraph.ClearAll();
                    BumpRevision();
                    RefreshSingerSnapshots();
                    PublishProjectDoc();
                    DiffSingerRealCurveScheduler.CancelAll();
                } else if (cmd is PhonemizedNotification) {
                    // Phonemized output is document content (UPhoneme list);
                    // stamp a new revision for the snapshots taken from it.
                    BumpRevision();
                } else if (cmd is SetPlayPosTickNotification setPlayPosTickNotif) {
                    playPosTick = setPlayPosTickNotif.playPosTick;
                } else if (cmd is SetRangeSelectionNotification setRange) {
                    rangeStartTick = setRange.startTick;
                    rangeEndTick = setRange.endTick;
                } else if (cmd is WarningNotification warning) {
                    warnings.RemoveAll(w => w.Key == warning.Key);
                    warnings.Add(warning);
                } else if (cmd is ClearWarningsNotification clearWarnings) {
                    warnings.RemoveAll(w => clearWarnings.key == null || w.Key == clearWarnings.key);
                } else if (cmd is RealCurvesUpdatedNotification realCurvesNotif) {
                    if (realCurvesNotif.part is UVoicePart voicePart) {
                        RealCurveUpdater.Apply(Project, voicePart, realCurvesNotif.updates);
                    }
                } else if (cmd is RealCurveCoverageNotification coverageNotif) {
                    if (coverageNotif.part is UVoicePart coveragePart) {
                        RealCurveUpdater.TrimToCoverage(Project, coveragePart, coverageNotif.ranges);
                    }
                } else if (cmd is SingersChangedNotification) {
                    SingerManager.Inst.SearchAllSingers();
                    SingerManager.Inst.ReleaseSingersNotInUse(Project);
                } else if (cmd is PackagesChangedNotification) {
                    ReloadJsPhonemizers();
                    ValidateAndRefresh();
                } else if (cmd is ValidateProjectNotification) {
                    ValidateAndRefresh();
                } else if (cmd is SingersRefreshedNotification || cmd is OtoChangedNotification) {
                    foreach (var track in Project.tracks) {
                        track.OnSingerRefreshed();
                    }
                    RefreshSingerSnapshots();
                    ValidateAndRefresh();
                    PublishProjectDoc();
                    if (cmd is OtoChangedNotification) {
                        ExecuteCmd(new PreRenderNotification());
                    }
                }
                if (cmd is WaveformReadyNotification) {
                    RenderView.Inst.InvalidateAll();
                    return;
                }
                Publish(cmd);
                if (!cmd.Silent) {
                    Log.Information($"Publish notification {cmd}");
                }
                return;
            }
            if (undoGroup == null) {
                Log.Error($"No active UndoGroup {cmd}");
                return;
            }
            undoGroup.Commands.Add(cmd);
            lock (Project) {
                cmd.Execute();
            }
            if (!cmd.Silent) {
                // A drag runs one command per pointer move; EndUndoGroup logs the
                // group once at Information level.
                Log.Debug("ExecuteCmd {Command}", cmd);
            }
            Publish(cmd);
            if (!undoGroup.DeferValidate) {
                Pipeline.DocumentSnapshotStore.Inst.Invalidate(cmd.Impact);
                QueueValidate(cmd.ValidateOptions);
                PublishProjectDoc();
                ScheduleRealCurveRefresh(cmd);
            }
        }

        /// <summary>
        /// The commands of a group in order of first appearance, with repeats
        /// counted, e.g. "Move 1 notes x85, Change 1 notes duration x3".
        /// </summary>
        static string DescribeCommands(List<UCommand> commands) {
            var counts = new Dictionary<string, int>();
            var order = new List<string>();
            foreach (var cmd in commands) {
                string name = cmd.ToString() ?? cmd.GetType().Name;
                if (counts.TryGetValue(name, out int n)) {
                    counts[name] = n + 1;
                } else {
                    counts[name] = 1;
                    order.Add(name);
                }
            }
            return string.Join(", ", order.Select(name => counts[name] > 1 ? $"{name} x{counts[name]}" : name));
        }

        /// <summary>
        /// Validates after a command at the start of the next frame, together with
        /// any other commands before it. A drag runs a command on every pointer move,
        /// often faster than the screen refreshes, and validating costs far more than
        /// the command itself, so validating once per frame keeps the UI responsive.
        /// </summary>
        void QueueValidate(ValidateOptions options) {
            if (RequestFrame == null) {
                Project.Validate(options);
                return;
            }
            if (pendingValidate is ValidateOptions pending) {
                pendingValidate = Merge(pending, options);
            } else {
                pendingValidate = options;
                RequestFrame(FlushValidation);
            }
        }

        /// <summary>Runs the validation owed by queued commands, if any.</summary>
        public void FlushValidation() {
            if (pendingValidate is ValidateOptions options) {
                pendingValidate = null;
                Project.Validate(options);
            }
        }

        /// <summary>Validation that covers both: skip a step only if both skip it.</summary>
        static ValidateOptions Merge(ValidateOptions a, ValidateOptions b) {
            return new ValidateOptions {
                SkipTiming = a.SkipTiming && b.SkipTiming,
                Part = a.Part == b.Part ? a.Part : null,
                SkipPhonemizer = a.SkipPhonemizer && b.SkipPhonemizer,
                SkipPhoneme = a.SkipPhoneme && b.SkipPhoneme,
            };
        }

        void InvalidateGroup(IEnumerable<UCommand> commands) {
            foreach (var cmd in commands) {
                Pipeline.DocumentSnapshotStore.Inst.Invalidate(cmd.Impact);
            }
        }

        void ScheduleRealCurveRefresh(UCommand cmd) {
            if (cmd is not ExpCommand expCommand) {
                return;
            }
            var part = expCommand.Part;
            if (!Project.parts.Contains(part) ||
                part.trackNo < 0 ||
                part.trackNo >= Project.tracks.Count) {
                return;
            }
            Project.tracks[part.trackNo].RendererSettings.Renderer
                ?.ScheduleRealCurveRefresh(Project, part, cmd);
        }

        void ScheduleRealCurveRefresh(IEnumerable<UCommand> commands) {
            foreach (var cmd in commands) {
                ScheduleRealCurveRefresh(cmd);
            }
        }

        public void StartUndoGroup(string? nameKey = null, bool deferValidate = false) {
            if (undoGroup != null) {
                Log.Error("undoGroup already started");
                EndUndoGroup();
            }
            undoGroup = new UCommandGroup(nameKey, deferValidate);
            Log.Debug("undoGroup started");
        }

        public void EndUndoGroup() {
            if (undoGroup == null) {
                Log.Error("No active undoGroup to end.");
                return;
            }
            FlushValidation();
            if (undoGroup.Commands.Count > 0) {
                // The group is committed: bump the document revision. Regular
                // groups already invalidated per command before their
                // validates; deferred groups invalidate once below.
                BumpRevision();
                undoQueue.AddToBack(undoGroup);
                redoQueue.Clear();
            }
            while (undoQueue.Count > Util.Preferences.Default.UndoLimit) {
                undoQueue.RemoveFromFront();
            }
            if (undoGroup.DeferValidate) {
                // Deferred groups validated nothing per command: invalidate
                // once, right before the single validate that follows.
                InvalidateGroup(undoGroup.Commands);
                ValidateAndRefresh();
            }
            if (undoGroup.Commands.Count > 0) {
                PublishProjectDoc();
                Log.Information("Undo group {Name}: {Commands}", undoGroup.NameKey, DescribeCommands(undoGroup.Commands));
            }
            undoGroup.Merge();
            ScheduleRealCurveRefresh(undoGroup.Commands);
            undoGroup = null;
            ExecuteCmd(new PreRenderNotification());
        }

        /// <summary>
        /// Apply commands without recording undo. Still notifies subscribers.
        /// </summary>
        public void ApplyTransient(IEnumerable<UCommand> commands, ValidateOptions? validateOptions = null, bool preRender = true) {
            if (mainThread != null && mainThread != Thread.CurrentThread && postOnUIThread != null) {
                Execution.AppSession.Current.Lanes.Ui.TryPost(() => ApplyTransient(commands, validateOptions, preRender));
                return;
            }
            var commandList = commands.ToList();
            BumpRevision();
            InvalidateGroup(commandList);
            RealTimePitchGenerationService.SuppressCallbacks = true;
            try {
                foreach (var cmd in commandList) {
                    lock (Project) {
                        cmd.Execute();
                    }
                    Publish(cmd);
                }
                if (validateOptions != null) {
                    Project.Validate(validateOptions.Value);
                    if (preRender) {
                        ExecuteCmd(new PreRenderNotification());
                    }
                }
                PublishProjectDoc();
            } finally {
                RealTimePitchGenerationService.SuppressCallbacks = false;
            }
        }

        public void RollBackUndoGroup() {
            if (undoGroup == null) {
                Log.Error("No active undoGroup to rollback.");
                return;
            }
            BumpRevision();
            InvalidateGroup(undoGroup.Commands);
            for (int i = undoGroup.Commands.Count - 1; i >= 0; i--) {
                var cmd = undoGroup.Commands[i];
                cmd.Unexecute();
                if (i == 0) {
                    ValidateAndRefresh();
                }
                Publish(cmd, true);
            }
            PublishProjectDoc();
            ScheduleRealCurveRefresh(undoGroup.Commands);
            undoGroup.Commands.Clear();
            ExecuteCmd(new PreRenderNotification());
        }

        public void Undo() {
            FlushValidation();
            if (undoQueue.Count == 0) {
                return;
            }
            var group = undoQueue.RemoveFromBack();
            BumpRevision();
            InvalidateGroup(group.Commands);
            for (int i = group.Commands.Count - 1; i >= 0; i--) {
                var cmd = group.Commands[i];
                cmd.Unexecute();
                if (i == 0) {
                    ValidateAndRefresh();
                }
                Publish(cmd, true);
            }
            redoQueue.AddToBack(group);
            PublishProjectDoc();
            ScheduleRealCurveRefresh(group.Commands);
            ExecuteCmd(new PreRenderNotification());
        }

        public void Redo() {
            FlushValidation();
            if (redoQueue.Count == 0) {
                return;
            }
            var group = redoQueue.RemoveFromBack();
            BumpRevision();
            InvalidateGroup(group.Commands);
            for (var i = 0; i < group.Commands.Count; i++) {
                var cmd = group.Commands[i];
                cmd.Execute();
                if (i == group.Commands.Count - 1) {
                    ValidateAndRefresh();
                }
                Publish(cmd);
            }
            undoQueue.AddToBack(group);
            PublishProjectDoc();
            ScheduleRealCurveRefresh(group.Commands);
            ExecuteCmd(new PreRenderNotification());
        }

        public bool GetUndoState(out string? key) {
            key = null;
            if (undoQueue.Count > 0) {
                key = undoQueue.Last().NameKey;
                return true;
            } else {
                return false;
            }
        }
        public bool GetRedoState(out string? key) {
            key = null;
            if (redoQueue.Count > 0) {
                key = redoQueue.Last().NameKey;
                return true;
            } else {
                return false;
            }
        }

        # endregion

        # region Command Subscribers

        private readonly object lockObj = new object();
        private readonly List<ICmdSubscriber> subscribers = new List<ICmdSubscriber>();

        public void AddSubscriber(ICmdSubscriber sub) {
            lock (lockObj) {
                if (!subscribers.Contains(sub)) {
                    subscribers.Add(sub);
                }
            }
        }

        public void RemoveSubscriber(ICmdSubscriber sub) {
            lock (lockObj) {
                if (subscribers.Contains(sub)) {
                    subscribers.Remove(sub);
                }
            }
        }

        private void Publish(UCommand cmd, bool isUndo = false) {
            lock (lockObj) {
                foreach (var sub in subscribers) {
                    sub.OnNext(cmd, isUndo);
                }
            }
        }

        #endregion
    }
}
