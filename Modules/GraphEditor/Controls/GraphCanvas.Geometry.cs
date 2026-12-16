using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;

public partial class GraphCanvas
{
    internal sealed record GeometryPlan(Dictionary<Node, Rect> Cards, Dictionary<GraphFileRegion, Rect> Sections,
        GraphFileRegion? NewSection = null, Node[]? NewMembers = null, Size? ManualMinimum = null);

    private GeometryPlan? _geometryPreview;
    private string? _geometryError;
    private Node[] _draggedCards = [];
    private GraphFileRegion? _splitSection;
    private GraphFileRegion? _dropSection;
    private Node[]? _dropMembers;
    private Rect[] _dragTransitCards = [];
    private KeyModifiers _geometryModifiers;
    private const double GeometryAnimationMs = 130;
    private readonly DispatcherTimer _geometryTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly Dictionary<object, Vector> _geometryOffsets = new();
    private long _geometryStarted;
    private static readonly IBrush GeometryPreviewStroke = Brush.Parse("#78ADEC");
    private static readonly IBrush GeometryPreviewFill = Brush.Parse("#2878ADEC");

    internal bool IsGeometryGesture => _draggingNode is not null || _dragRegion is not null || _routeDrag is not null ||
        _sectionDrawStart is not null || _dragGroup is not null || _wirePort is not null && _gesturePointer is not null;
    internal event Action<string>? GeometryRejected;
    internal event Action? GeometryChanged;

    private static Size RegionMinimum(GraphFileRegion region) => new(
        double.IsFinite(region.MinimumWidth) ? Math.Max(StoryGeometry.MinimumWidth, region.MinimumWidth) : StoryGeometry.MinimumWidth,
        double.IsFinite(region.MinimumHeight) ? Math.Max(StoryGeometry.MinimumHeight, region.MinimumHeight) : StoryGeometry.MinimumHeight);

    internal static Rect FitRegionContent(GraphFileRegion region, IEnumerable<Node> nodes, bool keepExisting) =>
        StoryGeometry.ContentBounds(RegionBounds(region), RegionMinimum(region), nodes.Select(GetNodeRect), keepExisting);

    internal void PlaceInSeparateSection(GraphFileRegion parent, Node node, IEnumerable<Node> placed)
    {
        var section = new GraphFileRegion { DocumentId = parent.DocumentId, Path = parent.Path, Color = parent.Color };
        var bounds = StoryGeometry.ContentBounds(node.Bounds, RegionMinimum(section), [node.Bounds], keepExisting: false);
        var obstacles = Regions.Where(region => !region.Hidden).Select(RegionBounds)
            .Concat(placed.Select(GetNodeRect)).ToArray();
        var delta = StoryGeometry.NearestOffset([bounds], obstacles, StoryGeometry.NodeGap);
        (node.X, node.Y, node.SectionId) = (node.X + delta.X, node.Y + delta.Y, section.SectionId);
        SetRegionBounds(section, StoryGeometry.Move(bounds, delta));
        Regions.Add(section);
    }

    private void PreviewNodeDrag(Point world)
    {
        _dropSection = null;
        _dragTransitCards = [];
        var target = new Point(world.X - _dragOffset.X, world.Y - _dragOffset.Y);
        if (SnapToGrid)
            target = new Point(Math.Round(target.X / GridSpacing) * GridSpacing, Math.Round(target.Y / GridSpacing) * GridSpacing);
        var delta = SnapDragToItems((Vector)(target - _draggingNode!.Position));
        var cards = _draggedCards.ToDictionary(node => node, node => StoryGeometry.Move(node.Bounds, delta));
        if (_draggedCards.Any(IsFixedForArrangement))
            SetGeometryPreview(null, "В выделении есть закреплённые узлы.");
        else if (_geometryModifiers.HasFlag(KeyModifiers.Alt))
            PreviewSplit(cards);
        else if (_draggedCards.Length == 1 && !_draggingNode.IsLinkConnector &&
                 DropDestination(world, target, _draggingNode.AssignedSection) is { } destination)
        {
            _dropSection = destination;
            _dropMembers ??= WithSectionChildren(_draggedCards);
            var plan = PlanSectionDrop(destination, _dropMembers, delta, out var error);
            SetGeometryPreview(plan, error);
        }
        else if (ShowFileFrames && FindDragSection(_draggingNode) is { } source &&
                 !DisplayRegionBounds(source).Contains(world) && !DisplayRegionBounds(source).Contains(target))
        {
            _dragTransitCards = cards.Values.ToArray();
            SetGeometryPreview(null, "Отпустите узел внутри области назначения.");
        }
        else
            PreviewPlacement(cards, StoryGeometry.Axis.From(delta), _geometryModifiers.HasFlag(KeyModifiers.Control));
    }

