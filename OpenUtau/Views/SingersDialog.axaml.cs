using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.LogicalTree;
using NAudio.Wave;
using NWaves.Audio;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Render;
using ReactiveUI;
using ReactiveUI.Primitives;
using Serilog;

namespace OpenUtau.App.Views {
    public partial class SingersDialog : Window, ICmdSubscriber {
        private bool editingCell = false;

        WaveFile? wav;
        string? wavPath;

        public SingersDialog() {
            InitializeComponent();
            PopulateRendererAnalysisMenu();
            DocManager.Inst.AddSubscriber(this);
            name.ContainerPrepared += (s, e) => ApplySingerSearch(e.Container);
            foreach (var (editor, tab) in YamlTabs) {
                editor.DirtyChanged += (s, e) => tab.Header = editor.IsDirty ? editor.FileName + " *" : editor.FileName;
            }
            DataContextChanged += (s, e) => {
                if (DataContext is SingersViewModel viewModel) {
                    ObservableMixins.WhereNotNull(viewModel.WhenAnyValue(vm => vm.Singer)).Subscribe(singer => LoadYaml(viewModel, singer));
                    viewModel.WhenAnyValue(vm => vm.SingerSearchText).Subscribe(_ => RefreshSingerSearch());
                }
            };
        }

        void ApplySingerSearch(Control container) {
            if (container is ComboBoxItem item && item.Content is USinger singer && DataContext is SingersViewModel viewModel) {
                item.IsVisible = SingersViewModel.MatchesSearch(singer, viewModel.SingerSearchText);
            }
        }

        void RefreshSingerSearch() {
            foreach (var item in name.GetLogicalDescendants().OfType<ComboBoxItem>()) {
                ApplySingerSearch(item);
            }
        }

        void OnSearchSingerKeyDown(object? sender, KeyEventArgs e) {
            if (DataContext is not SingersViewModel viewModel) {
                return;
            }
            if (e.Key == Key.Enter) {
                var first = name.Items.OfType<USinger>().FirstOrDefault(singer => SingersViewModel.MatchesSearch(singer, viewModel.SingerSearchText));
                if (first != null) {
                    viewModel.Singer = first;
                }
                e.Handled = true;
            } else if (e.Key == Key.Escape && !string.IsNullOrEmpty(viewModel.SingerSearchText)) {
                viewModel.SingerSearchText = string.Empty;
                e.Handled = true;
            }
        }

        (YamlEditor editor, TabItem tab)[] YamlTabs => new[] {
            (CharacterYamlEditor, CharacterYamlTab),
            (DsConfigEditor, DsConfigTab),
        };

        USinger? yamlSinger;
        bool closeConfirmed;

        // The YAML tabs follow the selected singer, after asking about unsaved changes to the last one's files.
        async void LoadYaml(SingersViewModel viewModel, USinger? singer) {
            if (singer == yamlSinger) {
                return;
            }
            yamlSinger = singer;
            foreach (var (editor, _) in YamlTabs) {
                await editor.ConfirmClose(this, canStay: false);
            }
            // Another singer was picked while asking; that change loads its files.
            if (yamlSinger != singer || singer == null) {
                return;
            }
            Action onSaved = () => {
                if (viewModel.Singer == singer) {
                    viewModel.RefreshSinger();
                } else {
                    singer.Reload();
                }
            };
            if (viewModel.HasCharacterYaml) {
                CharacterYamlEditor.Load(Path.Combine(singer.Location, "character.yaml"), typeof(VoicebankConfig), onSaved);
            }
            if (viewModel.HasDsConfig) {
                DsConfigEditor.Load(Path.Combine(singer.Location, "dsconfig.yaml"), typeof(Core.DiffSinger.DsConfig), onSaved);
            }
            if (Tabs.SelectedItem is TabItem { IsVisible: false }) {
                Tabs.SelectedItem = OtoTab;
            }
        }

        protected override async void OnClosing(WindowClosingEventArgs e) {
            base.OnClosing(e);
            if (closeConfirmed || !YamlTabs.Any(t => t.editor.IsDirty)) {
                return;
            }
            e.Cancel = true;
            foreach (var (editor, tab) in YamlTabs.Where(t => t.editor.IsDirty)) {
                Tabs.SelectedItem = tab;
                if (!await editor.ConfirmClose(this, canStay: true)) {
                    return;
                }
            }
            closeConfirmed = true;
            Close();
        }

