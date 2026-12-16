using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Execution;
using OpenUtau.Core.Render;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using ReactiveUI;
using ReactiveUI.Primitives;
using Serilog;

namespace OpenUtau.App.Controls {
    class PartControl : Control, IDisposable, IProgress<int> {
        public static readonly DirectProperty<PartControl, double> TickWidthProperty =
            AvaloniaProperty.RegisterDirect<PartControl, double>(
                nameof(TickWidth),
                o => o.TickWidth,
                (o, v) => o.TickWidth = v);
        public static readonly DirectProperty<PartControl, double> TrackHeightProperty =
            AvaloniaProperty.RegisterDirect<PartControl, double>(
                nameof(TrackHeight),
                o => o.TrackHeight,
                (o, v) => o.TrackHeight = v);
        public static readonly DirectProperty<PartControl, double> ViewWidthProperty =
            AvaloniaProperty.RegisterDirect<PartControl, double>(
                nameof(ViewWidth),
                o => o.ViewWidth,
                (o, v) => o.ViewWidth = v);
        public static readonly DirectProperty<PartControl, double> TickOffsetProperty =
            AvaloniaProperty.RegisterDirect<PartControl, double>(
                nameof(TickOffset),
                o => o.TickOffset,
                (o, v) => o.TickOffset = v);
        public static readonly DirectProperty<PartControl, Point> OffsetProperty =
            AvaloniaProperty.RegisterDirect<PartControl, Point>(
                nameof(Offset),
                o => o.Offset,
                (o, v) => o.Offset = v);
        public static readonly DirectProperty<PartControl, string> TextProperty =
            AvaloniaProperty.RegisterDirect<PartControl, string>(
                nameof(Text),
                o => o.Text,
                (o, v) => o.Text = v);
        public static readonly DirectProperty<PartControl, bool> SelectedProperty =
            AvaloniaProperty.RegisterDirect<PartControl, bool>(
                nameof(Selected),
                o => o.Selected,
                (o, v) => o.Selected = v);
        public static readonly DirectProperty<PartControl, double> FadeInProperty =
            AvaloniaProperty.RegisterDirect<PartControl, double>(
                nameof(FadeIn),
                o => o.FadeIn,
                (o, v) => o.FadeIn = v);
        public static readonly DirectProperty<PartControl, double> FadeOutProperty =
            AvaloniaProperty.RegisterDirect<PartControl, double>(
                nameof(FadeOut),
                o => o.FadeOut,
                (o, v) => o.FadeOut = v);

        // Tick width in pixel.
        public double TickWidth {
            get => tickWidth;
            set => SetAndRaise(TickWidthProperty, ref tickWidth, value);
        }
        public double TrackHeight {
            get => trackHeight;
            set => SetAndRaise(TrackHeightProperty, ref trackHeight, value);
        }
        public double ViewWidth {
            get { return viewWidth; }
            set { SetAndRaise(ViewWidthProperty, ref viewWidth, value); }
        }
        public double TickOffset {
            get { return tickOffset; }
            set { SetAndRaise(TickOffsetProperty, ref tickOffset, value); }
        }
        public Point Offset {
            get { return offset; }
            set { SetAndRaise(OffsetProperty, ref offset, value); }
        }
        public string Text {
            get { return text; }
            set { SetAndRaise(TextProperty, ref text, value); }
        }
        public bool Selected {
            get { return selected; }
            set { SetAndRaise(SelectedProperty, ref selected, value); }
        }
        public double FadeIn {
            get { return fadeIn * TickWidth; }
            set { SetAndRaise(FadeInProperty, ref fadeIn, value); }
        }
        public double FadeOut {
            get { return Width - (fadeOut * TickWidth); }
            set { SetAndRaise(FadeOutProperty, ref fadeOut, value); }
        }

        private double tickWidth;
        private double trackHeight;
        private double viewWidth;
        private double tickOffset;
        private Point offset;
        private string text = string.Empty;
        private bool selected;
        private double fadeIn;
        private double fadeOut;
        private Geometry pointGeometry;

        public readonly UPart part;
        private const byte ContentAlpha = 0xF8;
        private readonly Pen notePen = new Pen(new SolidColorBrush(Color.FromArgb(ContentAlpha, 255, 255, 255)), 3);
        private readonly Pen fadePen = new Pen(Brushes.White);
        private List<IDisposable> unbinds = new List<IDisposable>();
        private static readonly IBrush waveformFill = new SolidColorBrush(Color.FromArgb(ContentAlpha, 255, 255, 255));
        private readonly WaveformEnvelope waveform = new WaveformEnvelope();

