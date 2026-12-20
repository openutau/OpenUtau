using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Execution;
using Serilog;

namespace OpenUtau.Core.Doc {
    public enum WalValidationStatus {
        None,
        ValidClean,
        ValidNeedsRecovery,
        ValidCrashAfterSave,
        Stale,
        Corrupt,
    }

    public sealed record WalInspectionResult(
        WalValidationStatus Status,
        string HistoryPath,
        WalReadResult? Wal,
        byte[]? DiskSha256 = null);

    /// <summary>
    /// Manages the append-only <c>.ustx.history</c> session file for the active project.
    /// All serialization and disk I/O run sequentially on <see cref="WorkLaneId.Save"/>,
    /// keeping UI-thread edits non-blocking while providing crash durability and undo/redo recovery.
    /// </summary>
    public sealed class ProjectWalSession {
        public const int DefaultKeyframeInterval = 32;
        public const long DefaultCompactionBytes = 16L * 1024 * 1024; // 16 MB

        private static readonly StringComparison PathComparison =
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        private readonly IWorkLane saveLane;
        private readonly Func<int> undoLimitProvider;
        private readonly int keyframeInterval;
        private readonly long compactionBytes;
        private readonly Action<ProjectWalSession, string>? onRecoveryTargetChanged;

        private readonly object queueLock = new();
        private Task pendingWork = Task.CompletedTask;
        private bool closed;

        // State owned exclusively by the serialized saveLane tasks once started
        // (paths read cross-thread via Volatile).
        private Guid projectId;
        private string ustxPath;
        private string historyPath;
        private int isUntitledFlag;
        private ProjectDoc initialDoc;
        private byte[]? initialBaseBytes;
        private byte[]? initialDiskHash;
        private long initialEntryId;
        private bool fileInitialized;
        private bool scrapped;
        private bool hadPriorCheckpoint;
        private long lastCheckpointEntryId;
        private byte[]? lastCheckpointHash;
        private long currentHeadEntryId;
        private long lastWrittenEntryId;
        private byte[]? lastWrittenBytes;
        private int entriesSinceKeyframe;
        private int totalEntryCount;
        private long lastCompactedFileBytes;
        private int entriesSinceCompaction;
        private long pendingTruncateLength = -1;
        private HashSet<long> knownEntryIds = new();

        public string HistoryPath => Volatile.Read(ref historyPath);
        public string UstxPath => Volatile.Read(ref ustxPath);
        public bool IsUntitled => Volatile.Read(ref isUntitledFlag) != 0;
        public string RecoveryTarget => IsUntitled ? HistoryPath : UstxPath;

        private ProjectWalSession(
            IWorkLane saveLane,
            ProjectDoc initialDoc,
            string ustxPath,
            string historyPath,
            bool isUntitled,
            byte[]? initialDiskHash,
            Action<ProjectWalSession, string>? onRecoveryTargetChanged,
            Func<int>? undoLimitProvider,
            int keyframeInterval,
            long compactionBytes) {
            this.saveLane = saveLane;
            this.initialDoc = initialDoc;
            projectId = initialDoc.Id;
            this.ustxPath = ustxPath;
            this.historyPath = historyPath;
            isUntitledFlag = isUntitled ? 1 : 0;
            this.initialDiskHash = initialDiskHash;
            this.onRecoveryTargetChanged = onRecoveryTargetChanged;
            this.undoLimitProvider = undoLimitProvider ?? (() => Math.Max(1, Util.Preferences.Default.UndoLimit));
            this.keyframeInterval = Math.Max(1, keyframeInterval);
            this.compactionBytes = Math.Max(64 * 1024, compactionBytes);
        }

        public static string GetUntitledHistoryPath(Guid projectId) {
            Directory.CreateDirectory(PathManager.Inst.BackupsPath);
            string idStr = projectId == Guid.Empty ? Guid.NewGuid().ToString("N") : projectId.ToString("N");
            return Path.Combine(PathManager.Inst.BackupsPath, $"Untitled-{idStr}.ustx{ProjectWalFormat.FileSuffix}");
        }

