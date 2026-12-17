using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtau.Core.WorkGraph;
using ReactiveUI;
using ReactiveUI.Primitives;

namespace OpenUtau.App.Controls {
    class NotesCanvas : Control {
        public static readonly DirectProperty<NotesCanvas, double> TickWidthProperty =
            AvaloniaProperty.RegisterDirect<NotesCanvas, double>(
                nameof(TickWidth),
                o => o.TickWidth,
                (o, v) => o.TickWidth = v);
        public static readonly DirectProperty<NotesCanvas, double> TrackHeightProperty =
            AvaloniaProperty.RegisterDirect<NotesCanvas, double>(
                nameof(TrackHeight),
                o => o.TrackHeight,
                (o, v) => o.TrackHeight = v);
        public static readonly DirectProperty<NotesCanvas, double> TickOffsetProperty =
            AvaloniaProperty.RegisterDirect<NotesCanvas, double>(
                nameof(TickOffset),
                o => o.TickOffset,
                (o, v) => o.TickOffset = v);
        public static readonly DirectProperty<NotesCanvas, double> TrackOffsetProperty =
            AvaloniaProperty.RegisterDirect<NotesCanvas, double>(
                nameof(TrackOffset),
                o => o.TrackOffset,
                (o, v) => o.TrackOffset = v);
        public static readonly DirectProperty<NotesCanvas, Guid?> PartIdProperty =
            AvaloniaProperty.RegisterDirect<NotesCanvas, Guid?>(
                nameof(PartId),
                o => o.PartId,
                (o, v) => o.PartId = v);
        public static readonly DirectProperty<NotesCanvas, bool> ShowPitchProperty =
            AvaloniaProperty.RegisterDirect<NotesCanvas, bool>(
                nameof(ShowPitch),
                o => o.ShowPitch,
                (o, v) => o.ShowPitch = v);
        public static readonly DirectProperty<NotesCanvas, bool> ShowFinalPitchProperty =
            AvaloniaProperty.RegisterDirect<NotesCanvas, bool>(
                nameof(ShowFinalPitch),
                o => o.ShowFinalPitch,
                (o, v) => o.ShowFinalPitch = v);
        public static readonly DirectProperty<NotesCanvas, bool> ShowVibratoProperty =
            AvaloniaProperty.RegisterDirect<NotesCanvas, bool>(
                nameof(ShowVibrato),
                o => o.ShowVibrato,
                (o, v) => o.ShowVibrato = v);
        public static readonly DirectProperty<NotesCanvas, bool> ShowPhonemizerTagsProperty =
            AvaloniaProperty.RegisterDirect<NotesCanvas, bool>(
                nameof(ShowPhonemizerTags),
                o => o.ShowPhonemizerTags,
                (o, v) => o.ShowPhonemizerTags = v);
        public static readonly DirectProperty<NotesCanvas, bool> ShowPlaybackNoteHighlightProperty =
            AvaloniaProperty.RegisterDirect<NotesCanvas, bool>(
                nameof(ShowPlaybackNoteHighlight),
                o => o.ShowPlaybackNoteHighlight,
                (o, v) => o.ShowPlaybackNoteHighlight = v);
        public static readonly DirectProperty<NotesCanvas, bool> ShowPlaybackNoteBounceProperty =
            AvaloniaProperty.RegisterDirect<NotesCanvas, bool>(
                nameof(ShowPlaybackNoteBounce),
                o => o.ShowPlaybackNoteBounce,
                (o, v) => o.ShowPlaybackNoteBounce = v);
        public static readonly DirectProperty<NotesCanvas, int> PlayPosTickProperty =
            AvaloniaProperty.RegisterDirect<NotesCanvas, int>(
                nameof(PlayPosTick),
                o => o.PlayPosTick,
                (o, v) => o.PlayPosTick = v);

        public double TickWidth {
            get => tickWidth;
            private set => SetAndRaise(TickWidthProperty, ref tickWidth, value);
        }
        public double TrackHeight {
            get => trackHeight;
            private set => SetAndRaise(TrackHeightProperty, ref trackHeight, value);
        }
        public double TickOffset {
            get => tickOffset;
            private set => SetAndRaise(TickOffsetProperty, ref tickOffset, value);
        }
        public double TrackOffset {
            get => trackOffset;
            private set => SetAndRaise(TrackOffsetProperty, ref trackOffset, value);
        }
        public Guid? PartId {
            get => partId;
            set => SetAndRaise(PartIdProperty, ref partId, value);
        }
        public bool ShowPitch {
            get => showPitch;
            private set => SetAndRaise(ShowPitchProperty, ref showPitch, value);
        }
        public bool ShowFinalPitch {
            get => showFinalPitch;
            private set => SetAndRaise(ShowFinalPitchProperty, ref showFinalPitch, value);
        }
        public bool ShowVibrato {
            get => showVibrato;
            private set => SetAndRaise(ShowVibratoProperty, ref showVibrato, value);
        }
        public bool ShowPhonemizerTags {
            get => showPhonemizerTags;
            private set => SetAndRaise(ShowPhonemizerTagsProperty, ref showPhonemizerTags, value);
        }
        public bool ShowPlaybackNoteHighlight {
            get => showPlaybackNoteHighlight;
            private set => SetAndRaise(ShowPlaybackNoteHighlightProperty, ref showPlaybackNoteHighlight, value);
        }
        public bool ShowPlaybackNoteBounce {
            get => showPlaybackNoteBounce;
            private set => SetAndRaise(ShowPlaybackNoteBounceProperty, ref showPlaybackNoteBounce, value);
        }
        public int PlayPosTick {
            get => playPosTick;
            private set => SetAndRaise(PlayPosTickProperty, ref playPosTick, value);
        }

