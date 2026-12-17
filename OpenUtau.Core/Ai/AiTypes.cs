using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.Ai {
    /// <summary>
    /// JSON settings shared by tool output and the CLI: readable text instead of \uXXXX
    /// escapes, because these strings end up inside a model prompt or a terminal.
    /// </summary>
    public static class AiJson {
        public static readonly JsonSerializerOptions Options = new JsonSerializerOptions {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = false,
        };
        public static readonly JsonSerializerOptions Indented = new JsonSerializerOptions {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = true,
        };
    }

    public enum AiRole {
        System,
        User,
        Assistant,
        Tool,
    }

    public class AiMessage {
        public AiRole Role { get; set; }
        public string Content { get; set; } = string.Empty;
        /// <summary>Name of the tool a <see cref="AiRole.Tool"/> message answers, if any.</summary>
        public string? ToolName { get; set; }

        public static AiMessage System(string text) => new AiMessage { Role = AiRole.System, Content = text };
        public static AiMessage User(string text) => new AiMessage { Role = AiRole.User, Content = text };
        public static AiMessage Assistant(string text) => new AiMessage { Role = AiRole.Assistant, Content = text };
    }

    /// <summary>
    /// One request to a model. The knobs that differ between vendors (reasoning effort,
    /// thinking budgets) live in <see cref="Extra"/>, which is merged into the JSON body,
    /// so a new provider usually needs configuration rather than a new class.
    /// </summary>
    public class AiRequest {
        public string Model { get; set; } = string.Empty;
        public List<AiMessage> Messages { get; } = new List<AiMessage>();
        public double Temperature { get; set; } = 0.7;
        public int MaxTokens { get; set; } = 2048;
        public bool DeepThinking { get; set; }
        public JsonObject? Extra { get; set; }
        public IReadOnlyList<AiTool> Tools { get; set; } = Array.Empty<AiTool>();
    }

    public class AiToolCall {
        public string Name { get; set; } = string.Empty;
        public JsonObject Arguments { get; set; } = new JsonObject();
    }

    public class AiResponse {
        public string Text { get; set; } = string.Empty;
        public List<AiToolCall> ToolCalls { get; } = new List<AiToolCall>();
        public string? FinishReason { get; set; }
        public int PromptTokens { get; set; }
        public int CompletionTokens { get; set; }
    }

    public class AiException : Exception {
        public AiException(string message) : base(message) { }
        public AiException(string message, Exception inner) : base(message, inner) { }
    }

    /// <summary>
    /// Anything that can answer a chat request: a local server (Ollama, llama.cpp, LM Studio)
    /// or a cloud API. One shared wire format covers all of them; only base URL, key and the
    /// per-vendor extras differ.
    /// </summary>
    public interface IAiProvider {
        string Id { get; }
        string Name { get; }
        bool IsLocal { get; }
        Task<AiResponse> ChatAsync(AiRequest request, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Talks to an OpenAI-compatible <c>/chat/completions</c> endpoint. This is the only
    /// HTTP implementation for now because it is what Ollama, llama.cpp's server, LM Studio,
    /// vLLM, DeepSeek, DashScope's compatible mode, Moonshot, Zhipu and OpenRouter all speak;
    /// a vendor with a different shape would add a sibling class behind <see cref="IAiProvider"/>.
    /// </summary>
    public class OpenAiCompatibleProvider : IAiProvider {
        readonly AiProviderConfig config;
        readonly string? apiKey;
        readonly HttpClient http;
        readonly bool ownsHttpClient;

        public string Id => config.id;
        public string Name => string.IsNullOrWhiteSpace(config.name) ? config.id : config.name;
        public bool IsLocal => config.local;

        public OpenAiCompatibleProvider(AiProviderConfig config, HttpClient? httpClient = null) {
            this.config = config;
            apiKey = ResolveApiKey(config);
            ownsHttpClient = httpClient == null;
            http = httpClient ?? new HttpClient();
            if (ownsHttpClient) {
                http.Timeout = TimeSpan.FromMinutes(10);
            }
        }

        /// <summary>
        /// Keys are read from the environment unless one is entered in the settings: a plain
        /// text file in the user profile is a poor home for a secret, and most people already
        /// keep one in the environment.
        /// </summary>
        public static string? ResolveApiKey(AiProviderConfig config) {
            if (!string.IsNullOrWhiteSpace(config.apiKeyEnv)) {
                var fromEnv = Environment.GetEnvironmentVariable(config.apiKeyEnv!);
                if (!string.IsNullOrWhiteSpace(fromEnv)) return fromEnv;
            }
            return string.IsNullOrWhiteSpace(config.apiKey) ? null : config.apiKey;
        }

        public string ChatCompletionsUrl() {
            var baseUrl = (config.baseUrl ?? string.Empty).TrimEnd('/');
            if (baseUrl.Length == 0) throw new AiException($"Provider {Name} has no base URL");
            // Both "http://host:11434/v1" and "http://host:11434" are accepted.
            return baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
                ? baseUrl
                : $"{baseUrl}/chat/completions";
        }

        /// <summary>Body of the request, exposed for tests and for logging without a network.</summary>
        public JsonObject BuildBody(AiRequest request) {
            var messages = new JsonArray();
            foreach (var message in request.Messages) {
                var node = new JsonObject {
                    ["role"] = message.Role switch {
                        AiRole.System => "system",
                        AiRole.Assistant => "assistant",
                        AiRole.Tool => "tool",
                        _ => "user",
                    },
                    ["content"] = message.Content,
                };
                if (!string.IsNullOrEmpty(message.ToolName)) {
                    node["name"] = message.ToolName;
                }
                messages.Add(node);
            }

            var body = new JsonObject {
                ["model"] = request.Model,
                ["messages"] = messages,
                ["stream"] = false,
                ["temperature"] = request.Temperature,
                ["max_tokens"] = request.MaxTokens,
            };
            if (request.DeepThinking) {
                // Vendors spell this differently and ignore what they do not know:
                // Ollama/Qwen read enable_thinking, OpenAI reads reasoning_effort.
                body["reasoning_effort"] = "high";
                body["enable_thinking"] = true;
            }
            if (request.Tools.Count > 0) {
                var tools = new JsonArray();
                foreach (var tool in request.Tools) {
                    tools.Add(new JsonObject {
                        ["type"] = "function",
                        ["function"] = new JsonObject {
                            ["name"] = tool.Name,
                            ["description"] = tool.Description,
                            ["parameters"] = JsonNode.Parse(tool.ParametersJson),
                        },
                    });
                }
                body["tools"] = tools;
            }
            if (request.Extra != null) {
                foreach (var pair in request.Extra) {
                    body[pair.Key] = pair.Value?.DeepClone();
                }
            }
            return body;
        }

        public async Task<AiResponse> ChatAsync(AiRequest request, CancellationToken cancellationToken = default) {
            var body = BuildBody(request);
            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, ChatCompletionsUrl()) {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            if (!string.IsNullOrEmpty(apiKey)) {
                httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            }
            foreach (var header in config.headers ?? new Dictionary<string, string>()) {
                httpRequest.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            HttpResponseMessage response;
            try {
                response = await http.SendAsync(httpRequest, HttpCompletionOption.ResponseContentRead, cancellationToken)
                    .ConfigureAwait(false);
            } catch (Exception e) when (e is HttpRequestException || e is TaskCanceledException) {
                // The common failure is simply "nothing is listening", so say that instead of
                // surfacing a socket error the user cannot act on.
                throw new AiException(
                    IsLocal
                        ? $"Cannot reach {Name} at {config.baseUrl}. Is the local model server running?"
                        : $"Cannot reach {Name} at {config.baseUrl}.", e);
            }

            using (response) {
                string text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) {
                    throw new AiException($"{Name} returned {(int)response.StatusCode}: {Trim(text, 400)}");
                }
                try {
                    return ParseResponse(text);
                } catch (Exception e) {
                    throw new AiException($"{Name} returned a response that is not a chat completion: {Trim(text, 200)}", e);
                }
            }
        }

        /// <summary>Reads the OpenAI shape, tolerating a missing usage block and empty content.</summary>
        public static AiResponse ParseResponse(string json) {
            var root = JsonNode.Parse(json) as JsonObject
                ?? throw new InvalidDataException("Response is not a JSON object");
            var result = new AiResponse();
            var message = root["choices"]?[0]?["message"] as JsonObject;
            if (message == null) {
                // Ollama's native endpoint puts the text in "response"; accept it for convenience.
                if (root["response"] is JsonValue plain) {
                    result.Text = plain.GetValue<string>();
                    return result;
                }
                throw new InvalidDataException("Response has no choices[0].message");
            }
            result.Text = message["content"]?.GetValue<string>() ?? string.Empty;
            result.FinishReason = root["choices"]?[0]?["finish_reason"]?.GetValue<string>();
            if (message["tool_calls"] is JsonArray calls) {
                foreach (var call in calls.OfType<JsonObject>()) {
                    var function = call["function"] as JsonObject;
                    if (function == null) continue;
                    var name = function["name"]?.GetValue<string>() ?? string.Empty;
                    var arguments = function["arguments"];
                    JsonObject parsed;
                    if (arguments is JsonObject obj) {
                        parsed = obj;
                    } else {
                        var raw = arguments?.GetValue<string>() ?? "{}";
                        parsed = JsonNode.Parse(raw) as JsonObject ?? new JsonObject();
                    }
                    result.ToolCalls.Add(new AiToolCall { Name = name, Arguments = parsed });
                }
            }
            if (root["usage"] is JsonObject usage) {
                result.PromptTokens = usage["prompt_tokens"]?.GetValue<int>() ?? 0;
                result.CompletionTokens = usage["completion_tokens"]?.GetValue<int>() ?? 0;
            }
            return result;
        }

        static string Trim(string text, int length) =>
            string.IsNullOrEmpty(text) ? string.Empty : text.Length <= length ? text : text.Substring(0, length) + "…";
    }

    /// <summary>
    /// A tool the model may call. The same registry serves the built-in assistant and the
    /// command line tool, so anything the UI can do is reachable both ways.
    /// </summary>
    public class AiTool {
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        /// <summary>JSON Schema of the arguments, as a string so it can be cached and tested.</summary>
        public string ParametersJson { get; set; } = "{\"type\":\"object\",\"properties\":{}}";
        public bool Mutates { get; set; }
    }
}
