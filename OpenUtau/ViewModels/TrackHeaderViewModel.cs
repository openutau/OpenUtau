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
        [Reactive] public partial bool IsInMultiSelection { get; set; }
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
                var targetTracks = GetBatchTargetTracks()
                    .Where(t => (t.SingerId ?? string.Empty) != (singer?.Id ?? string.Empty))
                    .ToList();
                if (targetTracks.Count == 1) {
                    DocManager.Inst.StartUndoGroup("command.track.singer");
                    ApplySingerToTrack(targetTracks[0], singer);
                    DocManager.Inst.ExecuteCmd(new VoiceColorRemappingNotification(targetTracks[0].TrackNo, true));
                    DocManager.Inst.EndUndoGroup();
                } else if (targetTracks.Count > 1) {
                    DocManager.Inst.StartUndoGroup("command.track.singer");
                    foreach (var targetTrack in targetTracks) {
                        ApplySingerToTrack(targetTrack, singer);
                    }
                    DocManager.Inst.EndUndoGroup();
                    DocManager.Inst.ExecuteCmd(new VoiceColorRemappingNotification(-1, true));
                }
                if (targetTracks.Count > 0) {
                    UpdateRecentSingers(singer);
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new PianorollRefreshEvent("Part"));
                }
                MessageBus.Current.SendMessage(new TracksRefreshEvent());
                this.RaisePropertyChanged(nameof(Singer));
                this.RaisePropertyChanged(nameof(Renderer));
                RefreshAvatar();
            });
            SelectPhonemizerCommand = ReactiveCommand.Create<PhonemizerFactory>(factory => {
                var targetTracks = GetBatchTargetTracks()
                    .Where(t => GetPhonemizerFactory(t)?.Id != factory.Id)
                    .ToList();
                if (targetTracks.Count > 0) {
                    DocManager.Inst.StartUndoGroup("command.track.setting");
                    Log.Information($"Loading Phonemizer: {factory}");
                    foreach (var targetTrack in targetTracks) {
                        DocManager.Inst.ExecuteCmd(new TrackChangePhonemizerCommand(targetTrack.Id, factory.Id));
                    }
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
                var settings = new RenderSettingsDoc(name, null, null);
                DocManager.Inst.StartUndoGroup("command.track.setting");
                DocManager.Inst.ExecuteCmd(new TrackChangeRenderSettingCommand(trackId, settings));
                DocManager.Inst.EndUndoGroup();
                this.RaisePropertyChanged(nameof(Renderer));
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
            // Volume and pan are bound to the faders: a change made there is an edit, and a change
            // that only follows the document (after undo, for example) finds nothing to record.
            // Mute, Solo and Muted only follow the document; the methods below edit it.
            this.WhenAnyValue(x => x.Volume)
                .Subscribe(volume => {
                    var td = CurrentTrack;
                    if (td == null) {
                        return;
                    }
                    RunMixCommand(new SetTrackVolumeCommand(trackId, volume), "command.track.volume");
                    DocManager.Inst.ExecuteCmd(new VolumeChangeNotification(td.TrackNo, Muted ? -24 : volume));
                });
            this.WhenAnyValue(x => x.Pan)
                .Subscribe(pan => {
                    var td = CurrentTrack;
                    if (td == null) {
                        return;
                    }
                    RunMixCommand(new SetTrackPanCommand(trackId, pan), "command.track.pan");
                    DocManager.Inst.ExecuteCmd(new PanChangeNotification(td.TrackNo, pan));
                });
            this.WhenAnyValue(x => x.Muted)
                .Subscribe(muted => {
                    var td = CurrentTrack;
                    if (td == null) {
                        return;
                    }
                    DocManager.Inst.ExecuteCmd(new VolumeChangeNotification(td.TrackNo, muted ? -24 : Volume));
                });
            this.WhenAnyValue(x => x.MixFxEnabled)
                .Skip(1)
                .Subscribe(enabled => {
                    var mixFx = CurrentTrack?.MixFx;
                    var next = mixFx != null
                        ? (mixFx.Enabled == enabled ? mixFx : mixFx with { Enabled = enabled })
                        : (enabled ? MixFxDoc.CreateDefault(enabled: true) : null);
                    RunMixCommand(new SetTrackMixFxCommand(trackId, next), "command.track.mixfx");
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
            var td = CurrentTrack;
            if (td != null) {
                SetMutes(_ => null, !td.Mute);
            }
        }

        public void MuteOnly() {
            SetMutes(_ => false, true);
        }

        public void MuteAllOthers() {
            SetMutes(_ => true, false);
        }

        public void UnmuteAll() {
            SetMutes(_ => false, null);
        }

        /// <summary>One undo step: <paramref name="others"/> for the other tracks (null keeps theirs), <paramref name="self"/> for this one.</summary>
        private void SetMutes(Func<TrackDoc, bool?> others, bool? self) {
            var mutes = new Dictionary<Guid, bool>();
            foreach (var t in DocManager.Inst.ProjectDoc.Tracks) {
                if ((t.Id == trackId ? self : others(t)) is bool mute) {
                    mutes[t.Id] = mute;
                }
            }
            RunMixCommand(new SetTracksMuteSoloCommand(mutes, null), "command.track.mute");
        }

        /// <summary>
        /// The tracks a header action applies to: every selected track when this track is part of a
        /// multi-track selection, otherwise just this track.
        /// </summary>
        private List<TrackDoc> GetBatchTargetTracks() {
            var doc = DocManager.Inst.ProjectDoc;
            var selectedIds = ((Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)
                ?.MainWindow?.DataContext as MainWindowViewModel)?.TracksViewModel.SelectedTrackIds;
            if (selectedIds != null && selectedIds.Count > 1 && selectedIds.Contains(trackId)) {
                return doc.Tracks
                    .Where(t => selectedIds.Contains(t.Id))
                    .OrderBy(t => t.TrackNo)
                    .ToList();
            }
            return CurrentTrack is TrackDoc td ? new List<TrackDoc> { td } : new List<TrackDoc>();
        }

        private static PhonemizerFactory? GetPhonemizerFactory(TrackDoc td) =>
            (td.PhonemizerName is { } name ? PhonemizerFactory.Get(name) : null)
            ?? PhonemizerFactory.Get(typeof(DefaultPhonemizer));

        private static Core.Render.IRenderer? ResolveRenderer(TrackDoc td) {
            var singer = string.IsNullOrEmpty(td.SingerId)
                ? null
                : SingerManager.Inst.GetSinger(td.SingerId) ?? USinger.CreateMissing(td.SingerId);
            if (singer == null || !singer.Found || !singer.Loaded) {
                return Preferences.Default.PlaySineWhenNoSinger ? Core.Render.SineRenderer.Instance : null;
            }
            string? name = td.RendererSettings.Renderer;
            if (string.IsNullOrEmpty(name)) {
                name = Core.Render.Renderers.GetDefaultRenderer(singer.SingerType);
            }
            return Core.Render.Renderers.GetOrCreate(name);
        }

        /// <summary>
        /// Runs a mixer command as one undo step, or as part of the step of an open gesture such as a
        /// fader drag. Does nothing when the document already holds what it sets, so following the
        /// document never records a step.
        /// </summary>
        public static void RunMixCommand(TrackMixCommand command, string nameKey) {
            var doc = DocManager.Inst.ProjectDoc;
            if (ReferenceEquals(command.Reduce(doc), doc)) {
                return;
            }
            if (DocManager.Inst.HasOpenUndoGroup) {
                DocManager.Inst.ExecuteCmd(command);
                return;
            }
            DocManager.Inst.StartUndoGroup(nameKey);
            DocManager.Inst.ExecuteCmd(command);
            DocManager.Inst.EndUndoGroup();
        }

        private bool faderGestureOpen;

        /// <summary>A fader drag starts: every value it sets until <see cref="EndFaderGesture"/> is one undo step.</summary>
        public void BeginFaderGesture(string nameKey) {
            if (faderGestureOpen || DocManager.Inst.HasOpenUndoGroup) {
                return;
            }
            DocManager.Inst.StartUndoGroup(nameKey);
            faderGestureOpen = true;
        }

        public void EndFaderGesture() {
            if (!faderGestureOpen) {
                return;
            }
            faderGestureOpen = false;
            DocManager.Inst.EndUndoGroup();
        }

        /// <summary>Follows the document's mute state, which is derived from every track's Mute and Solo.</summary>
        public void JudgeMuted() {
            var td = CurrentTrack;
            if (td != null) {
                Mute = td.Mute;
                Solo = td.Solo;
                Muted = td.Muted;
            }
        }

        private void ApplySingerToTrack(TrackDoc targetTrack, USinger? singer) {
            var prevRenderer = ResolveRenderer(targetTrack);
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
                items.AddRange(Core.Render.Renderers.GetSupportedRenderers(singer.SingerType)
                    .Select(name => new MenuItemViewModel() {
                        Header = name,
                        Command = SelectRendererCommand,
                        CommandParameter = name,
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
            Mute = td.Mute;
            Solo = td.Solo;
            Muted = td.Muted;
            MixFxEnabled = td.MixFx?.Enabled ?? false;
            if (!faderGestureOpen) {
                Volume = td.Volume;
                Pan = td.Pan;
            }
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

        /// <summary>
        /// Copies this track's singer, phonemizer, renderer, color and expressions to the other
        /// selected tracks. Mute, volume and pan are left alone. Does nothing unless this track is
        /// part of a multi-track selection.
        /// </summary>
        public void StandardizeSettings() {
            var source = CurrentTrack;
            var targetTracks = GetBatchTargetTracks();
            if (source == null || targetTracks.Count < 2) {
                return;
            }
            var sourceSinger = Singer;
            var phonemizerFactory = GetPhonemizerFactory(source);
            var projectExpressions = DocManager.Inst.ProjectDoc.Expressions.Select(kv => kv.Value).ToArray();
            DocManager.Inst.StartUndoGroup("command.track.setting");
            foreach (var targetTrack in targetTracks) {
                if (targetTrack.Id == source.Id) {
                    continue;
                }
                if ((targetTrack.SingerId ?? string.Empty) != (source.SingerId ?? string.Empty)) {
                    ApplySingerToTrack(targetTrack, sourceSinger);
                }
                if (phonemizerFactory != null) {
                    DocManager.Inst.ExecuteCmd(new TrackChangePhonemizerCommand(targetTrack.Id, phonemizerFactory.Id));
                }
                DocManager.Inst.ExecuteCmd(new TrackChangeRenderSettingCommand(targetTrack.Id, source.RendererSettings));
                DocManager.Inst.ExecuteCmd(new ChangeTrackColorCommand(targetTrack.Id, source.TrackColor));
                DocManager.Inst.ExecuteCmd(new ConfigureExpressionsCommand(
                    projectExpressions,
                    targetTrack.Id,
                    source.TrackExpressions.ToArray()));
            }
            DocManager.Inst.EndUndoGroup();
            DocManager.Inst.ExecuteCmd(new VoiceColorRemappingNotification(-1, true));
            MessageBus.Current.SendMessage(new TracksRefreshEvent());
            MessageBus.Current.SendMessage(new PianorollRefreshEvent("Part"));
            MessageBus.Current.SendMessage(new PianorollRefreshEvent("TrackColor"));
        }

        /// <summary>
        /// Shifts each selected track's singer, phonemizer and renderer settings one track along,
        /// in track order; the last track receives the first track's. Does nothing unless this
        /// track is part of a multi-track selection.
        /// </summary>
        public void RotateSelectedTrackSingers() {
            var targetTracks = GetBatchTargetTracks();
            if (targetTracks.Count < 2) {
                return;
            }
            var sources = targetTracks.Select(t => (
                singerId: t.SingerId ?? string.Empty,
                phonemizerId: t.PhonemizerName,
                renderSettings: t.RendererSettings)).ToList();
            DocManager.Inst.StartUndoGroup("command.track.singer");
            for (int i = 0; i < targetTracks.Count; i++) {
                var targetTrack = targetTracks[i];
                var source = sources[(i + 1) % sources.Count];
                if ((targetTrack.SingerId ?? string.Empty) != source.singerId) {
                    var singer = string.IsNullOrEmpty(source.singerId)
                        ? USinger.CreateMissing(string.Empty)
                        : SingerManager.Inst.GetSinger(source.singerId) ?? USinger.CreateMissing(source.singerId);
                    DocManager.Inst.ExecuteCmd(new TrackChangeSingerCommand(targetTrack.Id, singer));
                }
                if (source.phonemizerId != null && targetTrack.PhonemizerName != source.phonemizerId) {
                    TryChangePhonemizer(targetTrack.Id, source.phonemizerId);
                }
                DocManager.Inst.ExecuteCmd(new TrackChangeRenderSettingCommand(targetTrack.Id, source.renderSettings));
            }
            DocManager.Inst.EndUndoGroup();
            DocManager.Inst.ExecuteCmd(new VoiceColorRemappingNotification(-1, true));
            MessageBus.Current.SendMessage(new TracksRefreshEvent());
            MessageBus.Current.SendMessage(new PianorollRefreshEvent("Part"));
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
