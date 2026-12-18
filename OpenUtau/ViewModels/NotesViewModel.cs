using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using DynamicData;
using DynamicData.Binding;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Execution;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtau.ViewModels;
using ReactiveUI;
using ReactiveUI.Primitives;
using ReactiveUI.SourceGenerators;
using Serilog;
using static ReactiveUI.Primitives.SubscribeExtensions;

namespace OpenUtau.App.ViewModels {
    public class NotesRefreshEvent { }
    public class RealCurveRefreshEvent { }
    public class NotesSelectionEvent {
        public readonly HashSet<Guid> selectedNoteIds;
        public readonly HashSet<Guid> tempSelectedNoteIds;
        public NotesSelectionEvent(NoteSelectionViewModel selection) {
            selectedNoteIds = new HashSet<Guid>(selection.SelectedIds);
            tempSelectedNoteIds = new HashSet<Guid>(selection.TempSelectedIds);
        }
    }

    public partial class NotesViewModel : ViewModelBase, ICmdSubscriber {
        [Reactive] public partial Rect Bounds { get; set; }
        private VoicePartDoc? CurrentPartDoc =>
            PartId is Guid id && DocManager.Inst.ProjectDoc.TryGetVoicePart(id, out var vp) ? vp : null;

        /// <summary>
        /// The ticks the piano roll can scroll over: the whole track of the open part, from the project
        /// start to the end of its last voice part. Ticks in the piano roll stay relative to the open part.
        /// </summary>
        public int TickCount => CurrentPartDoc == null ? 480 * 4 : TrackEnd;
        int TrackEnd {
            get {
                var open = CurrentPartDoc;
                if (open == null) {
                    return 480 * 4;
                }
                int maxEnd = open.End;
                foreach (var other in OtherPartsOnTrack) {
                    if (other.End > maxEnd) {
                        maxEnd = other.End;
                    }
                }
                return maxEnd;
            }
        }
        /// <summary>The voice parts on the open part's track other than the open part.</summary>
        public IEnumerable<VoicePartDoc> OtherPartsOnTrack {
            get {
                var open = CurrentPartDoc;
                if (open == null) {
                    yield break;
                }
                var parts = DocManager.Inst.ProjectDoc.Parts;
                for (int i = 0; i < parts.Length; i++) {
                    if (parts[i] is VoicePartDoc vp && vp.Id != open.Id && vp.TrackNo == open.TrackNo) {
                        yield return vp;
                    }
                }
            }
        }
        public int TrackCount => ViewConstants.MaxTone;
        [Reactive] public partial double TickWidth { get; set; }
        public double TrackHeightMin => ViewConstants.NoteHeightMin;
        public double TrackHeightMax => ViewConstants.NoteHeightMax;
        [Reactive] public partial double TrackHeight { get; set; }
        [Reactive] public partial int TickOrigin { get; set; }
        [Reactive] public partial double TickOffset { get; set; }
        [Reactive] public partial double TrackOffset { get; set; }
        [Reactive] public partial int SnapDiv { get; set; }
        [Reactive] public partial int Key { get; set; }
        public ObservableCollectionExtended<int> SnapTicks { get; } = new ObservableCollectionExtended<int>();
        [Reactive] public partial double PlayPosX { get; set; }
        [Reactive] public partial double PlayPosHighlightX { get; set; }
        [Reactive] public partial double PlayPosHighlightWidth { get; set; }
        [Reactive] public partial bool PlayPosWaitingRendering { get; set; }
        [Reactive] public partial int PlayPosTick { get; set; }
        [Reactive] public partial bool ShowPlaybackNoteHighlight { get; set; }
        [Reactive] public partial bool ShowPlaybackNoteBounce { get; set; }
        [Reactive] public partial bool ShowTips { get; set; }
        [Reactive] public partial bool PlayTone { get; set; }
        [Reactive] public partial bool ShowVibrato { get; set; }
        [Reactive] public partial bool ShowPitch { get; set; }
        [Reactive] public partial bool ShowFinalPitch { get; set; }
        [Reactive] public partial bool LivePitchNormal { get; set; }
        [Reactive] public partial bool LivePitchFast { get; set; }
        [Reactive] public partial bool MergeNearbyPhrases { get; set; }
        [Reactive] public partial bool IsDiffSinger { get; set; }
        bool livePitchSyncing;
        [Reactive] public partial bool ShowWaveform { get; set; }
        [Reactive] public partial bool ShowPhoneme { get; set; }
        [Reactive] public partial bool ShowNoteParams { get; set; }
        [Reactive] public partial bool ShowExpressions { get; set; }
        [Reactive] public partial bool IsSnapOn { get; set; }
        [Reactive] public partial string SnapDivText { get; set; }
        [Reactive] public partial string KeyText { get; set; }
        [Reactive] public partial Rect ExpBounds { get; set; }
        [Reactive] public partial string PrimaryKey { get; set; }
        [Reactive] public partial bool PrimaryKeyNotSupported { get; set; }
        [Reactive] public partial bool ShowCurveToolbar { get; set; }
        [Reactive] public partial string SecondaryKey { get; set; }
        [Reactive] public partial double ExpTrackHeight { get; set; }
        [Reactive] public partial double ExpShadowOpacity { get; set; }
        [Reactive] public partial double ExpHeightMin { get; set; }
        [Reactive] public partial double ExpHeightMax { get; set; }
        [Reactive] public partial UVoicePart? Part { get; set; }
        [Reactive] public partial Guid? PartId { get; set; }
        [Reactive] public partial Bitmap? Avatar { get; set; }
        [Reactive] public partial Bitmap? Portrait { get; set; }
        [Reactive] public partial IBrush? PortraitMask { get; set; }
        [Reactive] public partial string WindowTitle { get; set; } = "Piano Roll";
        [Reactive] public partial SolidColorBrush TrackAccentColor { get; set; } = ThemeManager.GetTrackColor("Blue").AccentColor;
        public double ViewportTicks => viewportTicks.Value;
        public double ViewportTracks => viewportTracks.Value;
        public double SmallChangeX => smallChangeX.Value;
        public double SmallChangeY => smallChangeY.Value;
        /// <summary>The project start, relative to the open part.</summary>
        public double HScrollBarMin => -(CurrentPartDoc?.Position ?? 0);
        public double HScrollBarMax => Math.Max(HScrollBarMin, TickCount - (CurrentPartDoc?.Position ?? 0) - ViewportTicks);
        /// <summary>Limits a tick offset to where the piano roll can scroll.</summary>
        public double ClampTickOffset(double tickOffset) => Math.Clamp(tickOffset, HScrollBarMin, HScrollBarMax);
        public double VScrollBarMax => Math.Max(0, TrackCount - ViewportTracks);
        [Reactive] public partial List<MenuItemViewModel> SnapDivs { get; set; }
        [Reactive] public partial List<MenuItemViewModel> Keys { get; set; }

        public ReactiveCommand<int, RxVoid> SetSnapUnitCommand { get; set; }
        public ReactiveCommand<int, RxVoid> SetKeyCommand { get; set; }

        // See the comments on TracksViewModel.playPosXToTickOffset
        private double playPosXToTickOffset => Bounds.Width != 0 ? ViewportTicks / Bounds.Width : 0;

        private readonly ObservableAsPropertyHelper<double> viewportTicks;
        private readonly ObservableAsPropertyHelper<double> viewportTracks;
        private readonly ObservableAsPropertyHelper<double> smallChangeX;
        private readonly ObservableAsPropertyHelper<double> smallChangeY;

        public readonly NoteSelectionViewModel Selection;
        public UNote? SelectableNote;

        internal NotesViewModelHitTest HitTest;
        private int _lastNoteLength = 480;
        private int playPosTick;
        private PlaybackNote[] playbackNotes = Array.Empty<PlaybackNote>();
        private string? portraitSource;
        private readonly object portraitLock = new object();
        private int userSnapDiv = -2;
        private int userKey => DocManager.Inst.ProjectDoc.Key;

