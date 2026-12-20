using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using ReactiveUI;

namespace OpenUtau.App.Controls {
    public partial class TrackHeader : UserControl, IDisposable {
        public static readonly DirectProperty<TrackHeader, double> TrackHeightProperty =
            AvaloniaProperty.RegisterDirect<TrackHeader, double>(
                nameof(TrackHeight),
                o => o.TrackHeight,
                (o, v) => o.TrackHeight = v);
        public static readonly DirectProperty<TrackHeader, Point> OffsetProperty =
            AvaloniaProperty.RegisterDirect<TrackHeader, Point>(
                nameof(Offset),
                o => o.Offset,
                (o, v) => o.Offset = v);
        public static readonly DirectProperty<TrackHeader, int> TrackNoProperty =
            AvaloniaProperty.RegisterDirect<TrackHeader, int>(
                nameof(TrackNo),
                o => o.TrackNo,
                (o, v) => o.TrackNo = v);

        public double TrackHeight {
            get => trackHeight;
            set => SetAndRaise(TrackHeightProperty, ref trackHeight, value);
        }
        public Point Offset {
            get => offset;
            set => SetAndRaise(OffsetProperty, ref offset, value);
        }
        public int TrackNo {
            get => trackNo;
            set => SetAndRaise(TrackNoProperty, ref trackNo, value);
        }

        private double trackHeight;
        private Point offset;
        private int trackNo;
        private readonly KeyModifiers cmdKey =
            OS.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;

        public TrackHeaderViewModel? ViewModel;

        private List<IDisposable> unbinds = new List<IDisposable>();

        private Guid trackId;
        private TrackHeaderCanvas? canvas;

        public TrackHeader() {
            InitializeComponent();
            // A fader gesture, from press to release, is one undo step however many values it passes.
            // Tunnel, with handled events too: the slider handles the press itself.
            AddFaderGesture(VolumeSlider, "command.track.volume");
            AddFaderGesture(PanSlider, "command.track.pan");
        }

        void AddFaderGesture(Slider slider, string nameKey) {
            slider.AddHandler(PointerPressedEvent,
                (_, _) => ViewModel?.BeginFaderGesture(nameKey),
                RoutingStrategies.Tunnel, handledEventsToo: true);
            slider.AddHandler(PointerReleasedEvent,
                (_, _) => ViewModel?.EndFaderGesture(),
                RoutingStrategies.Tunnel, handledEventsToo: true);
            slider.AddHandler(PointerCaptureLostEvent,
                (_, _) => ViewModel?.EndFaderGesture(),
                RoutingStrategies.Direct | RoutingStrategies.Bubble, handledEventsToo: true);
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
            base.OnPropertyChanged(change);
            if (change.Property == OffsetProperty ||
                change.Property == TrackNoProperty ||
                change.Property == TrackHeightProperty) {
                SetPosition();
            }
        }

        internal void Bind(Guid trackId, TrackHeaderCanvas canvas) {
            this.trackId = trackId;
            this.canvas = canvas;
            unbinds.Add(this.Bind(TrackHeightProperty, canvas.GetObservable(TrackHeaderCanvas.TrackHeightProperty)));
            unbinds.Add(this.Bind(HeightProperty, canvas.GetObservable(TrackHeaderCanvas.TrackHeightProperty)));
            unbinds.Add(this.Bind(OffsetProperty, canvas.WhenAnyValue(x => x.TrackOffset, trackOffset => new Point(0, -trackOffset * TrackHeight))));
            SetPosition();
        }

        private void SetPosition() {
            int trackIndex = DocManager.Inst.ProjectDoc.TryGetTrack(trackId, out var td) ? td.TrackNo : 0;
            Canvas.SetLeft(this, 0);
            Canvas.SetTop(this, Offset.Y + trackIndex * trackHeight);
            if (ViewModel != null) {
                ViewModel.IsSingerVisible = trackHeight >= ViewConstants.TrackHeightDelta * 3;
                ViewModel.IsPhonemizerVisible = trackHeight >= ViewConstants.TrackHeightDelta * 4;
                ViewModel.IsRendererVisible = trackHeight >= ViewConstants.TrackHeightDelta * 5;
                ViewModel.AvatarHeight = Math.Min(trackHeight - (ViewConstants.TrackHeightDefault - 100), 100);
            }
        }

        void HeaderPointerPressed(object? sender, PointerPressedEventArgs args) {
            if (!args.GetCurrentPoint(this).Properties.IsLeftButtonPressed ||
                trackId == Guid.Empty ||
                canvas?.DataContext is not TracksViewModel tracksViewModel) {
                return;
            }
            if (args.KeyModifiers == KeyModifiers.Shift) {
                tracksViewModel.SelectTracksUntil(trackId);
            } else if (args.KeyModifiers == cmdKey) {
                tracksViewModel.ToggleSelectTrack(trackId);
            } else {
                tracksViewModel.SelectTrack(trackId);
            }
        }

