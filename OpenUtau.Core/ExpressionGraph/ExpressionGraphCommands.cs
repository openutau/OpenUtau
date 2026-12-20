using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using OpenUtau.Core.Doc;

namespace OpenUtau.Core.ExpressionGraph {
    /// <summary>
    /// An immutable snapshot of everything about expression graphs a project stores:
    /// the library, the default graph of each renderer, and each track's override.
    /// </summary>
    public sealed class ExpressionGraphState {
        public readonly ImmutableArray<ExpressionGraphDoc> Graphs;
        public readonly ImmutableDictionary<string, string> Defaults;
        public readonly ImmutableArray<string?> TrackOverrides;

        public ExpressionGraphState(
                IEnumerable<ExpressionGraphDoc> graphs,
                IReadOnlyDictionary<string, string> defaults,
                IEnumerable<string?> trackOverrides) {
            Graphs = graphs is ImmutableArray<ExpressionGraphDoc> arr ? arr : graphs.ToImmutableArray();
            Defaults = defaults is ImmutableDictionary<string, string> dict ? dict : defaults.ToImmutableDictionary();
            TrackOverrides = trackOverrides is ImmutableArray<string?> ov ? ov : trackOverrides.ToImmutableArray();
        }

        public static ExpressionGraphState Capture(ProjectDoc doc) => new ExpressionGraphState(
            doc.ExpressionGraphs,
            doc.DefaultExpressionGraphs,
            doc.Tracks.Select(t => t.ExpressionGraph));
    }

    /// <summary>
    /// Replaces the project's expression graphs with a new state, undoably. Every graph edit goes through it:
    /// the editor builds the new state from a draft and executes this.
    /// </summary>
    public class SetExpressionGraphsCommand : DocEditCommand {
        readonly ExpressionGraphState after;

        public SetExpressionGraphsCommand(ExpressionGraphState after) {
            this.after = after;
        }

        public override ValidateOptions ValidateOptions => new ValidateOptions {
            SkipTiming = true,
            SkipPhonemizer = true,
            SkipPhoneme = true,
        };
        public override string ToString() => "Edit expression graphs";
        public override ProjectDoc Reduce(ProjectDoc doc) {
            var tracks = doc.Tracks;
            var tracksBuilder = ImmutableArray.CreateBuilder<TrackDoc>(tracks.Length);
            bool tracksChanged = false;
            for (int i = 0; i < tracks.Length; i++) {
                var t = tracks[i];
                if (i < after.TrackOverrides.Length && t.ExpressionGraph != after.TrackOverrides[i]) {
                    tracksBuilder.Add(t with { ExpressionGraph = after.TrackOverrides[i] });
                    tracksChanged = true;
                } else {
                    tracksBuilder.Add(t);
                }
            }
            return doc with {
                ExpressionGraphs = after.Graphs,
                DefaultExpressionGraphs = after.Defaults,
                Tracks = tracksChanged ? tracksBuilder.MoveToImmutable() : tracks,
            };
        }
    }

    /// <summary>Edits that build a new state from the project's current one.</summary>
    public static class ExpressionGraphEdits {
        /// <summary>A mutable working draft of the project's graphs, defaults and overrides.</summary>
        public sealed class Draft {
            public readonly List<ExpressionGraphDoc> Graphs;
            public readonly Dictionary<string, string> Defaults;
            public readonly List<string?> TrackOverrides;

            public Draft(ProjectDoc doc) {
                Graphs = doc.ExpressionGraphs.ToList();
                Defaults = new Dictionary<string, string>(doc.DefaultExpressionGraphs);
                TrackOverrides = doc.Tracks.Select(t => t.ExpressionGraph).ToList();
            }

            public ExpressionGraphDoc? Find(string id) => Graphs.FirstOrDefault(g => g.Id == id);

            public void Update(string id, Func<ExpressionGraphDoc, ExpressionGraphDoc> transform) {
                for (int i = 0; i < Graphs.Count; i++) {
                    if (Graphs[i].Id == id) {
                        Graphs[i] = transform(Graphs[i]);
                        return;
                    }
                }
            }

