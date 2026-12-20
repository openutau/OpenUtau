using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtau.ViewModels;
using ReactiveUI;
using ReactiveUI.Primitives;
using Serilog;

namespace OpenUtau.App.Controls {
    interface IValueTip {
        void ShowValueTip();
        void HideValueTip();
        void UpdateValueTip(string text);
    }

    public partial class PianoRoll : UserControl, IValueTip, ICmdSubscriber {
        public MainWindow? MainWindow { get; set; }
        public PianoRollViewModel ViewModel;

        private readonly KeyModifiers cmdKey =
            OS.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        private KeyboardPlayState? keyboardPlayState;
        private NoteEditState? editState;
        private Point valueTipPointerPosition;
        private Control? lastNotesCanvas;    // Last known pointer position over the notes canvas, used by keyboard shortcuts
        private Point lastNotesCanvasPoint;  
        private NoteSplitEditState? keyboardSplitState;    // Non-null while S is held down and a keyboard split is in progress
        private bool splitKeyHeld;    // True from the first S key-down until S is released, to ignore key auto-repeat
        private bool shouldOpenNotesContextMenu;

        private bool isSelectingRange;
        private Point rangeSelectStartPoint = default;
        private const double RangeSelectThreshold = 5; // pixels

        private ReactiveCommand<RxVoid, RxVoid>? lyricsDialogCommand;
        private ReactiveCommand<RxVoid, RxVoid>? noteDefaultsCommand;
        private ReactiveCommand<BatchEdit, RxVoid>? noteBatchEditCommand;

        private Window RootWindow => (Window)TopLevel.GetTopLevel(this)!;

        private readonly ValueGlide hScroll;
        private readonly ValueGlide vScroll;
        private readonly ZoomGlide xZoom;
        private readonly ZoomGlide yZoom;
        
        public static readonly StyledProperty<Thickness> OffScreenMarginProperty = AvaloniaProperty.Register<PianoRoll, Thickness>(nameof(OffScreenMargin));
        public Thickness OffScreenMargin {
            get => GetValue(OffScreenMarginProperty);
            set => SetValue(OffScreenMarginProperty, value);
        }

        public PianoRoll(PianoRollViewModel model) {
            InitializeComponent();
            DataContext = ViewModel = model;
            var smoothViewport = new SmoothViewport(this);
            hScroll = smoothViewport.Scroll(HScrollBar);
            vScroll = smoothViewport.Scroll(VScrollBar);
            xZoom = smoothViewport.Zoom((position, delta) => ViewModel.NotesViewModel.OnXZoomed(position, delta));
            yZoom = smoothViewport.Zoom((position, delta) => ViewModel.NotesViewModel.OnYZoomed(position, delta));
            ValueTip.IsVisible = false;
            SetPenToolIcon();
            penTool.AddHandler(PointerPressedEvent, OnToolButtonPointerPressed, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, true);
            this.LayoutUpdated += PianoRollLayoutUpdated;
            ViewModel.WhenAnyValue(vm => vm.ToolIndex).Subscribe(_ => FinishPendingPitchCurve());
        }

        /// <summary>
        /// Applies an S-curve or sine wave still waiting for the click that ends its adjusting, so that it
        /// doesn't keep the mouse from the tool picked next.
        /// </summary>
        private void FinishPendingPitchCurve() {
            if (editState is PitchCurveState { IsInAdjustingPhase: true } pending) {
                pending.Finish();
                editState = null;
            }
        }

        private void PianoRollLayoutUpdated(object? sender, EventArgs e) {
            UpdatePortraitPosition();
        }

        private void UpdatePortraitPosition() {
            if (PortraitImage.DesiredSize.Width == 0 || PortraitCanvas.Bounds.Width == 0) return;
            // Position at top-right of row 3, with 100px margin from right
            Canvas.SetTop(PortraitImage, 0);
            Canvas.SetLeft(PortraitImage, PortraitCanvas.Bounds.Width - PortraitImage.DesiredSize.Width - 100);
        }

        public void InitializePianoRollWindowAsync() {
            noteBatchEditCommand = ReactiveCommand.Create<BatchEdit>(async edit => {
                var NotesVm = ViewModel?.NotesViewModel;
                if (NotesVm == null || NotesVm.PartId == null) {
                    return;
                }
                try {
                    var doc = DocManager.Inst.ProjectDoc;
                    var partId = NotesVm.PartId.Value;
                    var selectedNoteIds = NotesVm.Selection.ToDocList().Select(n => n.Id).ToList();
                    if (edit.IsAsync) {
                        var mainWindow =
                            (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)
                            ?.MainWindow! as MainWindow;
                        var name = ThemeManager.GetString(edit.Name);
                        await MessageBox.ShowProcessing(RootWindow, $"{name} - ? / ?",
                            ThemeManager.GetString("pianoroll.menu.batch.running"),
                            (messageBox, cancellationToken) => {
                                edit.RunAsync(doc, partId, selectedNoteIds, DocManager.Inst,
                                    (current, total) => {
                                        messageBox.SetText($"{name}: {current} / {total}");
                                    }, cancellationToken);
                            },
                            (Task t) => {
                                var e = t.Exception;
                                if (t.IsFaulted && e != null) {
                                    if (e != null) {
                                        Log.Error(e, $"Failed to run Editing Macro");
                                        var customEx = new MessageCustomizableException("Failed to run editing macro", "<translate:errors.failed.runeditingmacro>", e);
                                        DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
                                    }
                                    return;
                                }
                            }
                        );
                    } else {
                        edit.Run(doc, partId, selectedNoteIds, DocManager.Inst);
                    }
                } catch (Exception e) {
                    var customEx = new MessageCustomizableException("Failed to run editing macro", "<translate:errors.failed.runeditingmacro>", e);
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
                }

            });
            ViewModel.NoteBatchEdits.AddRange(new List<BatchEdit>() {
                new LoadRenderedPitch(),
                new RefreshRealCurves(),
                new AddTailNote("-", "pianoroll.menu.notes.addtaildash"),
                new AddTailNote("R", "pianoroll.menu.notes.addtailrest"),
                new RemoveTailNote("-", "pianoroll.menu.notes.removetaildash"),
                new RemoveTailNote("R", "pianoroll.menu.notes.removetailrest"),
                new Transpose(12, "pianoroll.menu.notes.octaveup"),
                new Transpose(-12, "pianoroll.menu.notes.octavedown"),
                new AutoLegato(),
                new CommonnoteCopy(),
                new CommonnotePaste(),
                new FixOverlap(),
                new BakePitch(),
                new RandomizeTiming(),
                new RandomizePhonemeOffset()
            }.Select(edit => new MenuItemViewModel() {
                Header = ThemeManager.GetString(edit.Name),
                Command = noteBatchEditCommand,
                CommandParameter = edit,
            }));
            if (ViewModel.NoteBatchEdits.Count > 0) {
                ViewModel.NoteBatchEdits[0].InputGesture = new KeyGesture(Key.R, KeyModifiers.Control);
            }
            ViewModel.LyricBatchEdits.AddRange(new List<BatchEdit>() {
                new RomajiToHiragana(),
                new HiraganaToRomaji(),
                new JapaneseVCVtoCV(),
                new HanziToPinyin(),
                new RemoveToneSuffix(),
                new RemoveLetterSuffix(),
                new MoveSuffixToVoiceColor(),
                new RemovePhoneticHint(),
                new AddPhoneticHints(),
                new DashToPlus(),
                new DashToPlusTilda(),
                new InsertSlur(),
            }.Select(edit => new MenuItemViewModel() {
                Header = ThemeManager.GetString(edit.Name),
                Command = noteBatchEditCommand,
                CommandParameter = edit,
            }));
            ViewModel.ResetBatchEdits.AddRange(new List<BatchEdit>() {
                new ResetAll(),
                new ResetPitchBends(),
                new ResetAllExpressions(),
                new ClearVibratos(),
                new ResetVibratos(),
                new ClearTimings(),
                new ResetAliases(),
            }.Select(edit => new MenuItemViewModel() {
                Header = ThemeManager.GetString(edit.Name),
                Command = noteBatchEditCommand,
                CommandParameter = edit,
            }));
            try {
                ViewModel.ExternalBatchEdits.AddRange(
                    DocManager.Inst.ExternalBatchEditTypes
                        .Select(type => Activator.CreateInstance(type) as BatchEdit)
                        .Where(edit => edit != null)
                        .Select(edit => new MenuItemViewModel() {
                            Header = ThemeManager.GetString(edit!.Name),
                            Command = noteBatchEditCommand,
                            CommandParameter = edit,
                        })
                );
            } catch (Exception e) {
                Log.Error(e, "Failed to load external batch edits.");
            }
            ViewModel.NoteBatchEdits.Insert(6, new MenuItemViewModel() {
                Header = ThemeManager.GetString("pianoroll.menu.notes.addbreath"),
                Command = ReactiveCommand.Create(() => {
                    AddBreathNote();
                })
            });
            ViewModel.NoteBatchEdits.Insert(9, new MenuItemViewModel() {
                Header = ThemeManager.GetString("pianoroll.menu.notes.quantize"),
                Command = ReactiveCommand.Create(() => {
                    QuantizeNotes();
                })
            });
            ViewModel.NoteBatchEdits.Add(new MenuItemViewModel() {
                Header = ThemeManager.GetString("pianoroll.menu.notes.randomizetuning"),
                Command = ReactiveCommand.Create(() => {
                    RandomizeTuning();
                })
            });
            ViewModel.NoteBatchEdits.Add(new MenuItemViewModel() {
                Header = ThemeManager.GetString("pianoroll.menu.notes.lengthencrossfade"),
                Command = ReactiveCommand.Create(() => {
                    LengthenCrossfade();
                })
            });
            ViewModel.LyricBatchEdits.Add(new MenuItemViewModel() {
                Header = ThemeManager.GetString("lyricsreplace.replace"),
                Command = ReactiveCommand.Create(() => {
                    ReplaceLyrics();
                })
            });
            lyricsDialogCommand = ReactiveCommand.Create(() => {
                EditLyrics();
            });
            noteDefaultsCommand = ReactiveCommand.Create(() => {
                EditNoteDefaults();
            });

            AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel | RoutingStrategies.Bubble);
            AddHandler(KeyUpEvent, OnKeyUp, RoutingStrategies.Tunnel | RoutingStrategies.Bubble);
            // Safety net: never leave an undo group open if focus is lost while S is held
            AddHandler(LostFocusEvent, (s, e) => ReleaseSplitKey());


            MessageBus.Current.Listen<PianorollRefreshEvent>()
                .Subscribe(e => {
                    if(e.refreshItem == "Attachment") {
                        MainWindow?.SetPianoRollAttachment();
                        ViewModel.RaisePropertyChanged(nameof(ViewModel.PianoRollDetached));
                    }
                });

            DocManager.Inst.AddSubscriber(this);
        }

        void OnMenuClosed(object sender, RoutedEventArgs args) {
            Focus(); // Force unfocus menu for key down events.
        }

        void OnMenuPointerLeave(object sender, PointerEventArgs args) {
            Focus(); // Force unfocus menu for key down events.
        }

        // Edit menu
        void OnMenuLockPitchPoints(object sender, RoutedEventArgs args) {
            Preferences.Default.LockUnselectedNotesPitch = !Preferences.Default.LockUnselectedNotesPitch;
            Preferences.Save();
            ViewModel.RaisePropertyChanged(nameof(ViewModel.LockPitchPoints));
        }
        void OnMenuLockVibrato(object sender, RoutedEventArgs args) {
            Preferences.Default.LockUnselectedNotesVibrato = !Preferences.Default.LockUnselectedNotesVibrato;
            Preferences.Save();
            ViewModel.RaisePropertyChanged(nameof(ViewModel.LockVibrato));
        }
        void OnMenuLockExpressions(object sender, RoutedEventArgs args) {
            Preferences.Default.LockUnselectedNotesExpressions = !Preferences.Default.LockUnselectedNotesExpressions;
            Preferences.Save();
            ViewModel.RaisePropertyChanged(nameof(ViewModel.LockExpressions));
        }

