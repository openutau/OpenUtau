using System.Linq;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Enunu;
using OpenUtau.Core.Pipeline;
using OpenUtau.Core.Voicevox;
using Xunit;

namespace OpenUtau.Core.Render {
    public class RealTimePitchGenerationServiceTest {
        [Fact]
        public void ToneShiftNotes_ReturnsTheNotesOfToneShiftCommands() {
            var (project, track, part) = PhraseSourceHashTest.BuildFixture();
            var notes = part.notes.ToArray();

            var one = new SetNoteExpressionCommand(project, track, part, notes[0], "shft", new float?[] { 2 });
            var several = new SetNotesSameExpressionCommand(project, track, part, notes.Take(2), "shft", 2);
            var phoneme = part.phonemes.First();
            var ofPhoneme = new SetPhonemeExpressionCommand(project, track, part, phoneme, "shft", 2);

            Assert.Equal(new[] { notes[0] }, RealTimePitchGenerationService.ToneShiftNotes(one));
            Assert.Equal(notes.Take(2), RealTimePitchGenerationService.ToneShiftNotes(several));
            Assert.Equal(new[] { phoneme.Parent }, RealTimePitchGenerationService.ToneShiftNotes(ofPhoneme));
        }

        [Fact]
        public void ToneShiftNotes_IgnoresOtherExpressions() {
            var (project, track, part) = PhraseSourceHashTest.BuildFixture();
            var note = part.notes.First();

            var volume = new SetNoteExpressionCommand(project, track, part, note, "vol", new float?[] { 50 });
            var volumeOfNotes = new SetNotesSameExpressionCommand(project, track, part, new[] { note }, "vol", 50);

            Assert.Null(RealTimePitchGenerationService.ToneShiftNotes(volume));
            Assert.Null(RealTimePitchGenerationService.ToneShiftNotes(volumeOfNotes));
        }

        [Fact]
        public void SupportsToneShift_OnlyForRenderersThatUseIt() {
            var (project, _, _) = PhraseSourceHashTest.BuildFixture();

            // Voicevox sings in the shifted key, Enunu receives it as a style shift flag.
            Assert.True(RealTimePitchGenerationService.SupportsToneShift(new VoicevoxRenderer(), project));
            Assert.True(RealTimePitchGenerationService.SupportsToneShift(new EnunuRenderer(), project));
            // DiffSinger only has the tone shift curve, which is added after the pitch model.
            Assert.False(RealTimePitchGenerationService.SupportsToneShift(new DiffSingerRenderer(), project));
            Assert.False(RealTimePitchGenerationService.SupportsToneShift(null, project));
        }

        [Fact]
        public void SupportsToneShift_NeedsTheExpressionInTheProject() {
            var project = new Ustx.UProject();

            Assert.False(RealTimePitchGenerationService.SupportsToneShift(new VoicevoxRenderer(), project));
        }
    }
}