        void TrackNameButtonClicked(object sender, RoutedEventArgs args) {
            ViewModel?.Rename();
            args.Handled = true;
        }

        void SingerButtonClicked(object sender, RoutedEventArgs args) {
            args.Handled = true;
            ShowSingerFlyout(sender);
        }

        void SingerButtonContextRequested(object sender, ContextRequestedEventArgs args) {
            args.Handled = true;
            ShowSingerFlyout(sender);
        }

        void ShowSingerFlyout(object sender) {
            if (ViewModel == null) {
                return;
            }
            try {
                Control anchor = SingerButton;
                if (sender != SingerButton) {
                    // Opened from the "⋯" flyout: close it and anchor to its button instead of stacking flyouts.
                    MoreButton.Flyout?.Hide();
                    anchor = MoreButton;
                }
                var viewModel = new SingerFlyoutViewModel(() => ViewModel.Singer, ViewModel.SelectSingerCommand);
                var content = new SingerFlyout() { DataContext = viewModel };
                var flyout = new Flyout() {
                    Content = content,
                    Placement = PlacementMode.BottomEdgeAlignedLeft,
                    ShowMode = FlyoutShowMode.Standard,
                };
                flyout.FlyoutPresenterClasses.Add("singerFlyout");
                viewModel.CloseRequested += flyout.Hide;
                flyout.Opened += (_, _) => DocManager.Inst.AddSubscriber(viewModel);
                flyout.Closed += (_, _) => DocManager.Inst.RemoveSubscriber(viewModel);
                content.FitToScreen(anchor);
                flyout.ShowAt(anchor);
            } catch (Exception e) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
            }
        }

        void PhonemizerButtonClicked(object sender, RoutedEventArgs args) {
            ViewModel?.RefreshPhonemizers();
            PhonemizersMenu.Open((Control)sender);
            args.Handled = true;
        }

        void PhonemizerButtonContextRequested(object sender, ContextRequestedEventArgs args) {
            args.Handled = true;
        }

        void RendererButtonClicked(object sender, RoutedEventArgs args) {
            ViewModel?.RefreshRenderers();
            if (ViewModel?.RenderersMenuItems?.Count > 0) {
                RenderersMenu.Open((Control)sender);
            }
            args.Handled = true;
        }

        void RendererButtonContextRequested(object sender, ContextRequestedEventArgs args) {
            args.Handled = true;
        }

        void VolumeFaderPointerPressed(object sender, PointerPressedEventArgs args) {
            if (args.GetCurrentPoint((Visual?)sender).Properties.IsRightButtonPressed && ViewModel != null) {
                ViewModel.Volume = 0;
                args.Handled = true;
            }
        }

        void PanFaderPointerPressed(object sender, PointerPressedEventArgs args) {
            if (args.GetCurrentPoint((Visual?)sender).Properties.IsRightButtonPressed && ViewModel != null) {
                ViewModel.Pan = 0;
                args.Handled = true;
            }
        }

        void VolumeFaderContextRequested(object sender, ContextRequestedEventArgs args) {
            if (ViewModel != null) {
                ViewModel.Volume = 0;
            }
            args.Handled = true;
        }

        void PanFaderContextRequested(object sender, ContextRequestedEventArgs args) {
            if (ViewModel != null) {
                ViewModel.Pan = 0;
            }
            args.Handled = true;
        }

        async void TrackSettingsButtonClicked(object sender, RoutedEventArgs args) {
            if (DocManager.Inst.ProjectDoc.TryGetTrack(trackId, out var td) &&
                !string.IsNullOrEmpty(td.SingerId) &&
                SingerManager.Inst.GetSinger(td.SingerId) is { Found: true }) {
                if (TopLevel.GetTopLevel(this) is Window window) {
                    var dialog = new Views.TrackSettingsDialog(trackId);
                    await dialog.ShowDialog(window);
                }
            }
        }

        void VolumePointerPressed(object sender, PointerPressedEventArgs args) {
            if (args.ClickCount == 2 && ViewModel != null) {
                ActivateVolumeOrPanTextBox(
                    VolumeTextBox, string.Format("{0:0.0}", ViewModel.Volume));
                args.Handled = true;
            }
        }
        void PanPointerPressed(object sender, PointerPressedEventArgs args) {
            if (args.ClickCount == 2 && ViewModel != null) {
                ActivateVolumeOrPanTextBox(
                    PanTextBox, string.Format("{0:0}", ViewModel.Pan));
                args.Handled = true;
            }
        }
        void VolumeOrPanTextBoxKeyDown(object sender, KeyEventArgs args) {
            if (args.Key == Key.Enter) {
                FinishVolumeOrPanInput(sender, true);
                args.Handled = true;
            } else if (args.Key == Key.Escape) {
                FinishVolumeOrPanInput(sender, false);
                args.Handled = true;
            }
        }
        void VolumeOrPanTextBoxLostFocus(object sender, FocusChangedEventArgs args) {
            FinishVolumeOrPanInput(sender, true);
            args.Handled = true;
        }
        void VolumeOrPanSliderValueChanged(object sender, RangeBaseValueChangedEventArgs args) {
            VolumeTextBox.IsVisible = false;
            VolumeTextBox.IsEnabled = false;
            PanTextBox.IsVisible = false;
            PanTextBox.IsEnabled = false;
        }

