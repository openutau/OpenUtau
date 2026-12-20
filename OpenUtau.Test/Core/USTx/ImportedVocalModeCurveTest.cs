using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Test.Core.USTx {
    public class ImportedVocalModeCurveTest {
        static readonly IRenderer DiffSinger = new DiffSingerRenderer();

        static ExpressionDescriptorDoc Curve(string name, string abbr) =>
            ExpressionDescriptorDoc.CreateCurve(name, abbr, 0, 200, 100);

        /// <summary>
        /// Regression: a DiffSinger project with a velocity curve (velc) asked to remap "velocity (curve)" onto a
        /// voice color every time it was opened, although velc is a curve DiffSinger itself renders.
        /// </summary>
        [Fact]
        public void CurveTheRendererSupportsIsNotAnImportedMode() {
            Assert.False(TrackDoc.IsImportedVocalModeCurve(Curve("velocity (curve)", "velc"), DiffSinger));
        }

        [Theory]
        [InlineData("energy (curve)", "ene")]
        [InlineData("pitch expressiveness (curve)", "pexp")]
        public void OtherDiffSingerCurvesAreNotImportedModes(string name, string abbr) {
            Assert.False(TrackDoc.IsImportedVocalModeCurve(Curve(name, abbr), DiffSinger));
        }

        [Theory]
        [InlineData("Power", "pwr")]
        [InlineData("Clear", "clear")]   // SVP import registers modes as lowercase names; "clear" is not a cl01-style curve
        public void CurveTheRendererDoesNotKnowIsAnImportedMode(string name, string abbr) {
            Assert.True(TrackDoc.IsImportedVocalModeCurve(Curve(name, abbr), DiffSinger));
        }

        [Theory]
        [InlineData(Ustx.XSY)]
        [InlineData(Ustx.GRWC)]
        public void ClassicDefaultCurvesAreNotImportedModes(string abbr) {
            // Default project curves for other renderers, left on a track that switched to a DiffSinger singer.
            Assert.False(TrackDoc.IsImportedVocalModeCurve(Curve(abbr, abbr), DiffSinger));
        }

        [Theory]
        [InlineData(Ustx.DYN)]
        [InlineData(Ustx.TENC)]
        [InlineData("cl01")]
        [InlineData("opec")]
        public void OwnExpressionsAreNeverImportedModes(string abbr) {
            Assert.False(TrackDoc.IsImportedVocalModeCurve(Curve(abbr, abbr), DiffSinger));
        }

        [Fact]
        public void WithoutARendererTheFixedListStillApplies() {
            Assert.False(TrackDoc.IsImportedVocalModeCurve(Curve("dynamics (curve)", Ustx.DYN), null));
            Assert.True(TrackDoc.IsImportedVocalModeCurve(Curve("Power", "pwr"), null));
            Assert.False(TrackDoc.IsImportedVocalModeCurve(Curve("", ""), null));
            Assert.False(TrackDoc.IsImportedVocalModeCurve(null, null));
        }
    }
}
