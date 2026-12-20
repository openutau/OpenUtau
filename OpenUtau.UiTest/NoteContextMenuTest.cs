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
using OpenUtau.Core;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;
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
