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
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core {
    public struct ValidateOptions {
        public bool SkipTiming;
        public UPart Part;
        public Guid? PartId;
        public bool SkipPhonemizer;
        public bool SkipPhoneme;

        public Guid? TargetPartId => PartId ?? Part?.Id;
    }

    public class DocManager : SingletonBase<DocManager> {
        DocManager() {
            InstallProject(Doc.MutableProjectBridge.FromMutable(new UProject()));
        }


        private Thread mainThread;
        private bool hasUiPoster;

        public int playPosTick = 0;
        public int rangeStartTick = 0;
        public int rangeEndTick = 0;

        private readonly List<WarningNotification> warnings = new List<WarningNotification>();
        public IReadOnlyList<WarningNotification> Warnings => warnings;

        public bool HasUiHost => Volatile.Read(ref mainThread) != null;
        /// <summary>
        /// Set by the app to run an action at the start of the next frame, so
        /// commands validate once per frame (see <see cref="QueueValidate"/>).
        /// </summary>
        public Action<Action>? RequestFrame { get; set; }

        private void InstallProject(Doc.ProjectDoc project) {
            var session = Execution.AppSession.Current;
            var doc = Doc.ProjectDocReducers.NormalizeLoaded(project);
            session.DocStore.Publish(Doc.ProjectDocReducers.RecomputeMuted(doc));
            RefreshSingerSnapshots();
        }

        private void ApplyDocEditCommand(DocEditCommand docCmd) {
            var before = ProjectDoc;
            var after = docCmd.Reduce(before);
            if (!ReferenceEquals(before, after)) {
                PublishReducedDoc(after);
            }
        }

        private void PublishReducedDoc(Doc.ProjectDoc reduced) {
            var session = Execution.AppSession.Current;
            var previousParts = session.DocStore.Doc.Parts;
            // Muted follows from every track's Mute and Solo, whatever edit changed them.
            var published = session.DocStore.Publish(Doc.ProjectDocReducers.RecomputeMuted(reduced));
            if (published.Doc.Parts != previousParts && previousParts.Length > 0) {
                session.WorkGraph.PruneMissingParts(published.Doc);
            }
        }

        private void RefreshSingerSnapshots() {
            var store = Execution.AppSession.Current.Singers;
            store.Clear();
            var doc = ProjectDoc;
            for (int i = 0; i < doc.Tracks.Length; i++) {
                var singerId = doc.Tracks[i].SingerId;
                if (!string.IsNullOrEmpty(singerId)) {
                    var singer = SingerManager.Inst.GetSinger(singerId);
                    if (singer != null) {
                        store.GetOrCapture(singer);
                    }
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
            var previous = ExportMutableProject();
            InstallProject(Doc.MutableProjectBridge.FromMutable(project));
            return previous;
        }
        public Plugin[] Plugins { get; private set; }
        public PhonemizerFactory[] PhonemizerFactories { get; private set; }
        public Doc.ProjectDoc ProjectDoc => Execution.AppSession.Current.DocStore.Doc;
        /// <summary>
        /// Explicitly converts the current <see cref="ProjectDoc"/> into a fresh mutable <see cref="UProject"/>
        /// for file export/import, legacy plugin APIs, and external tool integrations.
        /// </summary>
        public UProject ExportMutableProject() => Doc.MutableProjectBridge.ToMutable(ProjectDoc);
        public bool HasOpenUndoGroup => undoGroup != null;
        public List<Doc.PartDoc>? PartsClipboard { get; set; }
        public List<Doc.NoteDoc>? NotesClipboard { get; set; }
        public CurveSelection? CurvesClipboard { get; set; }
        /// <summary>
        /// The batch edits the note menu offers on top of the in-tree ones: those from the plugin
        /// folder, and those a package declared in its manifest.
        /// </summary>
        public List<Type> ExternalBatchEditTypes { get; private set; } = new List<Type>();

        const string kBuiltinAssembly = "OpenUtau.Plugin.Builtin.dll";
        readonly List<Type> pluginFolderBatchEdits = new List<Type>();

        /// <summary>
        /// Batch edits per installed package, so <see cref="ClearPackagePlugins"/> can take one away
        /// without reloading the rest.
        /// </summary>
        readonly Dictionary<string, List<Type>> packageBatchEdits = new Dictionary<string, List<Type>>(StringComparer.Ordinal);

        public void Initialize(Thread mainThread, Action<Action>? postToUi = null) {
            WalEnabled = true;
            SearchAllPlugins();
            SearchAllLegacyPlugins();
            Execution.ThreadGuard.SetUiThread(mainThread);
            Execution.AppSession.Current.Lanes.ConfigureUi(mainThread, postToUi);
            Volatile.Write(ref hasUiPoster, postToUi != null);
            Volatile.Write(ref this.mainThread, mainThread);
            Execution.AppSession.Current.WorkGraph.BackgroundDocWorkerEnabled = true;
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
            var stopWatch = Stopwatch.StartNew();
            var files = new List<string>();
            try {
                files.Add(Path.Combine(Path.GetDirectoryName(AppContext.BaseDirectory), kBuiltinAssembly));
                Directory.CreateDirectory(PathManager.Inst.PluginsPath);
                string oldBuiltin = Path.Combine(PathManager.Inst.PluginsPath, kBuiltinAssembly);
                if (File.Exists(oldBuiltin)) {
                    File.Delete(oldBuiltin);
                }
                files.AddRange(PluginFiles(PathManager.Inst.PluginsPath));
            } catch (Exception e) {
                Log.Error(e, "Failed to search plugins.");
            }
            foreach (var file in files) {
                LoadPluginAssembly(file);
            }
            foreach (var type in GetType().Assembly.GetExportedTypes()) {
                if (!type.IsAbstract && type.IsSubclassOf(typeof(Phonemizer))) {
                    PhonemizerFactory.Get(type);
                }
            }
            OnnxWorkloadRegistry.EnsureCoreRegistered();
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
        /// Registers what one plugin assembly exports, the same way whether it sits in the plugin
        /// folder or arrives through a package entry point.
        /// </summary>
        /// <param name="file">The assembly to load.</param>
        /// <param name="packageId">
        /// The package that ships the assembly, when it comes from an entry point instead of the
        /// plugin folder. Package batch edits are remembered per package.
        /// </param>
        public void LoadPluginAssembly(string file, string? packageId = null) {
            try {
                var isBuiltin = Path.GetFileName(file) == kBuiltinAssembly;
                var contents = PluginDll.Inspect(file, isBuiltin);
                // Registering the ONNX workloads the assembly declares belongs with loading it, so a
                // plugin gets the same treatment whether it sits in the plugin folder or arrives
                // through a package entry point.
                if (contents.Assembly != null) {
                    OnnxWorkloadRegistry.RegisterAssembly(contents.Assembly);
                }
                if (contents.PhonemizerTypes.Count == 0 && contents.BatchEditTypes.Count == 0) {
                    Log.Information($"Skipping {file}");
                    return;
                }
                foreach (var type in contents.PhonemizerTypes) {
                    PhonemizerFactory.Get(type);
                }
                if (contents.BatchEditTypes.Count > 0) {
                    if (packageId == null) {
                        pluginFolderBatchEdits.AddRange(contents.BatchEditTypes);
                    } else {
                        if (!packageBatchEdits.TryGetValue(packageId, out var types)) {
                            types = new List<Type>();
                            packageBatchEdits[packageId] = types;
                        }
                        types.AddRange(contents.BatchEditTypes);
                    }
                    RebuildExternalBatchEditTypes();
                }
            } catch (Exception e) {
                Log.Warning(e, $"Failed to load {file}.");
            }
        }

        /// <summary>
        /// Forgets the batch edits of installed packages, before their entry points are loaded again.
        /// Called at the same point as <see cref="CustomTheme.ClearPackageThemes"/>, so uninstalling
        /// a package also takes its menu items away. Phonemizers of a package are not forgotten,
        /// because a loaded assembly cannot be unloaded anyway.
        /// </summary>
        public void ClearPackagePlugins() {
            if (packageBatchEdits.Count == 0) {
                return;
            }
            packageBatchEdits.Clear();
            RebuildExternalBatchEditTypes();
        }

        void RebuildExternalBatchEditTypes() {
            var types = new List<Type>(pluginFolderBatchEdits);
            foreach (var typesOfPackage in packageBatchEdits.Values) {
                types.AddRange(typesOfPackage);
            }
            ExternalBatchEditTypes = types;
        }

        /// <summary>
        /// The assemblies under a plugin folder, depth first, skipping any folder that declares itself
        /// a plugin root with a plugin.txt.
        /// </summary>
        static IEnumerable<string> PluginFiles(string root) {
            if (File.Exists(Path.Combine(root, "plugin.txt"))) {
                yield break;
            }
            foreach (var file in Directory.EnumerateFiles(root, "*.dll", SearchOption.TopDirectoryOnly)) {
                yield return file;
            }
            foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly)) {
                foreach (var file in PluginFiles(directory)) {
                    yield return file;
                }
            }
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
            Execution.AppSession.Current.WorkGraph.ResetPhonemizers();
        }

        #region Command Queue

        readonly Doc.DocUndoStack undoStack = new Doc.DocUndoStack();
        UCommandGroup? undoGroup = null;
        // Validation owed by the commands since the last frame, merged into one.
        ValidateOptions? pendingValidate;
        long savedEntryId = 0;
        public bool Recovered { get; set; } = false;
        private Doc.ProjectWalSession? walSession;
        internal bool WalEnabled { get; set; } = false;

        public bool ChangesSaved {
            get {
                var doc = ProjectDoc;
                return (doc.Saved || (doc.Tracks.Length <= 1 && doc.Parts.Length == 0)) &&
                    undoStack.CurrentEntryId == savedEntryId &&
                    !Recovered;
            }
        }

        public async Task<bool> SaveProjectAsync(string? path = null) {
            Execution.ThreadGuard.AssertUi();
            var currentDoc = ProjectDoc;
            string targetPath = string.IsNullOrEmpty(path) ? currentDoc.FilePath : path;
            if (string.IsNullOrEmpty(targetPath)) {
                return false;
            }
            long capturedEntryId = undoStack.CurrentEntryId;
            var pathComparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            bool isSaveAs = string.IsNullOrEmpty(currentDoc.FilePath)
                || !string.Equals(
                    Path.GetFullPath(targetPath),
                    Path.GetFullPath(currentDoc.FilePath),
                    pathComparison);
            var docToSave = currentDoc.FilePath == targetPath
                ? currentDoc
                : currentDoc with { FilePath = targetPath };
            var activeWal = walSession;
            (byte[] Utf8Bytes, byte[] Sha256) saveResult;
            try {
                if (activeWal != null) {
                    saveResult = await activeWal.SaveAndCheckpointAsync(
                        isSaveAs ? 0 : capturedEntryId,
                        targetPath,
                        docToSave).ConfigureAwait(false);
                } else {
                    saveResult = await Execution.AppSession.Current.Lanes.RunAsync(
                        Format.Ustx.SaveProjectAndHashWorkUnit.Shared,
                        (targetPath, docToSave)).ConfigureAwait(false);
                }
            } catch (Exception ex) {
                var e = new MessageCustomizableException($"Failed to save ustx: {targetPath}", $"<translate:errors.failed.save>: {targetPath}", ex);
                ExecuteCmd(new ErrorMessageNotification(e));
                return false;
            }

            await Execution.AppSession.Current.Lanes.Ui.RunAsync(() => {
                Execution.ThreadGuard.AssertUi();
                var latest = ProjectDoc;
                if (latest.FilePath != targetPath || !latest.Saved) {
                    PublishReducedDoc(latest with { FilePath = targetPath, Saved = true });
                }
                if (isSaveAs) {
                    bool hadConcurrentEdit = undoStack.CurrentEntryId != capturedEntryId;
                    undoStack.Clear();
                    savedEntryId = 0;
                    if (hadConcurrentEdit && ProjectDoc.Id != Guid.Empty) {
                        var staleWal = walSession;
                        walSession = null;
                        if (staleWal != null) {
                            _ = staleWal.CloseAsync(discardUncommitted: true);
                        }
                        walSession = Doc.ProjectWalSession.CreateFresh(
                            Execution.AppSession.Current.Lanes.Save,
                            ProjectDoc,
                            targetPath,
                            saveResult.Sha256,
                            onRecoveryTargetChanged: OnWalRecoveryTargetChanged);
                    }
                } else {
                    savedEntryId = capturedEntryId;
                }
                if (walSession == null && ProjectDoc.Id != Guid.Empty) {
                    walSession = Doc.ProjectWalSession.CreateFresh(
                        Execution.AppSession.Current.Lanes.Save,
                        ProjectDoc,
                        targetPath,
                        saveResult.Sha256,
                        onRecoveryTargetChanged: OnWalRecoveryTargetChanged);
                }
                Recovered = false;
                if (undoStack.CurrentEntryId == savedEntryId) {
                    if (!string.IsNullOrEmpty(Preferences.Default.RecoveryPath)) {
                        Preferences.Default.RecoveryPath = string.Empty;
                        Preferences.Save();
                    }
                } else if (walSession != null) {
                    OnWalRecoveryTargetChanged(walSession, walSession.RecoveryTarget);
                }
                Publish(new SaveProjectNotification(targetPath));
            }).ConfigureAwait(false);
            return true;
        }

        public Task FlushHistoryAsync() {
            return walSession?.FlushAsync() ?? Task.CompletedTask;
        }

        internal void FlushWalForReload(string ustxPath) {
            var session = walSession;
            if (session == null || string.IsNullOrEmpty(ustxPath)) {
                return;
            }
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            string targetHistory = Doc.ProjectWalFormat.GetHistoryPath(ustxPath);
            if (!string.IsNullOrEmpty(session.HistoryPath)
                && string.Equals(Path.GetFullPath(session.HistoryPath), Path.GetFullPath(targetHistory), comparison)) {
                session.FlushAsync().GetAwaiter().GetResult();
            }
        }

        public async Task CloseProjectSessionAsync(bool discardUncommitted) {
            var session = walSession;
            walSession = null;
            if (session != null) {
                await session.CloseAsync(discardUncommitted).ConfigureAwait(false);
            }
        }

        internal void AttachWalHistory(
            Doc.WalReadResult wal,
            string? ustxPath,
            string historyPath,
            bool recovered,
            byte[]? missingCheckpointHash = null) {
            Execution.ThreadGuard.AssertUi();
            var prev = walSession;
            walSession = null;
            if (prev != null) {
                _ = prev.CloseAsync(discardUncommitted: true);
            }

            var currentDoc = ProjectDoc;
            bool isSavedFile = !string.IsNullOrEmpty(ustxPath);
            string effectivePath = ustxPath ?? string.Empty;
            var docRefs = new Dictionary<long, Doc.LazyDocRef> {
                [wal.HeadEntryId] = new Doc.LazyDocRef(currentDoc),
            };
            Doc.LazyDocRef GetRef(long entryId) {
                if (!docRefs.TryGetValue(entryId, out var r)) {
                    r = new Doc.LazyDocRef(() => Format.Ustx.DeserializeDoc(
                        wal.ReconstructYaml(entryId),
                        effectivePath,
                        saved: isSavedFile));
                    docRefs[entryId] = r;
                }
                return r;
            }

            var undoList = new List<Doc.DocUndoEntry>(wal.UndoEntryIds.Count);
            foreach (long id in wal.UndoEntryIds) {
                var rec = wal.Entries[id];
                undoList.Add(new Doc.DocUndoEntry(
                    GetRef(rec.ParentEntryId),
                    GetRef(rec.EntryId),
                    rec.NameKey,
                    rec.EntryId,
                    Tag: null,
                    ParentId: rec.ParentEntryId));
            }
            var redoList = new List<Doc.DocUndoEntry>(wal.RedoEntryIds.Count);
            foreach (long id in wal.RedoEntryIds) {
                var rec = wal.Entries[id];
                redoList.Add(new Doc.DocUndoEntry(
                    GetRef(rec.ParentEntryId),
                    GetRef(rec.EntryId),
                    rec.NameKey,
                    rec.EntryId,
                    Tag: null,
                    ParentId: rec.ParentEntryId));
            }

            long baseEntryId = undoList.Count > 0
                ? undoList[0].ParentId
                : wal.HeadEntryId;
            undoStack.RestoreHistory(baseEntryId, undoList, redoList, wal.MaxEntryId);

            if (missingCheckpointHash != null) {
                savedEntryId = wal.HeadEntryId;
                Recovered = false;
            } else {
                savedEntryId = wal.LastCheckpoint?.SavedEntryId ?? baseEntryId;
                Recovered = recovered;
            }

            walSession = Doc.ProjectWalSession.AttachExisting(
                Execution.AppSession.Current.Lanes.Save,
                currentDoc,
                ustxPath,
                historyPath,
                wal,
                onRecoveryTargetChanged: OnWalRecoveryTargetChanged);

            if (missingCheckpointHash != null) {
                _ = walSession.RecordRecoveredCheckpointAsync(wal.HeadEntryId, missingCheckpointHash);
            }
        }

        private void StartFreshWalSession(Doc.ProjectDoc doc) {
            var prev = walSession;
            walSession = null;
            bool hasFilePath = !string.IsNullOrEmpty(doc.FilePath);
            if (prev != null) {
                var comparison = OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                bool sameHistoryFile = hasFilePath
                    && !string.IsNullOrEmpty(prev.HistoryPath)
                    && string.Equals(
                        Path.GetFullPath(prev.HistoryPath),
                        Path.GetFullPath(Doc.ProjectWalFormat.GetHistoryPath(doc.FilePath)),
                        comparison);
                // When reloading/recovering the same file, Formats.LoadProject already decided
                // whether to keep or discard its history; only flush & detach the old handle.
                _ = prev.CloseAsync(discardUncommitted: !sameHistoryFile);
            }
            if (doc.Id == Guid.Empty) {
                return;
            }
            if (!hasFilePath && !WalEnabled) {
                return;
            }
            walSession = Doc.ProjectWalSession.CreateFresh(
                Execution.AppSession.Current.Lanes.Save,
                doc,
                hasFilePath ? doc.FilePath : null,
                onRecoveryTargetChanged: OnWalRecoveryTargetChanged);
        }

        private void OnWalRecoveryTargetChanged(Doc.ProjectWalSession session, string target) {
            if (!WalEnabled || string.IsNullOrEmpty(target)) {
                return;
            }
            void ApplyOnUi() {
                if (!ReferenceEquals(walSession, session)) {
                    return;
                }
                if (!string.Equals(Preferences.Default.RecoveryPath, target, StringComparison.Ordinal)) {
                    Preferences.Default.RecoveryPath = target;
                    Preferences.Save();
                }
            }
            if (Volatile.Read(ref hasUiPoster) && !Execution.ThreadGuard.IsOnLane(Execution.WorkLaneId.Ui)) {
                Execution.AppSession.Current.Lanes.Ui.TryPost(ApplyOnUi);
            } else {
                ApplyOnUi();
            }
        }

        private void ValidateProjectInternal(ValidateOptions options) {
            var doc = ProjectDoc;
            if (!options.SkipTiming) {
                var updated = SyncWavePartDurations(doc, options.TargetPartId);
                if (!ReferenceEquals(updated, doc)) {
                    PublishReducedDoc(updated);
                    doc = updated;
                }
            }
            Execution.AppSession.Current.WorkGraph.ValidateProject(doc, options);
        }

        private static Doc.ProjectDoc SyncWavePartDurations(Doc.ProjectDoc doc, Guid? targetPartId) {
            var next = doc;
            for (int i = 0; i < doc.Parts.Length; i++) {
                if (doc.Parts[i] is not Doc.WavePartDoc wp) {
                    continue;
                }
                if (targetPartId != null && wp.Id != targetPartId.Value) {
                    continue;
                }
                if (wp.FileDurationMs <= 0) {
                    continue;
                }
                int newDur = wp.GetFileDurationTicks(doc);
                if (newDur != wp.Duration) {
                    next = Doc.ProjectDocReducers.ResizePart(next, wp.Id, newDur);
                }
            }
            return next;
        }

        // Every validate path: rebuild derived data, release unused singers,
        // mark the render projections stale.
        private void ValidateAndRefresh() {
            // A full validate covers anything pending.
            pendingValidate = null;
            ValidateProjectInternal(new ValidateOptions());
            SingerManager.Inst.ReleaseSingersNotInUse(ProjectDoc);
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
            var uiThread = Volatile.Read(ref mainThread);
            if (uiThread != null && uiThread != Thread.CurrentThread && Volatile.Read(ref hasUiPoster)) {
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
                    undoStack.Clear();
                    undoGroup = null;
                    pendingValidate = null;
                    savedEntryId = 0;
                    Recovered = false;
                    InstallProject(notification.Project);
                    playPosTick = 0;
                    rangeStartTick = 0;
                    rangeEndTick = 0;
                    SingerManager.Inst.ReleaseSingersNotInUse(ProjectDoc);
                    RenderView.Inst.ForgetAll();
                    Execution.AppSession.Current.WorkGraph.ClearForProject(ProjectDoc);
                    ValidateProjectInternal(new ValidateOptions());
                    StartFreshWalSession(ProjectDoc);
                    DiffSingerRealCurveScheduler.CancelAll();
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
                    var updated = RealCurveUpdater.Apply(ProjectDoc, realCurvesNotif.PartId, realCurvesNotif.updates);
                    if (!ReferenceEquals(updated, ProjectDoc)) {
                        PublishReducedDoc(updated);
                    }
                } else if (cmd is RealCurveCoverageNotification coverageNotif) {
                    var updated = RealCurveUpdater.TrimToCoverage(ProjectDoc, coverageNotif.PartId, coverageNotif.ranges);
                    if (!ReferenceEquals(updated, ProjectDoc)) {
                        PublishReducedDoc(updated);
                    }
                } else if (cmd is SingersChangedNotification) {
                    SingerManager.Inst.SearchAllSingers();
                    SingerManager.Inst.ReleaseSingersNotInUse(ProjectDoc);
                } else if (cmd is PackagesChangedNotification) {
                    ReloadJsPhonemizers();
                    ValidateAndRefresh();
                } else if (cmd is ValidateProjectNotification) {
                    ValidateAndRefresh();
                } else if (cmd is SingersRefreshedNotification || cmd is OtoChangedNotification) {
                    Execution.AppSession.Current.WorkGraph.ResetPhonemizers();
                    RefreshSingerSnapshots();
                    ValidateAndRefresh();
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
            if (cmd is not DocEditCommand docCmd) {
                throw new InvalidOperationException($"Unsupported command type: {cmd.GetType().Name}");
            }
            undoGroup.Commands.Add(docCmd);
            ApplyDocEditCommand(docCmd);
            if (!docCmd.Silent) {
                // A drag runs one command per pointer move; EndUndoGroup logs the
                // group once at Information level.
                Log.Debug("ExecuteCmd {Command}", docCmd);
            }
            Publish(docCmd);
            if (!undoGroup.DeferValidate && !docCmd.SkipsValidation) {
                QueueValidate(docCmd.ValidateOptions);
                ScheduleRealCurveRefresh(docCmd);
            }
        }

        /// <summary>
        /// Applies a pure <see cref="Doc.ProjectDoc"/> reducer directly as the authoritative write,
        /// publishes the resulting snapshot to <see cref="Doc.DocStore"/>, and records the snapshot
        /// transition on <see cref="Doc.DocUndoStack"/>.
        /// </summary>
        public bool ExecuteDocEdit(
            Func<Doc.ProjectDoc, Doc.ProjectDoc> reducer,
            string? nameKey = null,
            ValidateOptions? validateOptions = null,
            UCommand? notification = null) {
            ArgumentNullException.ThrowIfNull(reducer);
            Execution.ThreadGuard.AssertUi();
            if (undoGroup == null) {
                FlushValidation();
            }
            var before = ProjectDoc;
            var after = reducer(before);
            if (ReferenceEquals(before, after)) {
                return false;
            }
            PublishReducedDoc(after);
            if (undoGroup != null) {
                undoGroup.HasDirectDocEdits = true;
                undoStack.Record(before, after, nameKey);
                if (notification != null) {
                    Publish(notification);
                }
                if (!undoGroup.DeferValidate) {
                    QueueValidate(validateOptions ?? default);
                }
            } else {
                if (validateOptions != null) {
                    ValidateProjectInternal(validateOptions.Value);
                    RenderView.Inst.InvalidateAll();
                } else {
                    ValidateAndRefresh();
                }
                if (undoStack.Record(before, ProjectDoc, out var committed, nameKey) && committed.Id > 0) {
                    walSession?.RecordEntry(committed.Id, committed.ParentId, committed.NameKey, ProjectDoc);
                }
                Publish(notification ?? new ValidateProjectNotification());
                ExecuteCmd(new PreRenderNotification());
            }
            return true;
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
                ValidateProjectInternal(options);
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
                ValidateProjectInternal(options);
            }
        }

        /// <summary>Validation that covers both: skip a step only if both skip it.</summary>
        static ValidateOptions Merge(ValidateOptions a, ValidateOptions b) {
            var aId = a.TargetPartId;
            var bId = b.TargetPartId;
            return new ValidateOptions {
                SkipTiming = a.SkipTiming && b.SkipTiming,
                PartId = aId == bId ? aId : null,
                SkipPhonemizer = a.SkipPhonemizer && b.SkipPhonemizer,
                SkipPhoneme = a.SkipPhoneme && b.SkipPhoneme,
            };
        }

        void ScheduleRealCurveRefresh(UCommand cmd) {
            if (cmd is not ExpCommand expCommand) {
                return;
            }
            var doc = ProjectDoc;
            if (!doc.TryGetVoicePart(expCommand.PartId, out var partDoc) ||
                doc.GetTrackByNo(partDoc.TrackNo) is not { } trackDoc) {
                return;
            }
            Renderers.ResolveRenderer(trackDoc)
                ?.ScheduleRealCurveRefresh(doc, partDoc.Id, cmd);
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
            undoStack.BeginGroup(ProjectDoc, nameKey);
            undoGroup = new UCommandGroup(nameKey, deferValidate);
            Log.Debug("undoGroup started");
        }

        public void EndUndoGroup() {
            if (undoGroup == null) {
                Log.Error("No active undoGroup to end.");
                return;
            }
            FlushValidation();
            bool hasCommands = undoGroup.Commands.Count > 0;
            if (undoGroup.DeferValidate) {
                ValidateAndRefresh();
            }
            if (hasCommands) {
                int beforeMergeCount = undoGroup.Commands.Count;
                undoGroup.Merge();
                if (undoGroup.Commands.Count < beforeMergeCount) {
                    for (int i = 0; i < undoGroup.Commands.Count; i++) {
                        if (undoGroup.Commands[i] is MergedSetCurveCommand mergedCurve) {
                            ApplyDocEditCommand(mergedCurve);
                        }
                    }
                }
                Log.Information("Undo group {Name}: {Commands}", undoGroup.NameKey, DescribeCommands(undoGroup.Commands));
                if (undoStack.CommitGroup(ProjectDoc, out var committed, tag: undoGroup, recordIfUnchanged: true)) {
                    walSession?.RecordEntry(committed.Id, committed.ParentId, committed.NameKey, ProjectDoc);
                }
            } else if (undoGroup.HasDirectDocEdits) {
                if (undoStack.CommitGroup(ProjectDoc, out var committed)) {
                    walSession?.RecordEntry(committed.Id, committed.ParentId, committed.NameKey, ProjectDoc);
                }
            } else {
                undoStack.RollbackGroup();
            }
            ScheduleRealCurveRefresh(undoGroup.Commands);
            undoGroup = null;
            ExecuteCmd(new PreRenderNotification());
        }

        /// <summary>
        /// Applies a pure <see cref="Doc.ProjectDoc"/> reducer without recording undo.
        /// Still notifies subscribers and runs validation if specified.
        /// </summary>
        public void ApplyTransientDocEdit(
            Func<Doc.ProjectDoc, Doc.ProjectDoc> reducer,
            ValidateOptions? validateOptions = null,
            bool preRender = true,
            bool notify = true) {
            ArgumentNullException.ThrowIfNull(reducer);
            var uiThread = Volatile.Read(ref mainThread);
            if (uiThread != null && uiThread != Thread.CurrentThread && Volatile.Read(ref hasUiPoster)) {
                Execution.AppSession.Current.Lanes.Ui.TryPost(() => ApplyTransientDocEdit(reducer, validateOptions, preRender, notify));
                return;
            }
            Execution.ThreadGuard.AssertUi();
            RealTimePitchGenerationService.SuppressCallbacks = true;
            try {
                var before = ProjectDoc;
                var after = reducer(before);
                if (ReferenceEquals(before, after)) {
                    return;
                }
                PublishReducedDoc(after);
                if (validateOptions != null) {
                    ValidateProjectInternal(validateOptions.Value);
                    RenderView.Inst.InvalidateAll();
                    if (preRender) {
                        ExecuteCmd(new PreRenderNotification());
                    }
                }
                if (notify) {
                    Publish(new ValidateProjectNotification());
                }
            } finally {
                RealTimePitchGenerationService.SuppressCallbacks = false;
            }
        }

        /// <summary>
        /// Apply commands without recording undo. Still notifies subscribers.
        /// </summary>
        public void ApplyTransient(IEnumerable<UCommand> commands, ValidateOptions? validateOptions = null, bool preRender = true) {
            var uiThread = Volatile.Read(ref mainThread);
            if (uiThread != null && uiThread != Thread.CurrentThread && Volatile.Read(ref hasUiPoster)) {
                Execution.AppSession.Current.Lanes.Ui.TryPost(() => ApplyTransient(commands, validateOptions, preRender));
                return;
            }
            var commandList = commands.ToList();
            RealTimePitchGenerationService.SuppressCallbacks = true;
            try {
                foreach (var cmd in commandList) {
                    if (cmd is not DocEditCommand docCmd) {
                        throw new InvalidOperationException($"Unsupported command type: {cmd.GetType().Name}");
                    }
                    ApplyDocEditCommand(docCmd);
                    Publish(docCmd);
                }
                if (validateOptions != null) {
                    ValidateProjectInternal(validateOptions.Value);
                    if (preRender) {
                        ExecuteCmd(new PreRenderNotification());
                    }
                }
            } finally {
                RealTimePitchGenerationService.SuppressCallbacks = false;
            }
        }

        /// <summary>
        /// Records one undo step for an edit that was previewed live without undo steps, such as the
        /// MixFx rack while its window is open. <paramref name="undoPreview"/> gives the document as it
        /// was before the preview; <paramref name="command"/> is published now and on undo and redo,
        /// so views refresh as for any other edit. False when there is nothing to record.
        /// </summary>
        public bool RecordPreviewedEdit(
                Func<Doc.ProjectDoc, Doc.ProjectDoc> undoPreview, DocEditCommand command, string nameKey) {
            ArgumentNullException.ThrowIfNull(undoPreview);
            ArgumentNullException.ThrowIfNull(command);
            Execution.ThreadGuard.AssertUi();
            if (undoGroup != null) {
                Log.Error("RecordPreviewedEdit inside an undo group.");
                return false;
            }
            FlushValidation();
            var current = ProjectDoc;
            var before = undoPreview(current);
            if (ReferenceEquals(before, current)) {
                return false;
            }
            var group = new UCommandGroup(nameKey, deferValidate: false);
            group.Commands.Add(command);
            if (undoStack.Record(before, current, out var committed, nameKey, group) && committed.Id > 0) {
                walSession?.RecordEntry(committed.Id, committed.ParentId, committed.NameKey, current);
            }
            Publish(command);
            return true;
        }

        public void RollBackUndoGroup() {
            if (undoGroup == null) {
                Log.Error("No active undoGroup to rollback.");
                return;
            }
            var currentDoc = ProjectDoc;
            var rollbackDoc = undoStack.RollbackGroup();
            if (rollbackDoc != null) {
                rollbackDoc = Doc.ProjectDocReducers.CarryOverNonUndoableState(rollbackDoc, currentDoc);
            }
            if (rollbackDoc != null && !ReferenceEquals(rollbackDoc, currentDoc)) {
                PublishReducedDoc(rollbackDoc);
                ValidateAndRefresh();
                for (int i = undoGroup.Commands.Count - 1; i >= 0; i--) {
                    Publish(undoGroup.Commands[i], true);
                }
                if (undoGroup.Commands.Count == 0 || undoGroup.HasDirectDocEdits) {
                    Publish(new ValidateProjectNotification(), true);
                }
            }
            if (undoGroup.Commands.Count > 0) {
                ScheduleRealCurveRefresh(undoGroup.Commands);
                undoGroup.Commands.Clear();
            }
            undoGroup.HasDirectDocEdits = false;
            undoStack.BeginGroup(ProjectDoc, undoGroup.NameKey);
            ExecuteCmd(new PreRenderNotification());
        }

        public void Undo() {
            FlushValidation();
            if (!undoStack.TryUndoEntry(out var entry)) {
                return;
            }
            RestoreSnapshotEntry(entry.After, entry.Before, entry.Tag as UCommandGroup, isUndo: true);
            walSession?.RecordMoveHead(undoStack.CurrentEntryId, ProjectDoc);
        }

        public void Redo() {
            FlushValidation();
            if (!undoStack.TryRedoEntry(out var entry)) {
                return;
            }
            RestoreSnapshotEntry(entry.Before, entry.After, entry.Tag as UCommandGroup, isUndo: false);
            walSession?.RecordMoveHead(undoStack.CurrentEntryId, ProjectDoc);
        }

        private void RestoreSnapshotEntry(Doc.ProjectDoc fromDoc, Doc.ProjectDoc toDoc, UCommandGroup? group, bool isUndo) {
            var groupCommands = group?.Commands;
            // Undo history holds whole snapshots; keep what was edited outside of it.
            PublishReducedDoc(Doc.ProjectDocReducers.CarryOverNonUndoableState(toDoc, ProjectDoc));
            ValidateAndRefresh();
            if (groupCommands != null && groupCommands.Count > 0) {
                if (isUndo) {
                    for (int i = groupCommands.Count - 1; i >= 0; i--) {
                        Publish(groupCommands[i], true);
                    }
                } else {
                    for (int i = 0; i < groupCommands.Count; i++) {
                        Publish(groupCommands[i]);
                    }
                }
                ScheduleRealCurveRefresh(groupCommands);
            }
            if (groupCommands == null || groupCommands.Count == 0 || group!.HasDirectDocEdits) {
                Publish(new ValidateProjectNotification(), isUndo);
            }
            ExecuteCmd(new PreRenderNotification());
        }

        public bool GetUndoState(out string? key) => undoStack.TryGetUndoName(out key);
        public bool GetRedoState(out string? key) => undoStack.TryGetRedoName(out key);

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
