using System;
using System.Collections.Generic;
using System.Linq;

namespace OpenUtau.Core.Ai {
    /// <summary>
    /// A model the user can pick. Local entries are described by their Ollama tag because
    /// that is the one runtime that can pull any of them on all three platforms; cloud
    /// entries are just ids the provider understands.
    /// </summary>
    public class AiModelInfo {
        public string Id { get; set; } = string.Empty;
        /// <summary>Family the model belongs to, e.g. Qwen or DeepSeek.</summary>
        public string Family { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        /// <summary>Parameter count in billions, for the size tiers.</summary>
        public double Parameters { get; set; }
        public string Quantization { get; set; } = string.Empty;
        /// <summary>Approximate download size in GB at that quantization.</summary>
        public double DownloadGb { get; set; }
        /// <summary>Memory the model needs to be usable at a sane speed, in GB.</summary>
        public double MinMemoryGb { get; set; }
        public bool IsLocal { get; set; } = true;
        public string Note { get; set; } = string.Empty;
    }

    /// <summary>
    /// What actually gets talked to. A provider is either a local server or a cloud API;
    /// both are OpenAI-compatible, which is what makes "local and API side by side" cheap:
    /// switching models is switching (provider, model) and needs no other code path.
    /// </summary>
    public class AiProviderConfig {
        public string id { get; set; } = string.Empty;
        public string name { get; set; } = string.Empty;
        public string baseUrl { get; set; } = string.Empty;
        public bool local { get; set; }
        /// <summary>Key entered in the settings. Prefer <see cref="apiKeyEnv"/>.</summary>
        public string apiKey { get; set; } = string.Empty;
        /// <summary>Environment variable to read the key from, so no secret is written to disk.</summary>
        public string apiKeyEnv { get; set; } = string.Empty;
        public Dictionary<string, string> headers { get; set; } = new Dictionary<string, string>();
        /// <summary>Models to offer for this provider, in display order.</summary>
        public List<string> models { get; set; } = new List<string>();
        public string defaultModel { get; set; } = string.Empty;
    }

    /// <summary>
    /// Persisted AI settings: the provider list, the default model, and the two switches that
    /// the menu exposes. Stored in the normal preferences file.
    /// </summary>
    public class AiPreferences {
        public List<AiProviderConfig> providers { get; set; } = AiCatalog.DefaultProviders();
        public string defaultProviderId { get; set; } = AiCatalog.LocalProviderId;
        public string defaultModel { get; set; } = string.Empty;
        public bool deepThinking { get; set; }
        public bool webSearch { get; set; }
        /// <summary>Endpoint used by the web search tool; empty means search is off.</summary>
        public string webSearchUrl { get; set; } = string.Empty;
    }

    public static class AiCatalog {
        public const string LocalProviderId = "ollama";

        /// <summary>
        /// Providers offered out of the box. Local ones are assumed to be running at their
        /// standard port; cloud ones read their key from the environment so that cloning a
        /// preferences file never carries a secret.
        /// </summary>
        public static List<AiProviderConfig> DefaultProviders() {
            return new List<AiProviderConfig> {
                new AiProviderConfig {
                    id = LocalProviderId, name = "Ollama (local)", local = true,
                    baseUrl = "http://localhost:11434/v1",
                },
                new AiProviderConfig {
                    id = "llamacpp", name = "llama.cpp server (local)", local = true,
                    baseUrl = "http://localhost:8080/v1",
                },
                new AiProviderConfig {
                    id = "lmstudio", name = "LM Studio (local)", local = true,
                    baseUrl = "http://localhost:1234/v1",
                },
                new AiProviderConfig {
                    id = "deepseek", name = "DeepSeek", baseUrl = "https://api.deepseek.com/v1",
                    apiKeyEnv = "DEEPSEEK_API_KEY",
                    models = { "deepseek-chat", "deepseek-reasoner" },
                    defaultModel = "deepseek-chat",
                },
                new AiProviderConfig {
                    id = "qwen", name = "Qwen (DashScope)", baseUrl = "https://dashscope.aliyuncs.com/compatible-mode/v1",
                    apiKeyEnv = "DASHSCOPE_API_KEY",
                    models = { "qwen-max", "qwen-plus", "qwen-turbo" },
                    defaultModel = "qwen-plus",
                },
                new AiProviderConfig {
                    id = "openai", name = "OpenAI", baseUrl = "https://api.openai.com/v1",
                    apiKeyEnv = "OPENAI_API_KEY",
                    models = { "gpt-4o", "gpt-4o-mini" },
                    defaultModel = "gpt-4o-mini",
                },
                new AiProviderConfig {
                    id = "moonshot", name = "Moonshot", baseUrl = "https://api.moonshot.cn/v1",
                    apiKeyEnv = "MOONSHOT_API_KEY",
                    models = { "moonshot-v1-8k", "moonshot-v1-32k" },
                    defaultModel = "moonshot-v1-8k",
                },
                new AiProviderConfig {
                    id = "zhipu", name = "Zhipu GLM", baseUrl = "https://open.bigmodel.cn/api/paas/v4",
                    apiKeyEnv = "ZHIPU_API_KEY",
                    models = { "glm-4-plus", "glm-4-flash" },
                    defaultModel = "glm-4-flash",
                },
                new AiProviderConfig {
                    id = "openrouter", name = "OpenRouter", baseUrl = "https://openrouter.ai/api/v1",
                    apiKeyEnv = "OPENROUTER_API_KEY",
                    models = { "deepseek/deepseek-chat", "qwen/qwen-2.5-72b-instruct" },
                    defaultModel = "deepseek/deepseek-chat",
                },
            };
        }

