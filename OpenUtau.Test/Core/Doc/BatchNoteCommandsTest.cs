using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using OpenUtau.Core.Execution;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Doc.Tests {
    [Collection(RenderSingletonCollection.Name)]
    public class BatchNoteCommandsTest {
        private static TrackDoc MakeTrack(string name = "Track 1") => new TrackDoc(
            Id: Guid.NewGuid(),
            TrackNo: 0,
            TrackName: name,
            TrackColor: "Blue",
            SingerId: null,
            PhonemizerName: null,
            PrePhonemizerName: null,
            RendererSettings: RenderSettingsDoc.Empty,
            Mute: false,
            Solo: false,
            Muted: false,
            Volume: 0,
            Pan: 0,
            MixFx: null,
            TrackExpressions: ImmutableArray<ExpressionDescriptorDoc>.Empty,
            ExpressionGraph: null,
            VoiceColorNames: ImmutableArray<string>.Empty);

        private static VoicePartDoc MakeVoicePart(int trackNo = 0, int position = 0, int duration = 1920) => new VoicePartDoc(
            Id: Guid.NewGuid(),
            Name: "Part",
            Comment: string.Empty,
            TrackNo: trackNo,
            Position: position,
            Duration: duration,
            Notes: ImmutableArray<NoteDoc>.Empty,
            Curves: ImmutableArray<CurveDoc>.Empty,
            MaskedCurves: ImmutableArray<MaskedCurveDoc>.Empty);

        private static NoteDoc MakeNote(int position, int duration = 480, int tone = 60, string lyric = "a") => new NoteDoc(
            Id: Guid.NewGuid(),
            Position: position,
            Duration: duration,
            Tone: tone,
            Tuning: 0,
            Lyric: lyric,
            Pitch: PitchDoc.Empty,
            Vibrato: default,
            PhonemizerOverride: null,
            PhonemeExpressions: ImmutableArray<NoteExpressionDoc>.Empty,
            PhonemeOverrides: ImmutableArray<PhonemeOverrideDoc>.Empty);

        private static UProject MakeProject(out UVoicePart part, out UNote[] notes, int count = 4) {
            var project = new UProject { Saved = true };
            project.tracks[0].TrackName = "Track 1";
            part = new UVoicePart { trackNo = 0, position = 0, Duration = 4000, name = "Part 1" };
            var list = new List<UNote>();
            for (int i = 0; i < count; i++) {
                var note = project.CreateNote(60 + i, 240 + i * 480, 240);
                note.lyric = "a";
                note.pitch.data.Clear();
                note.pitch.data.Add(new PitchPoint(0, 0, PitchPointShape.io));
                note.pitch.data.Add(new PitchPoint(120, 10, PitchPointShape.io));
                part.notes.Add(note);
                list.Add(note);
            }
            notes = list.ToArray();
            project.parts.Add(part);
            project.timeAxis.BuildSegments(project);
            return project;
        }

        private static VoicePartDoc PartDoc(Guid partId) {
            return Assert.IsType<VoicePartDoc>(
                DocManager.Inst.ProjectDoc.Parts.Single(p => p.Id == partId));
        }

        [Fact]
        public void UpdateNotesTransformsOnlyTargetsAndPreservesOrderUnlessPositionChanges() {
            var part = MakeVoicePart();
            var doc = ProjectDoc.Empty;
            doc = ProjectDocReducers.AddTrack(doc, MakeTrack());
            doc = ProjectDocReducers.AddPart(doc, part);
            var noteA = MakeNote(0, lyric: "a");
            var noteB = MakeNote(960, lyric: "b");
            var noteC = MakeNote(480, lyric: "c");
            doc = ProjectDocReducers.AddNotes(doc, part.Id, new[] { noteA, noteB, noteC });

            var targetIds = new HashSet<Guid> { noteA.Id, noteC.Id };
            var updated = ProjectDocReducers.UpdateNotes(doc, part.Id, targetIds,
                n => n with { Lyric = n.Lyric.ToUpperInvariant() });
            var updatedPart = Assert.IsType<VoicePartDoc>(updated.Parts[0]);
            Assert.Equal(new[] { noteA.Id, noteC.Id, noteB.Id }, updatedPart.Notes.Select(n => n.Id));
            Assert.Equal(new[] { "A", "C", "b" }, updatedPart.Notes.Select(n => n.Lyric));
            Assert.Same(noteB, updatedPart.Notes[2]);

            // A no-op transform and unknown ids keep the original document reference.
            Assert.Same(updated, ProjectDocReducers.UpdateNotes(updated, part.Id, targetIds, n => n));
            Assert.Same(updated, ProjectDocReducers.UpdateNotes(updated, part.Id,
                new HashSet<Guid> { Guid.NewGuid() }, n => n with { Lyric = "ignored" }));

            // Position changes still re-sort using the same NoteDoc comparer as UpdateNote.
            var moved = ProjectDocReducers.UpdateNotes(updated, part.Id,
                new HashSet<Guid> { noteB.Id }, n => n with { Position = 120 });
            var movedPart = Assert.IsType<VoicePartDoc>(moved.Parts[0]);
            Assert.Equal(new[] { noteA.Id, noteB.Id, noteC.Id }, movedPart.Notes.Select(n => n.Id));
        }

        [Fact]
        public void MultiNoteLyricCommandAppliesAllEditsAndUndoesAsOneStep() {
            var project = MakeProject(out var part, out var notes);
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(OpenUtau.Core.Doc.MutableProjectBridge.FromMutable(project)));
            var selected = new[] { notes[0], notes[2] };

            DocManager.Inst.StartUndoGroup("command.batch.lyric", true);
            DocManager.Inst.ExecuteCmd(new ChangeNoteLyricCommand(part, selected, new[] { "la", "li" }));
            DocManager.Inst.EndUndoGroup();
            Assert.Equal(new[] { "la", "a", "li", "a" }, PartDoc(part.Id).Notes.Select(n => n.Lyric));

            DocManager.Inst.Undo();
            Assert.Equal(new[] { "a", "a", "a", "a" }, PartDoc(part.Id).Notes.Select(n => n.Lyric));
            DocManager.Inst.Redo();
            Assert.Equal(new[] { "la", "a", "li", "a" }, PartDoc(part.Id).Notes.Select(n => n.Lyric));
        }

        [Fact]
        public void GuidConstructorLyricCommandBatchesAndUndoes() {
            var project = MakeProject(out var part, out var notes);
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(OpenUtau.Core.Doc.MutableProjectBridge.FromMutable(project)));
            var selectedIds = new[] { notes[0].Id, notes[3].Id };

            DocManager.Inst.StartUndoGroup("command.batch.lyric", true);
            DocManager.Inst.ExecuteCmd(new ChangeNoteLyricCommand(part.Id, selectedIds, new[] { "x", "y" }));
            DocManager.Inst.EndUndoGroup();
            Assert.Equal(new[] { "x", "a", "a", "y" }, PartDoc(part.Id).Notes.Select(n => n.Lyric));

            DocManager.Inst.Undo();
            Assert.Equal(new[] { "a", "a", "a", "a" }, PartDoc(part.Id).Notes.Select(n => n.Lyric));
        }

        [Fact]
        public void MultiNoteTuningCommandAppliesAllEditsAndUndoesAsOneStep() {
            var project = MakeProject(out var part, out var notes);
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(OpenUtau.Core.Doc.MutableProjectBridge.FromMutable(project)));
            var tunings = new[] { 10, -5, 20, -15 };

            DocManager.Inst.StartUndoGroup("command.batch.tuning", true);
            DocManager.Inst.ExecuteCmd(new ChangeNoteTuningCommand(part, notes, tunings));
            DocManager.Inst.EndUndoGroup();
            Assert.Equal(tunings, PartDoc(part.Id).Notes.Select(n => n.Tuning));

            DocManager.Inst.Undo();
            Assert.All(PartDoc(part.Id).Notes, n => Assert.Equal(0, n.Tuning));
        }

        [Fact]
        public void BulkPitchCommandsUpdateOnlySelectedNotesAndUndo() {
            var project = MakeProject(out var part, out var notes, count: 3);
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(OpenUtau.Core.Doc.MutableProjectBridge.FromMutable(project)));
            var selected = new[] { notes[0], notes[2] };

            DocManager.Inst.StartUndoGroup("command.batch.pitchshape", true);
            DocManager.Inst.ExecuteCmd(new SetPitchPointShapeCommand(part, selected, PitchPointShape.l));
            DocManager.Inst.EndUndoGroup();
            var shaped = PartDoc(part.Id).Notes;
            Assert.All(shaped[0].Pitch.Data, p => Assert.Equal(PitchPointShape.l, p.Shape));
            Assert.All(shaped[1].Pitch.Data, p => Assert.Equal(PitchPointShape.io, p.Shape));
            Assert.All(shaped[2].Pitch.Data, p => Assert.Equal(PitchPointShape.l, p.Shape));

            DocManager.Inst.Undo();
            Assert.All(PartDoc(part.Id).Notes.SelectMany(n => n.Pitch.Data),
                p => Assert.Equal(PitchPointShape.io, p.Shape));

            var pitch = new UPitch {
                snapFirst = false,
                data = new List<PitchPoint> { new PitchPoint(0, 0, PitchPointShape.io) },
            };
            DocManager.Inst.StartUndoGroup("command.batch.pitchpoints", true);
            DocManager.Inst.ExecuteCmd(new SetPitchPointsCommand(part, selected, pitch));
            DocManager.Inst.EndUndoGroup();
            var repitched = PartDoc(part.Id).Notes;
            Assert.False(repitched[0].Pitch.SnapFirst);
            Assert.Single(repitched[0].Pitch.Data);
            Assert.Equal(2, repitched[1].Pitch.Data.Length);
            Assert.Single(repitched[2].Pitch.Data);

            DocManager.Inst.Undo();
            Assert.All(PartDoc(part.Id).Notes, n => Assert.True(n.Pitch.SnapFirst));
            Assert.All(PartDoc(part.Id).Notes, n => Assert.Equal(2, n.Pitch.Data.Length));
        }
    }
}
