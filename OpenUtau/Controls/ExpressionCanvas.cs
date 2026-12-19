using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;
using OpenUtau.ViewModels;
using ReactiveUI;
using ReactiveUI.Primitives;

namespace OpenUtau.App.Controls {
    public enum ExpDisMode { Hidden, Visible, Shadow };

    class ExpressionCanvas : Control {
        public static readonly DirectProperty<ExpressionCanvas, double> TickWidthProperty =
            AvaloniaProperty.RegisterDirect<ExpressionCanvas, double>(
                nameof(TickWidth),
                o => o.TickWidth,
                (o, v) => o.TickWidth = v);
        public static readonly DirectProperty<ExpressionCanvas, double> TickOffsetProperty =
            AvaloniaProperty.RegisterDirect<ExpressionCanvas, double>(
                nameof(TickOffset),
                o => o.TickOffset,
                (o, v) => o.TickOffset = v);
        public static readonly DirectProperty<ExpressionCanvas, Guid?> PartIdProperty =
            AvaloniaProperty.RegisterDirect<ExpressionCanvas, Guid?>(
                nameof(PartId),
                o => o.PartId,
                (o, v) => o.PartId = v);
        public static readonly DirectProperty<ExpressionCanvas, string> KeyProperty =
            AvaloniaProperty.RegisterDirect<ExpressionCanvas, string>(
                nameof(Key),
                o => o.Key,
                (o, v) => o.Key = v);
        public static readonly DirectProperty<ExpressionCanvas, bool> ShowRealCurveProperty =
            AvaloniaProperty.RegisterDirect<ExpressionCanvas, bool>(
                nameof(ShowRealCurve),
                o => o.ShowRealCurve,
                (o, v) => o.ShowRealCurve = v);

        public static readonly DirectProperty<ExpressionCanvas, ExpDisMode> DisplayModeProperty =
            AvaloniaProperty.RegisterDirect<ExpressionCanvas, ExpDisMode>(
                nameof(DisplayMode), o => o.DisplayMode, (o, v) => o.DisplayMode = v);

        public double TickWidth {
            get => tickWidth;
            private set => SetAndRaise(TickWidthProperty, ref tickWidth, value);
        }
        public double TickOffset {
            get => tickOffset;
            private set => SetAndRaise(TickOffsetProperty, ref tickOffset, value);
        }
        public Guid? PartId {
            get => partId;
            set => SetAndRaise(PartIdProperty, ref partId, value);
        }
        public string Key {
            get => key;
            set => SetAndRaise(KeyProperty, ref key, value);
        }
        public bool ShowRealCurve {
            get => showRealCurve;
            set => SetAndRaise(ShowRealCurveProperty, ref showRealCurve, value);
        }

        public ExpDisMode DisplayMode {
            get => displayMode;
            set => SetAndRaise(DisplayModeProperty, ref displayMode, value);
        }

        private double tickWidth;
        private double tickOffset;
        private Guid? partId;
        private string key = string.Empty;
        private bool showRealCurve = true;
        private ExpDisMode displayMode = ExpDisMode.Visible;

        private HashSet<Guid> selectedNoteIds = new HashSet<Guid>();
        private CurveSelection curveSelection = new CurveSelection();
        private Geometry pointGeometry;
        private Geometry circleGeometry;

        public ExpressionCanvas() {
            ClipToBounds = true;
            pointGeometry = new EllipseGeometry(new Rect(-2.5, -2.5, 5, 5));
            circleGeometry = new EllipseGeometry(new Rect(-4.5, -4.5, 9, 9));
            MessageBus.Current.Listen<NotesRefreshEvent>()
                .Subscribe(_ => InvalidateVisual());
            MessageBus.Current.Listen<RealCurveRefreshEvent>()
                .Subscribe(_ => {
                    if (ShowRealCurve) {
                        InvalidateVisual();
                    }
                });
            MessageBus.Current.Listen<NotesSelectionEvent>()
                .Subscribe(e => {
                    selectedNoteIds.Clear();
                    selectedNoteIds.UnionWith(e.selectedNoteIds);
                    selectedNoteIds.UnionWith(e.tempSelectedNoteIds);
                    InvalidateVisual();
                });
            MessageBus.Current.Listen<CurveSelectionEvent>()
                .Subscribe(e => {
                    curveSelection = e.selection;
                    InvalidateVisual();
                });
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
            base.OnPropertyChanged(change);
            InvalidateVisual();
        }

