using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace OpenUtau.Core.SignalChain {
    public class CrossSynthDSPTest {
        [Fact]
        public void BypassesAtZeroWeight() {
            var a = Enumerable.Range(0, 4096).Select(i => MathF.Sin(i * 0.01f)).ToArray();
            var b = Enumerable.Range(0, 4096).Select(i => MathF.Cos(i * 0.01f)).ToArray();

            var result = CrossSynthDSP.MorphN(
                a,
                new List<float[]> { b },
                new List<float[]> { new[] { 0f } });

            Assert.Equal(a, result);
        }

        [Fact]
        public void FullWeightTracksColorAudio() {
            var a = Enumerable.Range(0, 4096).Select(i => MathF.Sin(i * 0.01f)).ToArray();
            var b = Enumerable.Range(0, 4096).Select(i => MathF.Cos(i * 0.01f)).ToArray();

            var result = CrossSynthDSP.MorphN(
                a,
                new List<float[]> { b },
                new List<float[]> { new[] { 100f } });

            Assert.Equal(a.Length, result.Length);
            Assert.All(result, sample => Assert.True(float.IsFinite(sample)));
            // Compare inside the steady-state OLA region, away from padded edges
            for (int i = 1024; i < 3072; i++) {
                Assert.InRange(Math.Abs(result[i] - b[i]), 0f, 0.05f);
            }
        }

        [Fact]
        public void ProducesFiniteIntermediateBlend() {
            var a = Enumerable.Range(0, 4096).Select(i => MathF.Sin(i * 0.01f)).ToArray();
            var b = Enumerable.Range(0, 4096).Select(i => MathF.Cos(i * 0.02f)).ToArray();

            var result = CrossSynthDSP.MorphN(
                a,
                new List<float[]> { b },
                new List<float[]> { new[] { 50f, 50f, 50f, 50f, 50f } });

            Assert.Equal(a.Length, result.Length);
            Assert.All(result, sample => Assert.True(float.IsFinite(sample)));
        }
    }
}
