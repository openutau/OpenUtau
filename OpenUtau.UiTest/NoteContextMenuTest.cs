using System;
using System.Collections.Immutable;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.UiTest {
    /// <summary>The context menu of notes in the piano roll.</summary>
    public class NoteContextMenuTest {
        // Opens a piano roll on a part with two notes, as double-clicking the part in the main window does.
        static void WithPianoRoll(Action<Window, PianoRollViewModel, Control, VoicePartDoc> test) => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var document = DocManager.Inst;
            document.ExecuteCmd(new LoadProjectNotification(OpenUtau.Core.Doc.MutableProjectBridge.FromMutable(Core.Format.Ustx.Create())));
            var model = new PianoRollViewModel { PlaybackViewModel = new PlaybackViewModel() };
            var pianoRoll = new PianoRoll(model);
            var window = new Window { Width = 1280, Height = 800, Content = pianoRoll };
            try {
                window.Show();
                pianoRoll.InitializePianoRollWindowAsync();
                var notes = ImmutableArray.CreateBuilder<NoteDoc>();
                foreach (var (position, lyric) in new[] { (0, "a"), (480, "+") }) {
                    notes.Add(NoteDoc.CreateDefault(60, position, 480, lyric));
                }
                var part = new VoicePartDoc(
                    Id: Guid.NewGuid(),
                    Name: "New Part",
                    Comment: string.Empty,
                    TrackNo: 0,
                    Position: 0,
                    Duration: 1920,
                    Notes: notes.ToImmutable(),
                    Curves: ImmutableArray<CurveDoc>.Empty,
                    MaskedCurves: ImmutableArray<MaskedCurveDoc>.Empty);
                document.StartUndoGroup();
                document.ExecuteCmd(new AddPartCommand(part));
                document.EndUndoGroup();
                document.ExecuteCmd(new LoadPartNotification(part.Id, 0));
                model.NotesViewModel.TrackOffset = model.NotesViewModel.TrackCount - 1 - 66;
                HeadlessUi.Flush();
                var canvas = pianoRoll.GetVisualDescendants().OfType<Control>().Single(c => c.GetType().Name == "NotesCanvas");
                // Only what the test does counts, not opening the piano roll outside the main window.
                HeadlessUi.Errors.Clear();
                test(window, model, canvas, part);
                var errors = HeadlessUi.Errors.Snapshot();
                Assert.True(errors.Count == 0, "Errors reported:\n" + string.Join("\n", errors));
            } finally {
                window.Close();
                // Leave no unsaved edits behind for later tests, which share DocManager.
                document.ExecuteCmd(new LoadProjectNotification(OpenUtau.Core.Doc.MutableProjectBridge.FromMutable(Core.Format.Ustx.Create())));
            }
        });

        // Right-clicks the middle of a note, which fills the note context menu.
        static void RightClick(Window window, PianoRollViewModel model, Control canvas, NoteDoc note) {
            var notesVm = model.NotesViewModel;
            var inCanvas = notesVm.TickToneToPoint(note.Position + note.Duration / 2, note.Tone) + new Point(0, notesVm.TrackHeight / 2);
            var at = canvas.TranslatePoint(inCanvas, window)!.Value;
            window.MouseDown(at, MouseButton.Right);
            window.MouseUp(at, MouseButton.Right);
            HeadlessUi.Flush();
        }

        static MenuItemViewModel? MergeItem(Window window, PianoRollViewModel model) =>
            model.NotesContextMenuItems.SingleOrDefault(item => item.Header == window.FindResource("context.note.merge") as string);

        [Fact]
        public void NotePropertiesFollowTheSelection() => WithPianoRoll((window, model, canvas, part) => {
            var panel = (NotePropertiesViewModel)window.GetVisualDescendants().OfType<NotePropertiesControl>().Single().DataContext!;

            model.NotesViewModel.SelectNote(part.Notes[0].Id);
            HeadlessUi.Flush();

            Assert.True(panel.IsNoteSelected);
            Assert.Equal("a", panel.Lyric);
        });

        // Runs a test that changes the note presets, then puts the presets back.
        static void WithPresets(Action test) {
            var presets = NotePresets.Default;
            var (portamentos, vibratos) = (presets.PortamentoPresets.ToArray(), presets.VibratoPresets.ToArray());
            try {
                presets.PortamentoPresets.Add(new NotePresets.PortamentoPreset("test", 60, -20));
                presets.VibratoPresets.Add(new NotePresets.VibratoPreset("test", 50, 150, 40, 10, 10, 0, 0, 0));
                test();
            } finally {
                presets.PortamentoPresets.Clear();
                presets.PortamentoPresets.AddRange(portamentos);
                presets.VibratoPresets.Clear();
                presets.VibratoPresets.AddRange(vibratos);
                NotePresets.Save();
            }
        }

        static ComboBox PresetBox(Visual root, object presets) =>
            root.GetVisualDescendants().OfType<ComboBox>().Single(c => c.ItemsSource == presets);

        // Picks the last preset in the combo box, removes it, and checks that it is gone from the box.
        static void PickAndRemove(ComboBox box, Action remove) {
            int count = box.ItemCount;
            box.SelectedIndex = count - 1;
            HeadlessUi.Flush();
            Assert.Equal("test", box.SelectedItem?.ToString());
            remove();
            HeadlessUi.Flush();
            Assert.Equal(count - 1, box.ItemCount);
            Assert.Null(box.SelectedItem);
            Assert.DoesNotContain("test", box.Items.Select(item => item!.ToString()));
        }

        [Fact]
        public void PresetsApplyAndCanBeRemovedInNoteProperties() => WithPresets(() => WithPianoRoll((window, model, canvas, part) => {
            var control = window.GetVisualDescendants().OfType<NotePropertiesControl>().Single();
            foreach (var expander in control.GetVisualDescendants().OfType<Expander>()) {
                expander.IsExpanded = true;
            }
            var panel = (NotePropertiesViewModel)control.DataContext!;
            model.NotesViewModel.SelectNote(part.Notes[0].Id);
            HeadlessUi.Flush();

            PickAndRemove(PresetBox(control, panel.PortamentoPresets!), () => {
                Assert.Equal(60, panel.PortamentoLength);
                panel.RemoveAppliedPortamentoPreset();
            });
            PickAndRemove(PresetBox(control, panel.VibratoPresets!), () => {
                Assert.Equal(40, panel.VibratoDepth);
                panel.RemoveAppliedVibratoPreset();
            });

            Assert.DoesNotContain(NotePresets.Default.PortamentoPresets, p => p.Name == "test");
            Assert.DoesNotContain(NotePresets.Default.VibratoPresets, p => p.Name == "test");
            // Removing a preset leaves the note it was applied to alone.
            Assert.True(DocManager.Inst.ProjectDoc.TryGetVoicePart(part.Id, out var edited));
            Assert.Equal(new[] { -20f, 40f }, edited!.Notes[0].Pitch.Data.Select(p => p.X));
            Assert.Equal(40, edited.Notes[0].Vibrato.Depth);
        }));

        [Fact]
        public void PresetsCanBeSavedAndRemovedInNoteDefaults() => WithPresets(() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var dialog = new NoteDefaultsDialog();
            var (portamento, vibrato) = (NotePresets.Default.DefaultPortamento, NotePresets.Default.DefaultVibrato);
            var (length, start) = (portamento.PortamentoLength, portamento.PortamentoStart);
            try {
                dialog.Show();
                HeadlessUi.Flush();
                var model = (NoteDefaultsViewModel)dialog.DataContext!;
                var portamentos = PresetBox(dialog, model.PortamentoPresets!);
                PickAndRemove(portamentos, model.RemoveAppliedPortamentoPreset);
                PickAndRemove(PresetBox(dialog, model.VibratoPresets!), model.RemoveAppliedVibratoPreset);

                model.SavePortamentoPreset("test");
                HeadlessUi.Flush();
                PickAndRemove(portamentos, model.RemoveAppliedPortamentoPreset);
            } finally {
                (portamento.PortamentoLength, portamento.PortamentoStart) = (length, start);
                (vibrato.VibratoLength, vibrato.VibratoPeriod, vibrato.VibratoDepth) = (75, 175, 25);
                dialog.Close();
            }
        }));

        [Fact]
        public void PickingAnotherToolFinishesAPendingPitchCurve() => WithPianoRoll((window, model, canvas, part) => {
            var notesVm = model.NotesViewModel;
            Point At(int tick, double tone) => canvas.TranslatePoint(
                notesVm.TickToneToPoint(tick, tone) + new Point(0, notesVm.TrackHeight / 2), window)!.Value;
            CurveDoc? Pitch() => DocManager.Inst.ProjectDoc.TryGetVoicePart(part.Id, out var p) ? p!.FindCurve(Core.Format.Ustx.PITD) : null;
            int tool = model.ToolIndex;
            try {
                model.ToolIndex = 8; // Sine wave: the drag places it, then moving the mouse adjusts it until a click.
                window.MouseMove(At(60, 61));
                window.MouseDown(At(60, 61), MouseButton.Left);
                window.MouseMove(At(420, 61));
                window.MouseUp(At(420, 61), MouseButton.Left);
                HeadlessUi.Flush();
                Assert.True(DocManager.Inst.HasOpenUndoGroup);

                model.ToolIndex = 0;
                HeadlessUi.Flush();

                Assert.False(DocManager.Inst.HasOpenUndoGroup);
                var drawn = Pitch();
                Assert.NotNull(drawn);
                // The mouse is the new tool's: it no longer changes the curve.
                window.MouseMove(At(300, 64));
                window.MouseDown(At(300, 64), MouseButton.Left);
                window.MouseUp(At(300, 64), MouseButton.Left);
                HeadlessUi.Flush();
                Assert.Equal(drawn, Pitch());
            } finally {
                model.ToolIndex = tool;
            }
        });

        [Fact]
        public void MergesSelectedNotes() => WithPianoRoll((window, model, canvas, part) => {
            var (first, second) = (part.Notes[0], part.Notes[^1]);
            model.NotesViewModel.SelectNote(first.Id);
            model.NotesViewModel.SelectNote(second.Id, false);
            RightClick(window, model, canvas, second);

            var merge = MergeItem(window, model);
            Assert.NotNull(merge);
            Assert.Equal(new KeyGesture(Key.U, KeyModifiers.Control), merge.InputGesture);
            merge.Command!.Execute(merge.CommandParameter);
            HeadlessUi.Flush();
            Assert.True(DocManager.Inst.ProjectDoc.TryGetVoicePart(part.Id, out var updatedPart));
            var merged = Assert.Single(updatedPart!.Notes);
            Assert.Equal(first.Id, merged.Id);
            Assert.Equal(960, merged.Duration);
            Assert.Equal("a", merged.Lyric);
        });

        [Fact]
        public void NoMergeForOneNote() => WithPianoRoll((window, model, canvas, part) => {
            RightClick(window, model, canvas, part.Notes[0]);
            Assert.NotEmpty(model.NotesContextMenuItems);
            Assert.Null(MergeItem(window, model));
        });
    }
}
