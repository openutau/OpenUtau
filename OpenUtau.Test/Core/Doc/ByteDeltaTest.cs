using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace OpenUtau.Core.Doc {
    public class ByteDeltaTest {
        [Fact]
        public void HandlesEmptyIdenticalAndSmallBuffers() {
            byte[] empty = Array.Empty<byte>();
            Assert.Equal(empty, ByteDelta.Apply(empty, ByteDelta.Compute(empty, empty)));

            byte[] small = Encoding.UTF8.GetBytes("hello");
            Assert.Equal(small, ByteDelta.Apply(empty, ByteDelta.Compute(empty, small)));
            Assert.Equal(empty, ByteDelta.Apply(small, ByteDelta.Compute(small, empty)));
            Assert.Equal(small, ByteDelta.Apply(small, ByteDelta.Compute(small, small)));

            byte[] medium = Encoding.UTF8.GetBytes(new string('A', 4096));
            byte[] identicalDelta = ByteDelta.Compute(medium, medium);
            Assert.True(identicalDelta.Length < 32, $"Identical buffer delta should be tiny, got {identicalDelta.Length} bytes");
            Assert.Equal(medium, ByteDelta.Apply(medium, identicalDelta));
        }

        [Fact]
        public void TrackOrderSwapProducesTinyDelta() {
            var trackA = new StringBuilder();
            var trackB = new StringBuilder();
            for (int i = 0; i < 1500; i++) {
                trackA.Append($"  - id: a-{i:D4}\n    position: {i * 240}\n    duration: 240\n    tone: 60\n    lyric: a\n");
                trackB.Append($"  - id: b-{i:D4}\n    position: {i * 240}\n    duration: 240\n    tone: 64\n    lyric: i\n");
            }
            byte[] before = Encoding.UTF8.GetBytes(trackA.ToString() + trackB.ToString());
            byte[] after = Encoding.UTF8.GetBytes(trackB.ToString() + trackA.ToString());

            byte[] delta = ByteDelta.Compute(before, after);
            Assert.True(delta.Length < 128, $"Swap delta for {before.Length}B should be tiny, got {delta.Length}B");
            Assert.Equal(after, ByteDelta.Apply(before, delta));
        }

        [Fact]
        public void MidLineMaskedCurveEditProducesTinyDelta() {
            // Simulates a single flow-style UMaskedRun line (~80 KB) with 20 points modified in the middle.
            var ys = Enumerable.Range(0, 10000).Select(i => $"{6000 + (i % 100) * 0.5:F1}").ToArray();
            byte[] before = Encoding.UTF8.GetBytes("runs:\n  - {x: 0, ys: [" + string.Join(", ", ys) + "]}\n");
            for (int i = 5000; i < 5020; i++) {
                ys[i] = $"{6200 + (i - 5000) * 1.5:F1}";
            }
            byte[] after = Encoding.UTF8.GetBytes("runs:\n  - {x: 0, ys: [" + string.Join(", ", ys) + "]}\n");

            byte[] delta = ByteDelta.Compute(before, after);
            Assert.True(delta.Length < 1024, $"Mid-line curve edit delta should be small, got {delta.Length}B (source {before.Length}B)");
            Assert.Equal(after, ByteDelta.Apply(before, delta));
        }

        [Fact]
        public void RandomEditsRoundTripCleanly() {
            var rng = new Random(12345);
            byte[] current = new byte[8192];
            rng.NextBytes(current);
            for (int round = 0; round < 20; round++) {
                byte[] next = (byte[])current.Clone();
                int edits = rng.Next(1, 8);
                for (int e = 0; e < edits; e++) {
                    int pos = rng.Next(0, next.Length);
                    int len = Math.Min(rng.Next(1, 128), next.Length - pos);
                    rng.NextBytes(next.AsSpan(pos, len));
                }
                // Also test length changes (insert/remove slice).
                if (round % 3 == 0 && next.Length > 200) {
                    int cut = rng.Next(0, next.Length - 100);
                    next = next.Take(cut).Concat(next.Skip(cut + 73)).ToArray();
                } else if (round % 3 == 1) {
                    byte[] extra = new byte[55];
                    rng.NextBytes(extra);
                    int ins = rng.Next(0, next.Length);
                    next = next.Take(ins).Concat(extra).Concat(next.Skip(ins)).ToArray();
                }

                byte[] delta = ByteDelta.Compute(current, next);
                byte[] applied = ByteDelta.Apply(current, delta);
                Assert.Equal(next, applied);
                current = next;
            }
        }

        [Fact]
        public void MalformedDeltaThrowsInvalidDataException() {
            byte[] src = Encoding.UTF8.GetBytes("0123456789abcdef");
            // Unknown opcode
            Assert.Throws<InvalidDataException>(() => ByteDelta.Apply(src, new byte[] { 4, 99 }));
            // Out-of-bounds COPY
            Assert.Throws<InvalidDataException>(() => ByteDelta.Apply(src, new byte[] { 10, 1, 10, 10 }));
            // Truncated INSERT
            Assert.Throws<InvalidDataException>(() => ByteDelta.Apply(src, new byte[] { 10, 2, 10, 1, 2 }));
            // 5th-byte varint overflow (bits 4..6 set -> would wrap to 0 if unchecked)
            Assert.Throws<InvalidDataException>(() => ByteDelta.Apply(src, new byte[] { 0x80, 0x80, 0x80, 0x80, 0x10 }));
            // Target length exceeding maxTargetLength cap
            Assert.Throws<InvalidDataException>(() => ByteDelta.Apply(src, new byte[] { 100 }, maxTargetLength: 50));
            // Output length mismatch
            Assert.Throws<InvalidDataException>(() => ByteDelta.Apply(src, new byte[] { 10, 2, 3, 1, 2, 3 }));
        }
    }
}
