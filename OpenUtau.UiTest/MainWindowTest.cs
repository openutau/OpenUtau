using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.UiTest {
    /// <summary>
    /// Smoke tests that launch the real main window on the headless platform.
    /// Checks are meant to survive UI redesigns: no errors, the right app state (from view models),
    /// key parts present with real size (by type or x:Name, not text or position), and a non-blank frame.
    /// </summary>
    public class MainWindowTest {
        static bool coreInitialized;

        // What SplashWindow.Start does before showing the main window, minus audio. The splash itself
        // can't run headless: it waits for screens, which the headless platform doesn't report.
        internal static void InitCore() {
            if (coreInitialized) {
                return;
            }
            coreInitialized = true;
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            UpdaterDialog.CheckForUpdateEnabled = false;
            ToolsManager.Inst.Initialize();
            SingerManager.Inst.Initialize();
            DocManager.Inst.Initialize(
                Thread.CurrentThread,
                action => Avalonia.Threading.Dispatcher.UIThread.Post(action));
            DocManager.Inst.AddSubscriber(HeadlessUi.Errors);
        }

        // Opens the main window as the splash window would, runs the test, then saves a screenshot
        // of the final state (also when the test fails) and closes the window.
        static void WithMainWindow(string name, Action<MainWindow> test) {
            HeadlessUi.Run(() => {
                InitCore();
                HeadlessUi.Errors.Clear();
                var window = new MainWindow { Width = 1280, Height = 800 };
                try {
                    window.Show();
                    window.InitProject();
                    HeadlessUi.Flush();
                    test(window);
                    HeadlessUi.Flush();
                    var errors = HeadlessUi.Errors.Snapshot();
                    Assert.True(errors.Count == 0, "Errors reported:\n" + string.Join("\n", errors));
                } finally {
                    HeadlessUi.Flush();
                    HeadlessUi.SaveScreenshot(window, name);
                    window.Close();
                }
            });
        }

        static void AssertHasSize(Control? control) {
            Assert.NotNull(control);
            Assert.True(control.IsEffectivelyVisible, $"{control} is not visible");
            Assert.True(control.Bounds.Width > 0 && control.Bounds.Height > 0, $"{control} has no size");
        }

        static void AssertRendered(Window window) {
            // A blank window has one or two colors; the smallest drawn page has dozens.
            Assert.True(HeadlessUi.CountRenderedColors(window) > 10, "The window looks blank");
        }

        static void Click(Window window, Control target) {
            var center = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window);
            Assert.NotNull(center);
            window.MouseDown(center.Value, MouseButton.Left);
            window.MouseUp(center.Value, MouseButton.Left);
            HeadlessUi.Flush();
        }

        // Finds a button by its localized label's resource key, so it survives text and layout changes.
        static Button FindButtonWithText(Window window, string resourceKey) {
            var text = window.FindResource(resourceKey) as string;
            Assert.False(string.IsNullOrEmpty(text));
            var button = window.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.IsEffectivelyVisible &&
                    b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == text));
            Assert.NotNull(button);
            return button;
        }

        static MainWindowViewModel ViewModelOf(Window window) => Assert.IsType<MainWindowViewModel>(window.DataContext);

        [Fact]
        public void LaunchShowsStartPage() {
            WithMainWindow(nameof(LaunchShowsStartPage), window => {
                Assert.Equal(0, ViewModelOf(window).Page);
                AssertHasSize(window.GetVisualDescendants().OfType<Menu>().FirstOrDefault());
                AssertHasSize(FindButtonWithText(window, "welcome.new"));
                AssertRendered(window);
            });
        }

        [Theory]
        [InlineData(60)]
        [InlineData(240)]
        public void AdjustTempoPreservesPartAndNoteBoundaries(int bpm) {
            WithMainWindow($"{nameof(AdjustTempoPreservesPartAndNoteBoundaries)}-{bpm}", window => {
                Click(window, FindButtonWithText(window, "welcome.new"));
                var project = new UProject();
                var part = new UVoicePart { position = 480, Duration = 1920 };
                part.notes.Add(project.CreateNote(60, 240, 480));
                project.parts.Add(part);
                project.timeAxis.BuildSegments(project);
                var manager = DocManager.Inst;
                manager.ExecuteCmd(new LoadProjectNotification(MutableProjectBridge.FromMutable(project)));
                HeadlessUi.Flush();
                var original = manager.ProjectDoc;

                var header = window.FindResource("menu.project.remaptimeaxis");
                var item = window.GetLogicalDescendants().OfType<MenuItem>().Single(i => Equals(i.Header, header));
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                HeadlessUi.Flush();
                var dialog = window.OwnedWindows.OfType<TypeInDialog>().Single();
                dialog.SetText(bpm.ToString());
                Click(dialog, dialog.FindControl<Button>("OkButton")!);

                var doc = manager.ProjectDoc;
                var remapped = Assert.IsType<VoicePartDoc>(Assert.Single(doc.Parts));
                var note = Assert.Single(remapped.Notes);
                Assert.Equal(bpm, doc.TimeAxis.Tempos[0].Bpm);
                Assert.Equal(500, doc.TimeAxis.TickPosToMsPos(remapped.Position), 5);
                Assert.Equal(750, doc.TimeAxis.TickPosToMsPos(remapped.Position + note.Position), 5);
                Assert.Equal(1250, doc.TimeAxis.TickPosToMsPos(remapped.Position + note.End), 5);
                Assert.Equal(2500, doc.TimeAxis.TickPosToMsPos(remapped.End), 5);

                manager.Undo();
                Assert.Equal(original.Parts[0], Assert.Single(manager.ProjectDoc.Parts));
                manager.Redo();
                Assert.Equal(remapped, Assert.Single(manager.ProjectDoc.Parts));
            });
        }

        [Fact]
        public void OpeningNotePropertiesPreservesAnActiveEdit() {
            HeadlessUi.Run(() => {
                InitCore();
                var manager = DocManager.Inst;
                manager.StartUndoGroup("command.part.move");
                try {
                    var panel = new NotePropertiesViewModel();
                    manager.RemoveSubscriber(panel);
                    Assert.True(manager.HasOpenUndoGroup);
                } finally {
                    if (manager.HasOpenUndoGroup) {
                        manager.EndUndoGroup();
                    }
                }
            });
        }

        [Fact]
        public void LosingPartCaptureEndsTheDrag() {
            WithMainWindow(nameof(LosingPartCaptureEndsTheDrag), window => {
                var project = new UProject();
                var part = new UVoicePart { position = 0, Duration = 15360 };
                part.notes.Add(project.CreateNote(60, 480, 480));
                project.parts.Add(part);
                project.timeAxis.BuildSegments(project);
                var manager = DocManager.Inst;
                manager.ExecuteCmd(new LoadProjectNotification(MutableProjectBridge.FromMutable(project)));
                ViewModelOf(window).Page = 1;
                HeadlessUi.Flush();

                var canvas = window.FindControl<Control>("partsCanvas")!;
                var tracks = ViewModelOf(window).TracksViewModel;
                var middle = tracks.TickTrackToPoint(1440, 0) + new Point(0, tracks.TrackHeight / 2);
                AssertHasSize(canvas);
                var start = canvas.TranslatePoint(middle, window)!.Value;
                IPointer? pointer = null;
                canvas.AddHandler(InputElement.PointerPressedEvent, (_, e) => pointer = e.Pointer, RoutingStrategies.Tunnel);
                window.MouseMove(start);
                window.MouseDown(start, MouseButton.Left);
                Assert.NotNull(pointer);
                Assert.True(manager.HasOpenUndoGroup);
                pointer.Capture(null);
                var next = start + new Point(120, 0);
                window.MouseMove(next);
                Assert.False(manager.HasOpenUndoGroup);
                Assert.Equal(0, Assert.Single(manager.ProjectDoc.Parts).Position);
                Assert.False(manager.GetUndoState(out _));

                // The very next press must start a new drag with its own offset and undo group.
                window.MouseDown(next, MouseButton.Left);
                var end = next + new Point(60, 0);
                window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                window.MouseUp(end, MouseButton.Left);
                Assert.False(manager.HasOpenUndoGroup);
                Assert.True(Assert.Single(manager.ProjectDoc.Parts).Position > 0);
                manager.Undo();
                Assert.Equal(0, Assert.Single(manager.ProjectDoc.Parts).Position);
                Assert.False(manager.GetUndoState(out _));
            });
        }

        [Fact]
        public void NewProjectOpensEditor() {
            WithMainWindow(nameof(NewProjectOpensEditor), window => {
                Click(window, FindButtonWithText(window, "welcome.new"));

                Assert.Equal(1, ViewModelOf(window).Page);
                var trackCount = DocManager.Inst.ProjectDoc.Tracks.Length;
                Assert.True(trackCount > 0);
                // One header per track in the new project.
                var headers = window.GetVisualDescendants().OfType<TrackHeader>().ToList();
                Assert.Equal(trackCount, headers.Count);
                Assert.All(headers, header => AssertHasSize(header));
                AssertHasSize(window.FindControl<Control>("partsCanvas"));
                AssertRendered(window);
            });
        }

        class FakeSinger : USinger {
            readonly string name;
            readonly USingerType type;
            public FakeSinger(string name, USingerType type = USingerType.Classic) {
                this.name = name;
                this.type = type;
                found = true;
            }
            public override string Id => name;
            public override string Name => name;
            public override USingerType SingerType => type;
            public override IList<string> SearchTerms { get; } = new List<string>();
        }

        // Adds singers that aren't loadable, so the test must not select them.
        static void WithFakeSingers(int count, IEnumerable<int> favorites, IEnumerable<int> recents, Action<List<FakeSinger>> test) {
            var singers = Enumerable.Range(0, count).Select(i => new FakeSinger($"Fake Singer {i:00}")).ToList();
            var manager = SingerManager.Inst;
            var prefs = Preferences.Default;
            var (oldFavorites, oldRecents) = (prefs.FavoriteSingers, prefs.RecentSingers);
            manager.SingerGroups.TryGetValue(USingerType.Classic, out var oldGroup);
            try {
                singers.ForEach(singer => manager.Singers[singer.Id] = singer);
                manager.SingerGroups[USingerType.Classic] = (oldGroup ?? new List<USinger>()).Concat(singers).ToList();
                prefs.FavoriteSingers = favorites.Select(i => singers[i].Id).ToList();
                prefs.RecentSingers = recents.Select(i => singers[i].Id).ToList();
                test(singers);
            } finally {
                singers.ForEach(singer => manager.Singers.Remove(singer.Id));
                if (oldGroup == null) {
                    manager.SingerGroups.Remove(USingerType.Classic);
                } else {
                    manager.SingerGroups[USingerType.Classic] = oldGroup;
                }
                (prefs.FavoriteSingers, prefs.RecentSingers) = (oldFavorites, oldRecents);
            }
        }

        [Fact]
        public void SingerFlyoutFiltersByType() {
            WithMainWindow(nameof(SingerFlyoutFiltersByType), window => WithSingersOfTypes(
                    new[] { USingerType.Classic, USingerType.DiffSinger, USingerType.DiffSinger }, singers => {
                Click(window, FindButtonWithText(window, "welcome.new"));
                var header = window.GetVisualDescendants().OfType<TrackHeader>().First();
                Click(window, header.FindControl<Button>("SingerButton")!);

                var flyout = window.GetVisualDescendants().OfType<SingerFlyout>().SingleOrDefault();
                AssertHasSize(flyout);
                var viewModel = Assert.IsType<SingerFlyoutViewModel>(flyout.DataContext);
                var chipsRow = flyout.FindControl<ItemsControl>("TypeChips");
                var grid = flyout.FindControl<ScrollViewer>("TileScroller");
                AssertHasSize(chipsRow);
                AssertHasSize(grid);
                // The chips are rebuilt on every click, so look them up again rather than keeping them.
                List<Button> Chips() => flyout.GetVisualDescendants().OfType<Button>()
                    .Where(button => button.Classes.Contains("typeChip")).ToList();
                USingerType? TypeOf(Button button) => ((SingerTypeChipViewModel) button.DataContext!).Type;
                bool Lit(Button button) => button.Classes.Contains("on");

                // All-hot: the All chip and every type chip are lit.
                Assert.True(viewModel.ShowTypeFilter);
                var types = Chips().Select(TypeOf).ToList();
                Assert.Contains(null, types);
                Assert.Contains(USingerType.Classic, types);
                Assert.Contains(USingerType.DiffSinger, types);
                Assert.All(Chips(), chip => Assert.True(Lit(chip)));
                var allCount = viewModel.GridTileCount;
                var allTiles = viewModel.Tiles.Select(tile => tile.Singer).ToList();

                // One-hot: a picked type leaves only its chip lit and only its singers in the grid.
                var diffsinger = Chips().Single(chip => TypeOf(chip) == USingerType.DiffSinger);
                Click(window, diffsinger);
                Assert.Equal(USingerType.DiffSinger, viewModel.TypeFilter);
                Assert.Equal(new[] { singers[1], singers[2] },
                    viewModel.Tiles.Select(tile => tile.Singer).Where(allTiles.Contains));
                Assert.All(viewModel.Tiles, tile => Assert.Equal(USingerType.DiffSinger, tile.Singer.SingerType));
                Assert.All(Chips(), chip => Assert.Equal(TypeOf(chip) == USingerType.DiffSinger, Lit(chip)));
                // The grid shrinks to the filtered singers, while the chips row still fits beside it.
                Assert.True(viewModel.GridTileCount < allCount);
                Assert.True(chipsRow.Bounds.Width <= grid.Bounds.Width, "The filter row is cut off");
                AssertRendered(window);

                // Clicking the lit type goes back to all-hot.
                Click(window, Chips().Single(chip => TypeOf(chip) == USingerType.DiffSinger));
                Assert.Null(viewModel.TypeFilter);
                Assert.Equal(allCount, viewModel.GridTileCount);
                Assert.Equal(allTiles, viewModel.Tiles.Select(tile => tile.Singer));
                Assert.All(Chips(), chip => Assert.True(Lit(chip)));

                // The search narrows within the filter, and the All chip is a way back from a one-hot filter.
                var classic = Chips().Single(chip => TypeOf(chip) == USingerType.Classic);
                Click(window, classic);
                viewModel.SearchText = "diffsinger";
                HeadlessUi.Flush();
                Assert.DoesNotContain(singers[0], viewModel.Tiles.Select(tile => tile.Singer));
                Assert.All(viewModel.Tiles, tile => Assert.Equal(USingerType.DiffSinger, tile.Singer.SingerType));
                Click(window, Chips().Single(chip => TypeOf(chip) == null));
                Assert.Null(viewModel.TypeFilter);
                Assert.Contains(singers[1], viewModel.Tiles.Select(tile => tile.Singer));
                Assert.Contains(singers[2], viewModel.Tiles.Select(tile => tile.Singer));
                Assert.DoesNotContain(singers[0], viewModel.Tiles.Select(tile => tile.Singer));
                Assert.False(viewModel.NoMatch);
                AssertRendered(window);
            }));
        }

        [Fact]
        public void SingerFlyoutScrollsWithWheel() {
            WithMainWindow(nameof(SingerFlyoutScrollsWithWheel), window => WithFakeSingers(40, new int[0], new int[0], singers => {
                Click(window, FindButtonWithText(window, "welcome.new"));
                var header = window.GetVisualDescendants().OfType<TrackHeader>().First();
                Click(window, header.FindControl<Button>("SingerButton")!);

                var flyout = window.GetVisualDescendants().OfType<SingerFlyout>().SingleOrDefault();
                AssertHasSize(flyout);
                // The headless platform reports no screens, so set what FitToScreen would work out.
                flyout.LimitGrid(3, 4);
                HeadlessUi.Flush();

                var grid = flyout.FindControl<ScrollViewer>("TileScroller");
                AssertHasSize(grid);
                Assert.True(grid.Bounds.Width <= 4 * 180, $"The grid is {grid.Bounds.Width} wide, past its column limit");
                Assert.True(grid.Extent.Width > grid.Viewport.Width, "The grid has nothing to scroll");

                var center = grid.TranslatePoint(new Point(grid.Bounds.Width / 2, grid.Bounds.Height / 2), window);
                Assert.NotNull(center);
                window.MouseWheel(center.Value, new Vector(0, -1));
                HeadlessUi.Flush();
                Assert.True(grid.Offset.X > 0, "The wheel did not scroll the grid");
            }));
        }

        // Adds singers of the given types, one per entry, so the flyout has types to filter by.
        static void WithSingersOfTypes(IEnumerable<USingerType> types, Action<List<FakeSinger>> test) {
            var singers = types.Select((type, i) => new FakeSinger($"Fake Singer {type} {i}", type)).ToList();
            var manager = SingerManager.Inst;
            var oldGroups = types.Distinct().Select(type => {
                manager.SingerGroups.TryGetValue(type, out var group);
                return (type, group);
            }).ToList();
            try {
                singers.ForEach(singer => manager.Singers[singer.Id] = singer);
                foreach (var (type, group) in oldGroups) {
                    manager.SingerGroups[type] = (group ?? new List<USinger>())
                        .Concat(singers.Where(singer => singer.SingerType == type)).ToList();
                }
                test(singers);
            } finally {
                singers.ForEach(singer => manager.Singers.Remove(singer.Id));
                foreach (var (type, group) in oldGroups) {
                    if (group == null) {
                        manager.SingerGroups.Remove(type);
                    } else {
                        manager.SingerGroups[type] = group;
                    }
                }
            }
        }

        [Fact]
        public void SingerFlyoutSearches() {
            WithMainWindow(nameof(SingerFlyoutSearches), window => WithFakeSingers(11, new[] { 0, 1, 2 }, new[] { 5, 6, 7 }, singers => {
                singers[4].SearchTerms.Add("kasane teto");
                Click(window, FindButtonWithText(window, "welcome.new"));
                var header = window.GetVisualDescendants().OfType<TrackHeader>().First();
                Click(window, header.FindControl<Button>("SingerButton")!);

                var flyout = window.GetVisualDescendants().OfType<SingerFlyout>().SingleOrDefault();
                AssertHasSize(flyout);
                var viewModel = Assert.IsType<SingerFlyoutViewModel>(flyout.DataContext);
                var searchBox = flyout.FindControl<TextBox>("SearchBox");
                var grid = flyout.FindControl<ScrollViewer>("TileScroller");
                Assert.NotNull(searchBox);
                AssertHasSize(grid);
                // Favorites, recents, then the rest (with any real singers after the fake ones).
                Assert.Equal(new[] { 3, 6 }, viewModel.SectionStarts);
                // Typing searches right away.
                Assert.Same(searchBox, window.FocusManager?.GetFocusedElement());
                var gridSize = grid.Bounds.Size;

                window.KeyTextInput("fake singer 1");
                HeadlessUi.Flush();
                Assert.Equal(new[] { singers[10] }, viewModel.Tiles.Select(tile => tile.Singer));
                Assert.Empty(viewModel.SectionStarts);
                // Sections without matches get no divider.
                viewModel.SearchText = "FAKE SINGER 0";
                HeadlessUi.Flush();
                Assert.Equal(new[] { 0, 1, 2, 5, 6, 7, 3, 4, 8, 9 }.Select(i => singers[i]), viewModel.Tiles.Select(tile => tile.Singer));
                Assert.Equal(new[] { 3, 6 }, viewModel.SectionStarts);
                viewModel.SearchText = "fake singer 01";
                HeadlessUi.Flush();
                Assert.Equal(new[] { singers[1] }, viewModel.Tiles.Select(tile => tile.Singer));
                Assert.Empty(viewModel.SectionStarts);
                // The flyout keeps its size while searching.
                Assert.Equal(gridSize, grid.Bounds.Size);

                // Search terms from the voicebank config find the singer and show in its tip.
                viewModel.SearchText = "kasane";
                HeadlessUi.Flush();
                var tile = Assert.Single(viewModel.Tiles);
                Assert.Same(singers[4], tile.Singer);
                Assert.Contains("kasane teto", tile.ToolTipText);

                viewModel.SearchText = "no such singer";
                HeadlessUi.Flush();
                Assert.Empty(viewModel.Tiles);
                Assert.True(viewModel.NoMatch);

                // Escape clears the search before closing the flyout.
                window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                HeadlessUi.Flush();
                Assert.Equal(string.Empty, viewModel.SearchText);
                Assert.Equal(viewModel.GridTileCount, viewModel.Tiles.Count);
                Assert.True(flyout.IsEffectivelyVisible);
                AssertRendered(window);

                // Right-clicking a tile offers to open its location and edit its search terms,
                // and to remove it from recent singers only when it is one.
                List<object?> MenuHeaders(FakeSinger singer) {
                    var tileControl = flyout.GetVisualDescendants().OfType<Border>()
                        .First(b => b.Classes.Contains("singerTile") && (b.DataContext as SingerTileViewModel)?.Singer == singer);
                    var point = tileControl.TranslatePoint(new Point(10, 10), window)!.Value;
                    window.MouseDown(point, MouseButton.Right);
                    window.MouseUp(point, MouseButton.Right);
                    HeadlessUi.Flush();
                    var headers = window.GetVisualDescendants().OfType<MenuItem>().Select(item => item.Header).ToList();
                    window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                    HeadlessUi.Flush();
                    return headers;
                }
                var headers = MenuHeaders(singers[0]);
                Assert.Contains(window.FindResource("tracks.openlocation"), headers);
                Assert.Contains(window.FindResource("tracks.searchterms.edit"), headers);
                Assert.DoesNotContain(window.FindResource("tracks.removefromrecent"), headers);
                Assert.Contains(window.FindResource("tracks.removefromrecent"), MenuHeaders(singers[5]));
            }));
        }
    }
}
