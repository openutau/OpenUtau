using System;
using System.IO;
using System.Numerics;

namespace OpenUtau.Core.Doc {
    /// <summary>
    /// Fast O(N) rolling-hash copy/insert byte delta (Fossil/VCDIFF style).
    /// Handles arbitrary block moves, track/part order swaps, and mid-line curve edits
    /// without schema coupling or external dependencies.
    /// </summary>
    public static class ByteDelta {
        private const int WindowSize = 16;
        private const int MinMatchLength = 16;
        private const int MaxChainProbes = 4;
        private const byte OpCopy = 1;
        private const byte OpInsert = 2;

        private static readonly uint[] HashTable = BuildHashTable();
        private static readonly uint[] OutHashTable = BuildOutHashTable(HashTable);

        private static uint[] BuildHashTable() {
            var table = new uint[256];
            // Deterministic SplitMix32 constants for uniform Buzhash avalanche.
            uint state = 0x9E3779B9u;
            for (int i = 0; i < 256; i++) {
                state += 0x9E3779B9u;
                uint z = state;
                z = (z ^ (z >> 16)) * 0x85EBCA6Bu;
                z = (z ^ (z >> 13)) * 0xC2B2AE35u;
                table[i] = z ^ (z >> 16);
            }
            return table;
        }

        private static uint[] BuildOutHashTable(uint[] table) {
            var outTable = new uint[256];
            for (int i = 0; i < 256; i++) {
                outTable[i] = BitOperations.RotateLeft(table[i], WindowSize);
            }
            return outTable;
        }

        private static uint ComputeWindowHash(ReadOnlySpan<byte> data, int offset) {
            uint h = 0;
            for (int i = 0; i < WindowSize; i++) {
                h = BitOperations.RotateLeft(h, 1) ^ HashTable[data[offset + i]];
            }
            return h;
        }

        public const int DefaultMaxTargetLength = 256 * 1024 * 1024; // 256 MB sanity cap

        public static byte[] Compute(ReadOnlySpan<byte> source, ReadOnlySpan<byte> target) {
            using var ms = new MemoryStream(Math.Min(target.Length, 4080) + 16);
            WriteVarInt(ms, target.Length);

            if (target.Length == 0) {
                return ms.ToArray();
            }
            if (source.Length == target.Length && source.SequenceEqual(target)) {
                WriteCopy(ms, 0, target.Length);
                return ms.ToArray();
            }
            if (source.Length < WindowSize || target.Length < WindowSize) {
                WriteInsert(ms, target);
                return ms.ToArray();
            }

            // Index non-overlapping WindowSize blocks of source in reverse order so the
            // earliest occurrence (longest forward run on repetitive data like zero curves)
            // sits at the head of each bucket chain.
            int blockCount = source.Length / WindowSize;
            int bucketCount = 1;
            while (bucketCount < blockCount && bucketCount < (1 << 20)) {
                bucketCount <<= 1;
            }
            int bucketMask = bucketCount - 1;
            var heads = new int[bucketCount];
            Array.Fill(heads, -1);
            var next = new int[blockCount];

            for (int b = blockCount - 1; b >= 0; b--) {
                int srcPos = b * WindowSize;
                uint h = ComputeWindowHash(source, srcPos);
                int bucket = (int)(h & (uint)bucketMask);
                next[b] = heads[bucket];
                heads[bucket] = b;
            }

            int literalStart = 0;
            int pos = 0;
            int limit = target.Length - WindowSize;
            uint rolling = ComputeWindowHash(target, 0);

            while (pos <= limit) {
                int bucket = (int)(rolling & (uint)bucketMask);
                int bestLen = 0;
                int bestSrcStart = 0;
                int bestTgtStart = 0;

                int probes = 0;
                for (int b = heads[bucket]; b != -1 && probes < MaxChainProbes; b = next[b], probes++) {
                    int srcPos = b * WindowSize;
                    if (!source.Slice(srcPos, WindowSize).SequenceEqual(target.Slice(pos, WindowSize))) {
                        continue;
                    }

                    // Extend backwards into pending literal bytes to catch unaligned block boundaries.
                    int back = 0;
                    int maxBack = Math.Min(srcPos, pos - literalStart);
                    while (back < maxBack && source[srcPos - 1 - back] == target[pos - 1 - back]) {
                        back++;
                    }

                    // Extend forwards greedily.
                    int fwd = WindowSize;
                    int maxFwd = Math.Min(source.Length - srcPos, target.Length - pos);
                    while (fwd < maxFwd && source[srcPos + fwd] == target[pos + fwd]) {
                        fwd++;
                    }

                    int totalLen = back + fwd;
                    if (totalLen > bestLen) {
                        bestLen = totalLen;
                        bestSrcStart = srcPos - back;
                        bestTgtStart = pos - back;
                    }
                }

                if (bestLen >= MinMatchLength) {
                    if (bestTgtStart > literalStart) {
                        WriteInsert(ms, target.Slice(literalStart, bestTgtStart - literalStart));
                    }
                    WriteCopy(ms, bestSrcStart, bestLen);
                    pos = bestTgtStart + bestLen;
                    literalStart = pos;
                    if (pos <= limit) {
                        rolling = ComputeWindowHash(target, pos);
                    }
                } else {
                    if (pos < limit) {
                        rolling = BitOperations.RotateLeft(rolling, 1)
                            ^ OutHashTable[target[pos]]
                            ^ HashTable[target[pos + WindowSize]];
                    }
                    pos++;
                }
            }

            if (literalStart < target.Length) {
                WriteInsert(ms, target.Slice(literalStart));
            }

            return ms.ToArray();
        }

