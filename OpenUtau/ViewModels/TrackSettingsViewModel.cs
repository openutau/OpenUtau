using System;
using System.Linq;
using System.Globalization;
using System.Collections.Generic;
using System.Collections.Immutable;
using DynamicData.Binding;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtau.Core.ExpressionGraph;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using ReactiveUI;
using ReactiveUI.Primitives;
using ReactiveUI.SourceGenerators;

namespace OpenUtau.App.ViewModels {
    partial class TrackSettingsViewModel : ViewModelBase {
        private readonly Guid trackId;
        private readonly string rendererName = string.Empty;
        private readonly string? initialExpressionGraph;
        private readonly Core.Doc.RenderSettingsDoc initialRenderSettings = Core.Doc.RenderSettingsDoc.Empty;
        public ObservableCollectionExtended<IResampler> Resamplers => resamplers;
        [Reactive] public partial IResampler? Resampler { get; set; }
        [Reactive] public partial bool NeedsResampler { get; set; }
        public ObservableCollectionExtended<IWavtool> Wavtools => wavtools;
        [Reactive] public partial IWavtool? Wavtool { get; set; }
        [Reactive] public partial bool NeedsWavtool { get; set; }
        public ObservableCollectionExtended<RendererSettingViewModel> RendererSettings { get; } = new();
        [Reactive] public partial bool HasRendererSettings { get; set; }
        [Reactive] public partial bool HasRenderer { get; set; }
        /// <summary>The graphs the track can use: its renderer's default, or any graph made for its renderer.</summary>
        public ObservableCollectionExtended<GraphChoice> Graphs => graphs;
        [Reactive] public partial GraphChoice? Graph { get; set; }

        public sealed class GraphChoice {
            /// <summary>The graph's id; null for the renderer's default.</summary>
            public readonly string? Id;
            readonly string label;
            public GraphChoice(string? id, string label) {
                Id = id;
                this.label = label;
            }
            public override string ToString() => label;
        }

        ObservableCollectionExtended<IResampler> resamplers =
            new ObservableCollectionExtended<IResampler>();
        ObservableCollectionExtended<IWavtool> wavtools =
            new ObservableCollectionExtended<IWavtool>();
        ObservableCollectionExtended<GraphChoice> graphs =
            new ObservableCollectionExtended<GraphChoice>();

        public TrackSettingsViewModel(Guid trackId) {
            ToolsManager.Inst.Initialize();
            this.trackId = trackId;
            var doc = DocManager.Inst.ProjectDoc;
            if (doc.TryGetTrack(trackId, out var trackDoc)) {
                initialRenderSettings = trackDoc.RendererSettings;
                initialExpressionGraph = trackDoc.ExpressionGraph;
                rendererName = Renderers.GetRendererName(trackDoc) ?? string.Empty;
            }
            if (!string.IsNullOrEmpty(rendererName)) {
                var renderer = rendererName;
                resamplers.AddRange(ToolsManager.Inst.Resamplers);
                string? resamplerName = initialRenderSettings.Resampler;
                if (string.IsNullOrEmpty(resamplerName)) {
                    if (!Preferences.Default.DefaultResamplers.TryGetValue(renderer, out resamplerName)) {
                        resamplerName = string.Empty;
                    }
                }
                Resampler = ToolsManager.Inst.GetResampler(resamplerName);
                wavtools.AddRange(Renderers.GetSupportedWavtools(Resampler));
                string? wavtoolName = initialRenderSettings.Wavtool;
                if (string.IsNullOrEmpty(wavtoolName)) {
                    if (!Preferences.Default.DefaultWavtools.TryGetValue(renderer, out wavtoolName)) {
                        wavtoolName = string.Empty;
                    }
                }
                Wavtool = ToolsManager.Inst.GetWavtool(wavtoolName);
                NeedsResampler = Renderers.CLASSIC == renderer;
                NeedsWavtool = Renderers.CLASSIC == renderer;
                var metadata = ExternalRendererRegistry.Renderers
                    .FirstOrDefault(item => string.Equals(item.Id, renderer,
                        StringComparison.OrdinalIgnoreCase))?.Metadata;
                if (metadata != null) {
                    foreach (var pair in metadata.Settings) {
                        initialRenderSettings.Settings.TryGetValue(pair.Key, out var value);
                        RendererSettings.Add(new RendererSettingViewModel(
                            pair.Key, pair.Value, value ?? pair.Value.DefaultValue));
                    }
                }
                HasRendererSettings = RendererSettings.Count > 0;
                HasRenderer = true;

                // The Worldline-R variants share Worldline-R's graphs.
                string slot = Renderers.GetExpressionGraphSlot(renderer);
                bool InSlot(Core.Doc.ExpressionGraphDoc g) =>
                    g.Renderer != null && Renderers.GetExpressionGraphSlot(g.Renderer) == slot;
                string? defaultId = null;
                doc.DefaultExpressionGraphs.TryGetValue(slot, out defaultId);
                var defaultGraph = doc.ExpressionGraphs.FirstOrDefault(g => g.Id == defaultId && InSlot(g));
                string defaultName = defaultGraph != null
                    ? defaultGraph.Name ?? defaultGraph.Id
                    : ThemeManager.GetString("tracks.expressiongraph.none");
                graphs.Add(new GraphChoice(null, $"{ThemeManager.GetString("tracks.expressiongraph.default")} ({defaultName})"));
                graphs.AddRange(doc.ExpressionGraphs.Where(InSlot).Select(g => new GraphChoice(g.Id, g.Name ?? g.Id)));
                Graph = graphs.FirstOrDefault(c => c.Id != null && c.Id == initialExpressionGraph) ?? graphs[0];
            }
            this.WhenAnyValue(x => x.Resampler)
                .OfType<IResampler>()
                .Subscribe(resampler => {
                    resampler?.CheckPermissions();
                    var wavtool = Wavtool;
                    wavtools.Clear();
                    wavtools.AddRange(Renderers.GetSupportedWavtools(resampler));
                    if (wavtool != null && wavtools.Contains(wavtool)) {
                        Wavtool = wavtool;
                    } else {
                        Wavtool = wavtools.FirstOrDefault();
                    }
                });
            this.WhenAnyValue(x => x.Wavtool)
                .OfType<IWavtool>()
                .Subscribe(wavtool => {
                    wavtool?.CheckPermissions();
                });
        }