            public ExpressionGraphState ToState() => new ExpressionGraphState(Graphs, Defaults, TrackOverrides);

            /// <summary>An id not used by any graph, based on a name.</summary>
            public string NewId(string name) {
                var baseId = new string(name.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray()).Trim('_');
                if (string.IsNullOrEmpty(baseId)) {
                    baseId = "graph";
                }
                var id = baseId;
                for (int i = 2; Graphs.Any(g => g.Id == id); ++i) {
                    id = $"{baseId}_{i}";
                }
                return id;
            }

            /// <summary>Removes a graph and every reference to it.</summary>
            public void Remove(string id) {
                Graphs.RemoveAll(g => g.Id == id);
                foreach (var key in Defaults.Where(kv => kv.Value == id).Select(kv => kv.Key).ToList()) {
                    Defaults.Remove(key);
                }
                for (int i = 0; i < TrackOverrides.Count; ++i) {
                    if (TrackOverrides[i] == id) {
                        TrackOverrides[i] = null;
                    }
                }
            }
        }

        /// <summary>Applies an edit to a draft of the project's graphs and executes it as one undoable step.</summary>
        public static void Apply(ProjectDoc doc, Action<Draft> edit, DocManager? docManager = null) {
            docManager ??= DocManager.Inst;
            var draft = new Draft(doc);
            edit(draft);
            docManager.StartUndoGroup("command.expressiongraph.edit");
            docManager.ExecuteCmd(new SetExpressionGraphsCommand(draft.ToState()));
            docManager.EndUndoGroup();
        }

        /// <summary>
        /// Links an output into a node's input port, replacing any link already into that port.
        /// Returns false (with <paramref name="updated"/> equal to <paramref name="graph"/>) if the link
        /// would close a cycle or the port doesn't exist.
        /// </summary>
        public static bool TryLink(
                ExpressionGraphDoc graph, int from, int to, string port,
                string? fromPort, out ExpressionGraphDoc updated) {
            var target = graph.Nodes.FirstOrDefault(n => n.Id == to);
            var source = graph.Nodes.FirstOrDefault(n => n.Id == from);
            if (target == null || source == null
                    || !GraphNodeTypes.TryGet(target.Type, out var targetType) || !targetType.Ports.Contains(port)
                    || !GraphNodeTypes.TryGet(source.Type, out var sourceType) || sourceType.OutputIndex(fromPort) < 0
                    || ExpressionGraphProgram.WouldCreateCycle(graph, from, to)) {
                updated = graph;
                return false;
            }
            var links = ImmutableArray.CreateBuilder<GraphLinkDoc>(graph.Links.Length + 1);
            for (int i = 0; i < graph.Links.Length; i++) {
                var l = graph.Links[i];
                if (l.To != to || l.ToPort != port) {
                    links.Add(l);
                }
            }
            // The only output of a node needs no name.
            links.Add(new GraphLinkDoc(
                From: from,
                FromPort: sourceType.Outputs.Length > 1 ? fromPort ?? sourceType.Outputs[0] : null,
                To: to,
                ToPort: port));
            updated = graph with { Links = links.ToImmutable() };
            return true;
        }

        public static ExpressionGraphDoc TryLink(
                ExpressionGraphDoc graph, int from, int to, string port, string? fromPort = null) {
            TryLink(graph, from, to, port, fromPort, out var updated);
            return updated;
        }

        /// <summary>Removes every link entering the given node/port.</summary>
        public static ExpressionGraphDoc RemoveLinksTo(ExpressionGraphDoc graph, int to, string? toPort) {
            var links = ImmutableArray.CreateBuilder<GraphLinkDoc>(graph.Links.Length);
            bool changed = false;
            for (int i = 0; i < graph.Links.Length; i++) {
                var l = graph.Links[i];
                if (l.To == to && l.ToPort == toPort) {
                    changed = true;
                } else {
                    links.Add(l);
                }
            }
            return changed ? graph with { Links = links.ToImmutable() } : graph;
        }