        void PopulateRendererAnalysisMenu() {
            RendererAnalysisMenu.Items.Clear();
            foreach (var option in ExternalRendererRegistry.GetAnalysisOptions()) {
                var item = new MenuItem {
                    Header = $"{option.RendererName}: {option.FormatName}",
                    Tag = option,
                };
                item.Click += GenerateRendererAnalysis;
                RendererAnalysisMenu.Items.Add(item);
            }
            RendererAnalysisMenu.IsVisible = RendererAnalysisMenu.Items.Count > 0;
        }

        protected override void OnClosed(EventArgs e) {
            base.OnClosed(e);
            DocManager.Inst.RemoveSubscriber(this);
            var playBack = PlaybackManager.Inst.AudioOutput;
            var playbackState = playBack.PlaybackState;
            if (playbackState == PlaybackState.Playing) {
                playBack.Stop();
            }
        }

        void OnSingerMenuButton(object sender, RoutedEventArgs args) {
            SingerMenu.PlacementTarget = sender as Button;
            SingerMenu.Open();
        }

        void OnVisitWebsite(object sender, RoutedEventArgs args) {
            var viewModel = (DataContext as SingersViewModel)!;
            if (viewModel.Singer == null) {
                return;
            }
            try {
                OS.OpenWeb(viewModel.Singer.Web);
            } catch (Exception e) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
            }
        }

        async void OnSetImage(object sender, RoutedEventArgs args) {
            var viewModel = (DataContext as SingersViewModel)!;
            if (viewModel.Singer == null) {
                return;
            }
            var file = await FilePicker.OpenFile(
                this, "singers.setimage",
                viewModel.Singer.Location,
                FilePickerFileTypes.ImageAll);
            if (file == null) {
                return;
            }
            try {
                //If the image isn't inside the voicebank, copy it in.
                if (!file.StartsWith(viewModel.Singer.Location)) {
                    string newFile = Path.Combine(viewModel.Singer.Location, Path.GetFileName(file));
                    File.Copy(file, newFile, true);
                    file = newFile;
                }
                viewModel.SetImage(Path.GetRelativePath(viewModel.Singer.Location, file));
            } catch (Exception e) {
                Log.Error(e, "Failed to set image");
                _ = await MessageBox.ShowError(this, e);
            }
        }

        async void OnSetPortrait(object sender, RoutedEventArgs args) {
            var viewModel = (DataContext as SingersViewModel)!;
            if (viewModel.Singer == null) {
                return;
            }
            var file = await FilePicker.OpenFile(
                this, "singers.setportrait",
                viewModel.Singer.Location,
                FilePickerFileTypes.ImageAll);
            if (file == null) {
                return;
            }
            try {
                //If the image isn't inside the voicebank, copy it in.
                if (!file.StartsWith(viewModel.Singer.Location)) {
                    string newFile = Path.Combine(viewModel.Singer.Location, Path.GetFileName(file));
                    File.Copy(file, newFile, true);
                    file = newFile;
                }
                viewModel.SetPortrait(Path.GetRelativePath(viewModel.Singer.Location, file));
            } catch (Exception e) {
                Log.Error(e, "Failed to set portrait");
                _ = await MessageBox.ShowError(this, e);
            }
        }

        async void OnPublish(object sender, RoutedEventArgs args) {
            var viewModel = (DataContext as SingersViewModel)!;
            if (viewModel.Singer == null) {
                return;
            }
            var dialog = new SingerPublishDialog();
            dialog.DataContext = new SingerPublishViewModel(viewModel.Singer);
            await dialog.ShowDialog(this);
        }

        async void OnMerge(object sender, RoutedEventArgs args) {
            var viewModel = (DataContext as SingersViewModel)!;
            if (viewModel.Singer == null) {
                return;
            }
            var classicSinger = viewModel.Singer as ClassicSinger;
            if (classicSinger == null) {
                return;
            }
            var dialog = new MergeVoicebankDialog();
            dialog.DataContext = new MergeVoicebankViewModel(classicSinger);
            await dialog.ShowDialog(this);
        }

