using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.Ai {
    /// <summary>
    /// Entry point to the model backends. Everything else in the app (menu, tools, CLI) goes
    /// through here so that "which model answers this" is decided in exactly one place.
    /// Settings live in the normal preferences object; this class only resolves them.
    /// </summary>
    public class AiClient {
        public static AiClient Inst { get; } = new AiClient();

        readonly object gate = new object();
        readonly Dictionary<string, IAiProvider> providers = new Dictionary<string, IAiProvider>();

        public AiPreferences Settings => Preferences.Default.Ai;

        public IReadOnlyList<AiProviderConfig> Providers => Settings.providers;

        public AiProviderConfig? FindProvider(string? id) {
            var wanted = string.IsNullOrWhiteSpace(id) ? Settings.defaultProviderId : id!;
            var provider = Settings.providers.FirstOrDefault(p => p.id == wanted);
            if (provider != null) return provider;
            // A stale default (provider removed by hand) must not break the menu.
            return Settings.providers.FirstOrDefault(p => p.id == AiCatalog.LocalProviderId)
                ?? Settings.providers.FirstOrDefault();
        }

        /// <summary>The model to use: explicit, then the provider default, then the global default.</summary>
        public string ResolveModel(AiProviderConfig provider, string? model = null) {
            if (!string.IsNullOrWhiteSpace(model)) return model!;
            if (!string.IsNullOrWhiteSpace(provider.defaultModel)) return provider.defaultModel;
            if (!string.IsNullOrWhiteSpace(Settings.defaultModel)) return Settings.defaultModel;
            return provider.models.FirstOrDefault() ?? string.Empty;
        }

        public IAiProvider GetProvider(string? id = null) {
            var config = FindProvider(id);
            if (config == null) throw new AiException("No AI provider is configured. Add one in Preferences > AI.");
            lock (gate) {
                if (providers.TryGetValue(config.id, out var cached)) return cached;
                // A new HttpClient per provider instance would leak sockets, so instances are
                // cached until the settings are saved; see Invalidate().
                var created = new OpenAiCompatibleProvider(config);
                providers[config.id] = created;
                return created;
            }
        }

        /// <summary>Drop cached providers, e.g. after the base URL or key changed.</summary>
        public void Invalidate() {
            lock (gate) {
                providers.Clear();
            }
        }

        public async Task<AiResponse> ChatAsync(IEnumerable<AiMessage> messages, string? providerId = null,
                string? model = null, bool? deepThinking = null, IReadOnlyList<AiTool>? tools = null,
                CancellationToken cancellationToken = default) {
            var provider = FindProvider(providerId);
            if (provider == null) throw new AiException("No AI provider is configured.");
            var request = new AiRequest {
                Model = ResolveModel(provider, model),
                Temperature = 0.7,
                DeepThinking = deepThinking ?? Settings.deepThinking,
                Tools = tools ?? Array.Empty<AiTool>(),
            };
            request.Messages.AddRange(messages);
            if (string.IsNullOrEmpty(request.Model)) {
                throw new AiException($"{provider.name} has no model selected.");
            }
            Log.Information($"AI request: {provider.id} {request.Model}");
            return await GetProvider(provider.id).ChatAsync(request, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Is anything usable configured? Used to disable the menu instead of failing on click.
        /// </summary>
        public bool IsConfigured {
            get {
                var provider = FindProvider(null);
                if (provider == null) return false;
                if (provider.local) {
                    // A local provider is usable once a model name is chosen; reachability is
                    // only checked when a request is actually made.
                    return !string.IsNullOrEmpty(ResolveModel(provider));
                }
                return OpenAiCompatibleProvider.ResolveApiKey(provider) != null;
            }
        }
    }
}
