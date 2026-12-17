using Avalonia;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;
using Xunit;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;

namespace GraphSync.Tests;

public class StoryLayoutTests
{
    [AvaloniaFact]
    public void CardPreviewFillsBodyAndMissingImageHasPlaceholder()
    {
        using var sample = Environment.GetEnvironmentVariable("GRAPH_SAMPLE_IMAGE") is { } source
            ? new Avalonia.Media.Imaging.Bitmap(source) : null;
        var image = sample is null ? Node.CreatePlaceholderImageBrush() :
            new ImageBrush(sample) { Stretch = Stretch.UniformToFill };
        var start = new Node { Title = "start", ImageBackground = image, X = 175, Y = 100 };
        var next = new Node { Title = "chapter_1", X = 470, Y = 100 };
        var canvas = new GraphCanvas { Background = Brush.Parse("#1C1E22") };
        canvas.Nodes.AddRange([start, next]);
        canvas.Edges.Add(new Edge(start, next));
        var window = new Window { Content = canvas, Width = 1490, Height = 400 };
        window.Show();
        try
        {
            canvas.ApplyViewport(100, 0, 2);
            using var frame = window.CaptureRenderedFrame();
            if (Environment.GetEnvironmentVariable("GRAPH_CARD_PREVIEW") is { } path)
                frame!.Save(path);
            var body = canvas.Children.OfType<Border>().Single(b => b.DataContext == start);
            var preview = body.GetVisualDescendants().OfType<Border>().Single(b => b.Background == image);
            Assert.Equal(body.Bounds.Width - 2, preview.Bounds.Width);
            Assert.Equal(body.Bounds.Height - 2 - 58, preview.Bounds.Height);
            Assert.Single(canvas.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Нет превью");
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void RebuildMergesStaleFragmentsAndFollowsLongerBranchWithUndo()
    {
        var canvas = new GraphCanvas();
        var file = new GraphFileRegion { Path = "story.rpy" };
        var parts = Enumerable.Range(0, 5).Select(_ => new GraphFileRegion
            { DocumentId = file.DocumentId, Path = file.Path }).ToArray();
        canvas.Regions.AddRange(parts);
        var nodes = parts.Take(4).Select((part, i) => new Node
        {
            Title = i == 0 ? "start" : $"scene{i}", SectionId = part.SectionId,
            TargetDocumentId = part.DocumentId, X = 100, Y = i * 350
        }).ToArray();
        canvas.Nodes.AddRange(nodes);
        Edge[] edges = [new(nodes[0], nodes[1]), new(nodes[0], nodes[2]), new(nodes[2], nodes[3])];
        canvas.Edges.AddRange(edges);
        canvas.LoadManualEdgeRoutes([new(GraphCanvas.TransitionKey(edges[0]), [new(480, 330)])]);
        Assert.True(canvas.TryArrangeStory(true, false, out var error), error);
        Assert.Equal(2, canvas.Regions.Count);
        Assert.Equal(nodes[0].Y, nodes[2].Y);
        Assert.Equal(nodes[0].Y, nodes[3].Y);
        Assert.NotEqual(nodes[0].Y, nodes[1].Y);
        Assert.Empty(canvas.BuildViewState().ManualEdgeRoutes);
        Assert.True(canvas.UndoRegionEdit(false));
        Assert.Equal(parts, canvas.Regions.ToArray());
        Assert.Single(canvas.BuildViewState().ManualEdgeRoutes);
    }

    [AvaloniaFact]
    public void BranchRowsStayLevelAndMergeInSourceOrder()
    {
        var start = new Node { Title = "start" };
        var a = new Node { Title = "a", Size = new Size(210, 170) };
        var b = new Node { Title = "b" };
        var c = new Node { Title = "c" };
        var d = new Node { Title = "d" };
        var end = new Node { Title = "end" };
        Node[] nodes = [start, a, b, c, d, end];
        Edge[] edges = [new(start,a), new(start,b), new(a,c), new(b,d), new(d,end), new(c,end), new(d,b)];
        var canvas = new GraphCanvas();
        canvas.Nodes.AddRange(nodes);
        canvas.Edges.AddRange(edges);
        foreach (var node in nodes)
        {
            var file = new GraphFileRegion { Path = node.Title + ".rpy" };
            canvas.Regions.Add(file);
            node.TargetDocumentId = file.DocumentId;
        }
        canvas.ArrangeStory(false);
        Assert.Single(canvas.Regions.Where(r => r.Y < 200).Select(r => (r.Y, r.Height)).Distinct());
        Assert.Equal(canvas.Regions[1].X, canvas.Regions[2].X);
        Assert.Equal(canvas.Regions[1].Width, canvas.Regions[2].Width);
        Assert.Equal(a.Y, c.Y);
        Assert.Equal(b.Y, d.Y);
        var ports = StoryPortLayout.Build(nodes, edges);
        Assert.Equal(Math.Sign(c.Y - d.Y), Math.Sign(ports.Input(edges[5]).Center.Y - ports.Input(edges[4]).Center.Y));
        var links = edges.Select(e => new StoryEdgeRouter.Connection(e, ports.Output(e), ports.Input(e))).ToArray();
        var paths = StoryEdgeRouter.Route(nodes, links, true);
        foreach (var edge in edges.Where(e => e.Start.Y == e.End.Y))
            Assert.Equal(2, paths[edge].Length);
        var window = new Avalonia.Controls.Window { Content = canvas, Width = 1520, Height = 470 };
        canvas.Margin = new Thickness(65, 0, 0, 0);
        window.Show();
        try
        {
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            if (Environment.GetEnvironmentVariable("STORY_GRAPH_PREVIEW") is { } preview)
                frame.Save(preview);
        }
        finally { window.Close(); }
    }

    [Theory]
    [InlineData(24)]
    [InlineData(-24)]
    public void FacingPortsSlideToOneLevelWithoutMovingNodes(double offset)
    {
        var a = new Node();
        var b = new Node { X = 400, Y = offset };
        Node[] nodes = [a, b];
        var edge = new Edge(a, b);
        var ports = StoryPortLayout.Build(nodes, [edge]);
        var link = new StoryEdgeRouter.Connection(edge, ports.Output(edge), ports.Input(edge));
        Assert.Equal(link.StartPoint.Y, link.EndPoint.Y);
        Assert.Equal(2, StoryEdgeRouter.Route(nodes, [link], true)[edge].Length);
        Assert.Equal(offset, b.Y);
        Assert.All(nodes, node =>
        {
            foreach (var side in ports[node].GroupBy(p => p.Right))
            {
                var ys = side.Select(p => p.Center.Y).Order().ToArray();
                Assert.All(ys.Zip(ys.Skip(1)), pair => Assert.True(pair.Second - pair.First >= 18));
            }
        });
    }

    [Fact]
    public void CrossingKeepsStraightLineButCardForcesDetour()
    {
        var a = new Node();
        var b = new Node { X = 600 };
        var edge = new Edge(a, b);
        var link = new StoryEdgeRouter.Connection(edge, a, b, a.RightPoint, b.LeftPoint, true, false, 20, 20);
        Point[][] crossing = [[new(300, -8), new(300, 8)]];
        Assert.Equal(2, StoryEdgeRouter.Route([a, b], [link], true, crossing)[edge].Length);
        var obstacle = new Node { X = 300 };
        var path = StoryEdgeRouter.Route([a, b, obstacle], [link], true, crossing)[edge];
        Assert.False(StoryEdgeRouter.Touches(path, obstacle.Bounds));
        Assert.Equal(6, path.Length);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SnapPrefersNearestRowAndColumnOverExactDistantMatches(bool reverse)
    {
        var moving = new Rect(0, 0, 100, 60);
        var above = new Rect(4, -90, 100, 60);
        var right = new Rect(125, -3, 100, 60);
        Rect[] others = [above, right, new(0, 200, 100, 60), new(-250, 0, 100, 60)];
        var (x, y) = GraphCanvas.FindNearestGuides(moving, reverse ? others.Reverse() : others, 1, true);
        Assert.Equal(above, x?.Neighbor);
        Assert.Equal(4d, x?.Shift);
        Assert.Equal(right, y?.Neighbor);
        Assert.Equal(-3d, y?.Shift);
    }

    [Fact]
    public void SnapIgnoresDistantDiagonalAndBlockedCards()
    {
        var moving = new Rect(0, 0, 100, 60);
        Rect[] others = [new(0, 500, 100, 60), new(102, 62, 100, 60),
            new(120, 20, 100, 60), new(240, 0, 100, 60)];
        var (x, y) = GraphCanvas.FindNearestGuides(moving, others, .25, true);
        Assert.Null(x);
        Assert.Null(y);
    }

    [Fact]
    public void GuideOnlyModeUsesOneScreenPixel()
    {
        var moving = new Rect(0, 0, 100, 60);
        var (x, y) = GraphCanvas.FindNearestGuides(moving,
            [new(2, 100, 100, 60), new(125, .4, 100, 60)], 2, false);
        Assert.Null(x);
        Assert.NotNull(y);
    }

    [Fact]
    public void FullMenuAcceptsReturnOnChoiceSideAndIgnoresBendCoveredByCard()
    {
        var menu = new Node { IsMenuConnector = true, Size = Node.ScreenConnectorSize };
        var label = new Node { X = 245, Y = 40 };
        var other = new Node { X = 650 };
        Node[] nodes = [menu, label, other];
        var back = new Edge(label, menu);
        var edges = Enumerable.Range(0, 10).Select(i => new Edge(menu, i % 2 == 1 ? label : other))
            .Append(back).ToArray();
        var ports = StoryPortLayout.Build(nodes, edges);
        Assert.True(ports.Input(back).Right);
        Assert.All(ports[menu], p => Assert.True(menu.Bounds.Contains(p.Center)));
        Assert.Equal(11, ports[menu].Select(p => p.Center).Distinct().Count());
        var links = edges.Select(e => new StoryEdgeRouter.Connection(e, ports.Output(e), ports.Input(e))).ToArray();
        var last = edges[^2];
        var route = new GraphManualEdgeRoute(new(new(menu.NodeId, null), new(label.NodeId, null), null, null, null),
            [new(0, 50), new(0, 70)]);
        var cache = new StoryEdgeRouteCache();
        cache.Update(nodes, links, e => e == last ? route : null);
        foreach (var edge in edges.Where(e => e.End != other))
        {
            Assert.False(cache.HasConflict(edge));
            Assert.All(cache.Paths[edge], p => Assert.InRange(p.X, menu.RightPoint.X, label.LeftPoint.X));
        }
        cache.Update(nodes, links, e => e == last ? route with { IsLocked = true } : null);
        Assert.True(cache.HasConflict(last));
    }

    [Fact]
    public void MovingTargetAcrossSourceFlipsBothPortsAndKeepsStraightRoute()
    {
        var source = new Node();
        var target = new Node();
        var edge = new Edge(source, target);
        Node[] nodes = [source, target];
        foreach (var x in new[] { 500, -500, 500 })
        {
            target.X = x;
            var ports = StoryPortLayout.Build(nodes, [edge]);
            var link = new StoryEdgeRouter.Connection(edge, ports.Output(edge), ports.Input(edge));
            Assert.Equal(x > 0, link.StartRight);
            Assert.Equal(x < 0, link.EndRight);
            Assert.Equal(new[] { link.StartPoint, link.EndPoint }, StoryEdgeRouter.Route(nodes, [link], true)[edge]);
        }
    }

    [Fact]
    public void MenuReturnsStayInTheGapAndDoNotCoverOtherPorts()
    {
        var label = new Node();
        var menu = new Node { IsMenuConnector = true, X = 440, Size = new Size(110, 200) };
        var next = new Node { X = 800 };
        Node[] nodes = [label, menu, next];
        Edge[] edges = [new(label, menu), new(menu, next), new(menu, label), new(menu, next), new(menu, label)];
        var ports = StoryPortLayout.Build(nodes, edges);
        var links = edges.Select(e => new StoryEdgeRouter.Connection(e, ports.Output(e), ports.Input(e))).ToArray();
        var routes = StoryEdgeRouter.Route(nodes, links, true);
        foreach (var node in nodes)
            Assert.Equal(ports[node].Count, ports[node].Select(p => p.Center).Distinct().Count());
        foreach (var edge in edges.Where(e => e.End == label))
        {
            Assert.False(ports.Output(edge).Right);
            Assert.True(ports.Input(edge).Right);
            Assert.All(routes[edge], point => Assert.InRange(point.X, label.RightPoint.X, menu.LeftPoint.X));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LinearFilesKeepLevelHeadersAndReserveMinimumWidth(bool byFile)
    {
        GraphFileRegion[] files = [new() { MinimumWidth = 680 }, new(), new()];
        var nodes = files.Select((file, i) => new Node
        {
            Title = i == 0 ? "start" : $"part{i}", TargetDocumentId = file.DocumentId,
            Size = new Size(210, i == 1 ? 200 : 112)
        }).ToArray();
        Edge[] edges = [new(nodes[0], nodes[1]), new(nodes[1], nodes[2])];
        Assert.True(StoryGlobalLayout.TryPlan(nodes, edges, files, _ => null, byFile, out var plan, out var error), error);
        var frames = files.Select(file => plan!.Frames[file]).ToArray();
        Assert.Single(frames.Select(frame => frame.Top).Distinct());
        Assert.Single(frames.Select(frame => frame.Bottom).Distinct());
        Assert.True(frames[0].Width >= 680);
        Assert.True(frames[0].Right < frames[1].Left && frames[1].Right < frames[2].Left);
        if (!byFile)
            Assert.Single(nodes.Select(node => plan!.Positions[node].Y).Distinct());
    }

    [Fact]
    public void ReturningToAFilePreservesStoryOrder()
    {
        var a = new GraphFileRegion();
        var b = new GraphFileRegion();
        var start = new Node { Title = "start", TargetDocumentId = a.DocumentId };
        var middle = new Node { Title = "middle", TargetDocumentId = b.DocumentId };
        var end = new Node { Title = "end", TargetDocumentId = a.DocumentId };
        Assert.True(StoryGlobalLayout.TryPlan([start, middle, end], [new(start, middle), new(middle, end)],
            [a, b], _ => null, false, out var plan, out var error), error);
        Assert.True(plan!.Positions[start].X < plan.Positions[middle].X);
        Assert.True(plan.Positions[middle].X < plan.Positions[end].X);
        Assert.NotEqual(plan.Sections[start], plan.Sections[end]);
    }

    [Fact]
    public void UnobstructedOffsetPortsBendHalfwayBetweenLeads()
    {
        var a = new Node();
        var b = new Node { X = 600, Y = 100 };
        var edge = new Edge(a, b);
        var link = new StoryEdgeRouter.Connection(edge, a, b, a.RightPoint, b.LeftPoint, true, false, 20, 20);
        var path = StoryEdgeRouter.Route([a, b], [link], true)[edge];
        Assert.Equal(new[] { a.RightPoint, new Point(300, 0), new Point(300, 100), b.LeftPoint }, path);
    }
}
