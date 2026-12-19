using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using OpenUtau.Api;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using ReactiveUI;
using ReactiveUI.Primitives;
using ReactiveUI.SourceGenerators;
using Serilog;

namespace OpenUtau.App.ViewModels {
    public partial class TrackHeaderViewModel : ViewModelBase, IActivatableViewModel {
        private TrackDoc? CurrentTrack =>
            trackId != Guid.Empty && DocManager.Inst.ProjectDoc.TryGetTrack(trackId, out var td) ? td : null;
        private PhonemizerFactory? CurrentPhonemizerFactory =>
            (CurrentTrack?.PhonemizerName is { } name ? PhonemizerFactory.Get(name) : null)
            ?? PhonemizerFactory.Get(typeof(DefaultPhonemizer));

        public int TrackNo => (CurrentTrack?.TrackNo ?? 0) + 1;
        public USinger? Singer {
            get {
                string? singerId = CurrentTrack?.SingerId;
                if (string.IsNullOrEmpty(singerId)) {
                    return null;
                }
                return SingerManager.Inst.GetSinger(singerId) ?? USinger.CreateMissing(singerId);
            }
        }
        public string Phonemizer => CurrentPhonemizerFactory?.ToString() ?? string.Empty;
        public string PhonemizerTag => CurrentPhonemizerFactory?.tag ?? string.Empty;
        public Core.Render.IRenderer? Renderer {
            get {
                var td = CurrentTrack;
                if (td == null) {
                    return null;
                }
                var singer = Singer;
                if (singer == null || !singer.Found || !singer.Loaded) {
                    return Preferences.Default.PlaySineWhenNoSinger ? Core.Render.SineRenderer.Instance : null;
                }
                string? name = td.RendererSettings.Renderer;
                if (string.IsNullOrEmpty(name)) {
                    name = Core.Render.Renderers.GetDefaultRenderer(singer.SingerType);
                }
                return Core.Render.Renderers.GetOrCreate(name);
            }
        }

        // The doc stores the requested renderer id only; load failures are
        // detected on demand by attempting to instantiate it.
        public string? RendererLoadError {
            get {
                var td = CurrentTrack;
                if (td == null || string.IsNullOrEmpty(td.RendererSettings.Renderer)) {
                    return null;
                }
                try {
                    Core.Render.Renderers.GetOrCreate(td.RendererSettings.Renderer!);
                    return null;
                } catch (Exception e) {
                    return e.Message;
                }
            }
        }
        public bool HasRendererLoadError => !string.IsNullOrEmpty(RendererLoadError);
        public ReactiveCommand<USinger, RxVoid> SelectSingerCommand { get; }
        public IReadOnlyList<MenuItemViewModel>? PhonemizerMenuItems { get; set; }
        public ReactiveCommand<PhonemizerFactory, RxVoid> SelectPhonemizerCommand { get; }
        public IReadOnlyList<MenuItemViewModel>? RenderersMenuItems { get; set; }
        public ReactiveCommand<string, RxVoid> SelectRendererCommand { get; }
        [Reactive] public partial string TrackName { get; set; } = string.Empty;
        [Reactive] public partial SolidColorBrush TrackAccentColor { get; set; } = ThemeManager.GetTrackColor("Blue").AccentColor;
        [Reactive] public partial TrackColor TrackColor { get; set; } = ThemeManager.GetTrackColor("Blue");
        [Reactive] public partial double Volume { get; set; }
        [Reactive] public partial double Pan { get; set; }
        [Reactive] public partial bool Mute { get; set; }
        [Reactive] public partial bool Muted { get; set; }
        [Reactive] public partial bool Solo { get; set; }
        [Reactive] public partial bool IsSelected { get; set; }
        [Reactive] public partial Bitmap? Avatar { get; set; }
        [Reactive] public partial double AvatarHeight { get; set; }
        [Reactive] public partial bool IsSingerVisible { get; set; }
        [Reactive] public partial bool IsPhonemizerVisible { get; set; }
        [Reactive] public partial bool IsRendererVisible { get; set; }
        [Reactive] public partial bool MixFxEnabled { get; set; }
        [Reactive] public partial IBrush HeaderBorderBrush { get; set; } = ThemeManager.NeutralAccentBrushSemi;

