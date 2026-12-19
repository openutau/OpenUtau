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
            Project = new UProject();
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

        private Doc.ProjectDoc EnsureDocSynced() {
            var session = Execution.AppSession.Current;
            var currentDoc = session.DocStore.Doc;
            if (currentDoc.Id != Project.Id) {
                PublishProjectDoc();
                currentDoc = session.DocStore.Doc;
            }
            return currentDoc;
        }

        private void ApplyDocEditCommand(DocEditCommand docCmd) {
            var before = EnsureDocSynced();
            var after = docCmd.Reduce(before);
            if (!ReferenceEquals(before, after)) {
                lock (Project) {
                    Doc.MutableProjectBridge.ApplyToMutable(Project, before, after);
                }
                PublishReducedDoc(after);
            }
        }

        private void PublishReducedDoc(Doc.ProjectDoc reduced) {
            var session = Execution.AppSession.Current;
            var previousParts = session.DocStore.Doc.Parts;
            var published = session.DocStore.Publish(reduced);
            if (published.Doc.Parts != previousParts && previousParts.Length > 0) {
                session.WorkGraph.PruneMissingParts(published.Doc);
            }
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
        public Doc.ProjectDoc ProjectDoc => Execution.AppSession.Current.DocStore.Doc;

        /// <summary>
        /// Publishes non-undoable UI-thread state updates (e.g. mute/solo, expression selector
        /// indices) to <see cref="Doc.DocStore"/> so <see cref="ProjectDoc"/> stays in sync.
        /// </summary>
        public void SyncProjectDoc() {
            Execution.ThreadGuard.AssertUi();
            PublishProjectDoc();
        }
        public bool HasOpenUndoGroup => undoGroup != null;
        public List<UPart>? PartsClipboard { get; set; }
        public List<UNote>? NotesClipboard { get; set; }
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
            AppDomain.CurrentDomain.UnhandledException += new UnhandledExceptionEventHandler((sender, args) => {
                CrashSave();
            });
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
            foreach (var track in Project.tracks) {
                if (track.Phonemizer is Js.JsPhonemizer && PhonemizerFactory.Get(track.Phonemizer.Id) is PhonemizerFactory factory) {
                    track.Phonemizer = factory.Create();
                }
            }
        }

        #region Command Queue

        readonly Doc.DocUndoStack undoStack = new Doc.DocUndoStack();
        UCommandGroup? undoGroup = null;
        // Validation owed by the commands since the last frame, merged into one.
        ValidateOptions? pendingValidate;
        long savedEntryId = 0;
        long autosavedEntryId = 0;
        public bool Recovered { get; set; } = false; // Flag to not overwrite backup file

        public bool ChangesSaved {
            get {
                return (Project.Saved || (Project.tracks.Count <= 1 && Project.parts.Count == 0)) &&
                    undoStack.CurrentEntryId == savedEntryId &&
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
            long capturedEntryId = undoStack.CurrentEntryId;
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
                savedEntryId = capturedEntryId;
                autosavedEntryId = capturedEntryId;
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
            if (Project == null || undoStack.CurrentEntryId == autosavedEntryId) {
                return string.Empty;
            }
            Doc.PublishedDoc published;
            string backup;
            long capturedEntryId;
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
                capturedEntryId = undoStack.CurrentEntryId;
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
                            autosavedEntryId = capturedEntryId;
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
                    autosavedEntryId = 0;
                    if (autoSaveCoalescer.IsValueCreated) {
                        autoSaveCoalescer.Value.CancelAll();
                    }
                    Project = notification.project;
                    playPosTick = 0;
                    rangeStartTick = 0;
                    rangeEndTick = 0;
                    SingerManager.Inst.ReleaseSingersNotInUse(Project);
                    RenderView.Inst.ForgetAll();
                    RefreshSingerSnapshots();
                    PublishProjectDoc();
                    Execution.AppSession.Current.WorkGraph.ClearForProject(
                        Execution.AppSession.Current.DocStore.Doc);
                    Project.ValidateFull();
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
                    if (Project.parts.FirstOrDefault(p => p.Id == realCurvesNotif.PartId) is UVoicePart voicePart) {
                        RealCurveUpdater.Apply(Project, voicePart, realCurvesNotif.updates);
                    }
                } else if (cmd is RealCurveCoverageNotification coverageNotif) {
                    if (Project.parts.FirstOrDefault(p => p.Id == coverageNotif.PartId) is UVoicePart coveragePart) {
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
                    Execution.AppSession.Current.WorkGraph.ResetPhonemizers();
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
            if (!undoGroup.DeferValidate) {
                QueueValidate(docCmd.ValidateOptions);
                if (!docCmd.ValidateOptions.SkipTiming && RequestFrame == null && Project.parts.Any(p => p is UWavePart)) {
                    PublishProjectDoc();
                }
                ScheduleRealCurveRefresh(docCmd);
            }
        }

        /// <summary>
        /// Applies a pure <see cref="Doc.ProjectDoc"/> reducer directly as the authoritative write,
        /// publishes the resulting snapshot to <see cref="Doc.DocStore"/>, incrementally syncs the
        /// mutable <see cref="Project"/>, and records the snapshot transition on <see cref="Doc.DocUndoStack"/>.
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
            var before = EnsureDocSynced();
            var after = reducer(before);
            if (ReferenceEquals(before, after)) {
                return false;
            }
            lock (Project) {
                Doc.MutableProjectBridge.ApplyToMutable(Project, before, after);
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
                    Project.Validate(validateOptions.Value);
                    RenderView.Inst.InvalidateAll();
                } else {
                    ValidateAndRefresh();
                }
                if (!ReferenceEquals(before.TimeAxis, after.TimeAxis) && after.Parts.Any(p => p is Doc.WavePartDoc)) {
                    PublishProjectDoc();
                }
                undoStack.Record(before, Execution.AppSession.Current.DocStore.Doc, nameKey);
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
                PublishProjectDoc();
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
            var part = expCommand.Part ?? Project.parts.FirstOrDefault(p => p.Id == expCommand.PartId) as UVoicePart;
            if (part == null || !Project.parts.Contains(part) ||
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
            var beforeDoc = EnsureDocSynced();
            undoStack.BeginGroup(beforeDoc, nameKey);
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
                undoGroup.Merge();
                if (undoGroup.DeferValidate ||
                    Project.parts.Any(p => p is UWavePart) ||
                    undoGroup.Commands.Any(c => c is MergedSetCurveCommand)) {
                    PublishProjectDoc();
                }
                Log.Information("Undo group {Name}: {Commands}", undoGroup.NameKey, DescribeCommands(undoGroup.Commands));
                undoStack.CommitGroup(Execution.AppSession.Current.DocStore.Doc, tag: undoGroup, recordIfUnchanged: true);
            } else if (undoGroup.HasDirectDocEdits) {
                undoStack.CommitGroup(Execution.AppSession.Current.DocStore.Doc);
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
                var before = EnsureDocSynced();
                var after = reducer(before);
                if (ReferenceEquals(before, after)) {
                    return;
                }
                lock (Project) {
                    Doc.MutableProjectBridge.ApplyToMutable(Project, before, after);
                }
                PublishReducedDoc(after);
                if (validateOptions != null) {
                    Project.Validate(validateOptions.Value);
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
            var currentDoc = EnsureDocSynced();
            var rollbackDoc = undoStack.RollbackGroup();
            if (rollbackDoc != null && !ReferenceEquals(rollbackDoc, currentDoc)) {
                lock (Project) {
                    Doc.MutableProjectBridge.ApplyToMutable(Project, currentDoc, rollbackDoc);
                }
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
            undoStack.BeginGroup(Execution.AppSession.Current.DocStore.Doc, undoGroup.NameKey);
            ExecuteCmd(new PreRenderNotification());
        }

        public void Undo() {
            FlushValidation();
            if (!undoStack.TryUndoEntry(out var entry)) {
                return;
            }
            RestoreSnapshotEntry(entry.After, entry.Before, entry.Tag as UCommandGroup, isUndo: true);
        }

        public void Redo() {
            FlushValidation();
            if (!undoStack.TryRedoEntry(out var entry)) {
                return;
            }
            RestoreSnapshotEntry(entry.Before, entry.After, entry.Tag as UCommandGroup, isUndo: false);
        }

        private void RestoreSnapshotEntry(Doc.ProjectDoc fromDoc, Doc.ProjectDoc toDoc, UCommandGroup? group, bool isUndo) {
            var groupCommands = group?.Commands;
            lock (Project) {
                Doc.MutableProjectBridge.ApplyToMutable(Project, fromDoc, toDoc);
            }
            PublishReducedDoc(toDoc);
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
