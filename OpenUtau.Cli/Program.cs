using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using OpenUtau.Core.Ai;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Cli {
    /// <summary>
    /// Command line front end for the same <see cref="AiAgent"/> tools the built-in assistant
    /// uses, so an outside agent can edit a project exactly like the one inside the app.
    /// Every write goes to the project file (or --out), and the tool list is printable, which
    /// is what a model needs in order to call these without being taught them.
    /// </summary>
    public static class Program {
        const string Usage = @"openutau-cli <command> [options]

Commands
  tools                      Print the tool definitions as JSON (JSON Schema arguments)
  info <project.ustx>        Project summary: tempo, tracks and parts
  notes <project.ustx>       Notes of a part: --part N [--offset N] [--limit N]
  set-lyrics <project.ustx>  --part N --start N --lyrics ""a,b,c"" [--out file]
  apply-lyrics <project.ustx> --part N --file lyrics.lrc|srt|txt [--out file]
  serve <project.ustx>       Read one JSON request per line from stdin and answer with JSON
                             {""tool"":""get_notes"",""arguments"":{""part"":0}}

Options
  --out <file>   Write the changed project here instead of in place.
  --json         Pretty print JSON output (on by default for tools).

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
                    case "info":
                    case "notes":
                    case "set-lyrics":
                    case "apply-lyrics":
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

        static int Tools() {
            // The agent only needs a project for executing; the schemas are static, so a
            // throwaway empty project is enough to enumerate them.
            var agent = new AiAgent(Ustx.Create());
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

        static async Task<int> RunToolAsync(string[] args) {
            if (args.Length < 2) {
                Console.Error.WriteLine($"{args[0]} needs a project path");
                return 1;
            }
            string path = args[1];
            var options = ParseOptions(args.Skip(2).ToArray());
            var project = Ustx.Load(path);
            var agent = new AiAgent(project);
            var arguments = new JsonObject();
            int part = GetIntOption(options, "part", 0);
            switch (args[0]) {
                case "info":
                    break;
                case "notes":
                    arguments["part"] = part;
                    arguments["offset"] = GetIntOption(options, "offset", 0);
                    arguments["limit"] = GetIntOption(options, "limit", 200);
                    break;
                case "set-lyrics":
                    arguments["part"] = part;
                    arguments["start"] = GetIntOption(options, "start", 0);
                    var lyrics = options.GetValueOrDefault("lyrics") ?? string.Empty;
                    arguments["lyrics"] = new JsonArray(lyrics
                        .Split(',', StringSplitOptions.None)
                        .Select(l => (JsonNode)JsonValue.Create(l.Trim())!).ToArray());
                    break;
                case "apply-lyrics":
                    var file = options.GetValueOrDefault("file");
                    if (string.IsNullOrEmpty(file)) {
                        Console.Error.WriteLine("apply-lyrics needs --file");
                        return 1;
                    }
                    if (!File.Exists(file)) {
                        Console.Error.WriteLine($"Lyrics file not found: {file}");
                        return 1;
                    }
                    arguments["part"] = part;
                    arguments["text"] = File.ReadAllText(file);
                    break;
            }

            var toolName = args[0] switch {
                "info" => "get_project_info",
                "notes" => "get_notes",
                "set-lyrics" => "set_lyrics",
                _ => "apply_timed_lyrics",
            };
            var result = await agent.ExecuteAsync(toolName, arguments).ConfigureAwait(false);
            Console.WriteLine(result.Text);
            if (!result.Ok) return 1;
            if (agent.Changed) {
                var outPath = options.GetValueOrDefault("out") ?? path;
                Ustx.Save(outPath, project);
                Console.Error.WriteLine($"Saved {outPath}");
            }
            return 0;
        }

        /// <summary>
        /// Long running mode: one request per line so an agent can hold a conversation with the
        /// project instead of paying process start up per call. The project is reloaded when it
        /// is saved, so a second agent editing the file is not silently overwritten.
        /// </summary>
        static async Task<int> ServeAsync(string[] args) {
            if (args.Length < 2) {
                Console.Error.WriteLine("serve needs a project path");
                return 1;
            }
            string path = args[1];
            var project = Ustx.Load(path);
            var agent = new AiAgent(project);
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
                    if (result.Mutated) {
                        Ustx.Save(path, project);
                    }
                } catch (Exception e) {
                    response = new JsonObject { ["ok"] = false, ["error"] = e.Message };
                }
                Console.WriteLine(response.ToJsonString(AiJson.Options));
                Console.Out.Flush();
            }
            return 0;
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
