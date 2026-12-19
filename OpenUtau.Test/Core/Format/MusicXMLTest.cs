using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using Xunit;

using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format {
    public class MusicXMLTest {
        readonly ITestOutputHelper output;
        string basePath;

        public MusicXMLTest(ITestOutputHelper output){
            this.output = output;
            var dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            basePath = Path.Join(dir, "Files", "MusicXML");
        }

        static void Pairwise<T>(IEnumerable<T> enumerable, Action<T, T> action){
            var enumerator = enumerable.GetEnumerator();
            if(!enumerator.MoveNext()) return;
            var prev = enumerator.Current;
            while(enumerator.MoveNext()){
                action(prev, enumerator.Current);
                prev = enumerator.Current;
            }
        }

        /// <summary>
        /// Assert that all notes in a part are legato,
        /// which means that there is no gap between two notes.
        /// </summary>
        /// <param name="part"></param>
        static void AssertLegato(UVoicePart part){
            Pairwise(part.notes, (n1, n2) => {
                Assert.Equal(n1.duration, n2.position - n1.position);
            });
        }

        [Fact]
        public void PitchesTest() {
            var project = MusicXML.LoadProject(Path.Join(basePath,"01a-Pitches-Pitches.musicxml"));
            var part = project.parts.First() as UVoicePart;
            int[] tonesOrig = new int[]{
                43, 45, 47, 48,
                50, 52, 53, 55,
                57, 59, 60, 62,
                64, 65, 67, 69,
                71, 72, 74, 76,
                77, 79, 81, 83,
                84, 86, 88, 89,
                91, 93, 95, 96,
            };
            int[] tones = tonesOrig
                .Concat(tonesOrig.Select(t => t+1))
                .Concat(tonesOrig.Select(t => t-1))
                .Concat(new int[]{64, 65, 67, 69, 71, 72, 74, 76, 74, 70, 73, 73, 73, 73})
                .ToArray();

            Assert.Equal(0, part.position);
            AssertLegato(part);
            Assert.Equal(0, part.notes.First().position);
            foreach(var (n, t) in part.notes.Zip(tones)){
                Assert.Equal(480, n.duration);
                Assert.Equal(t, n.tone);
            }
        }

        [Fact]
        public void RestsTest(){
            var project = MusicXML.LoadProject(Path.Join(basePath,"02a-Rests-Durations.musicxml"));
            var part = project.parts.First() as UVoicePart;
            Assert.Empty(part.notes);
        }

        [Fact]
        public void PitchedRestsTest(){
            var project = MusicXML.LoadProject(Path.Join(basePath,"02b-Rests-PitchedRests.musicxml"));
            var part = project.parts.First() as UVoicePart;
            Assert.Empty(part.notes);
        }

        [Fact]
        public void MultimeasureTimeSignaturesRestsTest(){
            var project = MusicXML.LoadProject(Path.Join(basePath,"02d-Rests-Multimeasure-TimeSignatures.musicxml"));
            var part = project.parts.First() as UVoicePart;
            Assert.Single(part.notes);
            Assert.Equal((2*4+3*3+2*2+2*4)*480, part.notes.First().position);
            Assert.Equal(4*480, part.notes.First().duration);
        }

        [Fact]
        public void RhythmDurationsTest(){
            var project = MusicXML.LoadProject(Path.Join(basePath,"03aa-Rhythm-Durations.musicxml"));
            var part = project.parts.First() as UVoicePart;

            Assert.Equal(0, part.notes.First().position);
            AssertLegato(part);
            var baseLengths = new int[] {128, 64, 32, 16, 8, 4, 2, 1, 1};
            var lengths = baseLengths.Select(l => l*30)
                .Concat(baseLengths.Select(l => l*45))
                .Concat(baseLengths.Skip(2).Select(l => l*105))
                .ToArray();
            foreach(var (n, l) in part.notes.Zip(lengths)){
                Assert.Equal(72, n.tone);
                Assert.Equal(l, n.duration);
            }
        }

        [Fact]
        public void RhythmDivisionChangeTest() {
            var project = MusicXML.LoadProject(Path.Join(basePath, "03c-Rhythm-DivisionChange.musicxml"));
            var part = project.parts.First() as UVoicePart;

            Assert.Equal(0, part.notes.First().position);
            AssertLegato(part);
            var durations = new int[] { 480, 480, 480, 480, 960, 960 };
            Assert.Equal(durations, part.notes.Select(n => n.duration).ToArray());
            Assert.All(part.notes, n => Assert.Equal(72, n.tone));
        }

        [Fact]
        public void RhythmBackupTest() {
            var project = MusicXML.LoadProject(Path.Join(basePath, "03b-Rhythm-Backup.musicxml"));
            var part = project.parts.First() as UVoicePart;
            var uNotes = part.notes
                .OrderBy(n => n.position)
                .ThenBy(n => n.tone)
                .ToList();

            var positions = new int[] { 0, 480, 480, 960 };
            var tones = new int[] { 60, 57, 60, 57 };

            Assert.Equal(4, part.notes.Count());
            foreach (var (n, p) in uNotes.Zip(positions)) {
                Assert.Equal(p, n.position);
                Assert.Equal(480, n.duration);
            }
            foreach (var (n, t) in uNotes.Zip(tones)) {
                Assert.Equal(t, n.tone);
            }
        }

        [Fact]
        public void TieTest() {
            var project = MusicXML.LoadProject(Path.Join(basePath, "33b-Spanners-Tie.musicxml"));
            var part = project.parts.First() as UVoicePart;

            Assert.Equal(1, part.notes.Count());
            var note = part.notes.First();
            Assert.Equal(0, note.position);
            Assert.Equal(480*8, note.duration);
        }

        [Fact]
        public void ChordsTest() {
            var project = MusicXML.LoadProject(Path.Join(basePath, "21c-Chords-ThreeNotesDuration.musicxml"));
            var part = project.parts.First() as UVoicePart;
            var positions = new int[] {
                0, 0, 0,
                720, 720,
                960, 960, 960,
                1440, 1440, 1440,
                1920, 1920, 1920,
                2400, 2400, 2400,
                2880, 2880, 2880,
            };

            var durations = new int[] {
                720, 720, 720,
                240, 240,
                480, 480, 480,
                480, 480, 480,
                480, 480, 480,
                480, 480, 480,
                960, 960, 960,
            };

            foreach (var (n, p) in part.notes.Zip(positions)) {
                Assert.Equal(p, n.position);
            }
            foreach (var (n, d) in part.notes.Zip(durations)) {
                Assert.Equal(d, n.duration);
            }
        }

        [Fact]
        public void SoundWithoutTempoTest() {
            // <sound dynamics="..."/> without a tempo attribute must not set the tempo.
            var project = MusicXML.LoadProject(Path.Join(basePath, "sound-dynamics-without-tempo.musicxml"));
            var tempos = project.tempos.Select(t => (t.position, t.bpm)).ToArray();
            Assert.Equal(new[] { (0, 100.0), (480 * 4 * 2, 80.0) }, tempos);
        }

        [Fact]
        public void LyricsTest(){
            var project = MusicXML.LoadProject(Path.Join(basePath, "61a-Lyrics.musicxml"));
            var part = project.parts.First() as UVoicePart;
            Assert.Equal(0, part.notes.First().position);
            AssertLegato(part);
            var notesList = part.notes.ToList();
            foreach(var n in notesList[..^1]){
                Assert.Equal(69, n.tone);
                Assert.Equal(480, n.duration);
            }
            Assert.Equal(69, notesList[^1].tone);
            Assert.Equal(960, notesList[^1].duration);
            Assert.Equal("Tralali", notesList[0].lyric);
            Assert.Equal("+", notesList[1].lyric);
            Assert.Equal("+", notesList[2].lyric);
            Assert.Equal("Ja!", notesList[3].lyric);
            Assert.Equal("Trara!", notesList[5].lyric);
            Assert.Equal("+", notesList[7].lyric);
            Assert.Equal("Bah!", notesList[9].lyric);
        }

        static string WriteTempXml(string measures) {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".musicxml");
            File.WriteAllText(path, @"<?xml version=""1.0"" encoding=""UTF-8""?>
<score-partwise version=""4.0"">
  <part-list><score-part id=""P1""><part-name>Voice</part-name></score-part></part-list>
  <part id=""P1"">" + measures + @"</part>
</score-partwise>");
            return path;
        }

        static UProject LoadFromMeasures(string measures) {
            var path = WriteTempXml(measures);
            try {
                return MusicXML.LoadProject(path);
            } finally {
                File.Delete(path);
            }
        }

        [Fact]
        public void EmptyMeasureTest() {
            foreach (var measures in new[] {
                @"<measure number=""1""></measure>",
                @"<measure number=""1""/>",
                @"<measure number=""1""/><measure number=""2""/>",
            }) {
                var project = LoadFromMeasures(measures);
                Assert.Empty(((UVoicePart)project.parts.First()).notes);
            }
        }

        [Fact]
        public void EmptyFirstMeasureTest() {
            var project = LoadFromMeasures(@"
<measure number=""1""/>
<measure number=""2"">
  <attributes><divisions>2</divisions></attributes>
  <note><pitch><step>C</step><octave>4</octave></pitch><duration>2</duration></note>
</measure>");
            var note = ((UVoicePart)project.parts.First()).notes.Single();
            Assert.Equal(project.resolution, note.duration);
        }

        [Fact]
        public void MeasureWithoutAttributesTest() {
            var project = LoadFromMeasures(@"
<measure number=""1"">
  <note><pitch><step>C</step><octave>4</octave></pitch><duration>1</duration></note>
</measure>");
            var note = ((UVoicePart)project.parts.First()).notes.Single();
            Assert.Equal(60, note.tone);
            // Divisions fall back to 1, i.e. a quarter note.
            Assert.Equal(project.resolution, note.duration);
        }

        [Fact]
        public void DivisionsInheritedTest() {
            var project = LoadFromMeasures(@"
<measure number=""1"">
  <attributes><divisions>4</divisions></attributes>
  <note><pitch><step>C</step><octave>4</octave></pitch><duration>4</duration></note>
</measure>
<measure number=""2"">
  <note><pitch><step>D</step><octave>4</octave></pitch><duration>4</duration></note>
</measure>");
            var notes = ((UVoicePart)project.parts.First()).notes.ToList();
            Assert.Equal(2, notes.Count);
            Assert.All(notes, n => Assert.Equal(project.resolution, n.duration));
        }

        const string ScoreHeader = @"<?xml version=""1.0"" encoding=""UTF-8""?>
<score-partwise version=""4.0"">
  <part-list><score-part id=""P1""><part-name>Voice</part-name></score-part></part-list>
  <part id=""P1"">";
        const string ScoreFooter = "</part></score-partwise>";

        static string Serialize<T>(T value) {
            var writer = new StringWriter();
            new System.Xml.Serialization.XmlSerializer(typeof(T)).Serialize(writer, value);
            return writer.ToString();
        }

        static T Deserialize<T>(string xml) {
            return (T)new System.Xml.Serialization.XmlSerializer(typeof(T)).Deserialize(new StringReader(xml));
        }

        [Fact]
        public void MeasureWriteXmlAttributesTest() {
            var measure = new MusicXMLSchema.ScorePartwisePartMeasure {
                Number = "3",
                Text = "X1",
                Implicit = MusicXMLSchema.YesNo.Yes,
                ImplicitSpecified = true,
                NonControlling = MusicXMLSchema.YesNo.No,
                NonControllingSpecified = true,
                Width = 12.5m,
                WidthSpecified = true,
                Id = "m3",
            };
            var xml = Serialize(measure);
            Assert.Contains("number=\"3\"", xml);
            Assert.Contains("text=\"X1\"", xml);
            Assert.Contains("implicit=\"yes\"", xml);
            Assert.Contains("non-controlling=\"no\"", xml);
            Assert.Contains("width=\"12.5\"", xml);
            Assert.Contains("id=\"m3\"", xml);

            var back = Deserialize<MusicXMLSchema.ScorePartwisePartMeasure>(xml);
            Assert.Equal("3", back.Number);
            Assert.Equal("X1", back.Text);
            Assert.True(back.ImplicitSpecified);
            Assert.Equal(MusicXMLSchema.YesNo.Yes, back.Implicit);
            Assert.True(back.NonControllingSpecified);
            Assert.Equal(MusicXMLSchema.YesNo.No, back.NonControlling);
            Assert.True(back.WidthSpecified);
            Assert.Equal(12.5m, back.Width);
            Assert.Equal("m3", back.Id);
        }

        [Fact]
        public void MeasureReadWidthIsCultureInvariantTest() {
            var original = CultureInfo.CurrentCulture;
            try {
                // In de-DE "." is the group separator, so a culture-sensitive parse reads "12.5" as 125.
                CultureInfo.CurrentCulture = new CultureInfo("de-DE");
                var measure = Deserialize<MusicXMLSchema.ScorePartwisePartMeasure>("<ScorePartwisePartMeasure number=\"1\" width=\"12.5\"/>");
                Assert.True(measure.WidthSpecified);
                Assert.Equal(12.5m, measure.Width);
            } finally {
                CultureInfo.CurrentCulture = original;
            }
        }

        [Fact]
        public void MeasureRoundTripKeepsContentOrderTest() {
            var score = Deserialize<MusicXMLSchema.ScorePartwise>(ScoreHeader + @"
<measure number=""1"">
  <attributes><divisions>2</divisions></attributes>
  <note><pitch><step>C</step><octave>4</octave></pitch><duration>2</duration></note>
  <backup><duration>2</duration></backup>
  <note><pitch><step>E</step><octave>4</octave></pitch><duration>2</duration></note>
</measure>
<measure number=""2""/>" + ScoreFooter);

            var xml = Serialize(score);
            var back = Deserialize<MusicXMLSchema.ScorePartwise>(xml);

            var measures = back.Part[0].Measure;
            Assert.Equal(2, measures.Count);
            Assert.Equal("1", measures[0].Number);
            Assert.Equal("2", measures[1].Number);
            Assert.Equal(
                new[] { typeof(MusicXMLSchema.Attributes), typeof(MusicXMLSchema.Note), typeof(MusicXMLSchema.Backup), typeof(MusicXMLSchema.Note) },
                measures[0].Content.Select(e => e.GetType()).ToArray());
            Assert.Empty(measures[1].Content);

            // Writing what was read is stable.
            Assert.Equal(xml, Serialize(back));
        }

        [Fact]
        public void MeasureRoundTripLoadsAsProjectTest() {
            var score = Deserialize<MusicXMLSchema.ScorePartwise>(ScoreHeader + @"
<measure number=""1"">
  <attributes><divisions>2</divisions></attributes>
  <note><pitch><step>C</step><octave>4</octave></pitch><duration>2</duration></note>
</measure>" + ScoreFooter);

            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".musicxml");
            using (var fs = File.Create(path)) {
                new System.Xml.Serialization.XmlSerializer(typeof(MusicXMLSchema.ScorePartwise)).Serialize(fs, score);
            }
            try {
                var project = MusicXML.LoadProject(path);
                var note = ((UVoicePart)project.parts.First()).notes.Single();
                Assert.Equal(60, note.tone);
                Assert.Equal(project.resolution, note.duration);
            } finally {
                File.Delete(path);
            }
        }
    }
}