        private (RenderPhrase phrase, bool rendered)[] phraseBlocks = [];
        private CancellationTokenSource? waveWatchCts;

        public PartControl(UPart part, PartsCanvas canvas) {
            this.part = part;
            pointGeometry = new EllipseGeometry(new Rect(0, 0, 6, 6));

            unbinds.Add(this.Bind(TickWidthProperty, canvas.GetObservable(PartsCanvas.TickWidthProperty)));
            unbinds.Add(this.Bind(TrackHeightProperty, canvas.GetObservable(PartsCanvas.TrackHeightProperty)));
            unbinds.Add(this.Bind(WidthProperty, canvas.GetObservable(PartsCanvas.TickWidthProperty).Select(tickWidth => tickWidth * part.Duration)));
            unbinds.Add(this.Bind(HeightProperty, canvas.GetObservable(PartsCanvas.TrackHeightProperty)));
            unbinds.Add(this.Bind(OffsetProperty, canvas.WhenAnyValue(x => x.TickOffset, x => x.TrackOffset,
                (tick, track) => new Point(-tick * TickWidth, -track * TrackHeight))));
            unbinds.Add(this.Bind(ViewWidthProperty, canvas.WhenAnyValue(x => x.Bounds).Select(bounds => bounds.Width)));
            unbinds.Add(this.Bind(TickOffsetProperty, canvas.WhenAnyValue(x => x.TickOffset).Select(tickOffset => tickOffset)));

            SetPosition();
            Refersh();

            if (part is UWavePart wavePart &&
                    !AppSession.Current.WorkGraph.TryGetWaveData(wavePart.Id, out _) &&
                    wavePart.Peaks is { IsCompleted: false }) {
                waveWatchCts = new CancellationTokenSource();
                _ = WatchWaveDataAsync(wavePart, waveWatchCts.Token);
            }
        }

        private async Task WatchWaveDataAsync(UWavePart wavePart, CancellationToken ct) {
            var session = AppSession.Current;
            try {
                long version = session.StateVersion;
                while (!session.WorkGraph.TryGetWaveData(wavePart.Id, out _)) {
                    if (wavePart.Peaks is not { IsCompleted: false }) {
                        break;
                    }
                    version = await session.WaitForStateChangeAsync(version, ct).ConfigureAwait(false);
                }
                if (!ct.IsCancellationRequested) {
                    await session.Lanes.Ui.RunAsync(() => {
                        if (!ct.IsCancellationRequested) {
                            InvalidateVisual();
                        }
                    }, ct).ConfigureAwait(false);
                }
            } catch (OperationCanceledException) {
                // Control disposed or session ended before wave data arrived.
            } catch (Exception ex) {
                Log.Error(ex, "Failed to observe wave part peaks");
            }
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
            base.OnPropertyChanged(change);
            if (change.Property == OffsetProperty ||
                change.Property == TrackHeightProperty ||
                change.Property == TickWidthProperty) {
                SetPosition();
            }
            // The piano roll's view is drawn by PartsCanvas over the parts, so scrolling the
            // piano roll doesn't redraw them; redrawing every part on it would redraw all
            // parts, waveforms included, on every frame.
            if (change.Property == SelectedProperty ||
                change.Property == TextProperty ||
                change.Property == FadeInProperty ||
                change.Property == FadeOutProperty) {
                InvalidateVisual();
            }
        }

        public void SetPosition() {
            Canvas.SetLeft(this, Offset.X + part.position * tickWidth);
            Canvas.SetTop(this, Offset.Y + part.trackNo * trackHeight);
        }

        public void SetSize() {
            Width = TickWidth * part.Duration;
            Height = trackHeight;
        }

        public void Refersh() {
            Text = part.DisplayName;
            if (part is UWavePart wavePart) {
                FadeIn = wavePart.fadein;
                FadeOut = wavePart.fadeout;
            }
            InvalidateWaveform();
        }

        /// <summary>Redraws, rebuilding the waveform, as after a tempo change.</summary>
        public void InvalidateWaveform() {
            waveform.Invalidate();
            InvalidateVisual();
        }

