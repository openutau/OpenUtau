using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Classic;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Render {
    public static class Renderers {
        public const string CLASSIC = "CLASSIC";
        public const string WORLDLINE_R = "WORLDLINE-R";
        public const string WORLDLINE_R2 = "WORLDLINE-R2";
        public const string WORLDLINE_R11 = "WORLDLINE-R1.1";
        public const string ENUNU = "ENUNU";
        public const string VOGEN = "VOGEN";
        public const string DIFFSINGER = "DIFFSINGER";
        public const string VOICEVOX = "VOICEVOX";
        public const string LEAPSINGER = "LEAPSINGER";

        static readonly string[] classicRenderers = new[] { WORLDLINE_R, WORLDLINE_R11, CLASSIC };
        static readonly string[] enunuRenderers = new[] { ENUNU };
        static readonly string[] vogenRenderers = new[] { VOGEN };
        static readonly string[] diffSingerRenderers = new[] { DIFFSINGER };
        static readonly string[] voicevoxRenderers = new[] { VOICEVOX };
        static readonly string[] leapSingerRenderers = new[] { LEAPSINGER };
        static readonly string[] noRenderers = new string[0];

        public static string[] GetSupportedRenderers(USingerType singerType) {
            switch (singerType) {
                case USingerType.Classic:
                    return classicRenderers;
                case USingerType.Enunu:
                    return enunuRenderers;
                case USingerType.Vogen:
                    return vogenRenderers;
                case USingerType.DiffSinger:
                    return diffSingerRenderers;
                case USingerType.Voicevox:
                    return voicevoxRenderers;
                case USingerType.LeapSinger:
                    return leapSingerRenderers;
                default:
                    return noRenderers;
            }
        }

        public static List<string> getRendererOptions() {
            return new List<string> { WORLDLINE_R, WORLDLINE_R11, CLASSIC };
        }

        public static string GetDefaultRenderer(USingerType singerType) {
            if (singerType == USingerType.Classic && classicRenderers.Contains(Preferences.Default.DefaultRenderer)) {
                return Preferences.Default.DefaultRenderer;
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
            } else if (renderer == LEAPSINGER) {
                return new LeapSinger.LeapSingerRenderer();
            }
            return null;
        }

        // One instance per renderer id. Renderers are stateless or globally
        // serialized (the static lockObj fields), so sharing an instance across
        // tracks is behaviourally identical to today while an undo/redo that
        // toggles the renderer no longer re-creates the pipeline object.
        static readonly ConcurrentDictionary<string, IRenderer> rendererCache =
            new ConcurrentDictionary<string, IRenderer>();

        public static IRenderer GetOrCreate(string renderer) {
            return rendererCache.GetOrAdd(renderer ?? string.Empty, CreateRenderer);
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
            return GetOrCreate(GetRendererName(track));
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
