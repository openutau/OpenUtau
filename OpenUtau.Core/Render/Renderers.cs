using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Classic;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.Render {
    public readonly record struct RendererOption(string Id, string Name);

    public static class Renderers {
        public const string CLASSIC = "CLASSIC";
        public const string WORLDLINE_R = "WORLDLINE-R";
        public const string WORLDLINE_R2 = "WORLDLINE-R2";
        public const string WORLDLINE_R11 = "WORLDLINE-R1.1";
        public const string ENUNU = "ENUNU";
        public const string VOGEN = "VOGEN";
        public const string DIFFSINGER = "DIFFSINGER";
        public const string VOICEVOX = "VOICEVOX";

        static readonly string[] classicRenderers = new[] { WORLDLINE_R, WORLDLINE_R11, CLASSIC };
        static readonly string[] enunuRenderers = new[] { ENUNU };
        static readonly string[] vogenRenderers = new[] { VOGEN };
        static readonly string[] diffSingerRenderers = new[] { DIFFSINGER };
        static readonly string[] voicevoxRenderers = new[] { VOICEVOX };
        static readonly string[] noRenderers = new string[0];
        internal static readonly string[] BuiltInIds = {
            CLASSIC, WORLDLINE_R, WORLDLINE_R2, WORLDLINE_R11, ENUNU, VOGEN, DIFFSINGER, VOICEVOX,
        };

        public static string[] GetSupportedRenderers(USingerType singerType) {
            return GetSupportedRendererOptions(singerType).Select(option => option.Id).ToArray();
        }

        public static RendererOption[] GetSupportedRendererOptions(USingerType singerType) {
            string[] names;
            switch (singerType) {
                case USingerType.Classic:
                    names = classicRenderers; break;
                case USingerType.Enunu:
                    names = enunuRenderers; break;
                case USingerType.Vogen:
                    names = vogenRenderers; break;
                case USingerType.DiffSinger:
                    names = diffSingerRenderers; break;
                case USingerType.Voicevox:
                    names = voicevoxRenderers; break;
                default:
                    names = noRenderers; break;
            }
            return names.Select(name => new RendererOption(name, name)).Concat(
                ExternalRendererRegistry.Renderers.Where(renderer => renderer.SingerType == singerType)
                    .Select(renderer => new RendererOption(renderer.Id, renderer.Name))).ToArray();
        }

        public static List<string> getRendererOptions() {
            var options = new List<string> { WORLDLINE_R, WORLDLINE_R11, CLASSIC };
            options.AddRange(ExternalRendererRegistry.Renderers.Select(renderer => renderer.Id));
            return options;
        }

        public static string GetDefaultRenderer(USingerType singerType) {
            // The preference may name an external renderer as well as a built-in
            // classic one; honor it whenever it is a valid option for this singer type.
            var preferred = Preferences.Default.DefaultRenderer;
            if (singerType == USingerType.Classic && !string.IsNullOrEmpty(preferred)
                    && GetSupportedRenderers(singerType).Contains(preferred)) {
                return preferred;
            } else {
                return GetSupportedRenderers(singerType)[0];
            }
        }

        /// <summary>
        /// <see cref="IRenderer.ExpressionGraphSlot"/> of a renderer id; an unknown id is its own slot.
        /// </summary>
        public static string GetExpressionGraphSlot(string renderer) =>
            GetOrCreate(renderer)?.ExpressionGraphSlot ?? renderer;

        public static IRenderer CreateRenderer(string renderer) {
            if (renderer == CLASSIC) {
                return new ClassicRenderer();
            } else if (renderer == WORLDLINE_R2) {
                return new WorldlineRenderer(version: 20);
            } else if (renderer == WORLDLINE_R11) {
                // Before the prefix match below, which maps any WORLDLINE-* to R1.
                return new WorldlineRenderer(version: 11);
            } else if (renderer?.StartsWith(WORLDLINE_R.Substring(0, 9)) ?? false) {
                return new WorldlineRenderer(version: 10);
            } else if (renderer == ENUNU) {
                return new Enunu.EnunuRenderer();
            } else if (renderer == VOGEN) {
                return new Vogen.VogenRenderer();
            } else if (renderer == DIFFSINGER) {
                return new DiffSinger.DiffSingerRenderer();
            } else if (renderer == VOICEVOX) {
                return new Voicevox.VoicevoxRenderer();
            }
            return ExternalRendererRegistry.CreateRenderer(renderer);
        }

        public static string GetRendererId(IRenderer renderer) =>
            renderer is IExternalRendererIdentity external ? external.Id : renderer?.ToString();

        public static bool IsRenderer(string idOrName, IRenderer renderer) {
            if (renderer == null) return false;
            if (renderer is IExternalRendererIdentity external) {
                return string.Equals(idOrName, external.Id, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(idOrName, external.Name, StringComparison.OrdinalIgnoreCase);
            }
            return string.Equals(idOrName, renderer.ToString(), StringComparison.Ordinal);
        }

        // One instance per renderer id. Renderers are stateless or globally
        // serialized (the static lockObj fields), so sharing an instance across
        // tracks is behaviourally identical to today while an undo/redo that
        // toggles the renderer no longer re-creates the pipeline object.
        static readonly ConcurrentDictionary<string, IRenderer> rendererCache =
            new ConcurrentDictionary<string, IRenderer>();

        public static IRenderer? GetOrCreate(string renderer) {
            if (renderer != null && rendererCache.TryGetValue(renderer, out var cached)) {
                return cached;
            }
            // Never cache a null: a renderer that isn't installed yet must be
            // retryable once it is.
            var created = CreateRenderer(renderer);
            return created == null ? null : rendererCache.GetOrAdd(renderer, created);
        }

        /// <summary>
        /// The id of the renderer the track is set to, or its singer's default when it has none set.
        /// Null when it has neither.
        /// </summary>
        public static string GetRendererName(Doc.TrackDoc track) {
            if (!string.IsNullOrEmpty(track.RendererSettings.Renderer)) {
                return track.RendererSettings.Renderer;
            }
            var singer = !string.IsNullOrEmpty(track.SingerId) ? SingerManager.Inst.GetSinger(track.SingerId) : null;
            return singer != null && singer.Found ? GetDefaultRenderer(singer.SingerType) : null;
        }

        public static IRenderer ResolveRenderer(Doc.TrackDoc track) {
            if (track == null) {
                return null;
            }
            var singer = !string.IsNullOrEmpty(track.SingerId)
                ? SingerManager.Inst.GetSinger(track.SingerId)
                : null;
            if (singer == null || !singer.Found || !singer.Loaded) {
                return Preferences.Default.PlaySineWhenNoSinger ? SineRenderer.Instance : null;
            }
            var name = GetRendererName(track);
            IRenderer? renderer = null;
            try {
                renderer = GetOrCreate(name);
            } catch (Exception e) {
                Log.Warning(e, "Renderer {Renderer} failed to load.", name);
            }
            if (renderer != null) {
                return renderer;
            }
            // The requested renderer isn't installed (or failed to load): keep
            // the project's saved id untouched so it self-heals once the
            // renderer is installed, and render with the singer's default for
            // this session. The track header surfaces the failure to the user.
            var fallback = GetDefaultRenderer(singer.SingerType);
            if (string.Equals(name, fallback, StringComparison.OrdinalIgnoreCase)) {
                return null;
            }
            Log.Warning(
                "Renderer {Renderer} is unavailable; using the default renderer {Fallback} for this session.",
                name, fallback);
            return GetOrCreate(fallback);
        }

        /// <summary>
        /// The resampler and wavtool the classic renderer uses with these settings: the named ones if
        /// installed, else the user's defaults, else the built-in ones.
        /// </summary>
        public static (string resampler, string wavtool) ResolveClassicTools(Doc.RenderSettingsDoc settings) {
            string resampler = settings.Resampler;
            if (string.IsNullOrEmpty(resampler)) {
                Preferences.Default.DefaultResamplers.TryGetValue(CLASSIC, out resampler);
            }
            string wavtool = settings.Wavtool;
            if (string.IsNullOrEmpty(wavtool)) {
                Preferences.Default.DefaultWavtools.TryGetValue(CLASSIC, out wavtool);
            }
            return (ToolsManager.Inst.GetResampler(resampler).ToString(), ToolsManager.Inst.GetWavtool(wavtool).ToString());
        }

        readonly static ConcurrentDictionary<string, object> cacheLockMap
            = new ConcurrentDictionary<string, object>();

        public static object GetCacheLock(string key) {
            return cacheLockMap.GetOrAdd(key, _ => new object());
        }

        public static void ApplyDynamics(RenderPhrase phrase, RenderResult result) {
            const int interval = 5;
            if (phrase.dynamics == null) {
                return;
            }
            int startTick = phrase.position - phrase.leading;
            double startMs = result.positionMs - result.leadingMs;
            int startSample = 0;
            for (int i = 0; i < phrase.dynamics.Length; ++i) {
                int endTick = startTick + interval;
                double endMs = phrase.timeAxis.TickPosToMsPos(endTick);
                int endSample = Math.Min((int)((endMs - startMs) / 1000 * 44100), result.samples.Length);
                float a = phrase.dynamics[i];
                float b = (i + 1) == phrase.dynamics.Length ? phrase.dynamics[i] : phrase.dynamics[i + 1];
                for (int j = startSample; j < endSample; ++j) {
                    result.samples[j] *= a + (b - a) * (j - startSample) / (endSample - startSample);
                }
                startTick = endTick;
                startSample = endSample;
            }
        }

        public static IReadOnlyList<IResampler> GetSupportedResamplers(IWavtool? wavtool) {
            if (wavtool is SharpWavtool or SharpWavtoolCoalesce) {
                return ToolsManager.Inst.Resamplers;
            } else {
                return ToolsManager.Inst.Resamplers
                    .Where(r => !(r is WorldlineResampler))
                    .ToArray();
            }
        }

        public static IReadOnlyList<IWavtool> GetSupportedWavtools(IResampler? resampler) {
            return ToolsManager.Inst.Wavtools;
        }
    }
}
