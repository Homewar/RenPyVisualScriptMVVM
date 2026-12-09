using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;

public sealed class GraphProjectMap : Control
{
    private sealed record FileCard(GraphFileRegion File, Node Card, int Count);
    private sealed record FileRoute(Edge Edge, int Count);
    private static readonly IBrush Surface = Brush.Parse("#20252D");
    private static readonly IBrush CardSurface = Brush.Parse("#303B49");
    private static readonly IBrush CardText = Brush.Parse("#DEE8F1");
    private static readonly IBrush SecondaryText = Brush.Parse("#AEBFD2");
    private static readonly Pen Outline = new(Brush.Parse("#596E85"), 1);
    private static readonly Pen Link = new(Brush.Parse("#779BBD"), 1.6);
    private static readonly Pen Loop = new(Brush.Parse("#B89BCE"), 1.6, DashStyle.Dash);
    private FileCard[] _cards = [];
    private FileRoute[] _routes = [];
    private Dictionary<Edge, Point[]> _paths = new();
    private Rect _world;
    private double _scale;
    private Point _origin;

    public event Action<Guid>? FileActivated;

    internal void UpdateFrom(GraphCanvas graph)
    {
        var assigned = graph.Nodes.Where(node => node.IsLabel)
            .ToLookup(DocumentOf);
        _cards = graph.Regions.Where(region => !region.Hidden).DistinctBy(region => region.DocumentId)
            .OrderBy(region => region.Path, StringComparer.OrdinalIgnoreCase)
            .Select(file => new FileCard(file, new Node
            {
                Title = assigned[file.DocumentId].Any(node => node.Title == "start") ? "start" : file.Path,
                Size = new Size(195, 66), ImageBackground = null
            }, assigned[file.DocumentId].Count())).ToArray();
        var byId = _cards.ToDictionary(entry => entry.File.DocumentId);
        var owners = graph.Edges.Where(edge => DocumentOf(edge.Start).HasValue && IsConnector(edge.End))
            .ToLookup(edge => edge.End, edge => DocumentOf(edge.Start)!.Value);
        IEnumerable<Guid> Sources(Node node) => IsConnector(node) ? owners[node].Distinct()
            : DocumentOf(node) is { } id ? [id] : [];
        IEnumerable<Guid> Destinations(Node node) => IsConnector(node) ? []
            : DocumentOf(node) is { } id ? [id] : [];
        _routes = graph.Edges.SelectMany(edge => Sources(edge.Start).SelectMany(from =>
                Destinations(edge.End).Select(to => (From: from, To: to))))
            .Where(item => item.From != item.To && byId.ContainsKey(item.From) && byId.ContainsKey(item.To))
            .GroupBy(item => item)
            .Select(group => new FileRoute(new Edge(byId[group.Key.From].Card, byId[group.Key.To].Card), group.Count())).ToArray();
        var cards = _cards.Select(entry => entry.Card).ToArray();
        StoryGraphLayout.ArrangeFlow(cards, _routes.Select(route => route.Edge).ToArray());
        _paths = StoryEdgeRouter.RouteFileMap(cards, _routes.Select(route => route.Edge).ToArray());
        _world = cards.Select(BoundsOf).Concat(_paths.Values.Where(path => path.Length >= 2).Select(path =>
            new Rect(new Point(path.Min(point => point.X), path.Min(point => point.Y)),
                new Point(path.Max(point => point.X), path.Max(point => point.Y)))))
            .Aggregate(default(Rect), (bounds, item) => bounds == default ? item : bounds.Union(item)).Inflate(12);
        InvalidateVisual();
    }

    private static bool IsConnector(Node node) => node.IsMenuConnector || node.IsScreenConnector;
    private static Guid? DocumentOf(Node node) => node.TargetDocumentId ?? node.SourceDocumentId;
    private static Rect BoundsOf(Node card) => new(card.LeftPoint.X, card.UpPoint.Y, card.Size.Width, card.Size.Height);

    public override void Render(DrawingContext context)
    {
        var viewport = new Rect(Bounds.Size);
        context.DrawRectangle(Surface, null, viewport);
        _scale = 0;
        if (_cards.Length == 0 || Bounds.Width <= 48 || Bounds.Height <= 48)
            return;

        _scale = Math.Min(1, Math.Min((Bounds.Width - 48) / _world.Width, (Bounds.Height - 84) / _world.Height));
        if (_scale <= 0)
            return;
        _origin = new Point((Bounds.Width - _world.Width * _scale) / 2, (Bounds.Height - _world.Height * _scale) / 2);

        foreach (var route in _routes)
            DrawRoute(context, route);
        foreach (var entry in _cards)
        {
            var card = BoundsOf(entry.Card);
            var position = Project(card.TopLeft);
            var screen = new Rect(position, new Size(card.Width * _scale, card.Height * _scale));
            context.DrawRectangle(CardSurface, Outline, screen, 5, 5);
            if (_scale >= .34)
            {
                Text(context, System.IO.Path.GetFileName(entry.File.Path), position + new Vector(8, 8),
                    screen.Width - 16, Math.Clamp(13 * _scale, 9, 13), CardText);
                if (_scale >= .58)
                    Text(context, $"Сцен: {entry.Count}", position + new Vector(8, 29 * _scale),
                        screen.Width - 16, Math.Clamp(11 * _scale, 8, 11), SecondaryText);
            }
        }
        Text(context, "Карта файлов", new Point(14, 12), Bounds.Width - 28, 14, CardText);
    }

    private void DrawRoute(DrawingContext context, FileRoute route)
    {
        var path = _paths[route.Edge];
        if (path.Length < 2)
            return;
        var pen = route.Edge.Start.X < route.Edge.End.X ? Link : Loop;
        for (var index = 1; index < path.Length; index++)
            context.DrawLine(pen, Project(path[index - 1]), Project(path[index]));
        var end = Project(path[^1]);
        var delta = (Vector)(end - Project(path[^2]));
        if (delta.Length > 0)
        {
            var direction = delta / delta.Length;
            var sideways = new Vector(-direction.Y, direction.X) * 3;
            context.DrawLine(pen, end, end - direction * 5 + sideways);
            context.DrawLine(pen, end, end - direction * 5 - sideways);
        }
        if (route.Count > 1 && _scale >= .58)
        {
            var middle = Project(path[path.Length / 2]);
            Text(context, route.Count.ToString(CultureInfo.CurrentCulture), middle + new Vector(3, -12), 40, 10, SecondaryText);
        }
    }

    private static void Text(DrawingContext context, string value, Point point, double width, double size, IBrush brush)
    {
        if (width <= 0)
            return;
        var text = new FormattedText(value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Typeface.Default, size, brush)
        {
            MaxTextWidth = width, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis
        };
        context.DrawText(text, point);
    }

    private Point Project(Point world) => _origin + new Vector((world.X - _world.X) * _scale, (world.Y - _world.Y) * _scale);

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_scale <= 0 || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        var local = e.GetPosition(this);
        var world = new Point(_world.X + (local.X - _origin.X) / _scale, _world.Y + (local.Y - _origin.Y) / _scale);
        if (_cards.FirstOrDefault(entry => BoundsOf(entry.Card).Contains(world)) is { } selected)
        {
            FileActivated?.Invoke(selected.File.DocumentId);
            e.Handled = true;
        }
    }
}