        /// <summary>
        /// Local models, smallest first. Sizes are the usual 4-bit Q4_K_M builds: the point of
        /// the table is to let the app say "this one fits your machine", not to be a download
        /// manifest. Tags follow Ollama's naming so `ollama pull` is the whole install step.
        /// </summary>
        public static List<AiModelInfo> LocalModels { get; } = new List<AiModelInfo> {
            Local("qwen2.5:0.5b", "Qwen", "Qwen2.5 0.5B", 0.5, 0.4, 2, "Fastest; fine for short rewrites, weak at reasoning."),
            Local("qwen2.5:1.5b", "Qwen", "Qwen2.5 1.5B", 1.5, 1.1, 4, "Good default for small laptops."),
            Local("qwen2.5:3b", "Qwen", "Qwen2.5 3B", 3, 2.0, 6, ""),
            Local("qwen2.5:7b", "Qwen", "Qwen2.5 7B", 7, 4.7, 10, "Solid all-rounder with 8 GB of memory."),
            Local("qwen2.5:14b", "Qwen", "Qwen2.5 14B", 14, 9.0, 18, "Better lyric work; wants 16 GB."),
            Local("qwen2.5:32b", "Qwen", "Qwen2.5 32B", 32, 20.0, 32, "Needs 32 GB or a roomy GPU."),
            Local("qwen2.5:72b", "Qwen", "Qwen2.5 72B", 72, 47.0, 64, "Needs 64 GB."),
            Local("deepseek-r1:1.5b", "DeepSeek", "DeepSeek-R1 Distill 1.5B", 1.5, 1.1, 4, "Small reasoning model."),
            Local("deepseek-r1:7b", "DeepSeek", "DeepSeek-R1 Distill 7B", 7, 4.7, 10, ""),
            Local("deepseek-r1:8b", "DeepSeek", "DeepSeek-R1 Distill 8B", 8, 5.2, 12, ""),
            Local("deepseek-r1:14b", "DeepSeek", "DeepSeek-R1 Distill 14B", 14, 9.0, 18, ""),
            Local("deepseek-r1:32b", "DeepSeek", "DeepSeek-R1 Distill 32B", 32, 20.0, 32, ""),
            Local("deepseek-r1:70b", "DeepSeek", "DeepSeek-R1 Distill 70B", 70, 43.0, 64, ""),
            Local("deepseek-v3:671b", "DeepSeek", "DeepSeek-V3 671B", 671, 404.0, 512,
                "Only realistic on a multi-GPU workstation; use the API otherwise."),
            Local("deepseek-r1:671b", "DeepSeek", "DeepSeek-R1 671B", 671, 404.0, 512,
                "Same size as V3; the API is the practical way to use it."),
            Local("llama3.2:3b", "Llama", "Llama 3.2 3B", 3, 2.0, 6, ""),
            Local("gemma2:9b", "Gemma", "Gemma 2 9B", 9, 5.8, 12, ""),
            Local("glm4:9b", "GLM", "GLM-4 9B", 9, 5.5, 12, ""),
            Local("yi:34b", "Yi", "Yi 34B", 34, 20.0, 40, ""),
        };

        static AiModelInfo Local(string id, string family, string display, double parameters,
                double downloadGb, double minMemoryGb, string note) {
            return new AiModelInfo {
                Id = id, Family = family, DisplayName = display, Parameters = parameters,
                Quantization = "Q4_K_M", DownloadGb = downloadGb, MinMemoryGb = minMemoryGb,
                IsLocal = true, Note = note,
            };
        }

        /// <summary>Models that fit in <paramref name="memoryGb"/> of usable memory.</summary>
        public static List<AiModelInfo> FittingLocally(double memoryGb) {
            return LocalModels.Where(m => m.MinMemoryGb <= memoryGb).ToList();
        }

        public static List<AiModelInfo> ByFamily(string family) {
            return LocalModels.Where(m => string.Equals(m.Family, family, StringComparison.OrdinalIgnoreCase)).ToList();
        }
    }
}