        public override void Render(DrawingContext context) {
            var doc = AppSession.Current.DocStore.Doc;
            doc.TryGetPart(part.Id, out var partDoc);
            var voicePartDoc = partDoc as VoicePartDoc;
            var wavePartDoc = partDoc as WavePartDoc;
            var backgroundBrush = Selected ? ThemeManager.AccentBrush2 : ThemeManager.AccentBrush1;
            // Background
            bool hasVoiceNotes = part is UVoicePart vp &&
                (voicePartDoc != null ? !voicePartDoc.Notes.IsDefaultOrEmpty : vp.notes.Count > 0);
            if (Preferences.Default.RenderStatusInTrackBar && hasVoiceNotes) {
                context.DrawRectangle(Selected ? ThemeManager.AccentBrush2Semi : ThemeManager.AccentBrush1Semi, null, new Rect(1, 0, Width - 1, Height - 1), 4, 4);
            } else {
                context.DrawRectangle(backgroundBrush, null, new Rect(1, 0, Width - 1, Height - 1), 4, 4);
            }

            if (part is UVoicePart voicePart) {
                int partPos = voicePartDoc?.Position ?? part.position;
                int partEnd = voicePartDoc?.End ?? part.End;
                // Note Render Status
                if (Preferences.Default.RenderStatusInTrackBar) {
                    List<Rect> phraseRects = [];

                    // Draw part phrase blocks over background - accounting for whitespace.
                    for (int i = 0; i < phraseBlocks.Length; i++) {
                        var (phrase, rendered) = phraseBlocks[i];

                        int startX = (int) phraseRects.ElementAtOrDefault(i-1).Right;
                        int endX = (int)((phrase.end - partPos) * tickWidth);

                        // Extend to end of part if notes aren't at end of part.
                        if (i == phraseBlocks.Length - 1) endX = (int)((partEnd - partPos) * tickWidth);

                        Point topLeft = new Point(startX, 1);
                        Point bottomRight = new Point(endX + 0.5f, Height - 1);

                        var rect = new Rect(topLeft, bottomRight);
                        phraseRects.Add(rect);

                        // Draw part phrase blocks if phrase is rendered.
                        if (rendered) {
                            if (i == 0) {
                                var roundedRect = new RoundedRect(rect, new CornerRadius(4, 0, 0, 4));
                                context.DrawRectangle(backgroundBrush, null, roundedRect);
                            } else if (i == phraseBlocks.Length - 1) {
                                var roundedRect = new RoundedRect(rect, new CornerRadius(0, 4, 4, 0));
                                context.DrawRectangle(backgroundBrush, null, roundedRect);
                            } else {
                                context.DrawRectangle(backgroundBrush, null, rect);
                            }
                        }
                    }
                }
                // Notes
                if (voicePartDoc != null) {
                    var notes = voicePartDoc.Notes;
                    if (!notes.IsDefaultOrEmpty) {
                        int maxTone = int.MinValue;
                        int minTone = int.MaxValue;
                        for (int i = 0; i < notes.Length; i++) {
                            int tone = notes[i].Tone;
                            if (tone > maxTone) maxTone = tone;
                            if (tone < minTone) minTone = tone;
                        }
                        if (maxTone - minTone < 52) {
                            int additional = (52 - (maxTone - minTone)) / 2;
                            minTone -= additional;
                            maxTone += additional;
                        }
                        using var pushedState = context.PushTransform(Matrix.CreateScale(1, trackHeight / (maxTone - minTone)));
                        for (int i = 0; i < notes.Length; i++) {
                            var note = notes[i];
                            var start = new Point((int)(note.Position * tickWidth), maxTone - note.Tone);
                            var end = new Point((int)(note.End * tickWidth), maxTone - note.Tone);
                            context.DrawLine(notePen, start, end);
                        }
                    }
                } else if (voicePart.notes.Count > 0) {
                    int maxTone = voicePart.notes.Max(note => note.tone);
                    int minTone = voicePart.notes.Min(note => note.tone);
                    if (maxTone - minTone < 52) {
                        int additional = (52 - (maxTone - minTone)) / 2;
                        minTone -= additional;
                        maxTone += additional;
                    }
                    using var pushedState = context.PushTransform(Matrix.CreateScale(1, trackHeight / (maxTone - minTone)));
                    foreach (var note in voicePart.notes) {
                        var start = new Point((int)(note.position * tickWidth), maxTone - note.tone);
                        var end = new Point((int)(note.End * tickWidth), maxTone - note.tone);
                        context.DrawLine(notePen, start, end);
                    }
                }
            } else if (part is UWavePart wavePart) {
                // Waveform
                try {
                    DrawWaveform(context, wavePart, wavePartDoc, doc.TimeAxis);
                } catch (Exception e) {
                    Log.Error(e, "failed to draw waveform");
                }
                // Fade
                int fadeInTicks = wavePartDoc?.FadeIn ?? wavePart.fadein;
                int fadeOutTicks = wavePartDoc?.FadeOut ?? wavePart.fadeout;
                var brush = Brushes.White;
                var pen = Selected ? ThemeManager.AccentPen2 : ThemeManager.AccentPen1;
                using (var state = context.PushTransform(Matrix.CreateTranslation(FadeIn, 0))) {
                    context.DrawGeometry(brush, pen, pointGeometry);
                }
                if (fadeInTicks > 0) {
                    context.DrawLine(fadePen, new Point(2, Height - 2), new Point(FadeIn + 1, 2));
                }
                using (var state = context.PushTransform(Matrix.CreateTranslation(FadeOut - 6, 0))) {
                    context.DrawGeometry(brush, pen, pointGeometry);
                }
                if (fadeOutTicks > 0) {
                    context.DrawLine(fadePen, new Point(Width - 1, Height - 2), new Point(FadeOut, 2));
                }
            }

            // Text
            var textLayout = TextLayoutCache.Get(Text, Brushes.White, 12);
            using (var state = context.PushTransform(Matrix.CreateTranslation(3, 2))) {
                context.DrawRectangle(Brushes.Transparent, null, new Rect(new Point(0, 0), new Size(textLayout.Width, textLayout.Height)));
                textLayout.Draw(context, new Point());
            }
        }