    private GraphFileRegion? DropDestination(Point pointer, Point cardCenter, Guid? source)
    {
        var hovered = RegionAt(pointer);
        if (hovered is not null && hovered.SectionId != source)
            return hovered;
        hovered = RegionAt(cardCenter);
        return hovered is not null && hovered.SectionId != source ? hovered : null;
    }

    private GraphFileRegion? FindDragSection(Node node) => Regions.Find(region =>
        region.SectionId == node.AssignedSection && !region.Hidden);

    private bool KeepDraggedCardsInside(Dictionary<Node, Rect> cards, IReadOnlyCollection<Rect> obstacles)
    {
        var minX = double.NegativeInfinity;
        var maxX = double.PositiveInfinity;
        var minY = double.NegativeInfinity;
        var maxY = double.PositiveInfinity;
        foreach (var (node, bounds) in cards)
        {
            if (FindDragSection(node) is not { } region)
                continue;
            var area = StoryGeometry.ContentArea(RegionBounds(region));
            minX = Math.Max(minX, area.Left - bounds.Left);
            maxX = Math.Min(maxX, area.Right - bounds.Right);
            minY = Math.Max(minY, area.Top - bounds.Top);
            maxY = Math.Min(maxY, area.Bottom - bounds.Bottom);
        }
        if (!double.IsFinite(minX))
        {
            var shift = StoryGeometry.NearestOffset(cards.Values, obstacles, StoryGeometry.NodeGap);
            OffsetCards(cards, shift);
            return true;
        }
        if (minX > maxX || minY > maxY)
            return false;
        var cluster = cards.Values.Aggregate((first, second) => first.Union(second));
        var available = new Rect(cluster.TopLeft + new Vector(minX, minY), cluster.BottomRight + new Vector(maxX, maxY));
        if (!StoryGeometry.TryPlaceInside(cards.Values, obstacles, available, out var adjustment))
            return false;
        OffsetCards(cards, adjustment);
        return true;
    }

    private static void OffsetCards(Dictionary<Node, Rect> cards, Vector adjustment)
    {
        if (adjustment == default)
            return;
        foreach (var node in cards.Keys.ToArray())
            cards[node] = StoryGeometry.Move(cards[node], adjustment);
    }