        public static ProjectWalSession CreateFresh(
            IWorkLane saveLane,
            ProjectDoc initialDoc,
            string? ustxPath,
            byte[]? baseDiskHash = null,
            Action<ProjectWalSession, string>? onRecoveryTargetChanged = null,
            Func<int>? undoLimitProvider = null,
            int keyframeInterval = DefaultKeyframeInterval,
            long compactionBytes = DefaultCompactionBytes) {
            bool untitled = string.IsNullOrEmpty(ustxPath);
            string resolvedUstx = untitled ? string.Empty : ustxPath!;
            string resolvedHistory = untitled
                ? GetUntitledHistoryPath(initialDoc.Id)
                : ProjectWalFormat.GetHistoryPath(resolvedUstx);

            return new ProjectWalSession(
                saveLane,
                initialDoc,
                resolvedUstx,
                resolvedHistory,
                untitled,
                baseDiskHash,
                onRecoveryTargetChanged,
                undoLimitProvider,
                keyframeInterval,
                compactionBytes);
        }

        public static ProjectWalSession AttachExisting(
            IWorkLane saveLane,
            ProjectDoc currentDoc,
            string? ustxPath,
            string historyPath,
            WalReadResult wal,
            Action<ProjectWalSession, string>? onRecoveryTargetChanged = null,
            Func<int>? undoLimitProvider = null,
            int keyframeInterval = DefaultKeyframeInterval,
            long compactionBytes = DefaultCompactionBytes) {
            bool untitled = string.IsNullOrEmpty(ustxPath);
            var session = new ProjectWalSession(
                saveLane,
                currentDoc,
                ustxPath ?? string.Empty,
                historyPath,
                untitled,
                wal.Header.BaseUstxSha256,
                onRecoveryTargetChanged,
                undoLimitProvider,
                keyframeInterval,
                compactionBytes) {
                fileInitialized = true,
                hadPriorCheckpoint = wal.LastCheckpoint != null,
                lastCheckpointEntryId = wal.LastCheckpoint?.SavedEntryId ?? 0,
                lastCheckpointHash = wal.LastCheckpoint?.UstxSha256,
                currentHeadEntryId = wal.HeadEntryId,
                lastWrittenEntryId = wal.HeadEntryId,
                // Avoid reconstructing deltas synchronously on the UI thread during normal open;
                // the first edit on saveLane will write a fresh keyframe cleanly.
                lastWrittenBytes = null,
                entriesSinceKeyframe = CountStepsSinceKeyframe(wal, wal.HeadEntryId),
                totalEntryCount = wal.Entries.Count,
                pendingTruncateLength = wal.HadTrailingCorruption ? wal.ValidFileLength : -1,
                knownEntryIds = new HashSet<long>(wal.Entries.Keys),
            };
            return session;
        }

        public static WalInspectionResult InspectForUstx(string ustxPath) {
            if (string.IsNullOrEmpty(ustxPath) || !File.Exists(ustxPath)) {
                return new WalInspectionResult(WalValidationStatus.None, string.Empty, null);
            }
            string historyPath = ProjectWalFormat.GetHistoryPath(ustxPath);
            if (!File.Exists(historyPath)) {
                return new WalInspectionResult(WalValidationStatus.None, historyPath, null);
            }
            WalReadResult? wal;
            try {
                wal = ProjectWalFormat.TryReadFile(historyPath);
            } catch (Exception e) {
                Log.Warning(e, "Failed to read history file {HistoryPath}.", historyPath);
                return new WalInspectionResult(WalValidationStatus.Corrupt, historyPath, null);
            }
            if (wal == null || wal.Entries.Count == 0 || !wal.Entries.ContainsKey(wal.HeadEntryId)) {
                return new WalInspectionResult(WalValidationStatus.Corrupt, historyPath, wal);
            }
            try {
                byte[] diskHash = ProjectWalFormat.ComputeFileSha256(ustxPath);
                if (wal.MatchesDiskHash(diskHash)) {
                    var status = wal.HasUncommittedChanges
                        ? WalValidationStatus.ValidNeedsRecovery
                        : WalValidationStatus.ValidClean;
                    return new WalInspectionResult(status, historyPath, wal, diskHash);
                }
                if (wal.MatchesHeadBytesHash(diskHash)) {
                    return new WalInspectionResult(WalValidationStatus.ValidCrashAfterSave, historyPath, wal, diskHash);
                }
                return new WalInspectionResult(WalValidationStatus.Stale, historyPath, wal, diskHash);
            } catch (Exception e) {
                Log.Warning(e, "Failed to validate history file {HistoryPath} against {UstxPath}.", historyPath, ustxPath);
                return new WalInspectionResult(WalValidationStatus.Corrupt, historyPath, wal);
            }
        }