        private double tickWidth;
        private double trackHeight;
        private double tickOffset;
        private double trackOffset;
        private Guid? partId;
        private bool showPitch = true;
        private bool showFinalPitch = true;
        private bool showVibrato = true;
        private bool showPhonemizerTags = true;
        private bool showPlaybackNoteHighlight;
        private bool showPlaybackNoteBounce;
        private int playPosTick = int.MinValue;

        private Guid? activePlaybackNoteId;
        private Guid? fadingPlaybackNoteId;
        private float activeHighlight;
        private float fadingHighlight;
        private float activeBounceElapsed;
        private DateTime highlightLastFrame = DateTime.UtcNow;
        private readonly DispatcherTimer highlightTimer;
        private readonly Dictionary<(Color from, Color to, byte amount), IBrush> highlightBrushes = new();
        private bool playbackSeekPending = true;
        private bool renderPassActive;
        private bool invalidatePending;

        private const double HoverGlowDuration = 0.12;
        private const float PlaybackHighlightFadeInPerSecond = 8.0f;
        private const float PlaybackHighlightFadeOutPerSecond = 6.2f;
        private const float PlaybackNoteBounceDuration = 0.25f;
        private const double PlaybackNoteBounceHeight = 12.0;
        private Guid? hoverNoteId;
        private Guid? fadingHoverNoteId;
        private float hoverGlow;
        private float hoverFadeGlow;
        private DateTime hoverLastFrame = DateTime.UtcNow;
        private readonly DispatcherTimer hoverTimer;
        private Point lastPointerPos;
        private readonly Dictionary<(Color color, byte alpha, int thickness), Pen> glowPens = new();

        private PolylineGeometry polylineGeometry = new PolylineGeometry();
        private Points points = new Points();

        private HashSet<Guid> selectedNoteIds = new HashSet<Guid>();
        private Geometry pointGeometry;

        private bool showGhostNotes = true;