        public ViewModelActivator Activator { get; }

        private readonly Guid trackId;

        // Parameterless constructor for Avalonia preview only.
        public TrackHeaderViewModel() {
            SelectSingerCommand = ReactiveCommand.Create<USinger>(_ => { });
            SelectPhonemizerCommand = ReactiveCommand.Create<PhonemizerFactory>(_ => { });
            SelectRendererCommand = ReactiveCommand.Create<string>(_ => { });
            Activator = new ViewModelActivator();
            trackId = Guid.Empty;
            this.WhenAnyValue(x => x.IsSelected)
                .Subscribe(_ => RefreshSelectionStyle());
            RefreshSelectionStyle();
        }

        public TrackHeaderViewModel(Guid trackId) {
            this.trackId = trackId;
            SelectSingerCommand = ReactiveCommand.Create<USinger>(singer => {
                var td = CurrentTrack;
                if (td != null && Singer != singer) {
                    DocManager.Inst.StartUndoGroup("command.track.singer");
                    ApplySingerToTrack(td, singer);
                    DocManager.Inst.ExecuteCmd(new VoiceColorRemappingNotification(td.TrackNo, true));
                    DocManager.Inst.EndUndoGroup();
                    UpdateRecentSingers(singer);
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new PianorollRefreshEvent("Part"));
                }
                MessageBus.Current.SendMessage(new TracksRefreshEvent());
                this.RaisePropertyChanged(nameof(Singer));
                this.RaisePropertyChanged(nameof(Renderer));
                this.RaisePropertyChanged(nameof(RendererLoadError));
                this.RaisePropertyChanged(nameof(HasRendererLoadError));
                RefreshAvatar();
            });
            SelectPhonemizerCommand = ReactiveCommand.Create<PhonemizerFactory>(factory => {
                var td = CurrentTrack;
                if (td != null && CurrentPhonemizerFactory?.Id != factory.Id) {
                    DocManager.Inst.StartUndoGroup("command.track.setting");
                    Log.Information($"Loading Phonemizer: {factory}");
                    DocManager.Inst.ExecuteCmd(new TrackChangePhonemizerCommand(trackId, factory.Id));
                    DocManager.Inst.EndUndoGroup();
                    var name = factory.Id;
                    if (!string.IsNullOrEmpty(Singer?.Id)) {
                        Preferences.Default.SingerPhonemizers[Singer.Id] = name;
                    }
                    Preferences.Default.RecentPhonemizers.Remove(name);
                    Preferences.Default.RecentPhonemizers.Insert(0, name);
                    while (Preferences.Default.RecentPhonemizers.Count > 8) {
                        Preferences.Default.RecentPhonemizers.RemoveRange(
                            8, Preferences.Default.RecentPhonemizers.Count - 8);
                    }
                    Preferences.Save();
                }
                this.RaisePropertyChanged(nameof(Phonemizer));
                this.RaisePropertyChanged(nameof(PhonemizerTag));
            });
            SelectRendererCommand = ReactiveCommand.Create<string>(name => {
                var project = DocManager.Inst.ExportMutableProject();
                var uTrack = project?.tracks?.FirstOrDefault(t => t.Id == trackId);
                if (project == null || uTrack == null) {
                    return;
                }
                var settings = new URenderSettings {
                    renderer = name,
                };
                DocManager.Inst.StartUndoGroup("command.track.setting");
                try {
                    DocManager.Inst.ExecuteCmd(new TrackChangeRenderSettingCommand(project, uTrack, settings));
                    DocManager.Inst.EndUndoGroup();
                } catch (Exception e) {
                    Log.Error(e, "Failed to select renderer {Renderer}", name);
                    DocManager.Inst.RollBackUndoGroup();
                    DocManager.Inst.EndUndoGroup();
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification($"Failed to load renderer {name}.", e));
                }
                this.RaisePropertyChanged(nameof(Renderer));
                this.RaisePropertyChanged(nameof(RendererLoadError));
                this.RaisePropertyChanged(nameof(HasRendererLoadError));
            });

