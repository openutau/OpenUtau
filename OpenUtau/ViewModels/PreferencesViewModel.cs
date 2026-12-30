using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using OpenUtau.Audio;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtau.Core.Render;
using OpenUtau.Core.Util;
using ReactiveUI;
using ReactiveUI.Primitives;
using ReactiveUI.Primitives.Concurrency;
using ReactiveUI.SourceGenerators;
using Serilog;

namespace OpenUtau.App.ViewModels {
    public class LyricsHelperOption {
        public readonly Type klass;
        public LyricsHelperOption(Type klass) {
            this.klass = klass;
        }
        public override string ToString() {
            return klass.Name;
        }
    }

    public partial class OnnxWorkloadRowViewModel : ViewModelBase {
        private readonly string? displayNameKey;
        private readonly string fallbackName;
        private readonly bool defaultToCpu;
        private readonly Func<string, IReadOnlyList<GpuInfo>> getDevicesForRunner;
        private readonly OnnxWorkloadRowViewModel? defaultRow;
        private readonly Action? onChanged;

        private string savedRunner;
        private int savedDeviceId;
        private bool isSyncing;

        public bool IsDefault { get; }
        public string? WorkloadId { get; }
        public IReadOnlyList<string> RunnerOptions { get; }

        [Reactive] public partial string DisplayName { get; set; }
        [Reactive] public partial string ToggleTooltip { get; set; }
        [Reactive] public partial bool IsOverrideEnabled { get; set; }
        [Reactive] public partial string SelectedRunner { get; set; }
        [Reactive] public partial IReadOnlyList<GpuInfo> DeviceOptions { get; set; }
        [Reactive] public partial GpuInfo? SelectedDevice { get; set; }

        public bool IsControlsEnabled => IsDefault || IsOverrideEnabled;
        public bool IsDeviceSelectable =>
            IsControlsEnabled
            && Onnx.BackendSupportsDeviceSelection(SelectedRunner)
            && DeviceOptions.Count > 0;
        public string? SelectedDeviceTooltip => SelectedDevice?.ToString();

        private OnnxWorkloadRowViewModel(
            bool isDefault,
            string? workloadId,
            string? displayNameKey,
            string fallbackName,
            bool defaultToCpu,
            IReadOnlyList<string> runnerOptions,
            Func<string, IReadOnlyList<GpuInfo>> getDevicesForRunner,
            OnnxWorkloadRowViewModel? defaultRow,
            Action? onChanged) {
            IsDefault = isDefault;
            WorkloadId = workloadId;
            this.displayNameKey = displayNameKey;
            this.fallbackName = fallbackName;
            this.defaultToCpu = defaultToCpu;
            RunnerOptions = runnerOptions;
            this.getDevicesForRunner = getDevicesForRunner;
            this.defaultRow = defaultRow;
            this.onChanged = onChanged;

            DisplayName = ResolveLocalizedName();
            ToggleTooltip = ResolveToggleTooltip();
            DeviceOptions = Array.Empty<GpuInfo>();
            SelectedRunner = runnerOptions.Count > 0 ? runnerOptions[0] : Onnx.CpuRunner;

            isSyncing = true;
            if (isDefault) {
                string initialRunner = string.IsNullOrEmpty(Preferences.Default.OnnxRunner)
                    ? SelectedRunner
                    : Preferences.Default.OnnxRunner;
                if (!runnerOptions.Contains(initialRunner)) {
                    initialRunner = SelectedRunner;
                }
                savedRunner = initialRunner;
                savedDeviceId = Preferences.Default.OnnxGpu;
                SelectedRunner = savedRunner;
                RefreshDevices(savedRunner, savedDeviceId);
            } else {
                var workloads = Preferences.Default.OnnxWorkloads;
                if (workloadId != null && workloads != null && workloads.TryGetValue(workloadId, out var existing) && existing != null) {
                    savedRunner = !string.IsNullOrEmpty(existing.Runner)
                        ? existing.Runner
                        : (defaultToCpu ? Onnx.CpuRunner : defaultRow!.SelectedRunner);
                    savedDeviceId = existing.DeviceId;
                    IsOverrideEnabled = existing.Enabled;
                    if (existing.Enabled) {
                        ShowSavedTarget();
                    } else {
                        ApplyOffState(defaultRow!);
                    }
                } else {
                    savedRunner = defaultToCpu ? Onnx.CpuRunner : defaultRow!.SelectedRunner;
                    savedDeviceId = defaultToCpu ? 0 : (defaultRow!.SelectedDevice?.deviceId ?? 0);
                    IsOverrideEnabled = false;
                    ApplyOffState(defaultRow!);
                }
            }
            isSyncing = false;

            this.WhenAnyValue(vm => vm.IsOverrideEnabled)
                .Skip(1)
                .Subscribe(enabled => {
                    if (isSyncing || IsDefault || WorkloadId == null || this.defaultRow == null) {
                        return;
                    }
                    if (enabled) {
                        bool hasSaved = Preferences.Default.OnnxWorkloads != null
                            && Preferences.Default.OnnxWorkloads.ContainsKey(WorkloadId);
                        if (!hasSaved && !this.defaultToCpu) {
                            savedRunner = this.defaultRow.SelectedRunner;
                            savedDeviceId = this.defaultRow.SelectedDevice?.deviceId ?? 0;
                        }
                        isSyncing = true;
                        ShowSavedTarget();
                        if (SelectedDevice != null) {
                            savedDeviceId = SelectedDevice.deviceId;
                        }
                        isSyncing = false;
                        Persist();
                    } else {
                        Persist();
                        ApplyOffState(this.defaultRow);
                    }
                    NotifyControlStateChanged();
                    this.onChanged?.Invoke();
                });

            this.WhenAnyValue(vm => vm.SelectedRunner)
                .Skip(1)
                .Subscribe(runner => {
                    if (isSyncing || string.IsNullOrEmpty(runner)) {
                        return;
                    }
                    savedRunner = runner;
                    isSyncing = true;
                    RefreshDevices(runner, savedDeviceId);
                    if (SelectedDevice != null) {
                        savedDeviceId = SelectedDevice.deviceId;
                    }
                    isSyncing = false;
                    NotifyControlStateChanged();
                    Persist();
                    this.onChanged?.Invoke();
                });

            this.WhenAnyValue(vm => vm.SelectedDevice)
                .Skip(1)
                .Subscribe(device => {
                    this.RaisePropertyChanged(nameof(SelectedDeviceTooltip));
                    if (isSyncing || device == null) {
                        return;
                    }
                    savedDeviceId = device.deviceId;
                    Persist();
                    this.onChanged?.Invoke();
                });
        }