        public static byte[] Apply(
            ReadOnlySpan<byte> source,
            ReadOnlySpan<byte> delta,
            int maxTargetLength = DefaultMaxTargetLength) {
            int offset = 0;
            int targetLength = ReadVarInt(delta, ref offset);
            if (targetLength < 0 || targetLength > maxTargetLength) {
                throw new InvalidDataException($"Invalid target length in delta: {targetLength}.");
            }
            var output = new byte[targetLength];
            int outPos = 0;

            while (offset < delta.Length) {
                byte op = delta[offset++];
                if (op == OpCopy) {
                    int srcOffset = ReadVarInt(delta, ref offset);
                    int length = ReadVarInt(delta, ref offset);
                    if (srcOffset < 0 || length < 0 || srcOffset > source.Length - length || outPos > targetLength - length) {
                        throw new InvalidDataException("Delta COPY instruction out of bounds.");
                    }
                    source.Slice(srcOffset, length).CopyTo(output.AsSpan(outPos, length));
                    outPos += length;
                } else if (op == OpInsert) {
                    int length = ReadVarInt(delta, ref offset);
                    if (length < 0 || offset > delta.Length - length || outPos > targetLength - length) {
                        throw new InvalidDataException("Delta INSERT instruction out of bounds.");
                    }
                    delta.Slice(offset, length).CopyTo(output.AsSpan(outPos, length));
                    offset += length;
                    outPos += length;
                } else {
                    throw new InvalidDataException($"Unknown delta opcode: {op}.");
                }
            }

            if (outPos != targetLength) {
                throw new InvalidDataException($"Delta output length mismatch: expected {targetLength}, got {outPos}.");
            }
            return output;
        }

        private static void WriteCopy(Stream s, int srcOffset, int length) {
            s.WriteByte(OpCopy);
            WriteVarInt(s, srcOffset);
            WriteVarInt(s, length);
        }

        private static void WriteInsert(Stream s, ReadOnlySpan<byte> literal) {
            s.WriteByte(OpInsert);
            WriteVarInt(s, literal.Length);
            s.Write(literal);
        }

        private static void WriteVarInt(Stream s, int value) {
            if (value < 0) {
                throw new ArgumentOutOfRangeException(nameof(value), "Varint value must be non-negative.");
            }
            uint v = (uint)value;
            while (v >= 0x80u) {
                s.WriteByte((byte)((v & 0x7Fu) | 0x80u));
                v >>= 7;
            }
            s.WriteByte((byte)v);
        }

        private static int ReadVarInt(ReadOnlySpan<byte> data, ref int offset) {
            uint result = 0;
            int shift = 0;
            while (true) {
                if (offset >= data.Length || shift >= 35) {
                    throw new InvalidDataException("Truncated or overflowing varint in delta.");
                }
                byte b = data[offset++];
                if (shift == 28 && b > 0x07) {
                    throw new InvalidDataException("Varint exceeds Int32 range.");
                }
                result |= (uint)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) {
                    return (int)result;
                }
                shift += 7;
            }
        }
    }
}
