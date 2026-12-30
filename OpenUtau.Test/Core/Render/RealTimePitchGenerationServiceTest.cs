using System.Linq;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Doc;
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
            var ids = notes.Select(n => n.Id).ToArray();

            var one = new SetNoteExpressionCommand(project, track, part, notes[0], "shft", new float?[] { 2 });
            var several = new SetNotesSameExpressionCommand(project, track, part, notes.Take(2), "shft", 2);
            // The UI builds the commands from ids alone.
            var oneById = new SetNoteExpressionCommand(part.Id, ids[0], "shft", new float?[] { 2 });
            var severalById = new SetNotesSameExpressionCommand(part.Id, ids.Take(2), "shft", 2);
            var ofPhoneme = new SetPhonemeExpressionCommand(part.Id, ids[1], 0, "shft", 2);

            Assert.Equal(new[] { ids[0] }, RealTimePitchGenerationService.ToneShiftNotes(one));
            Assert.Equal(ids.Take(2), RealTimePitchGenerationService.ToneShiftNotes(several));
            Assert.Equal(new[] { ids[0] }, RealTimePitchGenerationService.ToneShiftNotes(oneById));
            Assert.Equal(ids.Take(2), RealTimePitchGenerationService.ToneShiftNotes(severalById));
            Assert.Equal(new[] { ids[1] }, RealTimePitchGenerationService.ToneShiftNotes(ofPhoneme));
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
        public void SupportsPartialRetake_OnlyDiffSinger() {
            // A null retakeMask from DiffSinger means the whole phrase was meant to be written back.
            Assert.True(((IRenderer)new DiffSingerRenderer()).SupportsPartialRetake);
            Assert.False(((IRenderer)new VoicevoxRenderer()).SupportsPartialRetake);
            Assert.False(((IRenderer)new EnunuRenderer()).SupportsPartialRetake);
        }

        [Fact]
        public void SupportsToneShift_OnlyForRenderersThatUseIt() {
            var (project, _, _) = PhraseSourceHashTest.BuildFixture();
            var doc = MutableProjectBridge.FromMutable(project);

            // Voicevox sings in the shifted key, Enunu receives it as a style shift flag.
            Assert.True(RealTimePitchGenerationService.SupportsToneShift(new VoicevoxRenderer(), doc));
            Assert.True(RealTimePitchGenerationService.SupportsToneShift(new EnunuRenderer(), doc));
            // DiffSinger only has the tone shift curve, which is added after the pitch model.
            Assert.False(RealTimePitchGenerationService.SupportsToneShift(new DiffSingerRenderer(), doc));
            Assert.False(RealTimePitchGenerationService.SupportsToneShift(null, doc));
        }

        [Fact]
        public void SupportsToneShift_NeedsTheExpressionInTheProject() {
            var doc = MutableProjectBridge.FromMutable(new Ustx.UProject());

            Assert.False(RealTimePitchGenerationService.SupportsToneShift(new VoicevoxRenderer(), doc));
        }
    }
}