            Activator = new ViewModelActivator();

            var initial = CurrentTrack;
            if (initial != null) {
                TrackName = initial.TrackName;
                TrackAccentColor = ThemeManager.GetTrackColor(initial.TrackColor).AccentColor;
                TrackColor = Preferences.Default.UseTrackColor
                    ? ThemeManager.GetTrackColor(initial.TrackColor)
                    : ThemeManager.GetTrackColor("Blue");
                Volume = initial.Volume;
                Pan = initial.Pan;
                Mute = initial.Mute;
                Muted = initial.Muted;
                Solo = initial.Solo;
                MixFxEnabled = initial.MixFx?.Enabled ?? false;
            }
            this.WhenAnyValue(x => x.Volume)
                .Subscribe(volume => {
                    var td = CurrentTrack;
                    if (td == null) {
                        return;
                    }
                    DocManager.Inst.ApplyTransientDocEdit(
                        doc => ProjectDocReducers.UpdateTrack(doc, trackId, t => t.Volume == volume ? t : t with { Volume = volume }),
                        notify: false);
                    DocManager.Inst.ExecuteCmd(new VolumeChangeNotification(td.TrackNo, Muted ? -24 : volume));
                });
            this.WhenAnyValue(x => x.Pan)
                .Subscribe(pan => {
                    var td = CurrentTrack;
                    if (td == null) {
                        return;
                    }
                    DocManager.Inst.ApplyTransientDocEdit(
                        doc => ProjectDocReducers.UpdateTrack(doc, trackId, t => t.Pan == pan ? t : t with { Pan = pan }),
                        notify: false);
                    DocManager.Inst.ExecuteCmd(new PanChangeNotification(td.TrackNo, pan));
                });
            this.WhenAnyValue(x => x.Mute)
                .Subscribe(mute => {
                    DocManager.Inst.ApplyTransientDocEdit(
                        doc => ProjectDocReducers.UpdateTrack(doc, trackId, t => t.Mute == mute ? t : t with { Mute = mute }),
                        notify: false);
                });
            this.WhenAnyValue(x => x.Muted)
                .Subscribe(muted => {
                    var td = CurrentTrack;
                    if (td == null) {
                        return;
                    }
                    DocManager.Inst.ApplyTransientDocEdit(
                        doc => ProjectDocReducers.UpdateTrack(doc, trackId, t => t.Muted == muted ? t : t with { Muted = muted }),
                        notify: false);
                    DocManager.Inst.ExecuteCmd(new VolumeChangeNotification(td.TrackNo, muted ? -24 : Volume));
                });
            this.WhenAnyValue(x => x.Solo)
                .Subscribe(solo => {
                    DocManager.Inst.ApplyTransientDocEdit(
                        doc => ProjectDocReducers.UpdateTrack(doc, trackId, t => t.Solo == solo ? t : t with { Solo = solo }),
                        notify: false);
                });
            this.WhenAnyValue(x => x.MixFxEnabled)
                .Skip(1)
                .Subscribe(enabled => {
                    DocManager.Inst.ApplyTransientDocEdit(
                        doc => ProjectDocReducers.UpdateTrack(doc, trackId, t => {
                            if (t.MixFx != null) {
                                return t.MixFx.Enabled == enabled ? t : t with { MixFx = t.MixFx with { Enabled = enabled } };
                            }
                            return enabled ? t with { MixFx = MixFxDoc.CreateDefault(enabled: true) } : t;
                        }),
                        notify: false);
                });
            this.WhenAnyValue(x => x.IsSelected)
                .Subscribe(_ => RefreshSelectionStyle());