        // View menu
        void OnMenuShowPortrait(object sender, RoutedEventArgs args) {
            Preferences.Default.ShowPortrait = !Preferences.Default.ShowPortrait;
            Preferences.Save();
            ViewModel.RaisePropertyChanged(nameof(ViewModel.ShowPortrait));
            MessageBus.Current.SendMessage(new PianorollRefreshEvent("Portrait"));
        }
        void OnMenuShowIcon(object sender, RoutedEventArgs args) {
            Preferences.Default.ShowIcon = !Preferences.Default.ShowIcon;
            Preferences.Save();
            ViewModel.RaisePropertyChanged(nameof(ViewModel.ShowIcon));
            MessageBus.Current.SendMessage(new PianorollRefreshEvent("Portrait"));
        }
        void OnMenuShowGhostNotes(object sender, RoutedEventArgs args) {
            Preferences.Default.ShowGhostNotes = !Preferences.Default.ShowGhostNotes;
            Preferences.Save();
            ViewModel.RaisePropertyChanged(nameof(ViewModel.ShowGhostNotes));
            MessageBus.Current.SendMessage(new PianorollRefreshEvent("Part"));

        }
        void OnMenuUseTrackColor(object sender, RoutedEventArgs args) {
            Preferences.Default.UseTrackColor = !Preferences.Default.UseTrackColor;
            Preferences.Save();
            ViewModel.RaisePropertyChanged(nameof(ViewModel.UseTrackColor));
            MessageBus.Current.SendMessage(new PianorollRefreshEvent("TrackColor"));
        }
        void OnMenuFullScreen(object sender, RoutedEventArgs args) {
            RootWindow.WindowState = RootWindow.WindowState == WindowState.FullScreen
                ? WindowState.Normal
                : WindowState.FullScreen;
        }
        void OnMenuDegreeStyle(object sender, RoutedEventArgs args) {
            if (sender is MenuItem menu && int.TryParse(menu.Tag?.ToString(), out int tag)) {
                Preferences.Default.DegreeStyle = tag;
                Preferences.Save();
                ViewModel.RaisePropertyChanged(nameof(ViewModel.DegreeStyle0));
                ViewModel.RaisePropertyChanged(nameof(ViewModel.DegreeStyle1));
                ViewModel.RaisePropertyChanged(nameof(ViewModel.DegreeStyle2));
                MessageBus.Current.SendMessage(new PianorollRefreshEvent("Part"));
            }
        }
        void OnMenuLockStartTime(object sender, RoutedEventArgs args) {
            if (sender is MenuItem menu && int.TryParse(menu.Tag?.ToString(), out int tag)) {
                Preferences.Default.LockStartTime = tag;
                Preferences.Save();
                ViewModel.RaisePropertyChanged(nameof(ViewModel.LockStartTime0));
                ViewModel.RaisePropertyChanged(nameof(ViewModel.LockStartTime1));
                ViewModel.RaisePropertyChanged(nameof(ViewModel.LockStartTime2));
            }
        }
        void OnMenuPlaybackAutoScroll(object sender, RoutedEventArgs args) {
            if (sender is MenuItem menu && int.TryParse(menu.Tag?.ToString(), out int tag)) {
                Preferences.Default.PlaybackAutoScroll = tag;
                Preferences.Save();
                ViewModel.RaisePropertyChanged(nameof(ViewModel.PlaybackAutoScroll0));
                ViewModel.RaisePropertyChanged(nameof(ViewModel.PlaybackAutoScroll1));
                ViewModel.RaisePropertyChanged(nameof(ViewModel.PlaybackAutoScroll2));
            }
        }

        async void OnMenuSingers(object sender, RoutedEventArgs args) {
            if (MainWindow != null) {
                await MainWindow.OpenSingersWindowAsync();
            }
            RootWindow.Activate();
            try {
                USinger? singer = null;
                UOto? oto = null;
                var doc = DocManager.Inst.ProjectDoc;
                if (ViewModel.NotesViewModel.PartId is Guid partId && doc.TryGetVoicePart(partId, out var partDoc) &&
                    partDoc.TrackNo >= 0 && partDoc.TrackNo < doc.Tracks.Length) {
                    var singerId = doc.Tracks[partDoc.TrackNo].SingerId;
                    if (!string.IsNullOrEmpty(singerId)) {
                        singer = SingerManager.Inst.GetSinger(singerId);
                    }
                    if (!ViewModel.NotesViewModel.Selection.IsEmpty &&
                        Core.Execution.AppSession.Current.WorkGraph.TryGetLivePhonemes(partId, out var live) && live != null) {
                        var firstId = ViewModel.NotesViewModel.Selection.FirstDocOrDefault()?.Id;
                        if (firstId != null) {
                            for (int i = 0; i < live.Phonemes.Length; i++) {
                                if (live.Phonemes[i].NoteId == firstId.Value) {
                                    var p = live.Phonemes[i];
                                    string alias = !string.IsNullOrEmpty(p.PhonemeMapped) ? p.PhonemeMapped : p.Phoneme;
                                    if (singer != null && singer.TryGetOto(alias, out var foundOto)) {
                                        oto = foundOto;
                                    }
                                    break;
                                }
                            }
                        }
                    }
                }
                DocManager.Inst.ExecuteCmd(new GotoOtoNotification(singer, oto));
            } catch { }
        }

        void OnMenuSearchNote(object sender, RoutedEventArgs args) {
            SearchNote();
        }

        void OnMenuDetachPianoRoll(object sender, RoutedEventArgs args) {
            Preferences.Default.DetachPianoRoll ^= true;
            Preferences.Save();
            MessageBus.Current.SendMessage(new PianorollRefreshEvent("Attachment"));
            Dispatcher.UIThread.Post(() => {
                ViewModel.RaisePropertyChanged(nameof(ViewModel.HideMenuItemVisible));
            });
        }

        void OnHidePianoRoll(object sender, RoutedEventArgs args) {
            if (RootWindow.DataContext is MainWindowViewModel mwvm) {
                mwvm.ShowPianoRoll = false;
            }
        }

        // Edit Tools

