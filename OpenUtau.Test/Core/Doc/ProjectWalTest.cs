using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using OpenUtau.Core.Execution;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Doc {
    [Collection(RenderSingletonCollection.Name)]
    public class ProjectWalTest : IDisposable {
        private readonly string tempDir;

        public ProjectWalTest() {
            tempDir = Path.Combine(Path.GetTempPath(), $"openutau-wal-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
        }

        public void Dispose() {
            try {
                if (Directory.Exists(tempDir)) {
                    Directory.Delete(tempDir, recursive: true);
                }
            } catch { }
        }

        private static ProjectDoc MakeSampleProject(string filePath, string comment) {
            var proj = Format.Ustx.Create();
            proj.FilePath = filePath;
            proj.Saved = !string.IsNullOrEmpty(filePath);
            proj.comment = comment;
            var part = new UVoicePart { name = "Part 1", position = 0, duration = 1920, trackNo = 0 };
            var note = proj.CreateNote(60, 0, 480);
            note.lyric = comment;
            part.notes.Add(note);
            proj.parts.Add(part);
            return MutableProjectBridge.FromMutable(proj);
        }

        [Fact]
        public void FormatHandlesUndoSaveUndoSaveTimelineAndTruncatedCrashTail() {
            string walPath = Path.Combine(tempDir, "timeline.ustx.history");
            var projectId = Guid.NewGuid();
            byte[] b0 = Encoding.UTF8.GetBytes("name: base\ncomment: step0\n" + new string('x', 500));
            byte[] b1 = Encoding.UTF8.GetBytes("name: base\ncomment: step1\n" + new string('x', 500));
            byte[] b2 = Encoding.UTF8.GetBytes("name: base\ncomment: step2\n" + new string('x', 500));
            byte[] b3 = Encoding.UTF8.GetBytes("name: base\ncomment: step3\n" + new string('x', 500));
            byte[] h0 = ProjectWalFormat.ComputeSha256(b0);
            byte[] h1 = ProjectWalFormat.ComputeSha256(b1);
            byte[] h2 = ProjectWalFormat.ComputeSha256(b2);

            long validLenBeforeGarbage;
            using (var fs = new FileStream(walPath, FileMode.Create, FileAccess.Write)) {
                ProjectWalFormat.WriteHeader(fs, projectId, h0);
                ProjectWalFormat.WriteSnapshotFrame(fs, 0, 0, 1, null, b0);
                ProjectWalFormat.WriteDeltaFrame(fs, 1, 0, 0, 2, "edit.1", ByteDelta.Compute(b0, b1));
                ProjectWalFormat.WriteDeltaFrame(fs, 2, 1, 1, 3, "edit.2", ByteDelta.Compute(b1, b2));
                ProjectWalFormat.WriteDeltaFrame(fs, 3, 2, 2, 4, "edit.3", ByteDelta.Compute(b2, b3));
                // undo -> save -> undo -> save
                ProjectWalFormat.WriteMoveHeadFrame(fs, 2, 5);
                ProjectWalFormat.WriteCheckpointFrame(fs, 2, h2, 6);
                ProjectWalFormat.WriteMoveHeadFrame(fs, 1, 7);
                ProjectWalFormat.WriteCheckpointFrame(fs, 1, h1, 8);
                validLenBeforeGarbage = fs.Position;
                // Simulate crash mid-write of a truncated/corrupt trailing frame.
                fs.Write(new byte[] { 2, 1, 50, 0, 0, 0, 0xDE, 0xAD, 0xBE, 0xEF, 1, 2, 3 });
            }

            var wal = ProjectWalFormat.TryReadFile(walPath);
            Assert.NotNull(wal);
            Assert.True(wal!.HadTrailingCorruption);
            Assert.Equal(validLenBeforeGarbage, wal.ValidFileLength);
            Assert.Equal(1, wal.HeadEntryId);
            Assert.False(wal.HasUncommittedChanges);
            Assert.True(wal.MatchesDiskHash(h1));
            Assert.False(wal.MatchesDiskHash(h0));

            Assert.Equal(new long[] { 1 }, wal.UndoEntryIds);
            Assert.Equal(new long[] { 2, 3 }, wal.RedoEntryIds);
            Assert.Equal(b0, wal.ReconstructBytes(0));
            Assert.Equal(b1, wal.ReconstructBytes(1));
            Assert.Equal(b2, wal.ReconstructBytes(2));
            Assert.Equal(b3, wal.ReconstructBytes(3));
        }

        [Fact]
        public async Task SessionCreatesLazilyTracksUndoRedoDetectsExternalEditAndCrashAfterSave() {
            using var lanes = WorkLanes.CreateForTest();
            string ustxPath = Path.Combine(tempDir, "song.ustx");
            string historyPath = ProjectWalFormat.GetHistoryPath(ustxPath);

            var d0 = MakeSampleProject(ustxPath, "v0");
            var (savedBytes0, hash0) = Format.Ustx.SaveAndHash(ustxPath, d0);

            var session = ProjectWalSession.CreateFresh(lanes.Save, d0, ustxPath, hash0);
            // Lazy creation: no file until first edit.
            Assert.False(File.Exists(historyPath));

            var d1 = d0 with { Comment = "v1" };
            var d2 = d0 with { Comment = "v2" };
            session.RecordEntry(1, 0, "edit.comment1", d1);
            session.RecordEntry(2, 1, "edit.comment2", d2);
            await session.FlushAsync();

            Assert.True(File.Exists(historyPath));
            var afterEdits = ProjectWalSession.InspectForUstx(ustxPath);
            Assert.Equal(WalValidationStatus.ValidNeedsRecovery, afterEdits.Status);
            Assert.Equal(2, afterEdits.Wal!.HeadEntryId);
            Assert.Equal(new long[] { 1, 2 }, afterEdits.Wal.UndoEntryIds);

            // Simulate crash right after writing song.ustx atomically, BEFORE Checkpoint lands.
            Format.Ustx.SaveAndHash(ustxPath, d2);
            var crashAfterSave = ProjectWalSession.InspectForUstx(ustxPath);
            Assert.Equal(WalValidationStatus.ValidCrashAfterSave, crashAfterSave.Status);

            // Now complete Save normally (appends Checkpoint).
            var (savedBytes2, hash2) = Format.Ustx.SaveAndHash(ustxPath, d2);
            await session.RecordSaveAsync(2, ustxPath, savedBytes2, hash2);

            // Save -> Save -> Save when unchanged should not grow the WAL.
            long sizeAfterFirstSave = new FileInfo(historyPath).Length;
            await session.RecordSaveAsync(2, ustxPath, savedBytes2, hash2);
            await session.RecordSaveAsync(2, ustxPath, savedBytes2, hash2);
            Assert.Equal(sizeAfterFirstSave, new FileInfo(historyPath).Length);

            var afterSave = ProjectWalSession.InspectForUstx(ustxPath);
            Assert.Equal(WalValidationStatus.ValidClean, afterSave.Status);

            // Undo -> Save -> Undo -> Save does not rewrite the WAL and keeps Redo intact.
            session.RecordMoveHead(1, d1);
            var (savedBytes1, hash1) = Format.Ustx.SaveAndHash(ustxPath, d1);
            await session.RecordSaveAsync(1, ustxPath, savedBytes1, hash1);
            var afterUndoSave = ProjectWalSession.InspectForUstx(ustxPath);
            Assert.Equal(WalValidationStatus.ValidClean, afterUndoSave.Status);
            Assert.Equal(new long[] { 1 }, afterUndoSave.Wal!.UndoEntryIds);
            Assert.Equal(new long[] { 2 }, afterUndoSave.Wal.RedoEntryIds);

            // External modification to song.ustx is detected as Stale.
            File.AppendAllText(ustxPath, "\n# external edit\n");
            var stale = ProjectWalSession.InspectForUstx(ustxPath);
            Assert.Equal(WalValidationStatus.Stale, stale.Status);

            await session.CloseAsync(discardUncommitted: false);
        }

        [Fact]
        public async Task DiscardUncommittedOnClosePreventsFalseCrashRecovery() {
            using var lanes = WorkLanes.CreateForTest();
            string ustxPath = Path.Combine(tempDir, "discard.ustx");
            string historyPath = ProjectWalFormat.GetHistoryPath(ustxPath);

            var d0 = MakeSampleProject(ustxPath, "initial");
            var (_, hash0) = Format.Ustx.SaveAndHash(ustxPath, d0);

            var session = ProjectWalSession.CreateFresh(lanes.Save, d0, ustxPath, hash0);
            var d1 = d0 with { Comment = "saved1" };
            session.RecordEntry(1, 0, "edit.1", d1);
            var (bytes1, hash1) = Format.Ustx.SaveAndHash(ustxPath, d1);
            await session.RecordSaveAsync(1, ustxPath, bytes1, hash1);

            // Make an unsaved edit, then close with discardUncommitted = true ("Don't Save").
            var d2 = d0 with { Comment = "discarded2" };
            session.RecordEntry(2, 1, "edit.2", d2);
            await session.CloseAsync(discardUncommitted: true);

            var inspection = ProjectWalSession.InspectForUstx(ustxPath);
            Assert.Equal(WalValidationStatus.ValidClean, inspection.Status);
            Assert.Equal(1, inspection.Wal!.HeadEntryId);
            Assert.Empty(inspection.Wal.RedoEntryIds);
        }

        [Fact]
        public async Task ThresholdCompactionTrimsOldEntriesWhilePreservingUndoAndRedo() {
            using var lanes = WorkLanes.CreateForTest();
            string ustxPath = Path.Combine(tempDir, "compact.ustx");
            string historyPath = ProjectWalFormat.GetHistoryPath(ustxPath);

            var d0 = MakeSampleProject(ustxPath, "v0");
            var (_, hash0) = Format.Ustx.SaveAndHash(ustxPath, d0);

            // Small undo limit + low compaction byte threshold to trigger compaction deterministically.
            var session = ProjectWalSession.CreateFresh(
                lanes.Save,
                d0,
                ustxPath,
                hash0,
                undoLimitProvider: () => 5,
                keyframeInterval: 4,
                compactionBytes: 64 * 1024);

            ProjectDoc latest = d0;
            for (int i = 1; i <= 12; i++) {
                latest = d0 with { Comment = $"step-{i}-{new string('z', 200)}" };
                session.RecordEntry(i, i - 1, $"edit.{i}", latest);
            }
            // Undo 2 steps so Redo has [11, 12], Head is 10.
            var doc10 = d0 with { Comment = $"step-10-{new string('z', 200)}" };
            session.RecordMoveHead(11);
            session.RecordMoveHead(10, doc10);
            await session.FlushAsync();

            // Force byte-threshold compaction with a >64KB payload.
            var bigDoc = d0 with { Comment = new string('Q', 120_000) };
            for (int i = 13; i <= 215; i++) {
                var payload = i == 13 ? bigDoc : d0 with { Comment = $"s{i}" };
                session.RecordEntry(i, i == 13 ? 10 : i - 1, $"edit.{i}", payload);
            }
            var headDoc = d0 with { Comment = "s214" };
            session.RecordMoveHead(214, headDoc);
            var (savedBytes, savedHash) = Format.Ustx.SaveAndHash(ustxPath, headDoc);
            await session.RecordSaveAsync(214, ustxPath, savedBytes, savedHash);

            var afterCompact = ProjectWalSession.InspectForUstx(ustxPath);
            Assert.Equal(WalValidationStatus.ValidClean, afterCompact.Status);
            Assert.Equal(214, afterCompact.Wal!.HeadEntryId);
            Assert.Equal(5, afterCompact.Wal.UndoEntryIds.Count);
            Assert.Equal(new long[] { 210, 211, 212, 213, 214 }, afterCompact.Wal.UndoEntryIds);
            Assert.Equal(new long[] { 215 }, afterCompact.Wal.RedoEntryIds);
            Assert.True(afterCompact.Wal.Entries.Count <= 8);

            await session.CloseAsync(discardUncommitted: false);
        }

        [Fact]
        public void DocUndoStackRestoreHistorySupportsLazyMaterialization() {
            var d0 = MakeSampleProject(string.Empty, "d0");
            var d1 = d0 with { Comment = "d1" };
            var d2 = d0 with { Comment = "d2" };

            int d0Loads = 0, d2Loads = 0;
            var ref0 = new LazyDocRef(() => { d0Loads++; return d0; });
            var ref1 = new LazyDocRef(d1);
            var ref2 = new LazyDocRef(() => { d2Loads++; return d2; });

            var stack = new DocUndoStack(() => 10);
            stack.RestoreHistory(
                baseEntryId: 0,
                undo: new[] { new DocUndoEntry(ref0, ref1, "edit.1", Id: 1, ParentId: 0) },
                redo: new[] { new DocUndoEntry(ref1, ref2, "edit.2", Id: 2, ParentId: 1) },
                maxEntryId: 2);

            Assert.Equal(1, stack.UndoCount);
            Assert.Equal(1, stack.RedoCount);
            Assert.Equal(1, stack.CurrentEntryId);
            Assert.Equal(0, d0Loads);
            Assert.Equal(0, d2Loads);

            // Undo materializes d0 lazily.
            Assert.True(stack.TryUndo(out var undone));
            Assert.Equal("d0", undone!.Comment);
            Assert.Equal(1, d0Loads);
            Assert.Equal(0, d2Loads);

            // Redo back to d1 (already materialized), then redo to d2 (materialized lazily).
            Assert.True(stack.TryRedo(out var redone1));
            Assert.Equal("d1", redone1!.Comment);
            Assert.Equal(0, d2Loads);

            Assert.True(stack.TryRedo(out var redone2));
            Assert.Equal("d2", redone2!.Comment);
            Assert.Equal(1, d2Loads);
        }

        [Fact]
        public void DocUndoStackTrimToLimitAdvancesBaseEntryId() {
            var d0 = MakeSampleProject(string.Empty, "d0");
            var stack = new DocUndoStack(() => 2);
            var prev = d0;
            for (int i = 1; i <= 5; i++) {
                var next = d0 with { Comment = $"d{i}" };
                stack.Record(prev, next, $"edit.{i}");
                prev = next;
            }
            Assert.Equal(2, stack.UndoCount);
            Assert.Equal(5, stack.CurrentEntryId);

            // Undo all remaining steps -> CurrentEntryId should land on evicted entry 3, NOT 0!
            Assert.True(stack.TryUndo(out var u4));
            Assert.Equal("d4", u4!.Comment);
            Assert.Equal(4, stack.CurrentEntryId);
            Assert.True(stack.TryUndo(out var u3));
            Assert.Equal("d3", u3!.Comment);
            Assert.Equal(3, stack.CurrentEntryId);
            Assert.False(stack.TryUndo(out _));
        }

        [Fact]
        public async Task UntitledProjectWithWavePartRecoversAndDeletesHistoryOnCleanClose() {
            using var lanes = WorkLanes.CreateForTest();
            string dummyWav = Path.Combine(tempDir, "sample.wav");
            File.WriteAllBytes(dummyWav, Array.Empty<byte>());

            var proj = Format.Ustx.Create();
            proj.FilePath = string.Empty;
            proj.Saved = false;
            var wp = new UWavePart { name = "Audio", FilePath = dummyWav, position = 0, fileDurationMs = 1000, trackNo = 0 };
            proj.parts.Add(wp);
            var d0 = MutableProjectBridge.FromMutable(proj);
            var d1 = d0 with { Comment = "edited untitled" };

            var session = ProjectWalSession.CreateFresh(lanes.Save, d0, ustxPath: null);
            string historyPath = session.HistoryPath;
            try {
                session.RecordEntry(1, 0, "edit.untitled", d1);
                await session.FlushAsync();
                Assert.True(File.Exists(historyPath));

                var wal = ProjectWalFormat.TryReadFile(historyPath);
                Assert.NotNull(wal);
                var recovered = Format.Ustx.DeserializeDoc(
                    wal!.ReconstructYaml(wal.HeadEntryId),
                    filePath: string.Empty,
                    saved: false);
                Assert.Equal("edited untitled", recovered.Comment);
                var recoveredWave = Assert.Single(recovered.Parts.OfType<WavePartDoc>());
                Assert.Equal(dummyWav, recoveredWave.FilePath);

                // Clean close of an untitled project deletes its temporary history file.
                await session.CloseAsync(discardUncommitted: false);
                Assert.False(File.Exists(historyPath));
            } finally {
                if (File.Exists(historyPath)) {
                    File.Delete(historyPath);
                }
            }
        }

        [Fact]
        public void FormatRejectsCorruptNameLenOverflowDuplicateIdsAndRootMoveHeadSelfLoop() {
            string walPath = Path.Combine(tempDir, "edge.ustx.history");
            byte[] b0 = Encoding.UTF8.GetBytes("name: base\n" + new string('a', 100));
            byte[] b1 = Encoding.UTF8.GetBytes("name: edit1\n" + new string('a', 100));
            byte[] h0 = ProjectWalFormat.ComputeSha256(b0);

            using (var fs = new FileStream(walPath, FileMode.Create, FileAccess.Write)) {
                ProjectWalFormat.WriteHeader(fs, Guid.NewGuid(), h0);
                ProjectWalFormat.WriteSnapshotFrame(fs, 0, 0, 1, null, b0);
                ProjectWalFormat.WriteDeltaFrame(fs, 1, 0, 0, 2, "edit.1", ByteDelta.Compute(b0, b1));
                ProjectWalFormat.WriteMoveHeadFrame(fs, 0, 3);
                // Redundant MoveHead(0) when already at root 0 must NOT wipe redoChild[0] = 1.
                ProjectWalFormat.WriteMoveHeadFrame(fs, 0, 4);
                // Duplicate entryId = 1 must be treated as trailing corruption and ignored.
                ProjectWalFormat.WriteDeltaFrame(fs, 1, 0, 1, 5, "dup", ByteDelta.Compute(b1, b1));
            }

            var wal = ProjectWalFormat.TryReadFile(walPath);
            Assert.NotNull(wal);
            Assert.True(wal!.HadTrailingCorruption);
            Assert.Equal(0, wal.HeadEntryId);
            Assert.Equal(new long[] { 1 }, wal.RedoEntryIds);
        }

        [Fact]
        public async Task EndToEndFormatsRecoveryRestoresDocUndoAndRedoThroughDocManager() {
            string ustxPath = Path.Combine(tempDir, "e2e.ustx");
            string historyPath = ProjectWalFormat.GetHistoryPath(ustxPath);

            try {
                var initial = MakeSampleProject(ustxPath, "base");
                Format.Ustx.Save(ustxPath, initial);

                // Load project, make 2 edits, undo 1 edit (so Undo=[e1], Redo=[e2], Head=e1 != saved=0).
                Formats.LoadProject(new[] { ustxPath });
                DocManager.Inst.ExecuteDocEdit(d => d with { Comment = "edit1" }, "test.edit1");
                DocManager.Inst.ExecuteDocEdit(d => d with { Comment = "edit2" }, "test.edit2");
                DocManager.Inst.Undo();
                await DocManager.Inst.FlushHistoryAsync();

                Assert.True(File.Exists(historyPath));
                Assert.True(Formats.HasUncommittedHistory(ustxPath));

                // Simulate crash recovery on next open via Formats.RecoveryProject.
                Assert.True(Formats.RecoveryProject(new[] { ustxPath }));
                Assert.Equal("edit1", DocManager.Inst.ProjectDoc.Comment);
                Assert.True(DocManager.Inst.Recovered);
                Assert.False(DocManager.Inst.ChangesSaved);
                Assert.True(DocManager.Inst.GetUndoState(out var undoKey));
                Assert.Equal("test.edit1", undoKey);
                Assert.True(DocManager.Inst.GetRedoState(out var redoKey));
                Assert.Equal("test.edit2", redoKey);

                // Verify Redo and Undo actually restore the right ProjectDocs lazily!
                DocManager.Inst.Redo();
                Assert.Equal("edit2", DocManager.Inst.ProjectDoc.Comment);
                DocManager.Inst.Undo();
                Assert.Equal("edit1", DocManager.Inst.ProjectDoc.Comment);
                DocManager.Inst.Undo();
                Assert.Equal("base", DocManager.Inst.ProjectDoc.Comment);

                // Redo to edit1, save cleanly, then reopen without recovery prompt and verify Undo/Redo persists.
                DocManager.Inst.Redo();
                Assert.True(await DocManager.Inst.SaveProjectAsync());
                Assert.False(DocManager.Inst.Recovered);
                Assert.True(DocManager.Inst.ChangesSaved);
                Assert.False(Formats.HasUncommittedHistory(ustxPath));

                Formats.LoadProject(new[] { ustxPath });
                Assert.Equal("edit1", DocManager.Inst.ProjectDoc.Comment);
                Assert.False(DocManager.Inst.Recovered);
                Assert.True(DocManager.Inst.GetUndoState(out _));
                Assert.True(DocManager.Inst.GetRedoState(out _));

                // Make an uncommitted edit and decline recovery -> loads saved edit1 and clears uncommitted state.
                DocManager.Inst.ExecuteDocEdit(d => d with { Comment = "uncommitted" }, "test.uncommitted");
                await DocManager.Inst.FlushHistoryAsync();
                Assert.True(Formats.HasUncommittedHistory(ustxPath));

                Formats.LoadProject(new[] { ustxPath }, recoverUncommittedHistory: false);
                Assert.Equal("edit1", DocManager.Inst.ProjectDoc.Comment);
                Assert.False(DocManager.Inst.Recovered);
                Assert.False(Formats.HasUncommittedHistory(ustxPath));
            } finally {
                await DocManager.Inst.CloseProjectSessionAsync(discardUncommitted: true);
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(
                    MutableProjectBridge.FromMutable(Format.Ustx.Create())));
            }
        }

        [Fact]
        public async Task SaveAsClearsUndoRedoAndResetsSidecarLazily() {
            string pathA = Path.Combine(tempDir, "a.ustx");
            string pathB = Path.Combine(tempDir, "b.ustx");
            string historyB = ProjectWalFormat.GetHistoryPath(pathB);

            try {
                Format.Ustx.Save(pathA, MakeSampleProject(pathA, "a0"));
                Formats.LoadProject(new[] { pathA });
                DocManager.Inst.ExecuteDocEdit(d => d with { Comment = "a1" }, "test.a1");
                DocManager.Inst.ExecuteDocEdit(d => d with { Comment = "a2" }, "test.a2");
                await DocManager.Inst.FlushHistoryAsync();
                Assert.True(DocManager.Inst.GetUndoState(out _));

                // Save As to b.ustx clears undo/redo and removes/defers b.ustx.history.
                Assert.True(await DocManager.Inst.SaveProjectAsync(pathB));
                Assert.False(DocManager.Inst.GetUndoState(out _));
                Assert.False(DocManager.Inst.GetRedoState(out _));
                Assert.True(DocManager.Inst.ChangesSaved);
                Assert.False(Formats.HasUncommittedHistory(pathA));
                Assert.False(File.Exists(historyB));

                // Next edit on b.ustx creates a clean WAL anchored at b.ustx (root entry 0).
                DocManager.Inst.ExecuteDocEdit(d => d with { Comment = "b1" }, "test.b1");
                await DocManager.Inst.FlushHistoryAsync();
                var inspection = ProjectWalSession.InspectForUstx(pathB);
                Assert.Equal(WalValidationStatus.ValidNeedsRecovery, inspection.Status);
                long headId = inspection.Wal!.HeadEntryId;
                Assert.True(headId > 0);
                Assert.Equal(new long[] { headId }, inspection.Wal.UndoEntryIds);
                Assert.Equal(0, inspection.Wal.Entries[headId].ParentEntryId);
            } finally {
                await DocManager.Inst.CloseProjectSessionAsync(discardUncommitted: true);
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(
                    MutableProjectBridge.FromMutable(Format.Ustx.Create())));
            }
        }

        [Fact]
        public async Task TransientWriteFailureScrapsWalAndRecoversOnNextEdit() {
            using var lanes = WorkLanes.CreateForTest();
            string ustxPath = Path.Combine(tempDir, "locked.ustx");
            string historyPath = ProjectWalFormat.GetHistoryPath(ustxPath);

            var d0 = MakeSampleProject(ustxPath, "v0");
            var (_, hash0) = Format.Ustx.SaveAndHash(ustxPath, d0);

            var session = ProjectWalSession.CreateFresh(lanes.Save, d0, ustxPath, hash0);
            var d1 = d0 with { Comment = "v1" };
            var d2 = d0 with { Comment = "v2" };
            var d3 = d0 with { Comment = "v3" };

            session.RecordEntry(1, 0, "edit.1", d1);
            await session.FlushAsync();
            Assert.True(File.Exists(historyPath));

            // Hold an exclusive lock on the sidecar to force a mid-session write failure.
            using (new FileStream(historyPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
                session.RecordEntry(2, 1, "edit.2", d2);
                await session.FlushAsync();
            }

            // Once unlocked, the next edit scraps/replaces the WAL with a clean root snapshot at entry 3.
            session.RecordEntry(3, 2, "edit.3", d3);
            await session.FlushAsync();

            var inspection = ProjectWalSession.InspectForUstx(ustxPath);
            Assert.Equal(WalValidationStatus.ValidNeedsRecovery, inspection.Status);
            Assert.Equal(3, inspection.Wal!.HeadEntryId);
            Assert.False(inspection.Wal.HadTrailingCorruption);
            Assert.Contains("v3", inspection.Wal.ReconstructYaml(3));

            await session.CloseAsync(discardUncommitted: false);
        }
    }
}
