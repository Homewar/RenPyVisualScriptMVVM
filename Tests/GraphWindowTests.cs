using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Themes.Fluent;
using RenPyVisualScriptMVVM.Modules.Editors.Services;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.ViewModels;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Views;
using Xunit;
using Splat;
using RenPyVisualScriptMVVM.Modules.Editors.Services.Interfaces;
using RenPyVisualScriptMVVM.Modules.Editors.Models;

[assembly: AvaloniaTestApplication(typeof(GraphSync.Tests.HeadlessGraphApp))]

namespace GraphSync.Tests;

public sealed class HeadlessGraphApp : Application
{
    public override void Initialize()
    {
        Locator.CurrentMutable.RegisterConstant<IEditorDialogService>(new GraphTestDialogs());
        var root = new Uri("avares://RenPyVisualScriptMVVM/");
        Resources.MergedDictionaries.Add(new Avalonia.Markup.Xaml.Styling.ResourceInclude(root)
        {
            Source = new Uri(root, "Styles/WorkbenchResources.axaml")
        });
        Styles.Add(new FluentTheme());
        Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(root)
        {
            Source = new Uri("avares://AvaloniaEdit/Themes/Fluent/AvaloniaEdit.xaml")
        });
        Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(root)
        {
            Source = new Uri(root, "Styles/WorkbenchControls.axaml")
        });
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<HeadlessGraphApp>().UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

internal sealed class GraphTestDialogs : IEditorDialogService
{
    public Task<bool> ShowConfirmDialogAsync(Window owner, string title, string message, string confirmText = "OK") => Task.FromResult(true);
    public Task ShowMessageAsync(Window owner, string title, string message) => throw new InvalidOperationException(message);
    public Task<string?> ShowTextInputDialogAsync(Window owner, string title, string label, string initialValue) => Task.FromResult<string?>(initialValue);
    public Task<CharacterCreationRequest?> ShowCreateCharacterDialogAsync(Window owner, IReadOnlyList<CharacterImageOption> imageItems) => throw new NotSupportedException();
    public Task<CharacterCreationRequest?> ShowEditCharacterDialogAsync(Window owner, IReadOnlyList<CharacterImageOption> imageItems, CharacterCreationRequest initialRequest) => throw new NotSupportedException();
}