    private GeometryPlan? PlanPlacement(Dictionary<Node, Rect> cards, StoryGeometry.Axis axis, bool push, out string? error,
        bool keepWithinSections = false)
    {
        var movingGroup = cards.ToArray();
        var obstacles = Nodes.Where(node => !cards.ContainsKey(node)).ToDictionary(node => node, node => node.Bounds);
        if (keepWithinSections && !KeepDraggedCardsInside(cards, push ? [] : obstacles.Values))
        {
            error = "В текущих областях нет свободного места для перемещения.";
            return null;
        }
        if (push)
        {
            if (!StoryGeometry.TryPush(obstacles, cards, IsFixedForArrangement, axis, StoryGeometry.NodeGap,
                    out var shifted, out var blocker))
            {
                error = $"Смещение остановлено закреплённым узлом «{blocker!.Title}».";
                return null;
            }
            foreach (var (node, bounds) in shifted)
                cards.Add(node, bounds);
        }
        else if (!keepWithinSections)
        {
            var delta = StoryGeometry.NearestOffset(cards.Values, obstacles.Values, StoryGeometry.NodeGap);
            OffsetCards(cards, delta);
        }

        var sections = new Dictionary<GraphFileRegion, Rect>();
        var childrenBySection = Nodes.Concat(movingGroup.Select(item => item.Key).Except(Nodes))
            .ToLookup(node => node.AssignedSection);
        var owners = cards.Keys.Select(node => node.AssignedSection).ToHashSet();
        foreach (var region in Regions.Where(region => !region.Hidden && owners.Contains(region.SectionId)))
        {
            var original = RegionBounds(region);
            if (keepWithinSections)
            {
                var area = StoryGeometry.ContentArea(original).Inflate(.000001);
                if (childrenBySection[region.SectionId].Any(node => cards.TryGetValue(node, out var bounds) &&
                    !area.Contains(bounds) && bounds != node.Bounds))
                {
                    error = "Перемещение вывело бы узлы за пределы текущей области.";
                    return null;
                }
                continue;
            }
            var next = StoryGeometry.ContentBounds(original, RegionMinimum(region),
                childrenBySection[region.SectionId].Select(node => cards.GetValueOrDefault(node, node.Bounds)), keepExisting: true);
            if (next != original)
                sections.Add(region, next);
        }
        var growth = sections.Select(pair => Growth(RegionBounds(pair.Key), pair.Value))
            .OrderByDescending(delta => Math.Max(Math.Abs(delta.X), Math.Abs(delta.Y))).FirstOrDefault();
        var protectedSections = movingGroup.Length > 1
            ? movingGroup.Select(item => item.Key.AssignedSection).OfType<Guid>().ToHashSet() : null;
        var plan = PlanSections(cards, sections, growth == default ? axis : StoryGeometry.Axis.From(growth), out error,
            protectedSections: protectedSections);
        if (plan is null || movingGroup.Length < 2)
            return plan;
        var first = movingGroup[0];
        var translation = cards[first.Key].Position - first.Value.Position;
        if (movingGroup.Any(item => ((Vector)(cards[item.Key].Position - item.Value.Position - translation)).Length > .000001))
        {
            error = "Это положение изменило бы расстояния между узлами выделения.";
            return null;
        }
        return plan;
    }

    private void PreviewPlacement(Dictionary<Node, Rect> cards, StoryGeometry.Axis axis, bool push)
    {
        var plan = PlanPlacement(cards, axis, push, out var error, keepWithinSections: ShowFileFrames && cards.Count == 1);
        SetGeometryPreview(plan, error);
    }

    private void PreviewSplit(Dictionary<Node, Rect> cards)
    {
        var ids = cards.Keys.Select(node => node.TargetDocumentId).Distinct().ToArray();
        var source = ids.Length == 1 && ids[0] is { } document
            ? Regions.FirstOrDefault(region => region.DocumentId == document && !region.Hidden && !region.Missing)
            : null;
        if (source is null || cards.Keys.Any(node => node.SourceDocumentId.HasValue && node.SourceDocumentId != node.TargetDocumentId))
        {
            SetGeometryPreview(null, "Отдельную область можно создать для узлов одного файла.");
            return;
        }
        _splitSection ??= new GraphFileRegion { DocumentId = source.DocumentId, Path = source.Path, Color = source.Color,
            PendingCreate = source.PendingCreate,
            PendingRenameTo = source.PendingRenameTo };
        var region = _splitSection;
        var childBounds = cards.Values.Aggregate((left, right) => left.Union(right));
        var anchor = new Rect(childBounds.Position, default(Size));
        var bounds = StoryGeometry.ContentBounds(anchor, RegionMinimum(region), cards.Values, keepExisting: false);
        var obstacles = Regions.Where(item => !item.Hidden).Select(RegionBounds)
            .Concat(Nodes.Where(node => !cards.ContainsKey(node)).Select(node => node.Bounds)).ToArray();
        var delta = StoryGeometry.NearestOffset([bounds], obstacles, StoryGeometry.NodeGap);
        foreach (var node in cards.Keys.ToArray())
            cards[node] = StoryGeometry.Move(cards[node], delta);
        SetGeometryPreview(new GeometryPlan(cards, new() { [region] = StoryGeometry.Move(bounds, delta) }, region, cards.Keys.ToArray()), null);
    }