        public static OnnxWorkloadRowViewModel CreateDefault(
            IReadOnlyList<string> runnerOptions,
            Func<string, IReadOnlyList<GpuInfo>> getDevicesForRunner,
            Action? onChanged) {
            return new OnnxWorkloadRowViewModel(
                isDefault: true,
                workloadId: null,
                displayNameKey: "prefs.rendering.onnx.default",
                fallbackName: "Default",
                defaultToCpu: false,
                runnerOptions: runnerOptions,
                getDevicesForRunner: getDevicesForRunner,
                defaultRow: null,
                onChanged: onChanged);
        }

        public static OnnxWorkloadRowViewModel CreateWorkload(
            OnnxWorkloadDescriptor descriptor,
            IReadOnlyList<string> runnerOptions,
            Func<string, IReadOnlyList<GpuInfo>> getDevicesForRunner,
            OnnxWorkloadRowViewModel defaultRow,
            Action? onChanged) {
            return new OnnxWorkloadRowViewModel(
                isDefault: false,
                workloadId: descriptor.Id,
                displayNameKey: descriptor.DisplayNameKey,
                fallbackName: descriptor.FallbackName,
                defaultToCpu: descriptor.DefaultToCpu,
                runnerOptions: runnerOptions,
                getDevicesForRunner: getDevicesForRunner,
                defaultRow: defaultRow,
                onChanged: onChanged);
        }

        public void SyncFromDefault(OnnxWorkloadRowViewModel source) {
            if (IsDefault || IsOverrideEnabled || defaultToCpu) {
                return;
            }
            ApplyOffState(source);
        }

        /// <summary>Shows the saved override. A saved runner that isn't available now shows as CPU, which is
        /// what it runs on, and stays saved until the user picks another one.</summary>
        private void ShowSavedTarget() {
            SelectedRunner = RunnerOptions.Contains(savedRunner) ? savedRunner : Onnx.CpuRunner;
            RefreshDevices(SelectedRunner, savedDeviceId);
        }

        private void ApplyOffState(OnnxWorkloadRowViewModel source) {
            bool prevSyncing = isSyncing;
            isSyncing = true;
            if (defaultToCpu) {
                SelectedRunner = Onnx.CpuRunner;
                RefreshDevices(Onnx.CpuRunner, 0);
            } else {
                SelectedRunner = source.SelectedRunner;
                RefreshDevices(source.SelectedRunner, source.SelectedDevice?.deviceId ?? 0);
            }
            isSyncing = prevSyncing;
            NotifyControlStateChanged();
        }

        public void RefreshLocalizedText() {
            DisplayName = ResolveLocalizedName();
            ToggleTooltip = ResolveToggleTooltip();
        }

        private string ResolveLocalizedName() {
            if (!string.IsNullOrEmpty(displayNameKey)
                && ThemeManager.TryGetString(displayNameKey, out var localized)
                && !string.IsNullOrEmpty(localized)) {
                return localized;
            }
            return fallbackName;
        }

        private string ResolveToggleTooltip() {
            string key = defaultToCpu
                ? "prefs.rendering.onnx.defaultcpu.tip"
                : "prefs.rendering.onnx.override.tip";
            if (ThemeManager.TryGetString(key, out var localized) && !string.IsNullOrEmpty(localized)) {
                return localized;
            }
            return defaultToCpu
                ? "Defaults to CPU when off. Turn on to override."
                : "Override Default backend and device";
        }

        private void RefreshDevices(string runner, int preferredDeviceId) {
            if (!Onnx.BackendSupportsDeviceSelection(runner)) {
                DeviceOptions = Array.Empty<GpuInfo>();
                SelectedDevice = null;
                return;
            }
            var devices = getDevicesForRunner(runner);
            DeviceOptions = devices;
            SelectedDevice = devices.Count > 0
                ? devices.FirstOrDefault(d => d.deviceId == preferredDeviceId) ?? devices[0]
                : null;
        }

        private void NotifyControlStateChanged() {
            this.RaisePropertyChanged(nameof(IsControlsEnabled));
            this.RaisePropertyChanged(nameof(IsDeviceSelectable));
            this.RaisePropertyChanged(nameof(SelectedDeviceTooltip));
        }

