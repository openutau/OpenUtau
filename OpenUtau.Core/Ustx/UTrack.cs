using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Api;
using OpenUtau.Core.Render;
using OpenUtau.Classic;
using Serilog;
using YamlDotNet.Serialization;

namespace OpenUtau.Core.Ustx {
    public class URenderSettings {
        public string renderer;
        public string resampler;
        public string wavtool;
        public Dictionary<string, string> rendererSettings = new Dictionary<string, string>();

        [YamlIgnore] public IRenderer Renderer { get; set; }
        [YamlIgnore] public IResampler Resampler { get; set; }
        [YamlIgnore] public IWavtool Wavtool { get; set; }
        [YamlIgnore] public string RendererLoadError { get; private set; }

        public void Validate(UTrack track, bool fallbackUnavailableRenderer = true) {
            rendererSettings ??= new Dictionary<string, string>();
            if (track.Singer == null || !track.Singer.Found) {
                renderer = null;
                resampler = null;
                wavtool = null;
            }
            if (Render.SineRenderer.IsFallbackActive(track)) {
                Renderer = Render.SineRenderer.RendererFor(track);
                Resampler = null;
                Wavtool = null;
                RendererLoadError = null;
                return;
            }
            if (string.IsNullOrEmpty(renderer)) {
                renderer = Renderers.GetDefaultRenderer(track.Singer.SingerType);
            }
            if (!Renderers.IsRenderer(renderer, Renderer)) {
                var requestedRenderer = renderer;
                IRenderer nextRenderer;
                try {
                    nextRenderer = Renderers.CreateRenderer(requestedRenderer);
                    if (nextRenderer == null) {
                        throw new KeyNotFoundException(
                            $"Renderer '{requestedRenderer}' is not installed.");
                    }
                    RendererLoadError = null;
                } catch (Exception exception) {
                    if (!fallbackUnavailableRenderer) throw;
                    RendererLoadError = exception.Message;
                    Log.Warning(exception,
                        "Renderer {RendererId} is unavailable; using the default renderer for this session.",
                        requestedRenderer);
                    var fallback = Renderers.GetDefaultRenderer(track.Singer.SingerType);
                    nextRenderer = Renderers.CreateRenderer(fallback)
                        ?? throw new InvalidOperationException(
                            $"Default renderer '{fallback}' could not be created.", exception);
                }
                if (Renderer is IDisposable disposable) {
                    disposable.Dispose();
                }
                Renderer = nextRenderer;
                if (RendererLoadError == null) {
                    renderer = Renderers.GetRendererId(Renderer);
                }
            }
            if (Renderers.GetRendererId(Renderer) == Renderers.CLASSIC) {
                if (string.IsNullOrEmpty(resampler)) {
                    if (!Util.Preferences.Default.DefaultResamplers.TryGetValue(renderer, out resampler)) {
                        resampler = null;
                    }
                }
                if (string.IsNullOrEmpty(resampler) || resampler != Resampler?.ToString()) {
                    Resampler = ToolsManager.Inst.GetResampler(resampler);
                    resampler = Resampler.ToString();
                }
                if (string.IsNullOrEmpty(wavtool)) {
                    if (!Util.Preferences.Default.DefaultWavtools.TryGetValue(renderer, out wavtool)) {
                        wavtool = null;
                    }
                }
                if (string.IsNullOrEmpty(wavtool) || wavtool != Wavtool?.ToString()) {
                    Wavtool = ToolsManager.Inst.GetWavtool(wavtool);
                    wavtool = Wavtool.ToString();
                }
            } else {
                wavtool = null;
                Wavtool = null;
                var descriptor = ExternalRendererRegistry.Renderers.FirstOrDefault(item =>
                    string.Equals(item.Id, Renderers.GetRendererId(Renderer),
                        StringComparison.OrdinalIgnoreCase));
                if (descriptor != null) {
                    foreach (var setting in descriptor.Metadata.Settings) {
                        rendererSettings.TryAdd(setting.Key, setting.Value.DefaultValue);
                    }
                }
            }
        }

        public URenderSettings Clone() {
            // Copy configuration only. The clone does not own or borrow the
            // current Renderer; validating it must never dispose that instance.
            return new URenderSettings {
                renderer = renderer,
                resampler = resampler,
                wavtool = wavtool,
                rendererSettings = new Dictionary<string, string>(rendererSettings ?? new Dictionary<string, string>()),
            };
        }
    }

    public class UTrack {
        private Guid id = Guid.NewGuid();
        /// <summary>Stable UUID for this track, saved in the .ustx file.</summary>
        [YamlMember(Order = -1)]
        public Guid Id {
            get => id;
            set => id = value == Guid.Empty ? Guid.NewGuid() : value;
        }
        public string singer;
        public string phonemizer;
        public URenderSettings RendererSettings { get; set; } = new URenderSettings();

