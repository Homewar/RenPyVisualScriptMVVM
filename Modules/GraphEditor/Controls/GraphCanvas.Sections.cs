using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;

public partial class GraphCanvas
{
    internal event Action<Rect>? SectionDrawn;
    internal event Action? SectionToolCompleted;
    internal event Action<GraphFileRegion, bool>? SectionFoldChanged;
    private readonly HashSet<Guid> _foldedSections = new();
    private readonly Dictionary<Guid, Node> _sectionProxies = new();
    private readonly Dictionary<Edge, (Node? Start, Node? End)> _sectionEdges = new();
    private readonly Dictionary<(Edge Edge, bool Incoming), StoryPortLayout.Port> _sectionPorts = new();
    private Point? _sectionDrawStart;
    private Rect? _sectionDrawBounds;
    internal bool SectionTool { get; set; }

    internal void LoadFoldedSections(IEnumerable<Guid> ids)
    {
        _foldedSections.Clear();
        _foldedSections.UnionWith(ids);
    }

    private bool IsFolded(GraphFileRegion region) => _foldedSections.Contains(region.SectionId);
    private Rect DisplayRegionBounds(GraphFileRegion region) => IsFolded(region)
        ? new Rect(region.X, region.Y, region.Width, 52) : RegionBounds(region);

    private void ToggleSection(GraphFileRegion region)
    {
        var folded = !IsFolded(region);
        if (!folded)
        {
            var cards = Nodes.Where(node => node.AssignedSection == region.SectionId).ToArray();
            var others = Regions.Where(item => item != region && !item.Hidden).Select(DisplayRegionBounds)
                .Concat(Nodes.Where(node => node.AssignedSection != region.SectionId && _shownNodes.Contains(node))
                    .Select(node => node.Bounds)).ToArray();
            var offset = StoryGeometry.NearestOffset([RegionBounds(region)], others, 0);
            if (offset != default)
            {
                if (region.IsPositionLocked || cards.Any(node => node.IsPositionLocked))
                {
                    GeometryRejected?.Invoke("Освободите место для разворачивания закреплённой области.");
                    return;
                }
                SetRegionBounds(region, StoryGeometry.Move(RegionBounds(region), offset));
                foreach (var card in cards)
                    (card.X, card.Y) = (card.X + offset.X, card.Y + offset.Y);
            }
        }

        if (folded)
            _foldedSections.Add(region.SectionId);
        else
            _foldedSections.Remove(region.SectionId);
        RefreshStoryVisibility();
        if (_selectedNodes.Any(node => !_shownNodes.Contains(node)))
            ClearNodeSelection();
        if (_selectedEdge is { } selected && !_shownEdges.Contains(selected))
            _selectedEdge = null;
        RebuildChildren();
        SectionFoldChanged?.Invoke(region, folded);
    }

    private void ApplyFoldedVisibility()
    {
        _sectionEdges.Clear();
        _sectionPorts.Clear();
        var sections = Regions.Where(region => !region.Hidden && IsFolded(region)).ToDictionary(region => region.SectionId);
        foreach (var id in _sectionProxies.Keys.Where(id => !sections.ContainsKey(id)).ToArray())
            _sectionProxies.Remove(id);
        if (sections.Count == 0)
            return;

        var proxies = new Dictionary<Node, Node>();
        foreach (var (id, region) in sections)
        {
            if (!IsStoryRegionShown(region))
            {
                _sectionProxies.Remove(id);
                continue;
            }
            if (!_sectionProxies.TryGetValue(id, out var proxy))
                _sectionProxies.Add(id, proxy = new Node { NodeId = id });
            var bounds = DisplayRegionBounds(region);
            (proxy.X, proxy.Y, proxy.Size) = (bounds.Center.X, bounds.Center.Y, bounds.Size);
        }
        foreach (var node in _shownNodes)
            if (node.AssignedSection is { } id && _sectionProxies.TryGetValue(id, out var proxy))
                proxies.Add(node, proxy);

        foreach (var edge in _shownEdges)
        {
            var start = proxies.GetValueOrDefault(edge.DisplayStart);
            var end = proxies.GetValueOrDefault(edge.End);
            if (start is not null || end is not null)
                _sectionEdges.Add(edge, (start, end));
        }
        _shownEdges = _shownEdges.Where(edge => !_sectionEdges.TryGetValue(edge, out var ends) || ends.Start != ends.End).ToArray();
        _shownNodes.ExceptWith(proxies.Keys);

        foreach (var incoming in new[] { false, true })
        {
            var groups = _shownEdges.Where(_sectionEdges.ContainsKey)
                .GroupBy(edge => incoming ? _sectionEdges[edge].End : _sectionEdges[edge].Start);
            foreach (var group in groups)
            {
                if (group.Key is not { } proxy)
                    continue;
                var edges = group.ToArray();
                for (var index = 0; index < edges.Length; index++)
                {
                    var point = new Point(incoming ? proxy.Bounds.Left : proxy.Bounds.Right,
                        proxy.Bounds.Top + 25 + 23d * (index + 1) / (edges.Length + 1));
                    _sectionPorts.Add((edges[index], incoming), new StoryPortLayout.Port(proxy, incoming, point, index, edges[index], null));
                }
            }
        }
    }