        public override void Render(DrawingContext context) {
            base.Render(context);

            // Skip rendering if hidden
            if (DisplayMode == ExpDisMode.Hidden) {
                return;
            }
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
            if (!doc.TryGetTrackExpression(partDoc.TrackNo, key, out var descriptor)) {
                return;
            }
            if (descriptor.Max <= descriptor.Min) {
                return;
            }

            if (DisplayMode != ExpDisMode.Shadow) {
                DrawBackgroundForHitTest(context);
            }

            double leftTick = TickOffset - 480;
            double rightTick = TickOffset + Bounds.Width / TickWidth + 480;
            double optionHeight = descriptor.Type == UExpressionType.Options && descriptor.Options.Length > 0
                ? Bounds.Height / descriptor.Options.Length
                : 0;
            if (descriptor.Type == UExpressionType.MaskedCurve) {
                DrawMaskedCurve(context, viewModel, partDoc, descriptor, leftTick, rightTick);
                return;
            }
            if (descriptor.Type == UExpressionType.Curve) {
                IReadOnlyList<int>? curveXs = null;
                IReadOnlyList<int>? curveYs = null;
                IReadOnlyList<int>? realXs = null;
                IReadOnlyList<int>? realYs = null;
                bool hasCurve = false;
                if (DisplayMode != ExpDisMode.Shadow &&
                    viewModel.TryGetActiveCurvePreview(descriptor.Abbr, out var previewCurve) &&
                    previewCurve != null) {
                    curveXs = previewCurve.Xs;
                    curveYs = previewCurve.Ys;
                    realXs = previewCurve.RealXs;
                    realYs = previewCurve.RealYs;
                    hasCurve = true;
                } else if (partDoc.FindCurve(descriptor.Abbr) is { } curveDoc) {
                    curveXs = curveDoc.Xs;
                    curveYs = curveDoc.Ys;
                    realXs = curveDoc.RealXs.IsDefault ? null : curveDoc.RealXs;
                    realYs = curveDoc.RealYs.IsDefault ? null : curveDoc.RealYs;
                    hasCurve = true;
                }
                double defaultHeight = Math.Round(Bounds.Height - Bounds.Height * (descriptor.DefaultValue - descriptor.Min) / (descriptor.Max - descriptor.Min));

                var lPen = DisplayMode == ExpDisMode.Shadow ? ThemeManager.NeutralAccentPen : ThemeManager.AccentPen1;
                var lPen2 = DisplayMode == ExpDisMode.Shadow ? ThemeManager.NeutralAccentPenThickness3 : ThemeManager.AccentPen1Thickness3;
                var lPenSelected = DisplayMode == ExpDisMode.Shadow ? ThemeManager.NeutralAccentPen : ThemeManager.AccentPen2;
                var lPen2Selected = DisplayMode == ExpDisMode.Shadow ? ThemeManager.NeutralAccentPenThickness3 : ThemeManager.AccentPen2Thickness3;
                var lPen3 = new Pen(ThemeManager.NeutralAccentBrush, 1, new DashStyle(new double[] { 4, 4 }, 0));
                var brush = DisplayMode == ExpDisMode.Shadow ? ThemeManager.NeutralAccentBrush : ThemeManager.AccentBrush1;

                double x3 = Math.Round(viewModel.TickToneToPoint(leftTick, 0).X);
                double x4 = Math.Round(viewModel.TickToneToPoint(rightTick, 0).X);
                context.DrawLine(lPen3, new Point(x3, defaultHeight), new Point(x4, defaultHeight));

                curveSelection.GetWholeCurveAndSelection(descriptor.Abbr, curveXs, curveYs, out List<int> xs, out List<int> ys);
                if (!hasCurve) {
                    xs.Insert(0, (int)leftTick);
                    xs.Add((int)rightTick);
                    for (int i = 0; i < xs.Count - 1; i++) {
                        double x1 = Math.Round(viewModel.TickToneToPoint(xs[i], 0).X);
                        double x2 = Math.Round(viewModel.TickToneToPoint(xs[i + 1], 0).X);
                        if (curveSelection.HasValue(descriptor.Abbr)) {
                            if (curveSelection.StartPoint.x <= xs[i] && xs[i] <= curveSelection.EndPoint.x
                                && curveSelection.StartPoint.x <= xs[i + 1] && xs[i + 1] <= curveSelection.EndPoint.x) {
                                context.DrawLine(lPenSelected, new Point(x1, defaultHeight), new Point(x2, defaultHeight));
                            } else {
                                context.DrawLine(lPen, new Point(x1, defaultHeight), new Point(x2, defaultHeight));
                            }
                        } else {
                            context.DrawLine(lPen, new Point(x1, defaultHeight), new Point(x2, defaultHeight));
                        }
                    }
                    return;
                }

                int lTick = (int)Math.Floor(leftTick / 5) * 5;
                int rTick = (int)Math.Ceiling(rightTick / 5) * 5;
                int index = xs.BinarySearch(lTick);
                if (index < 0) {
                    index = -index - 1;
                }
                index = Math.Max(0, index) - 1;

                // Create geometry elements for the custom curve fill
                var fillGeometry = new PathGeometry();
                var fillFigure = new PathFigure { IsClosed = true };
                bool fillStarted = false;

                IPen? activePen = null;
                var runPoints = new Points();
                void FlushRun() {
                    if (activePen != null && runPoints.Count >= 2) {
                        context.DrawGeometry(null, activePen, new PolylineGeometry(runPoints, false));
                        runPoints = new Points();
                    } else {
                        runPoints.Clear();
                    }
                    activePen = null;
                }

                while (index < xs.Count) {
                    float tick1 = index < 0 ? lTick : xs[index];
                    float value1 = index < 0 ? descriptor.DefaultValue : ys[index];
                    double x1 = viewModel.TickToneToPoint(tick1, 0).X;
                    double y1 = defaultHeight - Bounds.Height * (value1 - descriptor.DefaultValue) / (descriptor.Max - descriptor.Min);
                    float tick2 = index == xs.Count - 1 ? rTick : xs[index + 1];
                    float value2 = index == xs.Count - 1 ? descriptor.DefaultValue : ys[index + 1];
                    double x2 = viewModel.TickToneToPoint(tick2, 0).X;
                    double y2 = defaultHeight - Bounds.Height * (value2 - descriptor.DefaultValue) / (descriptor.Max - descriptor.Min);

                    if (!fillStarted) {
                        fillFigure.StartPoint = new Point(x1, defaultHeight);
                        fillFigure.Segments!.Add(new LineSegment { Point = new Point(x1, y1), IsStroked = false });
                        fillStarted = true;
                    }
                    fillFigure.Segments!.Add(new LineSegment { Point = new Point(x2, y2), IsStroked = false });

                    if (tick2 >= rTick || index == xs.Count - 1) {
                        fillFigure.Segments!.Add(new LineSegment { Point = new Point(x2, defaultHeight), IsStroked = false });
                    }

                    IPen pen;
                    if (curveSelection.HasValue(descriptor.Abbr)) {
                        if (curveSelection.StartPoint.x <= tick1 && tick1 <= curveSelection.EndPoint.x
                            && curveSelection.StartPoint.x <= tick2 && tick2 <= curveSelection.EndPoint.x) {
                            pen = value1 == descriptor.DefaultValue && value2 == descriptor.DefaultValue ? lPenSelected : lPen2Selected;
                        } else {
                            pen = value1 == descriptor.DefaultValue && value2 == descriptor.DefaultValue ? lPen : lPen2;
                        }
                    } else {
                        pen = value1 == descriptor.DefaultValue && value2 == descriptor.DefaultValue ? lPen : lPen2;
                    }
                    var p1 = new Point(x1, y1);
                    var p2 = new Point(x2, y2);
                    if (!ReferenceEquals(pen, activePen)) {
                        FlushRun();
                        activePen = pen;
                        runPoints.Add(p1);
                    }
                    if (runPoints.Count >= 2 && runPoints[^1].Y == p2.Y && runPoints[^2].Y == p2.Y) {
                        runPoints[^1] = p2;
                    } else {
                        runPoints.Add(p2);
                    }
                    index++;
                    if (tick2 >= rTick) {
                        break;
                    }
                }
                FlushRun();

                if (fillStarted) {
                    fillGeometry.Figures!.Add(fillFigure);
                    using (var state = context.PushOpacity(0.2)) {
                        context.DrawGeometry(brush, null, fillGeometry);
                    }
                }

                if (ShowRealCurve && realXs != null && realYs != null && realXs.Count > 0) {
                    int baseIndexL = BinarySearch(realXs, lTick);
                    if (baseIndexL < 0) {
                        baseIndexL = ~baseIndexL;
                    }
                    baseIndexL = Math.Max(0, baseIndexL - 1);
                    int baseIndexR = BinarySearch(realXs, rTick);
                    if (baseIndexR < 0) {
                        baseIndexR = ~baseIndexR;
                    }
                    int offset = baseIndexL;
                    while (offset < baseIndexR) {
                        int start = offset;
                        while (start < baseIndexR && realYs[start] < 0) ++start;
                        int end = start;
                        while (end < baseIndexR && realYs[end] >= 0) ++end;
                        if (end - start < 2) {
                            offset = end;
                            continue;
                        }
                        var geometry = new PathGeometry();
                        var figure = new PathFigure {
                            IsClosed = false
                        };
                        for (int i = start; i < end; ++i) {
                            float tick = realXs[i];
                            float value = realYs[i];
                            double x = viewModel.TickToneToPoint(tick, 0).X;
                            double y = Bounds.Height * (1 - value / 1000.0);

                            if (i == start) {
                                figure.StartPoint = new Point(x, Bounds.Height);
                            }
                            figure.Segments!.Add(new LineSegment {
                                Point = new Point(x, y),
                                IsStroked = i != start
                            });
                            if (i == end - 1) {
                                figure.Segments!.Add(new LineSegment {
                                    Point = new Point(x, Bounds.Height),
                                    IsStroked = false
                                });
                            }
                        }
                        geometry.Figures!.Add(figure);
                        context.DrawGeometry(ThemeManager.RealCurveFillBrush, ThemeManager.RealCurvePen, geometry);
                        offset = end;
                    }
                }
                DrawDrivenCurve(context, viewModel, partDoc, descriptor, lTick, rTick);
                return;
            }
            bool isAutoAlt = descriptor.Type == UExpressionType.Numerical
                && Key == OpenUtau.Core.Format.Ustx.ALT
                && descriptor.Min < 0;
            if (descriptor.Type == UExpressionType.Numerical) {
                double p1 = Math.Round(viewModel.TickToneToPoint(leftTick, 0).X);
                double p2 = Math.Round(viewModel.TickToneToPoint(rightTick, 0).X);
                var dashedPen = new Pen(ThemeManager.NeutralAccentBrushSemi, 1, new DashStyle(new double[] { 4, 4 }, 0));
                double baselineValue = isAutoAlt ? 0f : descriptor.DefaultValue;
                double defaultHeight = Math.Round(Bounds.Height - Bounds.Height * (baselineValue - descriptor.Min) / (descriptor.Max - descriptor.Min));
                context.DrawLine(dashedPen, new Point(p1, defaultHeight), new Point(p2, defaultHeight));
            }
            var drivenValues = DrivenPhonemeValues(partDoc);
            var shadowHPen = new Pen(ThemeManager.NeutralAccentBrush, 3);
            var shadowVPen = new Pen(ThemeManager.NeutralAccentBrush, 3);

            if (session.WorkGraph.TryGetLivePhonemes(partDoc.Id, out var livePhonemes)) {
                var layout = session.WorkGraph.GetOrBuildNoteLayout(doc, partDoc.Id);
                var notesById = new Dictionary<Guid, NoteDoc>(partDoc.Notes.Length);
                for (int n = 0; n < partDoc.Notes.Length; n++) {
                    notesById[partDoc.Notes[n].Id] = partDoc.Notes[n];
                }
                var phonemes = livePhonemes.Phonemes;
                for (int pIdx = 0; pIdx < phonemes.Length; pIdx++) {
                    var phoneme = phonemes[pIdx];
                    if (phoneme.Error) {
                        continue;
                    }
                    double leftBound = phoneme.Position;
                    double rightBound = phoneme.End;
                    if (leftBound >= rightTick || rightBound <= leftTick) {
                        continue;
                    }
                    var hPen = DisplayMode == ExpDisMode.Shadow ? shadowHPen : (selectedNoteIds.Contains(phoneme.NoteId) ? ThemeManager.AccentPen2Thickness3 : ThemeManager.AccentPen1Thickness3);
                    var vPen = DisplayMode == ExpDisMode.Shadow ? shadowVPen : (selectedNoteIds.Contains(phoneme.NoteId) ? ThemeManager.AccentPen2Thickness3 : ThemeManager.AccentPen1Thickness3);
                    var brush = DisplayMode == ExpDisMode.Shadow ? ThemeManager.NeutralAccentBrush : (selectedNoteIds.Contains(phoneme.NoteId) ? ThemeManager.AccentBrush2 : ThemeManager.AccentBrush1);

                    var (value, overriden) = ResolvePhonemeExpression(partDoc, notesById, layout, phoneme, descriptor);
                    double x1 = Math.Round(viewModel.TickToneToPoint(phoneme.Position, 0).X);
                    double x2 = Math.Round(viewModel.TickToneToPoint(phoneme.End, 0).X);

                    if (descriptor.Type == UExpressionType.Numerical) {
                        if (drivenValues.TryGetValue(phoneme.Position, out float drivenValue)) {
                            double drivenHeight = Bounds.Height - Bounds.Height * (drivenValue - descriptor.Min) / (descriptor.Max - descriptor.Min);
                            context.DrawLine(DrivenPen, new Point(x1, drivenHeight), new Point(Math.Max(x1, x2), drivenHeight));
                        }
                        double valueHeight = Math.Round(Bounds.Height - Bounds.Height * (value - descriptor.Min) / (descriptor.Max - descriptor.Min));
                        double zeroHeight = Math.Round(Bounds.Height - Bounds.Height * (0f - descriptor.Min) / (descriptor.Max - descriptor.Min));

                        double rectX = x1;
                        double rectY = Math.Min(zeroHeight, valueHeight);
                        double rectHeight = Math.Abs(zeroHeight - valueHeight);
                        double rectWidth = Math.Max(0, Math.Max(x1, x2) - rectX);
                        var fillRect = new Rect(rectX, rectY, rectWidth, rectHeight);

                        double fillOpacity = overriden ? 0.20 : 0.10;
                        using (var state = context.PushOpacity(fillOpacity)) {
                            context.DrawRectangle(brush, null, fillRect);
                        }

                        context.DrawLine(vPen, new Point(x1 + 0.5, zeroHeight + 0.5), new Point(x1 + 0.5, valueHeight + 3));
                        context.DrawLine(hPen, new Point(x1 + 3, valueHeight), new Point(Math.Max(x1 + 3, x2), valueHeight));

                        using (var state = context.PushTransform(Matrix.CreateTranslation(x1 + 0.5, valueHeight))) {
                            context.DrawGeometry(overriden ? brush : ThemeManager.BackgroundBrush, vPen, pointGeometry);
                        }
                    } else if (descriptor.Type == UExpressionType.Options) {
                        for (int i = 0; i < descriptor.Options.Length; ++i) {
                            double y = optionHeight * (descriptor.Options.Length - 1 - i + 0.5);
                            using (var state = context.PushTransform(Matrix.CreateTranslation(x1 + 4.5, y))) {
                                if ((int)value == i) {
                                    if (overriden) {
                                        context.DrawGeometry(brush, null, pointGeometry);
                                    }
                                    context.DrawGeometry(null, hPen, circleGeometry);
                                } else {
                                    context.DrawGeometry(null, ThemeManager.NeutralAccentPenSemi, circleGeometry);
                                }
                            }
                        }
                    }
                }
            }

            if (isAutoAlt && DisplayMode != ExpDisMode.Shadow) {
                var autoLayout = TextLayoutCache.Get("auto", ThemeManager.ForegroundBrush, 12);
                double autoY = Math.Round(Bounds.Height - autoLayout.Height - 2);
                var autoSize = new Size(autoLayout.Width + 8, autoLayout.Height + 2);
                using (var state = context.PushTransform(Matrix.CreateTranslation(12, autoY))) {
                    context.DrawRectangle(
                        ThemeManager.BackgroundBrush,
                        ThemeManager.NeutralAccentPenSemi,
                        new Rect(new Point(-4, -0.5), autoSize), 4, 4);
                    autoLayout.Draw(context, new Point());
                }
            }
            if (descriptor.Type == UExpressionType.Options && DisplayMode != ExpDisMode.Shadow) {
                for (int i = 0; i < descriptor.Options.Length; ++i) {
                    string option = descriptor.Options[i];
                    if (string.IsNullOrEmpty(option)) {
                        option = "\"\"";
                    }
                    var textLayout = TextLayoutCache.Get(option, ThemeManager.ForegroundBrush, 12);
                    double y = optionHeight * (descriptor.Options.Length - 1 - i + 0.5) - textLayout.Height * 0.5;
                    y = Math.Round(y);
                    var size = new Size(textLayout.Width + 8, textLayout.Height + 2);
                    using (var state = context.PushTransform(Matrix.CreateTranslation(12, y))) {
                        context.DrawRectangle(
                            ThemeManager.BackgroundBrush,
                            ThemeManager.NeutralAccentPenSemi,
                            new Rect(new Point(-4, -0.5), size), 4, 4);
                        textLayout.Draw(context, new Point());
                    }
                }
            }
        }

