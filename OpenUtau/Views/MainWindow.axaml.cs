using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Notifications;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtau.Core.Analysis;
using OpenUtau.Core.DawIntegration;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using ReactiveUI;
using ReactiveUI.Primitives;
using Serilog;
using SharpCompress;
using Path = System.IO.Path;
using Point = Avalonia.Point;

namespace OpenUtau.App.Views {
    public partial class MainWindow : Window, ICmdSubscriber {
        private readonly KeyModifiers cmdKey =
            OS.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        private readonly MainWindowViewModel viewModel;

        private readonly ValueGlide hScroll;
        private readonly ValueGlide vScroll;
        private readonly ZoomGlide xZoom;
        private readonly ValueGlide trackHeight;

        private PianoRollDetachedWindow? pianoRollWindow;
        private PianoRoll? pianoRoll;
        private WindowNotificationManager notificationManager;

        private PartEditState? partEditState;

        // Time range selection state
        private bool isSelectingRange;
        private bool rangeSelectDragged;
        private Point rangeSelectStartPoint = default;
        private const double RangeSelectThreshold = 5; // pixels

        private readonly DispatcherTimer timer;
        private readonly DispatcherTimer autosaveTimer;
        private bool forceClose;

        private bool shouldOpenPartsContextMenu;

        private readonly ReactiveCommand<UPart, RxVoid> PartRenameCommand;
        private readonly ReactiveCommand<UPart, RxVoid> PartGotoFileCommand;
        private readonly ReactiveCommand<UPart, RxVoid> PartReplaceAudioCommand;
        private readonly ReactiveCommand<UPart, RxVoid> PartTranscribeCommand;
        private readonly ReactiveCommand<UPart, RxVoid> PartMergeCommand;
        private readonly ReactiveCommand<UPart, RxVoid> PartSplitCommand;

        public MainWindow() {
            Log.Information("Creating main window.");
            // Set before InitializeComponent, so bindings to the window's view model resolve on first evaluation.
            DataContext = viewModel = new MainWindowViewModel {
                // give the viewmodel a way to prompt/save using the view's existing method
                AskIfSaveAndContinue = AskIfSaveAndContinue
            };
            InitializeComponent();
            Log.Information("Initialized main window component.");

            // Edit commands validate once per frame instead of once per pointer move.
            DocManager.Inst.RequestFrame = action => RequestAnimationFrame(_ => action());

            DawAutoConnector.Inst.Enabled = Preferences.Default.DawAutoConnect;

            var smoothViewport = new SmoothViewport(this);
            hScroll = smoothViewport.Scroll(HScrollBar);
            vScroll = smoothViewport.Scroll(VScrollBar);
            xZoom = smoothViewport.Zoom((position, delta) => viewModel.TracksViewModel.OnXZoomed(position, delta));
            // Track height steps by TrackHeightDelta per wheel step and glides between the steps.
            trackHeight = smoothViewport.Value(
                () => viewModel.TracksViewModel.TrackHeight,
                height => viewModel.TracksViewModel.SetTrackHeight(height),
                () => ViewConstants.TrackHeightMin,
                () => ViewConstants.TrackHeightMax);

            viewModel.AddTempoChangeCmd = ReactiveCommand.Create<int>(tick => AddTempoChange(tick));
            viewModel.DelTempoChangeCmd = ReactiveCommand.Create<int>(tick => DelTempoChange(tick));
            viewModel.AddTimeSigChangeCmd = ReactiveCommand.Create<int>(bar => AddTimeSigChange(bar));
            viewModel.DelTimeSigChangeCmd = ReactiveCommand.Create<int>(bar => DelTimeSigChange(bar));

            timer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(15),
                DispatcherPriority.Normal,
                (sender, args) => {
                    PlaybackManager.Inst.UpdatePlayPos();
                    var pvm = viewModel.PlaybackViewModel;
                    pvm.RaisePropertyChanged(nameof(pvm.IsPlaying));
                    pvm.RaisePropertyChanged(nameof(pvm.ShowPlayPosHighlight));
                });
            timer.Start();