        private void Persist() {
            if (IsDefault) {
                Preferences.Default.OnnxRunner = savedRunner;
                Preferences.Default.OnnxGpu = savedDeviceId;
            } else if (WorkloadId != null) {
                Preferences.Default.SetOnnxWorkload(WorkloadId, new Preferences.OnnxWorkloadConfig {
                    Enabled = IsOverrideEnabled,
                    Runner = savedRunner,
                    DeviceId = savedDeviceId,
                });
            }
            Preferences.Save();
        }
    }

    public partial class PreferencesViewModel : ViewModelBase {
        // General
        private CultureInfo? language;
        private CultureInfo? sortingOrder;

        public List<CultureInfo>? Languages { get; }
        public CultureInfo? Language {
            get => language;
            set => this.RaiseAndSetIfChanged(ref language, value);
        }
        public List<CultureInfo>? SortingOrders { get; }
        public CultureInfo? SortingOrder {
            get => sortingOrder;
            set => this.RaiseAndSetIfChanged(ref sortingOrder, value);
        }
        // Release channel index: 0 = stable, 1 = beta, 2 = alpha.
        [Reactive] public partial int Channel { get; set; }
        [Reactive] public partial bool PlaySineWhenNoSinger { get; set; }

        // Playback
        private List<AudioOutputDevice>? audioOutputDevices;
        private AudioOutputDevice? audioOutputDevice;

        public List<AudioOutputDevice>? AudioOutputDevices {
            get => audioOutputDevices;
            set => this.RaiseAndSetIfChanged(ref audioOutputDevices, value);
        }
        public AudioOutputDevice? AudioOutputDevice {
            get => audioOutputDevice;
            set => this.RaiseAndSetIfChanged(ref audioOutputDevice, value);
        }
        [Reactive] public partial bool UseSystemDefaultDevice { get; set; }
        [Reactive] public partial int PreferPortAudio { get; set; }
        [Reactive] public partial uint AudioBackEnd { get; set; }
        [Reactive] public partial int LockStartTime { get; set; }
        [Reactive] public partial int PlaybackAutoScroll { get; set; }
        [Reactive] public partial double PlayPosMarkerMargin { get; set; }
        [Reactive] public partial int MetronomeVolume { get; set; }
        [Reactive] public partial int MetronomeHighFrequency { get; set; }
        [Reactive] public partial int MetronomeLowFrequency { get; set; }

        // Paths
        public string SingerPath => PathManager.Inst.SingersPath;
        public string AdditionalSingersPath => PathManager.Inst.AdditionalSingersPath;
        public string AdditionalResamplersPath => PathManager.Inst.AdditionalResamplersPath;
        [Reactive] public partial bool InstallToAdditionalSingersPath { get; set; }
        [Reactive] public partial bool InstallToAdditionalResamplersPath { get; set; }
        [Reactive] public partial bool LoadDeepFolders { get; set; }

        // Editing
        public List<LyricsHelperOption> LyricsHelpers { get; } =
            ActiveLyricsHelper.Inst.Available
                .Select(klass => new LyricsHelperOption(klass))
                .ToList();
        [Reactive] public partial LyricsHelperOption? LyricsHelper { get; set; }
        [Reactive] public partial bool LyricsHelperBrackets { get; set; }
        [Reactive] public partial bool PenPlusDefault { get; set; }
        [Reactive] public partial bool RenderStatusInTrackBar { get; set; }

        // Render
        [Reactive] public partial bool PreRender { get; set; }
        [Reactive] public partial int NumRenderThreads { get; set; }
        public int LogicalCoreCount {
            get => Environment.ProcessorCount;
        }
        public bool HighThreads => highThreads.Value;
        public int SafeMaxThreadCount {
            get => Math.Min(8, LogicalCoreCount / 2);
        }
        [Reactive] public partial bool SkipRenderingMutedTracks { get; set; }
        [Reactive] public partial bool ClearCacheOnQuit { get; set; }
        /// <summary>An ONNX setting changed since the app started. Static, so the notice survives reopening the dialog.</summary>
        public static bool OnnxRestartPending { get; set; }
        public List<OnnxWorkloadRowViewModel> OnnxWorkloadRows { get; }
        [Reactive] public partial bool OnnxSettingsChanged { get; set; }

        public List<string> MergePhrasesSecs { get; } = new List<string> { "Auto", "2.5", "5", "7.5", "10" };
        [Reactive] public partial int MergePhrasesSecIndex { get; set; }

        // GAME backend (onnx / ggml)
        public List<string> GameBackendOptions { get; } = new() { "ONNX", "GGML" };
        [Reactive] public partial string GameBackend { get; set; }

        // Appearance
        [Reactive] public partial string ThemeName { get; set; }

        [Reactive] public partial double UiScale { get; set; }
        [Reactive] public partial string UiFontPath { get; set; }
        [Reactive] public partial string UiFontFamily { get; set; }
        [Reactive] public partial bool UseUiFontForNotes { get; set; }
        public List<string>  UiFontFamilies { get; private set; } = new();
        [Reactive] public partial int DegreeStyle { get; set; }
        [Reactive] public partial bool UseTrackColor { get; set; }
        [Reactive] public partial bool ShowPortrait { get; set; }
        [Reactive] public partial bool ShowIcon { get; set; }
        [Reactive] public partial bool ShowGhostNotes { get; set; }
        [Reactive] public partial bool NoteHoverGlow { get; set; }
        [Reactive] public partial bool ReduceAnimations { get; set; }
        [Reactive] public partial bool ShowPlaybackNoteHighlight { get; set; }
        [Reactive] public partial bool ShowPlaybackNoteBounce { get; set; }
        [Reactive] public partial bool DetachPianoRoll { get; set; }
        public bool ThemeEditable => themeEditable.Value;
        public List<string> ThemeItems => ThemeManager.GetAvailableThemes();
        public bool IsThemeEditorOpen => Views.ThemeEditorWindow.IsOpen;

