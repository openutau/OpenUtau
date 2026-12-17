using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using OpenUtau.Core.Ai;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Cli {
    /// <summary>
    /// Command line front end for the same <see cref="AiAgent"/> tools the built-in assistant
    /// uses, so an outside agent can edit a project exactly like the one inside the app — and a
    /// few things the app cannot do, such as batching many edits in one save, importing lyrics
    /// into every part at once, or dry running a script without touching the file.
    /// </summary>
    public static class Program {
        const string Usage = @"openutau-cli <command> [options]

Read
  info <project.ustx>            Project summary: tempo, key, tracks, parts
  tracks <project.ustx>          Tracks with singer, mute, solo, volume and pan
  parts <project.ustx>           Parts: track, start, duration, note counts [--track N]
  notes <project.ustx>           Notes of a part [--part N] [--offset N] [--limit N]
  tempo <project.ustx>           Tempo and time signature map
  search <project.ustx>          Find notes [--query text] [--pitch C4] [--part N] [--limit N]
  export-lyrics <project.ustx>   [--format lrc|srt] [--part N] [--out file]
  stats <project.ustx>           Project summary, for shell scripts
  tools                          Print every tool definition as JSON
  capabilities <project.ustx>    Tools plus what this host can do

Write
  set-lyrics <project.ustx>      --part N --start N --lyrics ""a,b,c""
  apply-lyrics <project.ustx>    --part N --file lyrics.lrc|srt|txt
  import-lyrics <project.ustx>   --file lyrics.txt  Import into every part in order
  call <project.ustx>            --tool add_note --args '{""part"":0,""pitch"":""C4""}'
  batch <project.ustx>           --file script.json | stdin  Run many tool calls, save once

Create
  new <project.ustx>             Write an empty project [--bpm N] [--name text]

Session
  serve <project.ustx>           One JSON request per line: {""tool"":""add_note"",""arguments"":{...}}

Options
  --out <file>        Write the changed project here instead of in place
  --dry-run           Apply the edits in memory only, never write the file
  --continue-on-error Keep going when a batch item fails
  --json              Pretty print JSON output (on by default for tools)

Exit codes: 0 ok, 1 bad arguments or tool error, 2 project could not be read.";

        public static async Task<int> Main(string[] args) {
            if (args.Length == 0 || args[0] is "-h" or "--help" or "help") {
                Console.WriteLine(Usage);
                return args.Length == 0 ? 1 : 0;
            }
            try {
                switch (args[0]) {
                    case "tools":
                        return Tools();
                    case "serve":
                        return await ServeAsync(args).ConfigureAwait(false);
                    case "batch":
                        return Batch(args);
                    case "call":
                        return await CallAsync(args).ConfigureAwait(false);
                    case "new":
                        return CreateProject(args);
                    case "info":
                    case "tracks":
                    case "parts":
                    case "notes":
                    case "tempo":
                    case "search":
                    case "export-lyrics":
                    case "stats":
                    case "capabilities":
                    case "set-lyrics":
                    case "apply-lyrics":
                    case "import-lyrics":
                        return await RunToolAsync(args).ConfigureAwait(false);
                    default:
                        Console.Error.WriteLine($"Unknown command {args[0]}");
                        Console.Error.WriteLine(Usage);
                        return 1;
                }
            } catch (FileNotFoundException e) {
                Console.Error.WriteLine($"Project not found: {e.Message}");
                return 2;
            } catch (Exception e) {
                Console.Error.WriteLine(e.Message);
                return 1;
            }
        }

        /// <summary>
        /// Writes an empty project so a script can start from nothing. The app only offers this
        /// behind a dialog, which is useless to an agent.
        /// </summary>
        static int CreateProject(string[] args) {
            if (args.Length < 2) {
                Console.Error.WriteLine("new needs a project path");
                return 1;
            }
            string path = args[1];
            var options = ParseOptions(args.Skip(2).ToArray());
            if (File.Exists(path)) {
                Console.Error.WriteLine($"{path} already exists");
                return 1;
            }
            var project = Ustx.Create();
            if (options.TryGetValue("name", out var name)) {
                project.name = name;
            }
            if (options.TryGetValue("bpm", out var bpmText) && double.TryParse(bpmText, out var bpm) && bpm > 0) {
                project.tempos.Clear();
                project.tempos.Add(new UTempo { position = 0, bpm = bpm });
                project.timeAxis.BuildSegments(project);
            }
            Ustx.Save(path, project);
            Console.Error.WriteLine($"Created {path}");
            return 0;
        }

        static int Tools() {
            // The schemas are static, so an empty document is enough to enumerate them.
            var agent = new AiAgent(new MemoryAiHost(ProjectDoc.Empty));
            var tools = new JsonArray();
            foreach (var tool in agent.Tools) {
                tools.Add(new JsonObject {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["mutates"] = tool.Mutates,
                    ["parameters"] = JsonNode.Parse(tool.ParametersJson),
                });
            }
            Console.WriteLine(tools.ToJsonString(AiJson.Indented));
            return 0;
        }

        /// <summary>The shorthands are sugar: each becomes one tool call with the same arguments.</summary>
        static async Task<int> RunToolAsync(string[] args) {
            if (args.Length < 2) {
                Console.Error.WriteLine($"{args[0]} needs a project path");
                return 1;
            }
            string path = args[1];
            var options = ParseOptions(args.Skip(2).ToArray());
            var project = Ustx.Load(path);
            var host = new MemoryAiHost(project);
            var agent = new AiAgent(host);
            var arguments = new JsonObject();
            string toolName;
            switch (args[0]) {
                case "info":
                case "stats":
                    toolName = "get_project_info";
                    break;
                case "tracks":
                    toolName = "get_tracks";
                    break;
                case "tempo":
                    toolName = "get_tempo_map";
                    break;
                case "capabilities":
                    toolName = "get_capabilities";
                    break;
                case "parts":
                    toolName = "get_parts";
                    if (options.TryGetValue("track", out var trackFlag)) arguments["track"] = int.Parse(trackFlag);
                    break;
                case "notes":
                    toolName = "get_notes";
                    arguments["part"] = GetIntOption(options, "part", 0);
                    arguments["offset"] = GetIntOption(options, "offset", 0);
                    arguments["limit"] = GetIntOption(options, "limit", 200);
                    break;
                case "search":
                    toolName = "search_notes";
                    arguments["query"] = options.GetValueOrDefault("query") ?? string.Empty;
                    if (options.TryGetValue("pitch", out var pitch)) arguments["pitch"] = pitch;
                    if (options.TryGetValue("part", out var searchPart)) arguments["part"] = int.Parse(searchPart);
                    if (options.TryGetValue("limit", out var searchLimit)) arguments["limit"] = int.Parse(searchLimit);
                    break;
                case "export-lyrics":
                    toolName = "export_lyrics";
                    arguments["format"] = options.GetValueOrDefault("format") ?? "lrc";
                    if (options.TryGetValue("part", out var exportPart)) arguments["part"] = int.Parse(exportPart);
                    break;
                case "set-lyrics":
                    toolName = "set_lyrics";
                    arguments["part"] = GetIntOption(options, "part", 0);
                    arguments["start"] = GetIntOption(options, "start", 0);
                    var lyrics = options.GetValueOrDefault("lyrics") ?? string.Empty;
                    arguments["lyrics"] = new JsonArray(lyrics
                        .Split(',', StringSplitOptions.None)
                        .Select(l => (JsonNode)JsonValue.Create(l.Trim())!)
                        .ToArray());
                    break;
                case "apply-lyrics":
                    toolName = "apply_timed_lyrics";
                    if (!TryReadLyrics(options, out var text)) return 1;
                    arguments["part"] = GetIntOption(options, "part", 0);
                    arguments["text"] = text;
                    break;
                case "import-lyrics":
                    // The whole project at once, which the app's menu does one part at a time.
                    if (!TryReadLyrics(options, out var importText)) return 1;
                    return await ImportLyricsAsync(agent, host, options, path, importText).ConfigureAwait(false);
                default:
                    Console.Error.WriteLine($"Unknown command {args[0]}");
                    return 1;
            }

            var result = await agent.ExecuteAsync(toolName, arguments).ConfigureAwait(false);
            if (args[0] == "export-lyrics") {
                if (!result.Ok) {
                    Console.Error.WriteLine(result.Text);
                    return 1;
                }
                var outFile = options.GetValueOrDefault("out");
                if (!string.IsNullOrEmpty(outFile)) {
                    File.WriteAllText(outFile, result.Text);
                    Console.Error.WriteLine($"Saved {outFile}");
                } else {
                    Console.Write(result.Text);
                }
                return 0;
            }
            Console.WriteLine(result.Text);
            if (!result.Ok) return 1;
            Persist(agent, host, options, path);
            return 0;
        }

        /// <summary>
        /// Writes lyrics into every part in order: timed lyrics onto each part as they are, plain
        /// lyrics split by each part's note count.
        /// </summary>
        static async Task<int> ImportLyricsAsync(AiAgent agent, MemoryAiHost host,
                Dictionary<string, string> options, string path, string text) {
            var parts = agent.Parts();
            if (parts.Count == 0) {
                Console.Error.WriteLine("The project has no voice parts");
                return 1;
            }
            var lines = AiLyrics.Parse(text);
            if (lines.Count == 0) {
                Console.Error.WriteLine("No lyrics found in the text");
                return 1;
            }
            bool timed = lines.Any(l => l.TimeMs >= 0);
            int offset = 0;
            int applied = 0;
            for (int i = 0; i < parts.Count; i++) {
                var part = agent.Parts()[i];
                if (part.Notes.Length == 0) continue;
                if (timed) {
                    var result = await agent.ExecuteAsync("apply_timed_lyrics",
                        new JsonObject { ["part"] = i, ["text"] = text }).ConfigureAwait(false);
                    if (!result.Ok) {
                        Console.Error.WriteLine($"part {i}: {result.Text}");
                        continue;
                    }
                    applied++;
                    continue;
                }
                var slice = lines.Skip(offset).Take(part.Notes.Length).Select(l => l.Text).ToArray();
                if (slice.Length == 0) break;
                offset += slice.Length;
                var chunk = await agent.ExecuteAsync("set_lyrics", new JsonObject {
                    ["part"] = i,
                    ["start"] = 0,
                    ["lyrics"] = new JsonArray(slice.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray()),
                }).ConfigureAwait(false);
                if (!chunk.Ok) {
                    Console.Error.WriteLine($"part {i}: {chunk.Text}");
                    continue;
                }
                applied++;
            }
            Console.WriteLine($"Applied lyrics to {applied} of {parts.Count} parts.");
            Persist(agent, host, options, path);
            return applied > 0 ? 0 : 1;
        }

        /// <summary>
        /// Runs a script of tool calls and saves once. This is the part the app has no equivalent
        /// for: a whole edit session in one process, optionally dry run, optionally tolerating
        /// failures so a long script still lands what it can.
        /// </summary>
        static int Batch(string[] args) {
            if (args.Length < 2) {
                Console.Error.WriteLine("batch needs a project path");
                return 1;
            }
            string path = args[1];
            var options = ParseOptions(args.Skip(2).ToArray());
            string scriptText;
            if (options.TryGetValue("file", out var scriptFile)) {
                if (!File.Exists(scriptFile)) {
                    Console.Error.WriteLine($"Script not found: {scriptFile}");
                    return 1;
                }
                scriptText = File.ReadAllText(scriptFile);
            } else {
                scriptText = Console.In.ReadToEnd();
            }
            if (string.IsNullOrWhiteSpace(scriptText)) {
                Console.Error.WriteLine("batch needs a script on stdin or --file");
                return 1;
            }
            var project = Ustx.Load(path);
            var host = new MemoryAiHost(project);
            var agent = new AiAgent(host);
            bool keepGoing = options.ContainsKey("continue-on-error");
            var calls = ParseScript(scriptText);
            int failed = 0;
            var report = new JsonArray();
            foreach (var call in calls) {
                var tool = call["tool"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(tool)) {
                    report.Add(new JsonObject { ["ok"] = false, ["error"] = "each call needs a tool" });
                    failed++;
                    if (!keepGoing) break;
                    continue;
                }
                var arguments = call["arguments"] as JsonObject ?? new JsonObject();
                var result = agent.ExecuteAsync(tool!, arguments).GetAwaiter().GetResult();
                report.Add(new JsonObject {
                    ["tool"] = tool,
                    ["ok"] = result.Ok,
                    ["changed"] = result.Mutated,
                    ["result"] = result.Text,
                });
                if (!result.Ok) {
                    failed++;
                    if (!keepGoing) break;
                }
            }
            Console.WriteLine(report.ToJsonString(AiJson.Indented));
            if (failed == 0) {
                Persist(agent, host, options, path);
            }
            return failed == 0 ? 0 : 1;
        }

        static IEnumerable<JsonObject> ParseScript(string text) {
            var node = JsonNode.Parse(text);
            var array = node switch {
                JsonArray a => a,
                JsonObject o when o["calls"] is JsonArray calls => calls,
                _ => throw new FormatException("script must be an array of calls or an object with a calls array"),
            };
            foreach (var item in array) {
                if (item is JsonObject call) yield return call;
            }
        }

        /// <summary>
        /// One call with the arguments as JSON. Useful from any language that can run a process
        /// but does not want to keep a session open.
        /// </summary>
        static async Task<int> CallAsync(string[] args) {
            if (args.Length < 2) {
                Console.Error.WriteLine("call needs a project path");
                return 1;
            }
            string path = args[1];
            var options = ParseOptions(args.Skip(2).ToArray());
            var tool = options.GetValueOrDefault("tool");
            if (string.IsNullOrWhiteSpace(tool)) {
                Console.Error.WriteLine("call needs --tool");
                return 1;
            }
            JsonObject arguments;
            try {
                arguments = JsonNode.Parse(options.GetValueOrDefault("args") ?? "{}") as JsonObject ?? new JsonObject();
            } catch (Exception e) {
                Console.Error.WriteLine($"--args is not a JSON object: {e.Message}");
                return 1;
            }
            var project = Ustx.Load(path);
            var host = new MemoryAiHost(project);
            var agent = new AiAgent(host);
            var result = await agent.ExecuteAsync(tool!, arguments).ConfigureAwait(false);
            Console.WriteLine(result.Text);
            if (!result.Ok) return 1;
            Persist(agent, host, options, path);
            return 0;
        }

        /// <summary>
        /// Long running mode: one request per line so an agent can hold a conversation with the
        /// project instead of paying process start up per call. Every write is saved immediately,
        /// which keeps a second agent editing the file from being silently overwritten.
        /// </summary>
        static async Task<int> ServeAsync(string[] args) {
            if (args.Length < 2) {
                Console.Error.WriteLine("serve needs a project path");
                return 1;
            }
            string path = args[1];
            var options = ParseOptions(args.Skip(2).ToArray());
            var project = Ustx.Load(path);
            var host = new MemoryAiHost(project);
            var agent = new AiAgent(host);
            Console.Error.WriteLine($"Serving {path}. One JSON request per line, empty line to quit.");
            string? line;
            while ((line = Console.ReadLine()) != null) {
                if (string.IsNullOrWhiteSpace(line)) break;
                JsonObject response;
                try {
                    var request = JsonNode.Parse(line) as JsonObject ?? throw new FormatException("request must be an object");
                    var tool = request["tool"]?.GetValue<string>() ?? throw new FormatException("tool is required");
                    var arguments = request["arguments"] as JsonObject ?? new JsonObject();
                    var result = await agent.ExecuteAsync(tool, arguments).ConfigureAwait(false);
                    response = new JsonObject {
                        ["ok"] = result.Ok,
                        ["result"] = result.Text,
                        ["changed"] = result.Mutated,
                    };
                    if (result.Mutated && !options.ContainsKey("dry-run")) {
                        Ustx.Save(options.GetValueOrDefault("out") ?? path, host.ToProject());
                    }
                } catch (Exception e) {
                    response = new JsonObject { ["ok"] = false, ["error"] = e.Message };
                }
                Console.WriteLine(response.ToJsonString(AiJson.Options));
                Console.Out.Flush();
            }
            return 0;
        }

        /// <summary>Saves only when something changed and the caller did not ask for a dry run.</summary>
        static void Persist(AiAgent agent, MemoryAiHost host, Dictionary<string, string> options, string path) {
            if (!agent.Changed || options.ContainsKey("dry-run")) {
                return;
            }
            var outPath = options.GetValueOrDefault("out") ?? path;
            Ustx.Save(outPath, host.ToProject());
            Console.Error.WriteLine($"Saved {outPath}");
        }

        static bool TryReadLyrics(Dictionary<string, string> options, out string text) {
            text = string.Empty;
            var file = options.GetValueOrDefault("file");
            if (string.IsNullOrEmpty(file)) {
                Console.Error.WriteLine("--file is required");
                return false;
            }
            if (!File.Exists(file)) {
                Console.Error.WriteLine($"Lyrics file not found: {file}");
                return false;
            }
            text = File.ReadAllText(file);
            return true;
        }

        static Dictionary<string, string> ParseOptions(string[] args) {
            var options = new Dictionary<string, string>();
            for (int i = 0; i < args.Length; i++) {
                if (!args[i].StartsWith("--", StringComparison.Ordinal)) continue;
                var key = args[i].Substring(2);
                var value = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)
                    ? args[++i]
                    : "true";
                options[key] = value;
            }
            return options;
        }

        static int GetIntOption(Dictionary<string, string> options, string key, int fallback) {
            return options.TryGetValue(key, out var value) && int.TryParse(value, out var parsed) ? parsed : fallback;
        }
    }
}
