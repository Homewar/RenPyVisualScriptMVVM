using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Media;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;

public partial class GraphCanvas
{
    private readonly Dictionary<GraphTransitionKey, GraphManualEdgeRoute> _manualEdgeRoutes = new();
    private readonly HashSet<Edge> _selectedRouteEdges = new();
    private static readonly IBrush RouteWarning = Brush.Parse("#FF9A69");
    private static readonly IBrush RouteHandleFill = Brush.Parse("#263342");
    private ManualRouteDrag? _routeDrag;

    private sealed record ManualRouteDrag(Edge Edge, GraphRoutePoint[] Points, Point Origin, int First, int Last, bool? Horizontal)
    {
        public GraphManualEdgeRoute? Preview { get; set; }
    }

    private GraphManualEdgeRoute? GetManualRoute(Edge edge) =>
        _routeDrag is { Preview: { } preview } active && active.Edge == edge ? preview
        : _manualEdgeRoutes.Count > 0 ? _manualEdgeRoutes.GetValueOrDefault(TransitionKey(edge)) : null;

    private bool IsRouteSelected(Edge edge) => _selectedEdge is not null &&
        (_selectedEdge == edge || _selectedRouteEdges.Contains(edge));

    private void SelectRouteEdge(Edge edge, bool toggle, bool context = false)
    {
        if (context && !IsRouteSelected(edge) || !context && !toggle)
        {
            SelectedEdge = edge;
            return;
        }
        if (_selectedEdge is null)
            _selectedRouteEdges.Clear();
        if (toggle && !_selectedRouteEdges.Add(edge))
            _selectedRouteEdges.Remove(edge);
        _selectedEdge = context ? edge : _selectedRouteEdges.Contains(edge) ? edge : _selectedRouteEdges.LastOrDefault();
        _selectedNodes.Clear();
        _selectedNode = null;
        _selectedNote = null;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        RebuildChildren();
    }

    internal void LoadManualEdgeRoutes(IEnumerable<GraphManualEdgeRoute> routes)
    {
        _manualEdgeRoutes.Clear();
        var known = Edges.Select(TransitionKey).ToLookup(key => key with { TransitionId = null });
        foreach (var route in routes)
        {
            if (route?.Key is null || route.Waypoints is null || route.Waypoints.Any(point =>
                point is null || !double.IsFinite(point.X) || !double.IsFinite(point.Y)))
                continue;
            var key = route.Key.TransitionId is null && known[route.Key].Count() == 1
                ? known[route.Key].First() : route.Key;
            _manualEdgeRoutes.TryAdd(key, route with { Key = key, Waypoints = route.Waypoints.ToArray() });
        }
    }

    private void MoveManualRoute(Edge original, Edge replacement)
    {
        if (_manualEdgeRoutes.Remove(TransitionKey(original), out var route))
        {
            var key = TransitionKey(replacement);
            _manualEdgeRoutes.TryAdd(key, route with { Key = key });
        }
    }

    private MenuItem BuildManualRouteMenu(Edge edge, Point position)
    {
        if (HasSectionPort(edge))
            return new MenuItem { Header = "Разверните область, чтобы редактировать маршрут", IsEnabled = false };
        var manual = GetManualRoute(edge);
        var unique = CanAnnotateTransition(edge);
        var menu = new MenuItem { Header = "Маршрут линии" };
        Add("Добавить путевую точку", unique && manual?.IsLocked != true, () => AddWaypoint(edge, position));
        Add(manual?.IsLocked == true ? "Снять фиксацию" : "Зафиксировать маршрут", unique, () =>
            SetManualRoute(edge, manual?.Waypoints ?? EditWaypoints(edge), manual?.IsLocked != true));
        Add("Сбросить эту линию", manual is not null, () => ResetManualRoutes([TransitionKey(edge)]));
        Add("Сбросить выделенные линии", Edges.Any(item => IsRouteSelected(item) && GetManualRoute(item) is not null),
            () => ResetManualRoutes(Edges.Where(IsRouteSelected).Select(TransitionKey)));
        Add("Сбросить все линии", _manualEdgeRoutes.Count > 0, () => ResetManualRoutes(_manualEdgeRoutes.Keys.ToArray()));
        return menu;

        void Add(string title, bool enabled, Action action)
        {
            var command = new MenuItem { Header = title, IsEnabled = enabled };
            command.Click += (_, _) => { CloseContextMenu(); action(); };
            menu.Items.Add(command);
        }
    }

