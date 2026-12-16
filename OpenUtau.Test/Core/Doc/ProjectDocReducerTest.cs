using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using OpenUtau.Core.Execution;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Doc.Tests {
    public class ProjectDocReducerTest {
        private static TrackDoc MakeTrack(string name = "Track 1") => new TrackDoc(
            Id: Guid.NewGuid(),
            TrackNo: 0,
            TrackName: name,
            TrackColor: "Blue",
            SingerId: null,
            PhonemizerName: null,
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

        [Fact]
        public void PureReducersPreserveStructuralSharingAndMaintainOrder() {
            var track1 = MakeTrack("T1");
            var track2 = MakeTrack("T2");
            var part1 = MakeVoicePart(trackNo: 0);
            var part2 = MakeVoicePart(trackNo: 1);

            var doc = ProjectDoc.Empty;
            doc = ProjectDocReducers.AddTrack(doc, track1);
            doc = ProjectDocReducers.AddTrack(doc, track2);
            doc = ProjectDocReducers.AddPart(doc, part1);
            doc = ProjectDocReducers.AddPart(doc, part2);

            var noteB = MakeNote(480, lyric: "b");
            var noteA = MakeNote(0, lyric: "a");
            var withNotes = ProjectDocReducers.AddNotes(doc, part1.Id, new[] { noteB, noteA });

            // Unchanged track & part2 references are structurally shared.
            Assert.True(doc.Tracks == withNotes.Tracks);
            Assert.Same(doc.Parts[1], withNotes.Parts[1]);
            Assert.NotSame(doc.Parts[0], withNotes.Parts[0]);

            var vp = Assert.IsType<VoicePartDoc>(withNotes.Parts[0]);
            Assert.Equal(new[] { noteA.Id, noteB.Id }, new[] { vp.Notes[0].Id, vp.Notes[1].Id });

            // Move noteA past noteB -> re-sorted automatically.
            var moved = ProjectDocReducers.MoveNotes(withNotes, part1.Id, new HashSet<Guid> { noteA.Id }, deltaPos: 960, deltaTone: 2);
            var movedVp = Assert.IsType<VoicePartDoc>(moved.Parts[0]);
            Assert.Equal(noteB.Id, movedVp.Notes[0].Id);
            Assert.Equal(noteA.Id, movedVp.Notes[1].Id);
            Assert.Equal(62, movedVp.Notes[1].Tone);

            // Removing track1 drops its parts and renumbers track2 + part2.
            var removedTrack = ProjectDocReducers.RemoveTrack(moved, track1.Id);
            Assert.Single(removedTrack.Tracks);
            Assert.Equal(0, removedTrack.Tracks[0].TrackNo);
            Assert.Single(removedTrack.Parts);
            Assert.Equal(0, removedTrack.Parts[0].TrackNo);
        }

        [Fact]
        public void DocUndoStackCoalescesGroupsSupportsRollbackAndEnforcesLimit() {
            var stack = new DocUndoStack(() => 2);
            var d0 = ProjectDoc.Empty;

            // Grouped gesture coalesces multiple edits into 1 undo entry.
            stack.BeginGroup(d0, "command.note.move");
            var d1 = ProjectDocReducers.SetKey(d0, 1);
            stack.Record(d0, d1);
            var d2 = ProjectDocReducers.SetKey(d1, 2);
            stack.Record(d1, d2);
            Assert.True(stack.CommitGroup(d2));
            Assert.Equal(1, stack.UndoCount);
            Assert.True(stack.TryGetUndoName(out var name));
            Assert.Equal("command.note.move", name);

            // Rollback returns the pre-group snapshot without adding to undo stack.
            stack.BeginGroup(d2, "command.cancelled");
            var dTemp = ProjectDocReducers.SetKey(d2, 99);
            stack.Record(d2, dTemp);
            Assert.Same(d2, stack.RollbackGroup());
            Assert.Equal(1, stack.UndoCount);

            // Undo & redo restore exact snapshots.
            Assert.True(stack.TryUndo(out var undone));
            Assert.Same(d0, undone);
            Assert.True(stack.TryRedo(out var redone));
            Assert.Same(d2, redone);

            // Limit of 2 evicts oldest entry.
            var d3 = ProjectDocReducers.SetKey(d2, 3);
            var d4 = ProjectDocReducers.SetKey(d3, 4);
            stack.Record(d2, d3, "step3");
            stack.Record(d3, d4, "step4");
            Assert.Equal(2, stack.UndoCount);
            Assert.True(stack.TryUndo(out var u1));
            Assert.Same(d3, u1);
            Assert.True(stack.TryUndo(out var u2));
            Assert.Same(d2, u2);
            Assert.False(stack.TryUndo(out _));
        }

        [Fact]
        public void DocUndoStackTracksMonotonicEntryIdsAndTagsAcrossBranches() {
            var stack = new DocUndoStack(() => 10);
            var d0 = ProjectDoc.Empty;
            Assert.Equal(0, stack.CurrentEntryId);

            var d1 = ProjectDocReducers.SetKey(d0, 1);
            stack.BeginGroup(d0, "edit1");
            Assert.True(stack.CommitGroup(d1, tag: "tag1"));
            long id1 = stack.CurrentEntryId;
            Assert.True(id1 > 0);

            Assert.True(stack.TryUndoEntry(out var undone));
            Assert.Equal(id1, undone.Id);
            Assert.Equal("tag1", undone.Tag);
            Assert.Same(d0, undone.Before);
            Assert.Same(d1, undone.After);
            Assert.Equal(0, stack.CurrentEntryId);

            Assert.True(stack.TryRedoEntry(out var redone));
            Assert.Equal(id1, redone.Id);
            Assert.Equal("tag1", redone.Tag);
            Assert.Equal(id1, stack.CurrentEntryId);

            // Undo back and create a new branch: new entry gets a strictly greater id so savedEntryId != new branch.
            Assert.True(stack.TryUndoEntry(out _));
            var d2 = ProjectDocReducers.SetKey(d0, 2);
            stack.BeginGroup(d0, "edit2");
            Assert.True(stack.CommitGroup(d2, tag: "tag2"));
            Assert.True(stack.CurrentEntryId > id1);
            Assert.Equal(0, stack.RedoCount);
        }

        [Fact]
        public void ApplyToMutableSyncsChangesWhilePreservingExistingIdentities() {
            var project = new UProject();
            project.RegisterExpression(new UExpressionDescriptor("velocity", "vel", 0, 200, 100));
            var track = project.tracks[0];
            track.TrackName = "Lead";
            var part = new UVoicePart { trackNo = 0, position = 0, Duration = 1920, name = "Verse" };
            var note = project.CreateNote(60, 240, 480);
            note.lyric = "a";
            part.notes.Add(note);
            project.parts.Add(part);
            project.timeAxis.BuildSegments(project);

            var before = MutableProjectBridge.FromMutable(project);
            var after = ProjectDocReducers.SetKey(before, 3);
            after = ProjectDocReducers.SetTempo(after, 0, 140);
            after = ProjectDocReducers.MovePart(after, part.Id, 480, 0);
            after = ProjectDocReducers.RenamePart(after, part.Id, "Chorus");
            after = ProjectDocReducers.MoveNotes(after, part.Id, new HashSet<Guid> { note.Id }, deltaPos: 120, deltaTone: 2);
            after = ProjectDocReducers.UpdateNote(after, part.Id, note.Id, n => n with { Lyric = "i" });

            MutableProjectBridge.ApplyToMutable(project, before, after);

            Assert.Equal(3, project.key);
            Assert.Equal(140, project.tempos[0].bpm);
            Assert.Same(track, project.tracks[0]);
            Assert.Same(part, project.parts[0]);
            Assert.Equal(480, part.position);
            Assert.Equal("Chorus", part.name);
            Assert.Single(part.notes);
            Assert.Same(note, part.notes.First());
            Assert.Equal(360, note.position);
            Assert.Equal(62, note.tone);
            Assert.Equal("i", note.lyric);

            // Reverse sync restores original state cleanly.
            MutableProjectBridge.ApplyToMutable(project, after, before);
            Assert.Equal(0, project.key);
            Assert.Equal(120, project.tempos[0].bpm);
            Assert.Equal(0, part.position);
            Assert.Equal("Verse", part.name);
            Assert.Equal(240, note.position);
            Assert.Equal(60, note.tone);
            Assert.Equal("a", note.lyric);
        }
    }

    [Collection(RenderSingletonCollection.Name)]
    public class DocManagerReducerTest {
        private static UProject MakeProject(out UVoicePart part, out UNote note) {
            var project = new UProject { Saved = true };
            project.tracks[0].TrackName = "Track 1";
            part = new UVoicePart { trackNo = 0, position = 0, Duration = 1920, name = "Part 1" };
            note = project.CreateNote(60, 240, 480);
            note.lyric = "a";
            part.notes.Add(note);
            project.parts.Add(part);
            project.timeAxis.BuildSegments(project);
            return project;
        }

        [Fact]
        public void ExecuteDocEditSupportsUndoRedoRollbackAndSaveState() {
            var project = MakeProject(out var part, out var note);
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));
            Assert.True(DocManager.Inst.ChangesSaved);

            // Direct reducer edit outside a group.
            Assert.True(DocManager.Inst.ExecuteDocEdit(
                doc => ProjectDocReducers.SetKey(doc, 5),
                nameKey: "command.key.change"));
            Assert.Equal(5, DocManager.Inst.Project.key);
            Assert.Equal(5, AppSession.Current.DocStore.Doc.Key);
            Assert.False(DocManager.Inst.ChangesSaved);
            Assert.True(DocManager.Inst.GetUndoState(out var undoName));
            Assert.Equal("command.key.change", undoName);

            // Undo & redo restore both DocStore and mutable Project.
            DocManager.Inst.Undo();
            Assert.Equal(0, DocManager.Inst.Project.key);
            Assert.Equal(0, AppSession.Current.DocStore.Doc.Key);
            Assert.True(DocManager.Inst.ChangesSaved);

            DocManager.Inst.Redo();
            Assert.Equal(5, DocManager.Inst.Project.key);
            Assert.Equal(5, AppSession.Current.DocStore.Doc.Key);

            // Grouped reducer edits coalesce and support RollBackUndoGroup.
            DocManager.Inst.StartUndoGroup("command.note.edit");
            Assert.True(DocManager.Inst.ExecuteDocEdit(
                doc => ProjectDocReducers.MoveNotes(doc, part.Id, new HashSet<Guid> { note.Id }, 120, 2)));
            Assert.Equal(360, note.position);
            Assert.Equal(62, note.tone);

            DocManager.Inst.RollBackUndoGroup();
            Assert.Equal(240, note.position);
            Assert.Equal(60, note.tone);

            Assert.True(DocManager.Inst.ExecuteDocEdit(
                doc => ProjectDocReducers.UpdateNote(doc, part.Id, note.Id, n => n with { Lyric = "o" })));
            DocManager.Inst.EndUndoGroup();
            Assert.Equal("o", note.lyric);

            DocManager.Inst.Undo();
            Assert.Equal("a", note.lyric);
            Assert.Equal(5, DocManager.Inst.Project.key);
        }

        [Fact]
        public void ExecuteDocEditMultiStepReducersAndUndoParity() {
            var project = MakeProject(out var part, out var note);
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));

            DocManager.Inst.StartUndoGroup("test.reducers");
            DocManager.Inst.ExecuteDocEdit(doc => ProjectDocReducers.SetKey(doc, 2));
            DocManager.Inst.ExecuteDocEdit(doc => ProjectDocReducers.SetTempo(doc, 0, 135));
            DocManager.Inst.ExecuteDocEdit(doc => ProjectDocReducers.MovePart(doc, part.Id, 480, 0));
            DocManager.Inst.ExecuteDocEdit(doc => ProjectDocReducers.RenamePart(doc, part.Id, "Renamed"));
            DocManager.Inst.ExecuteDocEdit(doc => ProjectDocReducers.MoveNotes(doc, part.Id, new HashSet<Guid> { note.Id }, 120, 3));
            DocManager.Inst.ExecuteDocEdit(doc => ProjectDocReducers.ResizeNotes(doc, part.Id, new HashSet<Guid> { note.Id }, 240));
            DocManager.Inst.ExecuteDocEdit(doc => ProjectDocReducers.UpdateNote(doc, part.Id, note.Id, n => n with { Lyric = "u" }));
            DocManager.Inst.EndUndoGroup();

            var doc = AppSession.Current.DocStore.Doc;
            Assert.Equal(2, doc.Key);
            Assert.Equal(135, doc.TimeAxis.Tempos[0].Bpm);
            var vp = Assert.IsType<VoicePartDoc>(doc.Parts[0]);
            Assert.Equal(480, vp.Position);
            Assert.Equal("Renamed", vp.Name);
            Assert.Single(vp.Notes);
            Assert.Equal(360, vp.Notes[0].Position);
            Assert.Equal(720, vp.Notes[0].Duration);
            Assert.Equal(63, vp.Notes[0].Tone);
            Assert.Equal("u", vp.Notes[0].Lyric);

            // Mutable Project matches DocStore identically.
            Assert.Equal(2, project.key);
            Assert.Equal(135, project.tempos[0].bpm);
            Assert.Equal(480, part.position);
            Assert.Equal("Renamed", part.name);
            Assert.Equal(360, note.position);
            Assert.Equal(720, note.duration);
            Assert.Equal(63, note.tone);
            Assert.Equal("u", note.lyric);

            // Undo restores both DocStore and mutable Project cleanly.
            DocManager.Inst.Undo();
            var undoneDoc = AppSession.Current.DocStore.Doc;
            Assert.Equal(0, undoneDoc.Key);
            Assert.Equal(120, undoneDoc.TimeAxis.Tempos[0].Bpm);
            var undoneVp = Assert.IsType<VoicePartDoc>(undoneDoc.Parts[0]);
            Assert.Equal(0, undoneVp.Position);
            Assert.Equal("Part 1", undoneVp.Name);
            Assert.Equal(240, undoneVp.Notes[0].Position);
            Assert.Equal(480, undoneVp.Notes[0].Duration);
            Assert.Equal(60, undoneVp.Notes[0].Tone);
            Assert.Equal("a", undoneVp.Notes[0].Lyric);
            Assert.Equal(0, project.key);
            Assert.Equal(120, project.tempos[0].bpm);
            Assert.Equal(240, note.position);
            Assert.Equal("a", note.lyric);
        }
    }
}