            autosaveTimer = new DispatcherTimer(
                TimeSpan.FromSeconds(30),
                DispatcherPriority.Normal,
                (_, _) => {
                    string result = DocManager.Inst.AutoSave();
                    if (!string.IsNullOrEmpty(result)) {
                        DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, ThemeManager.GetString(result)));
                    }
                });
            autosaveTimer.Start();

            notificationManager = new WindowNotificationManager(this) {
                Position = NotificationPosition.BottomCenter,
                MaxItems = 3
            };

            PartRenameCommand = ReactiveCommand.Create<UPart>(part => RenamePart(part));
            PartGotoFileCommand = ReactiveCommand.Create<UPart>(part => GotoFile(part));
            PartReplaceAudioCommand = ReactiveCommand.Create<UPart>(part => ReplaceAudio(part));
            PartTranscribeCommand = ReactiveCommand.Create<UPart>(part => Transcribe(part));
            PartMergeCommand = ReactiveCommand.Create<UPart>(part => MergePart(part));
            PartSplitCommand = ReactiveCommand.Create<UPart>(async part =>  await SplitPart(part));

            AddHandler(DragDrop.DropEvent, OnDrop);

            if (Preferences.Default.MainWindowSize.TryGetPosition(out int x, out int y)) {
                Position = new PixelPoint(x, y);
            }
            WindowState = (WindowState)Preferences.Default.MainWindowSize.State;

            DocManager.Inst.AddSubscriber(this);

            Log.Information("Main window checking Update.");
            UpdaterDialog.CheckForUpdate(
                dialog => dialog.Show(this),
                () => (Application.Current?.ApplicationLifetime as IControlledApplicationLifetime)?.Shutdown(),
                TaskScheduler.FromCurrentSynchronizationContext());
            Log.Information("Created main window.");
            this.Cursor = null;
        }

        public void InitProject() {
            viewModel.InitProject(this);
        }

        void OnEditTimeSignature(object sender, PointerPressedEventArgs args) {
            var project = DocManager.Inst.Project;
            var timeSig = project.timeSignatures[0];
            var dialog = new TimeSignatureDialog(timeSig.beatPerBar, timeSig.beatUnit);
            dialog.OnOk = (beatPerBar, beatUnit) => {
                viewModel.PlaybackViewModel.SetTimeSignature(beatPerBar, beatUnit);
            };
            dialog.ShowDialog(this);
            // Workaround for https://github.com/AvaloniaUI/Avalonia/issues/3986
            args.Pointer.Capture(null);
        }

        void OnEditBpm(object sender, PointerPressedEventArgs args) {
            var project = DocManager.Inst.Project;
            var dialog = new TypeInDialog();
            dialog.Title = "BPM";
            dialog.SetText(project.tempos[0].bpm.ToString());
            dialog.TextBox.AddHandler(PointerWheelChangedEvent, (s, e) => {
                if (double.TryParse(dialog.TextBox.Text, out double bpm)) {
                    dialog.SetText(HandleBpmScroll(bpm, e).ToString());
                }
            });
            dialog.onFinish = s => {
                if (double.TryParse(s, out double bpm)) {
                    viewModel.PlaybackViewModel.SetBpm(bpm);
                }
            };
            dialog.ShowDialog(this);
            // Workaround for https://github.com/AvaloniaUI/Avalonia/issues/3986
            args.Pointer.Capture(null);
        }

        void OnEditBpmScroll(object sender, PointerWheelEventArgs args) {
            if (!viewModel.PlaybackViewModel.IsPlaying) viewModel.PlaybackViewModel.SetBpm(HandleBpmScroll(viewModel.PlaybackViewModel.Bpm, args));
        }

        private double HandleBpmScroll(double bpm, PointerWheelEventArgs args, int decimals = 2) {
            var multiplier = 1f;

            if (args.KeyModifiers != KeyModifiers.None) {
                if (args.KeyModifiers.HasFlag(KeyModifiers.Shift)) {
                    multiplier *= 2f;
                }

                if (args.KeyModifiers.HasFlag(KeyModifiers.Control)) {
                    multiplier *= 0.1f;
                } else if (args.KeyModifiers.HasFlag(KeyModifiers.Alt)) {
                    multiplier *= 0.01f;
                }
            } else {
                multiplier = 1f;
            }

            if (args.Delta.Y > 0) {
                bpm += multiplier;
            } else if (args.Delta.Y < 0) {
                bpm -= multiplier;
            }

            if (decimals != -1) {
                bpm = double.Round(bpm, decimals);
            }

            return bpm;
        }
        
        private void AddTempoChange(int tick) {
            var project = DocManager.Inst.Project;
            var dialog = new TypeInDialog {
                Title = "BPM"
            };
            dialog.SetText(project.tempos[0].bpm.ToString());
            dialog.TextBox.AddHandler(PointerWheelChangedEvent, (s, e) => {
                if (double.TryParse(dialog.TextBox.Text, out double bpm)) {
                    dialog.SetText(HandleBpmScroll(bpm, e).ToString());
                }
            });
            dialog.onFinish = s => {
                if (double.TryParse(s, out double bpm)) {
                    DocManager.Inst.StartUndoGroup("command.project.tempo");
                    DocManager.Inst.ExecuteCmd(new AddTempoChangeCommand(
                        project, tick, bpm));
                    DocManager.Inst.EndUndoGroup();
                }
            };
            dialog.ShowDialog(this);
        }

        private void DelTempoChange(int tick) {
            var project = DocManager.Inst.Project;
            DocManager.Inst.StartUndoGroup("command.project.tempo");
            DocManager.Inst.ExecuteCmd(new DelTempoChangeCommand(project, tick));
            DocManager.Inst.EndUndoGroup();
        }

        void OnMenuRemapTimeaxis(object sender, RoutedEventArgs e) {
            var project = DocManager.Inst.Project;
            var dialog = new TypeInDialog {
                Title = ThemeManager.GetString("menu.project.remaptimeaxis")
            };
            dialog.Height = 200;
            dialog.SetPrompt(ThemeManager.GetString("dialogs.remaptimeaxis.message"));
            dialog.SetText(project.tempos[0].bpm.ToString());
            dialog.onFinish = s => {
                try {
                    if (double.TryParse(s, out double bpm)) {
                        DocManager.Inst.StartUndoGroup("command.project.tempo");
                        var oldTimeAxis = project.timeAxis.Clone();
                        DocManager.Inst.ExecuteCmd(new BpmCommand(
                            project, bpm));
                        foreach (var tempo in project.tempos.Skip(1)) {
                            DocManager.Inst.ExecuteCmd(new DelTempoChangeCommand(
                                project, tempo.position));
                        }
                        viewModel.RemapTimeAxis(oldTimeAxis, project.timeAxis.Clone());
                        DocManager.Inst.EndUndoGroup();
                    }
                } catch (Exception e) {
                    Log.Error(e, "Failed to open project location");
                    MessageBox.ShowError(this, new MessageCustomizableException("Failed to open project location", "<translate:errors.failed.openlocation>: project location", e));
                }
            };
            dialog.ShowDialog(this);
        }

        private void AddTimeSigChange(int bar) {
            var project = DocManager.Inst.Project;
            var timeSig = project.timeAxis.TimeSignatureAtBar(bar);
            var dialog = new TimeSignatureDialog(timeSig.beatPerBar, timeSig.beatUnit);
            dialog.OnOk = (beatPerBar, beatUnit) => {
                DocManager.Inst.StartUndoGroup("command.project.timesignature");
                DocManager.Inst.ExecuteCmd(new AddTimeSigCommand(
                    project, bar, dialog.BeatPerBar, dialog.BeatUnit));
                DocManager.Inst.EndUndoGroup();
            };
            dialog.ShowDialog(this);
        }

        private void DelTimeSigChange(int bar) {
            var project = DocManager.Inst.Project;
            DocManager.Inst.StartUndoGroup("command.project.timesignature");
            DocManager.Inst.ExecuteCmd(new DelTimeSigCommand(project, bar));
            DocManager.Inst.EndUndoGroup();
        }

        void OnMenuNew(object sender, RoutedEventArgs args) => NewProject();
        async void NewProject() {
            if (!DocManager.Inst.ChangesSaved && !await AskIfSaveAndContinue()) {
                return;
            }
            viewModel.NewProject();
            viewModel.Page = 1;
        }

        void OnMenuOpen(object sender, RoutedEventArgs args) => Open();
        async void Open() {
            if (!DocManager.Inst.ChangesSaved && !await AskIfSaveAndContinue()) {
                return;
            }
            var files = await FilePicker.OpenFilesAboutProject(
                this, "menu.file.open",
                FilePicker.ProjectFiles,
                FilePicker.USTX,
                FilePicker.VSQX,
                FilePicker.UST,
                FilePicker.MIDI,
                FilePicker.UFDATA,
                FilePicker.MUSICXML,
                FilePicker.SVP);
            if (files == null || files.Length == 0) {
                return;
            }
            try {
                viewModel.OpenProject(files);
                viewModel.Page = 1;
            } catch (Exception e) {
                Log.Error(e, $"Failed to open files {string.Join("\n", files)}");
                _ = await MessageBox.ShowError(this, new MessageCustomizableException($"Failed to open files {string.Join("\n", files)}", $"<translate:errors.failed.openfile>:\n{string.Join("\n", files)}", e));
            }
        }

        void OnMainMenuOpened(object sender, RoutedEventArgs args) {
            viewModel.RefreshOpenRecent();
            viewModel.RefreshTemplates();
            viewModel.RefreshCacheSize();
        }

        void OnMainMenuClosed(object sender, RoutedEventArgs args) {
            Focus(); // Force unfocus menu for key down events.
        }

        void OnMainMenuPointerLeave(object sender, PointerEventArgs args) {
            Focus(); // Force unfocus menu for key down events.
        }

        void OnClearWarnings(object sender, RoutedEventArgs args) {
            WarningsButton.Flyout?.Hide();
            viewModel.ClearWarnings();
        }

        void OnDismissWarning(object sender, RoutedEventArgs args) {
            if (sender is Button { DataContext: WarningItem warning }) {
                viewModel.ClearWarnings(warning.Key);
                if (!viewModel.HasWarnings) {
                    WarningsButton.Flyout?.Hide();
                }
            }
        }

        void OnMenuOpenProjectLocation(object sender, RoutedEventArgs args) {
            var project = DocManager.Inst.Project;
            if (string.IsNullOrEmpty(project.FilePath) || !project.Saved || !System.IO.File.Exists(project.FilePath) || !Path.IsPathRooted(project.FilePath)) {
                MessageBox.Show(
                    this,
                    ThemeManager.GetString("dialogs.export.savefirst"),
                    ThemeManager.GetString("errors.caption"),
                    MessageBox.MessageBoxButtons.Ok);
                return;
            }
            try {
                var fullPath = Path.GetFullPath(project.FilePath);
                var dir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrWhiteSpace(dir) && System.IO.Directory.Exists(dir)) {
                    // Cross-platform folder opening
                    if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo {
                            FileName = "explorer.exe",
                            Arguments = $"\"{dir}\"", // Quotes protect spaces and commas
                            UseShellExecute = true
                        });
                    } else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo {
                            FileName = "open",
                            Arguments = $"\"{dir}\"",
                            UseShellExecute = false
                        });
                    } else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo {
                            FileName = "xdg-open",
                            Arguments = $"\"{dir}\"",
                            UseShellExecute = false
                        });
                    }
                } else {
                    Log.Error($"Failed to get project location from {project.FilePath}.");
                }
            } catch (Exception e) {
                Log.Error(e, "Failed to open project location.");
                MessageBox.ShowError(this, new MessageCustomizableException("Failed to open project location.", "<translate:errors.failed.openlocation>: project location", e));
            }
        }

        async void OnMenuSave(object sender, RoutedEventArgs args) => await Save();
        public async Task Save() {
            if (!viewModel.ProjectSaved) {
                await SaveAs();
            } else {
                viewModel.SaveProject();
                string message = ThemeManager.GetString("progress.saved");
                message = string.Format(message, DateTime.Now);
                DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, message));
            }
        }

        async void OnMenuSaveAs(object sender, RoutedEventArgs args) => await SaveAs();
        async Task SaveAs() {
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.saveas", FilePicker.USTX);
            if (!string.IsNullOrEmpty(file)) {
                viewModel.SaveProject(file);
            }
        }

        void OnMenuSaveTemplate(object sender, RoutedEventArgs args) {
            var project = DocManager.Inst.Project;
            var dialog = new TypeInDialog();
            dialog.Title = ThemeManager.GetString("menu.file.savetemplate");
            dialog.SetText("default");
            dialog.onFinish = file => {
                if (string.IsNullOrEmpty(file)) {
                    return;
                }
                file = Path.GetFileNameWithoutExtension(file);
                file = $"{file}.ustx";
                file = Path.Combine(PathManager.Inst.TemplatesPath, file);
                Ustx.Save(file, project.CloneAsTemplate());
            };
            dialog.ShowDialog(this);
        }

        async void OnMenuImportTracks(object sender, RoutedEventArgs args) {
            var files = await FilePicker.OpenFilesAboutProject(
                this, "menu.file.importtracks",
                FilePicker.ProjectFiles,
                FilePicker.USTX,
                FilePicker.VSQX,
                FilePicker.UST,
                FilePicker.MIDI,
                FilePicker.UFDATA,
                FilePicker.MUSICXML,
                FilePicker.SVP);
            if (files == null || files.Length == 0) {
                return;
            }
            try {
                var loadedProjects = Formats.ReadProjects(files);
                if (loadedProjects == null || loadedProjects.Length == 0) {
                    return;
                }
                // Imports tempo for new projects, otherwise asks the user.
                bool importTempo = DocManager.Inst.Project.parts.Count == 0;
                if (!importTempo && loadedProjects[0].tempos.Count > 0) {
                    var tempoString = string.Join("\n",
                        loadedProjects[0].tempos
                            .Select(tempo => $"position: {tempo.position}, tempo: {tempo.bpm}")
                        );
                    // Ask the user
                    var result = await MessageBox.Show(
                        this,
                        ThemeManager.GetString("dialogs.importtracks.importtempo") + "\n" + tempoString,
                        ThemeManager.GetString("dialogs.importtracks.caption"),
                        MessageBox.MessageBoxButtons.YesNo);
                    importTempo = result == MessageBox.MessageBoxResult.Yes;
                }
                viewModel.ImportTracks(loadedProjects, importTempo);
            } catch (Exception e) {
                Log.Error(e, $"Failed to import files");
                _ = await MessageBox.ShowError(this, new MessageCustomizableException("Failed to import files", "<translate:errors.failed.importfiles>", e));
            }
            ValidateTracksVoiceColor();
        }

        async void OnMenuImportAudio(object sender, RoutedEventArgs args) {
            var files = await FilePicker.OpenFilesAboutProject(
                this, "menu.file.importaudio", FilePicker.AudioFiles);
            if (files == null || files.Length == 0) {
                return;
            }
            foreach (var file in files) {
                try {
                    viewModel.ImportAudio(file);
                } catch (Exception e) {
                    Log.Error(e, "Failed to import audio");
                    _ = await MessageBox.ShowError(this, new MessageCustomizableException("Failed to import audio", "<translate:errors.failed.importaudio>", e));
                }
            }
        }

        async void OnMenuExportMixdown(object sender, RoutedEventArgs args) {
            var project = DocManager.Inst.Project;
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.exportmixdown", FilePicker.WAV);
            if (!string.IsNullOrEmpty(file)) {
                await PlaybackManager.Inst.RenderMixdown(project, file);
            }
        }

        async void OnMenuExportMixdownRange(object sender, RoutedEventArgs args) {
            var project = DocManager.Inst.Project;
            int startTick = DocManager.Inst.rangeStartTick;
            int endTick = DocManager.Inst.rangeEndTick;
            if (endTick <= startTick) {
                return;
            }
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.exportmixdownrange", FilePicker.WAV);
            if (!string.IsNullOrEmpty(file)) {
                await PlaybackManager.Inst.RenderMixdown(project, file, startTick, endTick);
            }
        }

        async void OnMenuExportWavRangeTo(object sender, RoutedEventArgs args) {
            var project = DocManager.Inst.Project;
            int startTick = DocManager.Inst.rangeStartTick;
            int endTick = DocManager.Inst.rangeEndTick;
            if (endTick <= startTick) {
                return;
            }
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.exportwavrangeto", FilePicker.WAV);
            if (!string.IsNullOrEmpty(file)) {
                await PlaybackManager.Inst.RenderToFiles(project, file, startTick, endTick);
            }
        }

        async void OnMenuExportWav(object sender, RoutedEventArgs args) {
            var project = DocManager.Inst.Project;
            if (await WarnToSave(project)) {
                var name = Path.GetFileNameWithoutExtension(project.FilePath);
                var path = Path.GetDirectoryName(project.FilePath);
                path = Path.Combine(path!, "Export", $"{name}.wav");
                await PlaybackManager.Inst.RenderToFiles(project, path);
            }
        }

        async void OnMenuExportWavTo(object sender, RoutedEventArgs args) {
            var project = DocManager.Inst.Project;
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.exportwavto", FilePicker.WAV);
            if (!string.IsNullOrEmpty(file)) {
                await PlaybackManager.Inst.RenderToFiles(project, file);
            }
        }

        async void OnMenuExportDsTo(object sender, RoutedEventArgs e) {
            var project = DocManager.Inst.Project;
            bool allRendered = project.parts
                .OfType<UVoicePart>()
                .All(part => part.renderPhrases.Count > 0 &&
                    part.renderPhrases.All(phrase => {
                        var hashStr = $"{phrase.hash:x16}";
                        return Directory.EnumerateFiles(
                            PathManager.Inst.CachePath, $"*{hashStr}*.wav").Any();
                    }));
            if (!allRendered) {
                await MessageBox.Show(
                    this,
                    ThemeManager.GetString("dialogs.exportds.notrendered"),
                    ThemeManager.GetString("errors.caption"),
                    MessageBox.MessageBoxButtons.Ok);
                return;
            }
            var vm = new DsScriptExportViewModel();
            var dialog = new DsScriptExportDialog { DataContext = vm };
            await dialog.ShowDialog(this);
            if (!dialog.Confirmed) {
                return;
            }
            var options = vm.BuildOptions();
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.exportds", FilePicker.DS);
            if (!string.IsNullOrEmpty(file)) {
                for (var i = 0; i < project.parts.Count; i++) {
                    var part = project.parts[i];
                    if (part is UVoicePart voicePart) {
                        var savePath = PathManager.Inst.GetPartSavePath(file, voicePart.DisplayName, i)[..^4] + ".ds";
                        DiffSingerScript.SavePart(project, voicePart, savePath, options);
                        DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"{savePath}."));
                    }
                }
            }
        }

        async void OnMenuExportUst(object sender, RoutedEventArgs e) {
            var project = DocManager.Inst.Project;
            if (await WarnToSave(project)) {
                var name = Path.GetFileNameWithoutExtension(project.FilePath);
                var path = Path.GetDirectoryName(project.FilePath);
                path = Path.Combine(path!, "Export", $"{name}.ust");
                for (var i = 0; i < project.parts.Count; i++) {
                    var part = project.parts[i];
                    if (part is UVoicePart voicePart) {
                        var savePath = PathManager.Inst.GetPartSavePath(path, voicePart.DisplayName, i);
                        Ust.SavePart(project, voicePart, savePath);
                        DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"{savePath}."));
                    }
                }
            }
        }

        async void OnMenuExportUstTo(object sender, RoutedEventArgs e) {
            var project = DocManager.Inst.Project;
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.exportustto", FilePicker.UST);
            if (!string.IsNullOrEmpty(file)) {
                for (var i = 0; i < project.parts.Count; i++) {
                    var part = project.parts[i];
                    if (part is UVoicePart voicePart) {
                        var savePath = PathManager.Inst.GetPartSavePath(file, voicePart.DisplayName, i);
                        Ust.SavePart(project, voicePart, savePath);
                        DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"{savePath}."));
                    }
                }
            }
        }

        async void OnMenuExportMidi(object sender, RoutedEventArgs e) {
            var project = DocManager.Inst.Project;
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.exportmidi", FilePicker.MIDI);
            if (!string.IsNullOrEmpty(file)) {
                MidiWriter.Save(file, project);
            }
        }

        async void OnMenuExportSvp(object sender, RoutedEventArgs e) {
            var project = DocManager.Inst.Project;
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.exportsvp", FilePicker.SVP);
            if (!string.IsNullOrEmpty(file)) {
                if (string.IsNullOrEmpty(Path.GetExtension(file))) {
                    file += ".svp";
                }
                SVP.Save(file, project);
                DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"Saved {file}."));
            }
        }

        async void OnMenuExportSvpSv1(object sender, RoutedEventArgs e) {
            var project = DocManager.Inst.Project;
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.exportsvpsv1", FilePicker.SVP);
            if (!string.IsNullOrEmpty(file)) {
                if (string.IsNullOrEmpty(Path.GetExtension(file))) {
                    file += ".svp";
                }
                // SV1 dialect: version 113, without the SV2 only fields, so that
                // SynthV Studio 1.x can open the file directly.
                SVP.SaveSv1(file, project);
                DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"Saved {file}."));
            }
        }

        async void OnMenuExportVvproj(object sender, RoutedEventArgs e) {
            var project = DocManager.Inst.Project;
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.exportvvproj", FilePicker.VVPROJ);
            if (!string.IsNullOrEmpty(file)) {
                if (string.IsNullOrEmpty(Path.GetExtension(file))) {
                    file += ".vvproj";
                }
                // 导出为 VOICEVOX 工程：歌手统一写成俊达萌，音频轨会被丢弃。
                Vvproj.Save(file, project);
                DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"Saved {file}."));
            }
        }

        private async Task<bool> WarnToSave(UProject project) {
            if (string.IsNullOrEmpty(project.FilePath)) {
                await MessageBox.Show(
                    this,
                    ThemeManager.GetString("dialogs.export.savefirst"),
                    ThemeManager.GetString("dialogs.export.caption"),
                    MessageBox.MessageBoxButtons.Ok);
                return false;
            }
            return true;
        }

        void OnMenuUndo(object sender, RoutedEventArgs args) => viewModel.Undo();
        void OnMenuRedo(object sender, RoutedEventArgs args) => viewModel.Redo();

        void OnMenuExpressionss(object sender, RoutedEventArgs args) {
            ExpressionsDialog.Open(this);
        }

        async void OnMenuSingers(object sender, RoutedEventArgs args) {
            await OpenSingersWindowAsync();
        }

        /// <summary>
        /// Check if a track has a singer and if it exists.
        /// If the user haven't selected a singer for the track, or the singer specified in ustx project doesn't exist, return null.
        /// Otherwise, return the singer.
        /// </summary>
        public USinger? TrackSingerIfFound(UTrack track) {
            if (track.Singer?.Found ?? false) {
                return track.Singer;
            }
            return null;
        }

        public async Task OpenSingersWindowAsync() {
            var lifetime = Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
            if (lifetime == null) {
                return;
            }

            LoadingWindow.BeginLoadingImmediate(this);
            var dialog = await Task.Run(() => lifetime.Windows.FirstOrDefault(w => w is SingersDialog));
            try {
                if (dialog == null) {
                    USinger? singer = null;
                    var selectedPart = viewModel.TracksViewModel.SelectedParts.FirstOrDefault();
                    if (selectedPart != null && selectedPart.trackNo >= 0 && selectedPart.trackNo < viewModel.TracksViewModel.Tracks.Count) {
                        singer = TrackSingerIfFound(viewModel.TracksViewModel.Tracks[selectedPart.trackNo]);
                    }
                    if (singer == null && viewModel.TracksViewModel.Tracks.Count > 0) {
                        singer = TrackSingerIfFound(viewModel.TracksViewModel.Tracks.First());
                    }
                    SingersViewModel vm = await Task.Run<SingersViewModel>(() => {
                        var vm = new SingersViewModel();

                        if (singer != null) {
                            vm.Singer = singer;
                        }

                        return vm;
                    });

                    dialog = new SingersDialog() { DataContext = vm };
                }
                if (dialog.Position.Y < 0) {
                    dialog.Position = dialog.Position.WithY(0);
                }
            } catch (Exception e) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
            } finally {
                LoadingWindow.EndLoading();
            }
            if (dialog != null) {
                ShowToolWindow(dialog);
            }
        }

        private static void ShowToolWindow(Window window) {
            if (window.WindowState == WindowState.Minimized) {
                window.WindowState = WindowState.Normal;
            }
            window.Show();
            window.Activate();
        }

        async void OnMenuInstallSinger(object sender, RoutedEventArgs args) {
            var file = await FilePicker.OpenFileAboutSinger(
                this, "menu.tools.singer.install", FilePicker.ArchiveFiles);
            if (file == null) {
                return;
            }
            try {
                if (file.EndsWith(Core.Vogen.VogenSingerInstaller.FileExt)) {
                    Core.Vogen.VogenSingerInstaller.Install(file);
                    return;
                }
                if (file.EndsWith(PackageManager.OudepExt)) {
                    await PackageManager.Inst.InstallFromFileAsync(file);
                    return;
                }

                var setup = new SingerSetupDialog() {
                    DataContext = new SingerSetupViewModel() {
                        ArchiveFilePath = file,
                    },
                };
                _ = setup.ShowDialog(this);
                if (setup.Position.Y < 0) {
                    setup.Position = setup.Position.WithY(0);
                }
            } catch (Exception e) {
                Log.Error(e, $"Failed to install singer {file}");
                _ = await MessageBox.ShowError(this, new MessageCustomizableException($"Failed to install singer {file}", $"<translate:errors.failed.installsinger>: {file}", e));
            }
        }

        void OnMenuPackageManager(object sender, RoutedEventArgs args) {
            try {
                var desktop = Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
                if (desktop == null) {
                    return;
                }
                var dialog = desktop.Windows.FirstOrDefault(w => w is PackageManagerDialog) as PackageManagerDialog;
                if (dialog == null) {
                    dialog = new PackageManagerDialog() { DataContext = new PackageManagerViewModel() };
                }
                if (dialog.Position.Y < 0) dialog.Position = dialog.Position.WithY(0);
                if (dialog.WindowState == WindowState.Minimized) {
                    dialog.WindowState = WindowState.Normal;
                }
                dialog.Show();
                dialog.Activate();
            } catch (Exception e) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
            }
        }

        async void OnMenuInstallWavtoolResampler(object sender, RoutedEventArgs args) {
            var filter = OS.IsWindows()
                ? new[] { FilePicker.EXE }
                : new[] { FilePicker.EXE, FilePicker.UnixExecutable };

            var file = await FilePicker.OpenFile(
                this, "menu.tools.wavtoolresampler.install", filter);
            if (file == null) {
                return;
            }

            if (file.EndsWith(".exe")) {
                var setup = new ExeSetupDialog() {
                    DataContext = new ExeSetupViewModel(file)
                };
                _ = setup.ShowDialog(this);
                if (setup.Position.Y < 0) {
                    setup.Position = setup.Position.WithY(0);
                }
            }
        }

        void OnMenuPreferences(object sender, RoutedEventArgs args) {
            PreferencesViewModel dataContext;
            try {
                dataContext = new PreferencesViewModel();
            } catch (Exception e) {
                Log.Error(e, "Failed to load prefs. Initialize it.");
                MessageBox.ShowError(this, new MessageCustomizableException("Failed to load prefs. Initialize it.", "<translate:errors.failed.loadprefs>", e));
                Preferences.Reset();
                dataContext = new PreferencesViewModel();
            }
            var dialog = new PreferencesDialog() {
                DataContext = dataContext
            };
            dialog.ShowDialog(this);
            if (dialog.Position.Y < 0) {
                dialog.Position = dialog.Position.WithY(0);
            }
        }

        void OnMenuFullScreen(object sender, RoutedEventArgs args) {
            this.WindowState = this.WindowState == WindowState.FullScreen
                ? WindowState.Normal
                : WindowState.FullScreen;
        }

        void OnMenuDawIntegration(object sender, RoutedEventArgs args) {
            var dialog = new DawIntegrationDialog() {
                DataContext = new DawIntegrationViewModel(),
            };
            dialog.ShowDialog(this);
            if (dialog.Position.Y < 0) {
                dialog.Position = dialog.Position.WithY(0);
            }
        }

        void OnMenuClearCache(object sender, RoutedEventArgs args) {
            Task.Run(() => {
                DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, ThemeManager.GetString("progress.clearingcache")));
                PathManager.Inst.ClearCache();
                DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, ThemeManager.GetString("progress.cachecleared")));
            });
            partsCanvas.SetAllRenderPhrases(false);
        }

        void OnMenuDeveloperWindow(object sender, RoutedEventArgs args) {
            var desktop = Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
            if (desktop == null) {
                return;
            }
            var window = desktop.Windows.FirstOrDefault(w => w is DeveloperWindow);
            if (window == null) {
                window = new DeveloperWindow();
            }
            ShowToolWindow(window);
        }

        void OnMenuPhoneticAssistant(object sender, RoutedEventArgs args) {
            var desktop = Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
            if (desktop == null) {
                return;
            }
            var window = desktop.Windows.FirstOrDefault(w => w is PhoneticAssistant);
            if (window == null) {
                window = new PhoneticAssistant();
            }
            ShowToolWindow(window);
        }

        void OnMenuCheckUpdate(object sender, RoutedEventArgs args) {
            var dialog = new UpdaterDialog();
            dialog.ViewModel.CloseApplication =
                () => (Application.Current?.ApplicationLifetime as IControlledApplicationLifetime)?.Shutdown();
            dialog.ShowDialog(this);
        }

        void OnMenuLogsLocation(object sender, RoutedEventArgs args) {
            try {
                OS.OpenFolder(PathManager.Inst.LogsPath);
            } catch (Exception e) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
            }
        }

        void OnMenuReportIssue(object sender, RoutedEventArgs args) {
            try {
                OS.OpenWeb("https://github.com/stakira/OpenUtau/issues");
            } catch (Exception e) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
            }
        }

        void OnMenuWiki(object sender, RoutedEventArgs args) {
            try {
                OS.OpenWeb("https://github.com/stakira/OpenUtau/wiki/Getting-Started");
            } catch (Exception e) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
            }
        }

        void OnMenuLayoutReset(object sender, RoutedEventArgs args) {
            WindowState = WindowState.Normal;
            Position = new PixelPoint(0, 0);
            Width = 1024;
            Height = 576;
            if (pianoRollWindow != null) {
                pianoRollWindow.WindowState = WindowState.Normal;
                pianoRollWindow.Position = new PixelPoint(100, 100);
                pianoRollWindow.Width = 1024;
                pianoRollWindow.Height = 576;
            }
        }

        void OnMenuLayoutVSplit11(object sender, RoutedEventArgs args) => LayoutSplit(null, 1.0 / 2);
        void OnMenuLayoutVSplit12(object sender, RoutedEventArgs args) => LayoutSplit(null, 1.0 / 3);
        void OnMenuLayoutVSplit13(object sender, RoutedEventArgs args) => LayoutSplit(null, 1.0 / 4);
        void OnMenuLayoutHSplit11(object sender, RoutedEventArgs args) => LayoutSplit(1.0 / 2, null);
        void OnMenuLayoutHSplit12(object sender, RoutedEventArgs args) => LayoutSplit(1.0 / 3, null);
        void OnMenuLayoutHSplit13(object sender, RoutedEventArgs args) => LayoutSplit(1.0 / 4, null);

        private void LayoutSplit(double? x, double? y) {
            var mainScreen = Screens.Primary ?? Screens.All[0];
            if (mainScreen == null) {
                return;
            }
            double screenWidth = mainScreen.WorkingArea.Size.Width / mainScreen.Scaling;
            double screenHeight = mainScreen.WorkingArea.Size.Height / mainScreen.Scaling;
            double borderThickness = 0;
            double titleBarHeight = 20;
            if (FrameSize != null) {
                if (OS.IsWindows()) {
                    borderThickness = (FrameSize.Value.Width - ClientSize.Width) / 2;
                }
                titleBarHeight = FrameSize.Value.Height - ClientSize.Height - borderThickness;
            }
            int startX = mainScreen.WorkingArea.Position.X - (int)(borderThickness * mainScreen.Scaling);
            int startY = mainScreen.WorkingArea.Position.Y;

            WindowState = WindowState.Normal;
            // Position in physical pixels
            Position = new PixelPoint(startX, startY);
            // Size in logical pixels (DIPs)
            Width = x != null ? screenWidth * x.Value : screenWidth;
            Height = (y != null ? screenHeight * y.Value : screenHeight) - titleBarHeight;
            if (pianoRollWindow != null) {
                pianoRollWindow.WindowState = WindowState.Normal;
                double offsetX = x != null ? this.Width : 0;
                double offsetY = y != null ? (this.Height + titleBarHeight) : 0;
                int physX = startX + (int)(offsetX * mainScreen.Scaling);
                int physY = startY + (int)(offsetY * mainScreen.Scaling);
                pianoRollWindow.Position = new PixelPoint(physX, physY);
                pianoRollWindow.Width = x != null ? screenWidth - Width : screenWidth;
                pianoRollWindow.Height = (y != null ? screenHeight - offsetY : screenHeight) - titleBarHeight;
            }
        }

        void OnKeyDown(object sender, KeyEventArgs args) {
            if (PianoRollContainer.IsKeyboardFocusWithin) {
                args.Handled = false;
                return;
            }

            GlobalHotkey(args);
            if (viewModel.Page == 1) {
                EditorHotkey(args);
            }
        }

        private void GlobalHotkey(KeyEventArgs args) {
            if (args.KeyModifiers == KeyModifiers.None) {
                args.Handled = true;
                switch (args.Key) {
                    case Key.F11:
                        OnMenuFullScreen(this, new RoutedEventArgs());
                        break;
                    default:
                        args.Handled = false;
                        break;
                }
            } else if (args.KeyModifiers == KeyModifiers.Alt) {
                args.Handled = true;
                switch (args.Key) {
                    case Key.F4:
                        (Application.Current?.ApplicationLifetime as IControlledApplicationLifetime)?.Shutdown();
                        break;
                    default:
                        args.Handled = false;
                        break;
                }
            } else if (args.KeyModifiers == cmdKey) {
                args.Handled = true;
                switch (args.Key) {
                    case Key.N: NewProject(); break;
                    case Key.O: Open(); break;
                    default:
                        args.Handled = false;
                        break;
                }
            }
        }

        private void EditorHotkey(KeyEventArgs args) {
            if (args.KeyModifiers == KeyModifiers.None) {
                args.Handled = true;
                switch (args.Key) {
                    case Key.Delete: viewModel.TracksViewModel.DeleteSelectedParts(); break;
                    case Key.Space: PlayOrPause(); break;
                    case Key.Home: viewModel.PlaybackViewModel.MovePlayPos(0); break;
                    case Key.End:
                        if (viewModel.TracksViewModel.Parts.Count > 0) {
                            int endTick = viewModel.TracksViewModel.Parts.Max(part => part.End);
                            viewModel.PlaybackViewModel.MovePlayPos(endTick);
                        }
                        break;
                    default:
                        args.Handled = false;
                        break;
                }
            } else if (args.KeyModifiers == cmdKey) {
                args.Handled = true;
                switch (args.Key) {
                    case Key.A: viewModel.TracksViewModel.SelectAllParts(); break;
                    case Key.N: NewProject(); break;
                    case Key.O: Open(); break;
                    case Key.S: _ = Save(); break;
                    case Key.Z: viewModel.Undo(); break;
                    case Key.Y: viewModel.Redo(); break;
                    case Key.C: viewModel.TracksViewModel.CopyParts(); break;
                    case Key.X: viewModel.TracksViewModel.CutParts(); break;
                    case Key.V: viewModel.TracksViewModel.PasteParts(); break;
                    default:
                        args.Handled = false;
                        break;
                }
            } else if (args.KeyModifiers == KeyModifiers.Shift) {
                args.Handled = true;
                switch (args.Key) {
                    // solo
                    case Key.S: {
                        var tracks = DocManager.Inst.Project.tracks;
                        var trackNos = viewModel.TracksViewModel.SelectedParts
                            .Select(p => p.trackNo)
                            .Where(n => n >= 0 && n < tracks.Count)
                            .Distinct()
                            .ToList();
                        if (trackNos.Count > 0) {
                            if (trackNos.All(n => tracks[n].Solo)) {
                                foreach (int trackNo in trackNos) {
                                    MessageBus.Current.SendMessage(new TracksSoloEvent(trackNo, false, false));
                                }
                            } else {
                                for (int i = 0; i < trackNos.Count; i++) {
                                    MessageBus.Current.SendMessage(new TracksSoloEvent(trackNos[i], true, i > 0));
                                }
                            }
                        }
                        break;
                    }
                    // mute
                    case Key.M: {
                        var tracks = DocManager.Inst.Project.tracks;
                        var trackNos = viewModel.TracksViewModel.SelectedParts
                            .Select(p => p.trackNo)
                            .Where(n => n >= 0 && n < tracks.Count)
                            .Distinct()
                            .ToList();
                        if (trackNos.Count > 0) {
                            bool allMuted = trackNos.All(n => tracks[n].Mute);
                            foreach (int trackNo in trackNos) {
                                if (allMuted || !tracks[trackNo].Mute) {
                                    MessageBus.Current.SendMessage(new TracksMuteEvent(trackNo, false));
                                }
                            }
                        }
                        break;
                    }
                    default:
                        args.Handled = false;
                        break;
                }
            } else if (args.KeyModifiers == (cmdKey | KeyModifiers.Shift)) {
                args.Handled = true;
                switch (args.Key) {
                    case Key.Z: viewModel.Redo(); break;
                    case Key.S: _ = SaveAs(); break;
                    default:
                        args.Handled = false;
                        break;
                }
            }
        }

        void OnCarouselPageKeyDown(object? sender, KeyEventArgs e) {
            // Avalonia's Carousel navigates pages on arrow/Home/End keys, and it
            // receives them bubbling up from any descendant (e.g. pressing Alt+Left
            // in the lyric box switched the window back to the welcome page).
            // Pages are only switched programmatically via the Page property, so
            // swallow navigation keys the page content did not handle itself.
            switch (e.Key) {
                case Key.Left:
                case Key.Right:
                case Key.Up:
                case Key.Down:
                case Key.Home:
                case Key.End:
                    e.Handled = true;
                    break;
            }
        }

        void OnPointerPressed(object? sender, PointerPressedEventArgs args) {
            if (!PianoRollContainer.IsPointerOver && !args.Handled && args.ClickCount == 1) {
                this.Focus();
            }
        }

        async void OnDrop(object? sender, DragEventArgs args) {
            string[] ProjectExts = { ".ustx", ".ust", ".vsqx", ".ufdata", ".musicxml", ".mid", ".midi", ".svp" };
            string[] ArchiveExts = { ".zip", ".rar", ".uar" };
            string[] AudioExts = { ".mp3", ".wav", ".ogg", ".flac", ".m4a" };
            string[] SupportedExts = ProjectExts
                .Concat(ArchiveExts)
                .Concat(AudioExts)
                .Append(".dll")
                .Append(".exe")
                .Append(Core.Vogen.VogenSingerInstaller.FileExt)
                .Append(PackageManager.OudepExt)
                .ToArray();
            var files = args.DataTransfer.TryGetFiles()?
                .Where(i => i != null)
                .Select(i => i.Path.LocalPath)
                .ToArray() ?? new string[] { };
            
            if (files.Length == 0) {
                return;
            }
            var supportedFiles = files.Where(file => SupportedExts.Contains(Path.GetExtension(file).ToLower())).ToArray();
            if (supportedFiles.Length == 0) {
                _ = await MessageBox.Show(
                    this,
                    ThemeManager.GetString("dialogs.unsupportedfile.message") + Path.GetExtension(files[0]),
                    ThemeManager.GetString("dialogs.unsupportedfile.caption"),
                    MessageBox.MessageBoxButtons.Ok);
                return;
            }
            string FirstExt = Path.GetExtension(supportedFiles[0]).ToLower();
            //If multiple project/audio files are dropped, open/import them all.
            if (ProjectExts.Contains(FirstExt) || AudioExts.Contains(FirstExt)) {
                var projectFiles = supportedFiles.Where(file => ProjectExts.Contains(Path.GetExtension(file).ToLower())).ToArray();
                if (projectFiles.Length > 0) {
                    bool asNewProject = true;

                    if (viewModel.Page == 1) {
                        var openAs = new ImportProjectDialog(projectFiles);
                        var result = await openAs.ShowDialog<ImportProjectDialog.Result>(this);
                        if (result == ImportProjectDialog.Result.Cancelled) {
                            return;
                        }
                        asNewProject = result == ImportProjectDialog.Result.AsNewProject;
                        if (asNewProject && await AskIfSaveAndContinue() == false) {
                            return;
                        }
                    }

                    if (asNewProject) {
                        try {
                            viewModel.OpenProject(projectFiles);
                        } catch (Exception e) {
                            Log.Error(e, $"Failed to open files {string.Join("\n", projectFiles)}");
                            _ = await MessageBox.ShowError(this, 
                                        new MessageCustomizableException($"Failed to open files {string.Join("\n", projectFiles)}",
                                        $"<translate:errors.failed.openfile>:\n{string.Join("\n", projectFiles)}", e));
                        }
                    } else {
                        try {
                            var loadedProjects = Formats.ReadProjects(projectFiles);
                            // Imports tempo for new projects, otherwise asks the user.
                            bool importTempo = DocManager.Inst.Project.parts.Count == 0;
                            if (!importTempo && loadedProjects[0].tempos.Count > 0) {
                                var tempoString = string.Join("\n",
                                    loadedProjects[0].tempos
                                        .Select(tempo => $"position: {tempo.position}, tempo: {tempo.bpm}")
                                    );
                                // Ask the user
                                var result = await MessageBox.Show(
                                    this,
                                    ThemeManager.GetString("dialogs.importtracks.importtempo") + "\n" + tempoString,
                                    ThemeManager.GetString("dialogs.importtracks.caption"),
                                    MessageBox.MessageBoxButtons.YesNo);
                                importTempo = result == MessageBox.MessageBoxResult.Yes;
                            }
                            viewModel.ImportTracks(loadedProjects, importTempo);
                        } catch (Exception e) {
                            Log.Error(e, "Failed to import project");
                            _ = await MessageBox.ShowError(this, new MessageCustomizableException("Failed to import files", "<translate:errors.failed.importfiles>", e));
                        }
                    }
                }
                var audioFiles = supportedFiles.Where(file => AudioExts.Contains(Path.GetExtension(file).ToLower())).ToArray();
                foreach (var audioFile in audioFiles) {
                    try {
                        viewModel.ImportAudio(audioFile);
                    } catch (Exception e) {
                        Log.Error(e, "Failed to import audio");
                        _ = await MessageBox.ShowError(this, new MessageCustomizableException("Failed to import audio", "<translate:errors.failed.importaudio>", e));
                    }
                }
                viewModel.Page = 1;
                return;
            }
            // Otherwise, only one installer file is handled at a time.
            string file = supportedFiles[0];
            var ext = Path.GetExtension(file).ToLower();
            if (ext == ".zip" || ext == ".rar" || ext == ".uar") {
                try {
                    var setup = new SingerSetupDialog() {
                        DataContext = new SingerSetupViewModel() {
                            ArchiveFilePath = file,
                        },
                    };
                    _ = setup.ShowDialog(this);
                    if (setup.Position.Y < 0) {
                        setup.Position = setup.Position.WithY(0);
                    }
                } catch (Exception e) {
                    Log.Error(e, $"Failed to install singer {file}");
                    _ = await MessageBox.ShowError(this, new MessageCustomizableException($"Failed to install singer {file}", $"<translate:errors.failed.installsinger>: {file}", e));
                }
            } else if (ext == Core.Vogen.VogenSingerInstaller.FileExt) {
                Core.Vogen.VogenSingerInstaller.Install(file);
            } else if (ext == ".dll") {
                var result = await MessageBox.Show(
                    this,
                    ThemeManager.GetString("dialogs.installdll.message") + file,
                    ThemeManager.GetString("dialogs.installdll.caption"),
                    MessageBox.MessageBoxButtons.OkCancel);
                if (result == MessageBox.MessageBoxResult.Ok) {
                    Core.Api.PhonemizerInstaller.Install(file);
                }
            } else if (ext == ".exe") {
                var setup = new ExeSetupDialog() {
                    DataContext = new ExeSetupViewModel(file)
                };
                _ = setup.ShowDialog(this);
                if (setup.Position.Y < 0) {
                    setup.Position = setup.Position.WithY(0);
                }
            } else if (ext == PackageManager.OudepExt) {
                var result = await MessageBox.Show(
                    this,
                    ThemeManager.GetString("dialogs.installdependency.message") + file,
                    ThemeManager.GetString("dialogs.installdependency.caption"),
                    MessageBox.MessageBoxButtons.OkCancel);
                if (result == MessageBox.MessageBoxResult.Ok) {
                    try {
                        await PackageManager.Inst.InstallFromFileAsync(file);
                    } catch (Exception e) {
                        Log.Error(e, $"Failed to install dependency {file}");
                        _ = await MessageBox.ShowError(this, new MessageCustomizableException(
                            $"Failed to install dependency {file}",
                            $"<translate:errors.failed.installdependency>: {file}", e));
                    }
                }
            }
        }

        void OnPlayOrPause(object sender, RoutedEventArgs args) {
            PlayOrPause();
        }

        void PlayOrPause() {
            viewModel.PlaybackViewModel.PlayOrPause();
        }

        public void HScrollPointerWheelChanged(object sender, PointerWheelEventArgs args) {
            hScroll.By(-HScrollBar.SmallChange * args.Delta.Y, SmoothViewport.IsWheelStep(args.Delta.Y));
        }

        public void VScrollPointerWheelChanged(object sender, PointerWheelEventArgs args) {
            vScroll.By(-VScrollBar.SmallChange * args.Delta.Y, SmoothViewport.IsWheelStep(args.Delta.Y));
        }

        public void TimelinePointerWheelChanged(object sender, PointerWheelEventArgs args) {
            var control = (Control)sender;
            var position = args.GetCurrentPoint((Visual)sender).Position;
            var size = control.Bounds.Size;
            position = position.WithX(position.X / size.Width).WithY(position.Y / size.Height);
            xZoom.By(position, 0.1 * args.Delta.Y, SmoothViewport.IsWheelStep(args.Delta.Y));
        }

        public void ViewScalerPointerWheelChanged(object sender, PointerWheelEventArgs args) {
            trackHeight.By(Math.Sign(args.Delta.Y) * ViewConstants.TrackHeightDelta, SmoothViewport.IsWheelStep(args.Delta.Y));
        }

        public void TimelinePointerPressed(object sender, PointerPressedEventArgs args) {
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            if (point.Properties.IsLeftButtonPressed) {
                args.Pointer.Capture(control);
                viewModel.TracksViewModel.PointToLineTick(point.Position, out int left, out int right);
                viewModel.PlaybackViewModel.MovePlayPos(left);
            } else if (point.Properties.IsRightButtonPressed) {
                isSelectingRange = true;
                rangeSelectDragged = false;
                rangeSelectStartPoint = point.Position;
                viewModel.RefreshTimelineContextMenu(viewModel.TracksViewModel.PointToTick(point.Position));
            }
        }

        public void TimelinePointerMoved(object sender, PointerEventArgs args) {
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            if (point.Properties.IsLeftButtonPressed) {
                viewModel.TracksViewModel.PointToLineTick(point.Position, out int left, out int right);
                viewModel.PlaybackViewModel.MovePlayPos(left);
            } else if (point.Properties.IsRightButtonPressed && isSelectingRange) {
                double dx = Math.Abs(point.Position.X - rangeSelectStartPoint.X);
                if (dx >= RangeSelectThreshold) {
                    rangeSelectDragged = true;
                    UpdateRangeSelection(point.Position);
                }
            }
            Cursor = null;
        }

        public void TimelinePointerReleased(object sender, PointerReleasedEventArgs args) {
            if (isSelectingRange && args.InitialPressMouseButton == MouseButton.Right) {
                isSelectingRange = false;
                var control = (Control)sender;
                var point = args.GetCurrentPoint(control);
                double dx = Math.Abs(point.Position.X - rangeSelectStartPoint.X);
                if (dx >= RangeSelectThreshold) {
                    rangeSelectDragged = true;
                    UpdateRangeSelection(point.Position);
                }
            }
            args.Pointer.Capture(null);
        }

        public void TimelineContextMenuOpening(object sender, CancelEventArgs args) {
            if (rangeSelectDragged) {
                rangeSelectDragged = false;
                args.Cancel = true;
            }
        }

        public void TimelineDoubleTapped(object sender, TappedEventArgs args) {
            DocManager.Inst.ExecuteCmd(new SetRangeSelectionNotification(0, 0));
        }

        private void UpdateRangeSelection(Point currentPoint) {
            var tracksVm = viewModel.TracksViewModel;
            tracksVm.PointToLineTick(rangeSelectStartPoint, out int startLeft, out int startRight);
            tracksVm.PointToLineTick(currentPoint, out int endLeft, out int endRight);
            int left = Math.Min(startLeft, endLeft);
            int right = Math.Max(startRight, endRight);
            DocManager.Inst.ExecuteCmd(new SetRangeSelectionNotification(left, right));
        }

        public void PartsCanvasPointerPressed(object sender, PointerPressedEventArgs args) {
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            var sourceControl = args.Source as Control;
            var hitPartControl = sourceControl?.FindAncestorOfType<PartControl>(includeSelf: true);

            if (partEditState != null) {
                return;
            }
            if (point.Properties.IsLeftButtonPressed) {
                if (args.KeyModifiers == cmdKey) {
                    partEditState = new PartSelectionEditState(control, viewModel, SelectionBox);
                    Cursor = ViewConstants.cursorCross;
                } else if (pianoRoll != null && control is PartsCanvas partsCanvas
                    && partsCanvas.HitPianoRollViewportHandle(point.Position)) {
                    // The piano roll's view can span parts and the space between them.
                    partEditState = new PianoRollViewportDragState(control, viewModel, pianoRoll.ViewModel.NotesViewModel);
                    Cursor = HandCursors.Grabbing;
                } else if (hitPartControl == null) {
                    // Clicked empty canvas — equivalent to old `hitControl == control`
                    viewModel.TracksViewModel.DeselectParts();
                    var part = viewModel.TracksViewModel.MaybeAddPart(point.Position);
                    if (part != null) {
                        partEditState = new PartMoveEditState(control, viewModel, part);
                        Cursor = ViewConstants.cursorSizeAll;
                    }
                } else {
                    // Clicked on a part
                    bool fadein = false;
                    bool fadeout = false;
                    if (hitPartControl.part is UWavePart && point.Position.Y < hitPartControl.Bounds.Top + 6) {
                        var fadePos = hitPartControl.Bounds.Left + hitPartControl.FadeIn;
                        fadein = fadePos < point.Position.X && point.Position.X < fadePos + 6;
                        fadePos = hitPartControl.Bounds.Left + hitPartControl.FadeOut;
                        fadeout = fadePos - 6 < point.Position.X && point.Position.X < fadePos;
                    }
                    bool skip = point.Position.X < hitPartControl.Bounds.Left + ViewConstants.ResizeMargin;
                    bool trim = point.Position.X > hitPartControl.Bounds.Right - ViewConstants.ResizeMargin;
                    if (fadein) {
                        partEditState = new PartFadeInState(control, viewModel, (UWavePart)hitPartControl.part);
                        Cursor = ViewConstants.cursorSizeWE;
                    } else if (fadeout) {
                        partEditState = new PartFadeOutState(control, viewModel, (UWavePart)hitPartControl.part);
                        Cursor = ViewConstants.cursorSizeWE;
                    } else if (skip) {
                        partEditState = new PartResizeEditState(control, viewModel, hitPartControl.part, true);
                        Cursor = ViewConstants.cursorSizeWE;
                    } else if (trim) {
                        partEditState = new PartResizeEditState(control, viewModel, hitPartControl.part);
                        Cursor = ViewConstants.cursorSizeWE;
                    } else {
                        partEditState = new PartMoveEditState(control, viewModel, hitPartControl.part);
                        Cursor = ViewConstants.cursorSizeAll;
                    }
                }
            } else if (point.Properties.IsRightButtonPressed) {
                if (hitPartControl != null) {
                    if (!viewModel.TracksViewModel.SelectedParts.Contains(hitPartControl.part)) {
                        viewModel.TracksViewModel.DeselectParts();
                        viewModel.TracksViewModel.SelectPart(hitPartControl.part);
                    }
                    if (PartsContextMenu != null && viewModel.TracksViewModel.SelectedParts.Count > 0) {
                        var menuArgs = new PartsContextMenuArgs {
                            Part = hitPartControl.part,
                            PartDeleteCommand = viewModel.PartDeleteCommand,
                            PartGotoFileCommand = PartGotoFileCommand,
                            PartReplaceAudioCommand = PartReplaceAudioCommand,
                            PartRenameCommand = PartRenameCommand,
                            PartTranscribeCommand = PartTranscribeCommand,
                            PartMergeCommand = PartMergeCommand,
                            PartSplitCommand = PartSplitCommand
                        };
                        if (hitPartControl.part is UVoicePart voicePart) {
                            menuArgs.PartApplyPitchMenuItems = DocManager.Inst.Project.parts
                                .OfType<UWavePart>()
                                .OrderBy(p => p.trackNo)
                                .ThenBy(p => p.position)
                                .Select(p => new MenuItemViewModel {
                                    Header = $"{DocManager.Inst.Project.tracks[p.trackNo].TrackName} - {p.DisplayName}",
                                    Command = ReactiveCommand.CreateFromTask(async () => await ApplyPitchFrom(voicePart, p))
                                })
                                .DefaultIfEmpty(new MenuItemViewModel {
                                    Header = ThemeManager.GetString("context.part.nopitchsource"),
                                    IsEnabled = false
                                })
                                .ToList();
                        }
                        PartsContextMenu.DataContext = menuArgs;
                        shouldOpenPartsContextMenu = true;
                    }
                } else {
                    viewModel.TracksViewModel.DeselectParts();
                }
            } else if (point.Properties.IsMiddleButtonPressed) {
                partEditState = new PartPanningState(control, viewModel);
                Cursor = ViewConstants.cursorHand;
            }
            if (partEditState != null) {
                partEditState.Begin(point.Pointer, point.Position);
                partEditState.Update(point.Pointer, point.Position);
            }
        }

        public void PartsCanvasPointerMoved(object sender, PointerEventArgs args) {
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            if (partEditState != null) {
                partEditState.Update(point.Pointer, point.Position);
                return;
            }
            var sourceControl = args.Source as Control;
            var hitPartControl = sourceControl?.FindAncestorOfType<PartControl>(includeSelf: true);
            var partsCanvas = control as PartsCanvas;
            partsCanvas?.HoverPianoRollViewport(point.Position);
            if (pianoRoll != null && partsCanvas != null && partsCanvas.HitPianoRollViewportHandle(point.Position)) {
                Cursor = HandCursors.Grab;
            } else if (hitPartControl != null) {
                bool fadein = false;
                bool fadeout = false;
                if (hitPartControl.part is UWavePart && point.Position.Y < hitPartControl.Bounds.Top + 6) {
                    var fadePos = hitPartControl.Bounds.Left + hitPartControl.FadeIn;
                    fadein = fadePos < point.Position.X && point.Position.X < fadePos + 6;
                    fadePos = hitPartControl.Bounds.Left + hitPartControl.FadeOut;
                    fadeout = fadePos - 6 < point.Position.X && point.Position.X < fadePos;
                }
                bool skip = point.Position.X < hitPartControl.Bounds.Left + ViewConstants.ResizeMargin;
                bool trim = point.Position.X > hitPartControl.Bounds.Right - ViewConstants.ResizeMargin;
                if (fadein || fadeout) {
                    Cursor = ViewConstants.cursorHand;
                } else if (skip || trim) {
                    Cursor = ViewConstants.cursorSizeWE;
                } else {
                    Cursor = null;
                }
            } else {
                Cursor = null;
            }
        }

        public void PartsCanvasPointerExited(object sender, PointerEventArgs args) {
            // The hover cursor is set on the window; reset it when leaving the canvas from a part edge,
            // otherwise it stays visible wherever nothing overrides it (e.g. around open popups).
            if (partEditState == null) {
                Cursor = null;
            }
            (sender as PartsCanvas)?.HoverPianoRollViewport(null);
        }

        public void PartsCanvasPointerReleased(object sender, PointerReleasedEventArgs args) {
            if (partEditState?.MouseButton != args.InitialPressMouseButton) {
                return;
            }
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            partEditState.End(point.Pointer, point.Position);
            partEditState = null;
            Cursor = null;
        }

        public async void PartsCanvasDoubleTapped(object sender, TappedEventArgs args) {
            if (sender is not Canvas canvas) {
                return;
            }
            
            var point = args.GetPosition(canvas);
            var visuals = canvas.GetVisualsAt(point);
            var hitPartControl = visuals
                .Select(v => v.FindAncestorOfType<PartControl>(includeSelf: true))
                .FirstOrDefault(pc => pc != null);    
            if (hitPartControl?.part is UVoicePart) {
                if (pianoRoll == null) {
                    LoadingWindow.BeginLoading(this);

                    var model = await Task.Run<PianoRollViewModel>(() => new PianoRollViewModel());

                    // Let's attach when needed to avoid startup slowdowns
                    pianoRoll = new PianoRoll(model) {
                        MainWindow = this
                    };

                    if (Preferences.Default.DetachPianoRoll) {
                        viewModel.ShowPianoRoll = false;
                        pianoRollWindow = new(pianoRoll);
                    } else {
                        PianoRollContainer.Content = pianoRoll;
                    }

                    await Task.Run(() =>
                        pianoRoll.InitializePianoRollWindowAsync()
                    );
                    LoadingWindow.EndLoading();

                    pianoRoll.ViewModel.PlaybackViewModel = viewModel.PlaybackViewModel;
                }
                if (pianoRollWindow != null) {
                    pianoRollWindow.Show();
                    pianoRollWindow.Activate();
                } else {
                    viewModel.ShowPianoRoll = true;
                    pianoRoll.Focus();
                }
                int tick = viewModel.TracksViewModel.PointToTick(args.GetPosition(canvas));
                DocManager.Inst.ExecuteCmd(new LoadPartNotification(hitPartControl.part, DocManager.Inst.Project, tick));
                pianoRoll.AttachExpressions();
            }
        }

        public void SetPianoRollAttachment() {
            if (pianoRoll == null) {
                return;
            }
            if (Preferences.Default.DetachPianoRoll) {
                PianoRollContainer.Content = null;
                viewModel.ShowPianoRoll = false;
                if (pianoRollWindow == null) {
                    pianoRollWindow = new(pianoRoll);
                    pianoRollWindow.Show();
                }
            } else {
                pianoRollWindow?.ForceClose();
                pianoRollWindow = null;
                PianoRollContainer.Content = pianoRoll;
                viewModel.ShowPianoRoll = true;
            }
        }

        public void MainPagePointerWheelChanged(object sender, PointerWheelEventArgs args) {
            var delta = args.Delta;
            if (args.KeyModifiers == KeyModifiers.None || args.KeyModifiers == KeyModifiers.Shift) {
                if (args.KeyModifiers == KeyModifiers.Shift) {
                    delta = new Vector(delta.Y, delta.X);
                }
                if (delta.X != 0) {
                    hScroll.By(-HScrollBar.SmallChange * delta.X, SmoothViewport.IsWheelStep(delta.X));
                }
                if (delta.Y != 0) {
                    vScroll.By(-VScrollBar.SmallChange * delta.Y, SmoothViewport.IsWheelStep(delta.Y));
                }
            } else if (args.KeyModifiers == KeyModifiers.Alt) {
                ViewScalerPointerWheelChanged(VScaler, args);
            } else if (args.KeyModifiers == cmdKey) {
                TimelinePointerWheelChanged(TimelineCanvas, args);
            }
            if (partEditState != null) {
                var point = args.GetCurrentPoint(partEditState.control);
                partEditState.Update(point.Pointer, point.Position);
            }
        }

        public void PartsContextMenuOpening(object sender, CancelEventArgs args) {
            if (shouldOpenPartsContextMenu) {
                shouldOpenPartsContextMenu = false;
            } else {
                args.Cancel = true;
            }
        }

        async Task ApplyPitchFrom(UVoicePart target, UWavePart source) {
            if (!RmvpeTranscriber.IsInstalled()) {
                await MessageBox.Show(
                    this,
                    ThemeManager.GetString("dialogs.transcribe.rmvpe.notfound"),
                    ThemeManager.GetString("errors.caption"),
                    MessageBox.MessageBoxButtons.Ok);
                return;
            }
            var project = DocManager.Inst.Project;
            if (!project.expressions.ContainsKey(Ustx.PITD)) {
                await MessageBox.Show(
                    this,
                    $"Expression '{Ustx.PITD}' not found.",
                    ThemeManager.GetString("errors.caption"),
                    MessageBox.MessageBoxButtons.Ok);
                return;
            }
            if (target.notes.Count == 0) {
                await MessageBox.Show(
                    this,
                    ThemeManager.GetString("lyrics.nonote"),
                    ThemeManager.GetString("errors.caption"),
                    MessageBox.MessageBoxButtons.Ok);
                return;
            }

            bool cancelled = false;
            using var cts = new CancellationTokenSource();
            MessageBox? msgbox = null;
            EventHandler? closedHandler = null;
            try {
                string text = ThemeManager.GetString("context.part.extractingpitch");
                msgbox = MessageBox.ShowModal(this, $"{text} {source.DisplayName}", text);
                closedHandler = (_, __) => {
                    cancelled = true;
                    cts.Cancel();
                };
                msgbox.Closed += closedHandler;

                double srcStartMs = project.timeAxis.TickPosToMsPos(source.position);
                double srcSkipMs = source.GetSkipMs(project);
                double targetStartMs = project.timeAxis.TickPosToMsPos(target.position);
                double targetEndMs = project.timeAxis.TickPosToMsPos(target.End);
                double targetDurMs = targetEndMs - targetStartMs;

                double startSrcFileMs = Math.Max(0, targetStartMs - srcStartMs + srcSkipMs - 1000);
                double endSrcFileMs = Math.Min(source.fileDurationMs, targetEndMs - srcStartMs + srcSkipMs + 1000);

                if (endSrcFileMs <= startSrcFileMs) {
                    await MessageBox.Show(
                        this,
                        ThemeManager.GetString("context.part.nopitchregion"),
                        ThemeManager.GetString("errors.caption"),
                        MessageBox.MessageBoxButtons.Ok);
                    return;
                }
                endSrcFileMs = Math.Max(0, endSrcFileMs);

                RmvpeResult? srcResult = await Task.Run(() => {
                    using var rmvpe = new RmvpeTranscriber();
                    using (cts.Token.Register(() => rmvpe.Interrupt())) {
                        if (cts.Token.IsCancellationRequested) {
                            return null;
                        }
                        return rmvpe.Infer(source, startSrcFileMs, endSrcFileMs);
                    }
                });

                if (srcResult != null && !cancelled) {
                    var frameMs = srcResult.TimeStepSeconds * 1000.0;
                    int targetFrames = (int)Math.Ceiling(targetDurMs / frameMs) + 1;
                    var targetMidi = new float[targetFrames];

                    for (int i = 0; i < targetFrames; i++) {
                        double currentTargetMs = i * frameMs;
                        double absMs = targetStartMs + currentTargetMs;
                        double srcFileMs = absMs - srcStartMs + srcSkipMs;

                        int srcIdx = (int)Math.Round((srcFileMs - startSrcFileMs) / frameMs);
                        if (srcIdx >= 0 && srcIdx < srcResult.MidiPitch.Length) {
                            targetMidi[i] = srcResult.MidiPitch[srcIdx];
                        } else {
                            targetMidi[i] = float.NaN;
                        }
                    }

                    if (targetMidi.All(float.IsNaN)) {
                        await Dispatcher.UIThread.InvokeAsync(() => MessageBox.Show(
                            this,
                            ThemeManager.GetString("context.part.nopitchdetected"),
                            ThemeManager.GetString("errors.caption"),
                            MessageBox.MessageBoxButtons.Ok));
                    } else {
                        var targetResult = new RmvpeResult {
                            TimeStepSeconds = srcResult.TimeStepSeconds,
                            MidiPitch = targetMidi
                        };

                        DocManager.Inst.StartUndoGroup("context.part.applypitch");
                        targetResult.ApplyToPart(project, target);
                        DocManager.Inst.EndUndoGroup();
                    }
                }
            } catch (Exception e) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
            } finally {
                if (msgbox != null) {
                    if (closedHandler != null) {
                        msgbox.Closed -= closedHandler;
                    }
                    msgbox.Close();
                }
            }
        }

        public void PartsContextMenuClosing(object sender, CancelEventArgs args) {
            if (PartsContextMenu != null) {
                PartsContextMenu.DataContext = null;
            }
        }

        void RenamePart(UPart part) {
            var dialog = new TypeInDialog();
            dialog.Title = ThemeManager.GetString("context.part.rename");
            dialog.SetText(part.name);
            dialog.onFinish = name => {
                if (!string.IsNullOrWhiteSpace(name) && name != part.name) {
                    if (!string.IsNullOrWhiteSpace(name) && name != part.name) {
                        DocManager.Inst.StartUndoGroup("command.part.edit");
                        DocManager.Inst.ExecuteCmd(new RenamePartCommand(DocManager.Inst.Project, part, name));
                        DocManager.Inst.EndUndoGroup();
                    }
                }
            };
            dialog.ShowDialog(this);
        }

        void GotoFile(UPart part) {
            //View the location of the audio file in explorer if the part is a wave part
            if (part is UWavePart wavePart) {
                try {
                    OS.GotoFile(wavePart.FilePath);
                } catch (Exception e) {
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
                }
            }
        }

        async void ReplaceAudio(UPart part) {
            var file = await FilePicker.OpenFileAboutProject(
                this, "context.part.replaceaudio", FilePicker.AudioFiles);
            if (file == null) {
                return;
            }
            UWavePart newPart = new UWavePart() {
                FilePath = file,
                trackNo = part.trackNo,
                position = part.position
            };
            newPart.Load(DocManager.Inst.Project);
            DocManager.Inst.StartUndoGroup("command.import.audio");
            DocManager.Inst.ExecuteCmd(new ReplacePartCommand(DocManager.Inst.Project, part, newPart));
            DocManager.Inst.EndUndoGroup();
        }

        async void Transcribe(UPart part) {
            //Convert audio to notes
            if (part is UWavePart wavePart) {
                // Show algorithm selection dialog first
                var transcribeVm = new TranscribeViewModel();
                if (transcribeVm.NoneAvailable) {
                    await MessageBox.Show(this,
                        String.Format(ThemeManager.GetString("dialogs.transcribe.allnotfound"),
                            Game.DownloadUrl),
                        ThemeManager.GetString("dialogs.transcribe.caption"),
                        MessageBox.MessageBoxButtons.Ok);
                    return;
                }
                var transcribeDialog = new TranscribeDialog { DataContext = transcribeVm };
                await transcribeDialog.ShowDialog(this);
                if (!transcribeDialog.Confirmed) {
                    return;
                }

                using var cts = new CancellationTokenSource();
                MessageBox? msgbox = null;
                EventHandler? closedHandler = null;
                try {
                    string midiText = ThemeManager.GetString("context.part.transcribing");
                    string pitchText =  ThemeManager.GetString("context.part.extractingpitch");
                    msgbox = MessageBox.ShowModal(this, $"{midiText} {part.name}", midiText);
                    closedHandler = (_, __) => {
                        cts.Cancel();
                    };
                    msgbox.Closed += closedHandler;
                    Func<bool> confirmLongChunk = () => {
                        return Dispatcher.UIThread.InvokeAsync(async () => {
                            var result = await MessageBox.Show(
                                this,
                                ThemeManager.GetString("dialogs.transcribe.longchunk.message"),
                                ThemeManager.GetString("dialogs.transcribe.caption"),
                                MessageBox.MessageBoxButtons.YesNo);
                            return result == MessageBox.MessageBoxResult.Yes;
                        }).GetAwaiter().GetResult();
                    };
                    // Run the transcription once. If it fails because GAME or RMVPE is not
                    // installed, offer to install it and run once more; never loop further.
                    Exception? lastError = null;
                    for (int attempt = 0; attempt < 2; ++attempt) {
                        try {
                            await RunTranscribe(wavePart, transcribeVm, cts, confirmLongChunk, midiText, pitchText, part.name, msgbox);
                            lastError = null;
                            break;
                        } catch (Exception e) {
                            if (cts.Token.IsCancellationRequested) {
                                return;
                            }
                            var missing = MissingPackageException.Collect(e);
                            if (attempt == 0 && missing.Count > 0) {
                                await PackageInstallPrompt.EnsureInstalledAsync(this, missing, afterFailure: true);
                                continue;
                            }
                            lastError = e;
                            break;
                        }
                    }
                    if (lastError != null) {
                        Log.Error(lastError, $"Failed to transcribe part {part.name}");
                        _ = MessageBox.ShowError(this, lastError);
                    }
                } finally {
                    if (msgbox != null) {
                        if (closedHandler != null) {
                            msgbox.Closed -= closedHandler;
                        }
                        msgbox.Close();
                    }
                }
            }
        }

        /// <summary>Runs one transcription pass. Throws on cancellation or a missing GAME/RMVPE package.</summary>
        async Task RunTranscribe(UWavePart wavePart, TranscribeViewModel transcribeVm, CancellationTokenSource cts,
                Func<bool> confirmLongChunk, string midiText, string pitchText, string partName, MessageBox? msgbox) {
            UVoicePart? voicePart;
            if (transcribeVm.SelectedAlgorithm == TranscribeAlgorithm.SOME) {
                voicePart = await Task.Run(() => {
                    using (var some = new Some()) {
                        using (cts.Token.Register(() => some.Interrupt())) {
                            if (cts.Token.IsCancellationRequested) {
                                return null;
                            }
                            return some.Transcribe(DocManager.Inst.Project, wavePart,
                                null, null,
                                confirmLongChunk,
                                (processedS, totalS) => {
                                    msgbox?.SetText(string.Format("{0} {1}\n{2}s / {3}s", midiText, partName, processedS, totalS));
                                });
                        }
                    }
                });
            } else {
                var gameOptions = transcribeVm.BuildGameOptions();
                var batchingStrategy = transcribeVm.BuildBatchingStrategy();
                voicePart = await Task.Run(() => {
                    using (var game = new Game()) {
                        using (cts.Token.Register(() => game.Interrupt())) {
                            if (cts.Token.IsCancellationRequested) {
                                return null;
                            }
                            return game.Transcribe(DocManager.Inst.Project, wavePart,
                                gameOptions, batchingStrategy,
                                confirmLongChunk,
                                (processedS, totalS) => {
                                    msgbox?.SetText(string.Format("{0} {1}\n{2}s / {3}s", midiText, partName, processedS, totalS));
                                });
                        }
                    }
                });
            }
            RmvpeResult? rmvpeResult = null;
            if (voicePart != null && transcribeVm.PredictPitd) {
                msgbox?.SetText($"{pitchText} {partName}");
                rmvpeResult = await Task.Run(() => {
                    using var rmvpe = new RmvpeTranscriber();
                    using (cts.Token.Register(() => rmvpe.Interrupt())) {
                        if (cts.Token.IsCancellationRequested) {
                            return null;
                        }
                        return rmvpe.Infer(wavePart);
                    }
                });
            }
            if (voicePart != null) {
                var project = DocManager.Inst.Project;
                var track = new UTrack(project);
                track.TrackNo = project.tracks.Count;
                voicePart.trackNo = track.TrackNo;
                DocManager.Inst.StartUndoGroup("command.part.transcribe");
                DocManager.Inst.ExecuteCmd(new AddTrackCommand(project, track));
                DocManager.Inst.ExecuteCmd(new AddPartCommand(project, voicePart));
                if (rmvpeResult != null) {
                    var wavePosMs = project.timeAxis.TickPosToMsPos(wavePart.position);
                    var voicePosMs = project.timeAxis.TickPosToMsPos(voicePart.position);
                    var skipMs = wavePart.GetSkipMs(project);
                    rmvpeResult.ApplyToPart(project, voicePart, wavePosMs - voicePosMs - skipMs);
                }
                DocManager.Inst.EndUndoGroup();
            }
        }

        public void OnWelcomeRecovery(object sender, RoutedEventArgs args) {
            viewModel.OpenProject(new string[] { viewModel.RecoveryPath });
            viewModel.Page = 1;
        }

        void MergePart(UPart part) {
            List<UPart> selectedParts = viewModel.TracksViewModel.SelectedParts;
            if (!selectedParts.All(p => p.trackNo.Equals(part.trackNo))) {
                _ = MessageBox.Show(
                    this,
                    ThemeManager.GetString("dialogs.merge.multitracks"),
                    ThemeManager.GetString("dialogs.merge.caption"),
                    MessageBox.MessageBoxButtons.Ok);
                return;
            }
            if (selectedParts.Count() <= 1) { return; }
            List<UVoicePart> voiceParts = [];
            foreach (UPart p in selectedParts) {
                if (p is UVoicePart vp) {
                    voiceParts.Add(vp);
                } else {
                    return;
                }
            }
            UVoicePart mergedPart = voiceParts.Aggregate((merging, nextup) => {
                string newComment = merging.comment + nextup.comment; // Not sure how comments are used
                var (leftPart, rightPart) = (merging.position < nextup.position) ? (merging, nextup) : (nextup, merging);
                int newPosition = leftPart.position;
                int newDuration = Math.Max(leftPart.End, rightPart.End) - newPosition;
                int deltaPos = rightPart.position - leftPart.position;
                UVoicePart shiftPart = new UVoicePart();
                foreach (var note in rightPart.notes) {
                    UNote shiftNote = note.Clone();
                    shiftNote.position += deltaPos;
                    shiftPart.notes.Add(shiftNote);
                }
                foreach (var curve in rightPart.curves) {
                    UCurve shiftCurve = curve.Clone();
                    for (var i = 0; i < shiftCurve.xs.Count; i++) {
                        shiftCurve.xs[i] += deltaPos;
                    }
                    shiftPart.curves.Add(shiftCurve);
                }
                SortedSet<UNote> newNotes = [.. leftPart.notes, .. shiftPart.notes];
                List<UCurve> newCurves = UCurve.MergeCurves(leftPart.curves, shiftPart.curves);
                return new UVoicePart() {
                    name = part.name,
                    comment = newComment,
                    trackNo = part.trackNo,
                    position = newPosition,
                    notes = newNotes,
                    curves = newCurves,
                    Duration = newDuration,
                };
            });
            ValidateOptions options = new ValidateOptions() {
                SkipTiming = true,
                Part = mergedPart,
                SkipPhoneme = false,
                SkipPhonemizer = false
            };
            mergedPart.Validate(options, DocManager.Inst.Project, DocManager.Inst.Project.tracks[part.trackNo]);
            DocManager.Inst.StartUndoGroup("command.part.edit");
            for (int i = selectedParts.Count - 1; i >= 0; i--) {
                // The index will shift by removing a part on each loop
                // Workaround by removing backwards from the largest index and going down
                DocManager.Inst.ExecuteCmd(new RemovePartCommand(DocManager.Inst.Project, selectedParts[i]));
            }
            DocManager.Inst.ExecuteCmd(new AddPartCommand(DocManager.Inst.Project, mergedPart));
            DocManager.Inst.EndUndoGroup();
        }
        async Task SplitPart(UPart part) {
            int tick = DocManager.Inst.playPosTick;
            if (part.position >= tick || part.End <= tick) return;
            if (part is not UVoicePart vp) return;
            var notesInTheWay = vp.notes.Where(n => (n.position < tick - vp.position) && (n.End > tick - vp.position));
            if (notesInTheWay.Any()) {
                var res = await MessageBox.Show(
                    this,
                    ThemeManager.GetString("dialogs.splitpart.intheway"),
                    ThemeManager.GetString("dialogs.splitpart.caption"),
                    MessageBox.MessageBoxButtons.YesNo);
                if (res == MessageBox.MessageBoxResult.No) { return; }
                do {
                    tick = vp.position + notesInTheWay.Max(n => n.End);
                    notesInTheWay = vp.notes.Where(n => (n.position < tick - vp.position) && (n.End > tick - vp.position));
                } while (notesInTheWay.Any());
            }

            static SortedSet<UNote> GetNotes(IEnumerable<UNote> notes, int relTick, bool after) => after
                ? [.. notes.Where(n => n.position >= relTick).Select(n => { var m = n.Clone(); m.position -= relTick; return m; })]
                : [.. notes.Where(n => n.position < relTick).Select(n => n.Clone())];
            static List<UCurve> GetCurves(IEnumerable<UCurve> curves, int relTick, bool after) =>
                curves.Select(c => {
                    var cloned = c.Clone();
                    var zipped = cloned.xs.Zip(cloned.ys, (x, y) => (x, y));
                    var filtered = after
                        ? zipped.Where(z => z.x >= relTick).Select(z => (x: z.x - relTick, z.y))
                        : zipped.Where(z => z.x < relTick);
                    cloned.xs = [.. filtered.Select(z => z.x)];
                    cloned.ys = [.. filtered.Select(z => z.y)];
                    return cloned;
                }).ToList();

            var notesAfter = GetNotes(vp.notes, tick - vp.position, after: true);
            var notesBefore = GetNotes(vp.notes, tick - vp.position, after: false);
            var curvesAfter = GetCurves(vp.curves, tick - vp.position, after: true);
            var curvesBefore = GetCurves(vp.curves, tick - vp.position, after: false);

            var firstPart = new UVoicePart {
                name = vp.name + "-1",
                comment = vp.comment,
                trackNo = vp.trackNo,
                position = vp.position,
                notes = notesBefore,
                curves = curvesBefore,
                Duration = tick - vp.position
            };
            var secondPart = new UVoicePart {
                name = vp.name + "-2",
                comment = vp.comment,
                trackNo = vp.trackNo,
                position = tick,
                notes = notesAfter,
                curves = curvesAfter,
                Duration = vp.End - tick
            };

            DocManager.Inst.StartUndoGroup();
            DocManager.Inst.ExecuteCmd(new RemovePartCommand(DocManager.Inst.Project, vp));
            DocManager.Inst.ExecuteCmd(new AddPartCommand(DocManager.Inst.Project, firstPart));
            DocManager.Inst.ExecuteCmd(new AddPartCommand(DocManager.Inst.Project, secondPart));
            DocManager.Inst.EndUndoGroup();
        }
        public async void OnWelcomeRecent(object sender, PointerPressedEventArgs args) {
            if (sender is StackPanel panel &&
                panel.DataContext is RecentFileInfo fileInfo) {
                if (!DocManager.Inst.ChangesSaved && !await AskIfSaveAndContinue()) {
                    return;
                }
                viewModel.OpenRecent(fileInfo.PathName);
            }
        }

        public async void OnWelcomeTemplate(object sender, PointerPressedEventArgs args) {
            if (sender is StackPanel panel &&
                panel.DataContext is RecentFileInfo fileInfo) {
                if (!DocManager.Inst.ChangesSaved && !await AskIfSaveAndContinue()) {
                    return;
                }
                viewModel.OpenTemplate(fileInfo.PathName);
            }
        }

        /// <summary>
        /// Remaps voice colors, and imported DiffSinger vocal modes, of every track after an import
        /// or after a singer change.
        /// </summary>
        async void ValidateTracksVoiceColor() {
            DocManager.Inst.StartUndoGroup("command.track.remapvc");
            try {
                foreach (var track in DocManager.Inst.Project.tracks) {
                    await RemapLegacyXsyAndClryAsync(track);
                    if (track.ValidateVoiceColor(out var oldColors, out var newColors)) {
                        await VoiceColorRemappingAsync(track, oldColors, newColors);
                    }
                    await RemapImportedVocalModesAsync(track);
                }
                
                CleanupLegacyExpressions();
            } finally {
                DocManager.Inst.EndUndoGroup();
            }
        }

        /// <summary>
        /// Offers to copy the curves of vocal modes that came in with an imported project onto
        /// DiffSinger voice color curves, so the modes keep working on the current singer.
        /// </summary>

        async Task RemapLegacyXsyAndClryAsync(UTrack track) {
            var project = DocManager.Inst.Project;
            var voiceParts = project.parts
                .Where(p => p.trackNo == track.TrackNo && p is UVoicePart)
                .Cast<UVoicePart>()
                .ToList();

            // Fast-path exit if this track contains no legacy curves or parameters
            bool hasLegacyParams = voiceParts.Any(p =>
                p.curves.Any(c => c.abbr == "xsy") ||
                p.notes.Any(n => n.phonemeExpressions.Any(e => e.abbr == "clry")));

            if (!hasLegacyParams) {
                return;
            }

            // 1. Get the authoritative unique colors exactly as GetSuggestedExpressions does
            var uniqueColors = new List<string>();
            if (track.Singer != null) {
                track.Singer.EnsureLoaded();
                if (track.Singer.Loaded && track.Singer.Subbanks != null) {
                    uniqueColors = track.Singer.Subbanks
                        .Select(s => s.Color)
                        .Where(c => !string.IsNullOrEmpty(c))
                        .Distinct()
                        .ToList();
                }
            }

            // 2. Identify the source color list that 'clry' was indexed against
            string[] sourceOptions = track.VoiceColorNames ?? track.VoiceColorExp?.options ?? Array.Empty<string>();
            if (sourceOptions.Length == 0 && project.expressions.TryGetValue("clry", out var clryDesc) && clryDesc.options != null) {
                sourceOptions = clryDesc.options;
            }

            // 3. Build a lookup: raw clry int -> target curve index (cl01, cl02, etc.)
            // Resolving by color NAME eliminates off-by-one shifts and missing subbank discrepancies
            var rawToTargetIndexMap = new Dictionary<int, int>();

            int ResolveTargetIndex(int rawIdx) {
                if (rawToTargetIndexMap.TryGetValue(rawIdx, out int cached)) {
                    return cached;
                }

                int targetIdx = -1;

                // Try resolving by color name through the track's source color options
                if (rawIdx >= 0 && rawIdx < sourceOptions.Length && !string.IsNullOrEmpty(sourceOptions[rawIdx])) {
                    string colorName = sourceOptions[rawIdx];
                    int match = uniqueColors.FindIndex(c => string.Equals(c, colorName, StringComparison.OrdinalIgnoreCase));
                    if (match >= 0) {
                        targetIdx = match + 1;
                    }
                }

                // Fallback: if name lookup didn't match, map raw index directly if within bounds
                if (targetIdx == -1) {
                    if (rawIdx > 0 && rawIdx <= uniqueColors.Count) {
                        targetIdx = rawIdx;
                    }
                }

                rawToTargetIndexMap[rawIdx] = targetIdx;
                return targetIdx;
            }

            var targetDescriptors = new Dictionary<int, UExpressionDescriptor>();
            for (int i = 0; i < uniqueColors.Count; i++) {
                int colorIdx = i + 1;
                string colorName = uniqueColors[i];
                string abbr = $"cl{colorIdx:D2}";

                if (!project.expressions.TryGetValue(abbr, out var desc)) {
                    desc = new UExpressionDescriptor {
                        name = $"voice color {colorIdx:D2} {colorName}",
                        abbr = abbr,
                        type = UExpressionType.MorphingCurve,
                        min = 0,
                        max = 100,
                        defaultValue = 0,
                        isFlag = false,
                        flag = ""
                    };
                    project.RegisterExpression(desc);
                }
                targetDescriptors[colorIdx] = desc;
            }

            // Offload point zipping and curve segmentation
            var processedParts = await Task.Run(() => {
                var results = new List<(UVoicePart Part, Dictionary<int, (List<int> Xs, List<int> Ys)> ColorData)>();

                const int DefaultCrossfadeTicks = 120; // ~60-80ms at 120 BPM

                foreach (var part in voiceParts) {
                    var xsyCurve = part.curves.FirstOrDefault(c => c.abbr == "xsy");
                    if (xsyCurve == null || xsyCurve.xs.Count == 0 || part.notes.Count == 0) {
                        results.Add((part, new Dictionary<int, (List<int>, List<int>)>()));
                        continue;
                    }

                    var noteList = part.notes.OrderBy(n => n.position).ToList();

                    // Collect consecutive note boundaries with their resolved voice color targets
                    var noteSegments = new List<(int startTick, int endTick, int targetColorIndex)>();

                    for (int i = 0; i < noteList.Count; i++) {
                        var note = noteList[i];
                        var clryExp = note.phonemeExpressions.FirstOrDefault(e => e.abbr == "clry");
                        int rawIdx = clryExp != null ? (int)clryExp.value : 0;
                        int targetIdx = ResolveTargetIndex(rawIdx);

                        noteSegments.Add((note.position, note.End, targetIdx));
                    }

                    // Pre-sort and interpolate xsy points
                    var rawPoints = xsyCurve.xs
                        .Zip(xsyCurve.ys, (x, y) => (x, y))
                        .OrderBy(p => p.x)
                        .ToList();

                    int SampleXsy(int tick) {
                        if (rawPoints.Count == 0) return 0;
                        if (tick <= rawPoints[0].x) return rawPoints[0].y;
                        if (tick >= rawPoints[^1].x) return rawPoints[^1].y;

                        int idx = rawPoints.BinarySearch((tick, 0), Comparer<(int x, int y)>.Create((a, b) => a.x.CompareTo(b.x)));
                        if (idx >= 0) return rawPoints[idx].y;

                        idx = ~idx;
                        var p0 = rawPoints[idx - 1];
                        var p1 = rawPoints[idx];
                        double t = (double)(tick - p0.x) / (p1.x - p0.x);
                        return (int)Math.Round(p0.y + t * (p1.y - p0.y));
                    }

                    // Build crossfaded color curves
                    var colorCurves = new Dictionary<int, (List<int> Xs, List<int> Ys)>();

                    void AddPoint(int colorIdx, int x, int y) {
                        if (colorIdx <= 0 || !targetDescriptors.ContainsKey(colorIdx)) return;
                        if (!colorCurves.TryGetValue(colorIdx, out var curveData)) {
                            curveData = (new List<int>(), new List<int>());
                            colorCurves[colorIdx] = curveData;
                        }
                        if (curveData.Xs.Count > 0 && curveData.Xs[^1] == x) {
                            curveData.Ys[^1] = y;
                        } else {
                            curveData.Xs.Add(x);
                            curveData.Ys.Add(y);
                        }
                    }

                    for (int i = 0; i < noteSegments.Count; i++) {
                        var cur = noteSegments[i];
                        int prevColor = (i > 0) ? noteSegments[i - 1].targetColorIndex : -1;
                        int nextColor = (i < noteSegments.Count - 1) ? noteSegments[i + 1].targetColorIndex : -1;

                        // Calculate fade-in boundary
                        int fadeInStart = cur.startTick;
                        int fadeInEnd = cur.startTick;
                        if (i > 0) {
                            int gap = cur.startTick - noteSegments[i - 1].endTick;
                            int fadeLen = Math.Min(DefaultCrossfadeTicks, Math.Max(20, (cur.endTick - cur.startTick) / 3));
                            if (gap < DefaultCrossfadeTicks) {
                                fadeInStart = (noteSegments[i - 1].endTick + cur.startTick) / 2 - fadeLen / 2;
                                fadeInEnd = fadeInStart + fadeLen;
                            } else {
                                fadeInStart = cur.startTick - fadeLen / 2;
                                fadeInEnd = cur.startTick + fadeLen / 2;
                            }
                        } else {
                            fadeInStart = Math.Max(0, cur.startTick - DefaultCrossfadeTicks / 2);
                            fadeInEnd = cur.startTick;
                        }

                        // Calculate fade-out boundary
                        int fadeOutStart = cur.endTick;
                        int fadeOutEnd = cur.endTick;
                        if (i < noteSegments.Count - 1) {
                            int gap = noteSegments[i + 1].startTick - cur.endTick;
                            int fadeLen = Math.Min(DefaultCrossfadeTicks, Math.Max(20, (cur.endTick - cur.startTick) / 3));
                            if (gap < DefaultCrossfadeTicks) {
                                fadeOutStart = (cur.endTick + noteSegments[i + 1].startTick) / 2 - fadeLen / 2;
                                fadeOutEnd = fadeOutStart + fadeLen;
                            } else {
                                fadeOutStart = cur.endTick - fadeLen / 2;
                                fadeOutEnd = cur.endTick + fadeLen / 2;
                            }
                        } else {
                            fadeOutStart = cur.endTick;
                            fadeOutEnd = cur.endTick + DefaultCrossfadeTicks / 2;
                        }

                        if (cur.targetColorIndex <= 0) {
                            continue;
                        }

                        if (prevColor != cur.targetColorIndex) {
                            AddPoint(cur.targetColorIndex, fadeInStart, 0);
                            for (int x = fadeInStart + 10; x < fadeInEnd; x += 15) {
                                double factor = (double)(x - fadeInStart) / Math.Max(1, fadeInEnd - fadeInStart);
                                AddPoint(cur.targetColorIndex, x, (int)Math.Round(SampleXsy(x) * factor));
                            }
                        }

                        var bodyPoints = rawPoints.Where(p => p.x >= fadeInEnd && p.x <= fadeOutStart);
                        foreach (var pt in bodyPoints) {
                            AddPoint(cur.targetColorIndex, pt.x, pt.y);
                        }
                        if (nextColor != cur.targetColorIndex) {
                            for (int x = fadeOutStart + 10; x < fadeOutEnd; x += 15) {
                                double factor = 1.0 - (double)(x - fadeOutStart) / Math.Max(1, fadeOutEnd - fadeOutStart);
                                AddPoint(cur.targetColorIndex, x, (int)Math.Round(SampleXsy(x) * factor));
                            }
                            AddPoint(cur.targetColorIndex, fadeOutEnd, 0);
                        }
                    }

                    results.Add((part, colorCurves));
                }

                return results;
            });

            // Apply curves and clean up legacy expressions
            foreach (var (part, colorData) in processedParts) {
                foreach (var (colorIdx, data) in colorData) {
                    if (!targetDescriptors.TryGetValue(colorIdx, out var descriptor)) {
                        continue;
                    }

                    part.curves.RemoveAll(c => c.abbr == descriptor.abbr);
                    part.curves.Add(new UCurve(descriptor) {
                        xs = data.Xs,
                        ys = data.Ys
                    });
                }

                part.curves.RemoveAll(c => c.abbr == "xsy");
                foreach (var note in part.notes) {
                    note.phonemeExpressions.RemoveAll(e => e.abbr == "clry");
                }
            }

            var message = string.Format(
                ThemeManager.GetString("dialogs.voicecolorremapping.legacyxsy.notif"),
                track.TrackName);

            await MessageBox.Show(
                this,
                message,
                ThemeManager.GetString("dialogs.voicecolorremapping.caption") ?? "Voice Color Migration",
                MessageBox.MessageBoxButtons.Ok);
        }

        void CleanupLegacyExpressions() {
            var project = DocManager.Inst.Project;
            bool hasXsy = project.parts.OfType<UVoicePart>().Any(p => p.curves.Any(c => c.abbr == "xsy"));
            bool hasClry = project.parts.OfType<UVoicePart>().Any(p => p.notes.Any(n => n.phonemeExpressions.Any(e => e.abbr == "clry")));

            if (!hasXsy) {
                project.expressions.Remove("xsy");
            }
            if (!hasClry) {
                project.expressions.Remove("clry");
            }
        }
        
        async Task RemapImportedVocalModesAsync(UTrack track) {
            if (track.Singer?.SingerType != USingerType.DiffSinger) return;
            track.Singer.EnsureLoaded();
            if (!track.Singer.Loaded) return;
            // A DiffSinger voicebank that declares no subbanks has no voice color to remap onto,
            // so there is nothing to ask the user about.
            var colors = track.Singer.Subbanks.Select(s => s.Color).ToArray();
            if (colors.Length == 0) return;
            var parts = DocManager.Inst.Project.parts.Where(p => p.trackNo == track.TrackNo && p is UVoicePart).Cast<UVoicePart>().ToArray();
            var modes = parts.SelectMany(p => p.curves)
                .Where(track.IsImportedVocalModeCurve)
                .Select(c => c.descriptor.name)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (modes.Length == 0) return;

            var oldModes = new[] { "" }.Concat(modes).ToArray();
            var dialog = new VoiceColorMappingDialog { DataContext = new VoiceColorMappingViewModel(oldModes, colors, track.TrackName) };
            await dialog.ShowDialog(this);
            if (!dialog.Apply) return;

            // SelectedIndex 0 is "(Default)", which leaves the imported curve untouched, so only rows
            // mapped to an actual voice color are copied.
            foreach (var mapping in ((VoiceColorMappingViewModel)dialog.DataContext).ColorMappings.Where(m => m.OldIndex > 0 && m.SelectedIndex > 0)) {
                var sourceName = modes[mapping.OldIndex - 1];
                var sourceDescriptor = DocManager.Inst.Project.expressions.Values.FirstOrDefault(d => d.name.Equals(sourceName, StringComparison.OrdinalIgnoreCase));
                if (sourceDescriptor == null) continue;
                // SelectedIndex is the subbank index chosen in the dialog, while DiffSinger exposes
                // subbank k as curve cl(k+1) (see DiffSingerRenderer.GetExpressions).
                string targetAbbr = $"cl{mapping.SelectedIndex + 1:D2}";
                if (!DocManager.Inst.Project.expressions.TryGetValue(targetAbbr, out var targetDescriptor)) {
                    targetDescriptor = new UExpressionDescriptor($"voice color {colors[mapping.SelectedIndex]}", targetAbbr, 0, 100, 0) { type = UExpressionType.Curve };
                    DocManager.Inst.Project.RegisterExpression(targetDescriptor);
                }
                foreach (var part in parts) {
                    var source = part.curves.FirstOrDefault(c => c.abbr == sourceDescriptor.abbr);
                    if (source == null || part.curves.Any(c => c.abbr == targetAbbr)) continue;
                    part.curves.Add(new UCurve(targetDescriptor) { xs = source.xs.ToList(), ys = source.ys.Select(y => Math.Clamp(y <= 1 ? y * 100 : y, 0, 100)).ToList() });
                }
            }
        }

        static bool IsImportedVocalModeCurve(string abbr) {
            if (abbr.StartsWith("cl", StringComparison.OrdinalIgnoreCase)) return false;
            return abbr != Ustx.DYN && abbr != Ustx.PITD && abbr != Ustx.TENC &&
                abbr != Ustx.BREC && abbr != Ustx.GENC && abbr != Ustx.VOIC &&
                abbr != Ustx.SHFC && abbr != Ustx.CLR &&
                abbr != "opec";
        }
        async Task VoiceColorRemappingAsync(UTrack track, string[] oldColors, string[] newColors) {
            var parts = DocManager.Inst.Project.parts
                .Where(part => part.trackNo == track.TrackNo && part is UVoicePart)
                .Cast<UVoicePart>()
                .Where(vpart => vpart.notes.Count > 0);
            if (parts.Any()) {
                var dialog = new VoiceColorMappingDialog();
                VoiceColorMappingViewModel vm = new VoiceColorMappingViewModel(oldColors, newColors, track.TrackName);
                dialog.DataContext = vm;
                await dialog.ShowDialog(this);

                if (dialog.Apply) {
                    SetVoiceColorRemapping(track, parts, vm);
                }
            }
        }
        void VoiceColorRemapping(UTrack track, string[] oldColors, string[] newColors, bool manually = false) {
            var parts = DocManager.Inst.Project.parts
                .Where(part => part.trackNo == track.TrackNo && part is UVoicePart)
                .Cast<UVoicePart>()
                .Where(vpart => vpart.notes.Count > 0);
            if (parts.Any()) {
                var dialog = new VoiceColorMappingDialog();
                VoiceColorMappingViewModel vm = new VoiceColorMappingViewModel(oldColors, newColors, track.TrackName);
                dialog.DataContext = vm;
                dialog.onFinish = () => {
                    DocManager.Inst.StartUndoGroup("command.track.remapvc");
                    SetVoiceColorRemapping(track, parts, vm);
                    DocManager.Inst.EndUndoGroup();
                };
                dialog.ShowDialog(this);
            } else if (manually) {
                MessageBox.Show(this, ThemeManager.GetString("lyrics.nonote"), ThemeManager.GetString("errors.caption"), MessageBox.MessageBoxButtons.Ok);
            }
        }
        void SetVoiceColorRemapping(UTrack track, IEnumerable<UVoicePart> parts, VoiceColorMappingViewModel vm) {
            foreach (var part in parts) {
                foreach (var phoneme in part.phonemes) {
                    var tuple = phoneme.GetExpression(DocManager.Inst.Project, track, Ustx.CLR);
                    if (vm.ColorMappings.Any(m => m.OldIndex == tuple.Item1)) {
                        var mapping = vm.ColorMappings.First(m => m.OldIndex == tuple.Item1);
                        if (mapping.OldIndex != mapping.SelectedIndex) {
                            if (mapping.SelectedIndex == 0) {
                                DocManager.Inst.ExecuteCmd(new SetPhonemeExpressionCommand(DocManager.Inst.Project, track, part, phoneme, Ustx.CLR, null));
                            } else {
                                DocManager.Inst.ExecuteCmd(new SetPhonemeExpressionCommand(DocManager.Inst.Project, track, part, phoneme, Ustx.CLR, mapping.SelectedIndex));
                            }
                        }
                    } else {
                        DocManager.Inst.ExecuteCmd(new SetPhonemeExpressionCommand(DocManager.Inst.Project, track, part, phoneme, Ustx.CLR, null));
                    }
                }
            }
        }

        public void WindowClosing(object? sender, WindowClosingEventArgs e) {
            if (forceClose || DocManager.Inst.ChangesSaved) {
                if (Preferences.Default.ClearCacheOnQuit) {
                    Log.Information("Clearing cache...");
                    PathManager.Inst.ClearCache();
                    Log.Information("Cache cleared.");
                }
                PlaybackManager.Inst.StopPlayback();
                Preferences.Default.MainWindowSize.Set(Width, Height, Position.X, Position.Y, (int)WindowState);
                Preferences.Default.RecoveryPath = string.Empty;
                Preferences.Save();
                return;
            }
            e.Cancel = true;
            AskIfSaveAndContinue().ContinueWith(t => {
                if (!t.Result) {
                    return;
                }
                pianoRollWindow?.Close();
                forceClose = true;
                Close();
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private async Task<bool> AskIfSaveAndContinue() {
            var result = await MessageBox.Show(
                this,
                ThemeManager.GetString("dialogs.exitsave.message"),
                ThemeManager.GetString("dialogs.exitsave.caption"),
                MessageBox.MessageBoxButtons.YesNoCancel);
            switch (result) {
                case MessageBox.MessageBoxResult.Yes:
                    await Save();
                    goto case MessageBox.MessageBoxResult.No;
                case MessageBox.MessageBoxResult.No:
                    return true; // Continue.
                default:
                    return false; // Cancel.
            }
        }

        public void OnNext(UCommand cmd, bool isUndo) {
            // Errors from missing packages become an offer to install them.
            var missingPackages = MissingPackageException.Collect((cmd as ErrorMessageNotification)?.e ?? (cmd as ToastNotification)?.e);
            if (missingPackages.Count > 0) {
                _ = PackageInstallPrompt.EnsureInstalledAsync(this, missingPackages, afterFailure: true);
                return;
            }
            if (cmd is ErrorMessageNotification notif) {
                switch (notif.e) {
                    case Core.Render.NoResamplerException:
                    case Core.Render.NoWavtoolException:
                        MessageBox.Show(
                           this,
                           ThemeManager.GetString("dialogs.noresampler.message"),
                           ThemeManager.GetString("dialogs.noresampler.caption"),
                           MessageBox.MessageBoxButtons.Ok);
                        break;
                    default:
                        MessageBox.ShowError(this, notif.e, notif.message, true);
                        break;
                }
            } else if (cmd is TrackChangeRenderSettingCommand renderSettingCmd && !isUndo) {
                _ = PackageInstallPrompt.EnsureInstalledAsync(this, PackageRequirements.For(renderSettingCmd.track.RendererSettings), afterFailure: false);
            } else if (cmd is ToastNotification toast) {
                if (toast.windowType == "Pianoroll" && pianoRollWindow != null) {
                    if (pianoRollWindow.Toast(toast)) return;
                }
                notificationManager.Show(ToastControl.GetNotification(toast, this));
            } else if (cmd is VoiceColorRemappingNotification voicecolorNotif) {
                if (voicecolorNotif.TrackNo < 0 || DocManager.Inst.Project.tracks.Count <= voicecolorNotif.TrackNo) {
                    // Verify whether remapping is required when the voice color lineup changes
                    ValidateTracksVoiceColor();
                } else {
                    UTrack track = DocManager.Inst.Project.tracks[voicecolorNotif.TrackNo];
                    if (!voicecolorNotif.Validate) {
                        // When the user intentionally invokes remapping
                        if (track.VoiceColorExp.options.Length == 0) {
                            MessageBox.Show(this, ThemeManager.GetString("dialogs.voicecolorremapping.error"), ThemeManager.GetString("errors.caption"), MessageBox.MessageBoxButtons.Ok);
                        } else {
                            VoiceColorRemapping(track, track.VoiceColorNames, track.VoiceColorExp.options, true);
                        }
                    } else if (track.ValidateVoiceColor(out var oldColors, out var newColors)) { // Verify whether remapping is required when the singer is changed
                        VoiceColorRemapping(track, oldColors, newColors);
                    }
                    _ = RemapImportedVocalModesAsync(track);
                }
            } else if (cmd is PhraseRenderStateNotification phraseRenderNotif) {
                if (phraseRenderNotif.Phrase != null) {
                    partsCanvas.HandlePhraseRenderStateEvent(
                        phraseRenderNotif.Part,
                        phraseRenderNotif.Phrase,
                        phraseRenderNotif.Rendered);
                } else {
                    partsCanvas.HandlePhraseRenderStateEvent(
                        phraseRenderNotif.Part,
                        phraseRenderNotif.StartTick,
                        phraseRenderNotif.EndTick,
                        phraseRenderNotif.Rendered);
                }
            } else if (cmd is RebuildPhraseBlocksNotification phraseBlocksNotif) {
                partsCanvas.HandleRebuildPhraseBlocksEvent(phraseBlocksNotif.Part);
            } else if (cmd is TrackChangeSingerCommand changeSingerCommand) {
                partsCanvas.SetAllRenderPhrases(changeSingerCommand.track, false);
            } else if (cmd is MovePartCommand movePartCommand) {
                if (movePartCommand.part is UVoicePart voicePart) {
                    partsCanvas.SetAllRenderPhrases(voicePart, false);
                }
            }
        }
    }
}