    private void ResetManualRoutes(IEnumerable<GraphTransitionKey> candidates)
    {
        var keys = candidates.Where(_manualEdgeRoutes.ContainsKey).ToArray();
        if (keys.Length == 0)
            return;
        BeginRegionEdit();
        foreach (var key in keys)
            _manualEdgeRoutes.Remove(key);
        NotifyGraphChanged();
        RebuildChildren();
    }

    private void SetManualRoute(Edge edge, GraphRoutePoint[] points, bool locked)
    {
        if (!CanAnnotateTransition(edge))
            return;
        var key = TransitionKey(edge);
        if (_manualEdgeRoutes.TryGetValue(key, out var before) && before.IsLocked == locked && before.Waypoints.SequenceEqual(points))
            return;
        BeginRegionEdit();
        _manualEdgeRoutes[key] = new GraphManualEdgeRoute(key, points, locked);
        NotifyGraphChanged();
        RebuildChildren();
    }

    private (Point Exit, Point Entry) EdgeLeads(Edge edge) =>
        StoryEdgeRouter.Leads(new StoryEdgeRouter.Connection(edge, _portLayout.Output(edge), _portLayout.Input(edge)), _shownNodes);

    private GraphRoutePoint[] EditWaypoints(Edge edge)
    {
        if (GetManualRoute(edge) is { } manual)
            return manual.Waypoints;
        if (!_routeCache.Paths.TryGetValue(edge, out var path))
            return [];
        var (exit, entry) = EdgeLeads(edge);
        return path.Skip(1).SkipLast(1).Where(point => point != exit && point != entry)
            .Select(point => new GraphRoutePoint(point.X, point.Y)).ToArray();
    }

    private void AddWaypoint(Edge edge, Point click)
    {
        if (!_shownEdges.Contains(edge))
            return;
        var points = EditWaypoints(edge).ToList();
        var path = _routeCache.Paths[edge];
        var (chosen, distance) = Locate(click);
        var (exit, entry) = EdgeLeads(edge);
        var (_, exitDistance) = Locate(exit);
        var (_, entryDistance) = Locate(entry);
        if (distance < exitDistance)
            (chosen, distance) = (exit, exitDistance);
        else if (distance > entryDistance)
            (chosen, distance) = (entry, entryDistance);
        var index = points.FindIndex(point => Locate(new Point(point.X, point.Y)).Along > distance);
        if (!points.Any(point => Distance(new Point(point.X, point.Y), chosen) < .001))
        {
            points.Insert(index < 0 ? points.Count : index, new GraphRoutePoint(chosen.X, chosen.Y));
            SetManualRoute(edge, points.ToArray(), locked: false);
        }

        (Point Point, double Along) Locate(Point point)
        {
            var nearest = path[0];
            var best = double.PositiveInfinity;
            var along = 0d;
            var start = 0d;
            for (var i = 1; i < path.Length; i++)
            {
                var a = path[i - 1];
                var b = path[i];
                var candidate = new Point(Math.Clamp(point.X, Math.Min(a.X, b.X), Math.Max(a.X, b.X)),
                    Math.Clamp(point.Y, Math.Min(a.Y, b.Y), Math.Max(a.Y, b.Y)));
                var separation = Distance(candidate, point);
                if (separation < best)
                    (nearest, best, along) = (candidate, separation, start + Distance(a, candidate));
                start += Distance(a, b);
            }
            return (nearest, along);
        }
    }

