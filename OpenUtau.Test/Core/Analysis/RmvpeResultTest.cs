using System;
using System.Linq;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Analysis {
    [Collection(RenderSingletonCollection.Name)]
    public class RmvpeResultTest : IDisposable {
        readonly UProject project = new UProject();
        readonly UVoicePart part = new UVoicePart();

        public RmvpeResultTest() {
            Format.Ustx.AddDefaultExpressions(project);
            // At 125 BPM and 480 PPQ, one tick is 1 ms and one RMVPE frame is 10 ticks.
            project.tempos[0].bpm = 125;
            project.timeAxis.BuildSegments(project);
            project.parts.Add(part);
            DocManager.Inst.CommandSink = cmd => {
                if (cmd is MergedSetCurveCommand curveCmd) {
                    OpenUtau.Test.Core.TestCommandRunner.Apply(project, curveCmd);
                }
            };
        }

        public void Dispose() => DocManager.Inst.CommandSink = null;

        UNote AddNote(int tone, int position, int duration) {
            var note = UNote.Create();
            note.tone = tone;
            note.position = position;
            note.duration = duration;
            part.notes.Add(note);
            return note;
        }

        UCurve Apply(float[] midi) {
            new RmvpeResult { MidiPitch = midi }.ApplyToPart(project, part);
            return Assert.Single(part.curves, curve => curve.abbr == Format.Ustx.PITD);
        }

        [Fact]
        public void SkipsNoteEndingBeforeFirstCurveTick() {
            AddNote(60, 1, 3);
            // Place a voiced frame inside the note even though no PITD grid point fits.
            new RmvpeResult { MidiPitch = new[] { 60.5f } }.ApplyToPart(project, part, offsetMs: 1);

            Assert.Empty(part.curves);
        }

        [Fact]
        public void InterpolatesLongUnvoicedConsonantAcrossConnectedNotes() {
            AddNote(60, 0, 200);
            AddNote(60, 200, 200);
            var midi = Enumerable.Repeat(float.NaN, 40).ToArray();
            Array.Fill(midi, 60.25f, 0, 11);
            Array.Fill(midi, 61.25f, 30, 10);

            var curve = Apply(midi);

            Assert.Equal(25, curve.Sample(0));
            // Allow for curve simplification around the interpolated midpoint.
            Assert.InRange(curve.Sample(200), 69, 81);
            Assert.Equal(125, curve.Sample(390));
        }

        [Fact]
        public void RestSeparatesRunsAndKeepsUnvoicedEdgesLocal() {
            AddNote(60, 0, 150);
            AddNote(60, 250, 150);
            var midi = Enumerable.Repeat(float.NaN, 40).ToArray();
            midi[5] = 60.5f;
            midi[20] = 65; // A pitch detected in the rest must not affect either run.
            midi[35] = 59.5f;

            var curve = Apply(midi);

            Assert.Equal(50, curve.Sample(140));
            Assert.Equal(0, curve.Sample(200));
            Assert.Equal(-50, curve.Sample(260));
        }

        [Fact]
        public void SubtractsSnappedPortamentoFromAbsolutePitch() {
            AddNote(60, 0, 200);
            var next = AddNote(62, 200, 200);
            next.pitch.AddPoint(new PitchPoint(-50, 0, PitchPointShape.l));
            next.pitch.AddPoint(new PitchPoint(50, 0));

            var curve = Apply(Enumerable.Repeat(61.25f, 40).ToArray());

            // The base pitch moves from 60 to 62 through 61 at the note boundary.
            Assert.Equal(125, curve.Sample(100));
            Assert.Equal(25, curve.Sample(200));
            Assert.Equal(-75, curve.Sample(300));
        }

        [Fact]
        public void EntirelyUnvoicedRunDoesNotWritePitch() {
            AddNote(60, 0, 200);
            var result = new RmvpeResult { MidiPitch = Enumerable.Repeat(float.NaN, 20).ToArray() };

            result.ApplyToPart(project, part);

            Assert.Empty(part.curves);
        }
    }
}
