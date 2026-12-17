using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using OpenUtau.App.ViewModels;
using OpenUtau.Core.Ustx;
using ReactiveUI;
using ReactiveUI.Primitives;

namespace OpenUtau.App.Controls {
    class TrackHeaderCanvas : Canvas {
        public static readonly DirectProperty<TrackHeaderCanvas, double> TrackHeightProperty =
            AvaloniaProperty.RegisterDirect<TrackHeaderCanvas, double>(
                nameof(TrackHeight),
                o => o.TrackHeight,
                (o, v) => o.TrackHeight = v);
        public static readonly DirectProperty<TrackHeaderCanvas, double> TrackOffsetProperty =
            AvaloniaProperty.RegisterDirect<TrackHeaderCanvas, double>(
                nameof(TrackOffset),
                o => o.TrackOffset,
                (o, v) => o.TrackOffset = v);
        public static readonly DirectProperty<TrackHeaderCanvas, ObservableCollection<UTrack>> ItemsProperty =
            AvaloniaProperty.RegisterDirect<TrackHeaderCanvas, ObservableCollection<UTrack>>(
                nameof(Items),
                o => o.Items,
                (o, v) => o.Items = v);

        public double TrackHeight {
            get => trackHeight;
            private set => SetAndRaise(TrackHeightProperty, ref trackHeight, value);
        }
        public double TrackOffset {
            get => trackOffset;
            private set => SetAndRaise(TrackOffsetProperty, ref trackOffset, value);
        }
        public ObservableCollection<UTrack> Items {
            get => _items;
            set => SetAndRaise(ItemsProperty, ref _items, value);
        }

        public Line? TrackMover { get; private set; }

        private double trackHeight;
        private double trackOffset;
        private ObservableCollection<UTrack> _items = new ObservableCollection<UTrack>();

        private Dictionary<Guid, TrackHeader> trackHeaders = new Dictionary<Guid, TrackHeader>();
        private TrackAdder? trackAdder;

        public TrackHeaderCanvas() {
            MessageBus.Current.Listen<TracksRefreshEvent>()
                .Subscribe(_ => {
                    foreach (var (_, header) in trackHeaders) {
                        if (header.ViewModel == null) {
                            continue;
                        }
                        header.ViewModel.JudgeMuted();
                        header.ViewModel.ManuallyRaise();
                    }
                    if (trackAdder != null) {
                        trackAdder.TrackNo = trackHeaders.Count;
                    }
                });
            MessageBus.Current.Listen<TracksSoloEvent>()
                .Subscribe(e => {
                    foreach (var (_, header) in trackHeaders) {
                        if (header.ViewModel != null) {
                            int trackNo = header.ViewModel.TrackNo - 1;
                            if (e.solo) {
                                if (trackNo == e.trackNo) {
                                    header.ViewModel.Solo = true;
                                } else if (!e.additionally) {
                                    header.ViewModel.Solo = false;
                                }
                            } else {
                                if (trackNo == e.trackNo || e.trackNo == -1) {
                                    header.ViewModel.Solo = false;
                                }
                            }
                        }
                    }
                    foreach (var (_, header) in trackHeaders) {
                        if (header.ViewModel != null) {
                            header.ViewModel.JudgeMuted();
                            header.ViewModel.ManuallyRaise();
                        }
                    }
                    Core.DocManager.Inst.SyncProjectDoc();
                });
            MessageBus.Current.Listen<TracksMuteEvent>()
                .Subscribe(e => {
                    foreach (var (_, header) in trackHeaders) {
                        if (header.ViewModel != null) {
                            int trackNo = header.ViewModel.TrackNo - 1;
                            if (e.trackNo == -1) {
                                header.ViewModel.ToggleMuteWithBool(e.allmute);
                            } else if (trackNo == e.trackNo) {
                                header.ViewModel.ToggleMute();
                            }
                        }
                    }
                    Core.DocManager.Inst.SyncProjectDoc();
                });
            MessageBus.Current.Listen<MixFxChangedNotification>()
                .Subscribe(e => {
                    foreach (var (_, header) in trackHeaders) {
                        if (header.ViewModel != null && header.ViewModel.TrackNo - 1 == e.trackNo) {
                            header.ViewModel.ManuallyRaise();
                        }
                    }
                });
            MessageBus.Current.Listen<TrackSelectionEvent>()
                .Subscribe(e => {
                    foreach (var (trackId, header) in trackHeaders) {
                        if (header.ViewModel != null) {
                            header.ViewModel.IsSelected = e.selectedTrackIds.Contains(trackId);
                            header.ViewModel.IsInMultiSelection =
                                header.ViewModel.IsSelected && e.selectedTrackIds.Count > 1;
                        }
                    }
                });
            MessageBus.Current.Listen<ThemeChangedEvent>()
                .Subscribe(_ => {
                    foreach (var (_, header) in trackHeaders) {
                        header.ViewModel?.RefreshSelectionStyle();
                    }
                });
        }