        /// <summary>Removes a node and its links.</summary>
        public static ExpressionGraphDoc RemoveNode(ExpressionGraphDoc graph, int id) {
            var nodes = graph.Nodes.Where(n => n.Id != id).ToImmutableArray();
            var links = graph.Links.Where(l => l.From != id && l.To != id).ToImmutableArray();
            return graph with { Nodes = nodes, Links = links };
        }

        /// <summary>Sets or removes (when <paramref name="value"/> is null) a parameter on a node.</summary>
        public static ExpressionGraphDoc SetNodeParam(ExpressionGraphDoc graph, int nodeId, string key, string? value) {
            for (int i = 0; i < graph.Nodes.Length; i++) {
                var node = graph.Nodes[i];
                if (node.Id == nodeId) {
                    var nextParams = value == null
                        ? node.Parameters.Remove(key)
                        : node.Parameters.SetItem(key, value);
                    return graph with { Nodes = graph.Nodes.SetItem(i, node with { Parameters = nextParams }) };
                }
            }
            return graph;
        }

        public static ExpressionGraphDoc SetNodeParam(ExpressionGraphDoc graph, int nodeId, string key, float value) =>
            SetNodeParam(graph, nodeId, key, value.ToString(CultureInfo.InvariantCulture));

        /// <summary>Moves a set of nodes to new coordinates.</summary>
        public static ExpressionGraphDoc MoveNodes(ExpressionGraphDoc graph, IEnumerable<(int id, float x, float y)> moves) {
            var map = new Dictionary<int, (float x, float y)>();
            foreach (var (id, x, y) in moves) {
                map[id] = (x, y);
            }
            if (map.Count == 0) {
                return graph;
            }
            var nodes = ImmutableArray.CreateBuilder<GraphNodeDoc>(graph.Nodes.Length);
            bool changed = false;
            for (int i = 0; i < graph.Nodes.Length; i++) {
                var n = graph.Nodes[i];
                if (map.TryGetValue(n.Id, out var pos) && (n.X != pos.x || n.Y != pos.y)) {
                    nodes.Add(n with { X = pos.x, Y = pos.y });
                    changed = true;
                } else {
                    nodes.Add(n);
                }
            }
            return changed ? graph with { Nodes = nodes.ToImmutable() } : graph;
        }

        /// <summary>A copy of some nodes and the links among them, to paste with <see cref="PasteNodes"/>.</summary>
        public static ExpressionGraphDoc CopyNodes(ExpressionGraphDoc graph, IEnumerable<int> ids) {
            var copied = new HashSet<int>(ids);
            return new ExpressionGraphDoc(
                Id: string.Empty,
                Name: null,
                Renderer: graph.Renderer,
                PreferredPitchCurve: null,
                Nodes: graph.Nodes.Where(n => copied.Contains(n.Id)).ToImmutableArray(),
                Links: graph.Links.Where(l => copied.Contains(l.From) && copied.Contains(l.To)).ToImmutableArray());
        }

        /// <summary>
        /// Adds copied nodes under new ids, moved by (dx, dy), with the links among them.
        /// </summary>
        public static ExpressionGraphDoc PasteNodes(
                ExpressionGraphDoc graph, ExpressionGraphDoc copied, float dx, float dy, out List<int> pastedIds) {
            int next = graph.Nodes.Length == 0 ? 1 : graph.Nodes.Max(n => n.Id) + 1;
            var ids = new Dictionary<int, int>();
            var nodes = graph.Nodes.ToBuilder();
            foreach (var node in copied.Nodes) {
                int newId = ids[node.Id] = next++;
                nodes.Add(node with { Id = newId, X = node.X + dx, Y = node.Y + dy });
            }
            var links = graph.Links.ToBuilder();
            foreach (var link in copied.Links) {
                if (ids.TryGetValue(link.From, out int from) && ids.TryGetValue(link.To, out int to)) {
                    links.Add(link with { From = from, To = to });
                }
            }
            pastedIds = ids.Values.ToList();
            return graph with { Nodes = nodes.ToImmutable(), Links = links.ToImmutable() };
        }