        void OnEditSearchTerms(object sender, RoutedEventArgs args) {
            var viewModel = (DataContext as SingersViewModel)!;
            if (viewModel.Singer != null) {
                var singer = viewModel.Singer;
                ShowSearchTermsDialog(this, singer, text => SingersViewModel.SetSearchTerms(singer, text));
            }
        }

        public static void ShowSearchTermsDialog(Window owner, USinger singer, Action<string> onFinish) {
            var dialog = new TypeInDialog() {
                Title = $"{ThemeManager.GetString("tracks.searchterms")}: {singer.LocalizedName}",
            };
            dialog.SetPrompt(ThemeManager.GetString("tracks.searchterms.prompt"));
            dialog.SetText(string.Join(", ", singer.SearchTerms));
            dialog.onFinish = onFinish;
            dialog.ShowDialog(owner);
        }

        void OnSetUseFilenameAsAlias(object sender, RoutedEventArgs args) {
            var viewModel = (DataContext as SingersViewModel)!;
            viewModel.SetUseFilenameAsAlias();
        }

        async void OnEditSubbanksButton(object sender, RoutedEventArgs args) {
            var viewModel = (DataContext as SingersViewModel)!;
            if (viewModel.Singer == null) {
                return;
            }
            var dialog = new EditSubbanksDialog();
            dialog.ViewModel.SetSinger(viewModel.Singer!);
            dialog.RefreshSinger = () => viewModel.RefreshSinger();
            var playBack = PlaybackManager.Inst.AudioOutput;
            var playbackState = playBack.PlaybackState;
            if (playbackState == PlaybackState.Playing) {
                playBack.Stop();
            }
            await dialog.ShowDialog(this);
        }

        private CancellationTokenSource? _otoLoadCts;
        private bool _isChangingSinger;

        void OnSelectedSingerChanged(object sender, SelectionChangedEventArgs e) {
            _isChangingSinger = true;

            _otoLoadCts?.Cancel();
            _otoLoadCts = null;

            var playBack = PlaybackManager.Inst.AudioOutput;
            if (playBack.PlaybackState == PlaybackState.Playing) {
                playBack.Stop();
            }

            wav = null;
            wavPath = null;
            OtoPlot.WaveFile = null;
            OtoPlot.F0 = null;

            Avalonia.Threading.Dispatcher.UIThread.Post(() => {
                _isChangingSinger = false;
            }, Avalonia.Threading.DispatcherPriority.Background);
        }

        void OnSelectedOtoChanged(object sender, SelectionChangedEventArgs e) {
            if (_isChangingSinger) {
                return;
            }

            var viewModel = (DataContext as SingersViewModel)!;
            if (viewModel?.Singer == null || e.AddedItems.Count < 1) {
                return;
            }
            var oto = (UOto?)e.AddedItems[0];
            if (oto == null || !File.Exists(oto.File)) {
                return;
            }
            DrawOto(oto);
        }

        void OnBeginningEdit(object sender, DataGridBeginningEditEventArgs e) {
            editingCell = true;
        }

        void OnCellEditEnded(object sender, DataGridCellEditEndedEventArgs e) {
            var viewModel = (DataContext as SingersViewModel)!;
            if (e.EditAction == DataGridEditAction.Commit) {
                viewModel?.NotifyOtoChanged();
            }
            editingCell = false;
        }