    private void DrawManualRouteControls()
    {
        if (_selectedEdge is not { } edge || HasSectionPort(edge) || !_drawnEdges.ContainsKey(edge) || !CanAnnotateTransition(edge) ||
            _isViewportNavigating || Detail == CardDetail.Silhouette || GetManualRoute(edge)?.IsLocked == true)
            return;
        var waypoints = EditWaypoints(edge);
        var (exit, entry) = EdgeLeads(edge);
        GraphRoutePoint[] chain = [new(exit.X, exit.Y), .. waypoints, new(entry.X, entry.Y)];
        for (var index = 1; index < chain.Length; index++)
        {
            var a = chain[index - 1];
            var b = chain[index];
            if ((a.X != b.X && a.Y != b.Y) || Distance(new Point(a.X, a.Y), new Point(b.X, b.Y)) * _viewportScale < 22)
                continue;
            DrawHandle(new Point((a.X + b.X) / 2, (a.Y + b.Y) / 2), chain, index - 1, index, a.Y == b.Y, null);
        }
        if (GetManualRoute(edge) is not null)
            for (var index = 0; index < waypoints.Length; index++)
                DrawHandle(new Point(waypoints[index].X, waypoints[index].Y), waypoints, index, index, null, index);

        void DrawHandle(Point world, GraphRoutePoint[] points, int first, int last, bool? horizontal, int? remove)
        {
            var center = ToScreen(world);
            if (!_viewportScreenRect.Inflate(10).Contains(center))
                return;
            var handle = new Rectangle
            {
                Width = horizontal is null ? 10 : 8, Height = horizontal is null ? 10 : 8,
                Fill = RouteHandleFill, Stroke = SelectedEdgeBrush, StrokeThickness = 1.5,
                RadiusX = horizontal is null ? 4 : 0, RadiusY = horizontal is null ? 4 : 0
            };
            ToolTip.SetTip(handle, horizontal is null
                ? "Путевая точка. ПКМ удаляет её." : "Перетащите сегмент перпендикулярно линии. ПКМ убирает его ручные точки.");
            handle.PointerPressed += (_, e) =>
            {
                var button = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
                if (button == PointerUpdateKind.RightButtonPressed && remove is { } point)
                {
                    SetManualRoute(edge, waypoints.Where((_, index) => index != point).ToArray(), locked: false);
                    e.Handled = true;
                }
                else if (button == PointerUpdateKind.RightButtonPressed && GetManualRoute(edge) is not null)
                {
                    SetManualRoute(edge, waypoints.Where((_, index) => index < first - 1 || index > last - 1).ToArray(), locked: false);
                    e.Handled = true;
                }
                else if (button == PointerUpdateKind.LeftButtonPressed && _gesturePointer is null)
                {
                    Focus();
                    _routeDrag = new ManualRouteDrag(edge, points, ToWorld(e.GetPosition(this)), first, last, horizontal);
                    TrackPointer(e.Pointer, MouseButton.Left, e.GetPosition(this));
                    e.Handled = true;
                }
            };
            Place(handle, center.X - handle.Width / 2, center.Y - handle.Height / 2);
        }
    }

    private void UpdateManualRouteDrag(Point world)
    {
        var drag = _routeDrag!;
        var dx = drag.Horizontal == true ? 0 : world.X - drag.Origin.X;
        var dy = drag.Horizontal == false ? 0 : world.Y - drag.Origin.Y;
        var next = drag.Points.Select((point, index) => index < drag.First || index > drag.Last
            ? point : new GraphRoutePoint(point.X + dx, point.Y + dy)).ToArray();
        drag.Preview = dx == 0 && dy == 0 ? null : new GraphManualEdgeRoute(TransitionKey(drag.Edge), next);
        PrepareConnectionDisplay();
        RenderFrame();
    }

    private void FinishManualRouteDrag()
    {
        var drag = _routeDrag;
        _routeDrag = null;
        if (drag?.Preview is { } preview)
            SetManualRoute(drag.Edge, preview.Waypoints, preview.IsLocked);
        RebuildChildren();
    }

    private void DrawUnresolvedRoutes()
    {
        foreach (var node in _shownNodes.Where(node => node.UnconnectedOutputs.Count > 0))
            foreach (var port in _portLayout[node].Where(port => !port.Incoming && port.Edge is null && port.Link is not null))
            {
                var end = port.Center + new Vector(23, 0);
                if (!new Rect(port.Center, end).Inflate(2).Intersects(WorldViewport))
                    continue;
                var a = ToScreen(port.Center);
                var b = ToScreen(end);
                var unresolved = port.Link!.Target != "(inline branch)";
                var brush = unresolved ? RouteWarning : BranchEdgeBrush;
                if (!_isViewportNavigating && Detail != CardDetail.Silhouette)
                {
                    var target = string.IsNullOrWhiteSpace(port.Link.Target) ? port.Link.Description : port.Link.Target;
                    var hit = new Line { StartPoint = a, EndPoint = b, Stroke = Brushes.Transparent, StrokeThickness = 14 };
                    ToolTip.SetTip(hit, unresolved ? $"Цель не определена · {target}" : port.Link.Description);
                    Children.Add(hit);
                }
                var line = new Line { StartPoint = a, EndPoint = b, Stroke = brush, StrokeThickness = 1.6,
                    StrokeDashArray = FallthroughDash, IsHitTestVisible = false };
                Children.Add(line);
                if (Detail != CardDetail.Silhouette)
                {
                    var marker = new TextBlock { Text = unresolved ? "?" : "·",
                        Foreground = brush, FontSize = 11, IsHitTestVisible = false };
                    Place(marker, b.X + 2, b.Y - 8);
                }
            }
    }
}