    private GeometryPlan? PlanSections(Dictionary<Node, Rect> cards, Dictionary<GraphFileRegion, Rect> sections,
        StoryGeometry.Axis axis, out string? error, IReadOnlySet<GraphFileRegion>? removed = null,
        IReadOnlySet<Node>? relocating = null, IReadOnlySet<Guid>? protectedSections = null)
    {
        error = null;
        var growing = sections.Where(pair => !Regions.Contains(pair.Key) || !RegionBounds(pair.Key).Contains(pair.Value)).ToDictionary();
        if (sections.FirstOrDefault(pair => pair.Key.IsPositionLocked && RegionBounds(pair.Key) != pair.Value).Key is { } locked)
        {
            error = $"Область «{locked.Path}» закреплена.";
            return null;
        }
        if (growing.Any(pair => sections.Any(other => other.Key != pair.Key && StoryGeometry.Overlaps(pair.Value, other.Value, 0))))
        {
            error = "Выбранное положение приводит к пересечению изменяемых областей.";
            return null;
        }
        if (growing.Count > 0)
        {
            var pinnedSections = Nodes.Where(node => node.IsPositionLocked && relocating?.Contains(node) != true)
                .Select(node => node.AssignedSection).ToHashSet();
            var obstacles = Regions.Where(region => removed?.Contains(region) != true && !region.Hidden && !sections.ContainsKey(region))
                .ToDictionary(region => region, RegionBounds);
            if (!StoryGeometry.TryPush(obstacles, growing, region => region.IsPositionLocked ||
                    pinnedSections.Contains(region.SectionId) || protectedSections?.Contains(region.SectionId) == true, axis, 0,
                    out var shifted, out var blocker))
            {
                error = protectedSections?.Contains(blocker!.SectionId) == true
                    ? $"Расширение затронет исходную область «{blocker.Path}»."
                    : $"Смещение остановлено закреплённой областью «{blocker!.Path}».";
                return null;
            }
            foreach (var (region, bounds) in shifted)
            {
                sections.Add(region, bounds);
                MoveChildren(region, bounds.Position - RegionBounds(region).Position, cards, relocating);
            }
        }

        if (sections.Any(pair => sections.Any(other => other.Key != pair.Key &&
            StoryGeometry.Overlaps(pair.Value, other.Value, 0) &&
            !StoryGeometry.Overlaps(RegionBounds(pair.Key), RegionBounds(other.Key), 0))))
        {
            error = "Цепное смещение приводит к пересечению файловых областей.";
            return null;
        }

        var allCards = Nodes.Concat(cards.Keys.Except(Nodes)).ToArray();
        foreach (var (node, bounds) in cards)
        {
            var impact = allCards.FirstOrDefault(other => other != node &&
                StoryGeometry.Overlaps(bounds, cards.GetValueOrDefault(other, other.Bounds), StoryGeometry.NodeGap) &&
                ((Vector)(bounds.Position - node.Bounds.Position -
                 (cards.GetValueOrDefault(other, other.Bounds).Position - other.Bounds.Position))).Length > .000001);
            if (impact is null)
                continue;
            error = $"Размещение пересекает узел «{impact.Title}».";
            return null;
        }
        return new GeometryPlan(cards, sections);
    }

    private void MoveChildren(GraphFileRegion region, Vector delta, Dictionary<Node, Rect> cards, IReadOnlySet<Node>? excluded = null)
    {
        if (delta == default)
            return;
        foreach (var node in Nodes.Where(node => node.AssignedSection == region.SectionId && excluded?.Contains(node) != true))
            cards[node] = StoryGeometry.Move(cards.GetValueOrDefault(node, node.Bounds), delta);
    }

