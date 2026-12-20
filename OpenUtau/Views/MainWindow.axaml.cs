using System;
using System.Collections.Generic;
using System.Collections.Immutable;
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
using DynamicData;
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
        private bool closePrepared;

        private bool shouldOpenPartsContextMenu;

        private readonly ReactiveCommand<Core.Doc.PartDoc, RxVoid> PartRenameCommand;
        private readonly ReactiveCommand<Core.Doc.PartDoc, RxVoid> PartGotoFileCommand;
        private readonly ReactiveCommand<Core.Doc.PartDoc, RxVoid> PartReplaceAudioCommand;
        private readonly ReactiveCommand<Core.Doc.PartDoc, RxVoid> PartTranscribeCommand;
        private readonly ReactiveCommand<Core.Doc.PartDoc, RxVoid> PartMergeCommand;
        private readonly ReactiveCommand<Core.Doc.PartDoc, RxVoid> PartSplitCommand;

        public MainWindow() {
            Log.Information("Creating main window.");
            // Set before InitializeComponent, so bindings to the window's view model resolve on first evaluation.
            DataContext = viewModel = new MainWindowViewModel {
                // give the viewmodel a way to prompt/save using the view's existing method
                AskIfSaveAndContinue = AskIfSaveAndContinue,
                AskRecoverHistory = AskRecoverHistory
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

            notificationManager = new WindowNotificationManager(this) {
                Position = NotificationPosition.BottomCenter,
                MaxItems = 3
            };

            PartRenameCommand = ReactiveCommand.Create<Core.Doc.PartDoc>(part => RenamePart(part));
            PartGotoFileCommand = ReactiveCommand.Create<Core.Doc.PartDoc>(part => GotoFile(part));
            PartReplaceAudioCommand = ReactiveCommand.Create<Core.Doc.PartDoc>(part => ReplaceAudio(part));
            PartTranscribeCommand = ReactiveCommand.Create<Core.Doc.PartDoc>(part => Transcribe(part));
            PartMergeCommand = ReactiveCommand.Create<Core.Doc.PartDoc>(part => MergePart(part));
            PartSplitCommand = ReactiveCommand.Create<Core.Doc.PartDoc>(async part => await SplitPart(part));

            AddHandler(DragDrop.DropEvent, OnDrop);

            if (Preferences.Default.MainWindowSize.TryGetPosition(out int x, out int y)) {
                Position = new PixelPoint(x, y);
            }
            WindowState = (WindowState)Preferences.Default.MainWindowSize.State;

            DocManager.Inst.AddSubscriber(this);
            Closed += (_, _) => DocManager.Inst.RemoveSubscriber(this);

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
            var timeSig = DocManager.Inst.ProjectDoc.TimeAxis.TimeSignatures[0];
            var dialog = new TimeSignatureDialog(timeSig.BeatPerBar, timeSig.BeatUnit);
            dialog.OnOk = (beatPerBar, beatUnit) => {
                viewModel.PlaybackViewModel.SetTimeSignature(beatPerBar, beatUnit);
            };
            dialog.ShowDialog(this);
            // Workaround for https://github.com/AvaloniaUI/Avalonia/issues/3986
            args.Pointer.Capture(null);
        }

        void OnEditBpm(object sender, PointerPressedEventArgs args) {
            var dialog = new TypeInDialog();
            dialog.Title = "BPM";
            dialog.SetText(DocManager.Inst.ProjectDoc.TimeAxis.Tempos[0].Bpm.ToString());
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
            var doc = DocManager.Inst.ProjectDoc;
            var dialog = new TypeInDialog {
                Title = "BPM"
            };
            dialog.SetText(doc.TimeAxis.Tempos[0].Bpm.ToString());
            dialog.TextBox.AddHandler(PointerWheelChangedEvent, (s, e) => {
                if (double.TryParse(dialog.TextBox.Text, out double bpm)) {
                    dialog.SetText(HandleBpmScroll(bpm, e).ToString());
                }
            });
            dialog.onFinish = s => {
                if (double.TryParse(s, out double bpm)) {
                    DocManager.Inst.StartUndoGroup("command.project.tempo");
                    DocManager.Inst.ExecuteCmd(new AddTempoChangeCommand(tick, bpm));
                    DocManager.Inst.EndUndoGroup();
                }
            };
            dialog.ShowDialog(this);
        }

        private void DelTempoChange(int tick) {
            DocManager.Inst.StartUndoGroup("command.project.tempo");
            DocManager.Inst.ExecuteCmd(new DelTempoChangeCommand(tick));
            DocManager.Inst.EndUndoGroup();
        }

        void OnMenuRemapTimeaxis(object sender, RoutedEventArgs e) {
            var doc = DocManager.Inst.ProjectDoc;
            var dialog = new TypeInDialog {
                Title = ThemeManager.GetString("menu.project.remaptimeaxis")
            };
            dialog.Height = 200;
            dialog.SetPrompt(ThemeManager.GetString("dialogs.remaptimeaxis.message"));
            dialog.SetText(doc.TimeAxis.Tempos[0].Bpm.ToString());
            dialog.onFinish = s => {
                try {
                    if (double.TryParse(s, out double bpm)) {
                        DocManager.Inst.StartUndoGroup("command.project.tempo");
                        var currentDoc = DocManager.Inst.ProjectDoc;
                        var oldTimeAxis = currentDoc.TimeAxis.CloneTimeAxis();
                        DocManager.Inst.ExecuteCmd(new BpmCommand(bpm));
                        for (int i = 1; i < currentDoc.TimeAxis.Tempos.Length; i++) {
                            DocManager.Inst.ExecuteCmd(new DelTempoChangeCommand(currentDoc.TimeAxis.Tempos[i].Position));
                        }
                        viewModel.RemapTimeAxis(oldTimeAxis, DocManager.Inst.ProjectDoc.TimeAxis.CloneTimeAxis());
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
            var timeSig = DocManager.Inst.ProjectDoc.TimeAxis.TimeSignatureAtBar(bar);
            var dialog = new TimeSignatureDialog(timeSig.BeatPerBar, timeSig.BeatUnit);
            dialog.OnOk = (beatPerBar, beatUnit) => {
                DocManager.Inst.StartUndoGroup("command.project.timesignature");
                DocManager.Inst.ExecuteCmd(new AddTimeSigCommand(bar, dialog.BeatPerBar, dialog.BeatUnit));
                DocManager.Inst.EndUndoGroup();
            };
            dialog.ShowDialog(this);
        }

        private void DelTimeSigChange(int bar) {
            DocManager.Inst.StartUndoGroup("command.project.timesignature");
            DocManager.Inst.ExecuteCmd(new DelTimeSigCommand(bar));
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
                await viewModel.OpenProjectAsync(files);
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
            var doc = DocManager.Inst.ProjectDoc;
            if (string.IsNullOrEmpty(doc.FilePath) || !doc.Saved || !System.IO.File.Exists(doc.FilePath) || !Path.IsPathRooted(doc.FilePath)) {
                MessageBox.Show(
                    this,
                    ThemeManager.GetString("dialogs.export.savefirst"),
                    ThemeManager.GetString("errors.caption"),
                    MessageBox.MessageBoxButtons.Ok);
                return;
            }
            try {
                var fullPath = Path.GetFullPath(doc.FilePath);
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
                    Log.Error($"Failed to get project location from {doc.FilePath}.");
                }
            } catch (Exception e) {
                Log.Error(e, "Failed to open project location.");
                MessageBox.ShowError(this, new MessageCustomizableException("Failed to open project location.", "<translate:errors.failed.openlocation>: project location", e));
            }
        }

        async void OnMenuSave(object sender, RoutedEventArgs args) => await Save();
        public async Task<bool> Save() {
            if (!viewModel.ProjectSaved) {
                return await SaveAs();
            } else {
                if (await viewModel.SaveProjectAsync()) {
                    string message = ThemeManager.GetString("progress.saved");
                    message = string.Format(message, DateTime.Now);
                    DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, message));
                    return true;
                }
                return false;
            }
        }

        async void OnMenuSaveAs(object sender, RoutedEventArgs args) => await SaveAs();
        async Task<bool> SaveAs() {
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.saveas", FilePicker.USTX);
            if (!string.IsNullOrEmpty(file)) {
                return await viewModel.SaveProjectAsync(file);
            }
            return false;
        }

        void OnMenuSaveTemplate(object sender, RoutedEventArgs args) {
            var project = DocManager.Inst.ExportMutableProject();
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
                try {
                    Ustx.Save(file, project.CloneAsTemplate());
                } catch (Exception ex) {
                    var e = new MessageCustomizableException($"Failed to save template: {file}", $"<translate:errors.failed.save>: {file}", ex);
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
                }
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
                bool importTempo = DocManager.Inst.ProjectDoc.Parts.Length == 0;
                if (!importTempo) {
                    var tempoString = string.Join("\n",
                        loadedProjects[0].TimeAxis.Tempos
                            .Select(tempo => $"position: {tempo.Position}, tempo: {tempo.Bpm}")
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
            var doc = DocManager.Inst.ProjectDoc;
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.exportmixdown", FilePicker.WAV);
            if (!string.IsNullOrEmpty(file)) {
                await PlaybackManager.Inst.RenderMixdown(doc, file);
            }
        }

        async void OnMenuExportMixdownRange(object sender, RoutedEventArgs args) {
            var doc = DocManager.Inst.ProjectDoc;
            int startTick = DocManager.Inst.rangeStartTick;
            int endTick = DocManager.Inst.rangeEndTick;
            if (endTick <= startTick) {
                return;
            }
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.exportmixdownrange", FilePicker.WAV);
            if (!string.IsNullOrEmpty(file)) {
                await PlaybackManager.Inst.RenderMixdown(doc, file, startTick, endTick);
            }
        }

        async void OnMenuExportWavRangeTo(object sender, RoutedEventArgs args) {
            var doc = DocManager.Inst.ProjectDoc;
            int startTick = DocManager.Inst.rangeStartTick;
            int endTick = DocManager.Inst.rangeEndTick;
            if (endTick <= startTick) {
                return;
            }
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.exportwavrangeto", FilePicker.WAV);
            if (!string.IsNullOrEmpty(file)) {
                await PlaybackManager.Inst.RenderToFiles(doc, file, startTick, endTick);
            }
        }

        async void OnMenuExportWav(object sender, RoutedEventArgs args) {
            var doc = DocManager.Inst.ProjectDoc;
            if (await WarnToSave(doc.FilePath)) {
                var name = Path.GetFileNameWithoutExtension(doc.FilePath);
                var path = Path.GetDirectoryName(doc.FilePath);
                path = Path.Combine(path!, "Export", $"{name}.wav");
                await PlaybackManager.Inst.RenderToFiles(doc, path);
            }
        }

        async void OnMenuExportWavTo(object sender, RoutedEventArgs args) {
            var doc = DocManager.Inst.ProjectDoc;
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.exportwavto", FilePicker.WAV);
            if (!string.IsNullOrEmpty(file)) {
                await PlaybackManager.Inst.RenderToFiles(doc, file);
            }
        }

        async void OnMenuExportDsTo(object sender, RoutedEventArgs e) {
            var doc = DocManager.Inst.ProjectDoc;
            var workGraph = Core.Execution.AppSession.Current.WorkGraph;
            bool allRendered = doc.Parts
                .OfType<Core.Doc.VoicePartDoc>()
                .All(part => {
                    if (!workGraph.TryGetRenderPhrases(part.Id, out var phrases) || phrases.IsDefaultOrEmpty) {
                        return false;
                    }
                    return phrases.All(phrase => {
                        var hashStr = $"{phrase.hash:x16}";
                        return Directory.EnumerateFiles(
                            PathManager.Inst.CachePath, $"*{hashStr}*.wav").Any();
                    });
                });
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
                for (var i = 0; i < doc.Parts.Length; i++) {
                    if (doc.Parts[i] is Core.Doc.VoicePartDoc voicePart) {
                        var phrases = workGraph.TryGetRenderPhrases(voicePart.Id, out var live)
                            ? (IEnumerable<Core.Render.RenderPhrase>)live
                            : Array.Empty<Core.Render.RenderPhrase>();
                        var savePath = PathManager.Inst.GetPartSavePath(file, voicePart.Name, i)[..^4] + ".ds";
                        DiffSingerScript.SavePart(phrases, savePath, options);
                        DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"{savePath}."));
                    }
                }
            }
        }

        async void OnMenuExportUst(object sender, RoutedEventArgs e) {
            var project = DocManager.Inst.ExportMutableProject();
            if (await WarnToSave(project.FilePath)) {
                var name = Path.GetFileNameWithoutExtension(project.FilePath);
                var path = Path.GetDirectoryName(project.FilePath);
                path = Path.Combine(path!, "Export", $"{name}.ust");
                for (var i = 0; i < project.parts.Count; i++) {
                    var part = project.parts[i];
                    if (part is UVoicePart voicePart) {
                        var savePath = PathManager.Inst.GetPartSavePath(path, voicePart.DisplayName, i);
                        Ust.SavePart(project, voicePart, savePath,
                            Ust.CollectPhonemes(DocManager.Inst.ProjectDoc, voicePart.Id));
                        DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"{savePath}."));
                    }
                }
            }
        }

        async void OnMenuExportUstTo(object sender, RoutedEventArgs e) {
            var project = DocManager.Inst.ExportMutableProject();
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.exportustto", FilePicker.UST);
            if (!string.IsNullOrEmpty(file)) {
                for (var i = 0; i < project.parts.Count; i++) {
                    var part = project.parts[i];
                    if (part is UVoicePart voicePart) {
                        var savePath = PathManager.Inst.GetPartSavePath(file, voicePart.DisplayName, i);
                        Ust.SavePart(project, voicePart, savePath,
                            Ust.CollectPhonemes(DocManager.Inst.ProjectDoc, voicePart.Id));
                        DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"{savePath}."));
                    }
                }
            }
        }

        async void OnMenuExportMidi(object sender, RoutedEventArgs e) {
            var project = DocManager.Inst.ExportMutableProject();
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.exportmidi", FilePicker.MIDI);
            if (!string.IsNullOrEmpty(file)) {
                MidiWriter.Save(file, project);
            }
        }

        async void OnMenuExportSvp(object sender, RoutedEventArgs e) {
            var project = DocManager.Inst.ExportMutableProject();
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
            var project = DocManager.Inst.ExportMutableProject();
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
            var project = DocManager.Inst.ExportMutableProject();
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

        private async Task<bool> WarnToSave(string? filePath) {
            if (string.IsNullOrEmpty(filePath)) {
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
        public USinger? TrackSingerIfFound(Core.Doc.TrackDoc track) {
            if (track.SingerId is { Length: > 0 } singerId &&
                SingerManager.Inst.Singers.TryGetValue(singerId, out var singer) &&
                singer.Found) {
                return singer;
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
                    var doc = DocManager.Inst.ProjectDoc;
                    var selectedPartId = viewModel.TracksViewModel.SelectedPartIds.FirstOrDefault();
                    if (selectedPartId != Guid.Empty &&
                        doc.TryGetPart(selectedPartId, out var selectedPartDoc) &&
                        doc.GetTrackByNo(selectedPartDoc.TrackNo) is { } selectedTrack) {
                        singer = TrackSingerIfFound(selectedTrack);
                    }
                    if (singer == null && doc.Tracks.Length > 0) {
                        singer = TrackSingerIfFound(doc.Tracks[0]);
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
                        var docParts = DocManager.Inst.ProjectDoc.Parts;
                        if (docParts.Length > 0) {
                            int endTick = docParts.Max(part => part.End);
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
                        var doc = DocManager.Inst.ProjectDoc;
                        var tracks = doc.Tracks;
                        var trackNos = viewModel.TracksViewModel.SelectedPartIds
                            .Select(id => doc.TryGetPart(id, out var p) ? p.TrackNo : -1)
                            .Where(n => n >= 0 && n < tracks.Length)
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
                        var doc = DocManager.Inst.ProjectDoc;
                        var tracks = doc.Tracks;
                        var trackNos = viewModel.TracksViewModel.SelectedPartIds
                            .Select(id => doc.TryGetPart(id, out var p) ? p.TrackNo : -1)
                            .Where(n => n >= 0 && n < tracks.Length)
                            .Distinct()
                            .ToList();
                        if (trackNos.Count > 0) {
                            bool allMuted = trackNos.All(n => tracks[n].Mute);
                            DocManager.Inst.StartUndoGroup("command.track.mute");
                            foreach (int trackNo in trackNos) {
                                if (allMuted || !tracks[trackNo].Mute) {
                                    MessageBus.Current.SendMessage(new TracksMuteEvent(trackNo, false));
                                }
                            }
                            DocManager.Inst.EndUndoGroup();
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
                            await viewModel.OpenProjectAsync(projectFiles);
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
                            bool importTempo = DocManager.Inst.ProjectDoc.Parts.Length == 0;
                            if (!importTempo) {
                                var tempoString = string.Join("\n",
                                    loadedProjects[0].TimeAxis.Tempos
                                        .Select(tempo => $"position: {tempo.Position}, tempo: {tempo.Bpm}")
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
                if (audioFiles.Length > 0 && projectFiles.Length == 0 && viewModel.Page == 0) {
                    viewModel.NewProject();
                }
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
                    var partId = viewModel.TracksViewModel.MaybeAddPart(point.Position);
                    if (partId is Guid addedPartId) {
                        partEditState = new PartMoveEditState(control, viewModel, addedPartId);
                        Cursor = ViewConstants.cursorSizeAll;
                    }
                } else {
                    // Clicked on a part
                    bool fadein = false;
                    bool fadeout = false;
                    if (hitPartControl.IsWavePart && point.Position.Y < hitPartControl.Bounds.Top + 6) {
                        var fadePos = hitPartControl.Bounds.Left + hitPartControl.FadeIn;
                        fadein = fadePos < point.Position.X && point.Position.X < fadePos + 6;
                        fadePos = hitPartControl.Bounds.Left + hitPartControl.FadeOut;
                        fadeout = fadePos - 6 < point.Position.X && point.Position.X < fadePos;
                    }
                    bool skip = point.Position.X < hitPartControl.Bounds.Left + ViewConstants.ResizeMargin;
                    bool trim = point.Position.X > hitPartControl.Bounds.Right - ViewConstants.ResizeMargin;
                    if (!DocManager.Inst.ProjectDoc.TryGetPart(hitPartControl.PartId, out var hitPart)) {
                        return;
                    }
                    if (fadein && hitPart is Core.Doc.WavePartDoc) {
                        partEditState = new PartFadeInState(control, viewModel, hitPart.Id);
                        Cursor = ViewConstants.cursorSizeWE;
                    } else if (fadeout && hitPart is Core.Doc.WavePartDoc) {
                        partEditState = new PartFadeOutState(control, viewModel, hitPart.Id);
                        Cursor = ViewConstants.cursorSizeWE;
                    } else if (skip) {
                        partEditState = new PartResizeEditState(control, viewModel, hitPart.Id, true);
                        Cursor = ViewConstants.cursorSizeWE;
                    } else if (trim) {
                        partEditState = new PartResizeEditState(control, viewModel, hitPart.Id);
                        Cursor = ViewConstants.cursorSizeWE;
                    } else {
                        partEditState = new PartMoveEditState(control, viewModel, hitPart.Id);
                        Cursor = ViewConstants.cursorSizeAll;
                    }
                }
            } else if (point.Properties.IsRightButtonPressed) {
                if (hitPartControl != null) {
                    var doc = DocManager.Inst.ProjectDoc;
                    if (!doc.TryGetPart(hitPartControl.PartId, out var hitPart)) {
                        return;
                    }
                    if (!viewModel.TracksViewModel.SelectedPartIds.Contains(hitPart.Id)) {
                        viewModel.TracksViewModel.DeselectParts();
                        viewModel.TracksViewModel.SelectPart(hitPart.Id);
                    }
                    if (PartsContextMenu != null && viewModel.TracksViewModel.SelectedPartIds.Count > 0) {
                        var menuArgs = new PartsContextMenuArgs {
                            Part = hitPart,
                            PartDeleteCommand = viewModel.PartDeleteCommand,
                            PartGotoFileCommand = PartGotoFileCommand,
                            PartReplaceAudioCommand = PartReplaceAudioCommand,
                            PartRenameCommand = PartRenameCommand,
                            PartTranscribeCommand = PartTranscribeCommand,
                            PartMergeCommand = PartMergeCommand,
                            PartSplitCommand = PartSplitCommand
                        };
                        if (hitPart is Core.Doc.VoicePartDoc voicePart) {
                            menuArgs.PartApplyPitchMenuItems = doc.Parts
                                .OfType<Core.Doc.WavePartDoc>()
                                .OrderBy(p => p.TrackNo)
                                .ThenBy(p => p.Position)
                                .Select(p => {
                                    var trackName = doc.GetTrackByNo(p.TrackNo)?.TrackName ?? string.Empty;
                                    var displayName = Core.Execution.AppSession.Current.WorkGraph.TryGetWaveData(p.Id, out var wd) && wd?.Missing == true
                                        ? $"[Missing] {p.Name}"
                                        : p.Name;
                                    return new MenuItemViewModel {
                                        Header = $"{trackName} - {displayName}",
                                        Command = ReactiveCommand.CreateFromTask(async () => await ApplyPitchFrom(voicePart.Id, p.Id))
                                    };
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
                if (hitPartControl.IsWavePart && point.Position.Y < hitPartControl.Bounds.Top + 6) {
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
            if (hitPartControl?.IsVoicePart == true) {
                if (!DocManager.Inst.ProjectDoc.TryGetVoicePart(hitPartControl.PartId, out _)) {
                    return;
                }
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
                DocManager.Inst.ExecuteCmd(new LoadPartNotification(hitPartControl.PartId, tick));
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

        private static async Task<Core.WorkGraph.WavePartData?> LoadWaveDataAsync(Core.Doc.WavePartDoc wpDoc, CancellationToken ct) {
            var session = Core.Execution.AppSession.Current;
            if (session.WorkGraph.TryGetWaveData(wpDoc.Id, out var waveData) && !waveData.Missing && !waveData.Samples.IsEmpty) {
                return waveData;
            }
            var loaded = await session.Lanes.RunAsync(Core.WorkGraph.WaveLoadWorkUnit.Shared, wpDoc, ct);
            if (loaded.Missing || loaded.Samples.IsEmpty) {
                return null;
            }
            session.WorkGraph.PublishWaveData(loaded);
            return loaded;
        }

        async Task ApplyPitchFrom(Guid targetId, Guid sourceId) {
            if (!RmvpeTranscriber.IsInstalled()) {
                await MessageBox.Show(
                    this,
                    ThemeManager.GetString("dialogs.transcribe.rmvpe.notfound"),
                    ThemeManager.GetString("errors.caption"),
                    MessageBox.MessageBoxButtons.Ok);
                return;
            }
            var doc = DocManager.Inst.ProjectDoc;
            if (!doc.TryGetPart(targetId, out var targetPart) || targetPart is not Core.Doc.VoicePartDoc target ||
                !doc.TryGetPart(sourceId, out var sourcePart) || sourcePart is not Core.Doc.WavePartDoc source) {
                return;
            }
            if (!doc.TryGetExpression(Ustx.PITD, out _)) {
                await MessageBox.Show(
                    this,
                    $"Expression '{Ustx.PITD}' not found.",
                    ThemeManager.GetString("errors.caption"),
                    MessageBox.MessageBoxButtons.Ok);
                return;
            }
            if (target.Notes.Length == 0) {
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
                msgbox = MessageBox.ShowModal(this, $"{text} {source.Name}", text);
                closedHandler = (_, __) => {
                    cancelled = true;
                    cts.Cancel();
                };
                msgbox.Closed += closedHandler;

                var waveData = await LoadWaveDataAsync(source, cts.Token);
                if (waveData == null || cancelled) {
                    return;
                }

                double srcStartMs = doc.TimeAxis.TickPosToMsPos(source.Position);
                double srcSkipMs = source.GetSkipMs(doc);
                double targetStartMs = doc.TimeAxis.TickPosToMsPos(target.Position);
                double targetEndMs = doc.TimeAxis.TickPosToMsPos(target.End);
                double targetDurMs = targetEndMs - targetStartMs;
                double fileDurationMs = source.FileDurationMs > 0
                    ? source.FileDurationMs
                    : (waveData.Channels > 0 && waveData.SampleRate > 0
                        ? waveData.Samples.Length / (double)(waveData.Channels * waveData.SampleRate) * 1000.0
                        : 0);

                double startSrcFileMs = Math.Max(0, targetStartMs - srcStartMs + srcSkipMs - 1000);
                double endSrcFileMs = Math.Min(fileDurationMs, targetEndMs - srcStartMs + srcSkipMs + 1000);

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
                        return rmvpe.Infer(waveData, startSrcFileMs, endSrcFileMs);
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
                        var currentDoc = DocManager.Inst.ProjectDoc;
                        if (currentDoc.TryGetPart(targetId, out var latestPart) && latestPart is Core.Doc.VoicePartDoc latestTarget) {
                            var pitdCurve = targetResult.BuildPitchCurveDoc(currentDoc, latestTarget);
                            if (pitdCurve != null) {
                                DocManager.Inst.ExecuteDocEdit(
                                    d => Core.Doc.ProjectDocReducers.UpdateVoicePart(d, targetId, vp => vp.WithCurve(pitdCurve)),
                                    nameKey: "context.part.applypitch",
                                    validateOptions: new ValidateOptions {
                                        SkipTiming = true,
                                        PartId = targetId,
                                        SkipPhonemizer = true,
                                        SkipPhoneme = true,
                                    });
                            }
                        }
                    }
                }
            } catch (OperationCanceledException) when (cancelled) {
                return;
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

        void RenamePart(Core.Doc.PartDoc part) {
            var dialog = new TypeInDialog();
            dialog.Title = ThemeManager.GetString("context.part.rename");
            dialog.SetText(part.Name);
            dialog.onFinish = name => {
                if (!string.IsNullOrWhiteSpace(name) && name != part.Name) {
                    DocManager.Inst.StartUndoGroup("command.part.edit");
                    DocManager.Inst.ExecuteCmd(new RenamePartCommand(part.Id, name));
                    DocManager.Inst.EndUndoGroup();
                }
            };
            dialog.ShowDialog(this);
        }

        void GotoFile(Core.Doc.PartDoc part) {
            //View the location of the audio file in explorer if the part is a wave part
            if (part is Core.Doc.WavePartDoc wavePart && !string.IsNullOrEmpty(wavePart.FilePath)) {
                try {
                    OS.GotoFile(wavePart.FilePath);
                } catch (Exception e) {
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
                }
            }
        }

        async void ReplaceAudio(Core.Doc.PartDoc part) {
            var file = await FilePicker.OpenFileAboutProject(
                this, "context.part.replaceaudio", FilePicker.AudioFiles);
            if (file == null) {
                return;
            }
            var wavePartDoc = Core.Doc.WavePartDoc.FromFile(DocManager.Inst.ProjectDoc, file, part.TrackNo, part.Position);
            DocManager.Inst.StartUndoGroup("command.import.audio");
            DocManager.Inst.ExecuteCmd(new ReplacePartCommand(part.Id, wavePartDoc));
            DocManager.Inst.EndUndoGroup();
        }

        async void Transcribe(Core.Doc.PartDoc part) {
            //Convert audio to notes
            if (part is Core.Doc.WavePartDoc wpDoc) {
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
                    string pitchText = ThemeManager.GetString("context.part.extractingpitch");
                    msgbox = MessageBox.ShowModal(this, $"{midiText} {part.Name}", midiText);
                    closedHandler = (_, __) => {
                        cts.Cancel();
                    };
                    msgbox.Closed += closedHandler;
                    Core.WorkGraph.WavePartData? waveData;
                    try {
                        waveData = await LoadWaveDataAsync(wpDoc, cts.Token);
                    } catch (OperationCanceledException) when (cts.Token.IsCancellationRequested) {
                        return;
                    }
                    if (waveData == null || cts.Token.IsCancellationRequested) {
                        return;
                    }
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
                            await RunTranscribe(wpDoc, waveData, transcribeVm, cts, confirmLongChunk, midiText, pitchText, part.Name, msgbox);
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
                        Log.Error(lastError, $"Failed to transcribe part {part.Name}");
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
        async Task RunTranscribe(Core.Doc.WavePartDoc wavePart, Core.WorkGraph.WavePartData waveData,
                TranscribeViewModel transcribeVm, CancellationTokenSource cts,
                Func<bool> confirmLongChunk, string midiText, string pitchText, string partName, MessageBox? msgbox) {
            var docSnapshot = DocManager.Inst.ProjectDoc;
            Core.Doc.VoicePartDoc? voicePart;
            if (transcribeVm.SelectedAlgorithm == TranscribeAlgorithm.SOME) {
                voicePart = await Task.Run(() => {
                    using (var some = new Some()) {
                        using (cts.Token.Register(() => some.Interrupt())) {
                            if (cts.Token.IsCancellationRequested) {
                                return null;
                            }
                            return some.Transcribe(docSnapshot, wavePart, waveData,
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
                            return game.Transcribe(docSnapshot, wavePart, waveData,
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
                        return rmvpe.Infer(waveData);
                    }
                });
            }
            if (voicePart != null) {
                var currentDoc = DocManager.Inst.ProjectDoc;
                int trackNo = currentDoc.Tracks.Length;
                var track = Core.Doc.TrackDoc.CreateDefault(currentDoc, trackNo);
                var nextPart = voicePart with { TrackNo = trackNo };
                if (rmvpeResult != null) {
                    var wavePosMs = currentDoc.TimeAxis.TickPosToMsPos(wavePart.Position);
                    var voicePosMs = currentDoc.TimeAxis.TickPosToMsPos(nextPart.Position);
                    var skipMs = wavePart.GetSkipMs(currentDoc);
                    var pitdCurve = rmvpeResult.BuildPitchCurveDoc(currentDoc, nextPart, wavePosMs - voicePosMs - skipMs);
                    if (pitdCurve != null) {
                        nextPart = nextPart.WithCurve(pitdCurve);
                    }
                }
                DocManager.Inst.StartUndoGroup("command.part.transcribe");
                DocManager.Inst.ExecuteCmd(new AddTrackCommand(track, trackNo));
                DocManager.Inst.ExecuteCmd(new AddPartCommand(nextPart));
                DocManager.Inst.EndUndoGroup();
            }
        }

        public void OnWelcomeRecovery(object sender, RoutedEventArgs args) {
            string path = viewModel.RecoveryPath;
            try {
                if (viewModel.RecoverProject(path)) {
                    viewModel.Page = 1;
                }
            } catch (Exception e) {
                Log.Error(e, $"Failed to recover project {path}");
                _ = MessageBox.ShowError(this, new MessageCustomizableException(
                    $"Failed to recover project {path}",
                    $"<translate:errors.failed.openfile>:\n{path}",
                    e));
            }
        }

        void MergePart(Core.Doc.PartDoc part) {
            var doc = DocManager.Inst.ProjectDoc;
            var selectedIds = viewModel.TracksViewModel.SelectedPartIds;
            var selectedParts = doc.Parts.Where(p => selectedIds.Contains(p.Id)).ToList();
            if (!selectedParts.All(p => p.TrackNo == part.TrackNo)) {
                _ = MessageBox.Show(
                    this,
                    ThemeManager.GetString("dialogs.merge.multitracks"),
                    ThemeManager.GetString("dialogs.merge.caption"),
                    MessageBox.MessageBoxButtons.Ok);
                return;
            }
            if (selectedParts.Count <= 1) { return; }
            var voiceParts = new List<Core.Doc.VoicePartDoc>(selectedParts.Count);
            foreach (var p in selectedParts) {
                if (p is Core.Doc.VoicePartDoc vp) {
                    voiceParts.Add(vp);
                } else {
                    return;
                }
            }
            static System.Collections.Immutable.ImmutableArray<Core.Doc.CurveDoc> MergeCurves(
                System.Collections.Immutable.ImmutableArray<Core.Doc.CurveDoc> left,
                System.Collections.Immutable.ImmutableArray<Core.Doc.CurveDoc> right,
                int deltaPos) {
                var byAbbr = new Dictionary<string, (List<int> Xs, List<int> Ys)>();
                foreach (var c in left) {
                    byAbbr[c.Abbr] = (c.Xs.ToList(), c.Ys.ToList());
                }
                foreach (var c in right) {
                    if (!byAbbr.TryGetValue(c.Abbr, out var existing)) {
                        byAbbr[c.Abbr] = (c.Xs.Select(x => x + deltaPos).ToList(), c.Ys.ToList());
                    } else {
                        for (int i = 0; i < c.Xs.Length; i++) {
                            int x = c.Xs[i] + deltaPos;
                            int idx = existing.Xs.BinarySearch(x);
                            if (idx >= 0) {
                                existing.Ys[idx] = c.Ys[i];
                            } else {
                                idx = ~idx;
                                existing.Xs.Insert(idx, x);
                                existing.Ys.Insert(idx, c.Ys[i]);
                            }
                        }
                    }
                }
                return byAbbr.Select(kv => new Core.Doc.CurveDoc(
                    kv.Key,
                    System.Collections.Immutable.ImmutableArray.CreateRange(kv.Value.Xs),
                    System.Collections.Immutable.ImmutableArray.CreateRange(kv.Value.Ys))).ToImmutableArray();
            }
            var mergedPart = voiceParts.Aggregate((merging, nextup) => {
                string newComment = merging.Comment + nextup.Comment;
                var (leftPart, rightPart) = (merging.Position < nextup.Position) ? (merging, nextup) : (nextup, merging);
                int newPosition = leftPart.Position;
                int newDuration = Math.Max(leftPart.End, rightPart.End) - newPosition;
                int deltaPos = rightPart.Position - leftPart.Position;
                var mergedNotes = leftPart.Notes
                    .Concat(rightPart.Notes.Select(n => n with { Id = Guid.NewGuid(), Position = n.Position + deltaPos }))
                    .OrderBy(n => n.Position)
                    .ThenBy(n => n.Tone)
                    .ToImmutableArray();
                var mergedCurves = MergeCurves(leftPart.Curves, rightPart.Curves, deltaPos);
                return new Core.Doc.VoicePartDoc(
                    Id: Guid.NewGuid(),
                    Name: part.Name,
                    Comment: newComment,
                    TrackNo: part.TrackNo,
                    Position: newPosition,
                    Duration: newDuration,
                    Notes: mergedNotes,
                    Curves: mergedCurves,
                    MaskedCurves: leftPart.MaskedCurves);
            });
            DocManager.Inst.StartUndoGroup("command.part.edit");
            for (int i = selectedParts.Count - 1; i >= 0; i--) {
                DocManager.Inst.ExecuteCmd(new RemovePartCommand(selectedParts[i].Id));
            }
            DocManager.Inst.ExecuteCmd(new AddPartCommand(mergedPart));
            DocManager.Inst.EndUndoGroup();
        }
        async Task SplitPart(Core.Doc.PartDoc part) {
            int tick = DocManager.Inst.playPosTick;
            if (part.Position >= tick || part.End <= tick) return;
            if (part is not Core.Doc.VoicePartDoc vp) return;
            var notesInTheWay = vp.Notes.Where(n => (n.Position < tick - vp.Position) && (n.End > tick - vp.Position)).ToList();
            if (notesInTheWay.Count > 0) {
                var res = await MessageBox.Show(
                    this,
                    ThemeManager.GetString("dialogs.splitpart.intheway"),
                    ThemeManager.GetString("dialogs.splitpart.caption"),
                    MessageBox.MessageBoxButtons.YesNo);
                if (res == MessageBox.MessageBoxResult.No) { return; }
                do {
                    tick = vp.Position + notesInTheWay.Max(n => n.End);
                    notesInTheWay = vp.Notes.Where(n => (n.Position < tick - vp.Position) && (n.End > tick - vp.Position)).ToList();
                } while (notesInTheWay.Count > 0);
            }

            static System.Collections.Immutable.ImmutableArray<Core.Doc.NoteDoc> GetNotes(
                System.Collections.Immutable.ImmutableArray<Core.Doc.NoteDoc> notes, int relTick, bool after) => after
                ? notes.Where(n => n.Position >= relTick).Select(n => n with { Id = Guid.NewGuid(), Position = n.Position - relTick }).ToImmutableArray()
                : notes.Where(n => n.Position < relTick).Select(n => n with { Id = Guid.NewGuid() }).ToImmutableArray();

            static System.Collections.Immutable.ImmutableArray<Core.Doc.CurveDoc> GetCurves(
                System.Collections.Immutable.ImmutableArray<Core.Doc.CurveDoc> curves, int relTick, bool after) =>
                curves.Select(c => {
                    var xs = System.Collections.Immutable.ImmutableArray.CreateBuilder<int>();
                    var ys = System.Collections.Immutable.ImmutableArray.CreateBuilder<int>();
                    for (int i = 0; i < c.Xs.Length; i++) {
                        if (after ? c.Xs[i] >= relTick : c.Xs[i] < relTick) {
                            xs.Add(after ? c.Xs[i] - relTick : c.Xs[i]);
                            ys.Add(c.Ys[i]);
                        }
                    }
                    return new Core.Doc.CurveDoc(c.Abbr, xs.ToImmutable(), ys.ToImmutable());
                }).ToImmutableArray();

            int splitRel = tick - vp.Position;
            var firstPart = new Core.Doc.VoicePartDoc(
                Id: Guid.NewGuid(),
                Name: vp.Name + "-1",
                Comment: vp.Comment,
                TrackNo: vp.TrackNo,
                Position: vp.Position,
                Duration: tick - vp.Position,
                Notes: GetNotes(vp.Notes, splitRel, after: false),
                Curves: GetCurves(vp.Curves, splitRel, after: false),
                MaskedCurves: System.Collections.Immutable.ImmutableArray<Core.Doc.MaskedCurveDoc>.Empty);
            var secondPart = new Core.Doc.VoicePartDoc(
                Id: Guid.NewGuid(),
                Name: vp.Name + "-2",
                Comment: vp.Comment,
                TrackNo: vp.TrackNo,
                Position: tick,
                Duration: vp.End - tick,
                Notes: GetNotes(vp.Notes, splitRel, after: true),
                Curves: GetCurves(vp.Curves, splitRel, after: true),
                MaskedCurves: System.Collections.Immutable.ImmutableArray<Core.Doc.MaskedCurveDoc>.Empty);

            DocManager.Inst.StartUndoGroup();
            DocManager.Inst.ExecuteCmd(new RemovePartCommand(vp.Id));
            DocManager.Inst.ExecuteCmd(new AddPartCommand(firstPart));
            DocManager.Inst.ExecuteCmd(new AddPartCommand(secondPart));
            DocManager.Inst.EndUndoGroup();
        }
        public async void OnWelcomeRecent(object sender, PointerPressedEventArgs args) {
            if (sender is StackPanel panel &&
                panel.DataContext is RecentFileInfo fileInfo) {
                if (!DocManager.Inst.ChangesSaved && !await AskIfSaveAndContinue()) {
                    return;
                }
                await viewModel.OpenRecentAsync(fileInfo.PathName);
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

        private static bool TryValidateTrackVoiceColor(Core.Doc.TrackDoc trackDoc, out string[] oldColors, out string[] newColors) {
            oldColors = trackDoc.VoiceColorNames.Length > 0 ? trackDoc.VoiceColorNames.ToArray() : new[] { "" };
            newColors = oldColors;
            var singer = !string.IsNullOrEmpty(trackDoc.SingerId) ? SingerManager.Inst.GetSinger(trackDoc.SingerId) : null;
            if (singer == null || !singer.Found) {
                return false;
            }
            singer.EnsureLoaded();
            if (!singer.Loaded) {
                return false;
            }
            var colors = singer.Subbanks.Select(s => s.Color).Distinct().OrderBy(c => c).ToArray();
            if (colors.Length == 0) {
                return false;
            }
            newColors = colors;
            bool changed = oldColors.Length != newColors.Length ||
                !oldColors.SequenceEqual(newColors);
            if (changed) {
                var nextNames = System.Collections.Immutable.ImmutableArray.Create(newColors);
                DocManager.Inst.ApplyTransientDocEdit(
                    d => Core.Doc.ProjectDocReducers.UpdateTrack(d, trackDoc.Id, t => t with { VoiceColorNames = nextNames }),
                    notify: false);
            }
            return changed && oldColors.Length > 1;
        }

        /// <summary>
        /// Remaps voice colors, and imported DiffSinger vocal modes, of every track after an import
        /// or after a singer change.
        /// </summary>
        async void ValidateTracksVoiceColor() {
            DocManager.Inst.StartUndoGroup("command.track.remapvc");
            try {
                var tracks = DocManager.Inst.ProjectDoc.Tracks;
                for (int i = 0; i < tracks.Length; i++) {
                    var track = tracks[i];
                    await RemapLegacyXsyAndClryAsync(track);
                    if (TryValidateTrackVoiceColor(track, out var oldColors, out var newColors)) {
                        await VoiceColorRemappingAsync(track, oldColors, newColors);
                    }
                    await RemapImportedVocalModesAsync(track);
                }

                CleanupLegacyExpressions();
            } finally {
                // Must close the group even if a remapping dialog or an import threw, otherwise
                // the undo stack stays inside a group nobody ends.
                DocManager.Inst.EndUndoGroup();
            }
        }

        async Task RemapLegacyXsyAndClryAsync(Core.Doc.TrackDoc track) {
            var doc = DocManager.Inst.ProjectDoc;
            var voiceParts = doc.Parts
                .OfType<Core.Doc.VoicePartDoc>()
                .Where(p => p.TrackNo == track.TrackNo)
                .ToList();

            // Fast-path exit if this track contains no legacy curves or parameters
            bool hasLegacyParams = voiceParts.Any(p =>
                p.Curves.Any(c => c.Abbr == "xsy") ||
                p.Notes.Any(n => n.PhonemeExpressions.Any(e => e.Abbr == "clry")));

            if (!hasLegacyParams) {
                return;
            }

            // 1. Get the authoritative unique colors exactly as GetSuggestedExpressions does
            var uniqueColors = new List<string>();
            var singer = !string.IsNullOrEmpty(track.SingerId) ? SingerManager.Inst.GetSinger(track.SingerId) : null;
            if (singer != null) {
                singer.EnsureLoaded();
                if (singer.Loaded && singer.Subbanks != null) {
                    uniqueColors = singer.Subbanks
                        .Select(s => s.Color)
                        .Where(c => !string.IsNullOrEmpty(c))
                        .Distinct()
                        .ToList();
                }
            }

            // 2. Identify the source color list that 'clry' was indexed against
            string[] sourceOptions = track.VoiceColorNames.Length > 0
                ? track.VoiceColorNames.ToArray()
                : Array.Empty<string>();
            if (sourceOptions.Length == 0
                && doc.TryGetExpression("clry", out var clryDesc)
                && clryDesc.Options.Length > 0) {
                sourceOptions = clryDesc.Options.ToArray();
            }

            // 3. Build a lookup: raw clry int -> target curve index (cl01, cl02, etc.)
            var rawToTargetIndexMap = new Dictionary<int, int>();

            int ResolveTargetIndex(int rawIdx) {
                if (rawToTargetIndexMap.TryGetValue(rawIdx, out int cached)) {
                    return cached;
                }

                int targetIdx = -1;

                if (rawIdx >= 0 && rawIdx < sourceOptions.Length && !string.IsNullOrEmpty(sourceOptions[rawIdx])) {
                    string colorName = sourceOptions[rawIdx];
                    int match = uniqueColors.FindIndex(c => string.Equals(c, colorName, StringComparison.OrdinalIgnoreCase));
                    if (match >= 0) {
                        targetIdx = match + 1;
                    }
                }

                if (targetIdx == -1 && rawIdx > 0 && rawIdx <= uniqueColors.Count) {
                    targetIdx = rawIdx;
                }

                rawToTargetIndexMap[rawIdx] = targetIdx;
                return targetIdx;
            }

            var targetDescriptors = new Dictionary<int, Core.Doc.ExpressionDescriptorDoc>();
            var newDescriptors = new List<Core.Doc.ExpressionDescriptorDoc>();
            for (int i = 0; i < uniqueColors.Count; i++) {
                int colorIdx = i + 1;
                string colorName = uniqueColors[i];
                string abbr = $"cl{colorIdx:D2}";

                if (!doc.TryGetExpression(abbr, out var desc)) {
                    desc = new Core.Doc.ExpressionDescriptorDoc(
                        Name: $"voice color {colorIdx:D2} {colorName}",
                        Abbr: abbr,
                        Type: UExpressionType.MorphingCurve,
                        Min: 0,
                        Max: 100,
                        DefaultValue: 0,
                        CustomDefaultValue: 0,
                        IsFlag: false,
                        Flag: string.Empty,
                        Options: ImmutableArray<string>.Empty,
                        SkipOutputIfDefault: false);
                    newDescriptors.Add(desc);
                }
                targetDescriptors[colorIdx] = desc;
            }

            // Offload point zipping and curve segmentation
            var processedParts = await Task.Run(() => {
                var results = new List<(Guid PartId, Dictionary<int, (List<int> Xs, List<int> Ys)> ColorData)>();
                const int DefaultCrossfadeTicks = 120; // ~60-80ms at 120 BPM

                foreach (var part in voiceParts) {
                    var xsyCurve = part.FindCurve("xsy");
                    if (xsyCurve == null || xsyCurve.IsEmpty || part.Notes.Length == 0) {
                        results.Add((part.Id, new Dictionary<int, (List<int>, List<int>)>()));
                        continue;
                    }

                    var noteList = part.Notes.OrderBy(n => n.Position).ToList();
                    var noteSegments = new List<(int startTick, int endTick, int targetColorIndex)>();

                    for (int i = 0; i < noteList.Count; i++) {
                        var note = noteList[i];
                        var clryExp = note.PhonemeExpressions.FirstOrDefault(e => e.Abbr == "clry");
                        int rawIdx = clryExp.Abbr == "clry" ? (int)clryExp.Value : 0;
                        int targetIdx = ResolveTargetIndex(rawIdx);
                        noteSegments.Add((note.Position, note.End, targetIdx));
                    }

                    var rawPoints = xsyCurve.Xs
                        .Zip(xsyCurve.Ys, (x, y) => (x, y))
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
                        if (cur.targetColorIndex <= 0) {
                            continue;
                        }

                        int prevColor = (i > 0) ? noteSegments[i - 1].targetColorIndex : -1;
                        int nextColor = (i < noteSegments.Count - 1) ? noteSegments[i + 1].targetColorIndex : -1;

                        int gapFromPrev = (i > 0) ? cur.startTick - noteSegments[i - 1].endTick : int.MaxValue;
                        int gapToNext = (i < noteSegments.Count - 1) ? noteSegments[i + 1].startTick - cur.endTick : int.MaxValue;

                        const int MinGapTicks = 15; // ignore tiny quantization gaps
                        bool shouldFadeIn = (prevColor != cur.targetColorIndex) || gapFromPrev > MinGapTicks;
                        bool shouldFadeOut = (nextColor != cur.targetColorIndex) || gapToNext > MinGapTicks;

                        int fadeLen = Math.Min(DefaultCrossfadeTicks, Math.Max(20, (cur.endTick - cur.startTick) / 3));

                        int fadeInStart = cur.startTick;
                        int fadeInEnd = cur.startTick;
                        if (shouldFadeIn) {
                            if (i > 0 && gapFromPrev < DefaultCrossfadeTicks) {
                                fadeInStart = (noteSegments[i - 1].endTick + cur.startTick) / 2 - fadeLen / 2;
                                fadeInEnd = fadeInStart + fadeLen;
                            } else {
                                fadeInStart = Math.Max(0, cur.startTick - fadeLen / 2);
                                fadeInEnd = cur.startTick;
                            }
                        }

                        int fadeOutStart = cur.endTick;
                        int fadeOutEnd = cur.endTick;
                        if (shouldFadeOut) {
                            if (i < noteSegments.Count - 1 && gapToNext < DefaultCrossfadeTicks) {
                                fadeOutStart = (cur.endTick + noteSegments[i + 1].startTick) / 2 - fadeLen / 2;
                                fadeOutEnd = fadeOutStart + fadeLen;
                            } else {
                                fadeOutStart = cur.endTick;
                                fadeOutEnd = cur.endTick + fadeLen / 2;
                            }
                        }

                        if (shouldFadeIn) {
                            AddPoint(cur.targetColorIndex, fadeInStart, 0);
                            for (int x = fadeInStart + 10; x < fadeInEnd; x += 15) {
                                double factor = (double)(x - fadeInStart) / Math.Max(1, fadeInEnd - fadeInStart);
                                AddPoint(cur.targetColorIndex, x, (int)Math.Round(SampleXsy(x) * factor));
                            }
                        }

                        int bodyStart = shouldFadeIn ? fadeInEnd : cur.startTick;
                        int bodyEnd = shouldFadeOut ? fadeOutStart : cur.endTick;
                        var bodyPoints = rawPoints.Where(p => p.x >= bodyStart && p.x <= bodyEnd);
                        foreach (var pt in bodyPoints) {
                            AddPoint(cur.targetColorIndex, pt.x, pt.y);
                        }

                        if (shouldFadeOut) {
                            for (int x = fadeOutStart + 10; x < fadeOutEnd; x += 15) {
                                double factor = 1.0 - (double)(x - fadeOutStart) / Math.Max(1, fadeOutEnd - fadeOutStart);
                                AddPoint(cur.targetColorIndex, x, (int)Math.Round(SampleXsy(x) * factor));
                            }
                            AddPoint(cur.targetColorIndex, fadeOutEnd, 0);
                        }
                    }

                    results.Add((part.Id, colorCurves));
                }

                return results;
            });

            // Apply curves and clean up legacy expressions via ProjectDoc reducer
            DocManager.Inst.ExecuteDocEdit(current => {
                var next = current;
                foreach (var desc in newDescriptors) {
                    if (!next.TryGetExpression(desc.Abbr, out _)) {
                        next = next with {
                            Expressions = next.Expressions.Add(
                                new KeyValuePair<string, Core.Doc.ExpressionDescriptorDoc>(desc.Abbr, desc)),
                        };
                    }
                }

                foreach (var (partId, colorData) in processedParts) {
                    next = Core.Doc.ProjectDocReducers.UpdateVoicePart(next, partId, vp => {
                        var curves = vp.Curves.Where(c => c.Abbr != "xsy").ToList();
                        foreach (var (colorIdx, data) in colorData) {
                            if (!targetDescriptors.TryGetValue(colorIdx, out var descriptor)) {
                                continue;
                            }
                            curves.RemoveAll(c => c.Abbr == descriptor.Abbr);
                            curves.Add(new Core.Doc.CurveDoc(
                                descriptor.Abbr,
                                ImmutableArray.CreateRange(data.Xs),
                                ImmutableArray.CreateRange(data.Ys)));
                        }

                        var notes = vp.Notes
                            .Select(n => n.PhonemeExpressions.Any(e => e.Abbr == "clry")
                                ? n with {
                                    PhonemeExpressions = n.PhonemeExpressions
                                        .Where(e => e.Abbr != "clry")
                                        .ToImmutableArray()
                                }
                                : n)
                            .ToImmutableArray();

                        return vp with {
                            Curves = ImmutableArray.CreateRange(curves),
                            Notes = notes,
                        };
                    });
                }

                return next;
            }, nameKey: "command.track.remapvc");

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
            var doc = DocManager.Inst.ProjectDoc;
            bool hasXsy = doc.Parts.OfType<Core.Doc.VoicePartDoc>().Any(p => p.Curves.Any(c => c.Abbr == "xsy"));
            bool hasClry = doc.Parts.OfType<Core.Doc.VoicePartDoc>().Any(p => p.Notes.Any(n => n.PhonemeExpressions.Any(e => e.Abbr == "clry")));

            bool removeXsy = !hasXsy && doc.TryGetExpression("xsy", out _);
            bool removeClry = !hasClry && doc.TryGetExpression("clry", out _);
            if (!removeXsy && !removeClry) {
                return;
            }

            DocManager.Inst.ExecuteDocEdit(current => {
                var expressions = current.Expressions.RemoveAll(kv =>
                    (removeXsy && kv.Key == "xsy") ||
                    (removeClry && kv.Key == "clry"));
                return current with { Expressions = expressions };
            }, nameKey: "command.track.remapvc");
        }

        /// <summary>
        /// Offers to copy the curves of vocal modes that came in with an imported project onto
        /// DiffSinger voice color curves, so the modes keep working on the current singer.
        /// </summary>
        async Task RemapImportedVocalModesAsync(Core.Doc.TrackDoc track) {
            var singer = !string.IsNullOrEmpty(track.SingerId) ? SingerManager.Inst.GetSinger(track.SingerId) : null;
            if (singer?.SingerType != USingerType.DiffSinger) return;
            singer.EnsureLoaded();
            if (!singer.Loaded) return;
            // A DiffSinger voicebank that declares no subbanks has no voice color to remap onto,
            // so there is nothing to ask the user about.
            var colors = singer.Subbanks.Select(s => s.Color).ToArray();
            if (colors.Length == 0) return;
            var doc = DocManager.Inst.ProjectDoc;
            var parts = doc.Parts.OfType<Core.Doc.VoicePartDoc>().Where(p => p.TrackNo == track.TrackNo).ToArray();
            var renderer = Core.Render.Renderers.ResolveRenderer(track);
            var modeAbbrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in parts) {
                foreach (var curve in part.Curves) {
                    if (curve.IsEmpty || !doc.TryGetTrackExpression(track.TrackNo, curve.Abbr, out var desc)) {
                        continue;
                    }
                    if (!Core.Doc.TrackDoc.IsImportedVocalModeCurve(desc, renderer)) {
                        continue;
                    }
                    if (desc.Type == UExpressionType.Curve && !string.IsNullOrWhiteSpace(desc.Name)) {
                        modeAbbrs.TryAdd(desc.Name, curve.Abbr);
                    }
                }
            }
            var modes = modeAbbrs.Keys.ToArray();
            if (modes.Length == 0) return;

            var oldModes = new[] { "" }.Concat(modes).ToArray();
            var dialog = new VoiceColorMappingDialog { DataContext = new VoiceColorMappingViewModel(oldModes, colors, track.TrackName) };
            await dialog.ShowDialog(this);
            if (!dialog.Apply) return;

            var mappings = ((VoiceColorMappingViewModel)dialog.DataContext).ColorMappings
                .Where(m => m.OldIndex > 0 && m.SelectedIndex > 0)
                .ToList();
            if (mappings.Count == 0) return;

            DocManager.Inst.ExecuteDocEdit(current => {
                var next = current;
                foreach (var mapping in mappings) {
                    var sourceName = modes[mapping.OldIndex - 1];
                    if (!modeAbbrs.TryGetValue(sourceName, out var sourceAbbr)) continue;
                    string targetAbbr = $"cl{mapping.SelectedIndex + 1:D2}";
                    if (!next.TryGetExpression(targetAbbr, out _)) {
                        var targetDesc = new Core.Doc.ExpressionDescriptorDoc(
                            Name: $"voice color {colors[mapping.SelectedIndex]}",
                            Abbr: targetAbbr,
                            Type: UExpressionType.Curve,
                            Min: 0,
                            Max: 100,
                            DefaultValue: 0,
                            CustomDefaultValue: 0,
                            IsFlag: false,
                            Flag: string.Empty,
                            Options: System.Collections.Immutable.ImmutableArray<string>.Empty,
                            SkipOutputIfDefault: false);
                        next = next with {
                            Expressions = next.Expressions.Add(new KeyValuePair<string, Core.Doc.ExpressionDescriptorDoc>(targetAbbr, targetDesc)),
                        };
                    }
                    foreach (var p in parts) {
                        next = Core.Doc.ProjectDocReducers.UpdateVoicePart(next, p.Id, vp => {
                            var source = vp.FindCurve(sourceAbbr);
                            if (source == null || vp.FindCurve(targetAbbr) != null) return vp;
                            var remappedYs = System.Collections.Immutable.ImmutableArray.CreateBuilder<int>(source.Ys.Length);
                            for (int i = 0; i < source.Ys.Length; i++) {
                                int y = source.Ys[i];
                                remappedYs.Add(Math.Clamp(y <= 1 ? y * 100 : y, 0, 100));
                            }
                            var newCurve = new Core.Doc.CurveDoc(targetAbbr, source.Xs, remappedYs.MoveToImmutable());
                            return vp with { Curves = vp.Curves.Add(newCurve) };
                        });
                    }
                }
                return next;
            }, nameKey: "command.track.remapvc");
        }

        async Task VoiceColorRemappingAsync(Core.Doc.TrackDoc track, string[] oldColors, string[] newColors) {
            var partIds = DocManager.Inst.ProjectDoc.Parts
                .OfType<Core.Doc.VoicePartDoc>()
                .Where(part => part.TrackNo == track.TrackNo && part.Notes.Length > 0)
                .Select(part => part.Id)
                .ToArray();
            if (partIds.Length > 0) {
                var dialog = new VoiceColorMappingDialog();
                VoiceColorMappingViewModel vm = new VoiceColorMappingViewModel(oldColors, newColors, track.TrackName);
                dialog.DataContext = vm;
                await dialog.ShowDialog(this);

                if (dialog.Apply) {
                    SetVoiceColorRemapping(track.TrackNo, partIds, vm);
                }
            }
        }
        void VoiceColorRemapping(Core.Doc.TrackDoc track, string[] oldColors, string[] newColors, bool manually = false) {
            var partIds = DocManager.Inst.ProjectDoc.Parts
                .OfType<Core.Doc.VoicePartDoc>()
                .Where(part => part.TrackNo == track.TrackNo && part.Notes.Length > 0)
                .Select(part => part.Id)
                .ToArray();
            if (partIds.Length > 0) {
                var dialog = new VoiceColorMappingDialog();
                VoiceColorMappingViewModel vm = new VoiceColorMappingViewModel(oldColors, newColors, track.TrackName);
                dialog.DataContext = vm;
                dialog.onFinish = () => {
                    DocManager.Inst.StartUndoGroup("command.track.remapvc");
                    SetVoiceColorRemapping(track.TrackNo, partIds, vm);
                    DocManager.Inst.EndUndoGroup();
                };
                dialog.ShowDialog(this);
            } else if (manually) {
                MessageBox.Show(this, ThemeManager.GetString("lyrics.nonote"), ThemeManager.GetString("errors.caption"), MessageBox.MessageBoxButtons.Ok);
            }
        }
        void SetVoiceColorRemapping(int trackNo, IEnumerable<Guid> partIds, VoiceColorMappingViewModel vm) {
            var doc = DocManager.Inst.ProjectDoc;
            if (trackNo < 0 || trackNo >= doc.Tracks.Length) {
                return;
            }
            var trackDoc = doc.Tracks[trackNo];
            var workGraph = Core.Execution.AppSession.Current.WorkGraph;
            foreach (var partId in partIds) {
                if (!doc.TryGetVoicePart(partId, out var partDoc) ||
                    !workGraph.TryGetLivePhonemes(partId, out var live) || live == null) {
                    continue;
                }
                var layout = workGraph.GetOrBuildNoteLayout(doc, partId);
                for (int i = 0; i < live.Phonemes.Length; i++) {
                    var phoneme = live.Phonemes[i];
                    var leadingNote = layout?.ResolveLeadingNote(partDoc, phoneme.NoteId);
                    Guid leadingNoteId = leadingNote?.Id ?? phoneme.NoteId;
                    var (val, _) = phoneme.GetExpression(doc, trackDoc, partDoc, layout, Ustx.CLR);
                    var mapping = vm.ColorMappings.FirstOrDefault(m => m.OldIndex == val);
                    if (mapping != null) {
                        if (mapping.OldIndex != mapping.SelectedIndex) {
                            float? newVal = mapping.SelectedIndex == 0 ? null : mapping.SelectedIndex;
                            DocManager.Inst.ExecuteCmd(new SetPhonemeExpressionCommand(partDoc.Id, leadingNoteId, phoneme.PhonemeIndex, Ustx.CLR, newVal));
                        }
                    } else {
                        DocManager.Inst.ExecuteCmd(new SetPhonemeExpressionCommand(partDoc.Id, leadingNoteId, phoneme.PhonemeIndex, Ustx.CLR, null));
                    }
                }
            }
        }

        public void WindowClosing(object? sender, WindowClosingEventArgs e) {
            if (closePrepared) {
                return;
            }
            if (DocManager.Inst.ChangesSaved && DocManager.Inst.FlushHistoryAsync().IsCompleted) {
                _ = DocManager.Inst.CloseProjectSessionAsync(discardUncommitted: false);
                FinishClosingCleanup();
                closePrepared = true;
                return;
            }
            e.Cancel = true;
            _ = CloseWithCleanupAsync();
        }

        private async Task CloseWithCleanupAsync() {
            bool discard = false;
            if (!DocManager.Inst.ChangesSaved) {
                var result = await MessageBox.Show(
                    this,
                    ThemeManager.GetString("dialogs.exitsave.message"),
                    ThemeManager.GetString("dialogs.exitsave.caption"),
                    MessageBox.MessageBoxButtons.YesNoCancel);
                switch (result) {
                    case MessageBox.MessageBoxResult.Yes:
                        if (!await Save()) {
                            return;
                        }
                        break;
                    case MessageBox.MessageBoxResult.No:
                        discard = true;
                        break;
                    default:
                        return;
                }
            }
            try {
                await DocManager.Inst.CloseProjectSessionAsync(discard);
            } catch (Exception ex) {
                Log.Warning(ex, "Failed to flush project history on exit.");
            }
            FinishClosingCleanup();
            pianoRollWindow?.Close();
            closePrepared = true;
            Close();
        }

        private void FinishClosingCleanup() {
            if (Preferences.Default.ClearCacheOnQuit) {
                Log.Information("Clearing cache...");
                PathManager.Inst.ClearCache();
                Log.Information("Cache cleared.");
            }
            PlaybackManager.Inst.StopPlayback();
            Preferences.Default.MainWindowSize.Set(Width, Height, Position.X, Position.Y, (int)WindowState);
            Preferences.Default.RecoveryPath = string.Empty;
            Preferences.Save();
        }

        private async Task<bool> AskRecoverHistory(string filePath) {
            var result = await MessageBox.Show(
                this,
                $"{ThemeManager.GetString("dialogs.recovery.prompt")}\n{filePath}",
                ThemeManager.GetString("dialogs.recovery.caption"),
                MessageBox.MessageBoxButtons.YesNo);
            return result == MessageBox.MessageBoxResult.Yes;
        }

        private async Task<bool> AskIfSaveAndContinue() {
            var result = await MessageBox.Show(
                this,
                ThemeManager.GetString("dialogs.exitsave.message"),
                ThemeManager.GetString("dialogs.exitsave.caption"),
                MessageBox.MessageBoxButtons.YesNoCancel);
            switch (result) {
                case MessageBox.MessageBoxResult.Yes:
                    return await Save();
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
                var settings = new URenderSettings {
                    renderer = renderSettingCmd.NewSettings.Renderer ?? string.Empty,
                    resampler = renderSettingCmd.NewSettings.Resampler ?? string.Empty,
                    wavtool = renderSettingCmd.NewSettings.Wavtool ?? string.Empty,
                };
                _ = PackageInstallPrompt.EnsureInstalledAsync(this, PackageRequirements.For(settings), afterFailure: false);
            } else if (cmd is ToastNotification toast) {
                if (toast.windowType == "Pianoroll" && pianoRollWindow != null) {
                    if (pianoRollWindow.Toast(toast)) return;
                }
                notificationManager.Show(ToastControl.GetNotification(toast, this));
            } else if (cmd is VoiceColorRemappingNotification voicecolorNotif) {
                if (voicecolorNotif.TrackNo < 0 || DocManager.Inst.ProjectDoc.Tracks.Length <= voicecolorNotif.TrackNo) {
                    // Verify whether remapping is required when the voice color lineup changes
                    ValidateTracksVoiceColor();
                } else {
                    var track = DocManager.Inst.ProjectDoc.Tracks[voicecolorNotif.TrackNo];
                    if (!voicecolorNotif.Validate) {
                        // When the user intentionally invokes remapping
                        var singer = !string.IsNullOrEmpty(track.SingerId) ? SingerManager.Inst.GetSinger(track.SingerId) : null;
                        singer?.EnsureLoaded();
                        var singerColors = singer != null && singer.Loaded
                            ? singer.Subbanks.Select(s => s.Color).Distinct().OrderBy(c => c).ToArray()
                            : Array.Empty<string>();
                        if (singerColors.Length == 0) {
                            MessageBox.Show(this, ThemeManager.GetString("dialogs.voicecolorremapping.error"), ThemeManager.GetString("errors.caption"), MessageBox.MessageBoxButtons.Ok);
                        } else {
                            var oldColors = track.VoiceColorNames.Length > 0 ? track.VoiceColorNames.ToArray() : new[] { "" };
                            VoiceColorRemapping(track, oldColors, singerColors, true);
                        }
                    } else if (TryValidateTrackVoiceColor(track, out var oldColors, out var newColors)) { // Verify whether remapping is required when the singer is changed
                        VoiceColorRemapping(track, oldColors, newColors);
                    }
                    _ = RemapImportedVocalModesAsync(track);
                }
            } else if (cmd is PhraseRenderStateNotification phraseRenderNotif) {
                if (phraseRenderNotif.Phrase != null) {
                    partsCanvas.HandlePhraseRenderStateEvent(
                        phraseRenderNotif.PartId,
                        phraseRenderNotif.Phrase,
                        phraseRenderNotif.Rendered);
                } else {
                    partsCanvas.HandlePhraseRenderStateEvent(
                        phraseRenderNotif.PartId,
                        phraseRenderNotif.StartTick,
                        phraseRenderNotif.EndTick,
                        phraseRenderNotif.Rendered);
                }
            } else if (cmd is RebuildPhraseBlocksNotification phraseBlocksNotif) {
                partsCanvas.HandleRebuildPhraseBlocksEvent(phraseBlocksNotif.PartId);
            } else if (cmd is TrackChangeSingerCommand changeSingerCommand) {
                if (DocManager.Inst.ProjectDoc.TryGetTrack(changeSingerCommand.TrackId, out var td)) {
                    partsCanvas.SetAllRenderPhrases(td.TrackNo, false);
                }
            } else if (cmd is MovePartCommand movePartCommand) {
                if (movePartCommand.InvalidatesRender &&
                    DocManager.Inst.ProjectDoc.TryGetPart(movePartCommand.PartId, out var movedPart) &&
                    movedPart is Core.Doc.VoicePartDoc) {
                    partsCanvas.SetAllRenderPhrases(movedPart.Id, false);
                }
            }
        }
    }
}