        // UTAU
        public List<string> DefaultRendererOptions { get; set; }
        [Reactive] public partial string DefaultRenderer { get; set; }
        [Reactive] public partial int OtoEditor { get; set; }
        public string VLabelerPath => Preferences.Default.VLabelerPath;
        public string SetParamPath => Preferences.Default.SetParamPath;

        // Diffsinger
        public List<int> DiffSingerStepsOptions { get; } = new List<int> { 2, 5, 10, 20, 50, 100, 200, 500, 1000 };
        public List<int> DiffSingerStepsVarianceOptions { get; } = new List<int> { 2, 5, 10, 20, 50, 100, 200, 500, 1000 };
        public List<int> DiffSingerStepsPitchOptions { get; } = new List<int> { 2, 5, 10, 20, 50, 100, 200, 500, 1000 };
        [Reactive] public partial int DiffSingerSteps { get; set; }
        [Reactive] public partial int DiffSingerStepsVariance { get; set; }
        [Reactive] public partial int DiffSingerStepsPitch { get; set; }
        [Reactive] public partial double DiffSingerDepth { get; set; }
        [Reactive] public partial bool DiffSingerTensorCache { get; set; }
        [Reactive] public partial bool DiffSingerVarianceLocalPitchPatch { get; set; }
        [Reactive] public partial bool DiffSingerLangCodeHide { get; set; }

        // Advanced
        [Reactive] public partial bool RememberMid { get; set; }
        [Reactive] public partial bool RememberUst { get; set; }
        [Reactive] public partial bool RememberVsqx { get; set; }
        [Reactive] public partial bool Wayland { get; set; }
        public bool CanWayland { get; set; }
        public string WinePath => Preferences.Default.WinePath;
        [Reactive] public partial bool DefaultSnapCurve { get; set; }

        private readonly ObservableAsPropertyHelper<bool> highThreads;
        private readonly ObservableAsPropertyHelper<bool> themeEditable;

        // WhenAnyValue emits the current value immediately on subscribe, not just on
        // change. For preferences that just need to persist changes to disk, that
        // means every subscription below would call Preferences.Save() once during
        // construction with the value that was just loaded from disk - Skip(1) drops
        // that redundant initial emission and keeps only real changes.
        void PersistOn<T>(IObservable<T> source, Action<T> assign) where T : notnull {
            source.Skip(1).Subscribe(v => {
                assign(v);
                Preferences.Save();
            });
        }