        private USinger singer_;

        [YamlIgnore]
        public USinger Singer {
            get => singer_;
            set {
                if (singer_ != value) {
                    singer_ = value;
                    VoiceColorExp = null;
                    VoiceColor2Exp = null;
                }
            }
        }
        [YamlIgnore] public Phonemizer Phonemizer { get; set; } = PhonemizerFactory.Get(typeof(DefaultPhonemizer)).Create();
        [YamlIgnore] public string PhonemizerTag => Phonemizer.Tag;
        [YamlIgnore] public int TrackNo { set; get; }
        public string TrackName { get; set; } = "New Track";
        public string TrackColor { get; set; } = "Blue";
        [YamlIgnore] public bool Muted { set; get; }
        public bool Mute { get; set; }
        public bool Solo { get; set; }
        // Per-track post-processing FX.  null = no FX configured (bypass).
        // Backwards compatible: older ustx files simply load with this null.
        public UMixFx MixFx { get; set; }
        public double Volume { set; get; }
        public double Pan { set; get; }

        public List<UExpressionDescriptor> TrackExpressions { get; set; } = new List<UExpressionDescriptor>();
        /// <summary>The id of an expression graph overriding the project's default for this track's renderer.</summary>
        public string? ExpressionGraph { get; set; }
        [YamlIgnore] public UExpressionDescriptor VoiceColorExp { set; get; }
        [YamlIgnore] public UExpressionDescriptor VoiceColor2Exp { set; get; }
        public string[] VoiceColorNames { get; set; } = new string[] { "" };

        public UTrack() {
        }
        public UTrack(UProject project) {
            int trackCount = 0;
            if (project.tracks != null && project.tracks.Count > 0) {
                trackCount = project.tracks.Max(t => int.TryParse(t.TrackName.Replace("Track", ""), out int result) ? result : 0);
                if (project.tracks.Count > trackCount) {
                    trackCount = project.tracks.Count;
                }
            }
            TrackName = "Track" + (trackCount + 1);
        }
        public UTrack(string trackName) {
            TrackName = trackName;
        }

        public bool TryGetExpDescriptor(UProject project, string abbr, out UExpressionDescriptor descriptor) {
            if (abbr == Format.Ustx.CLR && VoiceColorExp != null) {
                descriptor = VoiceColorExp;
                return true;
            } else if (abbr == Format.Ustx.CLRY && VoiceColor2Exp != null) {
                descriptor = VoiceColor2Exp;
                return true;
            }
            foreach (var trackExp in TrackExpressions) {
                if (trackExp.abbr == abbr) {
                    descriptor = trackExp;
                    return true;
                }
            }
            return project.expressions.TryGetValue(abbr, out descriptor);
        }

        public List<UExpressionDescriptor> GetSupportedExps(UProject project) {
            var list = new List<UExpressionDescriptor>();
            if (RendererSettings.Renderer == null) {
                return list;
            }
            var exps = project.expressions.Keys.ToList();
            exps.Union(TrackExpressions.Select(exp => exp.abbr));
            foreach (var abbr in exps) {
                if (TryGetExpDescriptor(project, abbr, out var descriptor) && RendererSettings.Renderer.SupportsExpression(descriptor)) {
                    list.Add(descriptor);
                }
            }
            return list;
        }

        /// <summary>
        /// Whether a part curve looks like a vocal mode carried over from another editor, which is offered for
        /// remapping onto a DiffSinger voice color when a project is opened. Voice color curves and any curve the
        /// track's renderer supports (e.g. DiffSinger's velc) are this track's own expressions, not imported modes.
        /// </summary>
        public bool IsImportedVocalModeCurve(UCurve curve) {
            if (curve?.descriptor == null) {
                return false;
            }
            // Voice color curves are cl01, cl02, ...; an imported mode such as "Clear" (abbr "clear") is not one.
            if (curve.abbr.Length > 2 && curve.abbr.StartsWith("cl", StringComparison.OrdinalIgnoreCase)
                && curve.abbr.Substring(2).All(char.IsDigit)) {
                return false;
            }
            if (RendererSettings?.Renderer?.SupportsExpression(curve.descriptor) == true) {
                return false;
            }
            return curve.abbr != Format.Ustx.DYN && curve.abbr != Format.Ustx.PITD && curve.abbr != Format.Ustx.TENC &&
                curve.abbr != Format.Ustx.BREC && curve.abbr != Format.Ustx.GENC && curve.abbr != Format.Ustx.VOIC &&
                curve.abbr != Format.Ustx.SHFC && curve.abbr != Format.Ustx.CLR && curve.abbr != Format.Ustx.CLRY &&
                curve.abbr != Format.Ustx.XSY && curve.abbr != Format.Ustx.GRWC && curve.abbr != "opec";
        }

