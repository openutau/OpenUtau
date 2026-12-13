using System;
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
            note.vibrato = new UVibrato {
                depth = 10,
                length = 50,
                period = 100,
            };
            part.notes.Add(note);
            // A curve exercises the same part relative offset as the notes.
            var pitchCurve = new UCurve(project.expressions[Ustx.PITD]);
            for (int i = 0; i <= 480; i += 5) {
                pitchCurve.xs.Add(i);
                pitchCurve.ys.Add(i == 240 ? 100 : 0);
            }
            part.curves.Add(pitchCurve);
            project.parts.Add(part);
            project.ValidateFull();
            Assert.Single(project.tracks);

            // 120 BPM, 480 ticks per beat: one beat is 0.5 s.
            const double blicksPerTick = 705600000.0 / 480.0;
            string path = Path.Combine(basePath, "_debug_roundtrip.svp");
            try {
                SVP.Save(path, project);
                Assert.Equal(ProjectFormats.Svp, Formats.DetectProjectFormat(path));

                var raw = File.ReadAllText(path);
                var root = System.Text.Json.Nodes.JsonNode.Parse(raw);
                Assert.Equal(1, root["tracks"].AsArray().Count);

                // onsets and curve points are relative to blickOffset (= part.position),
                // so neither may carry the part offset a second time.
                var mainRef = root["tracks"][0]["mainRef"];
                Assert.Equal((long)Math.Round(240 * blicksPerTick), mainRef["blickOffset"].GetValue<long>());
                var mainGroup = root["tracks"][0]["mainGroup"];
                var rawNote = mainGroup["notes"][0];
                Assert.Equal(0, rawNote["onset"].GetValue<long>());
                Assert.Equal((long)Math.Round(480 * blicksPerTick), rawNote["duration"].GetValue<long>());
                // tF0VbrStart is in seconds, not milliseconds.
                Assert.Equal(0.25, rawNote["systemAttributes"]["tF0VbrStart"].GetValue<double>(), 2);
                var points = mainGroup["parameters"]["pitchDelta"]["points"].AsArray();
                Assert.Equal(0, points[0].GetValue<long>());
                Assert.Equal((long)Math.Round(480 * blicksPerTick), points[points.Count - 2].GetValue<long>());

                var loaded = SVP.Load(path);
                var loadedTrack = Assert.Single(loaded.tracks);
                Assert.Equal("Vocal", loadedTrack.TrackName);
                var loadedPart = Assert.Single(loaded.parts.OfType<UVoicePart>());
                Assert.Equal(240, loadedPart.position);
                var loadedNote = Assert.Single(loadedPart.notes);
                Assert.Equal(0, loadedNote.position);
                Assert.Equal(60, loadedNote.tone);
                Assert.Equal(480, loadedNote.duration);
                Assert.Equal("a [ka]", loadedNote.lyric);
                Assert.Equal(50, loadedNote.vibrato.length, 1);
                Assert.Equal(120.0, Assert.Single(loaded.tempos).bpm, 3);
            } finally {
                if (File.Exists(path)) {
                    File.Delete(path);
                }
            }
        }
        [Fact]
        public void Sv1ExportWritesSv1DialectAndRoundTrips() {
            var project = new UProject();
            Ustx.AddDefaultExpressions(project);
            project.timeSignatures = new() { new UTimeSignature(0, 4, 4) };
            project.tempos = new() { new UTempo(0, 120.0) };
            project.tracks.Clear();
            var track = new UTrack(project) { TrackNo = 0, TrackName = "Vocal", Singer = USinger.CreateMissing("Test") };
            project.tracks.Add(track);
            var part = new UVoicePart { trackNo = 0, position = 0, name = "Part" };
            part.Duration = 960;
            var note = project.CreateNote(60, 0, 480);
            note.lyric = "a [ka]";
            part.notes.Add(note);
            project.parts.Add(part);
            project.ValidateFull();

            string path = Path.Combine(basePath, "_debug_sv1.svp");
            try {
                SVP.SaveSv1(path, project);

                // An SV1 project has to be detected as Svp (not Sv2), otherwise the
                // importer takes the isSv2:false branch.
                Assert.Equal(ProjectFormats.Svp, Formats.DetectProjectFormat(path));

                var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path));
                Assert.Equal(113, root["version"].GetValue<int>());
                // None of the SV2 only fields may appear.
                var raw = File.ReadAllText(path);
                foreach (var key in new[] { "mouthOpening", "pitchControls", "musicalType", "pitchTakes", "timbreTakes", "vocalModes", "blickAbsoluteBegin" }) {
                    Assert.DoesNotContain($"\"{key}\"", raw);
                }
                var group = root["tracks"][0]["mainGroup"];
                Assert.True(group["parameters"]["pitchDelta"] != null);
                Assert.True(group["parameters"]["toneShift"] != null);
                Assert.Single(group["notes"].AsArray());

                var loaded = SVP.Load(path);
                var loadedPart = Assert.Single(loaded.parts.OfType<UVoicePart>());
                var loadedNote = Assert.Single(loadedPart.notes);
                Assert.Equal(60, loadedNote.tone);
                Assert.Equal(480, loadedNote.duration);
                Assert.Equal("a [ka]", loadedNote.lyric);
            } finally {
                if (File.Exists(path)) {
                    File.Delete(path);
                }
            }
        }
    }
}