        // The file's channels as lanes, on a grid from the part's start: scrolling
        // moves the whole control, so it never re-bins the samples.
        private void DrawWaveform(DrawingContext context, UWavePart wavePart, WavePartDoc? wavePartDoc, TimeAxisDoc timeAxis) {
            WavePeaks? peaks = AppSession.Current.WorkGraph.TryGetWaveData(wavePart.Id, out var waveData)
                ? waveData.Peaks
                : (wavePart.Peaks is { IsCompletedSuccessfully: true, Result: WavePeaks fallback } ? fallback : null);
            if (peaks == null) {
                return;
            }
            int partPos = wavePartDoc?.Position ?? wavePart.position;
            int partDuration = wavePartDoc?.Duration ?? wavePart.Duration;
            int skip = wavePartDoc?.Skip ?? wavePart.skip;
            double scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
            // Everything below is in device pixels. left is where the part starts,
            // from the left edge of the canvas.
            double pixelsPerTick = TickWidth * scale;
            double left = Bounds.X * scale;
            int columns = (int)Math.Ceiling(partDuration * pixelsPerTick);
            int visibleStart = Math.Clamp((int)Math.Floor(-left), 0, columns);
            int visibleEnd = Math.Clamp((int)Math.Ceiling(ViewWidth * scale - left) + 1, visibleStart, columns);
            if (visibleEnd <= visibleStart) {
                return;
            }
            double fileStartMs = timeAxis.TickPosToMsPos(partPos) - timeAxis.MsBetweenTickPos(partPos - skip, partPos);
            waveform.Update(timeAxis, (peaks, fileStartMs), partPos, pixelsPerTick,
                Lanes(peaks.Channels, Math.Round(Bounds.Height * scale), scale), visibleStart, visibleEnd, 0, columns,
                (edges, min, max) => FillColumns(peaks, fileStartMs, edges, min, max));
            // Snap the columns to whole device pixels of the canvas.
            waveform.Draw(context, Bounds.Size, scale, Math.Round(left) - left, waveformFill);
        }

        // One band per channel, 2 pixels from the edges and from each other.
        private static (double y, double height)[] Lanes(int channels, double height, double scale) {
            double gap = Math.Round(2 * scale);
            double laneHeight = Math.Floor((height - gap * (channels + 1)) / channels);
            var lanes = new (double y, double height)[channels];
            for (int i = 0; i < channels; ++i) {
                lanes[i] = (gap + i * (laneHeight + gap), laneHeight);
            }
            return lanes;
        }

