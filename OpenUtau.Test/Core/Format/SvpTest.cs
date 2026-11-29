using System.IO;
using System.Linq;
using System.Reflection;
using Xunit;

using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format {
    public class SvpTest {
        readonly string basePath;

        public SvpTest() {
            var dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            basePath = Path.Join(dir, "Files", "Svp");
        }

        UWavePart LoadWavePart(string file) {
            var project = SVP.Load(Path.Join(basePath, file));
            return Assert.Single(project.parts.OfType<UWavePart>());
        }

        [Fact]
        public void AudioTrackLoads() {
            // A wave part with no peaks crashes the part control that binds to them,
            // and one with no duration renders as zero length.
            var part = LoadWavePart("instrumental.svp");

            Assert.NotNull(part.Peaks);
            Assert.DoesNotContain("[Missing]", part.DisplayName);
            Assert.True(part.fileDurationMs > 0);
            Assert.True(part.Duration > 0);
        }

        [Fact]
        public void MissingAudioKeepsDeclaredDuration() {
            // The SVP declares the audio length, so a track whose file is absent keeps
            // its place and its length instead of being dropped on import.
            var part = LoadWavePart("missing-audio.svp");

            Assert.NotNull(part.Peaks);
            Assert.Contains("[Missing]", part.DisplayName);
            Assert.Equal(50, part.fileDurationMs, 3);
            Assert.True(part.Duration > 0);
        }

        [Fact]
        public void ExportRoundTripsNotesAndTiming() {
            var project = new UProject();
            Ustx.AddDefaultExpressions(project);
            project.timeSignatures = new() { new UTimeSignature(0, 4, 4) };
            project.tempos = new() { new UTempo(0, 120.0) };
            project.tracks.Clear();
            var track = new UTrack(project) { TrackNo = 0, TrackName = "Vocal", Singer = USinger.CreateMissing("Test") };
            project.tracks.Add(track);
            var part = new UVoicePart { trackNo = 0, position = 240, name = "Part" };
            part.Duration = 960;
            var note = project.CreateNote(60, 0, 480);
            note.lyric = "a [ka]";
            part.notes.Add(note);
            project.parts.Add(part);
            project.ValidateFull();
            Assert.Single(project.tracks);

            string path = Path.Combine(basePath, "_debug_roundtrip.svp");
            try {
                SVP.Save(path, project);
                Assert.Equal(ProjectFormats.Svp, Formats.DetectProjectFormat(path));

                var raw = File.ReadAllText(path);
                var root = System.Text.Json.Nodes.JsonNode.Parse(raw);
                Assert.Equal(1, root["tracks"].AsArray().Count);

                var loaded = SVP.Load(path);
                var loadedTrack = Assert.Single(loaded.tracks);
                Assert.Equal("Vocal", loadedTrack.TrackName);
                var loadedPart = Assert.Single(loaded.parts.OfType<UVoicePart>());
                Assert.Equal(240, loadedPart.position);
                var loadedNote = Assert.Single(loadedPart.notes);
                Assert.Equal(60, loadedNote.tone);
                Assert.Equal(480, loadedNote.duration);
                Assert.Equal("a [ka]", loadedNote.lyric);
                Assert.Equal(120.0, Assert.Single(loaded.tempos).bpm, 3);
            } finally {
                if (File.Exists(path)) {
                    File.Delete(path);
                }
            }
        }
    }
}