        private static (float Value, bool Overridden) ResolvePhonemeExpression(
                VoicePartDoc partDoc,
                Dictionary<Guid, NoteDoc> notesById,
                Core.WorkGraph.PartNoteLayout? layout,
                Core.WorkGraph.PhonemeDoc phoneme,
                ExpressionDescriptorDoc descriptor) {
            NoteDoc? ownerNote = null;
            if (layout != null && layout.TryGetEntry(phoneme.NoteId, out var entry) && entry.ExtendsIndex >= 0 && entry.ExtendsIndex < partDoc.Notes.Length) {
                ownerNote = partDoc.Notes[entry.ExtendsIndex];
            } else {
                notesById.TryGetValue(phoneme.NoteId, out ownerNote);
            }
            if (ownerNote != null) {
                var exps = ownerNote.PhonemeExpressions;
                for (int i = 0; i < exps.Length; i++) {
                    if (exps[i].Abbr == descriptor.Abbr && exps[i].Index == phoneme.PhonemeIndex) {
                        return (exps[i].Value, true);
                    }
                }
            }
            if (!phoneme.PhonemizerExpressions.IsDefaultOrEmpty) {
                for (int i = 0; i < phoneme.PhonemizerExpressions.Length; i++) {
                    if (phoneme.PhonemizerExpressions[i].Abbr == descriptor.Abbr &&
                        phoneme.PhonemizerExpressions[i].Index == phoneme.PhonemeIndex) {
                        return (phoneme.PhonemizerExpressions[i].Value, false);
                    }
                }
            }
            return (descriptor.CustomDefaultValue, false);
        }