    private bool HasSectionPort(Edge edge) => _sectionEdges.ContainsKey(edge);
    private StoryPortLayout.Port DisplayOutput(Edge edge) =>
        _sectionPorts.TryGetValue((edge, false), out var port) ? port : _portLayout.Output(edge);
    private StoryPortLayout.Port DisplayInput(Edge edge) =>
        _sectionPorts.TryGetValue((edge, true), out var port) ? port : _portLayout.Input(edge);

    private void DrawSectionPorts()
    {
        foreach (var port in _sectionPorts.Values.Where(port => _drawnEdges.ContainsKey(port.Edge!)))
        {
            var point = ToScreen(port.Center);
            if (!_viewportScreenRect.Contains(point))
                continue;
            var marker = new Avalonia.Controls.Shapes.Ellipse
            {
                Width = 7, Height = 7, Stroke = Brushes.White, StrokeThickness = 1,
                Fill = GetEdgeBrush(port.Edge!)
            };
            ToolTip.SetTip(marker, GetTransitionCaption(port.Edge!));
            Place(marker, point.X - 3.5, point.Y - 3.5);
        }
    }

    private void UpdateSectionDrawing(Point point)
    {
        _sectionDrawBounds = new Rect(_sectionDrawStart!.Value, point).Normalize();
        RenderFrame();
    }

    private void FinishSectionDrawing(bool accept)
    {
        var bounds = _sectionDrawBounds;
        _sectionDrawStart = null;
        _sectionDrawBounds = null;
        SectionTool = false;
        SectionToolCompleted?.Invoke();
        if (accept && bounds is { } frame && frame.Width >= StoryGeometry.MinimumWidth && frame.Height >= StoryGeometry.MinimumHeight)
            SectionDrawn?.Invoke(frame);
        else if (accept)
            GeometryRejected?.Invoke("Нарисуйте область размером не менее 250 × 150 единиц графа.");
    }

    internal Node[] WithSectionChildren(IEnumerable<Node> selection)
    {
        var selected = selection.ToHashSet();
        var labels = selected.Where(node => node.IsLabel).Select(node => node.NodeId).ToHashSet();
        selected.UnionWith(Nodes.Where(node => node.SemanticNode?.EnclosingLabel is { } owner && labels.Contains(owner.Id)));
        selected.UnionWith(Edges.Where(edge => edge.End.IsMenuConnector && selected.Contains(edge.Start) &&
            edge.End.AssignedSection == edge.Start.AssignedSection).Select(edge => edge.End).ToArray());
        return selected.ToArray();
    }

    internal GeometryPlan? PlanSectionPlacement(GraphFileRegion target, IReadOnlyCollection<Node> members,
        IReadOnlySet<GraphFileRegion>? removed, out string? error)
    {
        var moving = members.Where(node => node.AssignedSection != target.SectionId).ToHashSet();
        var frame = RegionBounds(target);
        var cards = new Dictionary<Node, Rect>();
        var retained = Nodes.Where(node => !moving.Contains(node) && node.AssignedSection == target.SectionId).ToArray();
        if (moving.Count > 0)
        {
            var cluster = moving.Select(node => node.Bounds).Aggregate((a, b) => a.Union(b));
            var delta = frame.Contains(cluster) ? default : new Point(frame.Left + 20, frame.Top + 36) - cluster.TopLeft;
            var obstacles = Nodes.Where(node => !moving.Contains(node)).Select(node => node.Bounds).ToArray();
            delta += StoryGeometry.NearestOffset(moving.Select(node => StoryGeometry.Move(node.Bounds, delta)).ToArray(),
                obstacles, StoryGeometry.NodeGap);
            if (delta != default && moving.Any(node => node.IsPositionLocked))
            {
                error = "Перемещение требует сдвинуть закреплённый узел.";
                return null;
            }
            foreach (var node in moving)
                cards[node] = StoryGeometry.Move(node.Bounds, delta);
        }
        var next = StoryGeometry.ContentBounds(frame, RegionMinimum(target),
            retained.Select(node => node.Bounds).Concat(cards.Values), keepExisting: true);
        return PlanSections(cards, new() { [target] = next }, StoryGeometry.Axis.From(Growth(frame, next)), out error, removed, moving);
    }