        public void OpenResamplerLocation() {
            OS.OpenFolder(PathManager.Inst.ResamplersPath);
        }

        public void SetDefaultResampler() {
            if (Resampler != null && !string.IsNullOrEmpty(rendererName)) {
                Preferences.Default.DefaultResamplers[rendererName] = Resampler.ToString() ?? string.Empty;
                Preferences.Save();
            }
        }

        public void OpenWavtoolLocation() {
            OS.OpenFolder(PathManager.Inst.WavtoolsPath);
        }

        public void SetDefaultWavtool() {
            if (Wavtool != null && !string.IsNullOrEmpty(rendererName)) {
                Preferences.Default.DefaultWavtools[rendererName] = Wavtool.ToString() ?? string.Empty;
                Preferences.Save();
            }
        }

        public void Finish() {
            var doc = DocManager.Inst.ProjectDoc;
            if (!doc.TryGetTrack(trackId, out var trackDoc) || string.IsNullOrEmpty(rendererName)) {
                return;
            }
            if (Graph != null && Graph.Id != trackDoc.ExpressionGraph) {
                string? id = Graph.Id;
                int index = trackDoc.TrackNo;
                Core.ExpressionGraph.ExpressionGraphEdits.Apply(doc, draft => draft.TrackOverrides[index] = id);
            }
            bool classic = Renderers.CLASSIC == rendererName;
            var settings = new Core.Doc.RenderSettingsDoc(
                rendererName,
                classic ? Resampler?.ToString() ?? string.Empty : null,
                classic ? Wavtool?.ToString() ?? string.Empty : null,
                RendererSettings.ToImmutableDictionary(row => row.Key, row => row.Value));
            var current = trackDoc.RendererSettings;
            bool settingsChanged = settings.Resampler != current.Resampler || settings.Wavtool != current.Wavtool
                || settings.Settings.Count != current.Settings.Count
                || settings.Settings.Any(pair =>
                    !current.Settings.TryGetValue(pair.Key, out var value) || value != pair.Value);
            if (!settingsChanged) {
                return;
            }
            DocManager.Inst.StartUndoGroup("command.track.setting");
            DocManager.Inst.ExecuteCmd(new TrackChangeRenderSettingCommand(trackId, settings));
            DocManager.Inst.EndUndoGroup();
        }
    }

    public sealed class RendererSettingViewModel {
        public string Key { get; }
        public string Name { get; }
        public string Description { get; }
        public bool IsBoolean { get; }
        public bool IsNumber { get; }
        public bool IsInteger { get; }
        public bool IsChoice { get; }
        public bool IsText => !IsBoolean && !IsNumber && !IsChoice;
        public decimal Minimum { get; }
        public decimal Maximum { get; }
        public IReadOnlyList<string> Choices { get; }
        public bool BoolValue { get; set; }
        public string NumberText { get; set; }
        public string TextValue { get; set; }
        public string ChoiceValue { get; set; }
        public string Value => IsBoolean ? BoolValue.ToString().ToLowerInvariant() :
            IsNumber ? NormalizeNumber() :
            IsChoice ? ChoiceValue : TextValue;

        public RendererSettingViewModel(string key, RendererSettingDescriptor descriptor, string value) {
            Key = key; Name = descriptor.Name; Description = descriptor.Description;
            IsBoolean = descriptor.Type == RendererSettingType.Boolean;
            IsNumber = descriptor.Type is RendererSettingType.Integer or RendererSettingType.Number;
            IsInteger = descriptor.Type == RendererSettingType.Integer;
            IsChoice = descriptor.Type == RendererSettingType.Choice;
            Minimum = (decimal)(descriptor.Min ?? -1000000);
            Maximum = (decimal)(descriptor.Max ?? 1000000);
            Choices = descriptor.Choices;
            BoolValue = bool.TryParse(value, out var boolean) && boolean;
            NumberText = value;
            TextValue = value;
            ChoiceValue = Choices.Contains(value) ? value : descriptor.DefaultValue;
        }

        string NormalizeNumber() {
            if (!decimal.TryParse(NumberText, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) {
                number = 0;
            }
            if (IsInteger) number = decimal.Round(number, 0);
            return Math.Clamp(number, Minimum, Maximum).ToString(CultureInfo.InvariantCulture);
        }
    }
}