        public static void DiscardUncommittedOnDisk(IWorkLane saveLane, string historyPath, WalReadResult wal) {
            saveLane.RunAsync(_ => {
                if (wal.LastCheckpoint != null) {
                    long checkpointId = wal.LastCheckpoint.SavedEntryId;
                    using var fs = new FileStream(historyPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                    if (wal.HadTrailingCorruption && wal.ValidFileLength < fs.Length) {
                        fs.SetLength(wal.ValidFileLength);
                    }
                    fs.Seek(0, SeekOrigin.End);
                    ProjectWalFormat.WriteMoveHeadFrame(fs, checkpointId, DateTime.UtcNow.Ticks, discardRedo: true);
                    fs.Flush(flushToDisk: false);
                } else {
                    TryDeleteFile(historyPath);
                }
                return ValueTask.CompletedTask;
            }).AsTask().GetAwaiter().GetResult();
        }

        public void RecordEntry(long entryId, long parentEntryId, string? nameKey, ProjectDoc afterDoc) {
            ArgumentNullException.ThrowIfNull(afterDoc);
            long ticks = DateTime.UtcNow.Ticks;
            Enqueue(() => {
                if (!fileInitialized && scrapped) {
                    ReinitializeAfterScrap(entryId, afterDoc, ticks);
                    onRecoveryTargetChanged?.Invoke(this, RecoveryTarget);
                    return;
                }
                EnsureInitialized();
                byte[] nextBytes = SerializeDocUtf8(afterDoc, ustxPath);
                using var fs = OpenForAppend();
                bool writeSnapshot = lastWrittenBytes == null || entriesSinceKeyframe >= keyframeInterval;
                if (!writeSnapshot) {
                    byte[] delta = ByteDelta.Compute(lastWrittenBytes!, nextBytes);
                    if (delta.Length > nextBytes.Length / 2) {
                        writeSnapshot = true;
                    } else {
                        ProjectWalFormat.WriteDeltaFrame(
                            fs, entryId, parentEntryId, lastWrittenEntryId, ticks, nameKey, delta);
                        entriesSinceKeyframe++;
                    }
                }
                if (writeSnapshot) {
                    ProjectWalFormat.WriteSnapshotFrame(fs, entryId, parentEntryId, ticks, nameKey, nextBytes);
                    entriesSinceKeyframe = 0;
                }
                fs.Flush(flushToDisk: false);
                lastWrittenBytes = nextBytes;
                lastWrittenEntryId = entryId;
                currentHeadEntryId = entryId;
                knownEntryIds.Add(entryId);
                totalEntryCount++;
                entriesSinceCompaction++;
                onRecoveryTargetChanged?.Invoke(this, RecoveryTarget);
            });
        }

        public void RecordMoveHead(long targetEntryId, ProjectDoc? restoredDoc = null) {
            long ticks = DateTime.UtcNow.Ticks;
            Enqueue(() => {
                if (!fileInitialized) {
                    return;
                }
                using var fs = OpenForAppend();
                if (knownEntryIds.Contains(targetEntryId)) {
                    ProjectWalFormat.WriteMoveHeadFrame(fs, targetEntryId, ticks);
                } else if (restoredDoc != null) {
                    // Undo crossed back before a post-scrap re-anchor: record a Snapshot for targetEntryId.
                    byte[] bytes = SerializeDocUtf8(restoredDoc, ustxPath);
                    ProjectWalFormat.WriteSnapshotFrame(fs, targetEntryId, parentEntryId: targetEntryId, ticks, nameKey: null, bytes);
                    knownEntryIds.Add(targetEntryId);
                    lastWrittenBytes = bytes;
                    lastWrittenEntryId = targetEntryId;
                    entriesSinceKeyframe = 0;
                    totalEntryCount++;
                    entriesSinceCompaction++;
                } else {
                    return;
                }
                fs.Flush(flushToDisk: false);
                currentHeadEntryId = targetEntryId;
                if (currentHeadEntryId != lastCheckpointEntryId || (!hadPriorCheckpoint && currentHeadEntryId != 0)) {
                    onRecoveryTargetChanged?.Invoke(this, RecoveryTarget);
                }
            });
        }

        /// <summary>
        /// Atomically saves <paramref name="docToSave"/> to <paramref name="targetUstxPath"/> and
        /// records the matching WAL checkpoint (or Save As rebase) in a single serialized
        /// <see cref="WorkLaneId.Save"/> step so no edit can interleave between them.
        /// Throws if saving the <c>.ustx</c> fails.
        /// </summary>
        public Task<(byte[] Utf8Bytes, byte[] Sha256)> SaveAndCheckpointAsync(
            long savedEntryId,
            string targetUstxPath,
            ProjectDoc docToSave) {
            long ticks = DateTime.UtcNow.Ticks;
            var tcs = new TaskCompletionSource<(byte[] Utf8Bytes, byte[] Sha256)>(TaskCreationOptions.RunContinuationsAsynchronously);
            EnqueueAsync(() => {
                (byte[] Utf8Bytes, byte[] Sha256) result;
                try {
                    result = Format.Ustx.SaveAndHash(targetUstxPath, docToSave);
                } catch (Exception ex) {
                    tcs.TrySetException(ex);
                    return;
                }
                try {
                    RecordSaveCore(savedEntryId, targetUstxPath, result.Utf8Bytes, result.Sha256, ticks);
                } catch (Exception ex) {
                    Log.Warning(ex, "Saved .ustx succeeded, but recording history checkpoint failed for {Path}; scrapping history file.", targetUstxPath);
                    ScrapHistoryFile();
                }
                tcs.TrySetResult(result);
            });
            return tcs.Task;
        }

        public Task RecordSaveAsync(
            long savedEntryId,
            string targetUstxPath,
            byte[] savedYamlBytes,
            byte[] savedSha256) {
            long ticks = DateTime.UtcNow.Ticks;
            return EnqueueAsync(() => RecordSaveCore(savedEntryId, targetUstxPath, savedYamlBytes, savedSha256, ticks));
        }

        private void RecordSaveCore(
            long savedEntryId,
            string targetUstxPath,
            byte[] savedYamlBytes,
            byte[] savedSha256,
            long ticks) {
            bool untitled = IsUntitled;
            bool pathChanged = untitled
                || !string.Equals(
                    Path.GetFullPath(targetUstxPath),
                    Path.GetFullPath(ustxPath),
                    PathComparison);

            if (pathChanged) {
                HandleSaveAs(savedEntryId, targetUstxPath, savedYamlBytes, savedSha256, ticks);
                return;
            }

            if (!fileInitialized) {
                initialEntryId = savedEntryId;
                initialDiskHash = savedSha256;
                initialBaseBytes = savedYamlBytes;
                lastCheckpointEntryId = savedEntryId;
                lastCheckpointHash = savedSha256;
                scrapped = false;
                return;
            }

            if (lastCheckpointEntryId == savedEntryId
                && lastCheckpointHash != null
                && lastCheckpointHash.AsSpan().SequenceEqual(savedSha256)) {
                // Already checkpointed at this exact state (e.g. Save -> Save -> Save).
                return;
            }

            using (var fs = OpenForAppend()) {
                ProjectWalFormat.WriteCheckpointFrame(fs, savedEntryId, savedSha256, ticks);
                fs.Flush(flushToDisk: false);
            }
            hadPriorCheckpoint = true;
            lastCheckpointEntryId = savedEntryId;
            lastCheckpointHash = savedSha256;

            TryCompactIfNeeded(savedEntryId, savedSha256, ticks);
        }

        /// <summary>
        /// Repairs a WAL where a crash occurred right after writing <c>.ustx</c> and before
        /// the Checkpoint frame landed.
        /// </summary>
        public Task RecordRecoveredCheckpointAsync(long savedEntryId, byte[] ustxSha256) {
            long ticks = DateTime.UtcNow.Ticks;
            return EnqueueAsync(() => {
                if (!fileInitialized) {
                    return;
                }
                using var fs = OpenForAppend();
                ProjectWalFormat.WriteCheckpointFrame(fs, savedEntryId, ustxSha256, ticks);
                fs.Flush(flushToDisk: false);
                hadPriorCheckpoint = true;
                lastCheckpointEntryId = savedEntryId;
                lastCheckpointHash = ustxSha256;
            });
        }

        /// <summary>
        /// Closes the session cleanly. When <paramref name="discardUncommitted"/> is true
        /// (e.g., user chose "Don't Save" on exit or switched projects without saving), rolls
        /// back the uncommitted head so reopening the project later does not trigger a false
        /// crash recovery prompt.
        /// </summary>
        public Task CloseAsync(bool discardUncommitted) {
            long ticks = DateTime.UtcNow.Ticks;
            Task work;
            lock (queueLock) {
                if (closed) {
                    return pendingWork;
                }
                closed = true;
                work = EnqueueCoreLocked(() => {
                    if (!fileInitialized) {
                        return;
                    }
                    // Any clean close of an untitled project deletes its temporary history file
                    // (otherwise undoing back to E0 and closing would orphan it in Backups/).
                    if (IsUntitled) {
                        TryDeleteFile(historyPath);
                        fileInitialized = false;
                        return;
                    }
                    if (discardUncommitted) {
                        if (!hadPriorCheckpoint) {
                            TryDeleteFile(historyPath);
                            fileInitialized = false;
                            return;
                        }
                        if (currentHeadEntryId != lastCheckpointEntryId) {
                            using var fs = OpenForAppend();
                            ProjectWalFormat.WriteMoveHeadFrame(fs, lastCheckpointEntryId, ticks, discardRedo: true);
                            fs.Flush(flushToDisk: false);
                            currentHeadEntryId = lastCheckpointEntryId;
                        }
                    }
                });
            }
            return work;
        }

        public Task FlushAsync() {
            lock (queueLock) {
                return pendingWork;
            }
        }

        private void HandleSaveAs(
            long savedEntryId,
            string targetUstxPath,
            byte[] savedYamlBytes,
            byte[] savedSha256,
            long ticks) {
            // Cleanly close out the previous sidecar so the old project won't show a false crash prompt.
            if (fileInitialized) {
                if (IsUntitled || !hadPriorCheckpoint) {
                    TryDeleteFile(historyPath);
                } else if (currentHeadEntryId != lastCheckpointEntryId) {
                    using var oldFs = OpenForAppend();
                    ProjectWalFormat.WriteMoveHeadFrame(oldFs, lastCheckpointEntryId, ticks, discardRedo: true);
                    oldFs.Flush(flushToDisk: false);
                }
            }

            string newHistoryPath = ProjectWalFormat.GetHistoryPath(targetUstxPath);
            Volatile.Write(ref ustxPath, targetUstxPath);
            Volatile.Write(ref historyPath, newHistoryPath);
            Volatile.Write(ref isUntitledFlag, 0);

            // Save As clears history; remove any stale sidecar at the target path and start lazily.
            TryDeleteFile(newHistoryPath);
            initialEntryId = 0;
            initialDiskHash = savedSha256;
            initialBaseBytes = savedYamlBytes;
            fileInitialized = false;
            scrapped = false;
            hadPriorCheckpoint = false;
            lastCheckpointEntryId = 0;
            lastCheckpointHash = savedSha256;
            currentHeadEntryId = 0;
            lastWrittenEntryId = 0;
            lastWrittenBytes = null;
            entriesSinceKeyframe = 0;
            totalEntryCount = 0;
            entriesSinceCompaction = 0;
            lastCompactedFileBytes = 0;
            pendingTruncateLength = -1;
            knownEntryIds.Clear();
        }

        private void TryCompactIfNeeded(long savedEntryId, byte[] savedSha256, long ticks) {
            try {
                var fi = new FileInfo(historyPath);
                int undoLimit = Math.Max(1, undoLimitProvider());
                int entryThreshold = Math.Max(200, undoLimit * 2);
                long sizeTrigger = Math.Max(compactionBytes, lastCompactedFileBytes * 2);
                bool sizeExceeded = fi.Exists && fi.Length > sizeTrigger && entriesSinceCompaction > 0;
                bool entriesExceeded = totalEntryCount > entryThreshold && entriesSinceCompaction > 0;
                if (!fi.Exists || (!sizeExceeded && !entriesExceeded)) {
                    return;
                }

                var wal = ProjectWalFormat.TryReadFile(historyPath);
                if (wal == null || wal.Entries.Count == 0 || !wal.Entries.ContainsKey(wal.HeadEntryId)) {
                    return;
                }
                // Never drop the saved checkpoint entry if a concurrent edit branched away from it.
                if (wal.HeadEntryId != savedEntryId) {
                    return;
                }

                // Keep up to undoLimit undo entries + active redo entries.
                var undoIds = wal.UndoEntryIds;
                int skip = Math.Max(0, undoIds.Count - undoLimit);
                var keptUndoIds = undoIds.Skip(skip).ToList();
                var keptRedoIds = wal.RedoEntryIds.ToList();

                long rootEntryId = keptUndoIds.Count > 0
                    ? wal.Entries[keptUndoIds[0]].ParentEntryId
                    : wal.HeadEntryId;
                if (!wal.Entries.ContainsKey(rootEntryId)) {
                    rootEntryId = wal.HeadEntryId;
                }

                string tmpPath = $"{historyPath}.{Guid.NewGuid():N}.tmp";
                try {
                    byte[] rootBytes = wal.ReconstructBytes(rootEntryId);
                    byte[] prevBytes = rootBytes;
                    long prevId = rootEntryId;
                    int sinceKeyframe = 0;
                    int count = 1;

                    using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None)) {
                        ProjectWalFormat.WriteHeader(fs, projectId, savedSha256);
                        ProjectWalFormat.WriteSnapshotFrame(
                            fs, rootEntryId, parentEntryId: rootEntryId,
                            wal.Entries[rootEntryId].TimestampUtcTicks, nameKey: null, rootBytes);

                        void WriteKeptEntry(long id) {
                            var rec = wal.Entries[id];
                            byte[] bytes = wal.ReconstructBytes(id);
                            bool snap = sinceKeyframe >= keyframeInterval;
                            if (!snap) {
                                byte[] delta = ByteDelta.Compute(prevBytes, bytes);
                                if (delta.Length > bytes.Length / 2) {
                                    snap = true;
                                } else {
                                    ProjectWalFormat.WriteDeltaFrame(
                                        fs, rec.EntryId, rec.ParentEntryId, prevId,
                                        rec.TimestampUtcTicks, rec.NameKey, delta);
                                    sinceKeyframe++;
                                }
                            }
                            if (snap) {
                                ProjectWalFormat.WriteSnapshotFrame(
                                    fs, rec.EntryId, rec.ParentEntryId,
                                    rec.TimestampUtcTicks, rec.NameKey, bytes);
                                sinceKeyframe = 0;
                            }
                            prevBytes = bytes;
                            prevId = id;
                            count++;
                        }

                        foreach (long id in keptUndoIds) {
                            WriteKeptEntry(id);
                        }
                        foreach (long id in keptRedoIds) {
                            WriteKeptEntry(id);
                        }
                        // Restore head position if redo entries were written after head.
                        if (keptRedoIds.Count > 0) {
                            for (int i = keptRedoIds.Count - 1; i >= 0; i--) {
                                long target = i == 0 ? wal.HeadEntryId : keptRedoIds[i - 1];
                                ProjectWalFormat.WriteMoveHeadFrame(fs, target, ticks);
                            }
                        }
                        ProjectWalFormat.WriteCheckpointFrame(fs, savedEntryId, savedSha256, ticks);
                        fs.Flush(flushToDisk: false);
                    }

                    File.Move(tmpPath, historyPath, overwrite: true);
                    lastWrittenBytes = prevBytes;
                    lastWrittenEntryId = prevId;
                    entriesSinceKeyframe = sinceKeyframe;
                    totalEntryCount = count;
                    entriesSinceCompaction = 0;
                    lastCompactedFileBytes = new FileInfo(historyPath).Length;
                    pendingTruncateLength = -1;
                    knownEntryIds = new HashSet<long>(keptUndoIds.Concat(keptRedoIds)) { rootEntryId };
                    Log.Information("Compacted history file {HistoryPath} ({Entries} entries).", historyPath, count);
                } finally {
                    TryDeleteFile(tmpPath);
                }
            } catch (Exception e) {
                Log.Warning(e, "Failed to compact history file {HistoryPath}.", historyPath);
            }
        }

