using System.Collections.Generic;
using System.IO;
using System.Linq;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Format {
    public class MidiWriterTest {
        static IEnumerable<(int, int, int)> Values(List<UTimeSignature> timeSignatures) {
            return timeSignatures.Select(t => (t.barPosition, t.beatPerBar, t.beatUnit));
        }

        static List<UTimeSignature> Parse(short ppq, params (long, TimeSignature)[] changes) {
            var midi = new MidiFile(new TrackChunk()) { TimeDivision = new TicksPerQuarterNoteTimeDivision(ppq) };
            using (var manager = midi.ManageTempoMap()) {
                foreach (var (time, timeSignature) in changes) {
                    manager.SetTimeSignature(time, timeSignature);
                }
            }
            return MidiWriter.ParseTimeSignatures(midi.GetTempoMap(), ppq);
        }

        [Fact]
        public void ParseTimeSignaturesCountsBarsOfAnyLength() {
            var timeSignatures = Parse(960,
                (0, new TimeSignature(5, 8)),
                (2400, new TimeSignature(3, 4)),
                (5280, new TimeSignature(7, 8)),
                (12000, new TimeSignature(4, 4)));

            Assert.Equal(new[] { (0, 5, 8), (1, 3, 4), (2, 7, 8), (4, 4, 4) }, Values(timeSignatures));
        }

        [Fact]
        public void ParseTimeSignaturesAllowsChangesSlightlyOffTheBarLine() {
            // The first bar is 87.5 ticks long, so the changes after it cannot be exact.
            var timeSignatures = Parse(100,
                (0, new TimeSignature(7, 32)),
                (88, new TimeSignature(3, 4)),
                (388, new TimeSignature(7, 32)),
                (475, new TimeSignature(4, 4)));

            Assert.Equal(new[] { (0, 7, 32), (1, 3, 4), (2, 7, 32), (3, 4, 4) }, Values(timeSignatures));
        }

        [Fact]
        public void SaveKeepsTimeSignaturePositions() {
            var project = new UProject {
                timeSignatures = new() {
                    new UTimeSignature(0, 5, 8),
                    new UTimeSignature(1, 3, 4),
                    new UTimeSignature(2, 7, 16),
                    new UTimeSignature(5, 4, 4),
                },
            };
            string file = Path.GetTempFileName();
            try {
                MidiWriter.Save(file, project);

                var changes = MidiFile.Read(file).GetTempoMap().GetTimeSignatureChanges();

                Assert.Equal(new long[] { 0, 1200, 2640, 5160 }, changes.Select(c => c.Time));
            } finally {
                File.Delete(file);
            }
        }
    }
}