public sealed class GraphWindowTests
{
    [AvaloniaFact]
    public void MarqueeSelectsMultipleCardsAndCameraBackRestoresTheViewport()
    {
        var canvas = new GraphCanvas() { Background = Brushes.Transparent };
        var first = new Node { Title = "start", X = 180, Y = 140 };
        var second = new Node { Title = "next", X = 460, Y = 215 };
        canvas.Nodes.AddRange([first, second]);
        var window = new Window { Content = canvas, Width = 900, Height = 520 };
        window.Show();
        try
        {
            canvas.ApplyViewport(0, 0, 1);
            window.CaptureRenderedFrame()?.Dispose();
            window.MouseDown(new Point(575, 285), MouseButton.Left, RawInputModifiers.Shift);
            window.MouseMove(new Point(55, 75), RawInputModifiers.Shift);
            window.MouseUp(new Point(55, 75), MouseButton.Left, RawInputModifiers.Shift);
            Assert.True(canvas.GroupSelectedNodes());
            var state = canvas.BuildViewState();
            var restored = new GraphCanvas();
            restored.LoadNotes(state.Notes);
            Assert.Equal(new[] { first.NodeId, second.NodeId }.Order(),
                Assert.Single(restored.Notes).Members.Order());
            Assert.True(canvas.OrganizeSelection(false));
            Assert.Equal(first.Y, second.Y);

            canvas.FocusWorldPoint(new Point(900, 600));
            Assert.True(canvas.CameraBack());
            Assert.Equal(0, canvas.BuildViewState().ViewportOffsetX);
            Assert.Equal(0, canvas.BuildViewState().ViewportOffsetY);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void WalkthroughFollowsTheChosenEdgeAndReturnsToThePreviousNode()
    {
        var view = new GraphEditorView();
        var canvas = view.FindControl<GraphCanvas>("GraphCanvas")!;
        var start = new Node { Title = "start", X = 200, Y = 140 };
        var first = new Node { Title = "first", X = 540, Y = 100 };
        var second = new Node { Title = "second", X = 540, Y = 280 };
        canvas.Nodes.AddRange([start, first, second]);
        canvas.Edges.AddRange([new Edge(start, first), new Edge(start, second)]);
        var window = new Window { Content = view, Width = 1250, Height = 750 };
        window.Show();
        try
        {
            canvas.SelectedNode = start;
            Click("OpenWalkButton");
            view.FindControl<ListBox>("WalkChoices")!.SelectedIndex = 1;
            Click("WalkNextButton");
            Assert.Same(second, canvas.SelectedNode);
            view.FindControl<TextBox>("WalkScenarioName")!.Text = "Second branch";
            Click("WalkSaveButton");
            Assert.Equal(second.NodeId, Assert.Single(Assert.Single(canvas.BuildViewState().WalkScenarios).Steps).Target.NodeId);

            Click("WalkBackButton");
            Assert.Same(start, canvas.SelectedNode);
            Click("WalkReplayButton");
            Assert.Same(second, canvas.SelectedNode);

            Click("WalkBackButton");
            canvas.Edges.RemoveAt(1);
            Click("WalkReplayButton");
            Assert.Same(start, canvas.SelectedNode);
            Assert.NotEmpty(view.FindControl<TextBlock>("WalkScenarioMessage")!.Text!);
        }
        finally { window.Close(); }

        void Click(string name) =>
            view.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    [AvaloniaFact]
    public void NoteEditorKeepsReadableTextAndFocusDuringRedraw()
    {
        var view = new GraphEditorView();
        var window = new Window { Content = view, Width = 1000, Height = 530 };
        window.Show();
        try
        {
            var canvas = view.FindControl<GraphCanvas>("GraphCanvas")!;
            var center = canvas.WorldViewport.Center;
            canvas.Notes.Add(new GraphNote { X = center.X - 275, Y = center.Y, Color = "#BCE4AF",
                Text = "Проверить переход к следующей главе." });
            canvas.CreateDraftNote();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var editor = Assert.Single(canvas.Children.OfType<TextBox>());
            Assert.True(editor.IsFocused);
            window.KeyTextInput("Здесь герой выбирает маршрут.");
            canvas.RebuildChildren();
            Assert.True(editor.IsFocused);
            window.KeyTextInput(" Два варианта.");
            Assert.Equal("Здесь герой выбирает маршрут. Два варианта.", editor.Text);
            Assert.NotEqual(((ISolidColorBrush)editor.Background!).Color, ((ISolidColorBrush)editor.Foreground!).Color);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame();
            if (Environment.GetEnvironmentVariable("GRAPH_NOTE_PREVIEW") is { } path)
                frame!.Save(path);
            canvas.Focus();
            Assert.Equal(editor.Text, canvas.Notes.Last().Text);
            Assert.Empty(canvas.Children.OfType<TextBox>());
            canvas.ApplyViewport(0, 0, .35);
            canvas.CreateDraftNote();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            editor = Assert.Single(canvas.Children.OfType<TextBox>());
            Assert.True(editor.FontSize >= 13);
            var longText = string.Join(" ", Enumerable.Repeat("Продолжение главы.", 40));
            window.KeyTextInput(longText);
            canvas.Focus();
            Assert.Equal(longText, canvas.Notes.Last().Text);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void CanvasControlsStayAccessibleWhenSidebarsAreCollapsed()
    {
        var view = new GraphEditorView();
        var window = new Window { Content = view, Width = 1250, Height = 700 };
        window.Show();
        try
        {
            var canvas = view.FindControl<GraphCanvas>("GraphCanvas")!;
            var originalWidth = canvas.Bounds.Width;
            foreach (var (tabName, panelName) in new[] { ("RoutesTab", "RoutesPanel"), ("DetailsTab", "DetailsPanel") })
            {
                var tab = view.FindControl<Button>(tabName)!;
                var panel = view.FindControl<Border>(panelName)!;
                Assert.False(panel.IsVisible);
                Click(tab);
                Assert.True(panel.IsVisible);
                Assert.True(canvas.Bounds.Width < originalWidth);
                Click(tab);
                Assert.False(panel.IsVisible);
                Assert.Equal(originalWidth, canvas.Bounds.Width);
            }
            var options = view.FindControl<Button>("ViewOptionsButton")!;
            Assert.False(options.Flyout!.IsOpen);
            Click(options);
            Assert.True(options.Flyout.IsOpen);
            Assert.True(view.FindControl<Button>("FileLayoutButton")!.IsEffectivelyVisible);
        }
        finally { window.Close(); }

        void Click(Button button)
        {
            window.CaptureRenderedFrame()?.Dispose();
            var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            window.CaptureRenderedFrame()?.Dispose();
        }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void DroppingCardInAnotherFileChangesItsAssignment(bool flow)
    {
        var canvas = new GraphCanvas { StoryFlowLayout = flow };
        var first = new GraphFileRegion { Path = "game/a.rpy" };
        var second = new GraphFileRegion { Path = "game/b.rpy", X = 420 };
        canvas.Regions.AddRange([first, second]);
        var node = new Node { Title = "chapter", X = 150, Y = 110, TargetDocumentId = first.DocumentId };
        canvas.Nodes.AddRange([node, new Node { Title = "ending", X = 580, Y = 110, TargetDocumentId = second.DocumentId }]);
        var window = new Window { Content = canvas, Width = 800, Height = 400 };
        window.Show();
        try
        {
            canvas.ApplyViewport(0, 0, 1);
            window.CaptureRenderedFrame()?.Dispose();
            var originalFrame = new Rect(second.X, second.Y, second.Width, second.Height);
            var drop = new Point(740, 48);
            window.MouseDown(node.Position, MouseButton.Left);
            window.MouseMove(drop);
            window.MouseUp(drop, MouseButton.Left);
            Assert.Equal(second.DocumentId, node.TargetDocumentId);
            Assert.DoesNotContain(canvas.Nodes, other => other != node && node.Bounds.Intersects(other.Bounds));
            var expanded = new Rect(second.X, second.Y, second.Width, second.Height);
            Assert.True(expanded.Width > originalFrame.Width);
            Assert.True(expanded.Contains(new Rect(node.LeftPoint.X, node.UpPoint.Y, node.Size.Width, node.Size.Height)));
            Assert.True(canvas.UndoRegionEdit(false));
            Assert.Equal(first.DocumentId, node.TargetDocumentId);
            Assert.Equal(originalFrame, new Rect(second.X, second.Y, second.Width, second.Height));
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void CardCanBeDraggedAndRenamedWithTheKeyboard(bool storyLayout)
    {
        var canvas = new GraphCanvas { StoryFlowLayout = storyLayout };
        var region = new GraphFileRegion { Path = "game/story.rpy", Width = 750, Height = 500 };
        var node = new Node { Title = "chapter", X = 230, Y = 200, TargetDocumentId = region.DocumentId };
        canvas.Regions.Add(region);
        canvas.Nodes.Add(node);
        var window = new Window { Content = canvas, Width = 800, Height = 550 };
        window.Show();
        try
        {
            canvas.ApplyViewport(0, 0, 1);
            window.CaptureRenderedFrame()?.Dispose();
            var original = node.Position;
            var header = new Point(node.X, node.UpPoint.Y + 12);
            var delta = new Vector(65, 40);
            window.MouseDown(header, MouseButton.Left);
            window.MouseMove(header + delta);
            window.MouseUp(header + delta, MouseButton.Left);
            Assert.Equal(original + delta, node.Position);
            Assert.Equal(region.DocumentId, node.TargetDocumentId);
            Assert.Same(node, canvas.SelectedNode);
            window.KeyPressQwerty(PhysicalKey.F2, RawInputModifiers.None);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var name = Assert.Single(canvas.Children.OfType<TextBox>());
            Assert.True(name.IsFocused);
            window.KeyTextInput("chapter_two");
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.Equal("chapter_two", node.Title);
            Assert.True(canvas.UndoRegionEdit(false));
            Assert.Equal("chapter", node.Title);
            Assert.True(canvas.UndoRegionEdit(false));
            Assert.Equal(original, node.Position);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void AutoLayoutOrdersBranchesAndFilesAndCanRestoreTheManualPositions()
    {
        var root = Directory.CreateTempSubdirectory("renpy-layout-test-").FullName;
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        File.WriteAllText(Path.Combine(game, "story.rpy"), """
            label start:
                menu choose:
                    "Left":
                        jump path_a
                    "Right":
                        jump path_b

            label path_a:
                jump merge

            label path_b:
                jump merge

            label merge:
                if loop:
                    jump start
                jump ending

            label credits:
                return
            """);
        File.WriteAllText(Path.Combine(game, "ending.rpy"), "label ending:\n    jump credits\n");

        try
        {
            var vm = new GraphEditorWindowViewModel();
            vm.LoadSnapshot(new RenPyStructureReader().Read(root), "Branches", root);
            var window = new GraphEditorWindow { DataContext = vm, Width = 1450, Height = 800 };
            window.Show();
            try
            {
                var view = window.FindControl<GraphEditorView>("GraphEditorHost")!;
                var canvas = view.FindControl<GraphCanvas>("GraphCanvas")!;
                var start = canvas.Nodes.Single(node => node.Title == "start");
                var a = canvas.Nodes.Single(node => node.Title == "path_a");
                var b = canvas.Nodes.Single(node => node.Title == "path_b");
                var merge = canvas.Nodes.Single(node => node.Title == "merge");
                var ending = canvas.Nodes.Single(node => node.Title == "ending");
                var menu = Assert.Single(canvas.Nodes, node => node.IsMenuConnector);
                Assert.True(start.X < menu.X && menu.X < a.X && a.X < merge.X && merge.X < ending.X);
                Assert.Equal(a.X, b.X);
                Assert.True(Math.Abs(a.Y - b.Y) > a.Size.Height);
                Assert.All(canvas.Nodes.Skip(1), node =>
                    Assert.DoesNotContain(canvas.Nodes.Where(other => other != node), other => Bounds(node).Intersects(Bounds(other))));
                var story = Assert.Single(canvas.Regions, region => region.SectionId == a.AssignedSection);
                var lastFile = Assert.Single(canvas.Regions, region => region.SectionId == ending.AssignedSection);
                Assert.True(canvas.ShowAllConnections);
                Assert.Equal(start.Y, a.Y);
                Assert.Equal(a.Y, merge.Y);
                Assert.Equal(merge.Y, ending.Y);
                var credits = canvas.Nodes.Single(node => node.Title == "credits");
                canvas.ApplyViewport(0, 0, 1);
                canvas.FocusWorldPoint(ending.Position);
                Assert.Contains(canvas.Children.OfType<TextBlock>(), text => text.Text?.StartsWith("ending.rpy") == true);
                Assert.Contains(canvas.Children.OfType<TextBlock>(), text => text.Text?.StartsWith("story.rpy") == true);
                Assert.True(credits.X > ending.X);
                Assert.Equal(ending.Y, credits.Y);
                Assert.Equal(story.DocumentId, a.TargetDocumentId);
                Assert.Equal(lastFile.DocumentId, ending.TargetDocumentId);
                Assert.Contains(canvas.Edges, edge => edge.Start == merge && edge.End == start);

                var layout = a.Position;
                a.X -= 275;
                a.Y += 92;
                var manual = a.Position;
                var edges = canvas.Edges.ToArray();
                view.FindControl<Button>("AutoLayoutButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(layout, a.Position);
                Assert.Equal(edges, canvas.Edges);
                Assert.True(canvas.UndoRegionEdit(redo: false));
                Assert.Equal(manual, a.Position);
                Assert.True(canvas.UndoRegionEdit(redo: true));
                Assert.Equal(layout, a.Position);
            }
            finally { window.Close(); }

            var reopened = new GraphEditorWindow { DataContext = vm };
            reopened.Show();
            try
            {
                var view = reopened.FindControl<GraphEditorView>("GraphEditorHost")!;
                var canvas = view.FindControl<GraphCanvas>("GraphCanvas")!;
                var menu = Assert.Single(canvas.Nodes, node => node.IsMenuConnector);
                var start = Assert.Single(canvas.Nodes, node => node.Title == "start");
                var a = Assert.Single(canvas.Nodes, node => node.Title == "path_a");
                Assert.InRange(menu.X, start.X + 1, a.X - 1);
            }
            finally { reopened.Close(); }
        }
        finally { Directory.Delete(root, recursive: true); }

        static Rect Bounds(Node node) => new(node.LeftPoint.X, node.UpPoint.Y, node.Size.Width, node.Size.Height);
    }

    [AvaloniaFact]
    public void EdgesAvoidCardsAndKeepParallelAndReverseConnectionsDistinct()
    {
        var canvas = new GraphCanvas();
        var start = new Node { Title = "start", X = 180, Y = 220 };
        var blocker = new Node { Title = "blocker", X = 470, Y = 220 };
        var end = new Node { Title = "end", X = 800, Y = 220 };
        canvas.Nodes.AddRange([start, blocker, end]);
        var first = new Edge(start, end);
        var second = new Edge(start, end);
        var back = new Edge(end, start);
        canvas.Edges.AddRange([first, second, back]);

        var window = new Window { Width = 1000, Height = 640, Content = canvas };
        window.Show();
        try
        {
            canvas.ApplyViewport(0, 0, 1);
            var paths = canvas.Children.OfType<Avalonia.Controls.Shapes.Path>()
                .Where(path => !path.IsHitTestVisible && path.DataContext is Edge)
                .ToDictionary(path => (Edge)path.DataContext!);
            Assert.Equal(3, paths.Count);
            var ports = canvas.Children.OfType<Avalonia.Controls.Shapes.Ellipse>().Where(dot => dot.DataContext is Edge).ToArray();
            Assert.Equal(6, ports.Length);
            var centers = ports.Select(dot => new Point(Canvas.GetLeft(dot) + dot.Width / 2, Canvas.GetTop(dot) + dot.Height / 2)).ToArray();
            Assert.Equal(6, centers.Distinct().Count());
            foreach (var arrow in canvas.Children.OfType<Avalonia.Controls.Shapes.Polyline>().Where(line => line.DataContext is Edge))
                Assert.All(centers, center => Assert.True(((Vector)(arrow.Points[0] - center)).Length > 3.5));
            Assert.NotEqual(paths[first].Data!.Bounds, paths[second].Data!.Bounds);
            Assert.NotEqual(paths[first].Data!.Bounds, paths[back].Data!.Bounds);
            var pen = new Pen(Brushes.Black, 6);
            foreach (var path in paths.Values)
                for (var y = -39; y <= 39; y += 6)
                    for (var x = -91; x <= 91; x += 10)
                        Assert.False(path.Data!.StrokeContains(pen, new Point(blocker.X + x, blocker.Y + y)));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void CompactViewDrawsTheLocalChainAndNavigatesCrossFileLinksFromBadges()
    {
        var canvas = new GraphCanvas { ShowAllConnections = false };
        var story = Guid.NewGuid();
        var chapter = Guid.NewGuid();
        var start = new Node { Title = "start", X = 180, Y = 160, TargetDocumentId = story };
        var next = new Node { Title = "next", X = 180, Y = 320, TargetDocumentId = story };
        var end = new Node { Title = "ending", X = 760, Y = 320, TargetDocumentId = chapter };
        var local = new Edge(start, next);
        var crossFile = new Edge(next, end);
        var back = new Edge(end, start);
        canvas.Nodes.AddRange([start, next, end]);
        canvas.Edges.AddRange([local, crossFile, back]);

        var window = new Window { Width = 1000, Height = 650, Content = canvas };
        window.Show();
        try
        {
            canvas.ApplyViewport(0, 0, 1);
            Assert.Equal(local, Assert.Single(DrawnEdges()));
            var outgoing = Assert.Single(canvas.Children.OfType<Button>(), button =>
                button.DataContext == next && button.Classes.Contains("graphConnectionBadge"));
            window.CaptureRenderedFrame()?.Dispose();
            var click = outgoing.TranslatePoint(new Point(outgoing.Bounds.Width / 2, outgoing.Bounds.Height / 2), window)!.Value;
            window.MouseDown(click, MouseButton.Left);
            window.MouseUp(click, MouseButton.Left);
            var flyout = Assert.IsType<MenuFlyout>(outgoing.Flyout);
            Assert.True(flyout.IsOpen);
            var item = Assert.Single(flyout.Items.OfType<MenuItem>());
            Assert.Equal("ending", item.Header);
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Same(end, canvas.SelectedNode);

            canvas.SelectedEdge = crossFile;
            canvas.ApplyViewport(0, 0, 1);
            Assert.Equal(2, DrawnEdges().Count());
            Assert.Contains(crossFile, DrawnEdges());

            canvas.SelectedEdge = null;
            canvas.ShowAllConnections = true;
            canvas.RebuildChildren();
            Assert.Equal(3, DrawnEdges().Count());
            Assert.DoesNotContain(canvas.Children.OfType<Button>(), button => button.Classes.Contains("graphConnectionBadge"));
            Assert.Equal(3, canvas.Edges.Count);
        }
        finally { window.Close(); }

        IEnumerable<Edge> DrawnEdges() => canvas.Children.OfType<Avalonia.Controls.Shapes.Path>()
            .Where(path => !path.IsHitTestVisible).Select(path => path.DataContext).OfType<Edge>();
    }

    [AvaloniaFact]
    public void TechnicalFilesAndLabelsAreHiddenInTheStoryViewAndCanBeRevealed()
    {
        var root = Directory.CreateTempSubdirectory("renpy-technical-graph-").FullName;
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        var helperPath = Path.Combine(game, "helper.rpy");
        const string helperContents = "label before_load:\n    return\n";
        File.WriteAllText(helperPath, helperContents);
        File.WriteAllText(Path.Combine(game, "utility.rpy"), "define numbers = [1, 2, 3]\n");
        File.WriteAllText(Path.Combine(game, "script.rpy"), "label start:\n    return\n\nlabel test_scene:\n    return\n");

        try
        {
            var vm = new GraphEditorWindowViewModel();
            vm.LoadSnapshot(new RenPyStructureReader().Read(root), "Filters", root);
            var window = new GraphEditorWindow { DataContext = vm, Width = 1480, Height = 800 };
            window.Show();
            try
            {
                var view = window.FindControl<GraphEditorView>("GraphEditorHost")!;
                var canvas = view.FindControl<GraphCanvas>("GraphCanvas")!;
                var technical = view.FindControl<Avalonia.Controls.Primitives.ToggleButton>("TechnicalItemsToggle")!;
                var callback = Assert.Single(canvas.Nodes, node => node.Title == "before_load");
                var start = Assert.Single(canvas.Nodes, node => node.Title == "start");
                var test = Assert.Single(canvas.Nodes, node => node.Title == "test_scene");
                var utility = Assert.Single(canvas.Regions, region => region.Path.EndsWith("utility.rpy", StringComparison.Ordinal));
                utility.X = 60;
                utility.Y = 60;
                canvas.ApplyViewport(0, 0, 1);
                Assert.True(canvas.IsStoryNodeShown(start));
                Assert.False(canvas.IsStoryNodeShown(callback));
                Assert.DoesNotContain(canvas.Children.OfType<TextBlock>(), text => text.Text?.StartsWith("utility.rpy") == true);

                technical.IsChecked = true;
                Assert.True(canvas.IsStoryNodeShown(callback));
                Assert.Contains(canvas.Children.OfType<TextBlock>(), text => text.Text?.StartsWith("utility.rpy") == true);
                canvas.BeginRegionEdit();
                test.HiddenFromStoryGraph = true;
                technical.IsChecked = false;
                Assert.False(canvas.IsStoryNodeShown(test));
                Assert.True(canvas.UndoRegionEdit(redo: false));
                Assert.True(canvas.IsStoryNodeShown(test));
                Assert.True(canvas.UndoRegionEdit(redo: true));
                Assert.False(canvas.IsStoryNodeShown(test));
                Assert.Empty(canvas.DeletedScriptNodes);
                Assert.Equal(helperContents, File.ReadAllText(helperPath));
            }
            finally { window.Close(); }

            var reopened = new GraphEditorWindow { DataContext = vm };
            reopened.Show();
            try
            {
                var canvas = reopened.FindControl<GraphEditorView>("GraphEditorHost")!.FindControl<GraphCanvas>("GraphCanvas")!;
                Assert.False(canvas.IsStoryNodeShown(Assert.Single(canvas.Nodes, node => node.Title == "test_scene")));
            }
            finally { reopened.Close(); }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [AvaloniaFact]
    public void WindowLaysOutNestedAndEmptyFilesAndMovesRegionWithItsNodes()
    {
        var root = Path.Combine(Path.GetTempPath(), "renpy-graph-tests", Guid.NewGuid().ToString("N"));
        foreach (var name in new[] { "a", "b", "c" })
        {
            var directory = Path.Combine(root, "game", name);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "scene.rpy"), name == "c" ? "" : $"label scene_{name}:\n    return\n");
        }
        try
        {
            var vm = new GraphEditorWindowViewModel();
            vm.LoadSnapshot(new RenPyStructureReader().Read(root), "Graph test", root);
            var window = new GraphEditorWindow { DataContext = vm, Width = 1250, Height = 750 };
            window.Show();
            try
            {
                var canvas = Assert.IsType<GraphCanvas>(window.FindControl<GraphEditorView>("GraphEditorHost")!.FindControl<GraphCanvas>("GraphCanvas"));
                window.FindControl<GraphEditorView>("GraphEditorHost")!.FindControl<Button>("FileLayoutButton")!
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var region = Assert.Single(canvas.Regions, item => item.Path == "game/a/scene.rpy");
                var node = Assert.Single(canvas.Nodes, item => item.Title == "scene_a");
                Assert.Equal(3, canvas.Regions.Count);
                Assert.Equal(region.DocumentId, node.TargetDocumentId);
                Assert.DoesNotContain(canvas.Nodes, item => item.TargetDocumentId ==
                    Assert.Single(canvas.Regions, candidate => candidate.Path == "game/c/scene.rpy").DocumentId);

                canvas.ApplyViewport(0, 0, 1);
                var header = canvas.TranslatePoint(new Point(region.X + 30, region.Y + 12), window)!.Value;
                var x = node.X;
                window.MouseDown(header, MouseButton.Left);
                window.MouseMove(header + new Vector(20, 30));
                window.MouseUp(header + new Vector(20, 30), MouseButton.Left);
                Assert.Equal(x + 20, node.X);
                Assert.Equal(region.DocumentId, node.TargetDocumentId);
                Assert.True(canvas.UndoRegionEdit(redo: false));
                Assert.Equal(x, node.X);

                var width = region.Width;
                var height = region.Height;
                var corner = canvas.TranslatePoint(new Point(region.X + width - 6, region.Y + height - 6), window)!.Value;
                window.MouseMove(corner);
                Assert.Equal(StandardCursorType.BottomRightCorner.ToString(), canvas.Cursor?.ToString());
                window.MouseDown(corner, MouseButton.Left);
                window.MouseMove(corner + new Vector(35, 30));
                window.MouseUp(corner + new Vector(35, 30), MouseButton.Left);
                Assert.Equal(width + 35, region.Width);
                Assert.Equal(height + 30, region.Height);
                Assert.Equal(x, node.X);
                window.MouseMove(header);
                Assert.NotEqual(StandardCursorType.BottomRightCorner.ToString(), canvas.Cursor?.ToString());
                canvas.SetCenteredZoom(1.5);
                Assert.Equal(1.5, canvas.ViewportZoom);
                canvas.FitNodes();
                Assert.InRange(canvas.ViewportZoom, 0.25, 1);
                Assert.Equal(x, node.X);
            }
            finally
            {
                window.Close();
            }

            var metadata = Path.Combine(root, ".projectSettings", "graph-view-state.json");
            Assert.True(File.Exists(metadata));
            Assert.DoesNotContain(root.Replace("\\", "\\\\"), File.ReadAllText(metadata));
            Assert.Equal("label scene_a:\n    return\n", File.ReadAllText(Path.Combine(root, "game", "a", "scene.rpy")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task FileWatcherRefreshesCleanGraphAndKeepsMissingNodeUntilWindowCloses()
    {
        var root = Path.Combine(Path.GetTempPath(), "renpy-graph-tests", Guid.NewGuid().ToString("N"));
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        var original = Path.Combine(game, "first.rpy");
        var renamed = Path.Combine(game, "renamed.rpy");
        File.WriteAllText(original, "label start:\n    return\n");
        try
        {
            var vm = new GraphEditorWindowViewModel();
            vm.LoadSnapshot(new RenPyStructureReader().Read(root), "Watcher test", root);
            var window = new GraphEditorWindow { DataContext = vm };
            window.Show();
            try
            {
                var canvas = Assert.IsType<GraphCanvas>(window.FindControl<GraphEditorView>("GraphEditorHost")!.FindControl<GraphCanvas>("GraphCanvas"));
                var documentId = Assert.Single(canvas.Regions).DocumentId;
                var nodeId = Assert.Single(canvas.Nodes).NodeId;
                File.Move(original, renamed);
                await WaitUntil(() => canvas.Regions.Any(region => region.Path == "game/renamed.rpy"));
                Assert.Equal(documentId, Assert.Single(canvas.Regions).DocumentId);
                Assert.Equal(nodeId, Assert.Single(canvas.Nodes).NodeId);

                File.Delete(renamed);
                await WaitUntil(() => canvas.Regions.Any(region => region.Missing));
                Assert.Equal(nodeId, Assert.Single(canvas.Nodes).NodeId);
                Assert.False(File.Exists(renamed));

                File.WriteAllText(Path.Combine(game, "empty.rpy"), "");
                await WaitUntil(() => canvas.Regions.Count == 2);
            }
            finally
            {
                window.Close();
            }
            Assert.Null(vm.CloseRequested);
            Assert.Null(vm.HasPendingGraphChanges);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public void LegacyGraphMetadataMigratesAndReopensFromBackupAfterCorruption()
    {
        var root = Path.Combine(Path.GetTempPath(), "renpy-graph-tests", Guid.NewGuid().ToString("N"));
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        var settings = Directory.CreateDirectory(Path.Combine(root, ".projectSettings")).FullName;
        var metadata = Path.Combine(settings, "graph-view-state.json");
        File.WriteAllText(Path.Combine(game, "test.rpy"), "label start:\n    return\n");
        File.WriteAllText(metadata, """
            {"Routes":[{"Name":"original","NodeTitles":["start"]}],
             "NodePositions":[{"NodeTitle":"start","X":25,"Y":50,"LabelStatus":"Готов"}],
             "Notes":[{"X":5,"Y":10,"Width":200,"Height":70,"Text":"keep"}],
             "HasViewport":true,"ViewportScale":1}
            """);
        try
        {
            Guid nodeId = Guid.Empty;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (attempt == 2)
                    File.WriteAllText(metadata, "{invalid json");
                var vm = new GraphEditorWindowViewModel();
                vm.LoadSnapshot(new RenPyStructureReader().Read(root), "Migration test", root);
                var window = new GraphEditorWindow { DataContext = vm };
                window.Show();
                try
                {
                    var canvas = Assert.IsType<GraphCanvas>(window.FindControl<GraphEditorView>("GraphEditorHost")!.FindControl<GraphCanvas>("GraphCanvas"));
                    var node = Assert.Single(canvas.Nodes);
                    Assert.Equal("Готов", node.LabelStatus);
                    Assert.Equal("original", Assert.Single(canvas.Routes).Name);
                    Assert.Equal("keep", Assert.Single(canvas.Notes).Text);
                    if (attempt == 0)
                        nodeId = node.NodeId;
                    else
                        Assert.Equal(nodeId, node.NodeId);
                }
                finally
                {
                    window.Close();
                }
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public void FileIsolationIncludesConnectorsAndRestoresCrossFileLinks()
    {
        var canvas = new GraphCanvas();
        var first = new Node { Title = "start", TargetDocumentId = Guid.NewGuid() };
        var second = new Node { Title = "ending", TargetDocumentId = Guid.NewGuid() };
        var choice = new Node { Title = "menu", IsMenuConnector = true };
        canvas.Nodes.AddRange([first, second, choice]);
        canvas.Edges.AddRange([new Edge(first, choice), new Edge(choice, second)]);
        canvas.SelectedNode = second;

        canvas.IsolateDocument(first.TargetDocumentId);
        Assert.True(canvas.IsStoryNodeShown(first));
        Assert.True(canvas.IsStoryNodeShown(choice));
        Assert.False(canvas.IsStoryNodeShown(second));
        Assert.Null(canvas.SelectedNode);
        Assert.Equal(1, canvas.VisibleLinkCount);

        canvas.IsolateDocument(null);
        Assert.True(canvas.IsStoryNodeShown(second));
        Assert.Equal(2, canvas.VisibleLinkCount);
    }

    [AvaloniaFact]
    public void PartialLayoutKeepsLockedNodeAndUndoRestoresMovedNodes()
    {
        var canvas = new GraphCanvas();
        var document = Guid.NewGuid();
        var pinned = new Node { Title = "start", TargetDocumentId = document, X = 600, Y = 200 };
        var moved = new Node { Title = "ending", TargetDocumentId = document, X = 640, Y = 200 };
        canvas.Nodes.AddRange([pinned, moved]);
        canvas.Edges.Add(new Edge(pinned, moved));
        canvas.SelectedNode = pinned;
        Assert.True(canvas.SetSelectionPositionLocked(true));
        var originalPosition = moved.Position;

        Assert.True(canvas.ArrangeSubset(byFile: true));
        Assert.Equal(new Point(600, 200), pinned.Position);
        Assert.NotEqual(originalPosition, moved.Position);
        Assert.True(canvas.BuildViewState().NodePositions.Single(item => item.NodeId == pinned.NodeId).IsPositionLocked);

        Assert.True(canvas.UndoRegionEdit(redo: false));
        Assert.Equal(originalPosition, moved.Position);
        Assert.True(pinned.IsPositionLocked);
        Assert.True(canvas.UndoRegionEdit(redo: false));
        Assert.False(pinned.IsPositionLocked);
    }

    [AvaloniaFact]
    public void CameraBookmarksPreserveTheWorldPositionAtOverviewZoom()
    {
        var canvas = new GraphCanvas();
        canvas.ApplyViewport(-320, 90, 0.1);
        var bookmark = canvas.CaptureBookmark("Overview");
        canvas.Bookmarks.Add(bookmark);
        canvas.ApplyViewport(15, 25, 1);

        canvas.FocusBookmark(bookmark);
        Assert.Equal(-320, canvas.BuildViewState().ViewportOffsetX, 6);
        Assert.Equal(90, canvas.BuildViewState().ViewportOffsetY, 6);
        Assert.Equal(0.1, canvas.ViewportZoom, 6);
        Assert.Same(bookmark, Assert.Single(canvas.BuildViewState().Bookmarks));
        Assert.True(canvas.CameraBack());
        Assert.Equal(1, canvas.ViewportZoom);
    }

    [AvaloniaFact]
    public async Task ExternalRenamePreservesScenePositionAndSelection()
    {
        var root = Directory.CreateTempSubdirectory("renpy-identity-test-").FullName;
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        var path = Path.Combine(game, "scene.rpy");
        await File.WriteAllTextAsync(path, "label scene:\n    \"An unmistakable scene.\"\n    return\n");
        var vm = new GraphEditorWindowViewModel { AutoLayoutNewGraphs = false };
        vm.LoadSnapshot(new RenPyStructureReader().Read(root), projectPath: root);
        var view = new GraphEditorView { DataContext = vm };
        var canvas = view.FindControl<GraphCanvas>("GraphCanvas")!;
        var window = new Window { Content = view, Width = 900, Height = 520 };
        window.Show();
        try
        {
            var original = Assert.Single(canvas.Nodes);
            canvas.SelectedNode = original;
            Assert.True(canvas.SetSelectionPositionLocked(true));
            canvas.Focus();
            window.KeyPressQwerty(PhysicalKey.S, RawInputModifiers.Control);
            Assert.False(canvas.HasDraftUndo, $"После сохранения: {view.FindControl<TextBlock>("StatsTextBlock")!.Text}; focus={canvas.IsFocused}");
            await File.WriteAllTextAsync(path, "label renamed:\n    \"An unmistakable scene.\"\n    return\n");
            await vm.RefreshSnapshotFromProjectAsync();

            await WaitUntil(() => canvas.Nodes.Any(node => node.Title == "renamed"));
            var renamed = Assert.Single(canvas.Nodes);
            Assert.Equal("renamed", renamed.Title);
            Assert.Equal(original.NodeId, renamed.NodeId);
            Assert.Equal(original.Position, renamed.Position);
            Assert.True(renamed.IsPositionLocked);
            Assert.Same(renamed, canvas.SelectedNode);
        }
        finally
        {
            window.Close();
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task GraphMapsDistinguishVariableAccessFromDialogueAndComments()
    {
        var root = Directory.CreateTempSubdirectory("renpy-graph-maps-").FullName;
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        File.WriteAllText(Path.Combine(game, "script.rpy"), """
            default points = 0

            label start:
                $ points += 1
                if points >= 1:
                    jump ending
                return

            label ending:
                "points"
                # $ points = 99
                return
            """);
        var vm = new GraphEditorWindowViewModel { AutoLayoutNewGraphs = false };
        vm.LoadSnapshot(new RenPyStructureReader().Read(root), projectPath: root);
        var view = new GraphEditorView { DataContext = vm };
        var window = new Window { Content = view, Width = 900, Height = 520 };
        window.Show();
        try
        {
            view.FindControl<Button>("GraphSearchButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var mode = view.FindControl<ComboBox>("GraphSearchMode")!;
            mode.SelectedIndex = 3;
            var results = view.FindControl<ListBox>("GraphSearchResults")!;
            var usage = Assert.Single(results.Items);
            Assert.Contains("start", usage!.ToString());
            Assert.Contains("чтение 2, запись 1", usage.ToString());

            mode.SelectedIndex = 4;
            Assert.Equal(2, results.Items.Count);
            view.FindControl<TextBox>("GraphSearchText")!.Text = "ending";
            await WaitUntil(() => results.Items.Count == 1);
            Assert.Contains("ending", Assert.Single(results.Items)!.ToString());
        }
        finally
        {
            window.Close();
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task ClipboardCreatesUniqueSceneCopiesAndUndoRemovesOnlyTheLastCopy()
    {
        var root = Directory.CreateTempSubdirectory("renpy-graph-clipboard-").FullName;
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        File.WriteAllText(Path.Combine(game, "script.rpy"), "label start:\n    \"Opening.\"\n    return\n");
        var vm = new GraphEditorWindowViewModel { AutoLayoutNewGraphs = false };
        vm.LoadSnapshot(new RenPyStructureReader().Read(root), projectPath: root);
        var view = new GraphEditorView { DataContext = vm };
        var window = new Window { Content = view, Width = 900, Height = 520 };
        window.Show();
        try
        {
            var canvas = view.FindControl<GraphCanvas>("GraphCanvas")!;
            var original = Assert.Single(canvas.Nodes);
            canvas.SelectedNode = original;
            canvas.FocusWorldPoint(original.Position);
            var pointer = canvas.TranslatePoint(new Point(canvas.Bounds.Width / 2, canvas.Bounds.Height / 2), window)!.Value;
            window.MouseMove(pointer);
            canvas.Focus();
            window.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.Control);
            Assert.Contains("Скопировано", view.FindControl<TextBlock>("StatsTextBlock")!.Text);
            window.KeyPressQwerty(PhysicalKey.V, RawInputModifiers.Control);
            await WaitUntil(() => canvas.Nodes.Count == 2);
            window.KeyPressQwerty(PhysicalKey.V, RawInputModifiers.Control);
            await WaitUntil(() => canvas.Nodes.Count == 3);
            Assert.Equal(new[] { "start", "start_copy", "start_copy2" }, canvas.Nodes.Select(node => node.Title));
            Assert.Equal(original.BodyLines, canvas.SelectedNode!.BodyLines);

            canvas.Focus();
            window.KeyPressQwerty(PhysicalKey.Z, RawInputModifiers.Control);
            await WaitUntil(() => canvas.Nodes.Count == 2);
            Assert.Equal(new[] { "start", "start_copy" }, canvas.Nodes.Select(node => node.Title));
            Assert.Equal(original.NodeId, canvas.Nodes[0].NodeId);
        }
        finally
        {
            window.Close();
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public void NamedMenuKeepsDistinctChoicesWithTheSameDestination()
    {
        var root = Directory.CreateTempSubdirectory("renpy-graph-menu-").FullName;
        try
        {
            var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
            File.WriteAllText(Path.Combine(game, "script.rpy"), """
                label start:
                    menu departure:
                        "Leave now":
                            jump ending
                        "Leave later":
                            jump ending

                label ending:
                    return
                """);
            var vm = new GraphEditorWindowViewModel();
            vm.LoadSnapshot(new RenPyStructureReader().Read(root), projectPath: root);

            var (nodes, edges) = vm.BuildGraph();
            var menu = Assert.Single(nodes, node => node.IsMenuConnector);
            var alternatives = edges.Where(edge => edge.Start == menu).ToArray();
            Assert.Equal(new[] { "Leave now", "Leave later" }, alternatives.Select(edge => edge.SourceLink?.Description));
            Assert.All(alternatives, edge => Assert.Equal("ending", edge.End.Title));
            Assert.Equal(2, alternatives.Select(edge => edge.SourceLink?.Line).Distinct().Count());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public void WalkChecksBranchesAndRestoresVariablesWhenSteppingBack()
    {
        var root = Directory.CreateTempSubdirectory("renpy-walk-state-").FullName;
        try
        {
            var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
            File.WriteAllText(Path.Combine(game, "script.rpy"), """
                default points = 0

                label start:
                    $ points += 1
                    if points >= 2:
                        call unlocked
                        return
                    else:
                        jump locked

                label unlocked:
                    return

                label locked:
                    return
                """);
            var snapshot = new RenPyStructureReader().Read(root);
            Assert.Contains(snapshot.Links, link => link.Target == "unlocked" && link.TransferKind == "call");
            Assert.Contains(snapshot.Links, link => link.Target == "locked" && link.TransferKind == "jump");
            var vm = new GraphEditorWindowViewModel { AutoLayoutNewGraphs = false };
            vm.LoadSnapshot(snapshot, projectPath: root);
            var view = new GraphEditorView { DataContext = vm };
            var window = new Window { Content = view, Width = 1000, Height = 700 };
            window.Show();
            try
            {
                var canvas = view.FindControl<GraphCanvas>("GraphCanvas")!;
                canvas.SelectedNode = canvas.Nodes.Single(node => node.Title == "start");
                Click("OpenWalkButton");
                var choices = view.FindControl<ListBox>("WalkChoices")!;
                var list = view.FindControl<ListBox>("WalkVariableList")!;
                var unlock = choices.Items.Single(item => item!.ToString()!.StartsWith("if · call → unlocked", StringComparison.Ordinal));
                Assert.Contains("условие не выполнено", unlock!.ToString());
                Assert.Equal("points = 0", Assert.Single(list.Items)!.ToString());

                view.FindControl<TextBox>("WalkVariableName")!.Text = "points";
                view.FindControl<TextBox>("WalkVariableValue")!.Text = "1";
                Click("WalkSetVariableButton");
                choices.SelectedItem = choices.Items.Single(item => item!.ToString()!.StartsWith("if · call → unlocked", StringComparison.Ordinal));
                Click("WalkNextButton");
                Assert.Equal("unlocked", canvas.SelectedNode?.Title);
                Assert.Equal("points = 2", Assert.Single(list.Items)!.ToString());
                view.FindControl<TextBox>("WalkScenarioName")!.Text = "Unlocked";
                Click("WalkSaveButton");
                var scenario = Assert.Single(canvas.BuildViewState().WalkScenarios);
                Assert.Equal("1", scenario.InitialInputs!["points"]);
                Assert.Equal("1", Assert.Single(scenario.Steps).Inputs!["points"]);

                Click("WalkBackButton");
                Assert.Equal("start", canvas.SelectedNode?.Title);
                Assert.Equal("points = 1", Assert.Single(list.Items)!.ToString());
                view.FindControl<TextBox>("WalkVariableName")!.Text = "points";
                view.FindControl<TextBox>("WalkVariableValue")!.Text = "0";
                Click("WalkSetVariableButton");
                Click("WalkReplayButton");
                Assert.Equal("unlocked", canvas.SelectedNode?.Title);
                Assert.Equal("points = 2", Assert.Single(list.Items)!.ToString());
            }
            finally
            {
                window.Close();
            }

            void Click(string name) =>
                view.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public void WalkMenuMarksKnownAndUnknownChoicesSeparately()
    {
        var root = Directory.CreateTempSubdirectory("renpy-walk-choices-").FullName;
        try
        {
            var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
            File.WriteAllText(Path.Combine(game, "script.rpy"), """
                default key_found = False

                label start:
                    menu departure:
                        "Open the door" if key_found:
                            jump ending
                        "Ask for help" if has_help():
                            jump ending
                        "Go back":
                            jump ending

                label ending:
                    return
                """);
            var vm = new GraphEditorWindowViewModel { AutoLayoutNewGraphs = false };
            vm.LoadSnapshot(new RenPyStructureReader().Read(root), projectPath: root);
            var view = new GraphEditorView { DataContext = vm };
            var window = new Window { Content = view, Width = 1000, Height = 700 };
            window.Show();
            try
            {
                var canvas = view.FindControl<GraphCanvas>("GraphCanvas")!;
                canvas.SelectedNode = canvas.Nodes.Single(node => node.Title == "start");
                Click("OpenWalkButton");
                var steps = view.FindControl<ListBox>("WalkChoices")!;
                steps.SelectedItem = steps.Items.Single(item => item!.ToString()!.Contains("departure"));
                Click("WalkNextButton");

                Assert.True(canvas.SelectedNode?.IsMenuConnector);
                var choices = view.FindControl<ListBox>("WalkChoices")!.Items.Select(item => item!.ToString()).ToArray();
                Assert.Contains("Open the door · условие не выполнено", choices);
                Assert.Contains("Ask for help · неопределённо", choices);
                Assert.Contains("Go back · доступен в модели", choices);
            }
            finally
            {
                window.Close();
            }

            void Click(string name) =>
                view.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public void NestedChaptersRestoreCameraSelectionAndViewAfterReload()
    {
        var canvas = new GraphCanvas();
        var first = new Node { Title = "start", X = 200, Y = 140, TargetDocumentId = Guid.NewGuid() };
        var second = new Node { Title = "branch", X = 500, Y = 140, TargetDocumentId = Guid.NewGuid() };
        var outside = new Node { Title = "ending", X = 750, Y = 280 };
        canvas.Nodes.AddRange([first, second, outside]);
        var window = new Window { Content = canvas, Width = 900, Height = 520 };
        window.Show();
        try
        {
            canvas.SelectedNode = first;
            var chapter = canvas.CreatePlanningChapter("Chapter", allowEmpty: true)!;
            canvas.SelectedNode = outside;
            canvas.ApplyViewport(25, 30, 0.75);
            Assert.True(canvas.EnterChapter(chapter.GroupId));
            Assert.True(canvas.IsStoryNodeShown(first));
            Assert.False(canvas.IsStoryNodeShown(outside));
            Assert.Null(canvas.SelectedNode);

            canvas.SelectedNode = first;
            canvas.ApplyViewport(45, 50, 0.9);
            var subsection = canvas.CreatePlanningChapter("Branch", allowEmpty: true)!;
            Assert.Equal(chapter.GroupId, subsection.ParentGroupId);
            Assert.True(canvas.EnterChapter(subsection.GroupId));
            Assert.Equal(new[] { "Chapter", "Branch" }, canvas.ChapterPath.Select(item => item.Text));

            var stored = canvas.BuildViewState();
            var json = System.Text.Json.JsonSerializer.Serialize(stored);
            var reloaded = System.Text.Json.JsonSerializer.Deserialize<GraphViewState>(json)!;
            var reopened = new GraphCanvas();
            reopened.Nodes.AddRange(canvas.Nodes);
            reopened.LoadNotes(reloaded.Notes);
            Assert.True(reopened.LoadChapterNavigation(reloaded.ChapterNavigation));
            Assert.Equal(new[] { "Chapter", "Branch" }, reopened.ChapterPath.Select(item => item.Text));

            Assert.True(reopened.LeaveChapter());
            Assert.Same(first, reopened.SelectedNode);
            Assert.Equal(45, reopened.BuildViewState().ViewportOffsetX);
            Assert.Equal(0.9, reopened.ViewportZoom);
            Assert.True(reopened.LeaveChapter());
            Assert.Same(outside, reopened.SelectedNode);
            Assert.Equal(25, reopened.BuildViewState().ViewportOffsetX);
            Assert.Equal(30, reopened.BuildViewState().ViewportOffsetY);
            Assert.Equal(0.75, reopened.ViewportZoom);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void InspectorSavesSceneTagsAndKeepsCommentsForParallelChoicesSeparate()
    {
        var view = new GraphEditorView();
        var canvas = view.FindControl<GraphCanvas>("GraphCanvas")!;
        var start = new Node { Title = "start" };
        var ending = new Node { Title = "ending" };
        var first = new Edge(start, ending)
        {
            SourceLink = new RenPyVisualScriptMVVM.Modules.Editors.Models.StructureLinkItem("menu",
                "start", "ending", "Go now", "game/story.rpy", 3)
        };
        var second = new Edge(start, ending)
        {
            SourceLink = new RenPyVisualScriptMVVM.Modules.Editors.Models.StructureLinkItem("menu",
                "start", "ending", "Go later", "game/story.rpy", 5)
        };
        canvas.Nodes.AddRange([start, ending]);
        canvas.Edges.AddRange([first, second]);
        var window = new Window { Content = view, Width = 1200, Height = 750 };
        window.Show();
        try
        {
            canvas.SelectedNode = start;
            view.FindControl<TextBox>("SceneTagsText")!.Text = "draft, Draft, , chapter 1";
            Click("ApplySceneTagsButton");
            Assert.Equal(new[] { "draft", "chapter 1" }, start.Tags);

            Click("GraphSearchButton");
            view.FindControl<ComboBox>("GraphSearchMode")!.SelectedIndex = 6;
            Assert.Equal(2, view.FindControl<ListBox>("GraphSearchResults")!.Items.Count);

            canvas.SelectedEdge = first;
            Assert.True(view.FindControl<ScrollViewer>("TransitionInspectorContent")!.IsVisible);
            Assert.False(view.FindControl<ScrollViewer>("SceneInspectorContent")!.IsVisible);
            Assert.Equal("game/story.rpy:3", view.FindControl<SelectableTextBlock>("TransitionInspectorLocation")!.Text);
            var comment = view.FindControl<TextBox>("TransitionCommentText")!;
            comment.Text = "Review timing";
            Click("ApplyTransitionCommentButton");

            canvas.SelectedEdge = second;
            Assert.Equal("", comment.Text);
            comment.Text = "Keep this alternative";
            Click("ApplyTransitionCommentButton");
            var snapshot = canvas.BuildViewState();
            Assert.Equal(2, snapshot.TransitionComments.Count);
            Assert.Equal(new[] { "draft", "chapter 1" }, snapshot.NodePositions.Single(item => item.NodeId == start.NodeId).Tags);
            Assert.Equal("Review timing", canvas.TransitionComment(first));

            Assert.True(canvas.UndoRegionEdit(redo: false));
            Assert.Equal("Review timing", canvas.TransitionComment(first));
            Assert.Empty(canvas.TransitionComment(second));
            Assert.True(canvas.UndoRegionEdit(redo: true));
            Assert.Equal("Keep this alternative", canvas.TransitionComment(second));
        }
        finally
        {
            window.Close();
        }

        void Click(string name) =>
            view.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    [AvaloniaFact]
    public void StoryLayoutOrdersParallelBranchesAndKeepsThePrimaryPathLevel()
    {
        var canvas = new GraphCanvas();
        var start = new Node { Title = "start" };
        var first = new Node { Title = "a_south" };
        var second = new Node { Title = "b_north" };
        var firstTarget = new Node { Title = "z_wider", Size = new Size(480, 128) };
        var secondTarget = new Node { Title = "c_compact", Size = new Size(110, 44) };
        var merge = new Node { Title = "ending" };
        canvas.Nodes.AddRange([start, first, second, secondTarget, firstTarget, merge]);
        var region = new GraphFileRegion { Path = "game/story.rpy" };
        canvas.Regions.Add(region);
        foreach (var node in canvas.Nodes)
            node.TargetDocumentId = region.DocumentId;
        canvas.Edges.AddRange([
            new Edge(start, first), new Edge(start, second), new Edge(first, firstTarget),
            new Edge(second, secondTarget), new Edge(firstTarget, merge), new Edge(secondTarget, merge),
            new Edge(merge, start)
        ]);
        canvas.ArrangeStory(remember: true);
        Assert.True(start.X < first.X && first.X < firstTarget.X && firstTarget.X < merge.X);
        Assert.Equal(first.X, second.X);
        Assert.Equal(firstTarget.X, secondTarget.X);
        Assert.Equal(Math.Sign(first.Y - second.Y), Math.Sign(firstTarget.Y - secondTarget.Y));
        Assert.Equal(start.Y, first.Y);
        Assert.Equal(start.Y, firstTarget.Y);
        Assert.Equal(start.Y, merge.Y);
        Assert.True(firstTarget.RightPoint.X < merge.LeftPoint.X);

        var positions = canvas.Nodes.Select(node => node.Position).ToArray();
        canvas.ArrangeStory(remember: true);
        Assert.Equal(positions, canvas.Nodes.Select(node => node.Position));
    }

    [AvaloniaFact]
    public void FileLayoutKeepsCardsOutsideTheSubsetClear()
    {
        var document = Guid.NewGuid();
        var canvas = new GraphCanvas();
        var start = new Node { Title = "start", X = 200, Y = 180, TargetDocumentId = document };
        var moved = new Node { Title = "ending", X = 240, Y = 180, TargetDocumentId = document };
        var excluded = new Node { Title = "Other file", X = 545, Y = 180, TargetDocumentId = Guid.NewGuid() };
        canvas.Nodes.AddRange([start, moved, excluded]);
        canvas.Edges.Add(new Edge(start, moved));
        canvas.SelectedNode = start;
        Assert.True(canvas.SetSelectionPositionLocked(true));
        Assert.True(canvas.ArrangeSubset(byFile: true));

        Assert.Equal(new Point(200, 180), start.Position);
        Assert.Equal(new Point(545, 180), excluded.Position);
        Assert.Equal(excluded.X, moved.X);
        Assert.False(new Rect(excluded.LeftPoint.X, excluded.UpPoint.Y, excluded.Size.Width, excluded.Size.Height)
            .Intersects(new Rect(moved.LeftPoint.X, moved.UpPoint.Y, moved.Size.Width, moved.Size.Height)));
    }

    [AvaloniaFact]
    public void FileMapAndSceneZoomDoNotChangeSceneCoordinates()
    {
        var view = new GraphEditorView();
        var canvas = view.FindControl<GraphCanvas>("GraphCanvas")!;
        var firstFile = new GraphFileRegion { Path = "game/a.rpy" };
        var secondFile = new GraphFileRegion { Path = "game/b.rpy" };
        var first = new Node { Title = "start", X = 150, Y = 110, TargetDocumentId = firstFile.DocumentId,
            BodyLines = ["    menu:", "        \"Go\":", "            jump ending"] };
        var second = new Node { Title = "ending", X = 500, Y = 110, TargetDocumentId = secondFile.DocumentId };
        canvas.Regions.AddRange([firstFile, secondFile]);
        canvas.Nodes.AddRange([first, second]);
        canvas.Edges.Add(new Edge(first, second));
        var window = new Window { Content = view, Width = 1350, Height = 750 };
        window.Show();
        try
        {
            canvas.ApplyViewport(0, 0, .8);
            var path = Assert.Single(canvas.Children.OfType<Avalonia.Controls.Shapes.Path>(),
                item => item.DataContext == canvas.Edges[0] && item.IsHitTestVisible);
            Assert.Equal(GraphCanvas.GetTransitionCaption(canvas.Edges[0]), ToolTip.GetTip(path));
            var middleX = (first.RightPoint.X + second.LeftPoint.X) * .4;
            var middleY = Enumerable.Range(0, 300).First(y => path.Data!.StrokeContains(new Pen(Brushes.Black, 2), new Point(middleX, y)));
            canvas.ApplyViewport(0, 0, .3);
            Assert.DoesNotContain(canvas.Children.OfType<TextBlock>(), label => label.Text == "выбор · jump");
            window.CaptureRenderedFrame()?.Dispose();
            var edgePoint = canvas.TranslatePoint(new Point(middleX * .375, middleY * .375), window)!.Value;
            window.MouseDown(edgePoint, MouseButton.Left);
            window.MouseUp(edgePoint, MouseButton.Left);
            Assert.Same(canvas.Edges[0], canvas.SelectedEdge);

            view.FindControl<Button>("OpenFileOverviewButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var toggle = view.FindControl<Avalonia.Controls.Primitives.ToggleButton>("ShowFileGraphToggle")!;
            toggle.IsChecked = true;
            var fileMap = view.FindControl<GraphProjectMap>("FileGraphMap")!;
            Assert.True(fileMap.IsVisible);
            window.CaptureRenderedFrame()?.Dispose();
            var target = fileMap.TranslatePoint(new Point(fileMap.Bounds.Width / 2 + 165, fileMap.Bounds.Height / 2), window)!.Value;
            window.MouseDown(target, MouseButton.Left);
            window.MouseUp(target, MouseButton.Left);
            Assert.False(fileMap.IsVisible);
            Assert.False(canvas.IsStoryNodeShown(first));
            Assert.True(canvas.IsStoryNodeShown(second));
            Assert.Equal(new Point(150, 110), first.Position);
            Assert.Equal(new Point(500, 110), second.Position);
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
            await Task.Delay(30, timeout.Token);
    }
}
