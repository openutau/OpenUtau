using System;
using System.Collections.Generic;
using System.Collections.Immutable;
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
    }
}
