using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Ai {
    public class AiLyricLine {
        public int TimeMs { get; set; }
        public string Text { get; set; } = string.Empty;
    }

    /// <summary>
    /// Lyrics with or without timestamps. One parser for all three shapes the menu accepts:
    /// LRC, SRT and a plain text file where each line is one syllable per note in order.
    /// </summary>
    public static class AiLyrics {
        static readonly Regex LrcTag = new Regex(@"^\[(\d+):(\d+)(?:[.:](\d+))?\]\s*(.*)$", RegexOptions.Compiled);
        static readonly Regex SrtRange = new Regex(
            @"^(\d+):(\d+):(\d+)[,.](\d+)\s*-->\s*(\d+):(\d+):(\d+)[,.](\d+)", RegexOptions.Compiled);

        /// <summary>Parses LRC or SRT; plain text yields lines with <see cref="AiLyricLine.TimeMs"/> = -1.</summary>
        public static List<AiLyricLine> Parse(string text) {
            var lines = new List<AiLyricLine>();
            if (string.IsNullOrWhiteSpace(text)) return lines;
            var raw = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var srtTimes = new List<int>();
            foreach (var line in raw) {
                var trimmed = line.Trim();
                if (trimmed.Length == 0) continue;
                // SRT index lines and the trailing timecode of a range are skipped; only the
                // opening time of a cue matters when matching a cue to a note.
                if (trimmed.All(char.IsDigit)) continue;
                var range = SrtRange.Match(trimmed);
                if (range.Success) {
                    srtTimes.Add(SrtToMs(range));
                    continue;
                }
                var lrc = LrcTag.Match(trimmed);
                if (lrc.Success) {
                    lines.Add(new AiLyricLine {
                        TimeMs = LrcToMs(lrc.Groups[1].Value, lrc.Groups[2].Value, lrc.Groups[3].Value),
                        Text = lrc.Groups[4].Value.Trim(),
                    });
                    continue;
                }
                if (trimmed.StartsWith("[") && trimmed.EndsWith("]")) continue; // metadata such as [ti:]
                lines.Add(new AiLyricLine { TimeMs = -1, Text = trimmed });
            }
            if (srtTimes.Count > 0) {
                // In SRT the cues were collected in order but their text came before them, so
                // pair both sequences positionally.
                var texts = lines.Select(l => l.Text).ToList();
                lines.Clear();
                for (int i = 0; i < Math.Min(srtTimes.Count, texts.Count); i++) {
                    lines.Add(new AiLyricLine { TimeMs = srtTimes[i], Text = texts[i] });
                }
            }
            return lines;
        }

        /// <summary>LRC carries minutes and centiseconds; two or three fractional digits are both accepted.</summary>
        static int LrcToMs(string minutes, string seconds, string fraction) {
            int mins = int.Parse(minutes, CultureInfo.InvariantCulture);
            int secs = int.Parse(seconds, CultureInfo.InvariantCulture);
            int ms = 0;
            if (!string.IsNullOrEmpty(fraction)) {
                var digits = fraction.Length >= 3 ? fraction.Substring(0, 3) : fraction.PadRight(3, '0');
                ms = int.Parse(digits, CultureInfo.InvariantCulture);
            }
            return ((mins * 60) + secs) * 1000 + ms;
        }

        /// <summary>SRT carries hours, minutes, seconds and milliseconds.</summary>
        static int SrtToMs(Match range) {
            int hours = int.Parse(range.Groups[1].Value, CultureInfo.InvariantCulture);
            int mins = int.Parse(range.Groups[2].Value, CultureInfo.InvariantCulture);
            int secs = int.Parse(range.Groups[3].Value, CultureInfo.InvariantCulture);
            var msDigits = range.Groups[4].Value.PadRight(3, '0');
            int ms = int.Parse(msDigits.Substring(0, 3), CultureInfo.InvariantCulture);
            return (((hours * 60) + mins) * 60 + secs) * 1000 + ms;
        }

        public static string Format(IEnumerable<AiLyricLine> lines, bool srt) {
            var builder = new StringBuilder();
            int index = 1;
            foreach (var line in lines) {
                var time = Math.Max(0, line.TimeMs);
                if (srt) {
                    builder.AppendLine(index.ToString(CultureInfo.InvariantCulture));
                    builder.AppendLine($"{Timecode(time, true)} --> {Timecode(time + 2000, true)}");
                    builder.AppendLine(line.Text);
                    builder.AppendLine();
                    index++;
                } else {
                    builder.AppendLine($"[{Timecode(time, false)}]{line.Text}");
                }
            }
            return builder.ToString();
        }

        static string Timecode(int ms, bool srt) {
            var span = TimeSpan.FromMilliseconds(ms);
            return srt
                ? $"{(int)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00},{span.Milliseconds:000}"
                : $"{(int)span.TotalMinutes:00}:{span.Seconds:00}.{span.Milliseconds / 10:00}";
        }

        /// <summary>
        /// Assigns lyrics to notes. Timed lines go to the note whose start is closest to the
        /// line, so a rough transcription still lands sensibly; untimed lines are spread in order.
        /// Blank lines and a line made only of "-" mean "no lyric" and leave the note alone.
        /// </summary>
        public static string[] Assign(IReadOnlyList<UNote> notes, IReadOnlyList<AiLyricLine> lines,
                UProject project, UVoicePart part, out int matched) {
            var lyrics = new string[notes.Count];
            for (int i = 0; i < notes.Count; i++) lyrics[i] = notes[i].lyric;
            matched = 0;
            var timed = lines.Where(l => l.TimeMs >= 0).ToList();
            if (timed.Count > 0) {
                // Lines and notes are both in time order, so the assignment stays monotonic: a
                // line may only take a later note than the previous line, which keeps the text
                // in singing order even when the timestamps are rough.
                int first = 0;
                foreach (var line in timed) {
                    if (string.IsNullOrWhiteSpace(line.Text) || line.Text == "-") continue;
                    int best = -1;
                    int bestDelta = int.MaxValue;
                    for (int i = first; i < notes.Count; i++) {
                        int noteMs = (int)project.timeAxis.TickPosToMsPos(part.position + notes[i].position);
                        int delta = Math.Abs(noteMs - line.TimeMs);
                        if (delta < bestDelta) {
                            bestDelta = delta;
                            best = i;
                        }
                    }
                    if (best < 0) break;
                    lyrics[best] = line.Text;
                    matched++;
                    first = best + 1;
                }
            } else {
                int index = 0;
                foreach (var line in lines) {
                    if (index >= notes.Count) break;
                    if (string.IsNullOrWhiteSpace(line.Text) || line.Text == "-") {
                        index++;
                        continue;
                    }
                    lyrics[index++] = line.Text;
                    matched++;
                }
            }
            return lyrics;
        }
    }

    public class AiToolResult {
        public bool Ok { get; set; }
        public string Text { get; set; } = string.Empty;
        public bool Mutated { get; set; }

        public static AiToolResult Fail(string message) => new AiToolResult { Ok = false, Text = message };
        public static AiToolResult Done(string message, bool mutated = false) =>
            new AiToolResult { Ok = true, Text = message, Mutated = mutated };
    }

    /// <summary>
    /// The tools the model may call. They are plain operations on a project, with no UI
    /// dependency, which is what lets the same set back both the assistant and the command
    /// line tool. Writes are delegated to <see cref="ApplyLyrics"/> so the app can route them
    /// through an undoable command while the CLI writes straight through.
    /// </summary>
    public class AiAgent {
        public delegate void ApplyLyricsHandler(UVoicePart part, UNote[] notes, string[] lyrics);

        public UProject Project { get; }
        public ApplyLyricsHandler? ApplyLyrics { get; set; }
        /// <summary>Set by the caller when a tool changed the project, so it can mark it dirty.</summary>
        public bool Changed { get; private set; }

        public AiAgent(UProject project, ApplyLyricsHandler? applyLyrics = null) {
            Project = project;
            ApplyLyrics = applyLyrics;
        }

        public List<AiTool> Tools {
            get {
                var tools = new List<AiTool> {
                    new AiTool {
                        Name = "get_project_info",
                        Description = "Read the open project: tempo, tracks, parts and how many notes each has.",
                        ParametersJson = "{\"type\":\"object\",\"properties\":{}}",
                    },
                    new AiTool {
                        Name = "get_notes",
                        Description = "Read the notes of a part: start time in milliseconds, pitch name and lyric.",
                        ParametersJson =
                            "{\"type\":\"object\",\"properties\":{" +
                            "\"part\":{\"type\":\"integer\",\"description\":\"Index in get_project_info's parts list\"}," +
                            "\"offset\":{\"type\":\"integer\"},\"limit\":{\"type\":\"integer\"}}," +
                            "\"required\":[\"part\"]}",
                    },
                    new AiTool {
                        Name = "set_lyrics",
                        Description = "Write lyrics onto consecutive notes of a part, starting at a note index.",
                        Mutates = true,
                        ParametersJson =
                            "{\"type\":\"object\",\"properties\":{" +
                            "\"part\":{\"type\":\"integer\"}," +
                            "\"start\":{\"type\":\"integer\",\"description\":\"First note index, 0 based\"}," +
                            "\"lyrics\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}}}," +
                            "\"required\":[\"part\",\"start\",\"lyrics\"]}",
                    },
                    new AiTool {
                        Name = "apply_timed_lyrics",
                        Description = "Parse LRC or SRT text and write each line onto the nearest note of a part.",
                        Mutates = true,
                        ParametersJson =
                            "{\"type\":\"object\",\"properties\":{" +
                            "\"part\":{\"type\":\"integer\"}," +
                            "\"text\":{\"type\":\"string\"}}," +
                            "\"required\":[\"part\",\"text\"]}",
                    },
                };
                if (!string.IsNullOrWhiteSpace(AiClient.Inst.Settings.webSearchUrl)) {
                    tools.Add(new AiTool {
                        Name = "web_search",
                        Description = "Search the web and return the top results as plain text.",
                        ParametersJson =
                            "{\"type\":\"object\",\"properties\":{\"query\":{\"type\":\"string\"}}," +
                            "\"required\":[\"query\"]}",
                    });
                }
                return tools;
            }
        }

        public List<UVoicePart> Parts() =>
            Project.parts.OfType<UVoicePart>().OrderBy(p => p.trackNo).ThenBy(p => p.position).ToList();

        public async Task<AiToolResult> ExecuteAsync(string name, JsonObject arguments) {
            switch (name) {
                case "get_project_info": return GetProjectInfo();
                case "get_notes": return GetNotes(arguments);
                case "set_lyrics": return SetLyrics(arguments);
                case "apply_timed_lyrics": return ApplyTimedLyrics(arguments);
                case "web_search": return await WebSearch(arguments).ConfigureAwait(false);
                default: return AiToolResult.Fail($"Unknown tool {name}");
            }
        }

        AiToolResult GetProjectInfo() {
            var info = new JsonObject {
                ["name"] = Project.name,
                ["bpm"] = Project.tempos.FirstOrDefault()?.bpm ?? 120,
                ["resolution"] = Project.resolution,
            };
            var tracks = new JsonArray();
            foreach (var track in Project.tracks) {
                tracks.Add(new JsonObject {
                    ["index"] = track.TrackNo,
                    ["name"] = track.TrackName,
                    ["singer"] = track.Singer?.Name ?? string.Empty,
                });
            }
            info["tracks"] = tracks;
            var parts = new JsonArray();
            var voiceParts = Parts();
            for (int i = 0; i < voiceParts.Count; i++) {
                var part = voiceParts[i];
                parts.Add(new JsonObject {
                    ["index"] = i,
                    ["track"] = part.trackNo,
                    ["startMs"] = (long)Project.timeAxis.TickPosToMsPos(part.position),
                    ["endMs"] = (long)Project.timeAxis.TickPosToMsPos(part.position + part.Duration),
                    ["notes"] = part.notes.Count,
                });
            }
            info["parts"] = parts;
            return AiToolResult.Done(info.ToJsonString(AiJson.Options));
        }

        AiToolResult GetNotes(JsonObject arguments) {
            var parts = Parts();
            int partIndex = GetInt(arguments, "part", -1);
            if (partIndex < 0 || partIndex >= parts.Count) {
                return AiToolResult.Fail($"part must be 0..{parts.Count - 1}");
            }
            var part = parts[partIndex];
            int offset = Math.Max(0, GetInt(arguments, "offset", 0));
            int limit = GetInt(arguments, "limit", 64);
            var array = new JsonArray();
            var ordered = part.notes.ToArray();
            for (int i = offset; i < Math.Min(ordered.Length, offset + limit); i++) {
                var note = ordered[i];
                array.Add(new JsonObject {
                    ["index"] = i,
                    ["startMs"] = (long)Project.timeAxis.TickPosToMsPos(part.position + note.position),
                    ["durationMs"] = (long)Project.timeAxis.TickPosToMsPos(note.duration),
                    ["pitch"] = MusicMath.GetToneName(note.tone),
                    ["lyric"] = note.lyric,
                });
            }
            var result = new JsonObject {
                ["part"] = partIndex,
                ["total"] = ordered.Length,
                ["notes"] = array,
            };
            return AiToolResult.Done(result.ToJsonString(AiJson.Options));
        }

        AiToolResult SetLyrics(JsonObject arguments) {
            var parts = Parts();
            int partIndex = GetInt(arguments, "part", -1);
            if (partIndex < 0 || partIndex >= parts.Count) {
                return AiToolResult.Fail($"part must be 0..{parts.Count - 1}");
            }
            var part = parts[partIndex];
            int start = Math.Max(0, GetInt(arguments, "start", 0));
            var lyrics = (arguments["lyrics"] as JsonArray)?.Select(n => n?.GetValue<string>() ?? string.Empty).ToArray();
            if (lyrics == null || lyrics.Length == 0) return AiToolResult.Fail("lyrics must be a non-empty array");
            var notes = part.notes.Skip(start).Take(lyrics.Length).ToArray();
            if (notes.Length == 0) return AiToolResult.Fail($"start {start} is past the end of the part");
            WriteLyrics(part, notes, lyrics.Take(notes.Length).ToArray());
            return AiToolResult.Done($"Wrote {notes.Length} lyrics on part {partIndex}.", true);
        }

        AiToolResult ApplyTimedLyrics(JsonObject arguments) {
            var parts = Parts();
            int partIndex = GetInt(arguments, "part", -1);
            if (partIndex < 0 || partIndex >= parts.Count) {
                return AiToolResult.Fail($"part must be 0..{parts.Count - 1}");
            }
            var text = arguments["text"]?.GetValue<string>() ?? string.Empty;
            var lines = AiLyrics.Parse(text);
            if (lines.Count == 0) return AiToolResult.Fail("No lyrics found in the text");
            var part = parts[partIndex];
            var notes = part.notes.ToArray();
            if (notes.Length == 0) return AiToolResult.Fail("The part has no notes");
            var lyrics = AiLyrics.Assign(notes, lines, Project, part, out int matched);
            WriteLyrics(part, notes, lyrics);
            return AiToolResult.Done($"Applied {matched} of {lines.Count} lines to {notes.Length} notes.", true);
        }

        void WriteLyrics(UVoicePart part, UNote[] notes, string[] lyrics) {
            if (ApplyLyrics != null) {
                ApplyLyrics(part, notes, lyrics);
            } else {
                for (int i = 0; i < notes.Length && i < lyrics.Length; i++) {
                    notes[i].lyric = lyrics[i];
                }
            }
            Changed = true;
        }

        /// <summary>
        /// Optional search. The endpoint is user supplied because there is no search service
        /// that works without a key; when it is not configured the tool is not offered at all.
        /// </summary>
        async Task<AiToolResult> WebSearch(JsonObject arguments) {
            var url = AiClient.Inst.Settings.webSearchUrl;
            if (string.IsNullOrWhiteSpace(url)) return AiToolResult.Fail("Web search is not configured");
            var query = arguments["query"]?.GetValue<string>() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(query)) return AiToolResult.Fail("query is required");
            using var http = new System.Net.Http.HttpClient();
            http.Timeout = TimeSpan.FromSeconds(30);
            var target = url.Contains("{query}")
                ? url.Replace("{query}", Uri.EscapeDataString(query))
                : $"{url}{(url.Contains('?') ? "&" : "?")}q={Uri.EscapeDataString(query)}";
            var body = await http.GetStringAsync(target).ConfigureAwait(false);
            return AiToolResult.Done(body.Length > 8000 ? body.Substring(0, 8000) : body);
        }

        static int GetInt(JsonObject arguments, string key, int fallback) {
            var node = arguments[key];
            if (node == null) return fallback;
            try {
                return node.GetValue<int>();
            } catch (Exception) {
                return fallback;
            }
        }
    }
}