            RefreshAvatar();
            RefreshSelectionStyle();
        }

        public void RefreshSelectionStyle() {
            HeaderBorderBrush = IsSelected
                ? TrackAccentColor
                : ThemeManager.NeutralAccentBrushSemi;
        }

        public void ToggleSolo() {
            var td = CurrentTrack;
            if (td != null) {
                MessageBus.Current.SendMessage(new TracksSoloEvent(td.TrackNo, !td.Solo, false));
            }
        }

        public void SoloAdditionally() {
            var td = CurrentTrack;
            if (td != null) {
                MessageBus.Current.SendMessage(new TracksSoloEvent(td.TrackNo, !td.Solo, true));
            }
        }

        public void UnsoloAll() {
            MessageBus.Current.SendMessage(new TracksSoloEvent(-1, false, false));
        }

        public void ToggleMute() {
            if (!Mute) {
                Mute = true;
            } else {
                Mute = false;
            }
            this.RaisePropertyChanged(nameof(Mute));
            JudgeMuted();
        }

        public void ToggleMuteWithBool(bool mute) {
            Mute = mute;
            this.RaisePropertyChanged(nameof(Mute));
            JudgeMuted();
        }

        public void MuteOnly() {
            MessageBus.Current.SendMessage(new TracksMuteEvent(-1, false));
            ToggleMute();
        }

        public void MuteAllOthers() {
            MessageBus.Current.SendMessage(new TracksMuteEvent(-1, true));
            ToggleMute();
        }

        public void UnmuteAll() {
            MessageBus.Current.SendMessage(new TracksMuteEvent(-1, false));
        }

        public void JudgeMuted() {
            if (Solo) {
                Muted = false;
            } else if (Mute) {
                Muted = true;
            } else if (DocManager.Inst.ProjectDoc.Tracks.Any(t => t.Solo)) {
                Muted = true;
            } else {
                Muted = false;
            }
            this.RaisePropertyChanged(nameof(Muted));
        }

        private void ApplySingerToTrack(TrackDoc targetTrack, USinger? singer) {
            var prevRenderer = Renderer;
            if (singer is USinger selectedSinger) {
                Log.Information($"Loading Singer: {selectedSinger.Name}");
                DocManager.Inst.ExecuteCmd(new TrackChangeSingerCommand(targetTrack.Id, selectedSinger));
                if (!string.IsNullOrEmpty(selectedSinger.Id) &&
                    Preferences.Default.SingerPhonemizers.TryGetValue(selectedSinger.Id, out var phonemizerName) &&
                    TryChangePhonemizer(targetTrack.Id, phonemizerName)) {
                } else if (!string.IsNullOrEmpty(selectedSinger.DefaultPhonemizer)) {
                    TryChangePhonemizer(targetTrack.Id, selectedSinger.DefaultPhonemizer);
                }
                if (!selectedSinger.Found || prevRenderer is Core.Render.SineRenderer || selectedSinger.SingerType != prevRenderer?.SingerType) {
                    var settings = selectedSinger.Found
                        ? new RenderSettingsDoc(Core.Render.Renderers.GetDefaultRenderer(selectedSinger.SingerType), null, null)
                        : RenderSettingsDoc.Empty;
                    DocManager.Inst.ExecuteCmd(new TrackChangeRenderSettingCommand(targetTrack.Id, settings));
                }
            } else {
                DocManager.Inst.ExecuteCmd(new TrackChangeSingerCommand(targetTrack.Id, USinger.CreateMissing(string.Empty)));
                DocManager.Inst.ExecuteCmd(new TrackChangeRenderSettingCommand(targetTrack.Id, RenderSettingsDoc.Empty));
            }
        }

        private void UpdateRecentSingers(USinger? singer) {
            if (!string.IsNullOrEmpty(singer?.Id) && singer.Found) {
                Preferences.Default.RecentSingers.Remove(singer.Id);
                Preferences.Default.RecentSingers.Insert(0, singer.Id);
                if (Preferences.Default.RecentSingers.Count > 16) {
                    Preferences.Default.RecentSingers.RemoveRange(
                        16, Preferences.Default.RecentSingers.Count - 16);
                }
            }
        }

        private bool TryChangePhonemizer(Guid targetTrackId, string phonemizerName) {
            try {
                var factory = PhonemizerFactory.Get(phonemizerName);
                if (factory != null) {
                    DocManager.Inst.ExecuteCmd(new TrackChangePhonemizerCommand(targetTrackId, factory.Id));
                    return true;
                }
            } catch (Exception e) {
                Log.Error(e, $"Failed to load phonemizer {phonemizerName}");
            }
            return false;
        }

        public string GetPhonemizerGroupHeader(string key) {
            if (key is null) {
                return "General";
            }
            if (ThemeManager.TryGetString($"languages.{key.ToLowerInvariant()}", out var value)) {
                return $"{key}: {value}";
            }
            return key;
        }

        PhonemizerFactory? FindPhonemizerByName(string name) {
            return PhonemizerFactory.Get(name);
        }

        public void RefreshPhonemizers() {
            var items = new List<MenuItemViewModel>();
            //Singer default
            var singer = Singer;
            if (singer != null && singer.Found) {
                var factory = FindPhonemizerByName(singer.DefaultPhonemizer);
                if (factory != null) {
                    items.Add(new MenuItemViewModel() {
                        Header = ThemeManager.GetString("tracks.singerdefault") + factory.ToString(),
                        Command = SelectPhonemizerCommand,
                        CommandParameter = factory,
                    });
                }
            }
            //Recently used phonemizers
            items.AddRange(Preferences.Default.RecentPhonemizers
                .Select(name => FindPhonemizerByName(name))
                .OfType<PhonemizerFactory>()
                .OrderBy(factory => factory.tag)
                .Select(factory => new MenuItemViewModel() {
                    Header = factory.ToString(),
                    Command = SelectPhonemizerCommand,
                    CommandParameter = factory,
                }));
            //more phonemizers grouped by singing language
            items.Add(new MenuItemViewModel() {
                Header = $"{ThemeManager.GetString("tracks.more")} ...",
                Items = PhonemizerFactory.GetAll().GroupBy(factory => factory.language)
                .OrderBy(group => group.Key)
                .Select(group => new MenuItemViewModel() {
                    Header = GetPhonemizerGroupHeader(group.Key),
                    Items = group.Select(factory => new MenuItemViewModel() {
                        Header = factory.ToString(),
                        Command = SelectPhonemizerCommand,
                        CommandParameter = factory,
                    }).ToArray(),
                }).ToArray()
            });
            PhonemizerMenuItems = items.ToArray();
            this.RaisePropertyChanged(nameof(PhonemizerMenuItems));
        }

        public void RefreshRenderers() {
            var items = new List<MenuItemViewModel>();
            var singer = Singer;
            if (singer != null && singer.Found) {
                items.AddRange(Core.Render.Renderers.GetSupportedRendererOptions(singer.SingerType)
                    .Select(option => new MenuItemViewModel() {
                        Header = option.Name,
                        Command = SelectRendererCommand,
                        CommandParameter = option.Id,
                    }));
            }
            RenderersMenuItems = items.ToArray();
            this.RaisePropertyChanged(nameof(RenderersMenuItems));
        }

        // Keeps the avatar column's width while there is no avatar to show.
        private static Bitmap? emptyAvatar;
        private static Bitmap EmptyAvatar => emptyAvatar ??= new RenderTargetBitmap(new PixelSize(1, 1));

        public void RefreshAvatar() {
            var singer = Singer;
            if (singer == null) {
                Avatar = EmptyAvatar;
                return;
            }
            string? expectedSingerId = CurrentTrack?.SingerId;
            // Cached bitmaps are shared, so they are never disposed here.
            Avatar = SingerAvatarCache.Get(singer, bitmap => {
                if (CurrentTrack?.SingerId == expectedSingerId) {
                    Avatar = bitmap ?? EmptyAvatar;
                }
            }) ?? EmptyAvatar;
        }

        public void ManuallyRaise() {
            var td = CurrentTrack;
            if (td == null) {
                return;
            }
            TrackName = td.TrackName;
            TrackAccentColor = ThemeManager.GetTrackColor(td.TrackColor).AccentColor;
            TrackColor = Preferences.Default.UseTrackColor
                ? ThemeManager.GetTrackColor(td.TrackColor)
                : ThemeManager.GetTrackColor("Blue");
            RefreshSelectionStyle();
            this.RaisePropertyChanged(nameof(Singer));
            this.RaisePropertyChanged(nameof(TrackNo));
            this.RaisePropertyChanged(nameof(TrackName));
            this.RaisePropertyChanged(nameof(TrackAccentColor));
            this.RaisePropertyChanged(nameof(TrackColor));
            this.RaisePropertyChanged(nameof(Phonemizer));
            this.RaisePropertyChanged(nameof(PhonemizerTag));
            this.RaisePropertyChanged(nameof(Renderer));
            this.RaisePropertyChanged(nameof(RendererLoadError));
            this.RaisePropertyChanged(nameof(HasRendererLoadError));
            this.RaisePropertyChanged(nameof(Mute));
            this.RaisePropertyChanged(nameof(Muted));
            this.RaisePropertyChanged(nameof(Solo));
            MixFxEnabled = td.MixFx?.Enabled ?? false;
            this.RaisePropertyChanged(nameof(MixFxEnabled));
            this.RaisePropertyChanged(nameof(Volume));
            this.RaisePropertyChanged(nameof(Pan));
            RefreshAvatar();
        }

        public void Remove() {
            if (CurrentTrack == null) {
                return;
            }
            DocManager.Inst.StartUndoGroup("command.track.delete");
            DocManager.Inst.ExecuteCmd(new RemoveTrackCommand(trackId));
            DocManager.Inst.EndUndoGroup();
        }

        public void MoveUp() {
            var td = CurrentTrack;
            var tracks = DocManager.Inst.ProjectDoc.Tracks;
            if (td == null || tracks.Length == 0 || td.Id == tracks[0].Id) {
                return;
            }
            DocManager.Inst.StartUndoGroup("command.track.order");
            DocManager.Inst.ExecuteCmd(new MoveTrackCommand(trackId, td.TrackNo, true));
            DocManager.Inst.EndUndoGroup();
        }

        public void MoveDown() {
            var td = CurrentTrack;
            var tracks = DocManager.Inst.ProjectDoc.Tracks;
            if (td == null || tracks.Length == 0 || td.Id == tracks[^1].Id) {
                return;
            }
            DocManager.Inst.StartUndoGroup("command.track.order");
            DocManager.Inst.ExecuteCmd(new MoveTrackCommand(trackId, td.TrackNo, false));
            DocManager.Inst.EndUndoGroup();
        }

        public void Rename() {
            var td = CurrentTrack;
            if (td == null) {
                return;
            }
            var dialog = new TypeInDialog();
            dialog.Title = ThemeManager.GetString("tracks.rename");
            dialog.SetText(td.TrackName);
            dialog.onFinish = name => {
                var current = CurrentTrack;
                if (current != null && !string.IsNullOrWhiteSpace(name) && name != current.TrackName) {
                    DocManager.Inst.StartUndoGroup("command.track.setting");
                    this.TrackName = name;
                    DocManager.Inst.ExecuteCmd(new RenameTrackCommand(trackId, name));
                    DocManager.Inst.EndUndoGroup();
                }
            };
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && desktop.MainWindow != null) {
                dialog.ShowDialog(desktop.MainWindow);
            }
        }

        public async void SelectTrackColor() {
            if (CurrentTrack == null) {
                return;
            }
            var dialog = new TrackColorDialog();
            dialog.DataContext = new TrackColorViewModel(trackId);

            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && desktop.MainWindow != null) {
                await dialog.ShowDialog(desktop.MainWindow);
                var td = CurrentTrack;
                if (td != null) {
                    TrackAccentColor = ThemeManager.GetTrackColor(td.TrackColor).AccentColor;
                    TrackColor = Preferences.Default.UseTrackColor
                        ? ThemeManager.GetTrackColor(td.TrackColor)
                        : ThemeManager.GetTrackColor("Blue");
                    RefreshSelectionStyle();
                }
            }
        }

        public void Duplicate() {
            var doc = DocManager.Inst.ProjectDoc;
            var td = CurrentTrack;
            if (td == null) {
                return;
            }
            DocManager.Inst.StartUndoGroup("command.track.duplicate");
            int targetTrackNo = td.TrackNo + 1;
            var newTrack = CloneTrackDocForDuplicate(td, targetTrackNo);
            DocManager.Inst.ExecuteCmd(new AddTrackCommand(newTrack, targetTrackNo));
            foreach (var part in doc.Parts) {
                if (part.TrackNo != td.TrackNo) {
                    continue;
                }
                if (part is Core.Doc.VoicePartDoc vp) {
                    var clonedNotes = System.Collections.Immutable.ImmutableArray.CreateBuilder<Core.Doc.NoteDoc>(vp.Notes.Length);
                    for (int i = 0; i < vp.Notes.Length; i++) {
                        clonedNotes.Add(vp.Notes[i] with { Id = Guid.NewGuid() });
                    }
                    var clonedPart = vp with {
                        Id = Guid.NewGuid(),
                        TrackNo = targetTrackNo,
                        Notes = clonedNotes.MoveToImmutable(),
                    };
                    DocManager.Inst.ExecuteCmd(new AddPartCommand(clonedPart));
                } else if (part is Core.Doc.WavePartDoc wp) {
                    var clonedPart = wp with {
                        Id = Guid.NewGuid(),
                        TrackNo = targetTrackNo,
                    };
                    DocManager.Inst.ExecuteCmd(new AddPartCommand(clonedPart));
                    // Reuse or trigger wave data loading for the cloned wave part.
                    if (Core.Execution.AppSession.Current.WorkGraph.TryGetWaveData(wp.Id, out var existingWave) && existingWave != null) {
                        Core.Execution.AppSession.Current.WorkGraph.PublishWaveData(new Core.WorkGraph.WavePartData(
                            clonedPart.Id, existingWave.Key, existingWave.SampleRate, existingWave.Channels,
                            existingWave.Samples, existingWave.Peaks, existingWave.Missing));
                    }
                }
            }
            DocManager.Inst.EndUndoGroup();
        }

        public void DuplicateSettings() {
            var td = CurrentTrack;
            if (td == null) {
                return;
            }
            DocManager.Inst.StartUndoGroup("command.track.duplicate");
            int targetTrackNo = td.TrackNo + 1;
            DocManager.Inst.ExecuteCmd(new AddTrackCommand(CloneTrackDocForDuplicate(td, targetTrackNo), targetTrackNo));
            DocManager.Inst.EndUndoGroup();
        }

        private static Core.Doc.TrackDoc CloneTrackDocForDuplicate(Core.Doc.TrackDoc source, int targetTrackNo) {
            return source with {
                Id = Guid.NewGuid(),
                TrackNo = targetTrackNo,
                TrackName = source.TrackName + "_copy",
                Solo = false,
            };
        }

        public void VoiceColorRemapping() {
            var td = CurrentTrack;
            var singer = Singer;
            if (td != null && singer != null && singer.Found) {
                DocManager.Inst.ExecuteCmd(new VoiceColorRemappingNotification(td.TrackNo, false));
            }
        }

        public void OpenMixFxDialog() {
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && desktop.MainWindow != null) {
                if (DocManager.Inst.ProjectDoc.TryGetTrack(trackId, out _)) {
                    MixFxDialog.Open(desktop.MainWindow, trackId);
                }
            }
        }
    }
}
