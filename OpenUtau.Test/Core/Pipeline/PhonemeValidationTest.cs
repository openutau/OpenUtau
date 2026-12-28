using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.WorkGraph;
using Xunit;

namespace OpenUtau.Core.Pipeline {
    public class PhonemeValidationTest {
        class TestSinger : USinger {
            public TestSinger() {
                found = true;
                loaded = true;
            }
            public override string Id => "phoneme-validation-test-singer";
            public override IList<USubbank> Subbanks => new USubbank[0];
            public override bool TryGetOto(string phoneme, out UOto oto) {
                oto = UOto.OfDummy(phoneme);
                oto.Preutter = 100;
                oto.Overlap = 40;
                return true;
            }
        }

        static (UProject project, UTrack track, UVoicePart part) Fixture(params (int position, int duration, string lyric)[] notes) {
            var project = new UProject();
            Format.Ustx.AddDefaultExpressions(project);
            var track = project.tracks[0];
            track.Singer = new TestSinger();
            var part = new UVoicePart();
            project.parts.Add(part);
            foreach (var (position, duration, lyric) in notes) {
                var note = UProject.CreateDefaultNote(60, position, duration);
                note.lyric = lyric;
                part.notes.Add(note);
            }
            return (project, track, part);
        }

        static LivePhonemeSnapshot Validate(UProject project, UVoicePart part, params RawPhonemeEntry[] raw) {
            var doc = Doc.MutableProjectBridge.FromMutable(project);
            var partDoc = (Doc.VoicePartDoc)doc.Parts[0];
            var singer = project.tracks[0].Singer;
            var layout = PartNoteLayout.Build(partDoc, doc.TimeAxis, Doc.SingerSnapshot.FromSinger(singer));
            return DocValidationPipeline.ValidatePhonemes(doc, doc.Tracks[0], partDoc, layout, singer, raw);
        }

        [Fact]
        public void DurationErrorClearsWhenPhonemeMovedBackIntoNote() {
            var (project, _, part) = Fixture((0, 120, "a"));
            var note = part.notes.First();
            var raw = TestPhrases.Raw(note, 60);

            // Dragging the phoneme beyond the end of the note makes its duration non-positive.
            note.phonemeOverrides.Add(new UPhonemeOverride { index = 0, offset = 70 });
            var phoneme = Assert.Single(Validate(project, part, raw).Phonemes);
            Assert.True(phoneme.Error);
            Assert.Equal("Phoneme duration is not positive.", phoneme.ErrorException?.Message);

            // Moving it back clears the error without phonemizing again.
            note.phonemeOverrides.Clear();
            phoneme = Assert.Single(Validate(project, part, raw).Phonemes);
            Assert.False(phoneme.Error);
            Assert.Equal(60, phoneme.Duration);
        }

        [Fact]
        public void PhonemesFillExtendedNotesAndYieldToTheNext() {
            // At 120 BPM, 480 ticks = 500 ms. The second note extends the first.
            var (project, track, part) = Fixture((0, 480, "a"), (480, 240, "+"), (720, 48, "b"), (768, 480, "c"));
            var notes = part.notes.ToArray();
            var phonemes = TestPhrases.Phonemes(project, track, part,
                TestPhrases.Raw(notes[0]), TestPhrases.Raw(notes[2]), TestPhrases.Raw(notes[3])).Phonemes;

            Assert.Equal(new[] { 720, 48, 480 }, phonemes.Select(p => p.Duration));
            Assert.Equal(new[] { false, true, true }, phonemes.Select(p => p.Adjacent));
            Assert.Equal(100, phonemes[1].Preutter, 3);
            // The third can't reach back further than the 50 ms phoneme before it.
            Assert.InRange(phonemes[2].Preutter, 1, 50);
            Assert.Equal(phonemes[2].Preutter, phonemes[1].TailIntrude, 3);
        }

        [Fact]
        public void OverlappingNotesAreErrors() {
            var (project, _, part) = Fixture((0, 480, "a"), (240, 480, "b"));
            var phonemes = Validate(project, part, part.notes.Select(n => TestPhrases.Raw(n)).ToArray()).Phonemes;
            Assert.Equal(new[] { false, true }, phonemes.Select(p => p.Error));
            Assert.True(phonemes[1].ParentOverlapError);
        }
    }
}