        void GotoSourceFile(object sender, RoutedEventArgs args) {
            var oto = OtoGrid?.SelectedItem as UOto;
            if (oto == null) {
                return;
            }
            try {
                OS.GotoFile(oto.File);
            } catch (Exception e) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
            }
        }

        void GotoVLabelerOto(object sender, RoutedEventArgs args) {
            var viewModel = (DataContext as SingersViewModel)!;
            if (viewModel.Singer == null) {
                return;
            }
            var oto = OtoGrid?.SelectedItem as UOto;
            if (oto == null) {
                return;
            }
            if (viewModel.Singer != null) {
                OpenInVLabeler(viewModel.Singer, oto);
            }
        }

        void OnEditInVLabeler(object sender, RoutedEventArgs args) {
            var viewModel = (DataContext as SingersViewModel)!;
            if (viewModel.Singer != null) {
                OpenInVLabeler(viewModel.Singer, null);
            }
        }

        private void OpenInVLabeler(USinger singer, UOto? oto) {
            string path = Core.Util.Preferences.Default.VLabelerPath;
            if (string.IsNullOrEmpty(path) || !OS.AppExists(path)) {
                MessageBox.Show(
                    this,
                    ThemeManager.GetString("singers.editoto.setvlabelerpath"),
                    ThemeManager.GetString("errors.caption"),
                    MessageBox.MessageBoxButtons.Ok);
                return;
            }
            try {
                Integrations.VLabelerClient.Inst.GotoOto(singer, oto);
            } catch (Exception e) {
                MessageBox.Show(
                    this,
                    e.ToString(),
                    ThemeManager.GetString("errors.caption"),
                    MessageBox.MessageBoxButtons.Ok);
            }
        }

        void GotoSetParamOto(object sender, RoutedEventArgs args) {
            var viewModel = (DataContext as SingersViewModel)!;
            if (viewModel.Singer == null) {
                return;
            }
            var oto = OtoGrid?.SelectedItem as UOto;
            if (oto == null) {
                return;
            }
            if (viewModel.Singer != null) {
                OpenInSetParam(viewModel.Singer, oto);
            }
        }

        /*void OnEditInVSetParam(object sender, RoutedEventArgs args) {
            var viewModel = (DataContext as SingersViewModel)!;
            if (viewModel.Singer != null) {
                OpenInSetParam(viewModel.Singer, null);
            }
        }*/

        private async void OpenInSetParam(USinger singer, UOto oto) {
            if (!Integrations.SetParamClient.IsAvailable) {
                _ = MessageBox.Show(
                    this,
                    ThemeManager.GetString("singers.editoto.setsetparampath"),
                    ThemeManager.GetString("errors.caption"),
                    MessageBox.MessageBoxButtons.Ok);
                return;
            }
            try {
                await Integrations.SetParamClient.OpenAsync(DocManager.Inst.ExportMutableProject(), singer, oto);
            } catch (Exception e) {
                _ = MessageBox.Show(
                    this,
                    e.ToString(),
                    ThemeManager.GetString("errors.caption"),
                    MessageBox.MessageBoxButtons.Ok);
            }
        }

        void OnOpenReadme(object sender, RoutedEventArgs e) {
            var viewModel = (DataContext as SingersViewModel)!;
            if (viewModel.Singer != null) {
                var readme = Path.Join(viewModel.Singer.Location, "readme.txt");
                if (File.Exists(readme)) {
                    var p = new Process();
                    p.StartInfo = new ProcessStartInfo(readme) {
                        UseShellExecute = true
                    };
                    p.Start();
                } else {
                    MessageBox.Show(
                        this,
                        ThemeManager.GetString("singers.readme.notfound"),
                        ThemeManager.GetString("errors.caption"),
                        MessageBox.MessageBoxButtons.Ok);
                    return;
                }
            }
        }

        async Task<string?> FindSampleAsync(USinger singer) {
            var sample = singer.Sample;
            if (sample != null && File.Exists(sample)) {
                return sample;
            }

            if (singer.SingerType == USingerType.Classic || singer.SingerType == USingerType.Voicevox) {
                var path = singer.Location;
                if (!Directory.Exists(path)) {
                    return null;
                }

                return await Task.Run(() => {
                    var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
                        ".wav", ".mp3", ".flac", ".aiff", ".ogg", ".opus"
                    };

                    var soundFile = Directory.EnumerateFiles(path, "*.*", SearchOption.AllDirectories)
                        .Where(f => extensions.Contains(Path.GetExtension(f)))
                        .OrderBy(_ => Guid.NewGuid())
                        .FirstOrDefault();

                    return soundFile;
                });
            }
            return null;
        }

        public async void OnPlayCharacterSample(object sender, RoutedEventArgs e) {
            var viewModel = (DataContext as SingersViewModel)!;
            if (viewModel.Singer != null) {
                var sample = await FindSampleAsync(viewModel.Singer);
                if (sample == null) {
                    return;
                }

                PlaybackManager.Inst.PlayFile(sample);
            }
        }

        public void OnPlaySelectedFile(object sender, RoutedEventArgs e) {
            var oto = OtoGrid?.SelectedItem as UOto;
            if (oto == null) {
                return;
            }

            PlaybackManager.Inst.PlayFile(oto.File);
        }

        void RegenFrq(object sender, RoutedEventArgs args) {
            if (OtoGrid != null &&
                sender is Control control &&
                DataContext is SingersViewModel viewModel) {
                string[] files = OtoGrid.SelectedItems
                    .Cast<UOto>()
                    .Select(oto => oto.File)
                    .ToHashSet()
                    .ToArray();
                MessageBox? msgbox = null;
                string text = ThemeManager.GetString("singers.editoto.regenfrq.regenerating");
                if (files.Length > 1) {
                    msgbox = MessageBox.ShowModal(this, text, text);
                }
                var scheduler = TaskScheduler.FromCurrentSynchronizationContext();
                viewModel.RegenFrq(files, control.Tag as string, count => {
                    msgbox?.SetText(string.Format("{0}\n{1} / {2}", text, count, files.Length));
                }).ContinueWith(task => {
                    msgbox?.Close();
                    if (task.IsFaulted && task.Exception != null) {
                        MessageBox.ShowError(this, task.Exception);
                    } else {
                        DrawOto(viewModel.SelectedOto);
                    }
                }, scheduler);
            }
        }
        async void GenerateRendererAnalysis(object? sender, RoutedEventArgs args) {
            if (OtoGrid == null || sender is not Control { Tag: RendererAnalysisOption option }) return;
            var files = OtoGrid.SelectedItems.Cast<UOto>()
                .Select(oto => oto.File).Distinct().ToArray();
            if (files.Length == 0) return;
            var text = ThemeManager.GetString("singers.editoto.rendereranalysis.generating");
            try {
                IReadOnlyList<RendererAnalysisResult> results = Array.Empty<RendererAnalysisResult>();
                await MessageBox.ShowProcessing(this, text, text, (message, cancellation) => {
                    var progress = new Progress<int>(count =>
                        message.SetText($"{text}\n{count} / {files.Length}"));
                    results = ExternalRendererRegistry.GenerateAnalysisAsync(
                        option.RendererId, option.Format, files, true, progress, cancellation)
                        .GetAwaiter().GetResult();
                });
                var failures = results.Where(result => result.Outcome == RendererAnalysisOutcome.Failed).ToArray();
                if (failures.Length > 0) {
                    await MessageBox.ShowError(this, new InvalidDataException(
                        $"{failures.Length} of {results.Count} analysis files failed:\n" +
                        string.Join("\n", failures.Select(result =>
                            $"{Path.GetFileName(result.Request.SourceFile)}: {result.Message}"))));
                }
            } catch (OperationCanceledException) {
                // Closing the progress dialog is an expected user cancellation.
            } catch (Exception exception) {
                await MessageBox.ShowError(this, exception);
            }
        }

        async void DrawOto(UOto? oto) {
            _otoLoadCts?.Cancel();
            _otoLoadCts = new CancellationTokenSource();
            var token = _otoLoadCts.Token;

            if (oto == null) {
                wavPath = null;
                wav = null;
                OtoPlot.WaveFile = null;
                OtoPlot.F0 = null;
                return;
            }

            OtoPlot.Timing = new() {
                cutoff = oto.Cutoff,
                offset = oto.Offset,
                consonant = oto.Consonant,
                preutter = oto.Preutter,
                overlap = oto.Overlap,
            };

            var targetFile = oto.File;

            try {
                var wavTask = Task.Run(() => LoadWav(targetFile), token);
                var f0Task = Task.Run(() => LoadF0(targetFile), token);

                await Task.WhenAll(wavTask, f0Task);

                if (token.IsCancellationRequested) {
                    return;
                }

                wav = await wavTask;
                wavPath = targetFile;

                OtoPlot.WaveFile = wav;
                OtoPlot.F0 = await f0Task;
            } catch (OperationCanceledException) {
                // Ignore cancellations from fast navigation
            } catch (Exception e) {
                Log.Error(e, $"Failed to draw OTO for {targetFile}");
            }
        }

        WaveFile? LoadWav(string filePath) {
            if (wavPath == filePath && wav != null) {
                return wav;
            }
            try {
                using var memStream = new MemoryStream();
                using (var waveStream = Core.Format.Wave.OpenFile(filePath)) {
                    NAudio.Wave.WaveFileWriter.WriteWavFileToStream(memStream, waveStream);
                }
                memStream.Seek(0, SeekOrigin.Begin);
                return new WaveFile(memStream);
            } catch (Exception e) {
                Log.Error(e, $"Failed to load wav: {filePath}");
                return null;
            }
        }

        Tuple<int, double[]>? LoadF0(string filePath) {
            var frq = new Classic.Frq();
            if (frq.Load(filePath)) {
                return Tuple.Create(frq.hopSize, frq.f0);
            }
            return null;
        }

        void OnKeyDown(object sender, KeyEventArgs args) {
            // The single-key shortcuts are for the oto view; elsewhere, such as in a YAML tab, keys are typing.
            if (args.Handled || editingCell || (FocusManager?.GetFocusedElement() is TextBox) || Tabs.SelectedItem != OtoTab) {
                return;
            }
            var viewModel = DataContext as SingersViewModel;
            if (viewModel == null || OtoPlot == null || OtoPlot.WaveFile == null) {
                return;
            }
            double durationMs = OtoPlot.WaveFile.Signals[0].Duration * 1000;
            args.Handled = true;
            switch (args.Key) {
                case Key.D1:
                    viewModel.SetOffset(OtoPlot.GetPointerMs(), durationMs);
                    break;
                case Key.D2:
                    viewModel.SetOverlap(OtoPlot.GetPointerMs(), durationMs);
                    break;
                case Key.D3:
                    viewModel.SetPreutter(OtoPlot.GetPointerMs(), durationMs);
                    break;
                case Key.D4:
                    viewModel.SetFixed(OtoPlot.GetPointerMs(), durationMs);
                    break;
                case Key.D5:
                    viewModel.SetCutoff(OtoPlot.GetPointerMs(), durationMs);
                    break;
                case Key.W:
                    OtoPlot.Zoom(0.5, 0.5);
                    break;
                case Key.S:
                    OtoPlot.Zoom(1.5, 0.5);
                    break;
                case Key.A:
                    OtoPlot.Pan(-0.25);
                    break;
                case Key.D:
                    OtoPlot.Pan(0.25);
                    break;
                case Key.Q:
                    if (OtoGrid != null) {
                        OtoGrid.SelectedIndex = Math.Max(0, OtoGrid.SelectedIndex - 1);
                        OtoGrid.ScrollIntoView(OtoGrid.SelectedItem, null);
                    }
                    break;
                case Key.E:
                    if (OtoGrid != null) {
                        OtoGrid.SelectedIndex++;
                        OtoGrid.ScrollIntoView(OtoGrid.SelectedItem, null);
                    }
                    break;
                case Key.F:
                    OtoPlot.Zoom(double.PositiveInfinity, 0.5);
                    break;
                default:
                    args.Handled = false;
                    break;
            }
        }

        #region ICmdSubscriber

        public void OnNext(UCommand cmd, bool isUndo) {
            if (cmd is LoadingNotification loadingNotif && loadingNotif.window == typeof(SingersDialog)) {
                if (loadingNotif.startLoading) {
                    LoadingWindow.BeginLoading(this);
                } else {
                    LoadingWindow.EndLoading();
                }
            } else if (cmd is OtoChangedNotification otoChanged) {
                var viewModel = DataContext as SingersViewModel;
                if (viewModel == null) {
                    return;
                }
                if (otoChanged.external) {
                    viewModel.RefreshSinger();
                }
                DrawOto(viewModel.SelectedOto);
            } else if (cmd is GotoOtoNotification editOto) {
                var viewModel = DataContext as SingersViewModel;
                if (viewModel == null) {
                    return;
                }
                if (editOto.singer != null) {
                    viewModel.GotoOto(editOto.singer, editOto.oto);
                }
                OtoGrid?.ScrollIntoView(OtoGrid.SelectedItem, null);
                Activate();
            }
        }

        #endregion
    }
}
