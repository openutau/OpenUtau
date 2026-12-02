using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format {
    /// <summary>
    /// VOICEVOX 的工程文件（.vvproj）读写。
    ///
    /// .vvproj 是纯 JSON：appVersion + talk（朗读用的音频条目）+ song（歌唱工程）。
    /// song 里 tpqn 固定 480（与 OpenUtau 的 resolution 相同，因此 tick 可以一一对应），
    /// 每条音轨是一个以 uuid 为键的对象，音符只有 position / duration / noteNumber / lyric
    /// 四个有效字段，没有参数曲线，也不支持音频轨。
    /// </summary>
    public static class Vvproj {
        // 导出时写入的 appVersion，跟 VOICEVOX 0.25.x 写出来的一致，仅作标记用途。
        const string kAppVersion = "0.25.2";
        // 导出默认替换成的歌手：俊达萌（ずんだもん）。engineId 是 VOICEVOX 引擎的固定 uuid，
        // styleId 3003 取自带 styleId 的 0.25.x 工程里的「ずんだもん・ノーマル」。
        const string kZundamonEngineId = "074fc39e-678b-4c13-8916-ffca8d505d1d";
        const int kZundamonStyleId = 3003;

        #region 导入

        public static UProject Load(string vvprojFilePath) {
            try {
                var json = File.ReadAllText(vvprojFilePath, Encoding.UTF8).TrimEnd('\0');
                var file = Json.Deserialize<VvFile>(json);
                if (file == null) {
                    throw new FileFormatException("Failed to parse vvproj file");
                }
                return ConvertToUstx(file, vvprojFilePath);
            } catch (Exception ex) {
                throw new FileFormatException($"Error loading vvproj file: {ex.Message}", ex);
            }
        }

        static UProject ConvertToUstx(VvFile file, string path) {
            var project = new UProject();
            Ustx.AddDefaultExpressions(project);
            // new UProject() 自带一条空的 Track1，不清掉的话会排在导入的音轨前面。
            project.tracks.Clear();
            project.FilePath = path;
            project.name = Path.GetFileNameWithoutExtension(path);

            var song = file.song;
            if (song == null) {
                // 只有朗读条目、没有歌唱工程的 vvproj，导出一个空工程即可。
                project.ValidateFull();
                return project;
            }

            // tpqn 与 OpenUtau 的 resolution 不一致时按比例缩放 tick。
            int tpqn = song.tpqn > 0 ? song.tpqn : project.resolution;
            double scale = (double)project.resolution / tpqn;

            if (song.tempos != null && song.tempos.Count > 0) {
                project.tempos = song.tempos
                    .Select(t => new UTempo((int)Math.Round(t.position * scale), t.bpm))
                    .ToList();
            }
            if (song.timeSignatures != null && song.timeSignatures.Count > 0) {
                // vvproj 的 measureNumber 从 1 开始，OpenUtau 的 barPosition 从 0 开始。
                project.timeSignatures = song.timeSignatures
                    .Select(t => new UTimeSignature(Math.Max(0, t.measureNumber - 1), t.beats, t.beatType))
                    .ToList();
            }

            var tracks = song.tracks ?? new Dictionary<string, VvTrack>();
            var order = song.trackOrder != null && song.trackOrder.Count > 0
                ? song.trackOrder.Where(tracks.ContainsKey).ToList()
                : tracks.Keys.ToList();
            foreach (string uuid in order) {
                var vvTrack = tracks[uuid];
                if (vvTrack?.notes == null || vvTrack.notes.Count == 0) {
                    continue;
                }
                int trackNo = project.tracks.Count;
                var track = new UTrack(project) {
                    TrackNo = trackNo,
                    TrackName = string.IsNullOrEmpty(vvTrack.name) ? $"VVTrack{trackNo + 1}" : vvTrack.name,
                    // VOICEVOX 的音色在 OpenUtau 里没有对应声库，标记成缺失歌手即可。
                    Singer = USinger.CreateMissing("VOICEVOX"),
                };
                project.tracks.Add(track);

                var part = new UVoicePart {
                    trackNo = trackNo,
                    position = 0,
                    name = track.TrackName,
                };
                foreach (var vvNote in vvTrack.notes) {
                    var note = project.CreateNote(
                        vvNote.noteNumber,
                        (int)Math.Round(vvNote.position * scale),
                        Math.Max(1, (int)Math.Round(vvNote.duration * scale)));
                    string lyric = vvNote.lyric ?? "";
                    // VOICEVOX 用 "-" 表示延续音，OpenUtau 里对应 "+~"。
                    note.lyric = lyric == "-" ? "+~" : lyric;
                    part.notes.Add(note);
                }
                part.Duration = Math.Max(1, part.notes.Max(n => n.End));
                part.AfterLoad(project, track);
                project.parts.Add(part);
            }

            project.ValidateFull();
            return project;
        }

        #endregion

        #region 导出

        /// <summary>
        /// 导出为 VOICEVOX 工程。音频轨（.wav 片段）会被整体丢弃，因为 VOICEVOX 的
        /// 歌唱工程里没有音频轨这一概念；每条音轨的歌手一律写成俊达萌。
        /// </summary>
        public static void Save(string vvprojFilePath, UProject project) {
            try {
                var root = new JsonObject {
                    ["appVersion"] = kAppVersion,
                    ["talk"] = new JsonObject {
                        ["audioKeys"] = new JsonArray(),
                        ["audioItems"] = new JsonObject(),
                    },
                    ["song"] = BuildSong(project),
                };
                File.WriteAllText(vvprojFilePath, Json.Serialize(root), new UTF8Encoding(false));
            } catch (Exception ex) {
                throw new FileFormatException($"Failed to save vvproj: {vvprojFilePath}", ex);
            }
        }

        static JsonObject BuildSong(UProject project) {
            var tempos = new JsonArray();
            foreach (var tempo in project.tempos) {
                tempos.Add(new JsonObject {
                    ["position"] = tempo.position,
                    ["bpm"] = tempo.bpm,
                });
            }
            var meters = new JsonArray();
            foreach (var ts in project.timeSignatures) {
                meters.Add(new JsonObject {
                    // OpenUtau 从 0 计小节，vvproj 从 1 计。
                    ["measureNumber"] = ts.barPosition + 1,
                    ["beats"] = ts.beatPerBar,
                    ["beatType"] = ts.beatUnit,
                });
            }

            var tracks = new JsonObject();
            var trackOrder = new JsonArray();
            for (int i = 0; i < project.tracks.Count; i++) {
                var notes = CollectNotes(project, i);
                if (notes.Count == 0) {
                    // 空轨和音频轨都跳过：VOICEVOX 不支持音频轨。
                    continue;
                }
                string uuid = Guid.NewGuid().ToString();
                tracks[uuid] = new JsonObject {
                    ["name"] = project.tracks[i].TrackName ?? $"Track{i + 1}",
                    ["singer"] = new JsonObject {
                        ["engineId"] = kZundamonEngineId,
                        ["styleId"] = kZundamonStyleId,
                    },
                    ["keyRangeAdjustment"] = 0,
                    ["volumeRangeAdjustment"] = 0,
                    ["notes"] = notes,
                    ["pitchEditData"] = new JsonArray(),
                    ["volumeEditData"] = new JsonArray(),
                    ["phonemeTimingEditData"] = new JsonObject(),
                    ["solo"] = false,
                    ["mute"] = false,
                    ["gain"] = 1,
                    ["pan"] = 0,
                };
                trackOrder.Add(uuid);
            }

            return new JsonObject {
                ["tpqn"] = project.resolution,
                ["tempos"] = tempos,
                ["timeSignatures"] = meters,
                ["tracks"] = tracks,
                ["trackOrder"] = trackOrder,
            };
        }

        /// <summary>
        /// 把一条音轨上所有片段里的音符合并成一个扁平列表，位置换算成工程绝对 tick，
        /// 这是 vvproj 的音轨结构：一条音轨只有一个 notes 数组，没有片段概念。
        /// </summary>
        static JsonArray CollectNotes(UProject project, int trackNo) {
            var notes = new JsonArray();
            var voiceParts = project.parts
                .Where(p => p.trackNo == trackNo && p is UVoicePart)
                .Cast<UVoicePart>()
                .OrderBy(p => p.position)
                .ToList();
            foreach (var part in voiceParts) {
                foreach (var note in part.notes.OrderBy(n => n.position)) {
                    string lyric = note.lyric ?? "";
                    if (lyric == "+~" || lyric == "+") {
                        lyric = "-";
                    } else if (string.IsNullOrWhiteSpace(lyric)) {
                        lyric = "あ";
                    }
                    notes.Add(new JsonObject {
                        ["id"] = Guid.NewGuid().ToString(),
                        ["position"] = part.position + note.position,
                        ["duration"] = Math.Max(1, note.duration),
                        ["noteNumber"] = note.tone,
                        ["lyric"] = lyric,
                    });
                }
            }
            return notes;
        }

        #endregion

        #region JSON 模型

        internal class VvFile {
            public string appVersion { get; set; }
            public VvTalk talk { get; set; }
            public VvSong song { get; set; }
        }

        internal class VvTalk {
            public List<string> audioKeys { get; set; }
            public JsonObject audioItems { get; set; }
        }

        internal class VvSong {
            public int tpqn { get; set; }
            public List<VvTempo> tempos { get; set; }
            public List<VvTimeSignature> timeSignatures { get; set; }
            public Dictionary<string, VvTrack> tracks { get; set; }
            public List<string> trackOrder { get; set; }
        }

        internal class VvTempo {
            public long position { get; set; }
            public double bpm { get; set; }
        }

        internal class VvTimeSignature {
            public int measureNumber { get; set; }
            public int beats { get; set; }
            public int beatType { get; set; }
        }

        internal class VvTrack {
            public string name { get; set; }
            public VvSinger singer { get; set; }
            public List<VvNote> notes { get; set; }
        }

        internal class VvSinger {
            public string engineId { get; set; }
            public int styleId { get; set; }
        }

        internal class VvNote {
            public string id { get; set; }
            public long position { get; set; }
            public long duration { get; set; }
            public int noteNumber { get; set; }
            public string lyric { get; set; }
        }

        #endregion
    }
}