    private GeometryPlan? PlanSectionDrop(GraphFileRegion target, Node[] members, Vector delta, out string? error)
    {
        if (target.Missing || members.Any(node => node.IsPositionLocked))
        {
            error = target.Missing ? "Сначала восстановите файл области назначения." : "В группе есть закреплённые узлы.";
            return null;
        }

        var moving = members.ToHashSet();
        var sourceSections = moving.Where(node => node.AssignedSection is { } section && section != target.SectionId)
            .Select(node => node.AssignedSection!.Value).ToHashSet();
        var obstacles = Nodes.Where(node => !moving.Contains(node)).Select(node => node.Bounds).ToArray();
        var preferred = members.ToDictionary(node => node, node => StoryGeometry.Move(node.Bounds, delta));
        var frame = RegionBounds(target);
        var content = StoryGeometry.ContentArea(frame);
        if (Place(content) is { } inside)
            return PlanSections(inside, new() { [target] = frame }, StoryGeometry.Axis.From(delta), out error, relocating: moving);
        if (target.IsPositionLocked)
        {
            error = "В закреплённой области недостаточно места для этих узлов.";
            return null;
        }

        var cluster = preferred.Values.Aggregate((first, second) => first.Union(second));
        var left = obstacles.Select(rect => rect.Left).Append(content.Left).Min() - StoryGeometry.NodeGap - cluster.Width;
        var right = obstacles.Select(rect => rect.Right).Append(content.Right).Max() + StoryGeometry.NodeGap + cluster.Width;
        var top = obstacles.Select(rect => rect.Top).Append(content.Top).Min() - StoryGeometry.NodeGap - cluster.Height;
        var bottom = obstacles.Select(rect => rect.Bottom).Append(content.Bottom).Max() + StoryGeometry.NodeGap + cluster.Height;
        Rect[] sides =
        [
            new Rect(content.TopLeft, new Point(content.Right, bottom)),
            new Rect(content.TopLeft, new Point(right, content.Bottom)),
            new Rect(new Point(left, content.Top), content.BottomRight),
            new Rect(new Point(content.Left, top), content.BottomRight)
        ];
        Rect[] corners =
        [
            new Rect(content.TopLeft, new Point(right, bottom)),
            new Rect(new Point(left, content.Top), new Point(content.Right, bottom)),
            new Rect(new Point(content.Left, top), new Point(right, content.Bottom)),
            new Rect(new Point(left, top), content.BottomRight)
        ];
        error = "Не удалось разместить узлы внутри области назначения.";
        GeometryPlan? best = null;
        foreach (var areas in new[] { sides, corners })
        {
            var candidates = areas.Select(Place).OfType<Dictionary<Node, Rect>>().Select(cards =>
                (Cards: cards, Bounds: StoryGeometry.ContentBounds(frame, RegionMinimum(target), cards.Values, keepExisting: true)))
                .OrderBy(item => item.Bounds.Width * item.Bounds.Height);
            foreach (var (cards, bounds) in candidates)
            {
                var axis = StoryGeometry.Axis.From(Growth(frame, bounds));
                if (PlanSections(cards, new() { [target] = bounds }, axis, out error,
                        relocating: moving, protectedSections: sourceSections) is not { } plan)
                    continue;
                if (plan.Sections.Count == 1)
                    return plan;
                if (best is null || plan.Sections.Count < best.Sections.Count)
                    best = plan;
            }
        }
        if (best is not null)
            error = null;
        return best;

        Dictionary<Node, Rect>? Place(Rect area) =>
            StoryGeometry.TryPlaceInside(preferred.Values, obstacles, area, out var adjustment)
                ? preferred.ToDictionary(item => item.Key, item => StoryGeometry.Move(item.Value, adjustment)) : null;
    }

    internal bool ApplySectionPlacement(GraphFileRegion target, Node[] members, GraphFileRegion? removed = null,
        GeometryPlan? plan = null)
    {
        string? error = null;
        plan ??= PlanSectionPlacement(target, members, removed is null ? null : new HashSet<GraphFileRegion> { removed }, out error);
        if (plan is null)
        {
            if (error is not null)
                GeometryRejected?.Invoke(error);
            return false;
        }
        BeginRegionEdit("Переместить узлы в другую область");
        if (!Regions.Contains(target))
            Regions.Add(target);
        foreach (var node in members)
        {
            if (!node.IsLinkConnector)
                node.TargetDocumentId = target.DocumentId;
            node.SectionId = target.SectionId;
        }
        if (removed is not null)
            Regions.Remove(removed);
        return CommitGeometry(plan, null);
    }

    internal void RebindDraftSection(GraphFileRegion source, GraphFileRegion target, IEnumerable<Node> members)
    {
        BeginRegionEdit("Сменить файл области");
        Regions[Regions.IndexOf(source)] = target;
        foreach (var node in members.Where(node => !node.IsLinkConnector))
            node.TargetDocumentId = target.DocumentId;
        NotifyGraphChanged();
        RebuildChildren();
    }

    internal void ShowHiddenSection(GraphFileRegion section)
    {
        BeginRegionEdit("Показать скрытую область");
        section.Hidden = false;
        foreach (var node in Nodes.Where(node => !node.IsLinkConnector && node.SectionId == section.SectionId))
            node.TargetDocumentId = section.DocumentId;
        NotifyGraphChanged();
        RebuildChildren();
    }
}
