using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using ReactiveUI;
using ReactiveUI.Primitives;

namespace OpenUtau.App.Controls {
    class PhonemeCanvas : Control {
        private static readonly IPen ErrorPen = new Pen(Brushes.Red, 1);

        public static readonly DirectProperty<PhonemeCanvas, IBrush> BackgroundProperty =
            AvaloniaProperty.RegisterDirect<PhonemeCanvas, IBrush>(
                nameof(Background),
                o => o.Background,
                (o, v) => o.Background = v);
        public static readonly DirectProperty<PhonemeCanvas, double> TickWidthProperty =
            AvaloniaProperty.RegisterDirect<PhonemeCanvas, double>(
                nameof(TickWidth),
                o => o.TickWidth,
                (o, v) => o.TickWidth = v);
        public static readonly DirectProperty<PhonemeCanvas, double> TickOffsetProperty =
            AvaloniaProperty.RegisterDirect<PhonemeCanvas, double>(
                nameof(TickOffset),
                o => o.TickOffset,
                (o, v) => o.TickOffset = v);
        public static readonly DirectProperty<PhonemeCanvas, UVoicePart?> PartProperty =
            AvaloniaProperty.RegisterDirect<PhonemeCanvas, UVoicePart?>(
                nameof(Part),
                o => o.Part,
                (o, v) => o.Part = v);
        public static readonly DirectProperty<PhonemeCanvas, bool> ShowPhonemeProperty =
            AvaloniaProperty.RegisterDirect<PhonemeCanvas, bool>(
                nameof(ShowPhoneme),
                o => o.ShowPhoneme,
                (o, v) => o.ShowPhoneme = v);

        public IBrush Background {
            get => background;
            private set => SetAndRaise(BackgroundProperty, ref background, value);
        }
        public double TickWidth {
            get => tickWidth;
            private set => SetAndRaise(TickWidthProperty, ref tickWidth, value);
        }
        public double TickOffset {
            get => tickOffset;
            private set => SetAndRaise(TickOffsetProperty, ref tickOffset, value);
        }
        public UVoicePart? Part {
            get => part;
            set => SetAndRaise(PartProperty, ref part, value);
        }
        public bool ShowPhoneme {
            get => showPhoneme;
            private set => SetAndRaise(ShowPhonemeProperty, ref showPhoneme, value);
        }

        private IBrush background = Brushes.White;
        private double tickWidth;
        private double tickOffset;
        private UVoicePart? part;
        private bool showPhoneme = true;

        private HashSet<Guid> selectedNoteIds = new HashSet<Guid>();
        private Geometry pointGeometry;
        private UPhoneme? mouseoverPhoneme;

        public PhonemeCanvas() {
            ClipToBounds = true;
            pointGeometry = new EllipseGeometry(new Rect(-2.5, -2.5, 5, 5));
            MessageBus.Current.Listen<NotesRefreshEvent>()
                .Subscribe(_ => InvalidateVisual());
            MessageBus.Current.Listen<NotesSelectionEvent>()
                .Subscribe(e => {
                    selectedNoteIds.Clear();
                    selectedNoteIds.UnionWith(e.selectedNoteIds);
                    selectedNoteIds.UnionWith(e.tempSelectedNoteIds);
                    InvalidateVisual();
                });
            MessageBus.Current.Listen<PhonemeMouseoverEvent>()
                .Subscribe(e => {
                    if (mouseoverPhoneme != e.mouseoverPhoneme) {
                        mouseoverPhoneme = e.mouseoverPhoneme;
                        InvalidateVisual();
                    }
                });
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
            base.OnPropertyChanged(change);
            InvalidateVisual();
        }

