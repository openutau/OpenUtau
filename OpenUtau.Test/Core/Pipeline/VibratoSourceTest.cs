using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Pipeline {
    public class VibratoSourceTest {
        const float NPeriod = 0.2f;

        static VibratoSource Source(float volLink, float shift = 0, float fadeIn = 0, float fadeOut = 0) {
            return new VibratoSource(new VibratoDoc(
                Length: 100, Period: 200, Depth: 30, In: fadeIn, Out: fadeOut,
                Shift: shift, Drift: 0, VolLink: volLink));
        }

        [Fact]
        public void NegativeVolumeLinkInvertsTheVolume() {
            // A quarter into the cycle the pitch peaks, at three quarters it bottoms out.
            const float peak = NPeriod * 0.25f;
            const float trough = NPeriod * 0.75f;

            var positive = Source(100);
            Assert.Equal(1.2f, positive.EvaluateVolume(peak, NPeriod), 3);
            Assert.Equal(0.2f, positive.EvaluateVolume(trough, NPeriod), 3);

            var negative = Source(-100);
            Assert.Equal(0.2f, negative.EvaluateVolume(peak, NPeriod), 3);
            Assert.Equal(1.2f, negative.EvaluateVolume(trough, NPeriod), 3);
        }

        [Theory]
        [InlineData(100, 0)]
        [InlineData(40, 30)]
        [InlineData(0, 0)]
        [InlineData(-40, 30)]
        [InlineData(-40, 80)] // The inverted shift wraps past 100.
        [InlineData(-100, 0)]
        public void VolumeMatchesUVibrato(float volLink, float shift) {
            var live = new UVibrato {
                length = 100, period = 200, depth = 30, @in = 20, @out = 30,
                shift = shift, drift = 0, volLink = volLink,
            };
            var source = Source(volLink, shift, fadeIn: 20, fadeOut: 30);
            for (int i = 0; i <= 100; ++i) {
                float nPos = i / 100f;
                Assert.Equal(live.EvaluateVolume(nPos, NPeriod), source.EvaluateVolume(nPos, NPeriod));
            }
        }
    }
}