        public PreferencesViewModel() {
            var audioOutput = PlaybackManager.Inst.AudioOutput;
            if (audioOutput != null) {
                AudioOutputDevices = audioOutput.GetOutputDevices();
                int deviceNumber = audioOutput.DeviceNumber;
                var device = AudioOutputDevices.FirstOrDefault(d => d.deviceNumber == deviceNumber);
                if (device != null) {
                    AudioOutputDevice = device;
                }
            }
            UseSystemDefaultDevice = Preferences.Default.UseSystemDefaultAudioDevice;
            AudioBackEnd = Preferences.Default.AudioBackEnd;
            PlaybackAutoScroll = Preferences.Default.PlaybackAutoScroll;
            PlayPosMarkerMargin = Preferences.Default.PlayPosMarkerMargin;
            MetronomeVolume = Preferences.Default.MetronomeVolume;
            MetronomeHighFrequency = Preferences.Default.MetronomeHighFrequency;
            MetronomeLowFrequency = Preferences.Default.MetronomeLowFrequency;
            LockStartTime = Preferences.Default.LockStartTime;
            InstallToAdditionalSingersPath = Preferences.Default.InstallToAdditionalSingersPath;
            InstallToAdditionalResamplersPath = Preferences.Default.InstallToAdditionalResamplersPath;
            LoadDeepFolders = Preferences.Default.LoadDeepFolderSinger;
            ToolsManager.Inst.Initialize();
            var pattern = new Regex(@"Strings\.([\w-]+)\.axaml");
            Languages = App.GetLanguages().Keys
                .Select(lang => CultureInfo.GetCultureInfo(lang))
                .ToList();
            Language = string.IsNullOrEmpty(Preferences.Default.Language)
                ? null
                : CultureInfo.GetCultureInfo(Preferences.Default.Language);
            SortingOrders = Languages.ToList();
            SortingOrders.Insert(0, CultureInfo.InvariantCulture);
            SortingOrder = Preferences.Default.SortingOrder == null ? Language
                : string.IsNullOrEmpty(Preferences.Default.SortingOrder) ? CultureInfo.InvariantCulture
                : CultureInfo.GetCultureInfo(Preferences.Default.SortingOrder);
            PreRender = Preferences.Default.PreRender;
            DefaultRendererOptions = Renderers.getRendererOptions();
            DefaultRenderer = String.IsNullOrEmpty(Preferences.Default.DefaultRenderer) ?
               DefaultRendererOptions[0] : Preferences.Default.DefaultRenderer;
            NumRenderThreads = Preferences.Default.NumRenderThreads;
            OnnxSettingsChanged = OnnxRestartPending;
            var runnerOptions = Onnx.getRunnerOptions();
            var devicesByRunner = new Dictionary<string, IReadOnlyList<GpuInfo>>(StringComparer.Ordinal);
            IReadOnlyList<GpuInfo> GetCachedDevices(string runner) {
                if (!devicesByRunner.TryGetValue(runner, out var list)) {
                    list = Onnx.GetDevices(runner);
                    devicesByRunner[runner] = list;
                }
                return list;
            }
            var workloadRows = new List<OnnxWorkloadRowViewModel>();
            OnnxWorkloadRowViewModel? defaultOnnxRow = null;
            void MarkOnnxChanged() {
                OnnxRestartPending = true;
                OnnxSettingsChanged = true;
            }
            defaultOnnxRow = OnnxWorkloadRowViewModel.CreateDefault(
                runnerOptions,
                GetCachedDevices,
                () => {
                    MarkOnnxChanged();
                    foreach (var row in workloadRows) {
                        row.SyncFromDefault(defaultOnnxRow!);
                    }
                });
            workloadRows.Add(defaultOnnxRow);
            var registeredRows = OnnxWorkloadRegistry.GetAll()
                .Select(desc => OnnxWorkloadRowViewModel.CreateWorkload(
                    desc,
                    runnerOptions,
                    GetCachedDevices,
                    defaultOnnxRow,
                    MarkOnnxChanged))
                .OrderBy(r => r.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(r => r.WorkloadId, StringComparer.Ordinal);
            workloadRows.AddRange(registeredRows);
            OnnxWorkloadRows = workloadRows;
            MergePhrasesSecIndex = Math.Max(0, MergePhrasesSecs.IndexOf(
                Preferences.Default.MergePhrasesSec == 0
                    ? "Auto"
                    : Preferences.Default.MergePhrasesSec.ToString()));
            // GAME backend: ONNX is the default, GGML is available when installed.
            // The options list always includes both so the ComboBox UX is stable.
            GameBackend = Preferences.Default.GameBackend switch {
                "ggml" => "GGML",
                _ => "ONNX",  // default / empty / unrecognized all map to ONNX
            };
            DiffSingerDepth = Preferences.Default.DiffSingerDepth * 100;
            DiffSingerSteps = Preferences.Default.DiffSingerSteps;
            DiffSingerStepsVariance = Preferences.Default.DiffSingerStepsVariance;
            DiffSingerStepsPitch = Preferences.Default.DiffSingerStepsPitch;
            DiffSingerTensorCache = Preferences.Default.DiffSingerTensorCache;
            DiffSingerVarianceLocalPitchPatch = Preferences.Default.DiffSingerVarianceLocalPitchPatch;
            DiffSingerLangCodeHide = Preferences.Default.DiffSingerLangCodeHide;
            SkipRenderingMutedTracks = Preferences.Default.SkipRenderingMutedTracks;
            ThemeName = Preferences.Default.ThemeName;
            UiScale = Preferences.Default.UiScale;
            UiFontPath = Preferences.Default.UiFontPath;
            UiFontFamily = Preferences.Default.UiFontFamily;
            UseUiFontForNotes = Preferences.Default.UseUiFontForNotes;
            RefreshUiFontFamilies();
            DegreeStyle = Preferences.Default.DegreeStyle;
            UseTrackColor = Preferences.Default.UseTrackColor;
            ShowPortrait = Preferences.Default.ShowPortrait;
            ShowIcon = Preferences.Default.ShowIcon;
            ShowGhostNotes = Preferences.Default.ShowGhostNotes;
            NoteHoverGlow = Preferences.Default.NoteHoverGlow;
            ReduceAnimations = Preferences.Default.ReduceAnimations;
            ShowPlaybackNoteHighlight = Preferences.Default.ShowPlaybackNoteHighlight;
            ShowPlaybackNoteBounce = Preferences.Default.ShowPlaybackNoteBounce;
            DetachPianoRoll = Preferences.Default.DetachPianoRoll;
            Channel = Preferences.Default.Channel switch {
                "beta" => 1,
                "alpha" => 2,
                _ => 0
            };
            PlaySineWhenNoSinger = Preferences.Default.PlaySineWhenNoSinger;
            LyricsHelper = LyricsHelpers.FirstOrDefault(option => option.klass.Equals(ActiveLyricsHelper.Inst.GetPreferred()));
            LyricsHelperBrackets = Preferences.Default.LyricsHelperBrackets;
            RenderStatusInTrackBar = Preferences.Default.RenderStatusInTrackBar;
            OtoEditor = Preferences.Default.OtoEditor;
            RememberMid = Preferences.Default.RememberMid;
            RememberUst = Preferences.Default.RememberUst;
            RememberVsqx = Preferences.Default.RememberVsqx;
            DefaultSnapCurve = Preferences.Default.DefaultSnapCurve;
            ClearCacheOnQuit = Preferences.Default.ClearCacheOnQuit;
            Wayland = Preferences.Default.UseWayland;
            CanWayland = Preferences.CheckForWayland();

            MessageBus.Current.Listen<ThemeEditorStateChangedEvent>()
                .Subscribe(_ => this.RaisePropertyChanged(nameof(IsThemeEditorOpen)));

            // Derived UI-only state: these should reflect the loaded value right
            // away, so unlike the persistence subscriptions below they are not
            // Skip(1)'d, and ToProperty raises change notifications for us instead
            // of relying on a manual RaisePropertyChanged call in an unrelated
            // subscription.
            this.WhenAnyValue(vm => vm.NumRenderThreads)
                .Select(n => n > SafeMaxThreadCount)
                .ToProperty(this, vm => vm.HighThreads, out highThreads);
            this.WhenAnyValue(vm => vm.ThemeName)
                .Select(themeName => themeName != "Light" && themeName != "Dark" && !Colors.CustomTheme.IsPackageTheme(themeName))
                .ToProperty(this, vm => vm.ThemeEditable, out themeEditable);

            PersistOn(this.WhenAnyValue(vm => vm.UseSystemDefaultDevice),
                useDefault => Preferences.Default.UseSystemDefaultAudioDevice = useDefault);
            this.WhenAnyValue(vm => vm.AudioOutputDevice)
                .Skip(1)
                .OfType<AudioOutputDevice>()
                .SubscribeOn(AvaloniaScheduler.Instance)
                .Subscribe(device => {
                    if (UseSystemDefaultDevice) {
                        return;
                    }
                    if (PlaybackManager.Inst.AudioOutput != null) {
                        try {
                            PlaybackManager.Inst.AudioOutput.SelectDevice(device.guid, device.deviceNumber);
                        } catch (Exception e) {
                            DocManager.Inst.ExecuteCmd(new ErrorMessageNotification($"Failed to select device {device.name}", e));
                        }
                    }
                });
            PersistOn(this.WhenAnyValue(vm => vm.AudioBackEnd),
                index => Preferences.Default.AudioBackEnd = index);
            PersistOn(this.WhenAnyValue(vm => vm.ReduceAnimations),
                reduceAnimations => Preferences.Default.ReduceAnimations = reduceAnimations);
            PersistOn(this.WhenAnyValue(vm => vm.PlaybackAutoScroll),
                autoScroll => Preferences.Default.PlaybackAutoScroll = autoScroll);
            PersistOn(this.WhenAnyValue(vm => vm.PlayPosMarkerMargin),
                playPosMarkerMargin => Preferences.Default.PlayPosMarkerMargin = playPosMarkerMargin);
            PersistOn(this.WhenAnyValue(vm => vm.MetronomeVolume),
                metronomeVolume => Preferences.Default.MetronomeVolume = metronomeVolume);
            PersistOn(this.WhenAnyValue(vm => vm.MetronomeHighFrequency),
                metronomeHighFrequency => Preferences.Default.MetronomeHighFrequency = metronomeHighFrequency);
            PersistOn(this.WhenAnyValue(vm => vm.MetronomeLowFrequency),
                metronomeLowFrequency => Preferences.Default.MetronomeLowFrequency = metronomeLowFrequency);
            PersistOn(this.WhenAnyValue(vm => vm.LockStartTime),
                lockStartTime => Preferences.Default.LockStartTime = lockStartTime);
            PersistOn(this.WhenAnyValue(vm => vm.InstallToAdditionalSingersPath),
                additionalSingersPath => Preferences.Default.InstallToAdditionalSingersPath = additionalSingersPath);
            PersistOn(this.WhenAnyValue(vm => vm.InstallToAdditionalResamplersPath),
                additionalResamplersPath => Preferences.Default.InstallToAdditionalResamplersPath = additionalResamplersPath);
            PersistOn(this.WhenAnyValue(vm => vm.Wayland),
                wayland => Preferences.Default.UseWayland = wayland);
            PersistOn(this.WhenAnyValue(vm => vm.LoadDeepFolders),
                loadDeepFolders => Preferences.Default.LoadDeepFolderSinger = loadDeepFolders);
            PersistOn(this.WhenAnyValue(vm => vm.PreRender),
                preRender => Preferences.Default.PreRender = preRender);
            this.WhenAnyValue(vm => vm.Language)
                .Skip(1)
                .OfType<CultureInfo>()
                .Subscribe(lang => {
                    Preferences.Default.Language = lang?.Name ?? string.Empty;
                    Preferences.Save();
                    App.SetLanguage(Preferences.Default.Language);
                    MessageBus.Current.SendMessage(new NotesRefreshEvent());
                    foreach (var row in OnnxWorkloadRows) {
                        row.RefreshLocalizedText();
                    }
                });
            this.WhenAnyValue(vm => vm.SortingOrder)
                .Skip(1)
                .OfType<CultureInfo>()
                .Subscribe(so => {
                    Preferences.Default.SortingOrder = so?.Name ?? null;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.ThemeName)
                .Skip(1)
                .Subscribe(themeName => {
                    if (!IsThemeEditorOpen) {
                        Preferences.Default.ThemeName = themeName;
                        Preferences.Save();
                        App.SetTheme();
                    }
                });
            this.WhenAnyValue(vm => vm.UiScale)
                .Subscribe(scale => {
                    scale = Math.Round(scale, 2);
                    Preferences.Default.UiScale = scale;
                    Preferences.Save();
                    App.SetUiScale(scale);
                });
            this.WhenAnyValue(vm => vm.UiFontPath)
                .Skip(1)
                .Subscribe(path => {
                    Preferences.Default.UiFontPath = UiFontManager.IsSupportedFontPath(path) ? path : string.Empty;
                    Preferences.Save();
                    UiFontManager.Apply();
                    RefreshUiFontFamilies();
                });
            this.WhenAnyValue(vm => vm.UiFontFamily)
                .Skip(1)
                .Subscribe(family => {
                    Preferences.Default.UiFontFamily = family?.Trim() ?? string.Empty;
                    Preferences.Save();
                    UiFontManager.Apply();
                });
            this.WhenAnyValue(vm => vm.UseUiFontForNotes)
                .Skip(1)
                .Subscribe(useUiFont => {
                    Preferences.Default.UseUiFontForNotes = useUiFont;
                    Preferences.Save();
                    OpenUtau.App.Controls.TextLayoutCache.Clear();
                    MessageBus.Current.SendMessage(new NotesRefreshEvent());
                });
            this.WhenAnyValue(vm => vm.DegreeStyle)
                .Skip(1)
                .Subscribe(degreeStyle => {
                    Preferences.Default.DegreeStyle = degreeStyle;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new PianorollRefreshEvent("Part"));
                });
            this.WhenAnyValue(vm => vm.UseTrackColor)
                .Skip(1)
                .Subscribe(trackColor => {
                    Preferences.Default.UseTrackColor = trackColor;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new PianorollRefreshEvent("TrackColor"));
                });
            this.WhenAnyValue(vm => vm.ShowPortrait)
                .Skip(1)
                .Subscribe(showPortrait => {
                    Preferences.Default.ShowPortrait = showPortrait;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new PianorollRefreshEvent("Portrait"));
                });
            this.WhenAnyValue(vm => vm.ShowIcon)
                .Skip(1)
                .Subscribe(showIcon => {
                    Preferences.Default.ShowIcon = showIcon;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new PianorollRefreshEvent("Portrait"));
                });
            this.WhenAnyValue(vm => vm.ShowGhostNotes)
                .Skip(1)
                .Subscribe(showGhostNotes => {
                    Preferences.Default.ShowGhostNotes = showGhostNotes;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new PianorollRefreshEvent("Part"));
                });
            this.WhenAnyValue(vm => vm.NoteHoverGlow)
                .Skip(1)
                .Subscribe(noteHoverGlow => {
                    Preferences.Default.NoteHoverGlow = noteHoverGlow;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new NotesRefreshEvent());
                });
            this.WhenAnyValue(vm => vm.ShowPlaybackNoteHighlight)
                .Skip(1)
                .Subscribe(showPlaybackNoteHighlight => {
                    Preferences.Default.ShowPlaybackNoteHighlight = showPlaybackNoteHighlight;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new PianorollRefreshEvent("PlaybackNoteHighlight"));
                });
            this.WhenAnyValue(vm => vm.ShowPlaybackNoteBounce)
                .Skip(1)
                .Subscribe(showPlaybackNoteBounce => {
                    Preferences.Default.ShowPlaybackNoteBounce = showPlaybackNoteBounce;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new PianorollRefreshEvent("PlaybackNoteBounce"));
                });
            this.WhenAnyValue(vm => vm.DetachPianoRoll)
                .Skip(1)
                .Subscribe(detachPianoRoll => {
                    Preferences.Default.DetachPianoRoll = detachPianoRoll;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new PianorollRefreshEvent("Attachment"));
                });
            PersistOn(this.WhenAnyValue(vm => vm.Channel), channel => {
                Preferences.Default.Channel = channel switch {
                    1 => "beta",
                    2 => "alpha",
                    _ => "stable"
                };
            });
            PersistOn(this.WhenAnyValue(vm => vm.PlaySineWhenNoSinger), playSine => {
                Preferences.Default.PlaySineWhenNoSinger = playSine;
                DocManager.Inst.ExecuteCmd(new ValidateProjectNotification());
                DocManager.Inst.ExecuteCmd(new WaveformReadyNotification());
                MessageBus.Current.SendMessage(new TracksRefreshEvent());
            });
            this.WhenAnyValue(vm => vm.LyricsHelper)
                .Skip(1)
                .OfType<LyricsHelperOption>()
                .Subscribe(option => {
                    ActiveLyricsHelper.Inst.Set(option?.klass);
                    Preferences.Default.LyricHelper = option?.klass?.Name ?? string.Empty;
                    Preferences.Save();
                });
            PersistOn(this.WhenAnyValue(vm => vm.LyricsHelperBrackets),
                brackets => Preferences.Default.LyricsHelperBrackets = brackets);
            PersistOn(this.WhenAnyValue(vm => vm.RenderStatusInTrackBar),
                renderStatus => {
                    Preferences.Default.RenderStatusInTrackBar = renderStatus;
                    MessageBus.Current.SendMessage(new TracksRefreshEvent());
                });
            PersistOn(this.WhenAnyValue(vm => vm.OtoEditor),
                index => Preferences.Default.OtoEditor = index);
            PersistOn(this.WhenAnyValue(vm => vm.NumRenderThreads),
                index => {
                    Preferences.Default.NumRenderThreads = index;
                    Core.Execution.AppSession.Current.Lanes.SetCpuRenderConcurrency(index);
                });
            PersistOn(this.WhenAnyValue(vm => vm.DefaultRenderer),
                index => Preferences.Default.DefaultRenderer = index);
            this.WhenAnyValue(vm => vm.MergePhrasesSecIndex)
                .Skip(1)
                .Subscribe(index => {
                    if (index < 0 || index >= MergePhrasesSecs.Count) {
                        return;
                    }
                    string item = MergePhrasesSecs[index];
                    Preferences.Default.MergePhrasesSec = item == "Auto" ? 0 : float.Parse(item);
                    Preferences.Save();
                    DocManager.Inst.ExecuteCmd(new ValidateProjectNotification());
                    DocManager.Inst.ExecuteCmd(new PreRenderNotification());
                });
            PersistOn(this.WhenAnyValue(vm => vm.GameBackend),
                backend => Preferences.Default.GameBackend = backend == "GGML" ? "ggml" : "onnx");
            PersistOn(this.WhenAnyValue(vm => vm.RememberMid),
                value => Preferences.Default.RememberMid = value);
            PersistOn(this.WhenAnyValue(vm => vm.RememberUst),
                value => Preferences.Default.RememberUst = value);
            PersistOn(this.WhenAnyValue(vm => vm.RememberVsqx),
                value => Preferences.Default.RememberVsqx = value);
            PersistOn(this.WhenAnyValue(vm => vm.DefaultSnapCurve),
                value => Preferences.Default.DefaultSnapCurve = value);
            PersistOn(this.WhenAnyValue(vm => vm.ClearCacheOnQuit),
                value => Preferences.Default.ClearCacheOnQuit = value);
            PersistOn(this.WhenAnyValue(vm => vm.DiffSingerSteps),
                value => Preferences.Default.DiffSingerSteps = value);
            PersistOn(this.WhenAnyValue(vm => vm.DiffSingerStepsVariance),
                value => Preferences.Default.DiffSingerStepsVariance = value);
            PersistOn(this.WhenAnyValue(vm => vm.DiffSingerStepsPitch),
                value => Preferences.Default.DiffSingerStepsPitch = value);
            PersistOn(this.WhenAnyValue(vm => vm.DiffSingerDepth),
                value => Preferences.Default.DiffSingerDepth = value / 100);
            PersistOn(this.WhenAnyValue(vm => vm.DiffSingerTensorCache),
                value => Preferences.Default.DiffSingerTensorCache = value);
            PersistOn(this.WhenAnyValue(vm => vm.DiffSingerVarianceLocalPitchPatch),
                value => Preferences.Default.DiffSingerVarianceLocalPitchPatch = value);
            PersistOn(this.WhenAnyValue(vm => vm.DiffSingerLangCodeHide),
                value => Preferences.Default.DiffSingerLangCodeHide = value);
            PersistOn(this.WhenAnyValue(vm => vm.SkipRenderingMutedTracks),
                skipRenderingMutedTracks => Preferences.Default.SkipRenderingMutedTracks = skipRenderingMutedTracks);
        }

        public void TestAudioOutputDevice() {
            try {
                PlaybackManager.Inst.PlayTestSound();
            } catch (Exception e) {
                Log.Error(e, "Failed to play test sound.");
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification("Failed to play test sound.", e));
            }
        }
        public void TestMetronome() {
            try {
                PlaybackManager.Inst.PlayMetronomeClick();
            } catch (Exception e) {
                Log.Error(e, "Failed to play metronome preview.");
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification("Failed to play metronome preview.", e));
            }
        }

        public void ResetMetronomeVolume() {
            MetronomeVolume = new Preferences.SerializablePreferences().MetronomeVolume;
        }

        public void ResetMetronomeHighFrequency() {
            MetronomeHighFrequency = new Preferences.SerializablePreferences().MetronomeHighFrequency;
        }

        public void ResetMetronomeLowFrequency() {
            MetronomeLowFrequency = new Preferences.SerializablePreferences().MetronomeLowFrequency;
        }

        public void OpenResamplerLocation() {
            try {
                string path = PathManager.Inst.ResamplersPath;
                Directory.CreateDirectory(path);
                OS.OpenFolder(path);
            } catch (Exception e) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
            }
        }

        public void SetAddlSingersPath(string path) {
            Preferences.Default.AdditionalSingerPath = path;
            Preferences.Save();
            this.RaisePropertyChanged(nameof(AdditionalSingersPath));
        }

        public void SetAddlResamplersPath(string path) {
            Preferences.Default.AdditionalResamplerPath = path;
            Preferences.Save();
            ToolsManager.Inst.SearchResamplers();
            this.RaisePropertyChanged(nameof(AdditionalResamplersPath));
        }

        public void SetVLabelerPath(string path) {
            Preferences.Default.VLabelerPath = path;
            Preferences.Save();
            this.RaisePropertyChanged(nameof(VLabelerPath));
        }

        public void SetSetParamPath(string path) {
            Preferences.Default.SetParamPath = path;
            Preferences.Save();
            this.RaisePropertyChanged(nameof(SetParamPath));
        }

        public void DecreaseUiScale() {
            UiScale = Math.Max(0.75, Math.Round(UiScale - 0.05, 2));
        }

        public void IncreaseUiScale() {
            UiScale = Math.Min(2.0, Math.Round(UiScale + 0.05, 2));
        }

        public void ResetUiScale() {
            UiScale = 1.0;
        }

        public void SetUiFontPath(string path) {
            UiFontPath = path;
            UiFontFamily = UiFontManager.GetSuggestedFamilyName(path);
        }

        public void ResetUiFont() {
            UiFontPath = string.Empty;
            UiFontFamily = string.Empty;
        }

        private void RefreshUiFontFamilies() {
            UiFontFamilies = UiFontManager.GetAvailableFontFamilies();
            if (!string.IsNullOrWhiteSpace(UiFontFamily)
                && !UiFontFamilies.Contains(UiFontFamily, StringComparer.OrdinalIgnoreCase)) {
                UiFontFamilies.Insert(0, UiFontFamily);
            }
            this.RaisePropertyChanged(nameof(UiFontFamilies));
        }

        public void SetWinePath(string path) {
            Preferences.Default.WinePath = path;
            Preferences.Save();
            ToolsManager.Inst.Initialize();
            this.RaisePropertyChanged(nameof(WinePath));
        }

        public void RefreshThemes() {
            Colors.CustomTheme.ListThemes();
            _ = OudepLoaderRegistry.LoadAllAsync();
            this.RaisePropertyChanged(nameof(ThemeItems));
        }
    }
}
