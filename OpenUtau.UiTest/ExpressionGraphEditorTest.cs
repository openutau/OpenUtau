using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.ExpressionGraph;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.UiTest {
    public class ExpressionGraphEditorTest {
        // Node views, left to right.
        static Border[] Nodes(ExpressionGraphCanvas canvas) => canvas.GetVisualDescendants().OfType<Border>()
            .Where(b => b.Parent is Canvas)
            .ToArray();

        // A node view by its localized title, the first text in it.
        static Border Node(ExpressionGraphCanvas canvas, string type) {
            var title = ExpressionGraphCanvas.NodeTitle(type);
            return Nodes(canvas).Single(b => b.GetVisualDescendants().OfType<TextBlock>().First().Text == title);
        }

        static Ellipse[] Dots(ExpressionGraphCanvas canvas, string type) =>
            Node(canvas, type).GetVisualDescendants().OfType<Ellipse>().ToArray();

        static Point Center(Control control, TopLevel window) =>
            control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;

        static void Drag(Window window, Point from, Point to) {
            window.MouseDown(from, MouseButton.Left, RawInputModifiers.None);
            HeadlessUi.Flush();
            window.MouseMove(new Point((from.X + to.X) / 2, (from.Y + to.Y) / 2), RawInputModifiers.LeftMouseButton);
            window.MouseMove(to, RawInputModifiers.LeftMouseButton);
            HeadlessUi.Flush();
            window.MouseUp(to, MouseButton.Left, RawInputModifiers.None);
            HeadlessUi.Flush();
        }

        [Fact]
        public void EditsGraphsWithThePointerAndUndoes() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            HeadlessUi.Errors.Clear();
            var original = DocManager.Inst.ExportMutableProject();
            var project = Core.Format.Ustx.Create();
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(OpenUtau.Core.Doc.MutableProjectBridge.FromMutable(project)));
            var window = new ExpressionsDialog { Width = 1000, Height = 640 };
            try {
                window.Show();
                HeadlessUi.Flush();
                HeadlessUi.SaveScreenshot(window, "ExpressionsTab");
                // The graphs share the expressions window, on their own tab.
                window.FindControl<TabStrip>("Tabs")!.SelectedIndex = 2;
                HeadlessUi.Flush();
                var editor = window.FindControl<ExpressionGraphEditor>("GraphEditor")!;
                var canvas = editor.FindControl<ExpressionGraphCanvas>("Canvas")!;
                var status = editor.FindControl<TextBlock>("Status")!;
                Assert.Empty(Nodes(canvas));

                // A "power" graph for the track's renderer: dyn mapped to gender, not linked yet.
                ExpressionGraphEdits.Apply(DocManager.Inst.ProjectDoc, draft => {
                    var graph = new Core.Doc.ExpressionGraphDoc(
                        "power", "Power", Renderers.WORLDLINE_R2, null,
                        System.Collections.Immutable.ImmutableArray<Core.Doc.GraphNodeDoc>.Empty,
                        System.Collections.Immutable.ImmutableArray<Core.Doc.GraphLinkDoc>.Empty);
                    graph = ExpressionGraphEdits.AddNode(graph, GraphNodeTypes.CurveInput, 20, 40, out int n1);
                    graph = ExpressionGraphEdits.SetNodeParam(graph, n1, "abbr", "dyn");
                    graph = ExpressionGraphEdits.AddNode(graph, GraphNodeTypes.MapRange, 260, 40, out int n2);
                    graph = ExpressionGraphEdits.SetNodeParam(graph, n2, "in_min", "-24");
                    graph = ExpressionGraphEdits.SetNodeParam(graph, n2, "in_max", "12");
                    graph = ExpressionGraphEdits.SetNodeParam(graph, n2, "out_min", "-100");
                    graph = ExpressionGraphEdits.SetNodeParam(graph, n2, "out_max", "100");
                    graph = ExpressionGraphEdits.AddNode(graph, GraphNodeTypes.CurveOutput, 520, 40, out int n3);
                    graph = ExpressionGraphEdits.SetNodeParam(graph, n3, "abbr", "genc");
                    // Unlinked, to show each kind of layout: inputs beside the output, labelled parameters,
                    // and nodes without inputs.
                    graph = ExpressionGraphEdits.AddNode(graph, GraphNodeTypes.Subtract, 540, 140);
                    graph = ExpressionGraphEdits.AddNode(graph, GraphNodeTypes.Clamp, 20, 380);
                    graph = ExpressionGraphEdits.AddNode(graph, GraphNodeTypes.Lfo, 540, 240);
                    graph = ExpressionGraphEdits.AddNode(graph, GraphNodeTypes.PitchInput, 200, 380);
                    graph = ExpressionGraphEdits.AddNode(graph, GraphNodeTypes.PhonemeInput, 200, 460, out int n8);
                    graph = ExpressionGraphEdits.SetNodeParam(graph, n8, "abbr", "vel");
                    graph = ExpressionGraphEdits.AddNode(graph, GraphNodeTypes.MaskedCurveInput, 20, 230, out int n9);
                    graph = ExpressionGraphEdits.SetNodeParam(graph, n9, "abbr", "pito");
                    draft.Graphs.Add(graph);
                    draft.Defaults[Renderers.WORLDLINE_R] = "power";  // the Worldline-R slot
                });
                HeadlessUi.Flush();
                Assert.Equal(9, Nodes(canvas).Length);
                // The track has no singer, so no renderer, and uses no graph.
                Assert.Equal(ThemeManagerString("expressiongraph.unused"), status.Text);

                // Drag from the curve's output to the map's input, then from the map to the output node.
                Drag(window, Center(Dots(canvas, GraphNodeTypes.CurveInput).Single(), window),
                    Center(Dots(canvas, GraphNodeTypes.MapRange).First(), window));
                Drag(window, Center(Dots(canvas, GraphNodeTypes.MapRange).Last(), window),
                    Center(Dots(canvas, GraphNodeTypes.CurveOutput).Single(), window));
                var stored = DocManager.Inst.ProjectDoc.ExpressionGraphs.Single();
                Assert.Equal(new[] { (1, 2), (2, 3) }, stored.Links.Select(l => (l.From, l.To)).OrderBy(l => l));
                Assert.NotNull(ExpressionGraphProgram.Compile(stored, out _));

                // A node linked into itself would close a loop: refused.
                Drag(window, Center(Dots(canvas, GraphNodeTypes.MapRange).Last(), window),
                    Center(Dots(canvas, GraphNodeTypes.MapRange).First(), window));
                Assert.Equal(2, DocManager.Inst.ProjectDoc.ExpressionGraphs.Single().Links.Length);

                // A masked curve has a fallback input and two outputs; a link leaves the one it's dragged from.
                var masked = Dots(canvas, GraphNodeTypes.MaskedCurveInput);
                Assert.Equal(3, masked.Length);
                Drag(window, Center(masked.Last(), window), Center(Dots(canvas, GraphNodeTypes.Subtract)[2], window));
                Assert.Contains(DocManager.Inst.ProjectDoc.ExpressionGraphs.Single().Links,
                    l => l.From == 9 && l.FromPort == "mask" && l.To == 4 && l.ToPort == "b");

                // Move the map node by its header.
                var header = Node(canvas, GraphNodeTypes.MapRange).GetVisualDescendants().OfType<TextBlock>().First();
                var start = Center(header, window);
                Drag(window, start, start + new Point(30, 120));
                var movedNode = DocManager.Inst.ProjectDoc.ExpressionGraphs.Single().Nodes[1];
                Assert.Equal((290f, 160f), (movedNode.X, movedNode.Y));
                HeadlessUi.SaveScreenshot(window, nameof(EditsGraphsWithThePointerAndUndoes));

                // Undo the move and the three links; redo one.
                DocManager.Inst.Undo();
                DocManager.Inst.Undo();
                DocManager.Inst.Undo();
                DocManager.Inst.Undo();
                HeadlessUi.Flush();
                Assert.Empty(DocManager.Inst.ProjectDoc.ExpressionGraphs.Single().Links);
                Assert.Equal(260f, DocManager.Inst.ProjectDoc.ExpressionGraphs.Single().Nodes[1].X);
                DocManager.Inst.Redo();
                HeadlessUi.Flush();
                Assert.Single(DocManager.Inst.ProjectDoc.ExpressionGraphs.Single().Links);
                Assert.Empty(HeadlessUi.Errors.Snapshot());
            } finally {
                window.Close();
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(OpenUtau.Core.Doc.MutableProjectBridge.FromMutable(original)));
            }
        });

        [Fact]
        public void NewGraphsComeWithTheirPitch() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            HeadlessUi.Errors.Clear();
            var original = DocManager.Inst.ExportMutableProject();
            var project = Core.Format.Ustx.Create();
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(OpenUtau.Core.Doc.MutableProjectBridge.FromMutable(project)));
            var window = new ExpressionsDialog { Width = 1100, Height = 640 };
            try {
                window.Show();
                window.FindControl<TabStrip>("Tabs")!.SelectedIndex = 2;
                HeadlessUi.Flush();
                var editor = window.FindControl<ExpressionGraphEditor>("GraphEditor")!;
                var canvas = editor.FindControl<ExpressionGraphCanvas>("Canvas")!;
                var status = editor.FindControl<TextBlock>("Status")!;
                // Without pitch rendering, then with it.
                foreach (var (renderer, nodes) in new[] { (Renderers.WORLDLINE_R2, 9), (Renderers.DIFFSINGER, 6) }) {
                    ExpressionGraphEdits.Apply(DocManager.Inst.ProjectDoc, draft => {
                        draft.Graphs.Clear();
                        draft.Graphs.Add(ExpressionGraphEdits.CreateDefault("g", renderer, renderer));
                    });
                    HeadlessUi.Flush();
                    Assert.Equal(nodes, Nodes(canvas).Length);
                    Assert.Equal(ThemeManagerString("expressiongraph.unused"), status.Text);
                    Assert.Equal(1, editor.FindControl<ComboBox>("PitchCurveBox")!.SelectedIndex);
                    HeadlessUi.SaveScreenshot(window, $"DefaultGraph{renderer}");
                }
                Assert.Empty(HeadlessUi.Errors.Snapshot());
            } finally {
                window.Close();
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(OpenUtau.Core.Doc.MutableProjectBridge.FromMutable(original)));
            }
        });

        [Fact]
        public void RateSliderCommitsAndUndoes() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            HeadlessUi.Errors.Clear();
            var original = DocManager.Inst.ExportMutableProject();
            var project = Core.Format.Ustx.Create();
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(OpenUtau.Core.Doc.MutableProjectBridge.FromMutable(project)));
            var window = new ExpressionsDialog { Width = 1100, Height = 640 };
            try {
                window.Show();
                window.FindControl<TabStrip>("Tabs")!.SelectedIndex = 2;
                ExpressionGraphEdits.Apply(DocManager.Inst.ProjectDoc, draft => {
                    var graph = new Core.Doc.ExpressionGraphDoc(
                        "g", "Rate", Renderers.WORLDLINE_R2, null,
                        System.Collections.Immutable.ImmutableArray.Create(
                            new Core.Doc.GraphNodeDoc(1, GraphNodeTypes.Slew,
                                System.Collections.Immutable.ImmutableDictionary<string, string>.Empty.Add("speed", "100"), 0, 0)),
                        System.Collections.Immutable.ImmutableArray<Core.Doc.GraphLinkDoc>.Empty);
                    draft.Graphs.Add(graph);
                });
                HeadlessUi.Flush();
                var canvas = window.FindControl<ExpressionGraphEditor>("GraphEditor")!
                    .FindControl<ExpressionGraphCanvas>("Canvas")!;
                var slider = Assert.Single(canvas.GetVisualDescendants().OfType<Slider>());
                Assert.Equal(100, slider.Value);
                slider.Value = 125;
                // While dragging, keep the control alive until the gesture commits.
                string? SpeedParam() => DocManager.Inst.ProjectDoc.ExpressionGraphs.Single().Nodes.Single().Parameters
                    .TryGetValue("speed", out var v) ? v : null;
                Assert.Equal("100", SpeedParam());
                slider.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyUpEvent, Key = Key.Right });
                HeadlessUi.Flush();
                Assert.Equal("125", SpeedParam());
                DocManager.Inst.Undo();
                HeadlessUi.Flush();
                Assert.Equal("100", SpeedParam());
                Assert.Equal(100, Assert.Single(canvas.GetVisualDescendants().OfType<Slider>()).Value);
                ExpressionGraphEdits.Apply(DocManager.Inst.ProjectDoc, draft => {
                    var graph = draft.Graphs.Single();
                    graph = ExpressionGraphEdits.AddNode(graph, GraphNodeTypes.Constant, 0, 0, out int constId);
                    graph = ExpressionGraphEdits.TryLink(graph, constId, 1, "speed");
                    draft.Graphs[0] = graph;
                });
                HeadlessUi.Flush();
                Assert.Empty(canvas.GetVisualDescendants().OfType<Slider>());
                DocManager.Inst.Undo();
                HeadlessUi.Flush();
                Assert.Equal(100, Assert.Single(canvas.GetVisualDescendants().OfType<Slider>()).Value);
                Assert.Empty(HeadlessUi.Errors.Snapshot());
            } finally {
                window.Close();
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(OpenUtau.Core.Doc.MutableProjectBridge.FromMutable(original)));
            }
        });

        [Fact]
        public void TrackSettingsPickTheTracksGraph() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            HeadlessUi.Errors.Clear();
            var original = DocManager.Inst.ExportMutableProject();
            var project = Core.Format.Ustx.Create();
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(OpenUtau.Core.Doc.MutableProjectBridge.FromMutable(project)));
            ExpressionGraphEdits.Apply(DocManager.Inst.ProjectDoc, draft => {
                var emptyNodes = System.Collections.Immutable.ImmutableArray<Core.Doc.GraphNodeDoc>.Empty;
                var emptyLinks = System.Collections.Immutable.ImmutableArray<Core.Doc.GraphLinkDoc>.Empty;
                draft.Graphs.Add(new Core.Doc.ExpressionGraphDoc("a", "Graph A", Renderers.WORLDLINE_R2, null, emptyNodes, emptyLinks));
                draft.Graphs.Add(new Core.Doc.ExpressionGraphDoc("b", "Graph B", Renderers.WORLDLINE_R2, null, emptyNodes, emptyLinks));
                draft.Graphs.Add(new Core.Doc.ExpressionGraphDoc("c", "Graph C", Renderers.DIFFSINGER, null, emptyNodes, emptyLinks));
                // Defaults are per slot: the Worldline-R variants share Worldline-R's.
                draft.Defaults[Renderers.WORLDLINE_R] = "a";
            });
            var trackId = DocManager.Inst.ProjectDoc.Tracks[0].Id;
            DocManager.Inst.ExecuteDocEdit(d => Core.Doc.ProjectDocReducers.UpdateTrack(d, trackId,
                t => t with { RendererSettings = t.RendererSettings with { Renderer = Renderers.WORLDLINE_R2 } }));
            var dialog = new TrackSettingsDialog(trackId);
            try {
                dialog.Show();
                HeadlessUi.Flush();
                // The renderer's default, then the graphs made for this renderer only.
                var box = dialog.GetVisualDescendants().OfType<ComboBox>().Single(c => c.IsVisible);
                Assert.Equal(new[] { $"{ThemeManagerString("tracks.expressiongraph.default")} (Graph A)", "Graph A", "Graph B" },
                    box.Items.Select(i => i!.ToString()));
                Assert.Equal(0, box.SelectedIndex);
                HeadlessUi.SaveScreenshot(dialog, nameof(TrackSettingsPickTheTracksGraph));
                box.SelectedIndex = 2;
                dialog.GetVisualDescendants().OfType<Button>().Last().RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                HeadlessUi.Flush();
                Assert.Equal("b", DocManager.Inst.ProjectDoc.Tracks[0].ExpressionGraph);
                DocManager.Inst.Undo();
                Assert.Null(DocManager.Inst.ProjectDoc.Tracks[0].ExpressionGraph);
                DocManager.Inst.Redo();
                Assert.Equal("b", DocManager.Inst.ProjectDoc.Tracks[0].ExpressionGraph);
                // Accepting unchanged settings must not add an undo entry.
                var unchanged = new TrackSettingsDialog(trackId);
                try {
                    unchanged.Show();
                    HeadlessUi.Flush();
                    unchanged.GetVisualDescendants().OfType<Button>().Last().RaiseEvent(
                        new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    HeadlessUi.Flush();
                } finally {
                    unchanged.Close();
                }
                DocManager.Inst.Undo();
                Assert.Null(DocManager.Inst.ProjectDoc.Tracks[0].ExpressionGraph);
                Assert.Empty(HeadlessUi.Errors.Snapshot());
            } finally {
                dialog.Close();
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(OpenUtau.Core.Doc.MutableProjectBridge.FromMutable(original)));
            }
        });

        static string? ThemeManagerString(string key) => Application.Current!.FindResource(key) as string;
    }
}
