using System;
using System.Collections.Immutable;
using System.Linq;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Analysis {
    public class RmvpeResultTest {
        static readonly ProjectDoc doc = CreateDoc();

        static ProjectDoc CreateDoc() {
            var project = new UProject();
            Format.Ustx.AddDefaultExpressions(project);
            // At 125 BPM and 480 PPQ, one tick is 1 ms and one RMVPE frame is 10 ticks.
            project.tempos[0].bpm = 125;
            return MutableProjectBridge.FromMutable(project);
        }

        static NoteDoc Note(int tone, int position, int duration, params PitchPointDoc[] pitch) {
            return NoteDoc.CreateDefault(tone, position, duration) with {
                Pitch = new PitchDoc(pitch.ToImmutableArray(), true),
            };
        }

        static VoicePartDoc Part(params NoteDoc[] notes) {
            return new VoicePartDoc(
                Guid.NewGuid(), "Part", string.Empty, 0, 0, 1920, notes.ToImmutableArray(),
                ImmutableArray<CurveDoc>.Empty, ImmutableArray<MaskedCurveDoc>.Empty);
        }

        static CurveDoc? Apply(float[] midi, VoicePartDoc part, double offsetMs = 0) {
            return new RmvpeResult { MidiPitch = midi }.BuildPitchCurveDoc(doc, part, offsetMs);
        }

        [Fact]
        public void WritesVeryShortNote() {
            // Ends before the first curve tick, but notes are laid out with at least the minimum length.
            var curve = Apply(new[] { 60.5f }, Part(Note(60, 1, 3)), offsetMs: 1);

            Assert.NotNull(curve);
            Assert.Equal(50, curve.Sample(5, 0));
        }

        [Fact]
        public void InterpolatesLongUnvoicedConsonantAcrossConnectedNotes() {
            var midi = Enumerable.Repeat(float.NaN, 40).ToArray();
            Array.Fill(midi, 60.25f, 0, 11);
            Array.Fill(midi, 61.25f, 30, 10);

            var curve = Apply(midi, Part(Note(60, 0, 200), Note(60, 200, 200)));

            Assert.NotNull(curve);
            Assert.Equal(25, curve.Sample(0, 0));
            // Allow for curve simplification around the interpolated midpoint.
            Assert.InRange(curve.Sample(200, 0), 69, 81);
            Assert.Equal(125, curve.Sample(390, 0));
        }

        [Fact]
        public void RestSeparatesRunsAndKeepsUnvoicedEdgesLocal() {
            var midi = Enumerable.Repeat(float.NaN, 40).ToArray();
            midi[5] = 60.5f;
            midi[20] = 65; // A pitch detected in the rest must not affect either run.
            midi[35] = 59.5f;

            var curve = Apply(midi, Part(Note(60, 0, 150), Note(60, 250, 150)));

            Assert.NotNull(curve);
            Assert.Equal(50, curve.Sample(140, 0));
            Assert.Equal(0, curve.Sample(200, 0));
            Assert.Equal(-50, curve.Sample(260, 0));
        }

        [Fact]
        public void SubtractsSnappedPortamentoFromAbsolutePitch() {
            var next = Note(62, 200, 200,
                new PitchPointDoc(-50, 0, PitchPointShape.l), new PitchPointDoc(50, 0, PitchPointShape.io));

            var curve = Apply(Enumerable.Repeat(61.25f, 40).ToArray(), Part(Note(60, 0, 200), next));

            // The base pitch moves from 60 to 62 through 61 at the note boundary.
            Assert.NotNull(curve);
            Assert.Equal(125, curve.Sample(100, 0));
            Assert.Equal(25, curve.Sample(200, 0));
            Assert.Equal(-75, curve.Sample(300, 0));
        }

        [Fact]
        public void EntirelyUnvoicedRunDoesNotWritePitch() {
            Assert.Null(Apply(Enumerable.Repeat(float.NaN, 20).ToArray(), Part(Note(60, 0, 200))));
        }

        [Fact]
        public void KeepsPitchOfConnectedNotesOutsideTheAudio() {
            var existing = new CurveDoc(Format.Ustx.PITD, ImmutableArray.Create(0, 800), ImmutableArray.Create(-30, -30));
            var part = Part(Note(60, 0, 200), Note(64, 200, 200), Note(67, 400, 200), Note(60, 600, 200)) with {
                Curves = ImmutableArray.Create(existing),
            };

            // The audio covers only the second and third notes.
            var midi = Enumerable.Repeat(64.2f, 20).Concat(Enumerable.Repeat(67.2f, 20)).ToArray();
            var curve = Apply(midi, part, offsetMs: 200);

            Assert.NotNull(curve);
            Assert.Equal(-30, curve.Sample(100, 0));
            Assert.Equal(20, curve.Sample(300, 0));
            Assert.Equal(20, curve.Sample(500, 0));
            Assert.Equal(-30, curve.Sample(700, 0));
        }
    }
}