        public void OnSingerRefreshed() {
            if (Singer != null && Singer.Loaded && !SingerManager.Inst.Singers.ContainsKey(Singer.Id)) {
                Singer = USinger.CreateMissing(Singer.Name);
            }
            VoiceColorExp = null;
            VoiceColor2Exp = null;
        }

        public void Validate(ValidateOptions options, UProject project) {
            if (Singer != null && Singer.Found) {
                Singer.EnsureLoaded();
            }
            Pipeline.DocumentSnapshotStore.Inst.SetTrack(this);
            if (RendererSettings == null) {
                RendererSettings = new URenderSettings();
            }
            RendererSettings.Validate(this);
            if (project.expressions.TryGetValue(Format.Ustx.CLR, out var descriptor)) {
                if (VoiceColorExp == null && Singer != null && Singer.Found && Singer.Loaded) {
                    var colors = Singer.Subbanks.Select(subbank => subbank.Color).ToHashSet();
                    if (colors.Count > 0) {
                        VoiceColorExp = descriptor.Clone();
                        VoiceColorExp.options = colors.OrderBy(c => c).ToArray();
                        VoiceColorExp.max = VoiceColorExp.options.Length - 1;
                        VoiceColorExp.CustomDefaultValue = Math.Clamp(VoiceColorExp.CustomDefaultValue, VoiceColorExp.min, VoiceColorExp.max);
                    }
                }
            }
            if (project.expressions.TryGetValue(Format.Ustx.CLRY, out var descriptor2)) {
                if (VoiceColor2Exp == null && Singer != null && Singer.Found && Singer.Loaded) {
                    var colors = Singer.Subbanks.Select(subbank => subbank.Color).ToHashSet();
                    if (colors.Count > 0) {
                        VoiceColor2Exp = descriptor2.Clone();
                        VoiceColor2Exp.options = colors.OrderBy(c => c).ToArray();
                        VoiceColor2Exp.max = VoiceColor2Exp.options.Length - 1;
                        VoiceColor2Exp.CustomDefaultValue = Math.Clamp(VoiceColor2Exp.CustomDefaultValue, VoiceColor2Exp.min, VoiceColor2Exp.max);
                    }
                }
            }
        }

        public bool ValidateVoiceColor(out string[] oldColors, out string[] newColors) {
            bool discrepancy = false;
            oldColors = VoiceColorNames.ToArray();
            newColors = new string[0];

            if (Singer != null && Singer.Found && VoiceColorExp != null && VoiceColorExp.options.Length > 0) {
                newColors = VoiceColorExp.options.ToArray();

                if (VoiceColorNames.Length > 1) {
                    if (VoiceColorNames.Length != VoiceColorExp.options.Length) {
                        discrepancy = true;
                    } else {
                        for (int i = 0; i < VoiceColorNames.Length; i++) {
                            if (VoiceColorNames[i] != VoiceColorExp.options[i]) {
                                discrepancy = true;
                                break;
                            }
                        }
                    }
                }
                VoiceColorNames = VoiceColorExp.options.ToArray();
            }
            return discrepancy;
        }

        public void BeforeSave() {
            singer = Singer?.Id;
            phonemizer = Phonemizer.Id;
            if (Singer != null && Singer.Found && VoiceColorExp != null && VoiceColorExp.options.Length > 0) {
                VoiceColorNames = VoiceColorExp.options.ToArray();
            } else {
                VoiceColorNames = new string[] { "" };
            }
        }

        public void AfterLoad(UProject project) {
            if (Phonemizer == null || !string.IsNullOrEmpty(phonemizer)) {
                try {
                    var factory = PhonemizerFactory.Get(phonemizer);
                    Phonemizer = factory?.Create();
                    phonemizer = null;
                } catch (Exception e) {
                    Log.Error(e, $"Failed to load phonemizer {phonemizer}");
                }
            }
            if (Phonemizer == null) {
                Phonemizer = PhonemizerFactory.Get(typeof(DefaultPhonemizer)).Create();
            }
            if (Singer == null && !string.IsNullOrEmpty(singer)) {
                Singer = SingerManager.Inst.GetSinger(singer);
                if (Singer == null) {
                    Singer = USinger.CreateMissing(singer);
                }
            }
            if (RendererSettings == null) {
                RendererSettings = new URenderSettings();
            }
            if (Singer != null && Singer.Found) {
                if (string.IsNullOrEmpty(RendererSettings.renderer)) {
                    RendererSettings.renderer = Renderers.GetDefaultRenderer(Singer.SingerType);
                }
            }
            TrackNo = project.tracks.IndexOf(this);
            if (!Solo && Mute) {
                Muted = true;
            }
        }
    }
}
