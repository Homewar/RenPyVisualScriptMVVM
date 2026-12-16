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
    private const double RouteHandleSpacing = 18;
    private const double RoutePortClearance = 28;
    private ManualRouteDrag? _routeDrag;

    private sealed record ManualRouteDrag(StoryEdgeRouter.Connection Connection, Point Exit, Point Entry,
        GraphRoutePoint[] Points, Point Origin, int First, int Last, bool? Horizontal)
    {
        public Edge Edge => Connection.Edge;
        public GraphRoutePoint[]? Preview { get; set; }
        public RouteDragOverlay? Overlay { get; set; }
        public Point ViewportOffset { get; set; }
    }

    private sealed class RouteDragOverlay : Control
    {
        private static readonly Pen Stroke = new(SelectedEdgeBrush, 2.8);
        private Geometry? _geometry;

        public void Update(Geometry geometry)
        {
            _geometry = geometry;
            InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            if (_geometry is not null)
                context.DrawGeometry(null, Stroke, _geometry);
        }
    }

    private GraphManualEdgeRoute? GetManualRoute(Edge edge) =>
        _manualEdgeRoutes.Count > 0 ? _manualEdgeRoutes.GetValueOrDefault(TransitionKey(edge)) : null;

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
            if (route?.Key is null || route.Waypoints is null || route.Waypoints.Length == 0 && !route.IsLocked ||
                route.Waypoints.Any(point =>
                point is null || !double.IsFinite(point.X) || !double.IsFinite(point.Y)))
                continue;
            var key = route.Key.TransitionId is null && known[route.Key].Count() == 1
                ? known[route.Key].First() : route.Key;
            _manualEdgeRoutes.TryAdd(key, route with { Key = key, Waypoints = route.Waypoints.ToArray() });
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
        var point = manual?.Waypoints.FirstOrDefault(waypoint =>
            Distance(new Point(waypoint.X, waypoint.Y), position) * _viewportScale <= 10);
        Add("Удалить путевую точку", unique && point is not null && manual?.IsLocked == false, () =>
            SetManualRoute(edge, manual!.Waypoints.Where(waypoint => waypoint != point).ToArray(), locked: false));
        Add(manual?.IsLocked == true ? "Снять фиксацию" : "Зафиксировать маршрут", unique, () =>
            SetManualRoute(edge, manual?.IsLocked == true ? manual.Waypoints : EditWaypoints(edge), manual?.IsLocked != true));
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
        BeginRegionEdit("Сбросить ручные маршруты");
        foreach (var key in keys)
            _manualEdgeRoutes.Remove(key);
        NotifyGraphChanged();
        RebuildChildren();
    }

    private bool SetManualRoute(Edge edge, GraphRoutePoint[] points, bool locked)
    {
        if (!CanAnnotateTransition(edge))
            return false;
        var key = TransitionKey(edge);
        var before = _manualEdgeRoutes.GetValueOrDefault(key);
        GraphManualEdgeRoute? route = locked || points.Length > 0 ? new GraphManualEdgeRoute(key, points, locked) : null;
        if (route is null && before is null || route is not null && before?.IsLocked == locked && before.Waypoints.SequenceEqual(points))
            return false;
        BeginRegionEdit(route is null ? "Сбросить ручной маршрут" : "Изменить ручной маршрут");
        if (route is null)
            _manualEdgeRoutes.Remove(key);
        else
            _manualEdgeRoutes[key] = route;
        NotifyGraphChanged();
        RebuildChildren();
        return true;
    }

    private StoryEdgeRouter.Connection RouteConnection(Edge edge) =>
        new(edge, _portLayout.Output(edge), _portLayout.Input(edge));

    private (Point Exit, Point Entry) RouteLeads(StoryEdgeRouter.Connection connection) =>
        StoryEdgeRouter.Leads(connection, _shownNodes.Concat(_sectionProxies.Values));

    private Point[] EditableChain(Edge edge, Point[] path)
    {
        var (exit, entry) = RouteLeads(RouteConnection(edge));
        exit = ProjectOnSegment(path[0], path[1], exit);
        entry = ProjectOnSegment(path[^2], path[^1], entry);
        if (path.Length == 2 && Distance(path[0], exit) > Distance(path[0], entry))
            exit = entry = path[0] + (Vector)(path[1] - path[0]) / 2;
        var points = new List<Point> { exit };
        for (var index = 1; index < path.Length - 1; index++)
            if (path[index] != points[^1] && (index < path.Length - 2 || path[index] != entry))
                points.Add(path[index]);
        points.Add(entry);
        return points.ToArray();
    }

    private GraphRoutePoint[] EditWaypoints(Edge edge)
    {
        if (!_routeCache.Paths.TryGetValue(edge, out var path))
            return [];
        if (GetManualRoute(edge) is { } manual &&
            manual.Waypoints.All(point => LocateOnRoute(path, ToWorldPoint(point)).Distance < .001))
            return manual.Waypoints;
        return EditableChain(edge, path).Skip(1).SkipLast(1).Select(ToRoutePoint).ToArray();
    }

    private static GraphRoutePoint ToRoutePoint(Point point) => new(point.X, point.Y);
    private static Point ToWorldPoint(GraphRoutePoint point) => new(point.X, point.Y);

    private void AddWaypoint(Edge edge, Point click)
    {
        if (!_routeCache.Paths.TryGetValue(edge, out var path))
            return;
        var chain = EditableChain(edge, path);
        var (point, distance, _) = LocateOnRoute(chain, click);
        if (point == chain[0] || point == chain[^1])
            return;
        var points = EditWaypoints(edge).ToList();
        if (points.Any(waypoint => Distance(ToWorldPoint(waypoint), point) < .001))
            return;
        var index = points.FindIndex(waypoint => LocateOnRoute(chain, ToWorldPoint(waypoint)).Along > distance);
        points.Insert(index < 0 ? points.Count : index, ToRoutePoint(point));
        SetManualRoute(edge, points.ToArray(), locked: false);
    }

    private static (Point Position, double Along, double Distance) LocateOnRoute(Point[] path, Point point)
    {
        var nearest = path[0];
        var best = double.PositiveInfinity;
        var along = 0d;
        var start = 0d;
        for (var index = 1; index < path.Length; index++)
        {
            var a = path[index - 1];
            var b = path[index];
            var candidate = ProjectOnSegment(a, b, point);
            var separation = Distance(candidate, point);
            if (separation < best)
                (nearest, best, along) = (candidate, separation, start + Distance(candidate, a));
            start += Distance(b, a);
        }
        return (nearest, along, best);
    }

    private static Point ProjectOnSegment(Point a, Point b, Point point) =>
        new(Math.Clamp(point.X, Math.Min(a.X, b.X), Math.Max(a.X, b.X)),
            Math.Clamp(point.Y, Math.Min(a.Y, b.Y), Math.Max(a.Y, b.Y)));

    private void DrawManualRouteControls()
    {
        if (_selectedEdge is not { } edge || _routeDrag is not null || HasSectionPort(edge) || _isViewportNavigating ||
            !_drawnEdges.TryGetValue(edge, out var path) || !CanAnnotateTransition(edge) || GetManualRoute(edge)?.IsLocked == true)
            return;
        var chain = EditableChain(edge, path);
        var points = chain.Select(ToRoutePoint).ToArray();
        var viewport = WorldViewport;
        var startPort = ToScreen(path[0]);
        var endPort = ToScreen(path[^1]);
        var occupied = new List<Point>();
        var segments = new List<(int Index, Point Center, double Length, bool Horizontal)>();
        for (var index = 1; index < chain.Length; index++)
        {
            var start = chain[index - 1];
            var end = chain[index];
            var horizontal = start.Y == end.Y;
            var axis = horizontal ? start.Y : start.X;
            var first = horizontal ? start.X : start.Y;
            var last = horizontal ? end.X : end.Y;
            var low = Math.Max(Math.Min(first, last), horizontal ? viewport.Left : viewport.Top);
            var high = Math.Min(Math.Max(first, last), horizontal ? viewport.Right : viewport.Bottom);
            if (low > high || axis < (horizontal ? viewport.Top : viewport.Left) ||
                              axis > (horizontal ? viewport.Bottom : viewport.Right))
                continue;
            var center = (low + high) / 2;
            segments.Add((index, horizontal ? new Point(center, axis) : new Point(axis, center), high - low, horizontal));
        }
        foreach (var segment in segments.Where(segment => segment.Length * _viewportScale >= 2 * RouteHandleSpacing)
                     .OrderByDescending(segment => segment.Length))
            DrawHandle(segment.Center, points, segment.Index - 1, segment.Index, segment.Horizontal);

        if (occupied.Count == 0 && segments.Count > 0)
        {
            var longest = segments.OrderByDescending(segment => ClearsPorts(ToScreen(segment.Center)))
                .ThenByDescending(segment => segment.Length).First();
            DrawHandle(longest.Center, points, longest.Index - 1, longest.Index, longest.Horizontal, allowNearPort: true);
        }

        if (GetManualRoute(edge) is { } manual)
        {
            for (var index = 0; index < manual.Waypoints.Length; index++)
            {
                var point = ToWorldPoint(manual.Waypoints[index]);
                if (LocateOnRoute(path, point).Distance < .001)
                    DrawHandle(point, manual.Waypoints, index, index, null);
            }
        }

        bool ClearsPorts(Point screen) =>
            Distance(screen, startPort) >= RoutePortClearance && Distance(screen, endPort) >= RoutePortClearance;

        void DrawHandle(Point world, GraphRoutePoint[] anchors, int first, int last, bool? horizontal, bool allowNearPort = false)
        {
            var center = ToScreen(world);
            if (!_viewportScreenRect.Inflate(10).Contains(center) ||
                occupied.Any(other => Distance(center, other) < RouteHandleSpacing) ||
                !allowNearPort && !ClearsPorts(center))
                return;
            occupied.Add(center);
            var handle = new Rectangle
            {
                Width = horizontal is null ? 10 : 9, Height = horizontal is null ? 10 : 9,
                Fill = RouteHandleFill, Stroke = SelectedEdgeBrush, StrokeThickness = 1.5,
                RadiusX = horizontal is null ? 5 : 0, RadiusY = horizontal is null ? 5 : 0
            };
            ToolTip.SetTip(handle, horizontal is null ? "Путевая точка. ПКМ открывает команды маршрута."
                : "Перетащите ручку перпендикулярно сегменту.");
            handle.ContextRequested += (_, e) =>
            {
                ShowEdgeContextMenu(edge, world);
                e.Handled = true;
            };
            handle.PointerPressed += (_, e) =>
            {
                if (e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed ||
                    _gesturePointer is not null)
                    return;
                Focus();
                var connection = RouteConnection(edge);
                var (exit, entry) = RouteLeads(connection);
                var screen = e.GetPosition(this);
                _routeDrag = new ManualRouteDrag(connection, exit, entry, anchors, ToWorld(screen), first, last, horizontal);
                TrackPointer(e.Pointer, MouseButton.Left, screen);
                RenderFrame();
                e.Handled = true;
            };
            Place(handle, center.X - handle.Width / 2, center.Y - handle.Height / 2);
        }
    }

    private void DrawManualRoutePreview()
    {
        if (_routeDrag is not { } drag)
            return;
        drag.Overlay = new RouteDragOverlay
        {
            Width = _viewportScreenRect.Width, Height = _viewportScreenRect.Height, IsHitTestVisible = false
        };
        drag.ViewportOffset = _viewportOffset;
        UpdateRouteOverlay(drag);
        Children.Add(drag.Overlay);
    }

    private void UpdateRouteOverlay(ManualRouteDrag drag)
    {
        var path = drag.Preview is { } preview
            ? StoryEdgeRouter.PreviewManual(drag.Connection, drag.Exit, drag.Entry, preview)
            : _routeCache.Paths.GetValueOrDefault(drag.Edge);
        if (path is not null && drag.Overlay is { } overlay)
            overlay.Update(CreateRoundedPathGeometry(path.Select(ToScreen).ToList(),
                Math.Min(10, StoryEdgeRouter.ObstaclePadding * _viewportScale)));
    }

    private void UpdateManualRouteDrag(Point world)
    {
        var drag = _routeDrag!;
        var dx = drag.Horizontal == true ? 0 : world.X - drag.Origin.X;
        var dy = drag.Horizontal == false ? 0 : world.Y - drag.Origin.Y;
        var next = dx == 0 && dy == 0 ? null : drag.Points.Select((point, index) => index < drag.First || index > drag.Last
            ? point : new GraphRoutePoint(point.X + dx, point.Y + dy)).ToArray();
        drag.Preview = next;
        if (drag.ViewportOffset != _viewportOffset)
            RenderFrame();
        else
            UpdateRouteOverlay(drag);
    }

    private void FinishManualRouteDrag()
    {
        var drag = _routeDrag;
        _routeDrag = null;
        if (drag?.Preview is { } preview)
        {
            var path = StoryEdgeRouter.PreviewManual(drag.Connection, drag.Exit, drag.Entry, preview);
            var retained = preview.Distinct().Where(point =>
                LocateOnRoute(path, ToWorldPoint(point)).Distance < .001 && ToWorldPoint(point) != drag.Exit &&
                ToWorldPoint(point) != drag.Entry).ToArray();
            if (SetManualRoute(drag.Edge, retained, locked: false))
                return;
        }
        RenderFrame();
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