        private void EnsureInitialized() {
            if (fileInitialized) {
                return;
            }
            string? dir = Path.GetDirectoryName(historyPath);
            if (!string.IsNullOrEmpty(dir)) {
                Directory.CreateDirectory(dir);
            }
            byte[] baseBytes = initialBaseBytes ?? SerializeDocUtf8(initialDoc, ustxPath);
            byte[] headerHash = initialDiskHash ?? (IsUntitled
                ? new byte[32]
                : (File.Exists(ustxPath) ? ProjectWalFormat.ComputeFileSha256(ustxPath) : ProjectWalFormat.ComputeSha256(baseBytes)));

            long rootId = initialEntryId;
            long ticks = DateTime.UtcNow.Ticks;
            using (var fs = new FileStream(historyPath, FileMode.Create, FileAccess.Write, FileShare.Read)) {
                ProjectWalFormat.WriteHeader(fs, projectId, headerHash);
                ProjectWalFormat.WriteSnapshotFrame(fs, entryId: rootId, parentEntryId: rootId, ticks, nameKey: null, baseBytes);
                if (rootId != 0) {
                    ProjectWalFormat.WriteCheckpointFrame(fs, rootId, headerHash, ticks);
                }
                fs.Flush(flushToDisk: false);
            }
            fileInitialized = true;
            hadPriorCheckpoint = rootId != 0;
            lastCheckpointEntryId = rootId;
            if (rootId != 0) {
                lastCheckpointHash = headerHash;
            }
            lastWrittenBytes = baseBytes;
            lastWrittenEntryId = rootId;
            currentHeadEntryId = rootId;
            entriesSinceKeyframe = 0;
            totalEntryCount = 1;
            knownEntryIds = new HashSet<long> { rootId };
        }

