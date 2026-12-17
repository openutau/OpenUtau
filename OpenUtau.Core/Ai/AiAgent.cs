using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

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
            int minutes = int.Parse(range.Groups[2].Value, CultureInfo.InvariantCulture);
            int seconds = int.Parse(range.Groups[3].Value, CultureInfo.InvariantCulture);
            var ms = range.Groups[4].Value.PadRight(3, '0');
            int millis = int.Parse(ms.Substring(0, 3), CultureInfo.InvariantCulture);
            return ((hours * 60 + minutes) * 60 + seconds) * 1000 + millis;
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
        public static string[] Assign(IReadOnlyList<NoteDoc> notes, IReadOnlyList<AiLyricLine> lines,
                TimeAxisDoc axis, int partPosition, out int matched) {
            var lyrics = new string[notes.Count];
            for (int i = 0; i < notes.Count; i++) lyrics[i] = notes[i].Lyric;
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
                        int noteMs = (int)axis.TickPosToMsPos(partPosition + notes[i].Position);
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
    /// The tools the model may call. They cover what a person can do from the menus and the piano
    /// roll — notes, lyrics, pitches, parts, tracks, tempo, key — plus the few things only a
    /// scripted client can do, such as searching notes or exporting lyrics for a whole project.
    /// Everything is a pure <see cref="ProjectDoc"/> reducer handed to the host, which makes each
    /// call one undoable edit in the app and a plain document edit in the CLI.
    /// </summary>
    public class AiAgent {
        readonly IAiHost host;

        public AiAgent(IAiHost host) {
            this.host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public ProjectDoc Doc => host.Doc;

        /// <summary>Set when any tool changed the document, so the caller can save or mark dirty.</summary>
        public bool Changed { get; private set; }

        public List<VoicePartDoc> Parts() {
            var doc = Doc;
            return doc.Parts
                .OfType<VoicePartDoc>()
                .OrderBy(p => p.TrackNo)
                .ThenBy(p => p.Position)
                .ToList();
        }

        // --- Tool catalogue ---

        public List<AiTool> Tools {
            get {
                var tools = new List<AiTool> {
                    Tool("get_capabilities",
                        "List every tool with its parameters, and what the current host (app or CLI) can do.",
                        Obj()),
                    Tool("get_project_info",
                        "Read the open project: name, tempo, key, tracks and parts with their note counts.",
                        Obj()),
                    Tool("get_tracks",
                        "Read the tracks: name, singer, phonemizer, mute, solo, volume, pan and part counts.",
                        Obj()),
                    Tool("get_parts",
                        "Read the parts: track, start, duration and note counts. Optional track filter.",
                        Obj(("track", "integer", "Only parts of this track"))),
                    Tool("get_notes",
                        "Read the notes of a part: start in milliseconds, duration, pitch name, lyric and id.",
                        Obj(("part", "integer", "Index in get_parts"),
                            ("offset", "integer", "First note index, 0 based"),
                            ("limit", "integer", "How many notes, default 64")),
                        "part"),
                    Tool("get_tempo_map",
                        "Read the tempo and time signature changes with both tick and millisecond positions.",
                        Obj()),
                    Tool("search_notes",
                        "Find notes across the project by lyric text and optionally by pitch.",
                        Obj(("query", "string", "Lyric text to look for, case insensitive"),
                            ("part", "integer", "Restrict to this part"),
                            ("pitch", "string", "Only notes of this pitch, for example C4"),
                            ("limit", "integer", "Maximum matches, default 50"))),
                    Tool("export_lyrics",
                        "Format the lyrics of one part, or of every part, as LRC or SRT text.",
                        Obj(("format", "string", "lrc or srt"),
                            ("part", "integer", "Part index; omit for the whole project"))),
                    Tool("add_note",
                        "Add one note to a part.",
                        Obj(("part", "integer", "Part index"),
                            ("startMs", "number", "Start in milliseconds"),
                            ("durationMs", "number", "Duration in milliseconds, default one beat"),
                            ("pitch", "string", "Pitch name such as C4"),
                            ("lyric", "string", "Lyric, defaults to the phonemizer's default")),
                        "part", "pitch"),
                    Tool("add_notes",
                        "Add several notes to a part at once.",
                        Obj(("part", "integer", "Part index"),
                            ("notes", "array", "Objects with startMs, durationMs, pitch and lyric")),
                        "part", "notes"),
                    Tool("delete_notes",
                        "Delete a run of notes from a part.",
                        Obj(("part", "integer", "Part index"),
                            ("from", "integer", "First note index"),
                            ("count", "integer", "How many notes")),
                        "part", "from", "count"),
                    Tool("move_notes",
                        "Move a run of notes in time and pitch.",
                        Obj(("part", "integer", "Part index"),
                            ("from", "integer", "First note index"),
                            ("count", "integer", "How many notes"),
                            ("deltaMs", "number", "Shift in milliseconds"),
                            ("deltaSemitones", "integer", "Shift in semitones")),
                        "part", "from", "count"),
                    Tool("resize_notes",
                        "Change the length of a run of notes.",
                        Obj(("part", "integer", "Part index"),
                            ("from", "integer", "First note index"),
                            ("count", "integer", "How many notes"),
                            ("deltaMs", "number", "Change in milliseconds"),
                            ("durationMs", "number", "Absolute duration instead of a delta")),
                        "part", "from", "count"),
                    Tool("set_lyrics",
                        "Write lyrics onto consecutive notes of a part, starting at a note index.",
                        Obj(("part", "integer", "Part index"),
                            ("start", "integer", "First note index"),
                            ("lyrics", "array", "One lyric per note")),
                        "part", "start", "lyrics"),
                    Tool("apply_timed_lyrics",
                        "Parse LRC or SRT text and write each line onto the nearest note of a part.",
                        Obj(("part", "integer", "Part index"),
                            ("text", "string", "LRC, SRT or plain lyrics")),
                        "part", "text"),
                    Tool("set_note_pitch",
                        "Set the pitch of one note.",
                        Obj(("part", "integer", "Part index"),
                            ("index", "integer", "Note index"),
                            ("pitch", "string", "Pitch name such as A#3")),
                        "part", "index", "pitch"),
                    Tool("add_part",
                        "Create an empty part on a track.",
                        Obj(("track", "integer", "Track index"),
                            ("startMs", "number", "Start in milliseconds"),
                            ("durationMs", "number", "Duration in milliseconds, default one bar")),
                        "track"),
                    Tool("delete_part",
                        "Delete a part, with its notes.",
                        Obj(("part", "integer", "Part index")),
                        "part"),
                    Tool("move_part",
                        "Move a part in time, optionally to another track.",
                        Obj(("part", "integer", "Part index"),
                            ("startMs", "number", "New start in milliseconds"),
                            ("track", "integer", "New track index")),
                        "part", "startMs"),
                    Tool("resize_part",
                        "Set the length of a part.",
                        Obj(("part", "integer", "Part index"),
                            ("durationMs", "number", "New duration in milliseconds")),
                        "part", "durationMs"),
                    Tool("rename_part",
                        "Rename a part.",
                        Obj(("part", "integer", "Part index"),
                            ("name", "string", "New name")),
                        "part", "name"),
                    Tool("duplicate_part",
                        "Copy a part and its notes.",
                        Obj(("part", "integer", "Part index"),
                            ("startMs", "number", "Start of the copy, defaults to the end of the source"),
                            ("track", "integer", "Target track, defaults to the source track")),
                        "part"),
                    Tool("add_track",
                        "Append a track.",
                        Obj(("name", "string", "Track name"),
                            ("singer", "string", "Singer id or name"))),
                    Tool("delete_track",
                        "Delete a track and its parts.",
                        Obj(("track", "integer", "Track index")),
                        "track"),
                    Tool("move_track",
                        "Reorder a track.",
                        Obj(("track", "integer", "Track index"),
                            ("to", "integer", "New index")),
                        "track", "to"),
                    Tool("rename_track",
                        "Rename a track.",
                        Obj(("track", "integer", "Track index"),
                            ("name", "string", "New name")),
                        "track", "name"),
                    Tool("set_track",
                        "Change track settings: mute, solo, volume, pan, color, singer or phonemizer.",
                        Obj(("track", "integer", "Track index"),
                            ("mute", "boolean", "Mute the track"),
                            ("solo", "boolean", "Solo the track"),
                            ("volume", "number", "Volume in dB"),
                            ("pan", "number", "Pan, -1 to 1"),
                            ("color", "string", "Track color name"),
                            ("singer", "string", "Singer id or name"),
                            ("phonemizer", "string", "Phonemizer id, for example Japanese CVVC")),
                        "track"),
                    Tool("set_tempo",
                        "Set the tempo at a position, adding a tempo change when the position is not zero.",
                        Obj(("bpm", "number", "Beats per minute"),
                            ("atMs", "number", "Position in milliseconds, default the project start")),
                        "bpm"),
                    Tool("set_time_signature",
                        "Set the time signature at a bar.",
                        Obj(("bar", "integer", "Bar index, 0 based"),
                            ("beatPerBar", "integer", "Beats per bar"),
                            ("beatUnit", "integer", "Beat unit, 4 for a quarter")),
                        "bar", "beatPerBar", "beatUnit"),
                    Tool("set_key",
                        "Set the project key signature.",
                        Obj(("key", "integer", "Semitones from C, -6 to 6")),
                        "key"),
                };
                if (host.CanUndo || host.CanRedo) {
                    tools.Add(Tool("undo", "Undo the last edit.", Obj()));
                    tools.Add(Tool("redo", "Redo the edit that was undone.", Obj()));
                }
                tools.Add(Tool("save_project", "Save the project to its file.", Obj()));
                if (!string.IsNullOrWhiteSpace(AiClient.Inst.Settings.webSearchUrl)) {
                    tools.Add(Tool("web_search", "Search the web and return the top results as plain text.",
                        Obj(("query", "string", "What to search for")), "query"));
                }
                return tools;
            }
        }

        static AiTool Tool(string name, string description, string parameters, params string[] required) {
            var schema = JsonNode.Parse(parameters) as JsonObject ?? new JsonObject();
            if (required != null && required.Length > 0) {
                schema["required"] = new JsonArray(required.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray());
            }
            return new AiTool {
                Name = name,
                Description = description,
                ParametersJson = schema.ToJsonString(AiJson.Options),
                Mutates = !name.StartsWith("get_", StringComparison.Ordinal) &&
                    name != "search_notes" && name != "export_lyrics" && name != "web_search",
            };
        }

        static string Obj(params (string name, string type, string description)[] properties) {
            var builder = new StringBuilder("{\"type\":\"object\",\"properties\":{");
            for (int i = 0; i < properties.Length; i++) {
                var (name, type, description) = properties[i];
                if (i > 0) builder.Append(',');
                builder.Append('"').Append(name).Append("\":{\"type\":\"").Append(type).Append('"');
                if (type == "array") {
                    builder.Append(",\"items\":{\"type\":\"object\"}");
                }
                builder.Append(",\"description\":\"").Append(description.Replace("\"", "'")).Append("\"}");
            }
            builder.Append("}}");
            return builder.ToString();
        }

        // --- Dispatch ---

        public async Task<AiToolResult> ExecuteAsync(string name, JsonObject arguments) {
            arguments ??= new JsonObject();
            try {
                switch (name) {
                    case "get_capabilities": return GetCapabilities();
                    case "get_project_info": return GetProjectInfo();
                    case "get_tracks": return GetTracks();
                    case "get_parts": return GetParts(arguments);
                    case "get_notes": return GetNotes(arguments);
                    case "get_tempo_map": return GetTempoMap();
                    case "search_notes": return SearchNotes(arguments);
                    case "export_lyrics": return ExportLyrics(arguments);
                    case "add_note": return AddNote(arguments);
                    case "add_notes": return AddNotes(arguments);
                    case "delete_notes": return DeleteNotes(arguments);
                    case "move_notes": return MoveNotes(arguments);
                    case "resize_notes": return ResizeNotes(arguments);
                    case "set_lyrics": return SetLyrics(arguments);
                    case "apply_timed_lyrics": return ApplyTimedLyrics(arguments);
                    case "set_note_pitch": return SetNotePitch(arguments);
                    case "add_part": return AddPart(arguments);
                    case "delete_part": return DeletePart(arguments);
                    case "move_part": return MovePart(arguments);
                    case "resize_part": return ResizePart(arguments);
                    case "rename_part": return RenamePart(arguments);
                    case "duplicate_part": return DuplicatePart(arguments);
                    case "add_track": return AddTrack(arguments);
                    case "delete_track": return DeleteTrack(arguments);
                    case "move_track": return MoveTrack(arguments);
                    case "rename_track": return RenameTrack(arguments);
                    case "set_track": return SetTrack(arguments);
                    case "set_tempo": return SetTempo(arguments);
                    case "set_time_signature": return SetTimeSignature(arguments);
                    case "set_key": return SetKey(arguments);
                    case "undo": return DoUndo();
                    case "redo": return DoRedo();
                    case "save_project": return DoSave();
                    case "web_search": return await WebSearch(arguments).ConfigureAwait(false);
                    default: return AiToolResult.Fail($"Unknown tool {name}");
                }
            } catch (Exception e) {
                // A tool must never take the assistant down: report and let the model retry.
                return AiToolResult.Fail($"{name} failed: {e.Message}");
            }
        }

        /// <summary>
        /// Applies one reducer as a single edit. Returning "no change" without mutating keeps the
        /// model from believing it changed something when the value was already what it wanted.
        /// </summary>
        AiToolResult Mutate(string operation, Func<ProjectDoc, ProjectDoc> reducer, string success) {
            if (!host.Apply(reducer, operation)) {
                return AiToolResult.Done($"{success} (nothing to change)");
            }
            Changed = true;
            return AiToolResult.Done(success, true);
        }

        // --- Reads ---

        AiToolResult GetCapabilities() {
            var tools = new JsonArray();
            foreach (var tool in Tools) {
                tools.Add(new JsonObject {
                    ["name"] = tool.Name,
                    ["mutates"] = tool.Mutates,
                    ["description"] = tool.Description,
                    ["parameters"] = JsonNode.Parse(tool.ParametersJson),
                });
            }
            var result = new JsonObject {
                ["host"] = host.Name,
                ["undo"] = host.CanUndo,
                ["save"] = true,
                ["tools"] = tools,
                ["note"] = "Pitches are names such as C4; times are milliseconds; part and track indexes come from get_parts and get_tracks.",
            };
            return AiToolResult.Done(result.ToJsonString(AiJson.Options));
        }

        AiToolResult GetProjectInfo() {
            var doc = Doc;
            var info = new JsonObject {
                ["name"] = doc.Name,
                ["bpm"] = doc.TimeAxis.Tempos.Length > 0 ? doc.TimeAxis.Tempos[0].Bpm : 120,
                ["resolution"] = doc.Resolution,
                ["key"] = doc.Key,
                ["endMs"] = (long)doc.TimeAxis.TickPosToMsPos(doc.EndTick),
            };
            var tracks = new JsonArray();
            foreach (var track in doc.Tracks.OrderBy(t => t.TrackNo)) {
                tracks.Add(new JsonObject {
                    ["index"] = track.TrackNo,
                    ["name"] = track.TrackName,
                    ["singer"] = track.SingerId ?? string.Empty,
                    ["phonemizer"] = track.PhonemizerName ?? string.Empty,
                    ["mute"] = track.Mute,
                    ["solo"] = track.Solo,
                    ["volume"] = track.Volume,
                    ["pan"] = track.Pan,
                    ["parts"] = doc.Parts.Count(p => p.TrackNo == track.TrackNo),
                });
            }
            info["tracks"] = tracks;
            var parts = new JsonArray();
            var voiceParts = Parts();
            for (int i = 0; i < voiceParts.Count; i++) {
                var part = voiceParts[i];
                parts.Add(new JsonObject {
                    ["index"] = i,
                    ["track"] = part.TrackNo,
                    ["name"] = part.Name,
                    ["startMs"] = (long)doc.TimeAxis.TickPosToMsPos(part.Position),
                    ["endMs"] = (long)doc.TimeAxis.TickPosToMsPos(part.Position + part.Duration),
                    ["notes"] = part.Notes.Length,
                });
            }
            info["parts"] = parts;
            return AiToolResult.Done(info.ToJsonString(AiJson.Options));
        }

        AiToolResult GetTracks() {
            var doc = Doc;
            var array = new JsonArray();
            foreach (var track in doc.Tracks.OrderBy(t => t.TrackNo)) {
                array.Add(new JsonObject {
                    ["index"] = track.TrackNo,
                    ["name"] = track.TrackName,
                    ["color"] = track.TrackColor,
                    ["singer"] = track.SingerId ?? string.Empty,
                    ["phonemizer"] = track.PhonemizerName ?? string.Empty,
                    ["mute"] = track.Mute,
                    ["solo"] = track.Solo,
                    ["volume"] = track.Volume,
                    ["pan"] = track.Pan,
                    ["parts"] = doc.Parts.Count(p => p.TrackNo == track.TrackNo),
                });
            }
            return AiToolResult.Done(new JsonObject { ["tracks"] = array }.ToJsonString(AiJson.Options));
        }

        AiToolResult GetParts(JsonObject arguments) {
            var doc = Doc;
            int trackFilter = GetInt(arguments, "track", -1);
            var parts = Parts();
            var array = new JsonArray();
            for (int i = 0; i < parts.Count; i++) {
                var part = parts[i];
                if (trackFilter >= 0 && part.TrackNo != trackFilter) continue;
                array.Add(new JsonObject {
                    ["index"] = i,
                    ["id"] = part.Id.ToString(),
                    ["track"] = part.TrackNo,
                    ["name"] = part.Name,
                    ["startMs"] = (long)doc.TimeAxis.TickPosToMsPos(part.Position),
                    ["durationMs"] = (long)doc.TimeAxis.TickPosToMsPos(part.Position + part.Duration) -
                        (long)doc.TimeAxis.TickPosToMsPos(part.Position),
                    ["notes"] = part.Notes.Length,
                    ["curves"] = part.Curves.Length,
                });
            }
            return AiToolResult.Done(new JsonObject { ["parts"] = array }.ToJsonString(AiJson.Options));
        }

        AiToolResult GetNotes(JsonObject arguments) {
            if (!TryPart(arguments, out var part, out var error)) return error!;
            var doc = Doc;
            int offset = Math.Max(0, GetInt(arguments, "offset", 0));
            int limit = Math.Max(1, GetInt(arguments, "limit", 64));
            var array = new JsonArray();
            for (int i = offset; i < Math.Min(part.Notes.Length, offset + limit); i++) {
                array.Add(NoteJson(doc, part, part.Notes[i], i));
            }
            var result = new JsonObject {
                ["part"] = GetInt(arguments, "part", 0),
                ["total"] = part.Notes.Length,
                ["notes"] = array,
            };
            return AiToolResult.Done(result.ToJsonString(AiJson.Options));
        }

        static JsonObject NoteJson(ProjectDoc doc, VoicePartDoc part, NoteDoc note, int index) {
            double startMs = doc.TimeAxis.TickPosToMsPos(part.Position + note.Position);
            return new JsonObject {
                ["index"] = index,
                ["id"] = note.Id.ToString(),
                ["tick"] = part.Position + note.Position,
                ["startMs"] = (long)startMs,
                ["durationMs"] = (long)Math.Round(doc.TimeAxis.TickPosToMsPos(part.Position + note.Position + note.Duration) - startMs),
                ["pitch"] = MusicMath.GetToneName(note.Tone),
                ["tone"] = note.Tone,
                ["lyric"] = note.Lyric,
            };
        }

        AiToolResult GetTempoMap() {
            var doc = Doc;
            var tempos = new JsonArray();
            foreach (var tempo in doc.TimeAxis.Tempos) {
                tempos.Add(new JsonObject {
                    ["tick"] = tempo.Position,
                    ["ms"] = (long)doc.TimeAxis.TickPosToMsPos(tempo.Position),
                    ["bpm"] = tempo.Bpm,
                });
            }
            var sigs = new JsonArray();
            foreach (var sig in doc.TimeAxis.TimeSignatures) {
                sigs.Add(new JsonObject {
                    ["bar"] = sig.BarPosition,
                    ["beatPerBar"] = sig.BeatPerBar,
                    ["beatUnit"] = sig.BeatUnit,
                });
            }
            return AiToolResult.Done(new JsonObject {
                ["tempos"] = tempos,
                ["timeSignatures"] = sigs,
            }.ToJsonString(AiJson.Options));
        }

        AiToolResult SearchNotes(JsonObject arguments) {
            var doc = Doc;
            var query = GetString(arguments, "query") ?? string.Empty;
            var pitch = GetString(arguments, "pitch");
            int limit = Math.Max(1, GetInt(arguments, "limit", 50));
            int onlyPart = GetInt(arguments, "part", -1);
            int toneFilter = -1;
            if (!string.IsNullOrWhiteSpace(pitch)) {
                toneFilter = MusicMath.NameToTone(pitch.Trim());
                if (toneFilter < 0) return AiToolResult.Fail($"Unknown pitch {pitch}; use names like C4");
            }
            var parts = Parts();
            var matches = new JsonArray();
            for (int p = 0; p < parts.Count && matches.Count < limit; p++) {
                if (onlyPart >= 0 && p != onlyPart) continue;
                var part = parts[p];
                for (int i = 0; i < part.Notes.Length && matches.Count < limit; i++) {
                    var note = part.Notes[i];
                    if (query.Length > 0 && note.Lyric.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (toneFilter >= 0 && note.Tone != toneFilter) continue;
                    var json = NoteJson(doc, part, note, i);
                    json["part"] = p;
                    matches.Add(json);
                }
            }
            return AiToolResult.Done(new JsonObject {
                ["query"] = query,
                ["count"] = matches.Count,
                ["matches"] = matches,
            }.ToJsonString(AiJson.Options));
        }

        AiToolResult ExportLyrics(JsonObject arguments) {
            var doc = Doc;
            var format = (GetString(arguments, "format") ?? "lrc").Trim().ToLowerInvariant();
            bool srt = format switch {
                "lrc" => false,
                "srt" => true,
                _ => throw new ArgumentException("format must be lrc or srt"),
            };
            var parts = Parts();
            int onlyPart = GetInt(arguments, "part", -1);
            List<VoicePartDoc> selected;
            if (onlyPart >= 0) {
                if (onlyPart >= parts.Count) {
                    return AiToolResult.Fail($"part must be 0..{parts.Count - 1}");
                }
                selected = new List<VoicePartDoc> { parts[onlyPart] };
            } else {
                selected = parts;
            }
            var lines = new List<AiLyricLine>();
            foreach (var part in selected) {
                foreach (var note in part.Notes) {
                    if (string.IsNullOrWhiteSpace(note.Lyric)) continue;
                    lines.Add(new AiLyricLine {
                        TimeMs = (int)doc.TimeAxis.TickPosToMsPos(part.Position + note.Position),
                        Text = note.Lyric,
                    });
                }
            }
            lines.Sort((a, b) => a.TimeMs.CompareTo(b.TimeMs));
            if (lines.Count == 0) return AiToolResult.Fail("There are no lyrics to export");
            return AiToolResult.Done(AiLyrics.Format(lines, srt));
        }

        // --- Note writes ---

        AiToolResult AddNote(JsonObject arguments) {
            if (!TryPart(arguments, out var part, out var error)) return error!;
            var doc = Doc;
            var pitch = GetString(arguments, "pitch");
            if (string.IsNullOrWhiteSpace(pitch)) return AiToolResult.Fail("pitch is required, for example C4");
            int tone = MusicMath.NameToTone(pitch.Trim());
            if (tone < 0) return AiToolResult.Fail($"Unknown pitch {pitch}; use names like C4");
            int start = (int)doc.TimeAxis.MsPosToTickPos(GetDouble(arguments, "startMs", 0));
            int duration = DurationTicks(doc, arguments, doc.Resolution);
            if (duration <= 0) return AiToolResult.Fail("durationMs must be positive");
            int position = start - part.Position;
            var note = NoteDoc.CreateDefault(tone, position, duration, GetString(arguments, "lyric"));
            return Mutate("ai.add_note", d => ProjectDocReducers.AddNotes(d, part.Id, new[] { note }),
                $"Added {MusicMath.GetToneName(tone)} at {GetDouble(arguments, "startMs", 0)} ms on part {GetInt(arguments, "part", 0)}.");
        }

        AiToolResult AddNotes(JsonObject arguments) {
            if (!TryPart(arguments, out var part, out var error)) return error!;
            var doc = Doc;
            var array = arguments["notes"] as JsonArray;
            if (array == null || array.Count == 0) return AiToolResult.Fail("notes must be a non-empty array");
            var notes = new List<NoteDoc>(array.Count);
            foreach (var item in array) {
                if (item is not JsonObject noteArgs) return AiToolResult.Fail("each note must be an object");
                var pitch = GetString(noteArgs, "pitch");
                if (string.IsNullOrWhiteSpace(pitch)) return AiToolResult.Fail("each note needs a pitch");
                int tone = MusicMath.NameToTone(pitch.Trim());
                if (tone < 0) return AiToolResult.Fail($"Unknown pitch {pitch}");
                int start = (int)doc.TimeAxis.MsPosToTickPos(GetDouble(noteArgs, "startMs", 0));
                int duration = DurationTicks(doc, noteArgs, doc.Resolution);
                if (duration <= 0) return AiToolResult.Fail("each note needs a positive durationMs");
                notes.Add(NoteDoc.CreateDefault(tone, start - part.Position, duration, GetString(noteArgs, "lyric")));
            }
            return Mutate("ai.add_notes", d => ProjectDocReducers.AddNotes(d, part.Id, notes),
                $"Added {notes.Count} notes on part {GetInt(arguments, "part", 0)}.");
        }

        AiToolResult DeleteNotes(JsonObject arguments) {
            if (!TryPart(arguments, out var part, out var error)) return error!;
            int from = Math.Max(0, GetInt(arguments, "from", 0));
            int count = GetInt(arguments, "count", part.Notes.Length - from);
            if (count <= 0) return AiToolResult.Fail("count must be positive");
            if (from >= part.Notes.Length) return AiToolResult.Fail($"from {from} is past the end of the part");
            var ids = part.Notes.Skip(from).Take(count).Select(n => n.Id).ToHashSet();
            return Mutate("ai.delete_notes", d => ProjectDocReducers.RemoveNotes(d, part.Id, ids),
                $"Deleted {ids.Count} notes from part {GetInt(arguments, "part", 0)}.");
        }

        AiToolResult MoveNotes(JsonObject arguments) {
            if (!TryPart(arguments, out var part, out var error)) return error!;
            var doc = Doc;
            int from = Math.Max(0, GetInt(arguments, "from", 0));
            int count = GetInt(arguments, "count", part.Notes.Length - from);
            int deltaTick = (int)(doc.TimeAxis.MsPosToTickPos(GetDouble(arguments, "deltaMs", 0)));
            int deltaTone = GetInt(arguments, "deltaSemitones", 0);
            if (count <= 0) return AiToolResult.Fail("count must be positive");
            var ids = part.Notes.Skip(from).Take(count).Select(n => n.Id).ToHashSet();
            if (ids.Count == 0) return AiToolResult.Fail($"from {from} is past the end of the part");
            return Mutate("ai.move_notes",
                d => ProjectDocReducers.MoveNotes(d, part.Id, ids, deltaTick, deltaTone),
                $"Moved {ids.Count} notes by {deltaTick} ticks and {deltaTone} semitones.");
        }

        AiToolResult ResizeNotes(JsonObject arguments) {
            if (!TryPart(arguments, out var part, out var error)) return error!;
            var doc = Doc;
            int from = Math.Max(0, GetInt(arguments, "from", 0));
            int count = GetInt(arguments, "count", part.Notes.Length - from);
            if (count <= 0) return AiToolResult.Fail("count must be positive");
            var selected = part.Notes.Skip(from).Take(count).ToArray();
            if (selected.Length == 0) return AiToolResult.Fail($"from {from} is past the end of the part");
            var ids = selected.Select(n => n.Id).ToHashSet();
            int deltaTick;
            if (arguments["durationMs"] != null) {
                // Absolute length: turn it into a per-note delta, which is what the reducer takes.
                int wanted = DurationTicks(doc, arguments, doc.Resolution);
                if (wanted <= 0) return AiToolResult.Fail("durationMs must be positive");
                deltaTick = wanted - selected[0].Duration;
            } else {
                deltaTick = (int)(doc.TimeAxis.MsPosToTickPos(GetDouble(arguments, "deltaMs", 0)));
            }
            if (deltaTick == 0) return AiToolResult.Done("Notes already have that length (nothing to change)");
            return Mutate("ai.resize_notes",
                d => ProjectDocReducers.ResizeNotes(d, part.Id, ids, deltaTick),
                $"Resized {ids.Count} notes by {deltaTick} ticks.");
        }

        AiToolResult SetLyrics(JsonObject arguments) {
            if (!TryPart(arguments, out var part, out var error)) return error!;
            int start = Math.Max(0, GetInt(arguments, "start", 0));
            var lyrics = (arguments["lyrics"] as JsonArray)?.Select(n => n?.GetValue<string>() ?? string.Empty).ToArray();
            if (lyrics == null || lyrics.Length == 0) return AiToolResult.Fail("lyrics must be a non-empty array");
            var notes = part.Notes.Skip(start).Take(lyrics.Length).ToArray();
            if (notes.Length == 0) return AiToolResult.Fail($"start {start} is past the end of the part");
            var map = new Dictionary<Guid, string>(notes.Length);
            for (int i = 0; i < notes.Length; i++) map[notes[i].Id] = lyrics[i];
            return Mutate("ai.set_lyrics",
                d => ProjectDocReducers.UpdateNotes(d, part.Id, map.Keys.ToHashSet(),
                    n => n with { Lyric = map[n.Id] }),
                $"Wrote {notes.Length} lyrics on part {GetInt(arguments, "part", 0)}.");
        }

        AiToolResult ApplyTimedLyrics(JsonObject arguments) {
            if (!TryPart(arguments, out var part, out var error)) return error!;
            var text = GetString(arguments, "text") ?? string.Empty;
            var lines = AiLyrics.Parse(text);
            if (lines.Count == 0) return AiToolResult.Fail("No lyrics found in the text");
            if (part.Notes.Length == 0) return AiToolResult.Fail("The part has no notes");
            var assigned = AiLyrics.Assign(part.Notes, lines, Doc.TimeAxis, part.Position, out int matched);
            var map = new Dictionary<Guid, string>(part.Notes.Length);
            for (int i = 0; i < part.Notes.Length; i++) map[part.Notes[i].Id] = assigned[i];
            return Mutate("ai.apply_timed_lyrics",
                d => ProjectDocReducers.UpdateNotes(d, part.Id, map.Keys.ToHashSet(),
                    n => n with { Lyric = map[n.Id] }),
                $"Applied {matched} of {lines.Count} lines to {part.Notes.Length} notes.");
        }

        AiToolResult SetNotePitch(JsonObject arguments) {
            if (!TryPart(arguments, out var part, out var error)) return error!;
            int index = GetInt(arguments, "index", -1);
            if (index < 0 || index >= part.Notes.Length) {
                return AiToolResult.Fail($"index must be 0..{part.Notes.Length - 1}");
            }
            var pitch = GetString(arguments, "pitch");
            if (string.IsNullOrWhiteSpace(pitch)) return AiToolResult.Fail("pitch is required");
            int tone = MusicMath.NameToTone(pitch.Trim());
            if (tone < 0) return AiToolResult.Fail($"Unknown pitch {pitch}");
            var id = part.Notes[index].Id;
            return Mutate("ai.set_note_pitch",
                d => ProjectDocReducers.UpdateNote(d, part.Id, id, n => n with { Tone = tone }),
                $"Set note {index} of part {GetInt(arguments, "part", 0)} to {MusicMath.GetToneName(tone)}.");
        }

        // --- Part writes ---

        AiToolResult AddPart(JsonObject arguments) {
            var doc = Doc;
            int track = GetInt(arguments, "track", 0);
            if (track < 0 || track >= doc.Tracks.Length) {
                return AiToolResult.Fail(doc.Tracks.Length == 0
                    ? "The project has no tracks"
                    : $"track must be 0..{doc.Tracks.Length - 1}");
            }
            int start = (int)doc.TimeAxis.MsPosToTickPos(GetDouble(arguments, "startMs", 0));
            int duration = DurationTicks(doc, arguments, doc.Resolution * 4);
            if (duration <= 0) return AiToolResult.Fail("durationMs must be positive");
            var part = new VoicePartDoc(Guid.NewGuid(), string.Empty, string.Empty, track, start, duration,
                ImmutableArray<NoteDoc>.Empty, ImmutableArray<CurveDoc>.Empty, ImmutableArray<MaskedCurveDoc>.Empty);
            return Mutate("ai.add_part", d => ProjectDocReducers.AddPart(d, part),
                $"Added a part on track {track} at {GetDouble(arguments, "startMs", 0)} ms, {duration} ticks.");
        }

        AiToolResult DeletePart(JsonObject arguments) {
            if (!TryPart(arguments, out var part, out var error)) return error!;
            return Mutate("ai.delete_part", d => ProjectDocReducers.RemovePart(d, part.Id),
                $"Deleted part {GetInt(arguments, "part", 0)} and its {part.Notes.Length} notes.");
        }

        AiToolResult MovePart(JsonObject arguments) {
            if (!TryPart(arguments, out var part, out var error)) return error!;
            var doc = Doc;
            int position = (int)doc.TimeAxis.MsPosToTickPos(
                GetDouble(arguments, "startMs", doc.TimeAxis.TickPosToMsPos(part.Position)));
            int track = GetInt(arguments, "track", part.TrackNo);
            if (track < 0 || track >= doc.Tracks.Length) {
                return AiToolResult.Fail($"track must be 0..{doc.Tracks.Length - 1}");
            }
            return Mutate("ai.move_part",
                d => ProjectDocReducers.MovePart(d, part.Id, position, track),
                $"Moved part {GetInt(arguments, "part", 0)} to track {track} at {GetDouble(arguments, "startMs", 0)} ms.");
        }

        AiToolResult ResizePart(JsonObject arguments) {
            if (!TryPart(arguments, out var part, out var error)) return error!;
            var doc = Doc;
            int duration = DurationTicks(doc, arguments, part.Duration);
            if (duration <= 0) return AiToolResult.Fail("durationMs must be positive");
            return Mutate("ai.resize_part",
                d => ProjectDocReducers.ResizePart(d, part.Id, duration),
                $"Part {GetInt(arguments, "part", 0)} is now {duration} ticks long.");
        }

        AiToolResult RenamePart(JsonObject arguments) {
            if (!TryPart(arguments, out var part, out var error)) return error!;
            var name = GetString(arguments, "name") ?? string.Empty;
            return Mutate("ai.rename_part", d => ProjectDocReducers.RenamePart(d, part.Id, name),
                $"Renamed part {GetInt(arguments, "part", 0)} to \"{name}\".");
        }

        AiToolResult DuplicatePart(JsonObject arguments) {
            if (!TryPart(arguments, out var part, out var error)) return error!;
            var doc = Doc;
            int start = arguments["startMs"] != null
                ? (int)doc.TimeAxis.MsPosToTickPos(GetDouble(arguments, "startMs", 0))
                : part.Position + part.Duration;
            int track = GetInt(arguments, "track", part.TrackNo);
            if (track < 0 || track >= doc.Tracks.Length) {
                return AiToolResult.Fail($"track must be 0..{doc.Tracks.Length - 1}");
            }
            var notes = ImmutableArray.CreateBuilder<NoteDoc>(part.Notes.Length);
            foreach (var note in part.Notes) {
                notes.Add(note with { Id = Guid.NewGuid() });
            }
            var copy = part with {
                Id = Guid.NewGuid(),
                TrackNo = track,
                Position = start,
                Notes = notes.MoveToImmutable(),
            };
            return Mutate("ai.duplicate_part", d => ProjectDocReducers.AddPart(d, copy),
                $"Copied part {GetInt(arguments, "part", 0)} to track {track} at {start} ticks.");
        }

        // --- Track writes ---

        AiToolResult AddTrack(JsonObject arguments) {
            var doc = Doc;
            var name = GetString(arguments, "name") ?? $"Track {doc.Tracks.Length + 1}";
            string? singerId = null;
            var singer = GetString(arguments, "singer");
            if (!string.IsNullOrWhiteSpace(singer) && !TryResolveSingerId(singer!, out singerId, out var singerError)) {
                return singerError!;
            }
            var track = new TrackDoc(
                Id: Guid.NewGuid(),
                TrackNo: doc.Tracks.Length,
                TrackName: name,
                TrackColor: string.Empty,
                SingerId: singerId,
                PhonemizerName: null,
                RendererSettings: RenderSettingsDoc.Empty,
                Mute: false,
                Solo: false,
                Muted: false,
                Volume: 0,
                Pan: 0,
                MixFx: null,
                TrackExpressions: ImmutableArray<ExpressionDescriptorDoc>.Empty,
                ExpressionGraph: null,
                VoiceColorNames: ImmutableArray<string>.Empty);
            return Mutate("ai.add_track", d => ProjectDocReducers.AddTrack(d, track),
                $"Added track {doc.Tracks.Length} \"{name}\".");
        }

        AiToolResult DeleteTrack(JsonObject arguments) {
            if (!TryTrack(arguments, out var track, out var error)) return error!;
            return Mutate("ai.delete_track", d => ProjectDocReducers.RemoveTrack(d, track.Id),
                $"Deleted track {track.TrackNo} \"{track.TrackName}\" and its parts.");
        }

        AiToolResult MoveTrack(JsonObject arguments) {
            if (!TryTrack(arguments, out var track, out var error)) return error!;
            int to = GetInt(arguments, "to", -1);
            if (to < 0 || to >= Doc.Tracks.Length) {
                return AiToolResult.Fail($"to must be 0..{Doc.Tracks.Length - 1}");
            }
            return Mutate("ai.move_track", d => ProjectDocReducers.MoveTrack(d, track.TrackNo, to),
                $"Moved track {track.TrackNo} to {to}.");
        }

        AiToolResult RenameTrack(JsonObject arguments) {
            if (!TryTrack(arguments, out var track, out var error)) return error!;
            var name = GetString(arguments, "name") ?? string.Empty;
            return Mutate("ai.rename_track",
                d => ProjectDocReducers.UpdateTrack(d, track.Id, t => t with { TrackName = name }),
                $"Renamed track {track.TrackNo} to \"{name}\".");
        }

        AiToolResult SetTrack(JsonObject arguments) {
            if (!TryTrack(arguments, out var track, out var error)) return error!;
            string? singerId = null;
            if (arguments["singer"] != null) {
                var singer = GetString(arguments, "singer");
                if (!string.IsNullOrEmpty(singer) && !TryResolveSingerId(singer!, out singerId, out var singerError)) {
                    return singerError!;
                }
            }
            // The message is built before the reducer runs, so name the fields from the arguments
            // rather than from the transform's side effects.
            var changes = new[] { "mute", "solo", "volume", "pan", "color", "phonemizer", "singer" }
                .Where(key => arguments[key] != null)
                .ToList();
            if (changes.Count == 0) return AiToolResult.Fail("Nothing to change: pass mute, solo, volume, pan, color, phonemizer or singer");
            return Mutate("ai.set_track", d => ProjectDocReducers.UpdateTrack(d, track.Id, t => {
                var next = t;
                if (arguments["mute"] != null) next = next with { Mute = GetBool(arguments, "mute") };
                if (arguments["solo"] != null) next = next with { Solo = GetBool(arguments, "solo") };
                if (arguments["volume"] != null) next = next with { Volume = GetDouble(arguments, "volume", t.Volume) };
                if (arguments["pan"] != null) next = next with { Pan = GetDouble(arguments, "pan", t.Pan) };
                if (arguments["color"] != null) next = next with { TrackColor = GetString(arguments, "color") ?? string.Empty };
                if (arguments["phonemizer"] != null) next = next with { PhonemizerName = GetString(arguments, "phonemizer") };
                if (arguments["singer"] != null) next = next with { SingerId = singerId };
                return next;
            }), $"Updated track {track.TrackNo}: {string.Join(", ", changes)}.");
        }

        // --- Project writes ---

        AiToolResult SetTempo(JsonObject arguments) {
            var doc = Doc;
            double bpm = GetDouble(arguments, "bpm", 0);
            if (bpm <= 0) return AiToolResult.Fail("bpm must be positive");
            int position = arguments["atMs"] != null
                ? (int)doc.TimeAxis.MsPosToTickPos(GetDouble(arguments, "atMs", 0))
                : 0;
            return Mutate("ai.set_tempo", d => ProjectDocReducers.SetTempo(d, position, bpm),
                position == 0 ? $"Set the tempo to {bpm} bpm." : $"Added a tempo change to {bpm} bpm at {position} ticks.");
        }

        AiToolResult SetTimeSignature(JsonObject arguments) {
            int bar = GetInt(arguments, "bar", -1);
            int beatPerBar = GetInt(arguments, "beatPerBar", 4);
            int beatUnit = GetInt(arguments, "beatUnit", 4);
            if (bar < 0) return AiToolResult.Fail("bar must be 0 or more");
            if (beatPerBar <= 0 || beatUnit <= 0) return AiToolResult.Fail("beatPerBar and beatUnit must be positive");
            return Mutate("ai.set_time_signature",
                d => ProjectDocReducers.SetTimeSignature(d, bar, beatPerBar, beatUnit),
                $"Set the time signature at bar {bar} to {beatPerBar}/{beatUnit}.");
        }

        AiToolResult SetKey(JsonObject arguments) {
            int key = GetInt(arguments, "key", 0);
            if (key < -6 || key > 6) return AiToolResult.Fail("key must be between -6 and 6 semitones");
            return Mutate("ai.set_key", d => ProjectDocReducers.SetKey(d, key), $"Set the key to {key} semitones.");
        }

        AiToolResult DoUndo() {
            if (!host.CanUndo) return AiToolResult.Fail($"{host.Name} does not keep an undo history");
            return host.Undo()
                ? AiToolResult.Done("Undid the last edit.", true)
                : AiToolResult.Fail("There is nothing to undo");
        }

        AiToolResult DoRedo() {
            if (!host.CanRedo) return AiToolResult.Fail($"{host.Name} does not keep an undo history");
            return host.Redo()
                ? AiToolResult.Done("Redid the last undone edit.", true)
                : AiToolResult.Fail("There is nothing to redo");
        }

        AiToolResult DoSave() {
            return host.Save()
                ? AiToolResult.Done("Saved the project.")
                : AiToolResult.Fail($"{host.Name} saves on its own; there is nothing to save here");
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

        // --- Helpers ---

        bool TryPart(JsonObject arguments, out VoicePartDoc part, out AiToolResult? error) {
            var parts = Parts();
            int index = GetInt(arguments, "part", -1);
            if (index < 0 || index >= parts.Count) {
                part = null!;
                error = AiToolResult.Fail(parts.Count == 0
                    ? "The project has no voice parts"
                    : $"part must be 0..{parts.Count - 1}");
                return false;
            }
            part = parts[index];
            error = null;
            return true;
        }

        bool TryTrack(JsonObject arguments, out TrackDoc track, out AiToolResult? error) {
            var doc = Doc;
            int index = GetInt(arguments, "track", -1);
            var found = doc.Tracks.FirstOrDefault(t => t.TrackNo == index);
            if (found == null) {
                track = null!;
                error = AiToolResult.Fail(doc.Tracks.Length == 0
                    ? "The project has no tracks"
                    : $"track must be 0..{doc.Tracks.Length - 1}");
                return false;
            }
            track = found;
            error = null;
            return true;
        }

        /// <summary>
        /// Singer ids are what the document stores, but a person knows singers by name, so both
        /// are accepted. A headless host has no singer manager, so it only accepts a literal id.
        /// </summary>
        bool TryResolveSingerId(string nameOrId, out string? id, out AiToolResult? error) {
            id = nameOrId;
            error = null;
            var singers = SingerManager.Inst.Singers;
            if (singers.Count == 0) {
                return true; // CLI: take the id at face value.
            }
            if (singers.TryGetValue(nameOrId, out var byId)) {
                Execution.AppSession.Current.Singers.Publish(byId);
                return true;
            }
            var byName = singers.Values.FirstOrDefault(s =>
                string.Equals(s.Name, nameOrId, StringComparison.OrdinalIgnoreCase));
            if (byName == null) {
                error = AiToolResult.Fail($"No singer matches \"{nameOrId}\"");
                return false;
            }
            id = byName.Id;
            Execution.AppSession.Current.Singers.Publish(byName);
            return true;
        }

        int DurationTicks(ProjectDoc doc, JsonObject arguments, int fallback) {
            if (arguments["durationTicks"] != null) {
                return GetInt(arguments, "durationTicks", fallback);
            }
            if (arguments["durationMs"] != null) {
                double ms = GetDouble(arguments, "durationMs", 0);
                return (int)(doc.TimeAxis.MsPosToTickPos(ms));
            }
            return fallback;
        }

        static int GetInt(JsonObject arguments, string key, int fallback) {
            var node = arguments[key];
            if (node == null) return fallback;
            try {
                return node.GetValue<int>();
            } catch (Exception) {
                try {
                    return (int)Math.Round(node.GetValue<double>());
                } catch (Exception) {
                    return fallback;
                }
            }
        }

        static double GetDouble(JsonObject arguments, string key, double fallback) {
            var node = arguments[key];
            if (node == null) return fallback;
            // JSON literals keep their own numeric type, so an argument written as 2000 arrives
            // as an int and asking it for a double throws.
            try {
                return node.GetValue<double>();
            } catch (Exception) {
                // Fall through to the integer shapes.
            }
            try {
                return node.GetValue<int>();
            } catch (Exception) {
                return fallback;
            }
        }

        static string? GetString(JsonObject arguments, string key) {
            var node = arguments[key];
            if (node == null) return null;
            try {
                return node.GetValue<string>();
            } catch (Exception) {
                return node.ToString();
            }
        }

        static bool GetBool(JsonObject arguments, string key) {
            var node = arguments[key];
            if (node == null) return false;
            try {
                return node.GetValue<bool>();
            } catch (Exception) {
                return string.Equals(node.ToString(), "true", StringComparison.OrdinalIgnoreCase);
            }
        }
    }
}