        private static bool FillColumns(WavePeaks peaks, double fileStartMs, double[] edges, float[][] min, float[][] max) {
            int Frame(double ms) => (int)Math.Floor((ms - fileStartMs) * peaks.SampleRate / 1000);
            for (int i = 0; i + 1 < edges.Length; ++i) {
                int f0 = Frame(edges[i]);
                int f1 = Math.Min(Frame(edges[i + 1]), peaks.Frames);
                for (int lane = 0; lane < min.Length; ++lane) {
                    if (f0 < 0 || f0 >= peaks.Frames) {
                        min[lane][i] = max[lane][i] = float.NaN;
                    } else if (f1 > f0) {
                        peaks.MinMax(lane, f0, f1, out min[lane][i], out max[lane][i]);
                    } else {
                        // Zoomed in past one sample per column: hold the last sample.
                        int f = Math.Max(0, f0 - 1);
                        peaks.MinMax(lane, f, f + 1, out min[lane][i], out max[lane][i]);
                    }
                }
            }
            return true;
        }

        /// <summary>
        /// Updates render status of phrases within range, then updates visual if any change.
        /// Supports updating multiple phrases if any part of phrase within startTick/endTick.
        /// startTick/endTick use the absolute position of the phrase.
        /// </summary>
        public void UpdateRenderStatus(int startTick, int endTick, bool rendered) {
            if (startTick > endTick) {
                Log.Error("StartTick cannot be greater than EndTick in UpdateRenderStatus, update ignored.");
                return;
            }

            bool triggerRender = false;
            for (var index = 0; index < phraseBlocks.Length; index++) {
                var phraseBlock = phraseBlocks[index];

                // Filters phrases outside range.
                if (phraseBlock.phrase.end <= startTick || endTick <= phraseBlock.phrase.position) continue;
                if (phraseBlock.rendered == rendered) continue;

                phraseBlocks[index] = phraseBlock with { rendered = rendered };
                triggerRender = true;
            }

            if (triggerRender) InvalidateVisual();
        }

        /// <summary>
        /// Updates render status of phrase if exists, then updates visual if it changes
        /// </summary>
        public void UpdateRenderStatus(RenderPhrase phrase, bool rendered) {
            for (var i = 0; i < phraseBlocks.Length; i++) {
                var phraseBlock = phraseBlocks[i];

                if (phraseBlock.phrase.Equals(phrase)) {
                    if (phraseBlock.rendered == rendered) return;

                    phraseBlocks[i] = phraseBlock with { rendered = rendered };
                    InvalidateVisual();
                    return;
                }
            }
        }

        /// <summary>
        /// Updates the phrase blocks based on voicePart, retains render status if phrases match.
        /// Computationally expensive.
        /// </summary>
        /// <param name="voicePart">VoicePart to check render blocks by</param>
        /// <returns>Visual update required</returns>
        public bool RebuildPhraseBlocks(UVoicePart voicePart) {
            List<(RenderPhrase phrase, bool rendered)> newPhraseBlocks = [];
            List<RenderPhrase> renderedPhrases = (
                from phraseBlock
                in phraseBlocks
                where phraseBlock.rendered
                select phraseBlock.phrase)
                .ToList();

            foreach (var partPhrase in Core.Execution.AppSession.Current.WorkGraph.GetRenderPhrases(voicePart)) {
                bool rendered = false;
                // Search for rendered phrase that exists in voicePart
                foreach (var renderedPhrase in renderedPhrases) {
                    if (partPhrase.hash == renderedPhrase.hash) {
                        rendered = true;
                        break;
                    }
                }
                newPhraseBlocks.Add((partPhrase, rendered));
            }

            bool requiresVisualUpdate = newPhraseBlocks.Count != phraseBlocks.Length;
            if (!requiresVisualUpdate) {
                for (int i = 0; i < phraseBlocks.Length; i++) {
                    if (phraseBlocks[i].rendered != newPhraseBlocks[i].rendered) {
                        requiresVisualUpdate = true;
                        break;
                    }
                }
            }

            phraseBlocks = newPhraseBlocks.ToArray();
            return requiresVisualUpdate;
        }

        /// <summary>
        /// Sets all phrase blocks, and updates visual.
        /// </summary>
        public void SetAllBlocks(bool state) {
            UpdateRenderStatus(part.position, part.End, state);
        }

        public void Report(int value) { }

        public void Dispose() {
            if (waveWatchCts != null) {
                waveWatchCts.Cancel();
                waveWatchCts.Dispose();
                waveWatchCts = null;
            }
            unbinds.ForEach(u => u.Dispose());
            unbinds.Clear();
        }
    }
}