        void ActivateVolumeOrPanTextBox(TextBox textBox, string text) {
            textBox.Text = text;
            textBox.IsEnabled = true;
            textBox.IsVisible = true;
            textBox.Focus();
            // The caret would otherwise sit before the old value, so typing inserted into it.
            textBox.SelectAll();
        }

        private void MoveHandleScrolled(object? sender, PointerWheelEventArgs e) {
            Dispatcher.UIThread.Post(() => MoveHandleMoved(sender, e));
        }

        private void MoveHandlePressed(object? sender, PointerPressedEventArgs e) {
            var control = sender as Control;
            var pointer = e.GetCurrentPoint(control);
            if (control != null && pointer.Properties.IsLeftButtonPressed) {
                e.Pointer.Capture(control);
            }
        }

        private void MoveHandleReleased(object? sender, PointerReleasedEventArgs e) {
            if (e.InitialPressMouseButton == MouseButton.Left && canvas != null) {
                Cursor = null;
                Point point = e.GetPosition(canvas);
                int tracksMaxIdx = DocManager.Inst.ProjectDoc.Tracks.Length - 1;
                double sizeHidden = Math.Abs(Offset.Y);
                if (DocManager.Inst.ProjectDoc.TryGetTrack(trackId, out var td)) {
                    bool isAboveCenter = Canvas.GetTop(this) + TrackHeight / 2 > point.Y;
                    int position = (int) Math.Round((sizeHidden + point.Y - (isAboveCenter ? 0 : TrackHeight)) / TrackHeight);
                    int idx = Math.Clamp(position, 0, tracksMaxIdx);

                    if (td.TrackNo != idx) {
                        DocManager.Inst.StartUndoGroup("command.track.order");
                        DocManager.Inst.ExecuteCmd(new SetTrackNoCommand(trackId, td.TrackNo, idx));
                        DocManager.Inst.EndUndoGroup();
                    }
                }
                if (canvas.TrackMover != null) {
                    canvas.TrackMover.IsVisible = false;
                }
            }
            e.Pointer.Capture(null);
        }

        private void MoveHandleMoved(object? sender, PointerEventArgs e) {
            var control = sender as Control;
            var pointer = e.GetCurrentPoint(control);
            if (pointer.Properties.IsLeftButtonPressed && e.Pointer.Captured == control && canvas?.TrackMover != null) {
                canvas.TrackMover.IsVisible = true;
                Cursor = ViewConstants.cursorSizeNS;
                double maxHeight = DocManager.Inst.ProjectDoc.Tracks.Length * TrackHeight;
                Point point = e.GetPosition(canvas);
                double offset = Math.Abs(Offset.Y);
                double leftOver = offset % TrackHeight;
                if (trackId != Guid.Empty) {
                    double position = Math.Round((point.Y + leftOver) / TrackHeight) * TrackHeight;
                    double finalPos = Math.Clamp(position - leftOver, -leftOver, maxHeight - offset);
                    Canvas.SetTop(canvas.TrackMover, finalPos);
                }
            }
        }

        private void FinishVolumeOrPanInput(object sender, bool commit) {
            if (sender == VolumeTextBox) {
                if (!VolumeTextBox.IsVisible) {
                    return; // Avoid double commit.
                }
                VolumeTextBox.IsVisible = false;
                VolumeTextBox.IsEnabled = false;
                if (commit && double.TryParse(VolumeTextBox.Text, out var volume) && ViewModel != null) {
                    ViewModel.Volume = Math.Clamp(volume, VolumeSlider.Minimum, VolumeSlider.Maximum);
                }
            } else {
                if (!PanTextBox.IsVisible) {
                    return; // Avoid double commit.
                }
                PanTextBox.IsVisible = false;
                PanTextBox.IsEnabled = false;
                if (commit && double.TryParse(PanTextBox.Text, out var pan) && ViewModel != null) {
                    ViewModel.Pan = Math.Clamp(pan, PanSlider.Minimum, PanSlider.Maximum);
                }
            }
        }

        public void Dispose() {
            unbinds.ForEach(u => u.Dispose());
            unbinds.Clear();
        }
    }
}