        private static int BinarySearch(IReadOnlyList<int> list, int value) {
            int lo = 0, hi = list.Count - 1;
            while (lo <= hi) {
                int mid = lo + ((hi - lo) >> 1);
                int cmp = list[mid].CompareTo(value);
                if (cmp == 0) return mid;
                if (cmp < 0) lo = mid + 1;
                else hi = mid - 1;
            }
            return ~lo;
        }

        static IPen DrivenPen => new Pen(ThemeManager.FinalPitchBrush, 1.5, new DashStyle(new double[] { 3, 2 }, 0), lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

        /// <summary>A masked curve's runs; nothing is drawn where it has no value.</summary>
        private void DrawMaskedCurve(DrawingContext context, NotesViewModel viewModel, VoicePartDoc voicePartDoc, ExpressionDescriptorDoc descriptor,
                double leftTick, double rightTick) {
            var curveDoc = voicePartDoc.FindMaskedCurve(descriptor.Abbr);
            if (curveDoc == null) {
                return;
            }
            IPen? pen = null;
            foreach (var run in curveDoc.Runs) {
                if (run.End < leftTick || run.X > rightTick) {
                    continue;
                }
                pen ??= DisplayMode == ExpDisMode.Shadow ? ThemeManager.NeutralAccentPenThickness3 : ThemeManager.AccentPen1Thickness3;
                var ys = run.Ys.AsSpan();
                int startIdx = Math.Max(0, (int)Math.Floor((leftTick - UMaskedCurve.interval - run.X) / UMaskedCurve.interval));
                int endIdx = Math.Min(ys.Length, (int)Math.Ceiling((rightTick + UMaskedCurve.interval - run.X) / UMaskedCurve.interval) + 1);
                var points = new Points();
                for (int i = startIdx; i < endIdx; ++i) {
                    if (i > startIdx && i < endIdx - 1 &&
                        ys[i] == ys[i - 1] && ys[i] == ys[i + 1]) {
                        continue;
                    }
                    int tick = run.X + i * UMaskedCurve.interval;
                    double x = viewModel.TickToneToPoint(tick, 0).X;
                    double y = Bounds.Height - Bounds.Height * (ys[i] - descriptor.Min) / (descriptor.Max - descriptor.Min);
                    points.Add(new Point(x, y));
                }
                if (points.Count == 1) {
                    points.Add(points[0] + new Vector(1, 0));
                }
                if (points.Count >= 2) {
                    context.DrawGeometry(null, pen, new PolylineGeometry(points, false));
                }
            }
        }

        /// <summary>What the track's expression graph drives this lane's curve to, from the built phrases.</summary>
        private void DrawDrivenCurve(DrawingContext context, NotesViewModel viewModel, VoicePartDoc partDoc, ExpressionDescriptorDoc descriptor,
                double leftTick, double rightTick) {
            var session = Core.Execution.AppSession.Current;
            if (!session.WorkGraph.TryGetRenderPhrases(partDoc.Id, out var phrases)) {
                return;
            }
            int partPos = partDoc.Position;
            foreach (var phrase in phrases) {
                if (phrase.drivenCurves == null || !phrase.drivenCurves.TryGetValue(key, out var values)
                        || phrase.position - partPos > rightTick || phrase.end - partPos < leftTick) {
                    continue;
                }
                int start = phrase.position - phrase.leading - partPos;
                int startIdx = (int)Math.Max(0, (leftTick - start) / 5);
                int endIdx = (int)Math.Min(values.Length, (rightTick - start) / 5 + 1);
                var points = new Points();
                for (int i = startIdx; i < endIdx; ++i) {
                    float v = values[i];
                    if (i > startIdx && i < endIdx - 1 &&
                        v == values[i - 1] && v == values[i + 1]) {
                        continue;
                    }
                    double x = viewModel.TickToneToPoint(start + i * 5, 0).X;
                    double y = Bounds.Height - Bounds.Height * (v - descriptor.Min) / (descriptor.Max - descriptor.Min);
                    points.Add(new Point(x, y));
                }
                if (points.Count >= 2) {
                    context.DrawGeometry(null, DrivenPen, new PolylineGeometry(points, false));
                }
            }
        }

        /// <summary>This lane's per-phoneme values the expression graph drives, by phoneme position in the part.</summary>
        private Dictionary<int, float> DrivenPhonemeValues(VoicePartDoc partDoc) {
            var result = new Dictionary<int, float>();
            var session = Core.Execution.AppSession.Current;
            if (!session.WorkGraph.TryGetRenderPhrases(partDoc.Id, out var phrases)) {
                return result;
            }
            int partPos = partDoc.Position;
            foreach (var phrase in phrases) {
                foreach (var phone in phrase.phones) {
                    if (phone.drivenExpressions != null && phone.drivenExpressions.TryGetValue(key, out float value)) {
                        result[phrase.position - partPos + phone.position] = value;
                    }
                }
            }
            return result;
        }

        private void DrawBackgroundForHitTest(DrawingContext context) {
            context.DrawRectangle(Brushes.Transparent, null, Bounds.WithX(0).WithY(0));
        }
    }
}