        public override void Render(DrawingContext context) {
            base.Render(context);
            if (Part == null || !ShowPhoneme) {
                return;
            }
            var viewModel = ((PianoRollViewModel?)DataContext)?.NotesViewModel;
            if (viewModel == null) {
                return;
            }
            context.DrawRectangle(Background, null, Bounds.WithX(0).WithY(0));
            double leftTick = TickOffset - 480;
            double rightTick = TickOffset + Bounds.Width / TickWidth + 480;
            // The phonemes of the other parts on the track, see-through as their notes are.
            using (context.PushOpacity(NotesCanvas.OtherPartOpacity)) {
                foreach (var other in viewModel.OtherPartsOnTrack) {
                    // Ticks of the other part, relative to the open part as the view's ticks are.
                    int offset = other.position - Part.position;
                    if (other.Duration + offset <= leftTick || rightTick <= offset) {
                        continue;
                    }
                    using var moved = context.PushTransform(Matrix.CreateTranslation(offset * TickWidth, 0));
                    RenderPhonemes(context, viewModel, other, leftTick - offset, rightTick - offset);
                }
            }
            RenderPhonemes(context, viewModel, Part, leftTick, rightTick);
        }

        /// <summary>Draws a part's phonemes between two ticks of that part, in that part's ticks.</summary>
        private void RenderPhonemes(DrawingContext context, NotesViewModel viewModel, UVoicePart part, double leftTick, double rightTick) {
            string langCode = PhonemeUIRender.getLangCode(part);
            // Renderers that do not use envelopes ignore the envelope handles (Preutter/Attack/Release/Overlap),
            // so they draw each phoneme as a simple rectangle (bar) rather than drawing the shape of the envelope.
            bool supportsEnvelope = PhonemeUIRender.SupportsPhonemeEnvelope(part);
            bool raiseText = false;
            double lastTextEndX = double.NegativeInfinity;

            const double y = 35.5;
            const double height = 24;
            var session = Core.Execution.AppSession.Current;
            var doc = session.DocStore.Doc;
            var timeAxis = doc.TimeAxis;
            var partLayout = session.WorkGraph.GetOrBuildNoteLayout(doc, part.Id);
            var phonemes = session.WorkGraph.GetLivePhonemes(part).Phonemes;
            Guid? hoverNoteId = mouseoverPhoneme?.Parent?.Id;
            int hoverPhonemeIndex = mouseoverPhoneme?.index ?? -1;

            for (int i = 0; i < phonemes.Length; i++) {
                var phoneme = phonemes[i];
                double leftBound = timeAxis.MsPosToTickPos(phoneme.PositionMs - phoneme.Preutter) - part.position;
                double rightBound = phoneme.End;
                bool overlapError = partLayout != null && partLayout.TryGetEntry(phoneme.NoteId, out var noteLayout)
                    ? noteLayout.OverlapError
                    : phoneme.ParentOverlapError;
                if (leftBound > rightTick || rightBound < leftTick || overlapError) {
                    continue;
                }
                double x = Math.Round(viewModel.TickToneToPoint(phoneme.Position, 0).X) + 0.5;
                double posMs = phoneme.PositionMs;
                if (!phoneme.Error) {
                    if (!supportsEnvelope) {
                        double xRight = Math.Round(viewModel.TickToneToPoint(phoneme.End, 0).X) + 0.5;
                        var penBar = selectedNoteIds.Contains(phoneme.NoteId) ? ThemeManager.AccentPen2 : ThemeManager.AccentPen1;
                        var brushBar = selectedNoteIds.Contains(phoneme.NoteId) ? ThemeManager.AccentBrush2Semi : ThemeManager.AccentBrush1Semi;
                        context.DrawRectangle(brushBar, penBar, new Rect(x, y, xRight - x, height + 1));
                    } else if (phoneme.Envelope.Length >= 5) {
                        double x0 = viewModel.TickToneToPoint(timeAxis.MsPosToTickPos(posMs + phoneme.Envelope[0].X) - part.position, 0).X;
                        double y0 = (1 - phoneme.Envelope[0].Y / 100) * height;
                        double x1 = viewModel.TickToneToPoint(timeAxis.MsPosToTickPos(posMs + phoneme.Envelope[1].X) - part.position, 0).X;
                        double y1 = (1 - phoneme.Envelope[1].Y / 100) * height;
                        double x2 = viewModel.TickToneToPoint(timeAxis.MsPosToTickPos(posMs + phoneme.Envelope[2].X) - part.position, 0).X;
                        double y2 = (1 - phoneme.Envelope[2].Y / 100) * height;
                        double x3 = viewModel.TickToneToPoint(timeAxis.MsPosToTickPos(posMs + phoneme.Envelope[3].X) - part.position, 0).X;
                        double y3 = (1 - phoneme.Envelope[3].Y / 100) * height;
                        double x4 = viewModel.TickToneToPoint(timeAxis.MsPosToTickPos(posMs + phoneme.Envelope[4].X) - part.position, 0).X;
                        double y4 = (1 - phoneme.Envelope[4].Y / 100) * height;

                        var pen = selectedNoteIds.Contains(phoneme.NoteId) ? ThemeManager.AccentPen2 : ThemeManager.AccentPen1;
                        var brush = selectedNoteIds.Contains(phoneme.NoteId) ? ThemeManager.AccentBrush2Semi : ThemeManager.AccentBrush1Semi;

                        var point0 = new Point(x0, y + y0);
                        var point1 = new Point(x1, y + y1);
                        var point2 = new Point(x2, y + y2);
                        var point3 = new Point(x3, y + y3);
                        var point4 = new Point(x4, y + y4);
                        var polyline = new PolylineGeometry(new Point[] { point0, point1, point2, point3, point4 }, true);
                        context.DrawGeometry(brush, pen, polyline);

                        brush = phoneme.HasPreutterDelta ? pen!.Brush : ThemeManager.BackgroundBrush;
                        using (var state = context.PushTransform(Matrix.CreateTranslation(x0, y + y0 - 1))) {
                            context.DrawGeometry(brush, pen, pointGeometry);
                        }
                        brush = phoneme.HasAttackTimeDelta ? pen!.Brush : ThemeManager.BackgroundBrush;
                        using (var state = context.PushTransform(Matrix.CreateTranslation(point1))) {
                            context.DrawGeometry(brush, pen, pointGeometry);
                        }
                        brush = phoneme.HasReleaseTimeDelta ? pen!.Brush : ThemeManager.BackgroundBrush;
                        using (var state = context.PushTransform(Matrix.CreateTranslation(point3))) {
                            context.DrawGeometry(brush, pen, pointGeometry);
                        }
                        if (i + 1 < phonemes.Length && phonemes[i + 1].Adjacent) {
                            brush = phonemes[i + 1].HasOverlapDelta ? pen!.Brush : ThemeManager.BackgroundBrush;
                            using (var state = context.PushTransform(Matrix.CreateTranslation(x4, y + y4 - 1))) {
                                context.DrawGeometry(brush, pen, pointGeometry);
                            }
                        }
                    }
                }

                var penPos = ThemeManager.AccentPen2;
                if (phoneme.RawPosition != phoneme.Position) {
                    penPos = ThemeManager.AccentPen2Thickness3;
                }
                context.DrawLine(penPos, new Point(x, y), new Point(x, y + height));

                // FIXME: Changing code below may break `HitTestAlias`.
                if (viewModel.TickWidth > ViewConstants.PianoRollTickWidthShowDetails) {
                    string phonemeText = !string.IsNullOrEmpty(phoneme.PhonemeMapped) ? phoneme.PhonemeMapped : phoneme.Phoneme;
                    if (!string.IsNullOrEmpty(phonemeText)) {
                        (double textX, double textY, Size size, TextLayout textLayout)
                        = PhonemeUIRender.AliasPosition(viewModel, phoneme, langCode, ref lastTextEndX, ref raiseText);
                        bool isHovered = hoverNoteId == phoneme.NoteId && hoverPhonemeIndex == phoneme.PhonemeIndex;
                        using (var state = context.PushTransform(Matrix.CreateTranslation(textX + 2, textY))) {
                            var pen = isHovered ? ThemeManager.AccentPen1Thickness2
                                : phoneme.Error ? ErrorPen
                                : ThemeManager.NeutralAccentPenSemi;
                            context.DrawRectangle(ThemeManager.BackgroundBrush, pen, new Rect(new Point(-2, 1.5), size), 4, 4);
                            textLayout.Draw(context, new Point());
                        }
                    }
                }
            }
        }
    }
}
