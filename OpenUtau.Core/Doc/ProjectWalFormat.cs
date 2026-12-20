using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace OpenUtau.Core.Doc {
    public enum WalFrameType : byte {
        Snapshot = 1,
        Delta = 2,
        MoveHead = 3,
        Checkpoint = 4,
    }

    public sealed record WalHeader(
        ushort FormatVersion,
        ushort Flags,
        Guid ProjectId,
        byte[] BaseUstxSha256);

    public sealed record WalEntryRecord(
        long EntryId,
        long ParentEntryId,
        long BaseEntryId,
        long TimestampUtcTicks,
        string? NameKey,
        WalFrameType FrameType,
        bool IsCompressed,
        byte[] RawPayload);

    public sealed record WalCheckpointRecord(
        long SavedEntryId,
        byte[] UstxSha256,
        long TimestampUtcTicks);

    public sealed class WalReadResult {
        public WalHeader Header { get; }
        public long ValidFileLength { get; }
        public bool HadTrailingCorruption { get; }
        public IReadOnlyDictionary<long, WalEntryRecord> Entries { get; }
        public long HeadEntryId { get; }
        public long MaxEntryId { get; }
        public WalCheckpointRecord? LastCheckpoint { get; }
        public IReadOnlyList<long> UndoEntryIds { get; }
        public IReadOnlyList<long> RedoEntryIds { get; }

        private readonly Dictionary<long, byte[]> reconstructedCache = new();
        private readonly object cacheLock = new();

        public WalReadResult(
            WalHeader header,
            long validFileLength,
            bool hadTrailingCorruption,
            Dictionary<long, WalEntryRecord> entries,
            long headEntryId,
            long maxEntryId,
            WalCheckpointRecord? lastCheckpoint,
            List<long> undoEntryIds,
            List<long> redoEntryIds) {
            Header = header;
            ValidFileLength = validFileLength;
            HadTrailingCorruption = hadTrailingCorruption;
            Entries = entries;
            HeadEntryId = headEntryId;
            MaxEntryId = maxEntryId;
            LastCheckpoint = lastCheckpoint;
            UndoEntryIds = undoEntryIds;
            RedoEntryIds = redoEntryIds;
        }

        public bool HasUncommittedChanges {
            get {
                long committedId = LastCheckpoint?.SavedEntryId ?? 0;
                return HeadEntryId != committedId && Entries.ContainsKey(HeadEntryId);
            }
        }

        public byte[] ExpectedDiskHash => LastCheckpoint?.UstxSha256 ?? Header.BaseUstxSha256;

        /// <summary>
        /// Reconstructs the UTF-8 .ustx YAML bytes for <paramref name="entryId"/> by walking back
        /// to the nearest Snapshot keyframe and applying intervening ByteDelta frames forward.
        /// </summary>
        public byte[] ReconstructBytes(long entryId) {
            lock (cacheLock) {
                if (reconstructedCache.TryGetValue(entryId, out var cached)) {
                    return cached;
                }
                var chain = new Stack<WalEntryRecord>();
                var visited = new HashSet<long>();
                long cursor = entryId;
                byte[]? baseBytes = null;

                while (true) {
                    if (reconstructedCache.TryGetValue(cursor, out var hit)) {
                        baseBytes = hit;
                        break;
                    }
                    if (!visited.Add(cursor) || !Entries.TryGetValue(cursor, out var record)) {
                        throw new InvalidDataException($"Missing or cyclic WAL entry {cursor}.");
                    }
                    if (record.FrameType == WalFrameType.Snapshot) {
                        baseBytes = ProjectWalFormat.DecompressIfNeeded(record.RawPayload, record.IsCompressed);
                        reconstructedCache[record.EntryId] = baseBytes;
                        break;
                    }
                    chain.Push(record);
                    cursor = record.BaseEntryId;
                }

                byte[] current = baseBytes!;
                while (chain.Count > 0) {
                    var step = chain.Pop();
                    byte[] deltaBytes = ProjectWalFormat.DecompressIfNeeded(step.RawPayload, step.IsCompressed);
                    current = ByteDelta.Apply(current, deltaBytes);
                    reconstructedCache[step.EntryId] = current;
                }
                return current;
            }
        }

        public string ReconstructYaml(long entryId) {
            return Encoding.UTF8.GetString(ReconstructBytes(entryId));
        }

        public bool MatchesDiskHash(ReadOnlySpan<byte> diskSha256) {
            return ExpectedDiskHash.AsSpan().SequenceEqual(diskSha256);
        }

        /// <summary>
        /// Checks whether a crash happened right after writing .ustx atomically and before the
        /// Checkpoint frame landed in the WAL.
        /// </summary>
        public bool MatchesHeadBytesHash(ReadOnlySpan<byte> diskSha256) {
            if (!Entries.ContainsKey(HeadEntryId)) {
                return false;
            }
            byte[] headHash = SHA256.HashData(ReconstructBytes(HeadEntryId));
            return headHash.AsSpan().SequenceEqual(diskSha256);
        }
    }

    /// <summary>
    /// Binary append-only format for OpenUtau session history files (<c>.ustx.history</c>).
    /// Every frame is length-prefixed and IEEE CRC32 verified so truncated or corrupt trailing
    /// frames left by a hard crash are discarded cleanly on replay.
    /// </summary>
    public static class ProjectWalFormat {
        public const string FileSuffix = ".history";
        public const ushort CurrentVersion = 1;
        public const int HeaderSize = 8 + 2 + 2 + 16 + 32; // 60 bytes
        private const int FrameHeaderSize = 1 + 1 + 4 + 4; // 10 bytes
        private const byte FlagCompressed = 0x01;
        private const byte FlagDiscardRedo = 0x02;
        private const int MaxPayloadBytes = 128 * 1024 * 1024; // 128 MB compressed sanity cap
        private const int MaxUncompressedBytes = 256 * 1024 * 1024; // 256 MB uncompressed sanity cap

        private static ReadOnlySpan<byte> Magic => "OUHIST01"u8;

        private static readonly uint[] CrcTable = BuildCrcTable();

        private static uint[] BuildCrcTable() {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++) {
                uint c = i;
                for (int k = 0; k < 8; k++) {
                    c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
                }
                table[i] = c;
            }
            return table;
        }

        public static string GetHistoryPath(string ustxPath) {
            return ustxPath + FileSuffix;
        }

        public static byte[] ComputeSha256(ReadOnlySpan<byte> data) {
            return SHA256.HashData(data);
        }

        public static byte[] ComputeFileSha256(string filePath) {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return SHA256.HashData(fs);
        }

        public static void WriteHeader(Stream stream, Guid projectId, ReadOnlySpan<byte> baseUstxSha256) {
            Span<byte> buf = stackalloc byte[HeaderSize];
            Magic.CopyTo(buf);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(8, 2), CurrentVersion);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(10, 2), 0);
            projectId.TryWriteBytes(buf.Slice(12, 16), bigEndian: false, out _);
            if (baseUstxSha256.Length == 32) {
                baseUstxSha256.CopyTo(buf.Slice(28, 32));
            } else if (baseUstxSha256.Length == 0) {
                buf.Slice(28, 32).Clear();
            } else {
                throw new ArgumentException("SHA-256 must be 0 or 32 bytes.", nameof(baseUstxSha256));
            }
            stream.Write(buf);
        }

        public static void WriteSnapshotFrame(
            Stream stream,
            long entryId,
            long parentEntryId,
            long timestampUtcTicks,
            string? nameKey,
            ReadOnlySpan<byte> yamlUtf8Bytes) {
            byte[] compressed = Compress(yamlUtf8Bytes, out bool isCompressed);
            WriteEntryFrame(
                stream,
                WalFrameType.Snapshot,
                isCompressed,
                entryId,
                parentEntryId,
                baseEntryId: 0,
                timestampUtcTicks,
                nameKey,
                compressed);
        }

        public static void WriteDeltaFrame(
            Stream stream,
            long entryId,
            long parentEntryId,
            long baseEntryId,
            long timestampUtcTicks,
            string? nameKey,
            ReadOnlySpan<byte> deltaBytes) {
            byte[] compressed = Compress(deltaBytes, out bool isCompressed);
            WriteEntryFrame(
                stream,
                WalFrameType.Delta,
                isCompressed,
                entryId,
                parentEntryId,
                baseEntryId,
                timestampUtcTicks,
                nameKey,
                compressed);
        }

        public static void WriteMoveHeadFrame(
            Stream stream,
            long targetEntryId,
            long timestampUtcTicks,
            bool discardRedo = false) {
            Span<byte> payload = stackalloc byte[16];
            BinaryPrimitives.WriteInt64LittleEndian(payload.Slice(0, 8), targetEntryId);
            BinaryPrimitives.WriteInt64LittleEndian(payload.Slice(8, 8), timestampUtcTicks);
            byte flags = discardRedo ? FlagDiscardRedo : (byte)0;
            WriteFrame(stream, WalFrameType.MoveHead, flags, payload);
        }

        public static void WriteCheckpointFrame(
            Stream stream,
            long savedEntryId,
            ReadOnlySpan<byte> ustxSha256,
            long timestampUtcTicks) {
            if (ustxSha256.Length != 32) {
                throw new ArgumentException("SHA-256 must be 32 bytes.", nameof(ustxSha256));
            }
            Span<byte> payload = stackalloc byte[48];
            BinaryPrimitives.WriteInt64LittleEndian(payload.Slice(0, 8), savedEntryId);
            ustxSha256.CopyTo(payload.Slice(8, 32));
            BinaryPrimitives.WriteInt64LittleEndian(payload.Slice(40, 8), timestampUtcTicks);
            WriteFrame(stream, WalFrameType.Checkpoint, 0, payload);
        }

        private static void WriteEntryFrame(
            Stream stream,
            WalFrameType frameType,
            bool isCompressed,
            long entryId,
            long parentEntryId,
            long baseEntryId,
            long timestampUtcTicks,
            string? nameKey,
            ReadOnlySpan<byte> data) {
            byte[] nameBytes = string.IsNullOrEmpty(nameKey) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(nameKey);
            int totalPayload = checked(8 + 8 + 8 + 8 + 4 + nameBytes.Length + data.Length);
            var payload = new byte[totalPayload];
            var span = payload.AsSpan();
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(0, 8), entryId);
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(8, 8), parentEntryId);
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(16, 8), baseEntryId);
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(24, 8), timestampUtcTicks);
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(32, 4), nameBytes.Length);
            nameBytes.CopyTo(span.Slice(36, nameBytes.Length));
            data.CopyTo(span.Slice(36 + nameBytes.Length, data.Length));

            byte flags = isCompressed ? FlagCompressed : (byte)0;
            WriteFrame(stream, frameType, flags, payload);
        }

        private static void WriteFrame(Stream stream, WalFrameType frameType, byte flags, ReadOnlySpan<byte> payload) {
            if (payload.Length > MaxPayloadBytes) {
                throw new InvalidDataException($"WAL frame payload exceeds maximum allowed size ({payload.Length} bytes).");
            }
            Span<byte> header = stackalloc byte[FrameHeaderSize];
            header[0] = (byte)frameType;
            header[1] = flags;
            BinaryPrimitives.WriteInt32LittleEndian(header.Slice(2, 4), payload.Length);
            uint crc = ComputeFrameCrc(header.Slice(0, 6), payload);
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(6, 4), crc);
            stream.Write(header);
            stream.Write(payload);
        }

        public static WalReadResult? TryReadFile(string path) {
            if (!File.Exists(path)) {
                return null;
            }
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return TryRead(fs);
        }

        public static WalReadResult? TryRead(Stream stream) {
            if (stream.Length < HeaderSize) {
                return null;
            }
            Span<byte> headerBuf = stackalloc byte[HeaderSize];
            if (!ReadExact(stream, headerBuf)) {
                return null;
            }
            if (!headerBuf.Slice(0, 8).SequenceEqual(Magic)) {
                return null;
            }
            ushort version = BinaryPrimitives.ReadUInt16LittleEndian(headerBuf.Slice(8, 2));
            if (version != CurrentVersion) {
                return null;
            }
            ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(headerBuf.Slice(10, 2));
            var projectId = new Guid(headerBuf.Slice(12, 16), bigEndian: false);
            var baseHash = headerBuf.Slice(28, 32).ToArray();
            var header = new WalHeader(version, flags, projectId, baseHash);

            var entries = new Dictionary<long, WalEntryRecord>();
            var redoChild = new Dictionary<long, long>();
            long headEntryId = 0;
            long maxEntryId = 0;
            WalCheckpointRecord? lastCheckpoint = null;
            long validLength = HeaderSize;
            bool hadCorruption = false;

            Span<byte> frameHeader = stackalloc byte[FrameHeaderSize];
            while (stream.Position < stream.Length) {
                long frameStart = stream.Position;
                if (!ReadExact(stream, frameHeader)) {
                    hadCorruption = true;
                    break;
                }
                var frameType = (WalFrameType)frameHeader[0];
                byte frameFlags = frameHeader[1];
                int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(frameHeader.Slice(2, 4));
                uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(frameHeader.Slice(6, 4));

                if (payloadLen < 0 || payloadLen > MaxPayloadBytes || stream.Position + payloadLen > stream.Length) {
                    hadCorruption = true;
                    break;
                }
                var payload = new byte[payloadLen];
                if (!ReadExact(stream, payload)) {
                    hadCorruption = true;
                    break;
                }
                uint actualCrc = ComputeFrameCrc(frameHeader.Slice(0, 6), payload);
                if (actualCrc != expectedCrc) {
                    hadCorruption = true;
                    break;
                }

                if (!TryApplyFrame(
                    frameType,
                    frameFlags,
                    payload,
                    entries,
                    redoChild,
                    ref headEntryId,
                    ref maxEntryId,
                    ref lastCheckpoint)) {
                    hadCorruption = true;
                    break;
                }
                validLength = frameStart + FrameHeaderSize + payloadLen;
            }

            // Build undo chain from root -> headEntryId, and redo chain forward from headEntryId.
            var undoIds = BuildUndoChain(entries, headEntryId);
            var redoIds = BuildRedoChain(entries, redoChild, headEntryId);

            return new WalReadResult(
                header,
                validLength,
                hadCorruption,
                entries,
                headEntryId,
                maxEntryId,
                lastCheckpoint,
                undoIds,
                redoIds);
        }

        private static bool TryApplyFrame(
            WalFrameType frameType,
            byte frameFlags,
            byte[] payload,
            Dictionary<long, WalEntryRecord> entries,
            Dictionary<long, long> redoChild,
            ref long headEntryId,
            ref long maxEntryId,
            ref WalCheckpointRecord? lastCheckpoint) {
            var span = payload.AsSpan();
            switch (frameType) {
                case WalFrameType.Snapshot:
                case WalFrameType.Delta: {
                    if (payload.Length < 36) {
                        return false;
                    }
                    long entryId = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(0, 8));
                    long parentEntryId = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(8, 8));
                    long baseEntryId = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(16, 8));
                    long ticks = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(24, 8));
                    int nameLen = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(32, 4));
                    if (entryId < 0 || nameLen < 0 || nameLen > payload.Length - 36) {
                        return false;
                    }
                    if (entries.ContainsKey(entryId)) {
                        return false;
                    }
                    if (frameType == WalFrameType.Delta && (baseEntryId == entryId || !entries.ContainsKey(baseEntryId))) {
                        return false;
                    }
                    string? nameKey = nameLen > 0 ? Encoding.UTF8.GetString(span.Slice(36, nameLen)) : null;
                    int dataOffset = 36 + nameLen;
                    var data = new byte[payload.Length - dataOffset];
                    Buffer.BlockCopy(payload, dataOffset, data, 0, data.Length);

                    entries[entryId] = new WalEntryRecord(
                        entryId,
                        parentEntryId,
                        baseEntryId,
                        ticks,
                        nameKey,
                        frameType,
                        IsCompressed: (frameFlags & FlagCompressed) != 0,
                        data);

                    if (entryId > maxEntryId) {
                        maxEntryId = entryId;
                    }
                    // A new entry branches from its parent, clearing any previous redo branch on that parent.
                    redoChild.Remove(parentEntryId);
                    redoChild.Remove(entryId);
                    headEntryId = entryId;
                    return true;
                }
                case WalFrameType.MoveHead: {
                    if (payload.Length != 16) {
                        return false;
                    }
                    long targetId = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(0, 8));
                    if (!entries.ContainsKey(targetId)) {
                        return false;
                    }
                    bool discardRedo = (frameFlags & FlagDiscardRedo) != 0;
                    if (targetId == headEntryId) {
                        if (discardRedo) {
                            redoChild.Remove(targetId);
                        }
                        return true;
                    }
                    // Single-step Undo records the forward redo pointer; single-step Redo keeps it;
                    // explicit discard or a non-adjacent jump drops the redo branch.
                    if (discardRedo) {
                        redoChild.Remove(targetId);
                    } else if (entries.TryGetValue(headEntryId, out var prevHead)
                        && prevHead.ParentEntryId != prevHead.EntryId
                        && prevHead.ParentEntryId == targetId) {
                        redoChild[targetId] = headEntryId;
                    } else if (!(redoChild.TryGetValue(headEntryId, out long nextRedo) && nextRedo == targetId)) {
                        redoChild.Remove(targetId);
                    }
                    headEntryId = targetId;
                    return true;
                }
                case WalFrameType.Checkpoint: {
                    if (payload.Length != 48) {
                        return false;
                    }
                    long savedId = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(0, 8));
                    if (!entries.ContainsKey(savedId)) {
                        return false;
                    }
                    var hash = span.Slice(8, 32).ToArray();
                    long ticks = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(40, 8));
                    lastCheckpoint = new WalCheckpointRecord(savedId, hash, ticks);
                    return true;
                }
                default:
                    return false;
            }
        }

        private static List<long> BuildUndoChain(Dictionary<long, WalEntryRecord> entries, long headEntryId) {
            var chain = new List<long>();
            var visited = new HashSet<long>();
            long cursor = headEntryId;
            while (entries.TryGetValue(cursor, out var rec) && visited.Add(cursor)) {
                if (rec.ParentEntryId == rec.EntryId || !entries.ContainsKey(rec.ParentEntryId)) {
                    // Root base snapshot (E0) is the Before of the first edit, not an undo step itself.
                    break;
                }
                chain.Add(cursor);
                cursor = rec.ParentEntryId;
            }
            chain.Reverse();
            return chain;
        }

        private static List<long> BuildRedoChain(
            Dictionary<long, WalEntryRecord> entries,
            Dictionary<long, long> redoChild,
            long headEntryId) {
            var chain = new List<long>();
            var visited = new HashSet<long> { headEntryId };
            long cursor = headEntryId;
            while (redoChild.TryGetValue(cursor, out long childId)
                && entries.ContainsKey(childId)
                && visited.Add(childId)) {
                chain.Add(childId);
                cursor = childId;
            }
            return chain;
        }

        private static byte[] Compress(ReadOnlySpan<byte> input, out bool isCompressed) {
            if (input.Length < 64) {
                isCompressed = false;
                return input.ToArray();
            }
            using var ms = new MemoryStream(input.Length / 2);
            using (var deflate = new DeflateStream(ms, CompressionLevel.Fastest, leaveOpen: true)) {
                deflate.Write(input);
            }
            if (ms.Length < input.Length) {
                isCompressed = true;
                return ms.ToArray();
            }
            isCompressed = false;
            return input.ToArray();
        }

        internal static byte[] DecompressIfNeeded(byte[] payload, bool isCompressed) {
            if (!isCompressed) {
                if (payload.Length > MaxUncompressedBytes) {
                    throw new InvalidDataException($"WAL payload exceeds maximum uncompressed size ({payload.Length} bytes).");
                }
                return payload;
            }
            using var input = new MemoryStream(payload, writable: false);
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buffer = new byte[81920];
            int total = 0;
            int read;
            while ((read = deflate.Read(buffer, 0, buffer.Length)) > 0) {
                total += read;
                if (total > MaxUncompressedBytes) {
                    throw new InvalidDataException("WAL decompressed payload exceeds maximum allowed size.");
                }
                output.Write(buffer, 0, read);
            }
            return output.ToArray();
        }

        private static uint ComputeFrameCrc(ReadOnlySpan<byte> headerPrefix, ReadOnlySpan<byte> payload) {
            uint crc = 0xFFFFFFFFu;
            for (int i = 0; i < headerPrefix.Length; i++) {
                crc = CrcTable[(crc ^ headerPrefix[i]) & 0xFF] ^ (crc >> 8);
            }
            for (int i = 0; i < payload.Length; i++) {
                crc = CrcTable[(crc ^ payload[i]) & 0xFF] ^ (crc >> 8);
            }
            return ~crc;
        }

        private static bool ReadExact(Stream stream, Span<byte> buffer) {
            int total = 0;
            while (total < buffer.Length) {
                int read = stream.Read(buffer.Slice(total));
                if (read == 0) {
                    return false;
                }
                total += read;
            }
            return true;
        }
    }
}
