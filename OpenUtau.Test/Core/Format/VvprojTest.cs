using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using Xunit;

using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format {
    public class VvprojTest {
        readonly string basePath;

        public VvprojTest() {
            var dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            basePath = Path.Join(dir, "Files", "Vvproj");
            // 仓库里没有 vvproj 的样例目录，测试时自己建一个。
            Directory.CreateDirectory(basePath);
        }

        UProject BuildProject() {
            var project = new UProject();
            Ustx.AddDefaultExpressions(project);
            project.timeSignatures = new() { new UTimeSignature(0, 4, 4), new UTimeSignature(4, 3, 4) };
            project.tempos = new() { new UTempo(0, 120.0), new UTempo(960, 90.0) };
            // 去掉 new UProject() 自带的空 Track1。
            project.tracks.Clear();
            var track = new UTrack(project) { TrackNo = 0, TrackName = "Vocal", Singer = USinger.CreateMissing("Test") };
            project.tracks.Add(track);
            var part = new UVoicePart { trackNo = 0, position = 0, name = "Part" };
            var n1 = project.CreateNote(60, 240, 240);
            n1.lyric = "よ";
            part.notes.Add(n1);
            var n2 = project.CreateNote(62, 480, 240);
            n2.lyric = "ろ";
            part.notes.Add(n2);
            // 延续音在 OpenUtau 里是 "+~"，导出时应还原成 VOICEVOX 的 "-"。
            var n3 = project.CreateNote(62, 720, 240);
            n3.lyric = "+~";
            part.notes.Add(n3);
            part.Duration = 960;
            project.parts.Add(part);
            // 第二条音轨只有音频，导出时必须被丢弃。
            var audioTrack = new UTrack(project) { TrackNo = 1, TrackName = "Instrumental" };
            project.tracks.Add(audioTrack);
            var wavePart = new UWavePart { trackNo = 1, FilePath = "instrumental.wav", fileDurationMs = 2000 };
            project.parts.Add(wavePart);
            project.ValidateFull();
            return project;
        }

        [Fact]
        public void ExportDropsAudioTracksAndUsesZundamon() {
            var project = BuildProject();
            string path = Path.Combine(basePath, "_debug_vvproj.vvproj");
            try {
                Vvproj.Save(path, project);

                Assert.Equal(ProjectFormats.Vvproj, Formats.DetectProjectFormat(path));

                var root = JsonNode.Parse(File.ReadAllText(path));
                Assert.Equal("0.25.2", root["appVersion"].GetValue<string>());
                var song = root["song"];
                Assert.Equal(480, song["tpqn"].GetValue<int>());
                Assert.Equal(2, song["tempos"].AsArray().Count);
                // barPosition 4 → measureNumber 5
                Assert.Equal(5, song["timeSignatures"][1]["measureNumber"].GetValue<int>());

                // 音频轨被丢弃，只剩一条人声轨。
                var tracks = song["tracks"].AsObject();
                Assert.Single(tracks);
                Assert.Single(song["trackOrder"].AsArray());
                var track = tracks.First().Value;
                Assert.Equal(3003, track["singer"]["styleId"].GetValue<int>());
                Assert.Equal("074fc39e-678b-4c13-8916-ffca8d505d1d", track["singer"]["engineId"].GetValue<string>());

                var notes = track["notes"].AsArray();
                Assert.Equal(3, notes.Count);
                Assert.Equal(240, notes[0]["position"].GetValue<int>());
                Assert.Equal(60, notes[0]["noteNumber"].GetValue<int>());
                Assert.Equal("よ", notes[0]["lyric"].GetValue<string>());
                Assert.Equal("-", notes[2]["lyric"].GetValue<string>());
            } finally {
                if (File.Exists(path)) {
                    File.Delete(path);
                }
            }
        }

        [Fact]
        public void ImportRoundTripsNotesAndTiming() {
            var project = BuildProject();
            string path = Path.Combine(basePath, "_debug_vvproj_roundtrip.vvproj");
            try {
                Vvproj.Save(path, project);
                var loaded = Vvproj.Load(path);

                // 只回来一条音轨（音频轨不支持），没有残留的空 Track1。
                var track = Assert.Single(loaded.tracks);
                Assert.Equal("Vocal", track.TrackName);
                var part = Assert.Single(loaded.parts.OfType<UVoicePart>());
                var loadedNotes = part.notes.OrderBy(n => n.position).ToList();
                Assert.Equal(3, loadedNotes.Count);
                Assert.Equal(60, loadedNotes[0].tone);
                Assert.Equal(240, loadedNotes[0].position);
                Assert.Equal("よ", loadedNotes[0].lyric);
                Assert.Equal("+~", loadedNotes[2].lyric);
                Assert.Equal(2, loaded.tempos.Count);
                Assert.Equal(90.0, loaded.tempos[1].bpm, 3);
                Assert.Equal(960, loaded.tempos[1].position);
                Assert.Equal(4, loaded.timeSignatures[1].barPosition);
                Assert.Equal(3, loaded.timeSignatures[1].beatPerBar);
            } finally {
                if (File.Exists(path)) {
                    File.Delete(path);
                }
            }
        }
    }
}