        private CancellationTokenSource? _longPressCts;
        private async void OnToolButtonPointerPressed(object? sender, PointerPressedEventArgs args) {
            if (!args.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

            if (sender is Control control) {
                _longPressCts = new CancellationTokenSource();
                try {
                    await Task.Delay(500, _longPressCts.Token);
                    if (_longPressCts != null && !_longPressCts.IsCancellationRequested) {
                        FlyoutBase.ShowAttachedFlyout(control);
                    }
                } catch {
                    // don't open the flyout
                }
            }
        }
        private void OnToolButtonPointerReleased(object? sender, PointerReleasedEventArgs args) {
            _longPressCts?.Cancel();
            _longPressCts?.Dispose();
            _longPressCts = null;
        }
        void PenToolListBox_PointerReleased(object? sender, PointerReleasedEventArgs args) {
            FlyoutBase.GetAttachedFlyout(penTool)?.Hide(); ;
            SetPenToolIcon();
        }
        void SetPenToolIcon() {
            penTool.Classes.Remove("penTool");
            penTool.Classes.Remove("penPlusTool");
            penTool.Classes.Add(ViewModel.EditTool.PenToolVariation == 1 ? "penPlusTool" : "penTool");
        }

        void SearchNote() {
            if (ViewModel.NotesViewModel.CurrentPartDoc is not { Notes.Length: > 0 }) {
                return;
            }
            SearchBar.Show(ViewModel.NotesViewModel);
        }

        void ReplaceLyrics() {
            if (ViewModel.NotesViewModel.PartId == null) {
                return;
            }
            if (ViewModel.NotesViewModel.CurrentPartDoc is not { Notes.Length: > 0 }) {
                _ = MessageBox.Show(
                    RootWindow,
                    ThemeManager.GetString("lyrics.nonote"),
                    ThemeManager.GetString("lyrics.caption"),
                    MessageBox.MessageBoxButtons.Ok);
                return;
            }

            var partId = ViewModel.NotesViewModel.PartId;
            if (partId == null || !DocManager.Inst.ProjectDoc.TryGetVoicePart(partId.Value, out var partDoc)) {
                return;
            }
            var selectedIds = ViewModel.NotesViewModel.Selection.SelectedIds;
            var notes = selectedIds.Count > 0
                ? partDoc.Notes.Where(n => selectedIds.Contains(n.Id)).ToArray()
                : partDoc.Notes.ToArray();
            if (notes.Length == 0) {
                notes = partDoc.Notes.ToArray();
            }
            var vm = new LyricsReplaceViewModel(partId.Value, notes);
            var dialog = new LyricsReplaceDialog() {
                DataContext = vm,
            };
            dialog.ShowDialog(RootWindow);
        }

        void OnMenuEditLyrics(object? sender, RoutedEventArgs e) {
            EditLyrics();
        }

        void EditLyrics() {
            if (ViewModel.NotesViewModel.PartId is not Guid partId ||
                !DocManager.Inst.ProjectDoc.TryGetVoicePart(partId, out var partDoc)) {
                return;
            }
            if (partDoc.Notes.Length < 1) {
                _ = MessageBox.Show(
                    RootWindow,
                    ThemeManager.GetString("lyrics.nonote"),
                    ThemeManager.GetString("lyrics.caption"),
                    MessageBox.MessageBoxButtons.Ok);
                return;
            }

            var vm = new LyricsViewModel();
            var (notes, selection) = ViewModel.NotesViewModel.PrepareInsertLyrics();
            vm.Start(partId, notes, selection);
            var dialog = new LyricsDialog() {
                DataContext = vm,
            };
            dialog.ShowDialog(RootWindow);
        }

        void OnMenuNoteDefaults(object sender, RoutedEventArgs args) {
            EditNoteDefaults();
        }

        void EditNoteDefaults() {
            var dialog = new NoteDefaultsDialog();
            dialog.ShowDialog(RootWindow);
            if (dialog.Position.Y < 0) {
                dialog.Position = dialog.Position.WithY(0);
            }
        }

        void AddBreathNote() {
            var notesVM = ViewModel.NotesViewModel;
            if (notesVM.PartId == null) {
                return;
            }
            if (notesVM.Selection.IsEmpty) {
                _ = MessageBox.Show(
                    RootWindow,
                    ThemeManager.GetString("lyrics.selectnotes"),
                    ThemeManager.GetString("lyrics.caption"),
                    MessageBox.MessageBoxButtons.Ok);
                return;
            }
            var dialog = new TypeInDialog() {
                Title = ThemeManager.GetString("pianoroll.menu.notes.addbreath"),
                onFinish = value => {
                    if (!string.IsNullOrWhiteSpace(value)) {
                        var edit = new Core.Editing.AddBreathNote(value);
                        try {
                            edit.Run(DocManager.Inst.ProjectDoc, notesVM.PartId.Value, notesVM.Selection.ToDocList().Select(n => n.Id).ToList(), DocManager.Inst);
                        } catch (Exception e) {
                            var customEx = new MessageCustomizableException("Failed to run editing macro", "<translate:errors.failed.runeditingmacro>", e);
                            DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
                        }
                    }
                }
            };
            dialog.SetText("br");
            dialog.ShowDialog(RootWindow);
        }

        void QuantizeNotes() {
            var notesVM = ViewModel.NotesViewModel;
            if (notesVM.PartId == null) {
                return;
            }
            var doc = DocManager.Inst.ProjectDoc;
            var edit = new QuantizeNotes(doc.Resolution * 4 / notesVM.SnapDiv);
            edit.Run(doc, notesVM.PartId.Value, notesVM.Selection.ToDocList().Select(n => n.Id).ToList(), DocManager.Inst);
        }

        void RandomizeTuning() {
            var notesVM = ViewModel.NotesViewModel;
            if (notesVM.PartId == null) {
                return;
            }
            var dialog = new SliderDialog(ThemeManager.GetString("pianoroll.menu.notes.randomizetuning"), 20, 1, 100, 1);
            dialog.onFinish = value => {
                try {
                    var edit = new RandomizeTuning((int)value);
                    edit.Run(DocManager.Inst.ProjectDoc, notesVM.PartId.Value, notesVM.Selection.ToDocList().Select(n => n.Id).ToList(), DocManager.Inst);
                } catch (Exception e) {
                    var customEx = new MessageCustomizableException("Failed to run editing macro", "<translate:errors.failed.runeditingmacro>", e);
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
                }
            };
            dialog.ShowDialog(RootWindow);
        }

        void LengthenCrossfade() {
            var notesVM = ViewModel.NotesViewModel;
            if (notesVM.PartId == null) {
                return;
            }
            var dialog = new SliderDialog(ThemeManager.GetString("pianoroll.menu.notes.lengthencrossfade"), 0.5, 0, 1, 0.1);
            dialog.onFinish = value => {
                var edit = new Core.Editing.LengthenCrossfade(value);
                try {
                    edit.Run(DocManager.Inst.ProjectDoc, notesVM.PartId.Value, notesVM.Selection.ToDocList().Select(n => n.Id).ToList(), DocManager.Inst);
                } catch (Exception e) {
                    var customEx = new MessageCustomizableException("Failed to run editing macro", "<translate:errors.failed.runeditingmacro>", e);
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
                }
            };
            dialog.ShowDialog(RootWindow);
        }

        /// <summary>
        /// Called when S is pressed. Starts a split at the pointer position, unless one
        /// is already in progress (key auto-repeat while S is held down).
        /// </summary>
        private bool SplitNoteUnderPointer() {
            if (splitKeyHeld) {
                // S is still held: auto-repeat, swallow the key event without doing anything
                return true;
            }
            splitKeyHeld = true;
            var notesVm = ViewModel.NotesViewModel;
            if (editState != null || notesVm.PartId == null
                || lastNotesCanvas == null || !lastNotesCanvas.IsPointerOver) {
                return false;
            }
            var hit = notesVm.HitTest.HitTestNote(lastNotesCanvasPoint);
            if (!hit.hitBody) {
                return false;
            }
            notesVm.DeselectNotes();
            var state = new NoteSplitEditState(lastNotesCanvas, ViewModel, this, hit.NoteId);
            if (state.BeginKeyboardSplit(lastNotesCanvasPoint)) {
                keyboardSplitState = state;       // a cut exists: follow the pointer, ignore clicks
            } else {
                state.EndKeyboardSplit();         // nothing was cut: close the undo group right away
            }
            return true;
        }

        /// <summary>Ends the ongoing keyboard split, if any (S released, focus lost...).</summary>
        private void EndKeyboardSplit() {
            if (keyboardSplitState == null) {
                return;
            }
            keyboardSplitState.EndKeyboardSplit();
            keyboardSplitState = null;
        }

        /// <summary>Called when S is released or focus is lost: re-arms the shortcut and ends any split.</summary>
        private void ReleaseSplitKey() {
            splitKeyHeld = false;
            EndKeyboardSplit();
        }

        private void OnPianoRollFocus(object sender, FocusChangedEventArgs e) {
            var input = e.Source as InputElement;
            if (input is TextBox or ComboBox or ComboBoxItem) {
                input.Focus();
            }
        }

        private void LyricBoxLostFocus(object sender, RoutedEventArgs e) {
            if (sender is InputElement { IsKeyboardFocusWithin: false }) {
                this.Focus();
            }
        }

        public void OnExpButtonClick(object sender, RoutedEventArgs args) {
            var notesVM = ViewModel.NotesViewModel;
            if (notesVM.PartId == null) {
                return;
            }
            var doc = DocManager.Inst.ProjectDoc;
            if (notesVM.PartId is Guid pid && doc.TryGetVoicePart(pid, out var vp) && doc.GetTrackByNo(vp.TrackNo) is { } td) {
                ExpressionsDialog.Open(RootWindow, td.Id);
            }
        }

        public void KeyboardPointerWheelChanged(object sender, PointerWheelEventArgs args) {
            LyricBox?.EndEdit();
            VScrollPointerWheelChanged(VScrollBar, args);
        }

        public void KeyboardPointerPressed(object sender, PointerPressedEventArgs args) {
            LyricBox?.EndEdit();
            if (keyboardPlayState != null) {
                return;
            }
            var element = (TrackBackground)sender;
            keyboardPlayState = new KeyboardPlayState(element, ViewModel);
            keyboardPlayState.Begin(args.Pointer, args.GetPosition(element));
        }

        public void KeyboardPointerMoved(object sender, PointerEventArgs args) {
            if (keyboardPlayState != null) {
                var element = (TrackBackground)sender;
                keyboardPlayState.Update(args.Pointer, args.GetPosition(element));
            }
        }

        public void KeyboardPointerReleased(object sender, PointerReleasedEventArgs args) {
            if (keyboardPlayState != null) {
                var element = (TrackBackground)sender;
                keyboardPlayState.End(args.Pointer, args.GetPosition(element));
                keyboardPlayState = null;
            }
        }

        public void HScrollPointerWheelChanged(object sender, PointerWheelEventArgs args) {
            hScroll.By(-HScrollBar.SmallChange * args.Delta.Y, SmoothViewport.IsWheelStep(args.Delta.Y));
            LyricBox?.EndEdit();
        }

        public void VScrollPointerWheelChanged(object sender, PointerWheelEventArgs args) {
            vScroll.By(-VScrollBar.SmallChange * args.Delta.Y, SmoothViewport.IsWheelStep(args.Delta.Y));
            LyricBox?.EndEdit();
        }

        public void TimelinePointerWheelChanged(object sender, PointerWheelEventArgs args) {
            var control = (Control)sender;
            var position = args.GetCurrentPoint((Visual)sender).Position;
            var size = control.Bounds.Size;
            position = position.WithX(position.X / size.Width).WithY(position.Y / size.Height);
            xZoom.By(position, 0.1 * args.Delta.Y, SmoothViewport.IsWheelStep(args.Delta.Y));
            LyricBox?.EndEdit();
        }

        public void ViewScalerPointerWheelChanged(object sender, PointerWheelEventArgs args) {
            yZoom.By(new Point(0, 0.5), 0.1 * args.Delta.Y, SmoothViewport.IsWheelStep(args.Delta.Y));
            LyricBox?.EndEdit();
        }

        public void TimelinePointerPressed(object sender, PointerPressedEventArgs args) {
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            if (point.Properties.IsLeftButtonPressed) {
                args.Pointer.Capture(control);
                ViewModel.NotesViewModel.PointToLineTick(point.Position, out int left, out int right);
                int tick = left + (ViewModel.NotesViewModel.CurrentPartDoc?.Position ?? 0);
                ViewModel.PlaybackViewModel?.MovePlayPos(tick);
            } else if (point.Properties.IsRightButtonPressed) {
                args.Pointer.Capture(control);
                isSelectingRange = true;
                rangeSelectStartPoint = point.Position;
                LyricBox?.EndEdit();
                return;
            }
            LyricBox?.EndEdit();
        }

        public void TimelinePointerMoved(object sender, PointerEventArgs args) {
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            if (point.Properties.IsLeftButtonPressed) {
                ViewModel.NotesViewModel.PointToLineTick(point.Position, out int left, out int right);
                int tick = left + (ViewModel.NotesViewModel.CurrentPartDoc?.Position ?? 0);
                ViewModel.PlaybackViewModel?.MovePlayPos(tick);
            } else if (point.Properties.IsRightButtonPressed && isSelectingRange) {
                double dx = Math.Abs(point.Position.X - rangeSelectStartPoint.X);
                if (dx >= RangeSelectThreshold) {
                    UpdateRangeSelection(point.Position);
                }
            }
        }

        public void TimelinePointerReleased(object sender, PointerReleasedEventArgs args) {
            if (isSelectingRange && args.InitialPressMouseButton == MouseButton.Right) {
                isSelectingRange = false;
                var control = (Control)sender;
                var point = args.GetCurrentPoint(control);
                double dx = Math.Abs(point.Position.X - rangeSelectStartPoint.X);
                if (dx < RangeSelectThreshold) {
                    DocManager.Inst.ExecuteCmd(new SetRangeSelectionNotification(0, 0));
                }
                args.Pointer.Capture(null);
                return;
            }
            args.Pointer.Capture(null);
        }

        public void TimelineDoubleTapped(object sender, TappedEventArgs args) {
            DocManager.Inst.ExecuteCmd(new SetRangeSelectionNotification(0, 0));
        }

        private void UpdateRangeSelection(Point currentPoint) {
            var notesVm = ViewModel.NotesViewModel;
            int partPos = notesVm.CurrentPartDoc?.Position ?? 0;
            notesVm.PointToLineTick(rangeSelectStartPoint, out int startLeft, out int startRight);
            notesVm.PointToLineTick(currentPoint, out int endLeft, out int endRight);
            int left = Math.Min(startLeft, endLeft);
            int right = Math.Max(startRight, endRight);
            DocManager.Inst.ExecuteCmd(new SetRangeSelectionNotification(left + partPos, right + partPos));
        }

        public void NotesCanvasPointerPressed(object sender, PointerPressedEventArgs args) {
            // A keyboard split is in progress (S held): ignore mouse clicks so the
            // current tool does not trigger a second action by accident
            if (keyboardSplitState != null) {
                args.Handled = true;
                return;
            }
            LyricBox?.EndEdit();
            if (ViewModel.NotesViewModel.PartId == null) {
                return;
            }
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            if (editState != null) {
                // Finalize pitch curve in adjusting phase before starting a new edit
                if (editState is PitchCurveState pcs2 && pcs2.IsInAdjustingPhase) {
                    if (point.Properties.IsLeftButtonPressed) {
                        pcs2.Apply();
                        pcs2.End(pointer: args.Pointer, point: point.Position);
                    } else {
                        // Right-click during adjusting: cancel the edit
                        pcs2.Cancel(args.Pointer);
                    }
                    editState = null;
                } else {
                    args.Pointer.Capture(null);
                    editState = null;
                    Cursor = null; 
                    return;
                }
            }
            // Gestures with modifiers work on the open part, as selecting more of its notes.
            bool pitchPointTool = ViewModel.EditTool.CurrentTool == EditTools.PitchPointTool;
            if ((point.Properties.IsLeftButtonPressed || point.Properties.IsRightButtonPressed) && args.KeyModifiers == KeyModifiers.None
                && ViewModel.NotesViewModel.HitTest.HitTestOtherPartNote(point.Position, pitchPointTool) is Guid otherPartId) {
                // The click goes on as on the open part's notes, now in the other part.
                OpenOtherPart(otherPartId);
            }
            if (point.Properties.IsLeftButtonPressed) {
                NotesCanvasLeftPointerPressed(control, point, args);
            } else if (point.Properties.IsRightButtonPressed) {
                NotesCanvasRightPointerPressed(control, point, args);
            } else if (point.Properties.IsMiddleButtonPressed) {
                editState = new NotePanningState(control, ViewModel, this);
                Cursor = ViewConstants.cursorHand;
            }
            if (editState != null) {
                editState.Begin(point.Pointer, point.Position);
                editState.Update(point.Pointer, point.Position);
            }
        }

        private void NotesCanvasLeftPointerPressed(Control control, PointerPoint point, PointerPressedEventArgs args) {
            EditTools tool = ViewModel.EditTool.CurrentTool;
            // Pitch Tools (PITD)
            if (ViewModel.EditTool.IsPitchTool) {
                ViewModel.NotesViewModel.DeselectNotes();
                if (args.KeyModifiers != cmdKey) {
                    bool overwrite = ViewModel.EditTool.OverwritePitch;
                    if (tool == EditTools.DrawPitchTool) {
                        editState = new DrawPitchState(control, ViewModel, this, overwrite);
                    } else if (tool == EditTools.PitchLineTool) {
                        editState = new PitchCurveState(control, ViewModel, this, PitchPreviewLine, PitchCurveState.CurveMode.Line, overwrite);
                    } else if (tool == EditTools.PitchSCurveTool) {
                        editState = new PitchCurveState(control, ViewModel, this, PitchPreviewLine, PitchCurveState.CurveMode.SCurve, overwrite);
                    } else if (tool == EditTools.PitchSineWaveTool) {
                        editState = new PitchCurveState(control, ViewModel, this, PitchPreviewLine, PitchCurveState.CurveMode.Sine, overwrite);
                    } else if (tool == EditTools.PitchSmoothenTool) {
                        editState = new SmoothenPitchState(control, ViewModel, this, overwrite);
                    }
                    return;
                }
            }
            // Eraser Tool
            if (tool == EditTools.EraserTool && args.KeyModifiers != cmdKey) {
                ViewModel.NotesViewModel.DeselectNotes();
                editState = new NoteEraseEditState(control, ViewModel, this, MouseButton.Left);
                Cursor = ViewConstants.cursorNo;
                return;
            }
            // Pitch Point Tool
            var pitchPointTool = tool == EditTools.PitchPointTool && args.KeyModifiers != cmdKey;
            var pitHitInfo = ViewModel.NotesViewModel.HitTest.HitTestPitchPoint(point.Position, pitchPointTool);
            if (pitHitInfo.NoteId != Guid.Empty) {
                editState = new PitchPointEditState(control, ViewModel, this,
                    pitHitInfo.NoteId, pitHitInfo.Index, pitHitInfo.OnPoint, pitHitInfo.X, pitHitInfo.Y);
                return;
            }
            if (pitchPointTool) return;
            // Other Tools or holding cmdKey
            var vbrHitInfo = ViewModel.NotesViewModel.HitTest.HitTestVibrato(point.Position);
            if (vbrHitInfo.hit && vbrHitInfo.NoteId != Guid.Empty) {
                if (vbrHitInfo.hitToggle) {
                    ViewModel.NotesViewModel.ToggleVibrato(vbrHitInfo.NoteId);
                    return;
                }
                if (vbrHitInfo.hitStart) {
                    editState = new VibratoChangeStartState(control, ViewModel, this, vbrHitInfo.NoteId);
                    return;
                }
                if (vbrHitInfo.hitIn) {
                    editState = new VibratoChangeInState(control, ViewModel, this, vbrHitInfo.NoteId);
                    return;
                }
                if (vbrHitInfo.hitOut) {
                    editState = new VibratoChangeOutState(control, ViewModel, this, vbrHitInfo.NoteId);
                    return;
                }
                if (vbrHitInfo.hitDepth) {
                    editState = new VibratoChangeDepthState(control, ViewModel, this, vbrHitInfo.NoteId);
                    return;
                }
                if (vbrHitInfo.hitPeriod) {
                    editState = new VibratoChangePeriodState(control, ViewModel, this, vbrHitInfo.NoteId);
                    return;
                }
                if (vbrHitInfo.hitShift) {
                    editState = new VibratoChangeShiftState(
                        control, ViewModel, this, vbrHitInfo.NoteId, vbrHitInfo.point, vbrHitInfo.initialShift);
                    return;
                }
                return;
            }
            var noteHitInfo = ViewModel.NotesViewModel.HitTest.HitTestNote(point.Position);
            if (noteHitInfo.hitBody && noteHitInfo.NoteId != Guid.Empty) {
                if (noteHitInfo.hitResizeArea) {
                    editState = new NoteResizeEditState(
                        control, ViewModel, this, noteHitInfo.NoteId,
                        fromStart: noteHitInfo.hitResizeAreaFromStart);
                    Cursor = ViewConstants.cursorSizeWE;
                } else if (args.KeyModifiers == cmdKey) {
                    ViewModel.NotesViewModel.ToggleSelectNote(noteHitInfo.NoteId);
                } else if (args.KeyModifiers == KeyModifiers.Shift && ViewModel.NotesViewModel.Selection.Count > 0) {
                    ViewModel.NotesViewModel.SelectNotesUntil(noteHitInfo.NoteId);
                } else if (tool == EditTools.KnifeTool && args.KeyModifiers != cmdKey) {
                    ViewModel.NotesViewModel.DeselectNotes();
                    editState = new NoteSplitEditState(
                            control, ViewModel, this, noteHitInfo.NoteId);
                } else if (args.KeyModifiers == KeyModifiers.Alt) {
                    editState = new NoteMoveEditState(control, ViewModel, this, noteHitInfo.NoteId, true);
                    Cursor = ViewConstants.cursorSizeAll;
                } else {
                    editState = new NoteMoveEditState(control, ViewModel, this, noteHitInfo.NoteId);
                    Cursor = ViewConstants.cursorSizeAll;
                }
                return;
            }
            if (tool == EditTools.CursorTool || args.KeyModifiers == cmdKey) {
                if (args.KeyModifiers == KeyModifiers.None || args.KeyModifiers == KeyModifiers.Shift) {
                    // New selection.
                    ViewModel.NotesViewModel.DeselectNotes();
                    editState = new NoteSelectionEditState(control, ViewModel, this, SelectionBox);
                    Cursor = ViewConstants.cursorCross;
                    return;
                }
                if (args.KeyModifiers == cmdKey) {
                    // Additional selection.
                    editState = new NoteSelectionEditState(control, ViewModel, this, SelectionBox);
                    Cursor = ViewConstants.cursorCross;
                    return;
                }
                ViewModel.NotesViewModel.DeselectNotes();
            } else if (ViewModel.EditTool.IsMatch([EditTools.PenTool, EditTools.PenPlusTool])) {
                ViewModel.NotesViewModel.DeselectNotes();
                editState = new NoteDrawEditState(control, ViewModel, this, ViewModel.NotesViewModel.PlayTone);
            }
        }

        private void NotesCanvasRightPointerPressed(Control control, PointerPoint point, PointerPressedEventArgs args) {
            if (ViewModel.NotesContextMenuItems.Count > 0) {
                ViewModel.NotesContextMenuItems.Clear();
            }
            // Pitch Tools (PITD)
            if (ViewModel.EditTool.IsPitchTool) {
                editState = new ResetPitchState(control, ViewModel, this);
                return;
            }
            // Pitch point context menu
            if (ViewModel.NotesViewModel.ShowPitch) {
                var pitHitInfo = ViewModel.NotesViewModel.HitTest.HitTestPitchPoint(point.Position, false);
                if (pitHitInfo.NoteDoc != null && pitHitInfo.Index >= 0 && pitHitInfo.Index < pitHitInfo.NoteDoc.Pitch.Data.Length) {
                    var shapes = new List<MenuItemViewModel>();
                    var currentShape = pitHitInfo.NoteDoc.Pitch.Data[pitHitInfo.Index].Shape;
                    shapes.Add(new MenuItemViewModel(currentShape == PitchPointShape.io) {
                        Header = ThemeManager.GetString("context.pitch.easeinout"),
                        Command = ViewModel.PitEaseInOutCommand,
                        CommandParameter = pitHitInfo,
                    });
                    shapes.Add(new MenuItemViewModel(currentShape == PitchPointShape.l) {
                        Header = ThemeManager.GetString("context.pitch.linear"),
                        Command = ViewModel.PitLinearCommand,
                        CommandParameter = pitHitInfo,
                    });
                    shapes.Add(new MenuItemViewModel(currentShape == PitchPointShape.i) {
                        Header = ThemeManager.GetString("context.pitch.easein"),
                        Command = ViewModel.PitEaseInCommand,
                        CommandParameter = pitHitInfo,
                    });
                    shapes.Add(new MenuItemViewModel(currentShape == PitchPointShape.o) {
                        Header = ThemeManager.GetString("context.pitch.easeout"),
                        Command = ViewModel.PitEaseOutCommand,
                        CommandParameter = pitHitInfo,
                    });
                    shapes.Add(new MenuItemViewModel(currentShape == PitchPointShape.sp) {
                        Header = ThemeManager.GetString("context.pitch.smooth"),
                        Command = ViewModel.PitSplineCommand,
                        CommandParameter = pitHitInfo,
                    });
                    ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                        Header = ThemeManager.GetString("context.pitch.shape"),
                        Items = shapes,
                    });
                    if (pitHitInfo.OnPoint && pitHitInfo.Index == 0) {
                        ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel(pitHitInfo.NoteDoc.Pitch.SnapFirst) {
                            Header = ThemeManager.GetString("context.pitch.pointsnapprev"),
                            Command = ViewModel.PitSnapCommand,
                            CommandParameter = pitHitInfo,
                        });
                    }
                    if (pitHitInfo.OnPoint && pitHitInfo.Index != 0 &&
                        pitHitInfo.Index != pitHitInfo.NoteDoc.Pitch.Data.Length - 1) {
                        ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                            Header = ThemeManager.GetString("context.pitch.pointdel"),
                            Command = ViewModel.PitDelCommand,
                            CommandParameter = pitHitInfo,
                        });
                    }
                    if (!pitHitInfo.OnPoint) {
                        ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                            Header = ThemeManager.GetString("context.pitch.pointadd"),
                            Command = ViewModel.PitAddCommand,
                            CommandParameter = pitHitInfo,
                        });
                    }
                    shouldOpenNotesContextMenu = true;
                    return;
                }
            }
            // Note context menu
            if (ViewModel.EditTool.IsMatch([EditTools.CursorTool, EditTools.PenTool, EditTools.KnifeTool, EditTools.PitchPointTool]) || args.KeyModifiers == cmdKey) {
                var hitInfo = ViewModel.NotesViewModel.HitTest.HitTestNote(point.Position);
                var vibHitInfo = ViewModel.NotesViewModel.HitTest.HitTestVibrato(point.Position);
                if ((hitInfo.hitBody && hitInfo.NoteId != Guid.Empty) || vibHitInfo.hit) {
                    if (hitInfo.NoteId != Guid.Empty && !ViewModel.NotesViewModel.Selection.Contains(hitInfo.NoteId)) {
                        ViewModel.NotesViewModel.DeselectNotes();
                        ViewModel.NotesViewModel.SelectNote(hitInfo.NoteId, false);
                    }
                    if (ViewModel.NotesViewModel.Selection.Count > 0) {
                        ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                            Header = ThemeManager.GetString("context.note.copy"),
                            Command = ViewModel.NoteCopyCommand,
                            CommandParameter = hitInfo,
                            InputGesture = new KeyGesture(Key.C, KeyModifiers.Control),
                        });
                        ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                            Header = ThemeManager.GetString("context.note.delete"),
                            Command = ViewModel.NoteDeleteCommand,
                            CommandParameter = hitInfo,
                            InputGesture = new KeyGesture(Key.Delete),
                        });
                        if (ViewModel.NotesViewModel.Selection.Count > 1) {
                            ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                                Header = ThemeManager.GetString("context.note.merge"),
                                Command = ReactiveCommand.Create(() => ViewModel.NotesViewModel.MergeSelectedNotes()),
                                InputGesture = new KeyGesture(Key.U, KeyModifiers.Control),
                            });
                        }
                        ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                            Header = ThemeManager.GetString("context.note.pasteparameters"),
                            Command = ReactiveCommand.Create(() => ViewModel.NotesViewModel.PasteSelectedParams(RootWindow)),
                            InputGesture = new KeyGesture(Key.V, KeyModifiers.Alt),
                        });
                        ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                            Header = ThemeManager.GetString("pianoroll.menu.notes"),
                            Items = ViewModel.NoteBatchEdits.ToArray(),
                        });
                        ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                            Header = ThemeManager.GetString("pianoroll.menu.lyrics"),
                            Items = ViewModel.LyricBatchEdits.ToArray(),
                        });
                        ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                            Header = ThemeManager.GetString("pianoroll.menu.reset"),
                            Items = ViewModel.ResetBatchEdits.ToArray(),
                        });
                        ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                            Header = ThemeManager.GetString("pianoroll.menu.part.legacypluginexp"),
                            Items = ViewModel.LegacyPlugins.ToArray(),
                        });
                        ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                            Header = ThemeManager.GetString("pianoroll.menu.external"),
                            Items = ViewModel.ExternalBatchEdits.ToArray(),
                        });
                        ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                            Header = ThemeManager.GetString("pianoroll.menu.lyrics.edit"),
                            Command = lyricsDialogCommand,
                        });
                        ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                            Header = ThemeManager.GetString("pianoroll.menu.notedefaults"),
                            Command = noteDefaultsCommand,
                        });
                        ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                            Header = ThemeManager.GetString("context.note.clearcache"),
                            Command = ViewModel.ClearPhraseCacheCommand,
                        });
                        shouldOpenNotesContextMenu = true;
                        return;
                    }
                } else {
                    ViewModel.NotesViewModel.DeselectNotes();
                }
            } else if (ViewModel.EditTool.IsMatch([EditTools.EraserTool, EditTools.PenPlusTool])) {
                ViewModel.NotesViewModel.DeselectNotes();
                editState = new NoteEraseEditState(control, ViewModel, this, MouseButton.Right);
                Cursor = ViewConstants.cursorNo;
            }
        }

        private void UpdateEditState(PointerEventArgs args, Control control, PointerPoint point) {
            if (editState == null) {
                return;
            }
            if (editState.UsesIntermediatePoints) {
                // The last of these is the current point.
                foreach (var p in args.GetIntermediatePoints(control)) {
                    editState.Update(p.Pointer, p.Position);
                }
            } else {
                editState.Update(point.Pointer, point.Position);
            }
        }

        public void NotesCanvasPointerMoved(object sender, PointerEventArgs args) {
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            lastNotesCanvas = control;
            lastNotesCanvasPoint = point.Position;
            args.Handled = true;
            if (ValueTipCanvas != null) {
                valueTipPointerPosition = args.GetCurrentPoint(ValueTipCanvas!).Position;
            }
            // Keyboard split in progress (S held): the cut follows the pointer, like the Knife tool
            if (keyboardSplitState != null) {
                keyboardSplitState.MoveKeyboardSplit(point.Position);
                return;
            }
            // Edit Status update (while dragging)
            if (editState != null) {
                editState.altShiftHeld = args.KeyModifiers == (KeyModifiers.Alt | KeyModifiers.Shift);
                editState.shiftHeld = args.KeyModifiers == KeyModifiers.Shift;
                editState.ctrlHeld = args.KeyModifiers == cmdKey;
                editState.altHeld = args.KeyModifiers == KeyModifiers.Alt;
                UpdateEditState(args, control, point);
                return;
            }
            if (ViewModel?.NotesViewModel?.HitTest == null) {
                return;
            }
            // For note hover glow
            var noteHitInfo = ViewModel.NotesViewModel.HitTest.HitTestNote(point.Position);
            if (noteHitInfo.hitBody && (ViewModel.EditTool.IsMatch([EditTools.CursorTool, EditTools.PenTool, EditTools.PenPlusTool, EditTools.EraserTool, EditTools.KnifeTool]) || args.KeyModifiers == cmdKey)) {
                ViewModel.NotesViewModel.SelectableNoteId = noteHitInfo.NoteId;
            } else {
                ViewModel.NotesViewModel.SelectableNoteId = null;
            }
            // Mouse cursor changes
            if (ViewModel.EditTool.IsMatch([EditTools.DrawPitchTool, EditTools.PitchLineTool, EditTools.PitchSCurveTool, EditTools.PitchSineWaveTool, EditTools.PitchSmoothenTool, EditTools.EraserTool]) && args.KeyModifiers != cmdKey) {
                Cursor = null;
                return;
            }
            var pitchPointTool = ViewModel.EditTool.CurrentTool == EditTools.PitchPointTool && args.KeyModifiers != cmdKey;
            var pitHitInfo = ViewModel.NotesViewModel.HitTest.HitTestPitchPoint(point.Position, pitchPointTool);
            if (pitHitInfo.NoteId != Guid.Empty) {
                Cursor = ViewConstants.cursorHand;
                return;
            } else if (pitchPointTool) {
                Cursor = null;
                return;
            }
            var vbrHitInfo = ViewModel.NotesViewModel.HitTest.HitTestVibrato(point.Position);
            if (vbrHitInfo.hit) {
                if (vbrHitInfo.hitDepth) {
                    Cursor = ViewConstants.cursorSizeNS;
                } else if (vbrHitInfo.hitPeriod) {
                    Cursor = ViewConstants.cursorSizeWE;
                } else {
                    Cursor = ViewConstants.cursorHand;
                }
                return;
            }
            if (noteHitInfo.hitResizeArea) {
                Cursor = ViewConstants.cursorSizeWE;
                return;
            }
            if (!noteHitInfo.hitBody && (ViewModel.EditTool.CurrentTool == EditTools.CursorTool || args.KeyModifiers == cmdKey)) {
                Cursor = ViewConstants.cursorCross;
                return;
            }
            Cursor = null;
        }

        public void NotesCanvasPointerReleased(object sender, PointerReleasedEventArgs args) {
            if (editState == null) {
                return;
            }
            if (editState.MouseButton != args.InitialPressMouseButton) {
                args.Pointer.Capture(null);
                return;
            }
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            editState.shiftHeld = args.KeyModifiers == KeyModifiers.Shift;
            editState.ctrlHeld = args.KeyModifiers == cmdKey;
            editState.altHeld = args.KeyModifiers == KeyModifiers.Alt;
            editState.Update(point.Pointer, point.Position);

            // Two-phase handling for S-curve and Sine wave tools:
            // On first mouse up, transition to adjusting phase instead of ending.
            if (editState is PitchCurveState pcs) {
                if (pcs.Mode == PitchCurveState.CurveMode.Line) {
                    // Line tool: apply immediately on mouse up
                    pcs.Apply();
                    pcs.End(pointer: args.Pointer, point: point.Position);
                } else {
                    // S-curve / Sine: transition to adjusting phase, keep pointer captured
                    if (!pcs.TransitionToAdjusting(point.Position)) {
                        // TransitionToAdjusting returned false (click without drag) — already cancelled
                        editState = null;
                        return;
                    }
                    return;
                }
            } else {
                editState.End(point.Pointer, point.Position);
            }
            editState = null;
            Cursor = null;
            args.Pointer.Capture(null);
        }

        public void NotesCanvasDoubleTapped(object sender, TappedEventArgs args) {
            if (!(sender is Control control)) {
                return;
            }
            var point = args.GetPosition(control);
            if (editState != null) {
                editState.End(args.Pointer, point);
                editState = null;
                Cursor = null;
            }
            var noteHitInfo = ViewModel.NotesViewModel.HitTest.HitTestNote(point);
            if (noteHitInfo.hitBody && noteHitInfo.NoteDoc != null && ViewModel?.NotesViewModel?.PartId is Guid partId && args.KeyModifiers == KeyModifiers.None) {
                LyricBox?.Show(partId, new LyricBoxNote(noteHitInfo.NoteId), noteHitInfo.NoteDoc.Lyric);
            }
        }

        public void NotesCanvasPointerWheelChanged(object sender, PointerWheelEventArgs args) {
            LyricBox?.EndEdit();
            var control = (Control)sender;
            var position = args.GetCurrentPoint(control).Position;
            var size = control.Bounds.Size;
            var delta = args.Delta;
            if (args.KeyModifiers == KeyModifiers.None || args.KeyModifiers == KeyModifiers.Shift) {
                if (args.KeyModifiers == KeyModifiers.Shift) {
                    delta = new Vector(delta.Y, delta.X);
                }
                if (delta.X != 0) {
                    hScroll.By(-HScrollBar.SmallChange * delta.X, SmoothViewport.IsWheelStep(delta.X));
                }
                if (delta.Y != 0) {
                    vScroll.By(-VScrollBar.SmallChange * delta.Y, SmoothViewport.IsWheelStep(delta.Y));
                }
            } else if (args.KeyModifiers == KeyModifiers.Alt) {
                position = position.WithX(position.X / size.Width).WithY(position.Y / size.Height);
                yZoom.By(position, 0.1 * args.Delta.Y, SmoothViewport.IsWheelStep(args.Delta.Y));
            } else if (args.KeyModifiers == cmdKey) {
                TimelinePointerWheelChanged(TimelineCanvas, args);
            }
            if (editState != null) {
                var point = args.GetCurrentPoint(editState.control);
                editState.Update(point.Pointer, point.Position);
            }
        }

        public void NotesContextMenuOpening(object sender, CancelEventArgs args) {
            if (shouldOpenNotesContextMenu) {
                shouldOpenNotesContextMenu = false;
            } else {
                args.Cancel = true;
            }
        }

        public void ExpCanvasPointerPressed(object sender, PointerPressedEventArgs args) {
            LyricBox?.EndEdit();
            var notesVm = ViewModel.NotesViewModel;
            if (notesVm.PartId == null) {
                return;
            }
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            if (editState != null) {
                return;
            }
            var doc = DocManager.Inst.ProjectDoc;
            if (notesVm.PartId is not Guid partId || !doc.TryGetVoicePart(partId, out var partDoc) ||
                !doc.TryGetTrackExpression(partDoc.TrackNo, notesVm.PrimaryKey, out var descriptor)) {
                return;
            }
            if (point.Properties.IsLeftButtonPressed) {
                if (descriptor.Type == UExpressionType.Curve) {
                    switch (ViewModel.CurveViewModel.CurveTool) {
                        case CurveTools.CurveSelectTool:
                            editState = new CurveSelectionState(control, ViewModel, this, descriptor);
                            break;
                        case CurveTools.CurvePenTool:
                            ViewModel.CurveViewModel.ClearSelect();
                            editState = new ExpSetValueState(control, ViewModel, this, descriptor);
                            break;
                        case CurveTools.CurveLineTool:
                            ViewModel.CurveViewModel.ClearSelect();
                            editState = new ExpSetValueState(control, ViewModel, this, descriptor);
                            break;
                        case CurveTools.CurveEraserTool:
                            ViewModel.CurveViewModel.ClearSelect();
                            editState = new ExpResetValueState(control, ViewModel, this, descriptor, MouseButton.Left);
                            break;
                        case CurveTools.CurveVerticalStretchTool:
                            editState = new CurveVerticalStretchState(control, ViewModel, this, descriptor);
                            break;
                        case CurveTools.CurveHorizontalStretchTool:
                            editState = new CurveHorizontalStretchState(control, ViewModel, this, descriptor);
                            break;
                        case CurveTools.CurveVerticalShiftTool:
                            editState = new CurveVerticalShiftState(control, ViewModel, this, descriptor);
                            break;
                        case CurveTools.CurveHorizontalShiftTool:
                            editState = new CurveHorizontalShiftState(control, ViewModel, this, descriptor);
                            break;
                        default:
                            ViewModel.CurveViewModel.ClearSelect();
                            break;
                    }
                } else if (descriptor.Type == UExpressionType.Numerical) {
                    switch (ViewModel.CurveViewModel.CurveTool) {
                        case CurveTools.CurveSelectTool:
                            ViewModel.NotesViewModel.DeselectNotes();
                            editState = new NoteSelectionEditState(control, ViewModel, this, SelectionBox);
                            break;
                        case CurveTools.CurvePenTool:
                            ViewModel.CurveViewModel.ClearSelect();
                            editState = new ExpSetValueState(control, ViewModel, this, descriptor);
                            break;
                        case CurveTools.CurveEraserTool:
                            ViewModel.CurveViewModel.ClearSelect();
                            editState = new ExpResetValueState(control, ViewModel, this, descriptor, MouseButton.Left);
                            break;
                        case CurveTools.CurveVerticalStretchTool:
                            ViewModel.CurveViewModel.ClearSelect();
                            editState = new PhonemeExpVerticalStretchState(control, ViewModel, this, descriptor);
                            break;
                        case CurveTools.CurveVerticalShiftTool:
                            ViewModel.CurveViewModel.ClearSelect();
                            editState = new PhonemeExpVerticalShiftState(control, ViewModel, this, descriptor);
                            break;
                        case CurveTools.CurveLineTool:
                        case CurveTools.CurveHorizontalStretchTool:
                        case CurveTools.CurveHorizontalShiftTool:
                            break;
                        default:
                            editState = new ExpSetValueState(control, ViewModel, this, descriptor);
                            break;
                    }
                } else {
                    editState = new ExpSetValueState(control, ViewModel, this, descriptor);
                }
                Cursor = null;
            } else if (point.Properties.IsRightButtonPressed) {
                if (descriptor.Type == UExpressionType.Curve && ViewModel.CurveViewModel.CurveTool == CurveTools.CurveSelectTool) {
                    ViewModel.CurveViewModel.ClearSelect();
                } else if (ViewModel.CurveViewModel.CurveTool == CurveTools.CurveSelectTool && descriptor.Type == UExpressionType.Numerical) {
                    ViewModel.NotesViewModel.DeselectNotes();
                } else {
                    ViewModel.CurveViewModel.ClearSelect();
                    editState = new ExpResetValueState(control, ViewModel, this, descriptor);
                }
                Cursor = ViewConstants.cursorNo;
            }
            if (editState != null) {
                editState.ctrlShiftHeld = args.KeyModifiers == (cmdKey | KeyModifiers.Shift);
                editState.shiftHeld = args.KeyModifiers == KeyModifiers.Shift || (ViewModel.CurveViewModel.CurveTool == CurveTools.CurveSelectTool && editState is NoteSelectionEditState);
                editState.Begin(point.Pointer, point.Position);
                editState.Update(point.Pointer, point.Position);
            }
        }

        public void ExpCanvasPointerMoved(object sender, PointerEventArgs args) {
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            args.Handled = true;
            if (ValueTipCanvas != null) {
                valueTipPointerPosition = args.GetCurrentPoint(ValueTipCanvas!).Position;
            }
            if (editState != null) {
                // Allow straight lines to be drawn by holding down the Shift key, like in illustration software    
                editState.ctrlShiftHeld = args.KeyModifiers != KeyModifiers.Shift && ViewModel.CurveViewModel.CurveTool == CurveTools.CurveLineTool;
                editState.shiftHeld = (args.KeyModifiers == KeyModifiers.Shift && (ViewModel.CurveViewModel.CurveTool == CurveTools.CurveLineTool || ViewModel.CurveViewModel.CurveTool == CurveTools.CurvePenTool)) || 
                    (ViewModel.CurveViewModel.CurveTool == CurveTools.CurveSelectTool && editState is NoteSelectionEditState);
                UpdateEditState(args, control, point);
            } else {
                Cursor = null;
            }
        }

        public void ExpCanvasPointerReleased(object sender, PointerReleasedEventArgs args) {
            if (editState == null) {
                return;
            }
            if (editState.MouseButton != args.InitialPressMouseButton) {
                ViewModel?.NotesViewModel.ClearActiveCurvePreview();
                (sender as Control)?.InvalidateVisual();
                args.Pointer.Capture(null);
                editState = null;
                Cursor = null;
                return;
            }
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            editState.ctrlShiftHeld = args.KeyModifiers == (cmdKey | KeyModifiers.Shift);
            editState.shiftHeld = args.KeyModifiers == KeyModifiers.Shift || (ViewModel.CurveViewModel.CurveTool == CurveTools.CurveSelectTool && editState is NoteSelectionEditState);
            editState.Update(point.Pointer, point.Position);
            editState.End(point.Pointer, point.Position);
            editState = null;
            Cursor = null;
            args.Pointer.Capture(null);
        }

        public void PhonemeCanvasDoubleTapped(object sender, TappedEventArgs args) {
            if (ViewModel?.NotesViewModel?.PartId == null) {
                return;
            }
            if (sender is not Control control) {
                return;
            }
            var point = args.GetPosition(control);
            if (editState != null) {
                editState.End(args.Pointer, point);
                editState = null;
                Cursor = null;
            }
            var hitInfoAlias = ViewModel.NotesViewModel.HitTest.HitTestAlias(point);
            if (hitInfoAlias.hit && hitInfoAlias.PhonemeDoc != null && ViewModel?.NotesViewModel?.PartId is Guid partId) {
                var p = hitInfoAlias.PhonemeDoc;
                LyricBox?.Show(partId, new LyricBoxPhoneme(p.NoteId, p.PhonemeIndex), p.Phoneme);
                return;
            }
        }

        /// <summary>
        /// Opens another part of the open part's track, keeping the view where it is, so a click on
        /// that part's notes or phonemes in the piano roll goes on to edit them.
        /// </summary>
        void OpenOtherPart(Guid partId) {
            var notesVm = ViewModel.NotesViewModel;
            var doc = DocManager.Inst.ProjectDoc;
            if (notesVm.PartId is not Guid currentId || !doc.TryGetVoicePart(currentId, out var currentPart) ||
                !doc.TryGetVoicePart(partId, out var targetPart)) {
                return;
            }
            double viewStart = currentPart.Position + notesVm.TickOffset;
            DocManager.Inst.ExecuteCmd(new LoadPartNotification(partId, (int)viewStart));
            notesVm.TickOffset = notesVm.ClampTickOffset(viewStart - targetPart.Position);
            AttachExpressions();
        }

        public async void PhonemeCanvasPointerPressed(object sender, PointerPressedEventArgs args) {
            LyricBox?.EndEdit();
            if (ViewModel?.NotesViewModel?.PartId == null) {
                return;
            }
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            if (editState != null) {
                return;
            }
            if ((point.Properties.IsLeftButtonPressed || point.Properties.IsRightButtonPressed) && args.KeyModifiers == KeyModifiers.None
                && ViewModel.NotesViewModel.HitTest.HitTestOtherPartPhoneme(point.Position) is Guid otherPartId) {
                // The click goes on as on the open part's phonemes, now in the other part.
                OpenOtherPart(otherPartId);
            }
            if (point.Properties.IsLeftButtonPressed) {
                var doc = DocManager.Inst.ProjectDoc;
                var partId = ViewModel.NotesViewModel.PartId;
                if (partId == null || !doc.TryGetVoicePart(partId.Value, out var partDoc)) {
                    return;
                }
                if (args.KeyModifiers == cmdKey) {
                    var hitAliasInfo = ViewModel.NotesViewModel.HitTest.HitTestAlias(args.GetPosition(control));
                    if (hitAliasInfo.hit && hitAliasInfo.PhonemeDoc != null) {
                        var singerId = partDoc.TrackNo >= 0 && partDoc.TrackNo < doc.Tracks.Length
                            ? doc.Tracks[partDoc.TrackNo].SingerId
                            : null;
                        var singer = !string.IsNullOrEmpty(singerId) ? SingerManager.Inst.GetSinger(singerId) : null;
                        UOto? hitOto = null;
                        string hitAlias = !string.IsNullOrEmpty(hitAliasInfo.PhonemeDoc.PhonemeMapped)
                            ? hitAliasInfo.PhonemeDoc.PhonemeMapped
                            : hitAliasInfo.PhonemeDoc.Phoneme;
                        if (singer != null && singer.TryGetOto(hitAlias, out var foundOto)) {
                            hitOto = foundOto;
                        }
                        if (Preferences.Default.OtoEditor == 1 && !string.IsNullOrEmpty(Preferences.Default.VLabelerPath) && singer != null) {
                            Integrations.VLabelerClient.Inst.GotoOto(singer, hitOto);
                        } else if (Preferences.Default.OtoEditor == 2 && Integrations.SetParamClient.IsAvailable
                            && singer != null && hitOto != null) {
                            try {
                                await Integrations.SetParamClient.OpenAsync(
                                    DocManager.Inst.ExportMutableProject(), singer, hitOto);
                            } catch (Exception e) {
                                _ = MessageBox.ShowError(RootWindow, e);
                            }
                        } else {
                            if (MainWindow != null) {
                                await MainWindow.OpenSingersWindowAsync();
                            }
                            RootWindow.Activate();
                            DocManager.Inst.ExecuteCmd(new GotoOtoNotification(singer, hitOto));
                        }
                        return;
                    }
                } 
                // NEW: Alt + Click to show full, copyable error dialog
                else if (args.KeyModifiers == KeyModifiers.Alt) {
                    var clickAliasInfo = ViewModel.NotesViewModel.HitTest.HitTestAlias(args.GetPosition(control));
                    if (clickAliasInfo.hit && clickAliasInfo.PhonemeDoc != null &&
                        clickAliasInfo.PhonemeDoc.Error && clickAliasInfo.PhonemeDoc.ErrorException != null) {
                        _ = MessageBox.ShowError(RootWindow, clickAliasInfo.PhonemeDoc.ErrorException);
                        return;
                    }
                }
                var hitInfo = ViewModel.NotesViewModel.HitTest.HitTestPhoneme(point.Position);
                if (hitInfo.hit && hitInfo.PhonemeDoc != null) {
                    var workGraph = Core.Execution.AppSession.Current.WorkGraph;
                    var layout = workGraph.GetOrBuildNoteLayout(doc, partDoc.Id);
                    var phoneme = hitInfo.PhonemeDoc;
                    Guid ResolveLeadingId(Guid noteId) => layout?.ResolveLeadingNote(partDoc, noteId)?.Id ?? noteId;
                    var leadingNoteId = ResolveLeadingId(phoneme.NoteId);
                    var index = phoneme.PhonemeIndex;
                    if (hitInfo.hitPosition) {
                        editState = new PhonemeMoveState(
                            control, ViewModel, this, partDoc.Id, leadingNoteId, phoneme.NoteId, index);
                    } else if (hitInfo.hitPreutter) {
                        editState = new PhonemeChangePreutterState(
                            control, ViewModel, this, partDoc.Id, leadingNoteId, phoneme.NoteId, index);
                    } else if (hitInfo.hitOverlap) {
                        if (!workGraph.TryGetLivePhonemes(partDoc.Id, out var live) || live == null ||
                            !live.TryGetPhoneme(phoneme.NoteId, phoneme.PhonemeIndex, out _, out _, out var nextPhoneme) ||
                            nextPhoneme == null || !nextPhoneme.Adjacent) {
                            return;
                        }
                        var nextLeadingId = ResolveLeadingId(nextPhoneme.NoteId);
                        editState = new PhonemeChangeOverlapState(
                            control, ViewModel, this, partDoc.Id, nextLeadingId, nextPhoneme.NoteId, nextPhoneme.PhonemeIndex);
                    } else if (hitInfo.hitAttackTime) {
                        editState = new PhonemeChangeAttackTimeState(
                            control, ViewModel, this, partDoc.Id, leadingNoteId, phoneme.NoteId, index);
                    } else if (hitInfo.hitReleaseTime) {
                        editState = new PhonemeChangeReleaseTimeState(
                            control, ViewModel, this, partDoc.Id, leadingNoteId, phoneme.NoteId, index);
                    }
                }
            } else if (point.Properties.IsRightButtonPressed) {
                editState = new PhonemeResetState(control, ViewModel, this);
                Cursor = ViewConstants.cursorNo;
            }
            if (editState != null) {
                editState.Begin(point.Pointer, point.Position);
                editState.Update(point.Pointer, point.Position);
            }
        }

        public void PhonemeCanvasPointerMoved(object sender, PointerEventArgs args) {
            args.Handled = true;
            if (ViewModel?.NotesViewModel?.PartId == null) {
                return;
            }
            if (ValueTipCanvas != null) {
                valueTipPointerPosition = args.GetCurrentPoint(ValueTipCanvas!).Position;
            }
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            if (editState != null) {
                editState.Update(point.Pointer, point.Position);
                return;
            }
            
            var aliasHitInfo = ViewModel.NotesViewModel.HitTest.HitTestAlias(point.Position);
            if (aliasHitInfo.hit && aliasHitInfo.PhonemeDoc != null) {
                ViewModel.MouseoverPhoneme(aliasHitInfo.PhonemeDoc);
                Cursor = null;

                if (aliasHitInfo.PhonemeDoc.Error && aliasHitInfo.PhonemeDoc.ErrorException != null) {
                    // Grab just the main message, ignoring the massive stack trace
                    string briefMessage = aliasHitInfo.PhonemeDoc.ErrorException.Message.Split('\n')[0];
                    ((IValueTip)this).UpdateValueTip($"{briefMessage}\n({ThemeManager.GetString("phoneme.show.error")})");
                    ((IValueTip)this).ShowValueTip();
                } else {
                    ((IValueTip)this).HideValueTip();
                }
                return;
            }
            
            var hitInfo = ViewModel.NotesViewModel.HitTest.HitTestPhoneme(point.Position);
            if (hitInfo.hitPosition || hitInfo.hitPreutter || hitInfo.hitOverlap || hitInfo.hitAttackTime || hitInfo.hitReleaseTime) {
                Cursor = ViewConstants.cursorSizeWE;
                ViewModel.MouseoverPhoneme(null);
                ((IValueTip)this).HideValueTip(); // Ensure tooltip hides when moving off alias
                return;
            }
            
            ViewModel.MouseoverPhoneme(null);
            ((IValueTip)this).HideValueTip(); // Ensure tooltip hides when hovering empty space
            Cursor = null;
        }

        public void PhonemeCanvasPointerReleased(object sender, PointerReleasedEventArgs args) {
            if (editState == null) {
                return;
            }
            if (editState.MouseButton != args.InitialPressMouseButton) {
                ViewModel?.NotesViewModel.ClearActiveCurvePreview();
                (sender as Control)?.InvalidateVisual();
                args.Pointer.Capture(null);
                editState = null;
                Cursor = null;
                return;
            }
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            editState.Update(point.Pointer, point.Position);
            editState.End(point.Pointer, point.Position);
            editState = null;
            Cursor = null;
            args.Pointer.Capture(null);
        }

        public void BackgroundPointerMoved(object sender, PointerEventArgs args) {
            Cursor = null;
            args.Handled = true;
        }

        public void OnSnapDivMenuButton(object sender, RoutedEventArgs args) {
            SnapDivMenu.PlacementTarget = sender as Button;
            SnapDivMenu.Open();
        }

        void OnSnapDivKeyDown(object sender, KeyEventArgs e) {
            if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None) {
                if (sender is ContextMenu menu && menu.SelectedItem is MenuItemViewModel item) {
                    item.Command?.Execute(item.CommandParameter);
                }
            }
        }

        public void OnKeyMenuButton(object sender, RoutedEventArgs args) {
            KeyMenu.PlacementTarget = sender as Button;
            KeyMenu.Open();
        }

        bool MoveToNextPart(bool next) {
            var notesVm = ViewModel.NotesViewModel;
            var playVm = ViewModel.PlaybackViewModel;
            var doc = DocManager.Inst.ProjectDoc;
            if (notesVm?.PartId is not Guid currentPartId || !doc.TryGetVoicePart(currentPartId, out var currentPart) || playVm == null) {
                return false;
            }
            // tick is the center of NotesCanvas
            var tick = (int)(notesVm.TickOffset + notesVm.Bounds.Width / notesVm.TickWidth / 2 + currentPart.Position);
            var parts = doc.Parts
                .OfType<Core.Doc.VoicePartDoc>()
                .Where(part => part.Position <= tick && tick <= part.End)
                .OrderBy(part => part.TrackNo)
                .ThenBy(part => part.Position)
                .ToArray();
            if (parts.Length == 0) {
                return false;
            }
            var index = Array.FindIndex(parts, p => p.Id == currentPartId);
            index = next ? index + 1 : index - 1;
            if (parts.Length <= index) {
                index = 0;
            } else if (index < 0) {
                index = parts.Length - 1;
            }
            DocManager.Inst.ExecuteCmd(new LoadPartNotification(parts[index].Id, tick));
            AttachExpressions();
            return true;
        }

        void OnKeyKeyDown(object sender, KeyEventArgs e) {
            if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None) {
                if (sender is ContextMenu menu && menu.SelectedItem is MenuItemViewModel item) {
                    item.Command?.Execute(item.CommandParameter);
                }
            }
        }

        #region value tip

        void IValueTip.ShowValueTip() {
            if (ValueTip != null) {
                ValueTip.IsVisible = true;
            }
        }

        void IValueTip.HideValueTip() {
            if (ValueTip != null) {
                ValueTip.IsVisible = false;
            }
            if (ValueTipText != null) {
                ValueTipText.Text = string.Empty;
            }
        }

        void IValueTip.UpdateValueTip(string text) {
            if (ValueTip == null || ValueTipText == null || ValueTipCanvas == null) {
                return;
            }
            ValueTipText.Text = text;
            Canvas.SetLeft(ValueTip, valueTipPointerPosition.X);
            double tipY = valueTipPointerPosition.Y + 21;
            if (tipY + 21 > ValueTipCanvas!.Bounds.Height) {
                tipY = tipY - 42;
            }
            Canvas.SetTop(ValueTip, tipY);
        }

        #endregion

        void OnKeyDown(object? sender, KeyEventArgs args) {
            var notesVm = ViewModel.NotesViewModel;
            if (notesVm.PartId == null) {
                args.Handled = false;
                return;
            }

            if (RootWindow.FocusManager != null) {
                if (RootWindow.FocusManager.GetFocusedElement() is TextBox focusedTextBox) {
                    if (focusedTextBox.IsEnabled && focusedTextBox.IsEffectivelyVisible && focusedTextBox.IsFocused) {
                        args.Handled = false;
                        return;
                    }
                } else if (RootWindow.FocusManager.GetFocusedElement() is ComboBox or ComboBoxItem) {
                    args.Handled = false;
                    return;
                }
            }
            if (LyricBox.IsVisible) {
                args.Handled = false;
                return;
            }

            if (args.Key == Key.R && args.KeyModifiers == KeyModifiers.Control) {
                if (notesVm.PartId != null && !notesVm.Selection.IsEmpty) {
                    noteBatchEditCommand?.Execute(new LoadRenderedPitch()).Subscribe();
                }

                args.Handled = true;
                return;
            }

            // returns true if handled
            args.Handled = OnKeyExtendedHandler(args);
        }

        void OnKeyUp(object? sender, KeyEventArgs args) {
            if (args.Key == Key.S) {
                ReleaseSplitKey();
            }
        }

        bool OnKeyExtendedHandler(KeyEventArgs args) {
            var notesVm = ViewModel.NotesViewModel;
            var playVm = ViewModel.PlaybackViewModel;
            var curveVm = ViewModel.CurveViewModel;
            var openPart = notesVm?.CurrentPartDoc;
            if (notesVm == null || openPart == null || playVm == null || curveVm == null) {
                return false;
            }
            var doc = DocManager.Inst.ProjectDoc;
            int snapUnit = doc.Resolution * 4 / notesVm.SnapDiv;
            int deltaTicks = notesVm.IsSnapOn ? snapUnit : 15;

            bool isNone = args.KeyModifiers == KeyModifiers.None;
            bool isAlt = args.KeyModifiers == KeyModifiers.Alt;
            bool isCtrl = args.KeyModifiers == cmdKey;
            bool isShift = args.KeyModifiers == KeyModifiers.Shift;
            bool isBoth = args.KeyModifiers == (cmdKey | KeyModifiers.Shift);

            if (PluginMenu.IsSubMenuOpen && isNone) {
                if (ViewModel.LegacyPluginShortcuts.ContainsKey(args.Key)) {
                    var plugin = ViewModel.LegacyPluginShortcuts[args.Key];
                    if (plugin != null && plugin.Command != null) {
                        plugin.Command.Execute(plugin.CommandParameter);
                    }
                }
                return true;
            }

            #region tool select keys
            if (isNone) {
                switch (args.Key) {
                    case Key.D1: ViewModel.ToolIndex = 0; return true;
                    case Key.D2: ViewModel.ToolIndex = 1; return true;
                    case Key.D3: ViewModel.ToolIndex = 2; return true;
                    case Key.D4: ViewModel.ToolIndex = 3; return true;
                    case Key.D5: ViewModel.ToolIndex = 4; return true;
                }
            }
            if (isShift) {
                switch (args.Key) {
                    case Key.D1: ViewModel.ToolIndex = 5; return true;
                    case Key.D2: ViewModel.ToolIndex = 6; return true;
                    case Key.D3: ViewModel.ToolIndex = 7; return true;
                    case Key.D4: ViewModel.ToolIndex = 8; return true;
                    case Key.D5: ViewModel.ToolIndex = 9; return true;
                }
            }
            if (isAlt) {
                switch (args.Key) {
                    case Key.D1: expSelector1?.SelectExp(); return true;
                    case Key.D2: expSelector2?.SelectExp(); return true;
                    case Key.D3: expSelector3?.SelectExp(); return true;
                    case Key.D4: expSelector4?.SelectExp(); return true;
                    case Key.D5: expSelector5?.SelectExp(); return true;
                    case Key.D6: expSelector6?.SelectExp(); return true;
                    case Key.D7: expSelector7?.SelectExp(); return true;
                    case Key.D8: expSelector8?.SelectExp(); return true;
                    case Key.D9: expSelector9?.SelectExp(); return true;
                    case Key.D0: expSelector10?.SelectExp(); return true;
                }
            }
            #endregion
            switch (args.Key) {
                #region document keys
                case Key.Space:
                    if (isNone) {
                        playVm.PlayOrPause();
                        return true;
                    }
                    if (isAlt) {
                        if (notesVm.PartId is Guid altPlayPartId &&
                            DocManager.Inst.ProjectDoc.TryGetVoicePart(altPlayPartId, out var altPlayPart) &&
                            notesVm.Selection.FirstDocOrDefault() is { } firstDoc &&
                            notesVm.Selection.LastDocOrDefault() is { } lastDoc) {
                            playVm.PlayOrPause(
                                tick: altPlayPart.Position + firstDoc.Position,
                                endTick: altPlayPart.Position + lastDoc.End
                            );
                        }
                        return true;
                    }
                    break;
                case Key.Escape:
                    if (isNone) {
                        // collapse/empty selection
                        var numSelected = notesVm.Selection.Count;
                        int totalNotes = notesVm.PartId is Guid escPartId && DocManager.Inst.ProjectDoc.TryGetVoicePart(escPartId, out var escPart)
                            ? escPart.Notes.Length
                            : 0;
                        // if single or all notes then clear
                        if (numSelected == 1 || numSelected == totalNotes) {
                            notesVm.DeselectNotes();
                        } else if (numSelected > 1 && notesVm.Selection.HeadDoc is { } headDoc) {
                            // collapse selection
                            notesVm.SelectNote(headDoc.Id);
                        }
                        return true;
                    }
                    break;
                case Key.F4:
                    if (isAlt) {
                        if (RootWindow is PianoRollDetachedWindow) {
                            RootWindow.Hide();
                        }
                        return true;
                    }
                    break;
                case Key.F11:
                    OnMenuFullScreen(this, new RoutedEventArgs());
                    return true;
                case Key.Enter:
                    if (isNone) {
                        if (notesVm.Selection.Count == 1 && notesVm.PartId is Guid enterPartId && notesVm.Selection.FirstDocOrDefault() is { } noteDoc) {
                            LyricBox?.Show(enterPartId, new LyricBoxNote(noteDoc.Id), noteDoc.Lyric);
                        } else if (notesVm.Selection.Count > 1) {
                            EditLyrics();
                        }
                        return true;
                    }
                    break;
                #endregion
                #region toggle show keyws
                case Key.R:
                    if (isNone) {
                        notesVm.ShowFinalPitch = !notesVm.ShowFinalPitch;
                        return true;
                    }
                    break;
                case Key.T:
                    if (isNone) {
                        notesVm.ShowTips = !notesVm.ShowTips;
                        return true;
                    }
                    break;
                case Key.U:
                    if (isNone) {
                        notesVm.ShowVibrato = !notesVm.ShowVibrato;
                        return true;
                    }
                    if (isCtrl) {
                        notesVm.MergeSelectedNotes();
                        return true;
                    }
                    break;
                case Key.I:
                    if (isNone) {
                        notesVm.ShowPitch = !notesVm.ShowPitch;
                        return true;
                    }
                    break;
                case Key.O:
                    if (isNone) {
                        notesVm.ShowPhoneme = !notesVm.ShowPhoneme;
                        return true;
                    }
                    break;
                case Key.L:
                    if (isNone) {
                        notesVm.ShowExpressions = !notesVm.ShowExpressions;
                        return true;
                    }
                    break;
                case Key.P:
                    if (isNone) {
                        notesVm.IsSnapOn = !notesVm.IsSnapOn;
                        return true;
                    }
                    if (isAlt) {
                        SnapDivMenu.Open();
                        return true;
                    }
                    break;
                case Key.OemPipe:
                    if (isNone) {
                        notesVm.ShowNoteParams = !notesVm.ShowNoteParams;
                        return true;
                    }
                    break;
                #endregion
                #region navigate keys
                // NAVIGATE/EDIT/SELECT HANDLERS
                case Key.Up:
                    if (isNone) {
                        notesVm.TransposeSelection(1);
                        return true;
                    }
                    if (isCtrl) {
                        notesVm.TransposeSelection(12);
                        return true;
                    }
                    break;
                case Key.Down:
                    if (isNone) {
                        notesVm.TransposeSelection(-1);
                        return true;
                    }
                    if (isCtrl) {
                        notesVm.TransposeSelection(-12);
                        return true;
                    }
                    break;
                case Key.Left:
                    if (isNone) {
                        notesVm.MoveCursor(-1);
                        return true;
                    }
                    if (isAlt) {
                        notesVm.ResizeSelectedNotes(-1 * deltaTicks);
                        return true;
                    }
                    if (isCtrl) {
                        notesVm.MoveSelectedNotes(-1 * deltaTicks);
                        return true;
                    }
                    if (isShift) {
                        notesVm.ExtendSelection(-1);
                        return true;
                    }
                    break;
                case Key.Right:
                    if (isNone) {
                        notesVm.MoveCursor(1);
                        return true;
                    }
                    if (isAlt) {
                        notesVm.ResizeSelectedNotes(deltaTicks);
                        return true;
                    }
                    if (isCtrl) {
                        notesVm.MoveSelectedNotes(deltaTicks);
                        return true;
                    }
                    if (isShift) {
                        notesVm.ExtendSelection(1);
                        return true;
                    }
                    break;
                case Key.OemPlus:
                    if (isNone) {
                        notesVm.ResizeSelectedNotes(deltaTicks);
                        return true;
                    }
                    break;
                case Key.OemMinus:
                    if (isNone) {
                        notesVm.ResizeSelectedNotes(-1 * deltaTicks);
                        return true;
                    }
                    break;
                #endregion
                #region clipboard and edit keys
                case Key.Z:
                    if (isBoth) {
                        ViewModel.Redo();
                        return true;
                    }
                    if (isCtrl) {
                        ViewModel.Undo();
                        return true;
                    }
                    break;
                case Key.Y:
                    // toggle play tone
                    if (isNone) {
                        notesVm.PlayTone = !notesVm.PlayTone;
                        return true;
                    }
                    if (isCtrl) {
                        ViewModel.Redo();
                        return true;
                    }
                    break;
                case Key.C:
                    if (isCtrl) {
                        ViewModel.Copy();
                        return true;
                    }
                    break;
                case Key.X:
                    if (isCtrl) {
                        ViewModel.Cut();
                        return true;
                    }
                    break;
                case Key.V:
                    if (isBoth) {
                        notesVm.PastePlainNotes();
                        return true;
                    }
                    if (isCtrl) {
                        ViewModel.Paste();
                        return true;
                    }
                    if (isAlt) {
                        notesVm.PasteSelectedParams(RootWindow);
                        return true;
                    }
                    break;
                case Key.N:
                    if (isNone && PluginMenu.Parent is MenuItem batch) {
                        batch.Open();
                        PluginMenu.Open();
                        return true;
                    }
                    break;
                // INSERT + DELETE
                case Key.Insert:
                    if (isNone) {
                        notesVm.InsertNote();
                        return true;
                    }
                    break;
                case Key.Delete:
                case Key.Back:
                    if (isNone) {
                        notesVm.DeleteSelectedNotes();
                        return true;
                    }
                    break;
                #endregion
                #region play position and select keys
                // PLAY POSITION + SELECTION
                case Key.Home:
                    if (isNone) {
                        playVm.MovePlayPos(openPart.Position);
                        return true;
                    }
                    if (isShift) {
                        if (openPart.Notes.Length > 0) {
                            notesVm.ExtendSelection(openPart.Notes[0].Id);
                        }
                        return true;
                    }
                    break;
                case Key.End:
                    if (isNone) {
                        playVm.MovePlayPos(openPart.End);
                        HScrollBar.Value = HScrollBar.Maximum;
                        return true;
                    }
                    if (isShift) {
                        if (openPart.Notes.Length > 0) {
                            notesVm.ExtendSelection(openPart.Notes[^1].Id);
                        }
                        return true;
                    }
                    break;
                case Key.OemOpenBrackets:
                    // move playhead left
                    if (isNone) {
                        playVm.MovePlayPos(playVm.PlayPosTick - snapUnit);
                        return true;
                    }
                    // to selection start
                    if (isCtrl) {
                        if (notesVm.PartId is Guid startSelPartId &&
                            DocManager.Inst.ProjectDoc.TryGetVoicePart(startSelPartId, out var startSelPart) &&
                            notesVm.Selection.FirstDocOrDefault() is { } firstSel) {
                            playVm.MovePlayPos(startSelPart.Position + firstSel.Position);
                        }
                        return true;
                    }
                    // to view start
                    if (isShift) {
                        playVm.MovePlayPos(openPart.Position + (int)notesVm.TickOffset);
                        return true;
                    }
                    break;
                case Key.OemCloseBrackets:
                    // move playhead right
                    if (isNone) {
                        playVm.MovePlayPos(playVm.PlayPosTick + snapUnit);
                        return true;
                    }
                    // to selection end
                    if (isCtrl) {
                        if (notesVm.PartId is Guid endSelPartId &&
                            DocManager.Inst.ProjectDoc.TryGetVoicePart(endSelPartId, out var endSelPart) &&
                            notesVm.Selection.LastDocOrDefault() is { } lastSel) {
                            playVm.MovePlayPos(endSelPart.Position + lastSel.End);
                        }
                        return true;
                    }
                    // to view end
                    if (isShift) {
                        playVm.MovePlayPos(openPart.Position + (int)(notesVm.TickOffset + notesVm.Bounds.Width / notesVm.TickWidth));
                        return true;
                    }
                    break;

                #endregion
                #region scroll and select keys
                // SCROLL / SELECT
                case Key.A:
                    // scroll left
                    if (isNone) {
                        notesVm.TickOffset = notesVm.ClampTickOffset(notesVm.TickOffset - snapUnit);
                        return true;
                    }
                    // select all
                    if (isCtrl) {
                        notesVm.SelectAllNotes();
                        return true;
                    }
                    break;
                case Key.D:
                    // scroll right
                    if (isNone) {
                        notesVm.TickOffset = notesVm.ClampTickOffset(notesVm.TickOffset + snapUnit);
                        return true;
                    }
                    // select none
                    if (isCtrl) {
                        notesVm.DeselectNotes();
                        return true;
                    }
                    break;
                case Key.W:
                    // toggle show waveform
                    if (isNone) {
                        notesVm.ShowWaveform = !notesVm.ShowWaveform;
                        return true;
                    }
                    // scroll up
                    // NOTE set to alt to avoid conflict with showwaveform toggle
                    if (isAlt) {
                        notesVm.TrackOffset = Math.Max(notesVm.TrackOffset - 2, 0);
                        return true;
                    }
                    break;
                case Key.S:
                    // scroll down
                    if (isAlt) {
                        notesVm.TrackOffset = Math.Min(notesVm.TrackOffset + 2, notesVm.VScrollBarMax);
                        return true;
                    }
                    if (isCtrl) {
                        _ = MainWindow?.Save();
                        return true;
                    }
                    // solo
                    if (isShift) {
                        var trackDoc = doc.GetTrackByNo(openPart.TrackNo);
                        if (trackDoc != null) {
                            MessageBus.Current.SendMessage(new TracksSoloEvent(openPart.TrackNo, !trackDoc.Solo, false));
                        }
                        return true;
                    }
                    if (isNone) {
                        return SplitNoteUnderPointer();
                    }
                    break;
                case Key.M:
                    // mute
                    if (isShift) {
                        MessageBus.Current.SendMessage(new TracksMuteEvent(openPart.TrackNo, false));
                        return true;
                    }
                    break;
                case Key.F:
                    // scroll selection into focus
                    if (isNone) {
                        if (notesVm.PartId is Guid focusPartId && notesVm.Selection.FirstDocOrDefault() is { } focusNoteDoc) {
                            DocManager.Inst.ExecuteCmd(new FocusNoteNotification(focusPartId, focusNoteDoc.Id));
                        }
                        return true;
                    }
                    if (isCtrl) {
                        SearchNote();
                        return true;
                    }
                    if (isAlt) {
                        if (notesVm.PartId is Guid altSelPartId &&
                            DocManager.Inst.ProjectDoc.TryGetVoicePart(altSelPartId, out var altSelPart) &&
                            notesVm.Selection.FirstDocOrDefault() is { } altFirst) {
                            playVm.MovePlayPos(altSelPart.Position + altFirst.Position);
                        }
                        return true;
                    }
                    break;
                case Key.E:
                    // zoom in
                    if (isNone) {
                        double x = 0;
                        double y = 0;
                        if (notesVm.Selection.HeadDoc is { } zoomInHead) {
                            x = (zoomInHead.Position - notesVm.TickOffset) / notesVm.ViewportTicks;
                            y = (ViewConstants.MaxTone - 1 - zoomInHead.Tone - notesVm.TrackOffset) / notesVm.ViewportTracks;
                        } else if (notesVm.TickOffset != notesVm.HScrollBarMin) {
                            x = 0.5;
                            y = 0.5;
                        }
                        notesVm.OnXZoomed(new Point(x, y), 0.1);
                        return true;
                    }
                    break;
                case Key.Q:
                    // zoom out
                    if (isNone) {
                        double x = 0;
                        double y = 0;
                        if (notesVm.Selection.HeadDoc is { } zoomOutHead) {
                            x = (zoomOutHead.Position - notesVm.TickOffset) / notesVm.ViewportTicks;
                            y = (ViewConstants.MaxTone - 1 - zoomOutHead.Tone - notesVm.TrackOffset) / notesVm.ViewportTracks;
                        } else if (notesVm.TickOffset != notesVm.HScrollBarMin) {
                            x = 0.5;
                            y = 0.5;
                        }
                        notesVm.OnXZoomed(new Point(x, y), -0.1);
                        return true;
                    }
                    break;
                #endregion
                #region move to the next track part
                case Key.PageUp: {
                        if (isNone) {
                            MoveToNextPart(false);
                            return true;
                        }
                    }
                    break;
                case Key.PageDown: {
                        if (isNone) {
                            MoveToNextPart(true);
                            return true;
                        }
                    }
                    break;
                    #endregion
            }
            return false;
        }

        public void AttachExpressions() {
            if (expSelector1 == null) {
                return;
            }
            var exps = new ExpSelector[] { expSelector1, expSelector2, expSelector3, expSelector4, expSelector5, expSelector6, expSelector7, expSelector8, expSelector9, expSelector10 };
            var doc = DocManager.Inst.ProjectDoc;
            exps[doc.ExpSecondary].SelectExp();
            exps[doc.ExpPrimary].SelectExp();
        }

        public void OnNext(UCommand cmd, bool isUndo) {
            if (cmd is LoadingNotification loadingNotif && loadingNotif.window == typeof(PianoRoll)) {
                if (loadingNotif.startLoading) {
                    LoadingWindow.BeginLoadingImmediate(RootWindow);
                } else {
                    LoadingWindow.EndLoading();
                }
            }
        }
    }
}