        public NotesViewModel() {
            Selection = new NoteSelectionViewModel(() => PartId);
            SnapDivs = new List<MenuItemViewModel>();
            SetSnapUnitCommand = ReactiveCommand.Create<int>(div => {
                userSnapDiv = div;
                UpdateSnapDiv();
            });

            Keys = new List<MenuItemViewModel>();
            SetKeyCommand = ReactiveCommand.Create<int>(key => {
                DocManager.Inst.ExecuteDocEdit(
                    doc => Core.Doc.ProjectDocReducers.SetKey(doc, key),
                    nameKey: "command.project.key");
                UpdateKey();
            });

            viewportTicks = this.WhenAnyValue(x => x.Bounds, x => x.TickWidth)
                .Select(v => v.Item1.Width / Math.Max(v.Item2, ViewConstants.TickWidthMin))
                .ToProperty(this, x => x.ViewportTicks);
            viewportTracks = this.WhenAnyValue(x => x.Bounds, x => x.TrackHeight)
                .Select(v => v.Item1.Height / v.Item2)
                .ToProperty(this, x => x.ViewportTracks);
            smallChangeX = this.WhenAnyValue(x => x.ViewportTicks)
                .Select(w => w / 8)
                .ToProperty(this, x => x.SmallChangeX);
            smallChangeY = this.WhenAnyValue(x => x.ViewportTracks)
                .Select(h => h / 8)
                .ToProperty(this, x => x.SmallChangeY);
            this.WhenAnyValue(x => x.Bounds)
                .Subscribe(_ => {
                    OnXZoomed(new Point(), 0);
                    OnYZoomed(new Point(), 0);
                });

            this.WhenAnyValue(x => x.TickWidth)
                .Subscribe(tickWidth => {
                    UpdateSnapDiv();
                    SetPlayPos(DocManager.Inst.playPosTick, false);
                });
            this.WhenAnyValue(x => x.TickOffset)
                .Subscribe(tickOffset => {
                    SetPlayPos(DocManager.Inst.playPosTick, false);
                });
            this.WhenAnyValue(x => x.ExpBounds, x => x.PrimaryKey)
                .Subscribe(t => {
                    ExpressionDescriptorDoc? descriptor = null;
                    if (t.Item2 != null) {
                        var doc = DocManager.Inst.ProjectDoc;
                        var partDoc = CurrentPartDoc;
                        if (partDoc != null && doc.TryGetTrackExpression(partDoc.TrackNo, t.Item2, out var trackDesc)) {
                            descriptor = trackDesc;
                        } else if (doc.TryGetExpression(t.Item2, out var projDesc)) {
                            descriptor = projDesc;
                        }
                    }
                    if (descriptor != null) {
                        if (descriptor.Type == UExpressionType.Options) {
                            int numOptions = Math.Max(descriptor.Options.Length, 1);
                            ExpTrackHeight = t.Item1.Height / numOptions;
                            ExpShadowOpacity = 0;
                        } else {
                            ExpTrackHeight = 0;
                        }
                        ShowCurveToolbar = descriptor.Type == UExpressionType.Curve;
                    } else {
                        ExpTrackHeight = 0;
                        ExpShadowOpacity = 0.3;
                        ShowCurveToolbar = false;
                    }
                });
            SnapDivs.Clear();
            SnapDivs.Add(new MenuItemViewModel {
                Header = ThemeManager.GetString("pianoroll.toggle.snap.auto"),
                Command = SetSnapUnitCommand,
                CommandParameter = -2,
            });
            SnapDivs.Add(new MenuItemViewModel {
                Header = ThemeManager.GetString("pianoroll.toggle.snap.autotriplet"),
                Command = SetSnapUnitCommand,
                CommandParameter = -3,
            });
            SnapDivs.AddRange(MusicMath.GetSnapDivs(DocManager.Inst.ProjectDoc.Resolution)
                .Select(div => new MenuItemViewModel {
                    Header = $"1/{div}",
                    Command = SetSnapUnitCommand,
                    CommandParameter = div,
                }));
            Keys.Clear();
            Keys.AddRange(MusicMath.KeysInOctave
                .Select((key, index) => new MenuItemViewModel {
                    Header = $"1={key.Item1}",
                    Command = SetKeyCommand,
                    CommandParameter = index,
                }));

            ShowTips = Preferences.Default.ShowTips;
            IsSnapOn = true;
            SnapDivText = string.Empty;
            KeyText = string.Empty;

            PlayTone = Preferences.Default.PlayTone;
            this.WhenAnyValue(x => x.PlayTone)
             .Subscribe(playTone => {
                 Preferences.Default.PlayTone = playTone;
                 Preferences.Save();
             });
            ApplyLivePitchModeFromPreferences();
            this.WhenAnyValue(x => x.LivePitchNormal)
                .Subscribe(checkedNormal => {
                    if (livePitchSyncing) {
                        return;
                    }
                    if (checkedNormal) {
                        SetLivePitchMode(LivePitchMode.Normal);
                    } else if (Preferences.Default.RealTimePitchMode == (int)LivePitchMode.Normal) {
                        SetLivePitchMode(LivePitchMode.Off);
                    }
                });
            this.WhenAnyValue(x => x.LivePitchFast)
                .Subscribe(checkedFast => {
                    if (livePitchSyncing) {
                        return;
                    }
                    if (checkedFast) {
                        SetLivePitchMode(LivePitchMode.Fast);
                    } else if (Preferences.Default.RealTimePitchMode == (int)LivePitchMode.Fast) {
                        SetLivePitchMode(LivePitchMode.Off);
                    }
                });
            MergeNearbyPhrases = Preferences.Default.DiffSingerMergeNearbyPhrases;
            this.WhenAnyValue(x => x.MergeNearbyPhrases)
                .Subscribe(merge => {
                    // The reactive idiom echoes the initial value on subscribe;
                    // skip it so startup does not re-validate the project.
                    if (Preferences.Default.DiffSingerMergeNearbyPhrases == merge) {
                        return;
                    }
                    Preferences.Default.DiffSingerMergeNearbyPhrases = merge;
                    Preferences.Save();
                    // Phrase grouping is baked in at validate time, so re-validate
                    // to re-group every DiffSinger part, then let the background
                    // (pre-)render pick up the new phrase hashes.
                    DocManager.Inst.ExecuteCmd(new ValidateProjectNotification());
                    DocManager.Inst.ExecuteCmd(new PreRenderNotification());
                });
            ShowVibrato = Preferences.Default.ShowVibrato;
            this.WhenAnyValue(x => x.ShowVibrato)
            .Subscribe(showVibrato => {
                Preferences.Default.ShowVibrato = showVibrato;
                Preferences.Save();
            });
            ShowPitch = Preferences.Default.ShowPitch;
            this.WhenAnyValue(x => x.ShowPitch)
            .Subscribe(showPitch => {
                Preferences.Default.ShowPitch = showPitch;
                Preferences.Save();
            });
            ShowFinalPitch = Preferences.Default.ShowFinalPitch;
            this.WhenAnyValue(x => x.ShowFinalPitch)
            .Subscribe(showFinalPitch => {
                Preferences.Default.ShowFinalPitch = showFinalPitch;
                Preferences.Save();
            });
            ShowWaveform = Preferences.Default.ShowWaveform;
            this.WhenAnyValue(x => x.ShowWaveform)
            .Subscribe(showWaveform => {
                Preferences.Default.ShowWaveform = showWaveform;
                Preferences.Save();
            });
            ShowPhoneme = Preferences.Default.ShowPhoneme;
            this.WhenAnyValue(x => x.ShowPhoneme)
            .Subscribe(showPhoneme => {
                Preferences.Default.ShowPhoneme = showPhoneme;
                Preferences.Save();
            });
            ShowExpressions = Preferences.Default.ShowExpressions;
            this.WhenAnyValue(x => x.ShowExpressions)
            .Subscribe(showExpressions => {
                ExpHeightMin = showExpressions
                    ? ViewConstants.ExpHeightMin : 0;
                ExpHeightMax = showExpressions
                    ? ViewConstants.ExpHeightMax : 0;
                Preferences.Default.ShowExpressions = showExpressions;
                Preferences.Save();
            });
            ShowNoteParams = Preferences.Default.ShowNoteParams;
            this.WhenAnyValue(x => x.ShowNoteParams)
            .Subscribe(showNoteParams => {
                Preferences.Default.ShowNoteParams = showNoteParams;
                Preferences.Save();
            });
            ShowPlaybackNoteHighlight = Preferences.Default.ShowPlaybackNoteHighlight;
            ShowPlaybackNoteBounce = Preferences.Default.ShowPlaybackNoteBounce;

            TickWidth = ViewConstants.PianoRollTickWidthDefault;
            TrackHeight = ViewConstants.NoteHeightDefault;
            TrackOffset = 4 * 12 + 6;
            if (Preferences.Default.ShowTips) {
                Preferences.Default.ShowTips = false;
                Preferences.Save();
            }
            PrimaryKey = Core.Format.Ustx.VEL;
            SecondaryKey = Core.Format.Ustx.VOL;

            HitTest = new NotesViewModelHitTest(this);
            DocManager.Inst.AddSubscriber(this);

            this.WhenAnyValue(x => x.Part)
                .Subscribe(p => {
                    PartId = p?.Id;
                    if (p != null) {
                        MessageBus.Current.SendMessage(new PianoRollOpenPartChangedEvent(p.Id));
                        PublishPianoRollViewport();
                    }
                });

            this.WhenAnyValue(x => x.TickOffset, x => x.ViewportTicks, x => x.Bounds)
                .Subscribe(_ => PublishPianoRollViewport());

            MessageBus.Current.Listen<PianorollRefreshEvent>()
                .Subscribe(e => {
                    switch (e.refreshItem) {
                        case "Part":
                            if (PartId is not Guid pid) {
                                UnloadPart();
                            } else {
                                LoadPart(pid);
                            }
                            break;
                        case "Portrait":
                            LoadPortrait(PartId);
                            break;
                        case "TrackColor":
                            LoadTrackColor(PartId);
                            break;
                        case "PlaybackNoteHighlight":
                            ShowPlaybackNoteHighlight = Preferences.Default.ShowPlaybackNoteHighlight;
                            break;
                        case "PlaybackNoteBounce":
                            ShowPlaybackNoteBounce = Preferences.Default.ShowPlaybackNoteBounce;
                            break;
                    }
                });
            MessageBus.Current.Listen<CurveSelectionEvent>()
                .Subscribe(e => {
                    Selection.SelectNone();
                    MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));
                });
            MessageBus.Current.Listen<CurveCopyEvent>()
                .Subscribe(e => {
                    DocManager.Inst.NotesClipboard?.Clear();
                });
        }

        private void UpdateSnapDiv() {
            if (userSnapDiv > 0) {
                SnapDiv = userSnapDiv;
                SnapDivText = $"1/{userSnapDiv}";
                return;
            }
            MusicMath.GetSnapUnit(
                DocManager.Inst.ProjectDoc.Resolution,
                ViewConstants.PianoRollMinTicklineWidth / TickWidth,
                userSnapDiv % 3 == 0,
                out int ticks,
                out int div);
            SnapDiv = div;
            SnapDivText = $"(1/{div})";
        }

        private void UpdateKey() {
            Key = userKey;
            KeyText = "1=" + MusicMath.KeysInOctave[userKey].Item1;
        }

        public void OnXZoomed(Point position, double delta) {
            bool recenter = true;
            if (TickOffset == HScrollBarMin && position.X < 0.1) {
                recenter = false;
            }
            double center = TickOffset + position.X * ViewportTicks;
            double tickWidth = TickWidth * (1.0 + delta * 2);
            tickWidth = Math.Clamp(tickWidth, ViewConstants.PianoRollTickWidthMin, ViewConstants.PianoRollTickWidthMax);
            tickWidth = Math.Max(tickWidth, Bounds.Width / TickCount);
            TickWidth = tickWidth;
            double tickOffset = recenter
                    ? center - position.X * ViewportTicks
                    : TickOffset;
            TickOffset = ClampTickOffset(tickOffset);
            Notify();
        }

        public void OnYZoomed(Point position, double delta) {
            double center = TrackOffset + position.Y * ViewportTracks;
            double trackHeight = TrackHeight * (1.0 + delta * 2);
            trackHeight = Math.Clamp(trackHeight, ViewConstants.NoteHeightMin, ViewConstants.NoteHeightMax);
            trackHeight = Math.Max(trackHeight, Bounds.Height / TrackCount);
            TrackHeight = trackHeight;
            double trackOffset = center - position.Y * ViewportTracks;
            TrackOffset = Math.Clamp(trackOffset, 0, VScrollBarMax);
            Notify();
        }

        private void Notify() {
            this.RaisePropertyChanged(nameof(TickCount));
            this.RaisePropertyChanged(nameof(HScrollBarMin));
            this.RaisePropertyChanged(nameof(HScrollBarMax));
            this.RaisePropertyChanged(nameof(ViewportTicks));
            this.RaisePropertyChanged(nameof(TrackCount));
            this.RaisePropertyChanged(nameof(VScrollBarMax));
            this.RaisePropertyChanged(nameof(ViewportTracks));
            PublishPianoRollViewport();
        }

        void PublishPianoRollViewport() {
            if (PartId == null || ViewportTicks <= 0) {
                MessageBus.Current.SendMessage(new PianoRollViewportChangedEvent(0, 0));
                return;
            }
            MessageBus.Current.SendMessage(new PianoRollViewportChangedEvent(TickOffset, ViewportTicks));
        }

        /// <summary>
        /// Convert mouse position in piano roll window to tick in part
        /// </summary>
        /// <param name="point">Mouse position</param>
        /// <returns>Tick position related to the beginning of the part</returns>
        public int PointToTick(Point point) {
            return (int)(point.X / TickWidth + TickOffset);
        }

        public void TickToLineTick(int tick, out int left, out int right) {
            if (SnapTicks.Count == 0) {
                left = 0;
                right = DocManager.Inst.ProjectDoc.Resolution;
                return;
            }
            int index = SnapTicks.BinarySearch(tick + TickOrigin);
            if (index < 0) {
                index = ~index - 1;
            }
            if (0 >= SnapTicks.Count - 2) {
                left = right = tick;
                return;
            }
            index = Math.Clamp(index, 0, SnapTicks.Count - 2);
            left = SnapTicks[index] - TickOrigin;
            right = SnapTicks[index + 1] - TickOrigin;
        }

        public void PointToLineTick(Point point, out int left, out int right) {
            int tick = PointToTick(point);
            TickToLineTick(tick, out left, out right);
        }

        public int PointToTone(Point point) {
            return ViewConstants.MaxTone - 1 - (int)(point.Y / TrackHeight + TrackOffset);
        }
        public double PointToToneDouble(Point point) {
            return ViewConstants.MaxTone - 1 - (point.Y / TrackHeight + TrackOffset) + 0.5;
        }
        public Point TickToneToPoint(double tick, double tone) {
            return new Point(
                (tick - TickOffset) * TickWidth,
                (ViewConstants.MaxTone - 1 - tone - TrackOffset) * TrackHeight);
        }
        public Point TickToneToPoint(Vector2 tickTone) {
            return TickToneToPoint(tickTone.X, tickTone.Y);
        }
        public Size TickToneToSize(double ticks, double tone) {
            return new Size(ticks * TickWidth, tone * TrackHeight);
        }

        public Core.Doc.NoteDoc? MaybeAddNote(Point point, bool useLastLength) {
            if (PartId is not Guid partId) {
                return null;
            }
            int tone = PointToTone(point);
            if (tone >= ViewConstants.MaxTone || tone < 0) {
                return null;
            }
            int snapUnit = DocManager.Inst.ProjectDoc.Resolution * 4 / SnapDiv;
            int tick = PointToTick(point);
            // The piano roll also shows the track before the open part, where its notes can't go.
            if (tick < 0) {
                return null;
            }
            int snappedTick = (int)Math.Floor((double)tick / snapUnit) * snapUnit;
            var note = Core.Doc.NoteDoc.CreateDefault(tone, snappedTick,
                useLastLength ? _lastNoteLength : IsSnapOn ? snapUnit : 15);
            DocManager.Inst.ExecuteCmd(new AddNoteCommand(partId, note));
            return note;
        }

        private void LoadPart(Guid partId, UPart? legacyPart = null) {
            var doc = DocManager.Inst.ProjectDoc;
            if (!doc.TryGetVoicePart(partId, out var vp)) {
                return;
            }
            UnloadPart();
            Part = legacyPart as UVoicePart ?? new UVoicePart {
                Id = vp.Id,
                name = vp.Name,
                trackNo = vp.TrackNo,
                position = vp.Position,
                Duration = vp.Duration,
            };
            OnPartModified();
            LoadPortrait(partId);
            LoadWindowTitle(partId);
            LoadTrackColor(partId);
            UpdateKey();
        }

        //If PortraitHeight is 0, the default behaviour is resizing any image taller than 800px to 800px,
        //and keeping the sizes of images shorter than 800px unchanged.
        //If PortraitHeight isn't 0, then the image will be resized to the specified height.
        private Bitmap ResizePortrait(Bitmap Portrait, int PortraitHeight) {
            int targetHeight;
            if (PortraitHeight == 0) {
                if (Portrait.Size.Height > 800) {
                    targetHeight = 800;
                } else {
                    return Portrait;
                }
            } else {
                targetHeight = PortraitHeight;
            }
            int targetWidth = (int)Math.Round(targetHeight * Portrait.Size.Width / Portrait.Size.Height);
            if (targetWidth == 0) {
                targetWidth = 1;
            }
            return Portrait.CreateScaledBitmap(new PixelSize(targetWidth, targetHeight));
        }

        private void LoadPortrait(Guid? partId) {
            var doc = DocManager.Inst.ProjectDoc;
            if (partId is not Guid id || !doc.TryGetVoicePart(id, out var partDoc) ||
                doc.GetTrackByNo(partDoc.TrackNo) is not { } trackDoc) {
                lock (portraitLock) {
                    Avatar = null;
                    Portrait = null;
                    portraitSource = null;
                }
                return;
            }
            var singer = !string.IsNullOrEmpty(trackDoc.SingerId)
                ? SingerManager.Inst.GetSinger(trackDoc.SingerId)
                : null;
            lock (portraitLock) {
                Avatar?.Dispose();
                Avatar = null;
                if (singer != null && singer.AvatarData != null && Preferences.Default.ShowIcon) {
                    try {
                        using (var stream = new MemoryStream(singer.AvatarData)) {
                            Avatar = new Bitmap(stream);
                        }
                    } catch (Exception e) {
                        Avatar?.Dispose();
                        Avatar = null;
                        Log.Error(e, $"Failed to load Avatar {singer.Avatar}");
                    }
                }
            }
            if (singer == null || string.IsNullOrEmpty(singer.Portrait) || !Preferences.Default.ShowPortrait) {
                lock (portraitLock) {
                    Portrait = null;
                    portraitSource = null;
                }
                return;
            }
            if (portraitSource != singer.Portrait) {
                lock (portraitLock) {
                    Portrait?.Dispose();
                    Portrait = null;
                    portraitSource = null;
                }
                PortraitMask = new SolidColorBrush(Avalonia.Media.Colors.White, singer.PortraitOpacity);
                Task.Run(() => {
                    lock (portraitLock) {
                        try {
                            var data = singer.LoadPortrait();
                            if (data == null) {
                                Portrait = null;
                                portraitSource = null;
                            } else {
                                using (var stream = new MemoryStream(data)) {
                                    Portrait = ResizePortrait(new Bitmap(stream), singer.PortraitHeight);
                                    portraitSource = singer.Portrait;
                                }
                            }
                        } catch (Exception e) {
                            Portrait?.Dispose();
                            Portrait = null;
                            portraitSource = null;
                            Log.Error(e, $"Failed to load Portrait {singer.Portrait}");
                        }
                    }
                });
            }
        }
        private void LoadWindowTitle(Guid? partId) {
            var doc = DocManager.Inst.ProjectDoc;
            if (partId is not Guid id || !doc.TryGetVoicePart(id, out var partDoc) ||
                doc.GetTrackByNo(partDoc.TrackNo) is not { } trackDoc) {
                WindowTitle = "Piano Roll";
                return;
            }
            WindowTitle = trackDoc.TrackName + " - " + partDoc.Name;
        }

        private void LoadTrackColor(Guid? partId) {
            var doc = DocManager.Inst.ProjectDoc;
            if (partId is not Guid id || !doc.TryGetVoicePart(id, out var partDoc) ||
                doc.GetTrackByNo(partDoc.TrackNo) is not { } trackDoc) {
                TrackAccentColor = ThemeManager.GetTrackColor("Blue").AccentColor;
                ThemeManager.ChangePianorollColor("Blue");
                return;
            }
            TrackAccentColor = ThemeManager.GetTrackColor(trackDoc.TrackColor).AccentColor;
            string name = Preferences.Default.UseTrackColor
                ? trackDoc.TrackColor
                : "Blue";
            ThemeManager.ChangePianorollColor(name);
        }

        private void UnloadPart() {
            DeselectNotes();
            Part = null;
            playbackNotes = Array.Empty<PlaybackNote>();
            LoadPortrait(null);
            LoadWindowTitle(null);
        }

        private void OnPartModified() {
            var partDoc = CurrentPartDoc;
            if (partDoc == null) {
                return;
            }
            TickOrigin = partDoc.Position;
            UpdateIsDiffSinger();
            Notify();
            // The other parts' notes are indexed relative to the open part.
            RebuildPlaybackNoteIndex();
        }

        void UpdateIsDiffSinger() {
            var partDoc = CurrentPartDoc;
            var trackDoc = partDoc != null ? DocManager.Inst.ProjectDoc.GetTrackByNo(partDoc.TrackNo) : null;
            if (trackDoc == null) {
                IsDiffSinger = false;
                return;
            }
            var renderer = Renderers.ResolveRenderer(trackDoc);
            IsDiffSinger = renderer != null && renderer.SingerType == USingerType.DiffSinger;
        }

        private void DeselectNote(UNote note) {
            if (Selection.Remove(note)) {
                MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));
            }
        }

        public void DeselectNotes() {
            Selection.SelectNone();
            MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));
        }

        public void ToggleSelectNote(UNote note) => ToggleSelectNote(note.Id);

        public void ToggleSelectNote(Guid noteId) {
            /// <summary>
            /// Change the selection state of a note without affecting the selection state of the other notes.
            /// Add it to selection if it isn't selected, or deselect it if it is already selected.
            /// </summary>
            if (PartId == null) {
                return;
            }
            if (Selection.Contains(noteId)) {
                if (Selection.Remove(noteId)) {
                    MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));
                }
            } else {
                SelectNote(noteId, false);
            }
        }

        public void SelectNote(UNote note) {
            /// <summary>
            /// Select a note and deselect all the other notes.
            /// </summary>
            SelectNote(note.Id, true);
        }
        public void SelectNote(UNote note, bool deselectExisting) => SelectNote(note.Id, deselectExisting);

        public void SelectNote(Guid noteId, bool deselectExisting = true) {
            if (PartId == null) {
                return;
            }
            if (deselectExisting ? Selection.Select(noteId) : Selection.Add(noteId)) {
                MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));
            }
        }
        public void MoveSelection(int delta) {
            if (Selection.Move(delta)) {
                MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));
                if (Selection.HeadDoc is { } head) {
                    ScrollIntoView(head);
                }
            }
        }
        public void ExtendSelection(int delta) {
            if (Selection.Resize(delta)) {
                MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));
                if (Selection.HeadDoc is { } head) {
                    ScrollIntoView(head);
                }
            }
        }
        public void ExtendSelection(UNote note) {
            if (Selection.SelectTo(note)) {
                MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));
            }
        }

        public void MoveCursor(int delta) {
            if (!Selection.IsEmpty) {
                MoveSelection(delta);
                return;
            }
            var partDoc = CurrentPartDoc;
            if (partDoc == null || partDoc.Notes.Length == 0) {
                return;
            }
            var centerTick = TickOffset + ViewportTicks * 0.5;
            // get closest note to center, without going over
            int idx = 0;
            while (idx + 1 < partDoc.Notes.Length &&
                (partDoc.Notes[idx].Position < TickOffset || partDoc.Notes[idx + 1].Position < centerTick)) {
                idx++;
            }
            var target = partDoc.Notes[idx];
            SelectNote(target.Id);
            ScrollIntoView(target);
        }

        public void SelectAllNotes() {
            if (PartId == null) {
                return;
            }
            Selection.SelectAll();
            MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));
        }

        public void SelectNotesUntil(UNote note) => SelectNotesUntil(note.Id);

        public void SelectNotesUntil(Guid noteId) {
            var partDoc = CurrentPartDoc;
            if (partDoc == null) {
                return;
            }
            if (Selection.IsEmpty) {
                SelectNote(noteId);
                return;
            }
            int thisIndex = -1;
            int rangeStart = -1;
            int rangeEndInclusive = -1;
            for (int i = 0; i < partDoc.Notes.Length; i++) {
                var id = partDoc.Notes[i].Id;
                if (id == noteId) {
                    thisIndex = i;
                }
                if (Selection.Contains(id)) {
                    if (rangeStart < 0) {
                        rangeStart = i;
                    }
                    rangeEndInclusive = i;
                }
            }
            if (thisIndex < 0 || rangeStart < 0) {
                return;
            }
            int rangeToAddStart = Math.Min(thisIndex, rangeStart);
            int rangeToAddEndInclusive = Math.Max(thisIndex, rangeEndInclusive);
            var idsToAdd = new List<Guid>(rangeToAddEndInclusive - rangeToAddStart + 1);
            for (int i = rangeToAddStart; i <= rangeToAddEndInclusive; i++) {
                idsToAdd.Add(partDoc.Notes[i].Id);
            }
            if (Selection.AddIds(idsToAdd)) {
                MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));
            }
        }

        public void TempSelectNotes(int x0, int x1, int y0, int y1) {
            var partDoc = CurrentPartDoc;
            if (partDoc == null) {
                return;
            }
            var tempIds = new List<Guid>();
            for (int i = 0; i < partDoc.Notes.Length; i++) {
                var note = partDoc.Notes[i];
                if (note.End > x0 && note.Position < x1 && note.Tone > y0 && note.Tone <= y1) {
                    tempIds.Add(note.Id);
                }
            }
            Selection.SetTemporarySelectionIds(tempIds);
            MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));
        }

        public void CommitTempSelectNotes() {
            Selection.CommitTemporarySelection();
            MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));
        }

        public void CleanupSelectedNotes() {
            Selection.Cleanup();
        }

        public void InsertNote() {
            if (PartId is not Guid partId) {
                return;
            }

            int snapUnit = DocManager.Inst.ProjectDoc.Resolution * 4 / SnapDiv;

            var fromNote = Selection.LastDocOrDefault();
            int DEFAULT_TONE = 12 * 5; // C4
            int tone = fromNote?.Tone ?? DEFAULT_TONE;
            int tick = fromNote?.End ?? (int)TickOffset;
            int dur = fromNote?.Duration ?? snapUnit;
            DocManager.Inst.StartUndoGroup("command.note.add");
            var note = NoteDoc.CreateDefault(tone, tick, dur);
            DocManager.Inst.ExecuteCmd(new AddNoteCommand(partId, note));
            SelectNote(note.Id);
            DocManager.Inst.EndUndoGroup();
        }

        public void TransposeSelection(int deltaNoteNum) {
            if (PartId is not Guid partId || Selection.IsEmpty) {
                return;
            }
            var selectedNotes = Selection.ResolveSelectedDocs();
            if (selectedNotes.Count == 0 || selectedNotes.Any(note => note.Tone + deltaNoteNum <= 0 || note.Tone + deltaNoteNum >= ViewConstants.MaxTone)) {
                return;
            }
            DocManager.Inst.StartUndoGroup("command.note.move");
            DocManager.Inst.ExecuteCmd(new MoveNoteCommand(partId, selectedNotes.Select(n => n.Id), 0, deltaNoteNum));
            DocManager.Inst.EndUndoGroup();
        }
        public void MoveSelectedNotes(int deltaTicks) {
            if (PartId is not Guid partId || Selection.IsEmpty) {
                return;
            }
            var selectedNotes = Selection.ResolveSelectedDocs();
            if (selectedNotes.Count == 0) {
                return;
            }
            var delta = Math.Max(deltaTicks, -selectedNotes[0].Position);

            DocManager.Inst.StartUndoGroup("command.note.move");
            DocManager.Inst.ExecuteCmd(new MoveNoteCommand(partId, selectedNotes.Select(n => n.Id), delta, 0));
            DocManager.Inst.EndUndoGroup();
        }

        public void ResizeSelectedNotes(int deltaTicks) {
            if (PartId is not Guid partId || Selection.IsEmpty) {
                return;
            }
            var selectedNotes = Selection.ResolveSelectedDocs();
            if (selectedNotes.Count == 0) {
                return;
            }

            // ignore if change would make a note smaller than minimal size
            if (deltaTicks < 0) {
                int smallestDuration = selectedNotes.Min(n => n.Duration);
                int snapUnit = DocManager.Inst.ProjectDoc.Resolution * 4 / SnapDiv;
                int minNoteTicks = IsSnapOn ? snapUnit : 15;

                if (smallestDuration + deltaTicks < minNoteTicks) {
                    return;
                }
            }
            DocManager.Inst.StartUndoGroup("command.note.edit");
            DocManager.Inst.ExecuteCmd(new ResizeNoteCommand(partId, selectedNotes.Select(n => n.Id), deltaTicks));
            DocManager.Inst.EndUndoGroup();
        }

        public void MergeSelectedNotes() {
            if (PartId is not Guid partId || Selection.IsEmpty || Selection.Count <= 1) {
                return;
            }
            var notes = Selection.ResolveSelectedDocs();
            if (notes.Count <= 1) {
                return;
            }
            notes.Sort((a, b) => a.Position.CompareTo(b.Position));
            // Ignore slur lyrics
            var mergedLyrics = string.Join("", notes.Select(x => x.Lyric).Where(l => !l.StartsWith("+")));
            if (mergedLyrics == "") { // If all notes are slur, the merged note is single slur note
                mergedLyrics = notes[0].Lyric;
            }
            DocManager.Inst.StartUndoGroup("command.note.edit");
            DocManager.Inst.ExecuteCmd(new ChangeNoteLyricCommand(partId, notes[0].Id, mergedLyrics));
            DocManager.Inst.ExecuteCmd(new ResizeNoteCommand(partId, notes[0].Id, notes[^1].End - notes[0].End));
            DocManager.Inst.ExecuteCmd(new RemoveNoteCommand(partId, notes.Skip(1).Select(n => n.Id)));
            DocManager.Inst.EndUndoGroup();
        }

        internal void DeleteSelectedNotes() {
            if (PartId is not Guid partId || Selection.IsEmpty) {
                return;
            }
            DocManager.Inst.StartUndoGroup("command.note.delete");
            DocManager.Inst.ExecuteCmd(new RemoveNoteCommand(partId, Selection.SelectedIds.ToArray()));
            DocManager.Inst.EndUndoGroup();
        }

        public void CopyNotes() {
            if (PartId != null && !Selection.IsEmpty) {
                DocManager.Inst.NotesClipboard = Selection.ToDocList();
            }
        }

        public void CutNotes() {
            if (PartId is Guid partId && !Selection.IsEmpty) {
                var selectedDocs = Selection.ToDocList();
                if (selectedDocs.Count > 0) {
                    DocManager.Inst.NotesClipboard = selectedDocs;
                    DocManager.Inst.StartUndoGroup("command.note.delete");
                    DocManager.Inst.ExecuteCmd(new RemoveNoteCommand(partId, selectedDocs.Select(n => n.Id).ToArray()));
                    DocManager.Inst.EndUndoGroup();
                }
            }
        }

        public void PasteNotes() {
            var doc = DocManager.Inst.ProjectDoc;
            if (PartId is Guid partId && doc.TryGetVoicePart(partId, out var partDoc) &&
                DocManager.Inst.NotesClipboard != null && DocManager.Inst.NotesClipboard.Count > 0) {
                int snapUnit = doc.Resolution * 4 / SnapDiv;
                int left = (DocManager.Inst.playPosTick / snapUnit) * snapUnit;
                int minPosition = DocManager.Inst.NotesClipboard.Min(note => note.Position);
                //If PlayPos is before the beginning of the part, don't paste.
                if (left < partDoc.Position) {
                    return;
                }
                int offset = left - minPosition - partDoc.Position;
                var pasted = DocManager.Inst.NotesClipboard
                    .Select(note => note with { Id = Guid.NewGuid(), Position = note.Position + offset })
                    .ToList();
                DocManager.Inst.StartUndoGroup("command.note.paste");
                DocManager.Inst.ExecuteCmd(new AddNoteCommand(partId, pasted));
                var afterPasteDoc = DocManager.Inst.ProjectDoc;
                if (afterPasteDoc.TryGetVoicePart(partId, out var afterPasteVp)) {
                    int minDurTick = afterPasteVp.GetMinDurTick(afterPasteDoc);
                    if (afterPasteVp.Duration < minDurTick) {
                        DocManager.Inst.ExecuteCmd(new ResizeVoicePartCommand(afterPasteVp.Id, minDurTick - afterPasteVp.Duration, false));
                    }
                }
                DocManager.Inst.EndUndoGroup();
                Selection.SelectIds(pasted.Select(n => n.Id));
                MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));

                var note = pasted[0];
                if (left < TickOffset || TickOffset + ViewportTicks < note.Position + note.Duration + partDoc.Position) {
                    TickOffset = ClampTickOffset(note.Position + note.Duration * 0.5 - ViewportTicks * 0.5);
                }
            }
        }

        /// <summary>
        /// Paste notes but only keep tone, relative position, duration and lyric.
        /// </summary>
        public void PastePlainNotes() {
            var doc = DocManager.Inst.ProjectDoc;
            if (PartId is Guid partId && doc.TryGetVoicePart(partId, out var partDoc) &&
                DocManager.Inst.NotesClipboard != null && DocManager.Inst.NotesClipboard.Count > 0) {
                int snapUnit = doc.Resolution * 4 / SnapDiv;
                int left = (DocManager.Inst.playPosTick / snapUnit) * snapUnit;
                int minPosition = DocManager.Inst.NotesClipboard.Min(note => note.Position);
                //If PlayPos is before the beginning of the part, don't paste.
                if (left < partDoc.Position) {
                    return;
                }
                int offset = left - minPosition - partDoc.Position;
                var pasted = DocManager.Inst.NotesClipboard
                    .Select(note => Core.Doc.NoteDoc.CreateDefault(note.Tone, note.Position + offset, note.Duration, note.Lyric))
                    .ToList();
                DocManager.Inst.StartUndoGroup("command.note.paste");
                DocManager.Inst.ExecuteCmd(new AddNoteCommand(partId, pasted));
                var afterPasteDoc = DocManager.Inst.ProjectDoc;
                if (afterPasteDoc.TryGetVoicePart(partId, out var afterPasteVp)) {
                    int minDurTick = afterPasteVp.GetMinDurTick(afterPasteDoc);
                    if (afterPasteVp.Duration < minDurTick) {
                        DocManager.Inst.ExecuteCmd(new ResizeVoicePartCommand(afterPasteVp.Id, minDurTick - afterPasteVp.Duration, false));
                    }
                }
                DocManager.Inst.EndUndoGroup();
                Selection.SelectIds(pasted.Select(n => n.Id));
                MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));

                var note = pasted[0];
                if (left < TickOffset || TickOffset + ViewportTicks < note.Position + note.Duration + partDoc.Position) {
                    TickOffset = ClampTickOffset(note.Position + note.Duration * 0.5 - ViewportTicks * 0.5);
                }
            }
        }

        public async void PasteSelectedParams(Window window) {
            if (PartId is Guid partId && DocManager.Inst.NotesClipboard != null && DocManager.Inst.NotesClipboard.Count > 0) {
                var selectedIds = Selection.ToDocList().Select(n => n.Id).ToList();
                if (selectedIds.Count == 0) {
                    return;
                }

                var dialog = new PasteParamDialog();
                var vm = new PasteParamViewModel();
                dialog.DataContext = vm;
                await dialog.ShowDialog(window);

                if (dialog.Apply) {
                    var clipboard = DocManager.Inst.NotesClipboard;
                    bool copyPitch = vm.Params.Count > 0 && vm.Params[0].IsSelected;
                    bool copyVibrato = vm.Params.Count > 1 && vm.Params[1].IsSelected;
                    var selectedExpAbbrs = new HashSet<string>();
                    for (int i = 2; i < vm.Params.Count; i++) {
                        if (vm.Params[i].IsSelected && !string.IsNullOrEmpty(vm.Params[i].Abbr)) {
                            selectedExpAbbrs.Add(vm.Params[i].Abbr);
                        }
                    }
                    DocManager.Inst.ExecuteDocEdit(current => {
                        var next = current;
                        int c = 0;
                        foreach (var targetId in selectedIds) {
                            var copyNote = clipboard[c];
                            next = Core.Doc.ProjectDocReducers.UpdateNote(next, partId, targetId, n => {
                                var updated = n;
                                if (copyPitch) {
                                    updated = updated with { Pitch = copyNote.Pitch };
                                }
                                if (copyVibrato) {
                                    updated = updated with { Vibrato = copyNote.Vibrato };
                                }
                                if (selectedExpAbbrs.Count > 0) {
                                    var builder = System.Collections.Immutable.ImmutableArray.CreateBuilder<Core.Doc.NoteExpressionDoc>();
                                    for (int j = 0; j < updated.PhonemeExpressions.Length; j++) {
                                        if (!selectedExpAbbrs.Contains(updated.PhonemeExpressions[j].Abbr)) {
                                            builder.Add(updated.PhonemeExpressions[j]);
                                        }
                                    }
                                    for (int j = 0; j < copyNote.PhonemeExpressions.Length; j++) {
                                        if (selectedExpAbbrs.Contains(copyNote.PhonemeExpressions[j].Abbr)) {
                                            builder.Add(copyNote.PhonemeExpressions[j]);
                                        }
                                    }
                                    updated = updated with { PhonemeExpressions = builder.ToImmutable() };
                                }
                                return updated;
                            });
                            c++;
                            if (c >= clipboard.Count) {
                                c = 0;
                            }
                        }
                        return next;
                    }, nameKey: "command.parameter.paste", validateOptions: new ValidateOptions {
                        SkipTiming = true,
                        PartId = partId,
                        SkipPhonemizer = !selectedExpAbbrs.Any(a =>
                            a is Core.Format.Ustx.ALT or Core.Format.Ustx.CLR or Core.Format.Ustx.SHFT or Core.Format.Ustx.VEL),
                    });
                }
            }
        }

        public void ToggleVibrato(UNote note) => ToggleVibrato(note.Id);

        public void ToggleVibrato(Guid noteId) {
            var partDoc = CurrentPartDoc;
            if (partDoc == null) {
                return;
            }
            NoteDoc? noteDoc = null;
            for (int i = 0; i < partDoc.Notes.Length; i++) {
                if (partDoc.Notes[i].Id == noteId) {
                    noteDoc = partDoc.Notes[i];
                    break;
                }
            }
            if (noteDoc == null) {
                return;
            }
            DocManager.Inst.StartUndoGroup("command.vibrato.edit");
            DocManager.Inst.ExecuteCmd(new VibratoLengthCommand(partDoc.Id, noteId, noteDoc.Vibrato.Length == 0 ? NotePresets.Default.DefaultVibrato.VibratoLength : 0));
            DocManager.Inst.EndUndoGroup();
        }

        public sealed record CurvePreview(
            IReadOnlyList<int> Xs,
            IReadOnlyList<int> Ys,
            IReadOnlyList<int>? RealXs = null,
            IReadOnlyList<int>? RealYs = null);

        private string? activeCurvePreviewKey;
        private CurvePreview? activeCurvePreview;

        public void SetActiveCurvePreview(string key, CurvePreview curve) {
            activeCurvePreviewKey = key;
            activeCurvePreview = curve;
        }

        public void ClearActiveCurvePreview() {
            activeCurvePreviewKey = null;
            activeCurvePreview = null;
        }

        public bool TryGetActiveCurvePreview(string key, out CurvePreview? curve) {
            if (activeCurvePreview != null && activeCurvePreviewKey == key) {
                curve = activeCurvePreview;
                return true;
            }
            curve = null;
            return false;
        }

        public void ClearPhraseCache() {
            var partDoc = CurrentPartDoc;
            if (partDoc != null && !Selection.IsEmpty) {
                var partId = partDoc.Id;
                var cacheClearedMsg = ThemeManager.GetString("progress.cachecleared");
                DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, ThemeManager.GetString("progress.clearingcache")));

                var selectedNotes = Selection.ResolveSelectedDocs();
                var phrases = AppSession.Current.WorkGraph.TryGetRenderPhrases(partId, out var livePhrases)
                    ? livePhrases.Where(phrase => selectedNotes.Any(note =>
                        phrase.notes.Any(rnote => rnote.position == partDoc.Position + note.Position - phrase.position
                                            && rnote.duration == note.Duration)))
                        .ToList()
                    : new List<RenderPhrase>();
                // The slot registry's per-part cache and session slots go back to pending.
                PlaybackManager.Inst.MixPlanner.EvictPart(partId);
                DocManager.Inst.ExecuteCmd(new WaveformReadyNotification());
                AppSession.Current.Lanes.Io.TryPost(() => {
                    foreach (var phrase in phrases) {
                        phrase.DeleteCacheFiles();
                        DocManager.Inst.Post(new PhraseRenderStateNotification(partId, phrase, false));
                    }
                    DocManager.Inst.Post(new ProgressBarNotification(0, cacheClearedMsg));
                });
            }
        }

        private void SetPlayPos(int tick, bool waitingRendering) {
            PlayPosWaitingRendering = waitingRendering;
            if (waitingRendering) {
                return;
            }
            tick -= CurrentPartDoc?.Position ?? 0;
            playPosTick = tick;
            PlayPosX = TickToneToPoint(tick, 0).X;
            PlayPosTick = tick;
            UpdateHighlight();
        }

        // The notes of the open part and of the other parts on its track, by where they start, with their
        // bounds in the open part's ticks, so playback highlights notes past the open part too.
        private void RebuildPlaybackNoteIndex() {
            var partDoc = CurrentPartDoc;
            if (partDoc == null) {
                playbackNotes = Array.Empty<PlaybackNote>();
                return;
            }
            var list = new List<PlaybackNote>(partDoc.Notes.Length);
            void AddPartNotes(VoicePartDoc vp, int offset, bool inOpenPart) {
                for (int i = 0; i < vp.Notes.Length; i++) {
                    var note = vp.Notes[i];
                    list.Add(new PlaybackNote(note.Position + offset, note.End + offset, note.Id, inOpenPart));
                }
            }
            AddPartNotes(partDoc, 0, true);
            foreach (var other in OtherPartsOnTrack) {
                AddPartNotes(other, other.Position - partDoc.Position, false);
            }
            list.Sort((a, b) => a.Left.CompareTo(b.Left));
            playbackNotes = list.ToArray();
        }

        record struct PlaybackNote(int Left, int Right, Guid NoteId, bool InOpenPart);

        /// <summary>
        /// The note at a tick of the open part, in it or in another part on its track, preferring the
        /// open part's where parts overlap.
        /// </summary>
        public Guid? FindVoiceNoteAtTick(int tick) {
            // The last note starting at or before the tick; notes that start earlier may still cover it.
            int low = 0;
            int high = playbackNotes.Length - 1;
            while (low <= high) {
                int mid = low + (high - low) / 2;
                if (playbackNotes[mid].Left <= tick) {
                    low = mid + 1;
                } else {
                    high = mid - 1;
                }
            }
            Guid? found = null;
            // Notes overlap only a little, by their portamento or where parts overlap, so a few steps
            // back reach the notes covering the tick.
            for (int i = high; i >= 0 && i > high - 8; i--) {
                var candidate = playbackNotes[i];
                if (candidate.Left <= tick && tick < candidate.Right) {
                    if (candidate.InOpenPart) {
                        return candidate.NoteId;
                    }
                    found ??= candidate.NoteId;
                }
            }
            return found;
        }

        private void UpdateHighlight() {
            if (DocManager.Inst.rangeEndTick > DocManager.Inst.rangeStartTick) {
                int partPos = CurrentPartDoc?.Position ?? 0;
                int left = DocManager.Inst.rangeStartTick - partPos;
                int right = DocManager.Inst.rangeEndTick - partPos;
                PlayPosHighlightX = TickToneToPoint(left, 0).X;
                PlayPosHighlightWidth = (right - left) * TickWidth;
            } else {
                TickToLineTick((int)(PlayPosX / TickWidth + TickOffset), out int left, out int right);
                PlayPosHighlightX = TickToneToPoint(left, 0).X;
                PlayPosHighlightWidth = (right - left) * TickWidth;
            }
        }

        private void FocusNote(Core.Doc.NoteDoc note) => FocusNote(note.Position, note.Duration, note.Tone);

        private void FocusNote(int position, int duration, int tone) {
            TickOffset = ClampTickOffset(position + duration * 0.5 - ViewportTicks * 0.5);
            TrackOffset = Math.Clamp(ViewConstants.MaxTone - tone + 2 - ViewportTracks * 0.5, 0, VScrollBarMax);
        }

        private void ScrollIntoView(NoteDoc note) {
            if (note.Position < TickOffset || note.End > TickOffset + ViewportTicks) {
                AutoScroll(TickToneToPoint(note.Position, 0).X);
            }
            var toneMargin = 4;
            var noteOffset = ViewConstants.MaxTone - note.Tone - 1;
            if (noteOffset < TrackOffset + toneMargin) {
                TrackOffset = Math.Max(noteOffset - toneMargin, 0);
            } else if (noteOffset > TrackOffset + ViewportTracks - toneMargin) {
                TrackOffset = Math.Min(noteOffset + toneMargin - ViewportTracks, VScrollBarMax);
            }
        }

        internal (Core.Doc.NoteDoc[], Core.Doc.NoteDoc[]) PrepareInsertLyrics() {
            if (PartId is not Guid partId || !DocManager.Inst.ProjectDoc.TryGetVoicePart(partId, out var partDoc)) {
                return (Array.Empty<Core.Doc.NoteDoc>(), Array.Empty<Core.Doc.NoteDoc>());
            }
            var selectedIds = Selection.SelectedIds;
            if (selectedIds.Count == 0) {
                // If no note is selected, InsertLyrics will apply to all notes in the part.
                return (partDoc.Notes.ToArray(), Array.Empty<Core.Doc.NoteDoc>());
            }
            int firstIndex = -1;
            var selected = new List<Core.Doc.NoteDoc>(selectedIds.Count);
            for (int i = 0; i < partDoc.Notes.Length; i++) {
                if (selectedIds.Contains(partDoc.Notes[i].Id)) {
                    if (firstIndex < 0) {
                        firstIndex = i;
                    }
                    selected.Add(partDoc.Notes[i]);
                }
            }
            if (firstIndex < 0) {
                return (partDoc.Notes.ToArray(), Array.Empty<Core.Doc.NoteDoc>());
            }
            var tail = new Core.Doc.NoteDoc[partDoc.Notes.Length - firstIndex];
            for (int i = 0; i < tail.Length; i++) {
                tail[i] = partDoc.Notes[firstIndex + i];
            }
            return (tail, selected.ToArray());
        }

        bool IsExpSupported(string expKey) {
            var doc = DocManager.Inst.ProjectDoc;
            var partDoc = CurrentPartDoc;
            if (partDoc == null || doc.GetTrackByNo(partDoc.TrackNo) is not { } trackDoc) {
                return true;
            }
            var renderer = Renderers.ResolveRenderer(trackDoc);
            if (renderer == null) {
                return true;
            }
            if (doc.TryGetTrackExpression(partDoc.TrackNo, expKey, out var descDoc)) {
                // Masked curves are for expression graphs, which read them whatever the renderer.
                return descDoc.Type == UExpressionType.MaskedCurve
                    || Renderers.SupportsExpression(renderer, descDoc);
            }
            return true;
        }

        public void OnNext(UCommand cmd, bool isUndo) {
            if (cmd is ExpCommand) {
                ClearActiveCurvePreview();
            }
            if (cmd is UNotification notif) {
                if (cmd is LoadPartNotification loadPart) {
                    ClearActiveCurvePreview();
                    var partId = loadPart.PartId;
                    if (DocManager.Inst.ProjectDoc.TryGetVoicePart(partId, out var partDoc)) {
                        LoadPart(partId, loadPart.part);
                        double tickOffset = loadPart.tick - partDoc.Position - Bounds.Width / TickWidth / 2;
                        // Centred on the tick, but within the part where it can be, so that opening a part
                        // near its start or end puts that edge at the side of the view, as before the view
                        // could scroll past the part.
                        tickOffset = Math.Clamp(tickOffset, 0, Math.Max(0, partDoc.Duration - ViewportTicks));
                        TickOffset = ClampTickOffset(tickOffset);
                    }
                    PrimaryKeyNotSupported = !IsExpSupported(PrimaryKey);
                } else if (cmd is LoadProjectNotification) {
                    ClearActiveCurvePreview();
                    UnloadPart();
                    LoadPortrait(null);
                    PrimaryKeyNotSupported = !IsExpSupported(PrimaryKey);
                } else if (cmd is SelectExpressionNotification selectExp) {
                    SecondaryKey = PrimaryKey;
                    PrimaryKey = selectExp.ExpKey;
                    PrimaryKeyNotSupported = !IsExpSupported(PrimaryKey);
                } else if (cmd is SetPlayPosTickNotification setPlayPosTick) {
                    SetPlayPos(setPlayPosTick.playPosTick, setPlayPosTick.waitingRendering);
                    if (!setPlayPosTick.pause || Preferences.Default.LockStartTime == 1) {
                        MaybeAutoScroll(PlayPosX);
                    }
                } else if (cmd is SetRangeSelectionNotification) {
                    UpdateHighlight();
                } else if (cmd is FocusNoteNotification focusNote) {
                    if (PartId is Guid openPartId && focusNote.PartId == openPartId &&
                        DocManager.Inst.ProjectDoc.TryGetVoicePart(openPartId, out var partDoc)) {
                        for (int i = 0; i < partDoc.Notes.Length; i++) {
                            if (partDoc.Notes[i].Id == focusNote.NoteId) {
                                FocusNote(partDoc.Notes[i]);
                                if (Selection.Count <= 1) {
                                    SelectNote(focusNote.NoteId);
                                }
                                break;
                            }
                        }
                    }
                } else if (cmd is ValidateProjectNotification || cmd is SingersRefreshedNotification) {
                    if (PartId != null) {
                        LoadPortrait(PartId);
                    }
                    UpdateKey();
                    OnPartModified();
                    RebuildPlaybackNoteIndex();
                    MessageBus.Current.SendMessage(new NotesRefreshEvent());
                } else if (cmd is PhonemizedNotification) {
                    OnPartModified();
                    RebuildPlaybackNoteIndex();
                    MessageBus.Current.SendMessage(new NotesRefreshEvent());
                } else if (notif is RealCurvesUpdatedNotification realCurvesNotif && Part != null && realCurvesNotif.PartId == Part.Id) {
                    MessageBus.Current.SendMessage(new RealCurveRefreshEvent());
                } else if (notif is RealCurveCoverageNotification coverageNotif && Part != null && coverageNotif.PartId == Part.Id) {
                    MessageBus.Current.SendMessage(new RealCurveRefreshEvent());
                }
            } else if (cmd is PartCommand partCommand) {
                if (cmd is ReplacePartCommand replacePart) {
                    if (!isUndo) {
                        LoadPart(replacePart.NewPartId);
                    } else {
                        LoadPart(replacePart.PartId);
                    }
                }
                if (Part == null || partCommand.PartId != Part.Id) {
                    // Other parts on the track show in the piano roll, and set how far it scrolls.
                    if (Part != null) {
                        Notify();
                        RebuildPlaybackNoteIndex();
                        MessageBus.Current.SendMessage(new NotesRefreshEvent());
                    }
                    return;
                }
                if (cmd is RemovePartCommand) {
                    if (!isUndo) {
                        UnloadPart();
                    }
                } else if (cmd is AddPartCommand addPart) {
                    if (isUndo && addPart.PartId == Part.Id) {
                        UnloadPart();
                    }
                } else if (cmd is ResizeVoicePartCommand) {
                    OnPartModified();
                } else if (cmd is MovePartCommand) {
                    OnPartModified();
                } else if (cmd is RenamePartCommand) {
                    LoadWindowTitle(PartId);
                }
            } else if (cmd is NoteCommand noteCommand) {
                CleanupSelectedNotes();
                if (PartId is Guid openPartId && noteCommand.PartId == openPartId) {
                    RebuildPlaybackNoteIndex();
                    MessageBus.Current.SendMessage(new NotesRefreshEvent());

                    if (noteCommand is RemoveNoteCommand && isUndo) {
                        if (Selection.SelectIds(noteCommand.TargetNoteIds)) {
                            MessageBus.Current.SendMessage(new NotesSelectionEvent(Selection));
                        }
                    }
                } else if (PartId is Guid currentPartId &&
                    DocManager.Inst.ProjectDoc.TryGetVoicePart(currentPartId, out var currentPart) &&
                    DocManager.Inst.ProjectDoc.TryGetPart(noteCommand.PartId, out var notePart) &&
                    notePart.TrackNo == currentPart.TrackNo) {
                    // Notes of other parts on the track show in the piano roll too, as after undoing an
                    // edit made while that part was open.
                    RebuildPlaybackNoteIndex();
                    MessageBus.Current.SendMessage(new NotesRefreshEvent());
                }
            } else if (cmd is ExpCommand) {
                MessageBus.Current.SendMessage(new NotesRefreshEvent());
            } else if (cmd is TrackCommand) {
                if (cmd is RenameTrackCommand) {
                    LoadWindowTitle(PartId);
                    return;
                } else if (cmd is ChangeTrackColorCommand) {
                    LoadTrackColor(PartId);
                    return;
                } else if (cmd is RemoveTrackCommand removeTrack) {
                    if (PartId is Guid openPartId && removeTrack.RemovedPartIds.Contains(openPartId)) {
                        UnloadPart();
                    }
                }
                MessageBus.Current.SendMessage(new NotesRefreshEvent());
                if (cmd is TrackChangeSingerCommand trackChangeSinger) {
                    var partDoc = CurrentPartDoc;
                    if (partDoc != null && DocManager.Inst.ProjectDoc.TryGetTrack(trackChangeSinger.TrackId, out var td) && td.TrackNo == partDoc.TrackNo) {
                        LoadPortrait(PartId);
                    }
                }
                UpdateIsDiffSinger();
                PrimaryKeyNotSupported = !IsExpSupported(PrimaryKey);
            }
        }

        private void MaybeAutoScroll(double positionX) {
            var autoScrollPreference = Convert.ToBoolean(Preferences.Default.PlaybackAutoScroll);
            if (autoScrollPreference) {
                AutoScroll(positionX);
            }
        }

        private void AutoScroll(double positionX) {
            double scrollDelta = GetScrollValueDelta(positionX);
            TickOffset = ClampTickOffset(TickOffset + scrollDelta);
        }

        private double GetScrollValueDelta(double positionX) {
            var pageScroll = Preferences.Default.PlaybackAutoScroll == 2;
            if (pageScroll) {
                return GetPageScrollScrollValueDelta(positionX);
            }
            return GetStationaryCursorScrollValueDelta(positionX);
        }

        private double GetStationaryCursorScrollValueDelta(double positionX) {
            double rightMargin = Preferences.Default.PlayPosMarkerMargin * Bounds.Width;
            if (positionX > rightMargin) {
                return (positionX - rightMargin) * playPosXToTickOffset;
            } else if (positionX < 0) {
                return positionX * playPosXToTickOffset;
            }
            return 0;
        }

        private double GetPageScrollScrollValueDelta(double positionX) {
            double leftMargin = (1 - Preferences.Default.PlayPosMarkerMargin) * Bounds.Width;
            if (positionX > Bounds.Width) {
                return (Bounds.Width - leftMargin) * playPosXToTickOffset;
            } else if (positionX < 0) {
                return (positionX - leftMargin) * playPosXToTickOffset;
            }
            return 0;
        }

        void ApplyLivePitchModeFromPreferences() {
            livePitchSyncing = true;
            var mode = (LivePitchMode)Preferences.Default.RealTimePitchMode;
            LivePitchNormal = mode == LivePitchMode.Normal;
            LivePitchFast = mode == LivePitchMode.Fast;
            livePitchSyncing = false;
        }

        void SetLivePitchMode(LivePitchMode mode) {
            livePitchSyncing = true;
            LivePitchNormal = mode == LivePitchMode.Normal;
            LivePitchFast = mode == LivePitchMode.Fast;
            Preferences.Default.RealTimePitchMode = (int)mode;
            Preferences.Save();
            livePitchSyncing = false;
        }
    }
}