    private static Vector Growth(Rect before, Rect after)
    {
        static double Dominant(double negative, double positive) => positive >= negative ? positive : -negative;
        return new Vector(Dominant(Math.Max(0, before.Left - after.Left), Math.Max(0, after.Right - before.Right)),
            Dominant(Math.Max(0, before.Top - after.Top), Math.Max(0, after.Bottom - before.Bottom)));
    }

    private void SetGeometryPreview(GeometryPlan? plan, string? error)
    {
        _geometryPreview = plan;
        _geometryError = error;
        RenderFrame();
    }

    private void DrawGeometryPreview()
    {
        var frames = _geometryPreview is { } preview ? preview.Sections.Values.Concat(preview.Cards.Values) :
            _sectionDrawBounds is { } section ? [section] : _dragTransitCards;
        foreach (var bounds in frames)
        {
            if (!bounds.Intersects(WorldViewport))
                continue;
            var origin = ToScreen(bounds.TopLeft);
            Place(new Rectangle
            {
                Width = bounds.Width * _viewportScale, Height = bounds.Height * _viewportScale,
                Stroke = GeometryPreviewStroke, Fill = GeometryPreviewFill, StrokeThickness = 1.5,
                IsHitTestVisible = false
            }, origin.X, origin.Y);
        }
    }

    private bool CommitGeometry(GeometryPlan? plan, string? error, GraphFileRegion? resized = null, string? title = null)
    {
        if (plan is null)
        {
            if (error is not null)
                GeometryRejected?.Invoke(error);
            return false;
        }
        BeginRegionEdit(title ?? (plan.NewSection is not null ? "Создать секцию и переместить карточки" :
            plan.ManualMinimum is not null ? "Изменить размер области" :
            _dragRegion is not null ? "Переместить область" : "Переместить карточки"));
        StopGeometryAnimation();
        if (plan.NewSection is { } added)
        {
            Regions.Add(added);
            foreach (var node in plan.NewMembers!)
                node.SectionId = added.SectionId;
        }
        foreach (var (node, bounds) in plan.Cards)
        {
            RememberVisualOffset(node, node.Bounds.Position - bounds.Position);
            (node.X, node.Y) = (bounds.Center.X, bounds.Center.Y);
        }
        foreach (var (region, bounds) in plan.Sections)
        {
            if (region != plan.NewSection)
                RememberVisualOffset(region, RegionBounds(region).Position - bounds.Position);
            SetRegionBounds(region, bounds);
        }
        if (plan.ManualMinimum is { } minimum && (resized ?? _dragRegion) is { } sized)
            (sized.MinimumWidth, sized.MinimumHeight) = (minimum.Width, minimum.Height);

        _geometryStarted = Stopwatch.GetTimestamp();
        if (_geometryOffsets.Count > 0)
            _geometryTimer.Start();
        NotifyGraphChanged();
        InvalidateGeometryRoutes();
        RebuildChildren();
        return true;
    }

    private void RememberVisualOffset(object item, Vector offset)
    {
        if (offset != default)
            _geometryOffsets[item] = offset;
    }

    private Vector GeometryVisualOffset(object item)
    {
        if (!_geometryOffsets.TryGetValue(item, out var offset))
            return default;
        var remaining = Math.Max(0, 1 - Stopwatch.GetElapsedTime(_geometryStarted).TotalMilliseconds / GeometryAnimationMs);
        return offset * (remaining * remaining * _viewportScale);
    }

    private void TranslateGeometryChildren(object item, int first)
    {
        var offset = GeometryVisualOffset(item);
        if (offset == default)
            return;
        for (var i = first; i < Children.Count; i++)
            Children[i].RenderTransform = new TranslateTransform(offset.X, offset.Y);
    }

    private void StopGeometryAnimation()
    {
        _geometryTimer.Stop();
        _geometryOffsets.Clear();
    }

    private void InvalidateGeometryRoutes()
    {
        GeometryChanged?.Invoke();
    }

    private void ClearGeometryPreview()
    {
        _smartGuides = [];
        _geometryPreview = null;
        _geometryError = null;
        _draggedCards = [];
        _splitSection = null;
        _dropSection = null;
        _dropMembers = null;
        _dragTransitCards = [];
    }
}