        /// <summary>
        /// A new graph for a renderer, drawing and loading pitch into the pitch override (PITO), which replaces the
        /// pitch wherever it has a value. Underneath it: for a renderer that renders pitch, the rendered pitch
        /// (RPIT) where stored, else the notes, plus PITD; for any other, today's pitch: pitch bends, vibrato,
        /// MOD+ and PITD added up.
        /// </summary>
        public static ExpressionGraphDoc CreateDefault(string id, string name, string renderer) {
            Render.IRenderer? instance = null;
            try {
                instance = Render.Renderers.GetOrCreate(renderer);
            } catch {
                instance = null;
            }
            return CreateDefault(id, name, renderer, instance?.SupportsRenderPitch == true);
        }

        internal static ExpressionGraphDoc CreateDefault(string id, string name, string renderer, bool rendersPitch) {
            var graph = new ExpressionGraphDoc(
                Id: id,
                Name: name,
                Renderer: renderer,
                PreferredPitchCurve: Format.Ustx.PITO,
                Nodes: ImmutableArray<GraphNodeDoc>.Empty,
                Links: ImmutableArray<GraphLinkDoc>.Empty);
            int Pitch(string source, float x, float y) {
                graph = AddNode(graph, GraphNodeTypes.PitchInput, x, y, out int nodeId);
                graph = SetNodeParam(graph, nodeId, "source", source);
                return nodeId;
            }
            int Curve(string type, string abbr, float x, float y) {
                graph = AddNode(graph, type, x, y, out int nodeId);
                graph = SetNodeParam(graph, nodeId, "abbr", abbr);
                return nodeId;
            }
            int Add(int a, int b, float x, float y) {
                graph = AddNode(graph, GraphNodeTypes.Add, x, y, out int nodeId);
                graph = TryLink(graph, a, nodeId, "a");
                graph = TryLink(graph, b, nodeId, "b");
                return nodeId;
            }
            int underneath;
            if (rendersPitch) {
                int notes = Pitch("notes", 20, 40);
                int rendered = Curve(GraphNodeTypes.MaskedCurveInput, Format.Ustx.RPIT, 160, 40);
                graph = TryLink(graph, notes, rendered, "fallback");
                underneath = Add(rendered, Curve(GraphNodeTypes.CurveInput, Format.Ustx.PITD, 160, 160), 390, 100);
            } else {
                int sum = Add(Pitch("pitch_bend", 20, 20), Pitch("vibrato", 20, 110), 160, 60);
                sum = Add(sum, Pitch("mod_plus", 20, 200), 270, 130);
                underneath = Add(sum, Curve(GraphNodeTypes.CurveInput, Format.Ustx.PITD, 20, 290), 380, 200);
            }
            int overrides = Curve(GraphNodeTypes.MaskedCurveInput, Format.Ustx.PITO, 500, 100);
            graph = TryLink(graph, underneath, overrides, "fallback");
            graph = AddNode(graph, GraphNodeTypes.PitchOutput, 740, 100, out int outputId);
            graph = TryLink(graph, overrides, outputId, GraphNodeTypes.Value, GraphNodeTypes.Value);
            return graph;
        }

        /// <summary>Adds a node of a type with its parameters' defaults.</summary>
        public static ExpressionGraphDoc AddNode(ExpressionGraphDoc graph, string type, float x, float y, out int nodeId) {
            nodeId = graph.Nodes.Length == 0 ? 1 : graph.Nodes.Max(n => n.Id) + 1;
            var paramBuilder = ImmutableDictionary.CreateBuilder<string, string>();
            foreach (var parameter in GraphNodeTypes.ParametersOf(type)) {
                if (parameter.Default != null) {
                    paramBuilder[parameter.Name] = parameter.Default;
                }
            }
            var node = new GraphNodeDoc(nodeId, type, paramBuilder.ToImmutable(), x, y);
            return graph with { Nodes = graph.Nodes.Add(node) };
        }

        public static ExpressionGraphDoc AddNode(ExpressionGraphDoc graph, string type, float x, float y) =>
            AddNode(graph, type, x, y, out _);
    }
}