        protected override void OnInitialized() {
            base.OnInitialized();
            trackAdder = new TrackAdder();
            trackAdder.Bind(this);
            TrackMover = new() {
                IsVisible = false,
                StartPoint = new(0, 0),
                EndPoint = new (300, 0),
                StrokeThickness = 3
            };
            TrackMover.Bind(Shape.StrokeProperty,
                this.GetResourceObservable("SystemAccentColor")
                    .Select(c => new SolidColorBrush((Color)c!)));
            Children.Add(trackAdder);
            Children.Add(TrackMover);
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
            base.OnPropertyChanged(change);
            if (change.Property == ItemsProperty) {
                if (change.OldValue != null && change.OldValue is ObservableCollection<UTrack> oldCol) {
                    oldCol.CollectionChanged -= Items_CollectionChanged;
                }
                if (change.NewValue != null && change.NewValue is ObservableCollection<UTrack> newCol) {
                    newCol.CollectionChanged += Items_CollectionChanged;
                }
            } else if (change.Property == DataContextProperty) {
                if (trackAdder != null) {
                    trackAdder.DataContext = DataContext;
                }
            }
        }

        private void Items_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) {
            switch (e.Action) {
                case NotifyCollectionChangedAction.Add:
                case NotifyCollectionChangedAction.Remove:
                case NotifyCollectionChangedAction.Replace:
                    if (e.OldItems != null) {
                        foreach (var item in e.OldItems) {
                            if (item is UTrack track) {
                                Remove(track);
                            }
                        }
                    }
                    if (e.NewItems != null) {
                        foreach (var item in e.NewItems) {
                            if (item is UTrack track) {
                                Add(track);
                            }
                        }
                    }
                    break;
                case NotifyCollectionChangedAction.Reset:
                    foreach (var trackId in trackHeaders.Keys.ToArray()) {
                        Remove(trackId);
                    }
                    break;
            }
        }

        void Add(UTrack track) {
            var vm = new TrackHeaderViewModel(track);
            if (DataContext is TracksViewModel tracksViewModel) {
                vm.IsSelected = tracksViewModel.SelectedTrackIds.Contains(track.Id);
                vm.IsInMultiSelection = vm.IsSelected && tracksViewModel.SelectedTrackIds.Count > 1;
            }
            var header = new TrackHeader() {
                DataContext = vm,
                ViewModel = vm,
            };
            header.Bind(track, this);
            Children.Add(header);
            trackHeaders.Add(track.Id, header);
            if (trackAdder != null) {
                trackAdder.TrackNo = trackHeaders.Count;
            }
        }

        void Remove(UTrack track) => Remove(track.Id);

        void Remove(Guid trackId) {
            if (!trackHeaders.TryGetValue(trackId, out var header)) {
                return;
            }
            header.Dispose();
            trackHeaders.Remove(trackId);
            Children.Remove(header);
            if (trackAdder != null) {
                trackAdder.TrackNo = trackHeaders.Count;
            }
        }
    }
}