        public NotesCanvas() {
            ClipToBounds = true;
            pointGeometry = new EllipseGeometry(new Rect(-2.5, -2.5, 5, 5));

            highlightTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000.0 / 30.0) };
            highlightTimer.Tick += (_, _) => UpdatePlaybackHighlight(false);
            hoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000.0 / 60.0) };
            hoverTimer.Tick += (_, _) => UpdateHoverGlow();

            MessageBus.Current.Listen<NotesRefreshEvent>()
                .Subscribe(_ => InvalidateVisual());
            // Phrase rebuilds land after the refresh events, so also repaint when
            // fresh render projections are delivered (the final pitch polyline
            // follows phrase grouping).
            OpenUtau.Core.Render.RenderView.Inst.Observe(_ => InvalidateVisual());
            MessageBus.Current.Listen<NotesSelectionEvent>()
                .Subscribe(e => {
                    selectedNoteIds.Clear();
                    selectedNoteIds.UnionWith(e.selectedNoteIds);
                    selectedNoteIds.UnionWith(e.tempSelectedNoteIds);
                    InvalidateVisual();
                });
            MessageBus.Current.Listen<PartRefreshEvent>()
                .Subscribe(_ => RefreshGhostNotes());
            this.WhenAnyValue(x => x.PartId)
                .Subscribe(id => {
                    if (id.HasValue) {
                        RefreshGhostNotes();
                        hoverNoteId = null;
                        fadingHoverNoteId = null;
                        hoverGlow = 0;
                        hoverFadeGlow = 0;
                        hoverTimer.Stop();
                    }
                });
        }

        void RefreshGhostNotes() {
            showGhostNotes = Convert.ToBoolean(Preferences.Default.ShowGhostNotes);
            InvalidateVisual();
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
            base.OnPropertyChanged(change);
            if (change.Property == PlayPosTickProperty) {
                if (!ShowPlaybackNoteHighlight && !ShowPlaybackNoteBounce) {
                    return;
                }
                playbackSeekPending = true;
                UpdatePlaybackHighlight(true);
                return;
            }
            if (change.Property == ShowPlaybackNoteHighlightProperty ||
                change.Property == ShowPlaybackNoteBounceProperty) {
                playbackSeekPending = true;
                UpdatePlaybackHighlight(false);
                InvalidateVisual();
                return;
            }
            InvalidateVisual();
        }

        protected override void OnPointerMoved(PointerEventArgs e) {
            base.OnPointerMoved(e);
            lastPointerPos = e.GetPosition(this);
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) {
                SetHoveredNote(null);
            } else {
                UpdateHoveredNote();
            }
        }

        protected override void OnPointerExited(PointerEventArgs e) {
            base.OnPointerExited(e);
            SetHoveredNote(null);
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e) {
            base.OnPointerPressed(e);
            SetHoveredNote(null);
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e) {
            base.OnPointerReleased(e);
            UpdateHoveredNote();
        }

        void UpdateHoveredNote() {
            if (!Preferences.Default.NoteHoverGlow || !PartId.HasValue) {
                SetHoveredNote(null);
                return;
            }
            var viewModel = ((PianoRollViewModel?)DataContext)?.NotesViewModel;
            if (viewModel == null) {
                SetHoveredNote(null);
                return;
            }
            SetHoveredNote(viewModel.SelectableNote?.Id);
        }

        void SetHoveredNote(Guid? noteId) {
            if (!Preferences.Default.NoteHoverGlow) {
                noteId = null;
            }
            if (noteId == hoverNoteId) {
                return;
            }
            if (hoverNoteId.HasValue && hoverGlow > 0.001f) {
                fadingHoverNoteId = hoverNoteId;
                hoverFadeGlow = hoverGlow;
            } else if (hoverNoteId.HasValue) {
                fadingHoverNoteId = null;
                hoverFadeGlow = 0;
            }
            hoverNoteId = noteId;
            hoverGlow = 0;
            hoverLastFrame = DateTime.UtcNow;
            hoverTimer.Start();
        }

        void UpdateHoverGlow() {
            var now = DateTime.UtcNow;
            float dt = (float)Math.Clamp((now - hoverLastFrame).TotalSeconds, 0, 0.1);
            hoverLastFrame = now;
            float step = dt / (float)HoverGlowDuration;
            bool changed = false;
            float newActive = MoveTowards(hoverGlow, !hoverNoteId.HasValue ? 0f : 1f, step);
            if (newActive != hoverGlow) {
                hoverGlow = newActive;
                changed = true;
            }
            float newFade = MoveTowards(hoverFadeGlow, 0f, step);
            if (newFade != hoverFadeGlow) {
                hoverFadeGlow = newFade;
                changed = true;
            }
            if (hoverFadeGlow <= 0.001f) {
                fadingHoverNoteId = null;
                hoverFadeGlow = 0;
            }
            bool settled = (!hoverNoteId.HasValue ? hoverGlow == 0f : hoverGlow == 1f) && !fadingHoverNoteId.HasValue;
            if (!changed && settled) {
                hoverTimer.Stop();
                return;
            }
            InvalidateVisual();
        }

        float GetHoverGlow(Guid noteId) {
            if (hoverNoteId.HasValue && noteId == hoverNoteId.Value) {
                return hoverGlow;
            }
            if (fadingHoverNoteId.HasValue && noteId == fadingHoverNoteId.Value) {
                return hoverFadeGlow;
            }
            return 0f;
        }

        Pen GetGlowPen(Color color, byte alpha, int thickness) {
            var key = (color, alpha, thickness);
            if (!glowPens.TryGetValue(key, out var pen)) {
                pen = new Pen(new ImmutableSolidColorBrush(Color.FromArgb(alpha, color.R, color.G, color.B)), thickness) {
                    LineJoin = PenLineJoin.Round,
                };
                glowPens[key] = pen;
            }
            return pen;
        }

        void DrawHoverGlow(DrawingContext context, Point leftTop, Size size, double radius, IBrush brush, float glow) {
            if (glow <= 0.01f || !(brush is ISolidColorBrush solid)) {
                return;
            }
            byte alpha = (byte)Math.Clamp((int)Math.Round(glow * 100), 0, 255);
            context.DrawRectangle(null, GetGlowPen(solid.Color, alpha, 2),
                Inflate(leftTop, size, 1), radius + 1, radius + 1);
            context.DrawRectangle(null, GetGlowPen(solid.Color, (byte)(alpha * 2 / 5), 3),
                Inflate(leftTop, size, 2.5), radius + 2.5, radius + 2.5);
        }

        static Rect Inflate(Point leftTop, Size size, double d) =>
            new Rect(leftTop.X - d, leftTop.Y - d, size.Width + d * 2, size.Height + d * 2);

        public override void Render(DrawingContext context) {
            base.Render(context);
            if (!PartId.HasValue) {
                return;
            }
            var viewModel = ((PianoRollViewModel?)DataContext)?.NotesViewModel;
            if (viewModel == null) {
                return;
            }
            var session = Core.Execution.AppSession.Current;
            var doc = session.DocStore.Doc;
            if (!doc.TryGetPart(PartId.Value, out var pd) || pd is not VoicePartDoc partDoc) {
                return;
            }
            renderPassActive = true;
            try {
                DrawBackgroundForHitTest(context);
                double leftTick = TickOffset - 480;
                double rightTick = TickOffset + Bounds.Width / TickWidth + 480;
                bool hidePitch = viewModel.TickWidth <= ViewConstants.PianoRollTickWidthShowDetails * 0.5;
                bool seek = playbackSeekPending;
                playbackSeekPending = false;
                UpdatePlaybackHighlight(seek);

                if (showGhostNotes) {
                    foreach (var otherPart in doc.Parts) {
                        if (otherPart is VoicePartDoc otherVoicePart && otherVoicePart.TrackNo != partDoc.TrackNo) {
                            var xOffset = otherVoicePart.Position - partDoc.Position;
                            // Skip whole parts out of view rather than each of their notes.
                            if (xOffset + otherVoicePart.Duration <= leftTick || rightTick <= xOffset) {
                                continue;
                            }
                            var brush = ThemeManager.NeutralAccentBrushSemi;
                            var track = doc.GetTrackByNo(otherVoicePart.TrackNo);
                            if (track != null) {
                                brush = ThemeManager.GetTrackColor(track.TrackColor).AccentColorLightSemi;
                            }

                            foreach (var note in otherVoicePart.Notes) {
                                if (note.Position + xOffset >= rightTick || note.End + xOffset <= leftTick) {
                                    continue;
                                }
                                RenderGhostNote(note, viewModel, context, xOffset, brush);
                            }
                        }
                    }
                }

                RenderOutsideOpenPart(partDoc, viewModel, context);
                RenderOtherPartsOnTrack(doc, partDoc, viewModel, context, leftTick, rightTick);
                var partLayout = session.WorkGraph.GetOrBuildNoteLayout(doc, partDoc.Id);
                session.WorkGraph.TryGetLivePhonemes(partDoc.Id, out var partPhonemes);
                var notes = partDoc.Notes;
                for (int i = 0; i < notes.Length; i++) {
                    var note = notes[i];
                    if (NoteLeftBound(note) >= rightTick || NoteRightBound(note) <= leftTick) {
                        continue;
                    }
                    RenderNoteBody(note, i > 0 ? notes[i - 1] : null, viewModel, context, partLayout, partPhonemes);
                }
                if (ShowFinalPitch && !hidePitch) {
                    RenderFinalPitch(partDoc, leftTick, rightTick, viewModel, context);
                }
                for (int i = 0; i < notes.Length; i++) {
                    var note = notes[i];
                    if (NoteLeftBound(note) >= rightTick || NoteRightBound(note) <= leftTick) {
                        continue;
                    }
                    NoteLayoutEntry entry = default;
                    bool hasEntry = partLayout != null && partLayout.TryGetEntry(note.Id, out entry);
                    double notePosMs = hasEntry ? entry.PositionMs : doc.TimeAxis.TickPosToMsPos(partDoc.Position + note.Position);
                    double noteDurMs = hasEntry ? entry.DurationMs : doc.TimeAxis.TickPosToMsPos(partDoc.Position + note.End) - notePosMs;
                    if (ShowPitch && !hidePitch) {
                        RenderPitchBend(note, partDoc.Position, doc.TimeAxis, notePosMs, noteDurMs, hasEntry ? entry.SnappedFirstPitchY : null, viewModel, context);
                    }
                    if ((ShowPitch || ShowVibrato) && !hidePitch) {
                        RenderVibrato(note, doc.TimeAxis, notePosMs, viewModel, context);
                    }
                    if (ShowVibrato && !IsNoteError(note.Id, partLayout) && !hidePitch) {
                        RenderVibratoToggle(note, viewModel, context);
                        RenderVibratoControl(note, doc.TimeAxis, notePosMs, viewModel, context);
                    }
                }
            } finally {
                renderPassActive = false;
            }
        }

        private static int NoteLeftBound(NoteDoc note) {
            return note.Position;
        }

        private static int NoteRightBound(NoteDoc note) {
            return note.End;
        }

        private void DrawBackgroundForHitTest(DrawingContext context) {
            context.DrawRectangle(Brushes.Transparent, null, Bounds.WithX(0).WithY(0));
        }

        private void UpdatePlaybackHighlight(bool seek) {
            var now = DateTime.UtcNow;
            float dt = (float)Math.Clamp((now - highlightLastFrame).TotalSeconds, 0, 0.1);
            highlightLastFrame = now;
            var target = ((!ShowPlaybackNoteHighlight && !ShowPlaybackNoteBounce) || !PlaybackManager.Inst.PlayingMaster)
                ? null
                : seek || !activePlaybackNoteId.HasValue ? FindPlaybackNoteId() : activePlaybackNoteId;
            bool changed = false;
            if (target != activePlaybackNoteId) {
                if (activePlaybackNoteId.HasValue && activeHighlight > 0.001f) {
                    fadingPlaybackNoteId = activePlaybackNoteId;
                    fadingHighlight = activeHighlight;
                }
                activePlaybackNoteId = target;
                activeHighlight = 0;
                activeBounceElapsed = 0;
                changed = true;
            }
            float newActive = MoveTowards(activeHighlight, !ShowPlaybackNoteHighlight || !activePlaybackNoteId.HasValue ? 0 : 1,
                PlaybackHighlightFadeInPerSecond * dt);
            if (newActive != activeHighlight) {
                activeHighlight = newActive;
                changed = true;
            }
            float newFading = MoveTowards(fadingHighlight, 0,
                PlaybackHighlightFadeOutPerSecond * dt);
            if (newFading != fadingHighlight) {
                fadingHighlight = newFading;
                changed = true;
            }
            if (fadingHighlight <= 0.001f) {
                fadingPlaybackNoteId = null;
                fadingHighlight = 0;
            }
            bool bouncing = ShowPlaybackNoteBounce && activePlaybackNoteId.HasValue &&
                activeBounceElapsed < PlaybackNoteBounceDuration;
            if (bouncing) {
                activeBounceElapsed += dt;
                changed = true;
            }
            bool needed = activeHighlight > 0.001f || fadingHighlight > 0.001f || bouncing;
            if (needed) {
                if (!highlightTimer.IsEnabled) {
                    highlightTimer.Start();
                }
            } else if (highlightTimer.IsEnabled) {
                highlightTimer.Stop();
            }
            if (changed) {
                if (renderPassActive) {
                    if (!invalidatePending) {
                        invalidatePending = true;
                        Dispatcher.UIThread.Post(() => {
                            invalidatePending = false;
                            InvalidateVisual();
                        }, DispatcherPriority.Background);
                    }
                } else {
                    InvalidateVisual();
                }
            }
        }

        private Guid? FindPlaybackNoteId() {
            var viewModel = ((PianoRollViewModel?)DataContext)?.NotesViewModel;
            return viewModel?.FindVoiceNoteAtTick(PlayPosTick)?.Id;
        }

        private Vector GetPlaybackBounceOffset(Guid noteId) {
            if (!ShowPlaybackNoteBounce || !activePlaybackNoteId.HasValue || noteId != activePlaybackNoteId.Value || !PlaybackManager.Inst.PlayingMaster) {
                return default;
            }
            double progress = Math.Clamp(activeBounceElapsed / PlaybackNoteBounceDuration, 0, 1);
            double height = Math.Min(PlaybackNoteBounceHeight, TrackHeight * 0.4);
            return new Vector(0, -Math.Sin(progress * Math.PI) * height);
        }

        private IBrush BlendBrush(IBrush from, IBrush to, float amount) {
            if (amount <= 0.001f || from is not ISolidColorBrush fromSolid || to is not ISolidColorBrush toSolid) return from;
            byte quantizedAmount = (byte)Math.Clamp((int)Math.Round(amount * 255), 0, 255);
            var key = (fromSolid.Color, toSolid.Color, quantizedAmount);
            if (!highlightBrushes.TryGetValue(key, out var brush)) {
                float t = quantizedAmount / 255f;
                var a = fromSolid.Color;
                var b = toSolid.Color;
                brush = new SolidColorBrush(Color.FromArgb(
                    (byte)(a.A + (b.A - a.A) * t),
                    (byte)(a.R + (b.R - a.R) * t),
                    (byte)(a.G + (b.G - a.G) * t),
                    (byte)(a.B + (b.B - a.B) * t)));
                highlightBrushes[key] = brush;
            }
            return brush;
        }

        private static float MoveTowards(float value, float target, float delta) =>
            Math.Abs(target - value) <= delta ? target : value + Math.Sign(target - value) * delta;

        // Shades where the open part isn't, darker on a dark theme to show as much.
        static readonly IBrush OutsideOpenPartLight = new SolidColorBrush(Avalonia.Media.Colors.Black, 0.12);
        static readonly IBrush OutsideOpenPartDark = new SolidColorBrush(Avalonia.Media.Colors.Black, 0.35);
        // How solid the notes of the other parts on the track are.
        public const double OtherPartOpacity = 0.6;

        /// <summary>Shades the piano roll before and after the open part, where its notes can't go.</summary>
        private void RenderOutsideOpenPart(VoicePartDoc partDoc, NotesViewModel viewModel, DrawingContext context) {
            double start = viewModel.TickToneToPoint(0, 0).X;
            double end = viewModel.TickToneToPoint(partDoc.Duration, 0).X;
            var brush = ThemeManager.IsDarkMode ? OutsideOpenPartDark : OutsideOpenPartLight;
            if (start > 0) {
                context.FillRectangle(brush, new Rect(0, 0, start, Bounds.Height));
            }
            if (end < Bounds.Width) {
                context.FillRectangle(brush, new Rect(end, 0, Bounds.Width - end, Bounds.Height));
            }
        }

        /// <summary>
        /// Draws the notes of the other voice parts on the open part's track, as notes of the open part
        /// look but see-through, under the open part's notes.
        /// </summary>
        private void RenderOtherPartsOnTrack(ProjectDoc doc, VoicePartDoc partDoc, NotesViewModel viewModel, DrawingContext context, double leftTick, double rightTick) {
            var session = Core.Execution.AppSession.Current;
            using var opacity = context.PushOpacity(OtherPartOpacity);
            for (int p = 0; p < doc.Parts.Length; p++) {
                if (doc.Parts[p] is not VoicePartDoc other || other.Id == partDoc.Id || other.TrackNo != partDoc.TrackNo) {
                    continue;
                }
                // Ticks of the other part, relative to the open part as the view's ticks are.
                int offset = other.Position - partDoc.Position;
                if (other.Position + other.Duration <= partDoc.Position + leftTick || partDoc.Position + rightTick <= other.Position) {
                    continue;
                }
                var otherLayout = session.WorkGraph.GetOrBuildNoteLayout(doc, other.Id);
                session.WorkGraph.TryGetLivePhonemes(other.Id, out var otherPhonemes);
                using var moved = context.PushTransform(Matrix.CreateTranslation(offset * TickWidth, 0));
                var otherNotes = other.Notes;
                for (int i = 0; i < otherNotes.Length; i++) {
                    var note = otherNotes[i];
                    if (NoteLeftBound(note) + offset >= rightTick || NoteRightBound(note) + offset <= leftTick) {
                        continue;
                    }
                    RenderNoteBody(note, i > 0 ? otherNotes[i - 1] : null, viewModel, context, otherLayout, otherPhonemes);
                }
            }
        }

        private static bool IsNoteError(Guid noteId, PartNoteLayout? layout) {
            return layout != null && layout.TryGetEntry(noteId, out var entry) && entry.Error;
        }

        private void RenderNoteBody(
                NoteDoc note,
                NoteDoc? prevNote,
                NotesViewModel viewModel,
                DrawingContext context,
                PartNoteLayout? layout,
                LivePhonemeSnapshot? phonemes) {
            Point leftTop = viewModel.TickToneToPoint(note.Position, note.AdjustedTone);
            leftTop = leftTop.WithX(leftTop.X + 1).WithY(Math.Round(leftTop.Y + 1));
            Size size = viewModel.TickToneToSize(note.Duration, 1);
            size = size.WithWidth(size.Width - 1).WithHeight(Math.Floor(size.Height - 2));
            leftTop += GetPlaybackBounceOffset(note.Id);
            Point rightBottom = new Point(leftTop.X + size.Width, leftTop.Y + size.Height);
            bool hasError = IsNoteError(note.Id, layout);

            // Check for Phoneme Errors (O(1) via WorkGraph LivePhonemeSnapshot)
            if (!hasError && phonemes != null) {
                if (phonemes.TryGetNoteStatus(note.Id, out _, out bool phonemeError)) {
                    hasError = phonemeError;
                } else if (!note.Lyric.StartsWith("+") && !note.Lyric.StartsWith("-")) {
                    hasError = true;
                }
            }
            // apply the transparent/greyed-out brush if an error was found
            var brush = selectedNoteIds.Contains(note.Id)
                ? (hasError ? ThemeManager.AccentBrush3Semi : ThemeManager.AccentBrush2)
                : (hasError ? ThemeManager.NeutralAccentBrushSemi : ThemeManager.AccentBrush1);
            if (!selectedNoteIds.Contains(note.Id)) {
                float highlight = ShowPlaybackNoteHighlight
                    ? (activePlaybackNoteId.HasValue && note.Id == activePlaybackNoteId.Value
                        ? activeHighlight
                        : fadingPlaybackNoteId.HasValue && note.Id == fadingPlaybackNoteId.Value
                            ? fadingHighlight
                            : 0)
                    : 0;
                if (highlight > 0.001f) {
                    brush = BlendBrush(brush, hasError ? ThemeManager.AccentBrush3Semi : ThemeManager.AccentBrush2, highlight);
                }
            }
            context.DrawRectangle(brush, null, new Rect(leftTop, rightBottom), 2, 2);
            if (Preferences.Default.NoteHoverGlow) {
                DrawHoverGlow(context, leftTop, size, 2, brush, GetHoverGlow(note.Id));
            }
            if (TrackHeight < 10 || note.Lyric.Length == 0) {
                return;
            }
            // grey out the Phonemizer Transition Badges
            if (ShowPhonemizerTags && TrackHeight >= 20) {
                string currentOver = note.PhonemizerOverride ?? "";
                bool isCurrentDefault = string.IsNullOrEmpty(currentOver) || currentOver.Equals("Default", StringComparison.OrdinalIgnoreCase);
                string currentPh = isCurrentDefault ? "Default" : currentOver;
                string prevPh = "Default"; 
                if (prevNote != null) {
                    string prevOver = prevNote.PhonemizerOverride ?? "";
                    bool isPrevDefault = string.IsNullOrEmpty(prevOver) || prevOver.Equals("Default", StringComparison.OrdinalIgnoreCase);
                    prevPh = isPrevDefault ? "Default" : prevOver;
                }
                bool isContinuation = note.Lyric.StartsWith("+");
                bool isTransition = !isContinuation && ((prevNote == null && !isCurrentDefault) || (prevNote != null && currentPh != prevPh));
                
                if (isTransition) {
                    // Badge Background utilizes the same hasError flag
                    var badgeBrush = selectedNoteIds.Contains(note.Id)
                        ? (hasError ? ThemeManager.AccentBrush3Semi : ThemeManager.AccentBrush2)
                        : (hasError ? ThemeManager.NeutralAccentBrushSemi : ThemeManager.AccentBrush1);

                    if (isCurrentDefault) {
                        double boxWidth = 16; 
                        double boxHeight = 16;
                        double dotRadius = 3;
                        Avalonia.Rect boxRect = new Avalonia.Rect(
                            leftTop.X + 2, 
                            leftTop.Y - boxHeight - 4, 
                            boxWidth, 
                            boxHeight
                        );
                        Avalonia.Point center = new Avalonia.Point(
                            boxRect.X + boxWidth / 2, 
                            boxRect.Y + boxHeight / 2
                        );
                        context.DrawRectangle(badgeBrush, null, boxRect, 3, 3);
                        context.DrawEllipse(Brushes.White, null, center, dotRadius, dotRadius);
                        
                    } else {
                        var factory = OpenUtau.Api.PhonemizerFactory.Get(currentPh) ?? OpenUtau.Api.PhonemizerFactory.GetAll().FirstOrDefault(f => f.name == currentPh || (currentPh.Length > 0 && f.name.EndsWith(currentPh)));
                        string displayLang = factory?.language ?? "";
                        if (string.IsNullOrEmpty(displayLang) && !string.IsNullOrEmpty(factory?.tag)) {
                            displayLang = factory.tag.Split(' ')[0]; 
                        }
                        if (string.IsNullOrEmpty(displayLang)) {
                            string rawName = currentPh.Split('.').Last().Replace("Phonemizer", "");
                            displayLang = System.Text.RegularExpressions.Regex.Replace(rawName, "([A-Z])", " $1").Trim();
                            if (displayLang.Length > 5) {
                                displayLang = displayLang.Substring(0, 5);
                            }
                        }
                        if (!string.IsNullOrEmpty(displayLang)) {
                            var langLayout = TextLayoutCache.Get(displayLang, Avalonia.Media.Brushes.White, 10,
                                useUiFont: Preferences.Default.UseUiFontForNotes);
                            double paddingX = 3;
                            double paddingY = 1.5;
                            Avalonia.Rect badgeRect = new Avalonia.Rect(
                                leftTop.X + 2, 
                                leftTop.Y - langLayout.Height - (paddingY * 2) - 4, 
                                langLayout.Width + (paddingX * 2), 
                                langLayout.Height + (paddingY * 2)
                            );
                            context.DrawRectangle(badgeBrush, null, badgeRect, 3, 3);
                            Avalonia.Point textPos = new Avalonia.Point(badgeRect.X + paddingX, badgeRect.Y + paddingY);
                            using (var state = context.PushTransform(Avalonia.Matrix.CreateTranslation(textPos.X, textPos.Y))) {
                                langLayout?.Draw(context, new Avalonia.Point());
                            }
                        }
                    }
                }
            }
            string displayLyric = note.Lyric;
            int txtsize = 12;
            var textLayout = TextLayoutCache.Get(displayLyric, Brushes.White, txtsize,
                useUiFont: Preferences.Default.UseUiFontForNotes);
            if (txtsize > size.Height) {
                return;
            }
            if (textLayout.Height + 5 < size.Height) {
                txtsize = (int)(12 * (size.Height / textLayout.Height));
                textLayout = TextLayoutCache.Get(displayLyric, Brushes.White, txtsize,
                    useUiFont: Preferences.Default.UseUiFontForNotes);            }
            if (textLayout.Width + 5 > size.Width) {
                displayLyric = displayLyric[0] + "..";
                textLayout = TextLayoutCache.Get(displayLyric, Brushes.White, txtsize,
                    useUiFont: Preferences.Default.UseUiFontForNotes);
                if (textLayout.Width + 5 > size.Width) {
                    return;
                }
            }
            Point textPosition = leftTop.WithX(leftTop.X + 5)
                .WithY(Math.Round(leftTop.Y + (size.Height - textLayout.Height) / 2));
            using (var state = context.PushTransform(Matrix.CreateTranslation(textPosition.X, textPosition.Y))) {
                textLayout.Draw(context, new Point());
            }
        }

        private void RenderGhostNote(Core.Doc.NoteDoc note, NotesViewModel viewModel, DrawingContext context, int partOffset, IBrush brush) {
            // REVIEW should ghost note be smaller?
            double relativeSize = 0.5d;
            double height = TrackHeight * relativeSize;
            double yOffset = Math.Floor(height * 0.5f);
            Point leftTop = viewModel.TickToneToPoint(partOffset + note.Position, note.AdjustedTone);
            leftTop = leftTop.WithX(leftTop.X + 1).WithY(Math.Round(leftTop.Y + 1 + yOffset));

            Size size = viewModel.TickToneToSize(note.Duration, relativeSize);
            size = size.WithWidth(size.Width - 1).WithHeight(Math.Floor(size.Height - 2));

            Point rightBottom = new Point(leftTop.X + size.Width, leftTop.Y + size.Height);

            context.DrawRectangle(brush, null, new Rect(leftTop, rightBottom), 2, 2);
        }

        private void RenderPitchBend(
                NoteDoc note,
                int partPosition,
                TimeAxisDoc timeAxis,
                double notePosMs,
                double noteDurMs,
                float? snappedFirstY,
                NotesViewModel viewModel,
                DrawingContext context) {
            var pitchExp = note.Pitch;
            var pts = pitchExp.Data;
            if (pts.Length < 2) return;

            float pt0Y = snappedFirstY ?? pts[0].Y;
            double p0Tick = timeAxis.MsPosToTickPos(notePosMs + pts[0].X) - partPosition;
            double p0Tone = note.AdjustedTone + pt0Y / 10.0;
            Point p0 = viewModel.TickToneToPoint(p0Tick, p0Tone - 0.5);
            Point p_1 = p0;
            var points = new Points();          
            points.Add(p0);

            var brush = pitchExp.SnapFirst ? ThemeManager.AccentBrush3 : null;
            var pen = ThemeManager.AccentPen3;
            using (var state = context.PushTransform(Matrix.CreateTranslation(p0.X, p0.Y))) {
                context.DrawGeometry(brush, pen, pointGeometry);
            }

            for (int i = 1; i < pts.Length; i++) {
                double p1Tick = timeAxis.MsPosToTickPos(notePosMs + pts[i].X) - partPosition;
                double p1Tone = note.AdjustedTone + pts[i].Y / 10.0;
                Point p1 = viewModel.TickToneToPoint(p1Tick, p1Tone - 0.5);
                CubicSplineSegment? curve = null;

                if (pts.Length > 2 && pts[i - 1].Shape == PitchPointShape.sp) {
                    var p2 = p1;
                    if (i == 1) {
                        if (pts[0].X > 0) {
                            p_1 = viewModel.TickToneToPoint(note.Position, p0Tone - 0.5);
                        }
                    }
                    if (i < pts.Length - 1) {
                        double p2Tick = timeAxis.MsPosToTickPos(notePosMs + pts[i + 1].X) - partPosition;
                        double p2Tone = note.AdjustedTone + pts[i + 1].Y / 10.0;
                        p2 = viewModel.TickToneToPoint(p2Tick, p2Tone - 0.5);
                    } else if (pts[i].X < noteDurMs) {
                        p2 = viewModel.TickToneToPoint(note.End, note.AdjustedTone - 0.5);
                    }
                    curve = new CubicSplineSegment(
                                p_1.X, p_1.Y,
                                p0.X, p0.Y,
                                p1.X, p1.Y,
                                p2.X, p2.Y);
                }
                // Draw arc
                if (p1.X - p0.X < 5) {
                    points.Add(p1);
                } else {
                    double x = p0.X;
                    while (x < p1.X) {
                        x = Math.Min(x + 4, p1.X);
                        double y = curve?.GetY(x) ?? MusicMath.InterpolateShape(p0.X, p1.X, p0.Y, p1.Y, x, pts[i - 1].Shape);
                        points.Add(new Point(x, y));
                    }
                }
                p_1 = p0;
                p0 = p1;
                using (var state = context.PushTransform(Matrix.CreateTranslation(p0.X, p0.Y))) {
                    context.DrawGeometry(null, pen, pointGeometry);
                }
            }
            var geometry = new PolylineGeometry(points, false);
            context.DrawGeometry(null, pen, geometry);
        }

        private void RenderVibrato(NoteDoc note, TimeAxisDoc timeAxis, double notePosMs, NotesViewModel viewModel, DrawingContext context) {
            var vibrato = note.Vibrato;
            if (vibrato.Length == 0) {
                return;
            }

            var pen = ThemeManager.AccentPen3;
            float nPeriod = (float)timeAxis.TicksBetweenMsPos(notePosMs, notePosMs + vibrato.Period) / note.Duration;
            float nPos = vibrato.NormalizedStart;
            var point = vibrato.Evaluate(nPos, nPeriod, note);
            var points = new Points();
            points.Add(viewModel.TickToneToPoint(point.X, point.Y - 0.5));
            while (nPos < 1) {
                nPos = Math.Min(1, nPos + nPeriod / 16);
                point = vibrato.Evaluate(nPos, nPeriod, note);
                points.Add(viewModel.TickToneToPoint(point.X, point.Y - 0.5));
            }
            var geometry = new PolylineGeometry(points, false);
            context.DrawGeometry(null, pen, geometry);
        }

        private readonly Geometry vibratoIcon = Geometry.Parse("M-6.5 1 L-6 1.5 L-4.5 0 L-2 2.5 L0.5 0 L3 2.5 L6.5 -1 L6 -1.5 L4.5 0 L2 -2.5 L-0.5 0 L-3 -2.5 Z");
        private void RenderVibratoToggle(NoteDoc note, NotesViewModel viewModel, DrawingContext context) {
            var vibrato = note.Vibrato;
            var togglePos = vibrato.GetToggle(note);
            Point icon = viewModel.TickToneToPoint(togglePos.X, togglePos.Y);
            var pen = ThemeManager.BarNumberPen;
            using (var state = context.PushTransform(Matrix.CreateTranslation(icon.X - 10, icon.Y))) {
                context.DrawGeometry(vibrato.Length == 0 ? null : pen.Brush, pen, vibratoIcon);
            }
        }

        private void RenderVibratoControl(NoteDoc note, TimeAxisDoc timeAxis, double notePosMs, NotesViewModel viewModel, DrawingContext context) {
            var vibrato = note.Vibrato;
            if (vibrato.Length == 0) {
                return;
            }
            var pen = ThemeManager.BarNumberPen!;
            Point start = viewModel.TickToneToPoint(vibrato.GetEnvelopeStart(note));
            Point fadeIn = viewModel.TickToneToPoint(vibrato.GetEnvelopeFadeIn(note));
            Point fadeOut = viewModel.TickToneToPoint(vibrato.GetEnvelopeFadeOut(note));
            Point end = viewModel.TickToneToPoint(vibrato.GetEnvelopeEnd(note));
            context.DrawLine(pen, start, fadeIn);
            context.DrawLine(pen, fadeIn, fadeOut);
            context.DrawLine(pen, fadeOut, end);
            using (var state = context.PushTransform(Matrix.CreateTranslation(start))) {
                context.DrawGeometry(pen.Brush, pen, pointGeometry);
            }
            using (var state = context.PushTransform(Matrix.CreateTranslation(fadeIn))) {
                context.DrawGeometry(pen.Brush, pen, pointGeometry);
            }
            using (var state = context.PushTransform(Matrix.CreateTranslation(fadeOut))) {
                context.DrawGeometry(pen.Brush, pen, pointGeometry);
            }
            vibrato.GetPeriodStartEnd(timeAxis, note, notePosMs, out var periodStartPos, out var periodEndPos);
            Point periodStart = viewModel.TickToneToPoint(periodStartPos);
            Point periodEnd = viewModel.TickToneToPoint(periodEndPos);
            float height = (float)TrackHeight / 3;
            periodStart = periodStart.WithY(periodStart.Y - height / 2 - 0.5f);
            double width = periodEnd.X - periodStart.X;
            periodEnd = periodEnd.WithX(periodEnd.X - 2).WithY(periodEnd.Y - height / 2 - 0.5f);
            context.DrawRectangle(null, pen, new Rect(periodStart, new Size(width, height)), 1, 1);
            context.DrawLine(pen, periodEnd, periodEnd + new Vector(0, height));
        }

        private void RenderFinalPitch(VoicePartDoc partDoc, double leftTick, double rightTick, NotesViewModel viewModel, DrawingContext context) {
            var pen = ThemeManager.FinalPitchPen!;
            if (!Core.Execution.AppSession.Current.WorkGraph.TryGetRenderPhrases(partDoc.Id, out var phrases)) {
                return;
            }
            foreach (var phrase in phrases) {
                if (phrase.position - partDoc.Position > rightTick || phrase.end - partDoc.Position < leftTick) {
                    continue;
                }
                int pitchStart = phrase.position - phrase.leading - partDoc.Position;
                int startIdx = (int)Math.Max(0, (leftTick - pitchStart) / 5);
                int endIdx = (int)Math.Min(phrase.pitches.Length, (rightTick - pitchStart) / 5 + 1);
                var points = new Points();
                for (int i = startIdx; i < endIdx; ++i) {
                    float p = phrase.pitches[i];
                    if (i > startIdx && i < endIdx - 1 &&
                        p == phrase.pitches[i - 1] && p == phrase.pitches[i + 1]) {
                        continue;
                    }
                    int t = pitchStart + i * 5;
                    points.Add(viewModel.TickToneToPoint(t, p / 100 - 0.5));
                }
                if (points.Count >= 2) {
                    var geometry = new PolylineGeometry(points, false);
                    context.DrawGeometry(null, pen, geometry);
                }
            }
        }
    }
}