        private void ReinitializeAfterScrap(long entryId, ProjectDoc afterDoc, long ticks) {
            string? dir = Path.GetDirectoryName(historyPath);
            if (!string.IsNullOrEmpty(dir)) {
                Directory.CreateDirectory(dir);
            }
            byte[] nextBytes = SerializeDocUtf8(afterDoc, ustxPath);
            byte[] headerHash = IsUntitled
                ? new byte[32]
                : (File.Exists(ustxPath)
                    ? ProjectWalFormat.ComputeFileSha256(ustxPath)
                    : (initialDiskHash ?? ProjectWalFormat.ComputeSha256(nextBytes)));

            string tmpPath = $"{historyPath}.{Guid.NewGuid():N}.tmp";
            try {
                using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None)) {
                    ProjectWalFormat.WriteHeader(fs, projectId, headerHash);
                    ProjectWalFormat.WriteSnapshotFrame(fs, entryId, parentEntryId: entryId, ticks, nameKey: null, nextBytes);
                    fs.Flush(flushToDisk: false);
                }
                File.Move(tmpPath, historyPath, overwrite: true);
            } finally {
                TryDeleteFile(tmpPath);
            }

            fileInitialized = true;
            scrapped = false;
            hadPriorCheckpoint = false;
            lastCheckpointEntryId = 0;
            lastCheckpointHash = null;
            currentHeadEntryId = entryId;
            lastWrittenEntryId = entryId;
            lastWrittenBytes = nextBytes;
            entriesSinceKeyframe = 0;
            totalEntryCount = 1;
            entriesSinceCompaction = 0;
            lastCompactedFileBytes = 0;
            pendingTruncateLength = -1;
            knownEntryIds = new HashSet<long> { entryId };
        }

        private void ScrapHistoryFile() {
            TryDeleteFile(historyPath);
            fileInitialized = false;
            scrapped = true;
            hadPriorCheckpoint = false;
            lastCheckpointEntryId = 0;
            lastCheckpointHash = null;
            currentHeadEntryId = 0;
            lastWrittenEntryId = 0;
            lastWrittenBytes = null;
            entriesSinceKeyframe = 0;
            totalEntryCount = 0;
            entriesSinceCompaction = 0;
            lastCompactedFileBytes = 0;
            pendingTruncateLength = -1;
            knownEntryIds.Clear();
        }

        private FileStream OpenForAppend() {
            var fs = new FileStream(historyPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            if (pendingTruncateLength >= 0 && pendingTruncateLength < fs.Length) {
                fs.SetLength(pendingTruncateLength);
            }
            pendingTruncateLength = -1;
            fs.Seek(0, SeekOrigin.End);
            return fs;
        }

        private void Enqueue(Action work) {
            lock (queueLock) {
                if (closed) {
                    return;
                }
                EnqueueCoreLocked(work);
            }
        }

        private Task EnqueueAsync(Action work) {
            lock (queueLock) {
                if (closed) {
                    return pendingWork;
                }
                return EnqueueCoreLocked(work);
            }
        }

        private Task EnqueueCoreLocked(Action work) {
            Task prev = pendingWork;
            pendingWork = RunAfterAsync(prev, work);
            return pendingWork;
        }

        private async Task RunAfterAsync(Task previous, Action work) {
            try {
                await previous.ConfigureAwait(false);
            } catch {
                // Keep queue alive even if an earlier disk write failed.
            }
            try {
                await saveLane.RunAsync(_ => {
                    try {
                        work();
                    } catch (Exception e) {
                        Log.Warning(e, "Project history write failed for {HistoryPath}; scrapping history file.", historyPath);
                        ScrapHistoryFile();
                    }
                    return ValueTask.CompletedTask;
                }).ConfigureAwait(false);
            } catch (Exception e) {
                Log.Warning(e, "Project history task failed for {HistoryPath}.", historyPath);
            }
        }

        private static byte[] SerializeDocUtf8(ProjectDoc doc, string filePath) {
            string yaml = Format.Ustx.Serialize(doc, filePath);
            return Encoding.UTF8.GetBytes(yaml);
        }

        private static int CountStepsSinceKeyframe(WalReadResult wal, long entryId) {
            int steps = 0;
            long cursor = entryId;
            var visited = new HashSet<long>();
            while (wal.Entries.TryGetValue(cursor, out var rec) && visited.Add(cursor)) {
                if (rec.FrameType == WalFrameType.Snapshot) {
                    break;
                }
                steps++;
                cursor = rec.BaseEntryId;
            }
            return steps;
        }

        private static void TryDeleteFile(string path) {
            try {
                if (!string.IsNullOrEmpty(path) && File.Exists(path)) {
                    File.Delete(path);
                }
            } catch (Exception e) {
                Log.Warning(e, "Failed to delete temporary/history file {Path}.", path);
            }
        }
    }
}
