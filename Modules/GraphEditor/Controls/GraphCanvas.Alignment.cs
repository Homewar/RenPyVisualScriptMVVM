using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;

public partial class GraphCanvas
{
    internal enum Alignment { Left, Center, Right, Top, Middle, Bottom, Horizontal, Vertical }
    internal int SelectedCardCount => _selectedNodes.Count;
    internal bool SnapToItems { get; set; }
    internal bool ShowSmartGuides { get; set; } = true;
    internal readonly record struct SmartGuide(bool X, double Axis, Rect Neighbor, double Shift);
    private SmartGuide[] _smartGuides = [];

    internal void AlignSelection(Alignment alignment)
    {
        var cards = _selectedNodes.ToDictionary(node => node, node => node.Bounds);
        var distribute = alignment is Alignment.Horizontal or Alignment.Vertical;
        if (cards.Count < (distribute ? 3 : 2))
            return;
        var horizontal = alignment is Alignment.Left or Alignment.Center or Alignment.Right or Alignment.Horizontal;
        var bounds = cards.Values.Aggregate((a, b) => a.Union(b));
        if (distribute)
        {
            double Start(Rect box) => horizontal ? box.Left : box.Top;
            double Size(Rect box) => horizontal ? box.Width : box.Height;
            var ordered = cards.OrderBy(item => Start(item.Value)).ThenBy(item => item.Key.NodeId).ToArray();
            var space = (Size(bounds) - ordered.Sum(item => Size(item.Value))) / (ordered.Length - 1);
            if (space < StoryGeometry.NodeGap)
            {
                GeometryRejected?.Invoke("Недостаточно места для равных отступов между карточками.");
                return;
            }
            var cursor = Start(bounds);
            foreach (var (node, box) in ordered)
            {
                cards[node] = Move(box, cursor - Start(box));
                cursor += Size(box) + space;
            }
        }
        else
        {
            double Anchor(Rect box) => alignment switch
            {
                Alignment.Left => box.Left, Alignment.Center => box.Center.X, Alignment.Right => box.Right,
                Alignment.Top => box.Top, Alignment.Middle => box.Center.Y, _ => box.Bottom
            };
            foreach (var node in cards.Keys.ToArray())
                cards[node] = Move(cards[node], Anchor(bounds) - Anchor(cards[node]));
        }
        foreach (var node in cards.Keys.Where(node => cards[node] == node.Bounds).ToArray())
            cards.Remove(node);
        if (cards.Count == 0)
            return;
        if (cards.Keys.Any(IsFixedForArrangement))
        {
            GeometryRejected?.Invoke("Для точного размещения пришлось бы переместить закреплённый узел.");
            return;
        }
        var plan = PlanExactCardPlacement(cards, out var error);
        CommitGeometry(plan, error, title: distribute ? "Распределить карточки" : "Выровнять карточки");

        Rect Move(Rect box, double distance) =>
            StoryGeometry.Move(box, horizontal ? new Vector(distance, 0) : new Vector(0, distance));
    }

    private GeometryPlan? PlanExactCardPlacement(Dictionary<Node, Rect> cards, out string? error)
    {
        var sections = new Dictionary<GraphFileRegion, Rect>();
        var members = Nodes.ToLookup(node => node.AssignedSection);
        foreach (var region in Regions.Where(region => !region.Hidden && cards.Keys.Any(node => node.AssignedSection == region.SectionId)))
        {
            var frame = RegionBounds(region);
            var next = StoryGeometry.ContentBounds(frame, RegionMinimum(region),
                members[region.SectionId].Select(node => cards.GetValueOrDefault(node, node.Bounds)), keepExisting: true);
            if (next != frame)
                sections.Add(region, next);
        }
        var fixedSections = cards.Keys.Select(node => node.AssignedSection).OfType<Guid>().ToHashSet();
        var growth = sections.Select(pair => Growth(RegionBounds(pair.Key), pair.Value))
            .OrderByDescending(vector => vector.Length).FirstOrDefault();
        return PlanSections(cards, sections, StoryGeometry.Axis.From(growth), out error, protectedSections: fixedSections);
    }

    private Vector SnapDragToItems(Vector delta)
    {
        _smartGuides = [];
        if ((!SnapToItems && !ShowSmartGuides) || _draggedCards.Length == 0)
            return delta;
        var moving = _draggedCards.Select(node => StoryGeometry.Move(node.Bounds, delta)).Aggregate((a, b) => a.Union(b));
        var viewport = WorldViewport;
        var others = _shownNodes.Except(_draggedCards).Select(node => node.Bounds)
            .Where(box => box.Intersects(viewport));
        var (x, y) = FindNearestGuides(moving, others, _viewportScale, SnapToItems);
        _smartGuides = new[] { x, y }.OfType<SmartGuide>().ToArray();
        return SnapToItems ? delta + new Vector(x?.Shift ?? 0, y?.Shift ?? 0) : delta;
    }

    internal static (SmartGuide? X, SmartGuide? Y) FindNearestGuides(Rect moving, IEnumerable<Rect> others,
        double scale, bool snap)
    {
        // Bound both the visible reach and the number of world units at low zoom.
        var reach = Math.Min(320, 240 / scale);
        var tolerance = Math.Min(10, (snap ? 7 : 1) / scale);
        var nearestX = double.PositiveInfinity;
        var nearestY = double.PositiveInfinity;
        SmartGuide? x = null, y = null;
        foreach (var other in others)
        {
            var dx = Math.Max(other.Left - moving.Right, moving.Left - other.Right);
            var dy = Math.Max(other.Top - moving.Bottom, moving.Top - other.Bottom);
            if (dx < 0 && dy >= 0 && dy <= reach)
                Consider(other, true, dy, ref nearestX, ref x);
            if (dy < 0 && dx >= 0 && dx <= reach)
                Consider(other, false, dx, ref nearestY, ref y);
        }
        return (x, y);

        void Consider(Rect other, bool horizontal, double gap, ref double nearest, ref SmartGuide? guide)
        {
            if (gap > nearest)
                return;
            // A closer card blocks alignment through it, even when it is outside snap tolerance.
            if (gap < nearest)
            {
                nearest = gap;
                guide = null;
            }
            if (horizontal)
            {
                Match(moving.Center.X, other.Center.X, horizontal, other, ref guide);
                Match(moving.Left, other.Left, horizontal, other, ref guide);
                Match(moving.Right, other.Right, horizontal, other, ref guide);
            }
            else
            {
                Match(moving.Center.Y, other.Center.Y, horizontal, other, ref guide);
                Match(moving.Top, other.Top, horizontal, other, ref guide);
                Match(moving.Bottom, other.Bottom, horizontal, other, ref guide);
            }
        }

        void Match(double anchor, double target, bool horizontal, Rect other, ref SmartGuide? guide)
        {
            var shift = target - anchor;
            if (Math.Abs(shift) < tolerance && (guide is null || Math.Abs(shift) < Math.Abs(guide.Value.Shift)))
                guide = new SmartGuide(horizontal, target, other, shift);
        }
    }

    private void DrawSmartGuides()
    {
        if (!ShowSmartGuides || _draggingNode is null || _geometryPreview is not { } preview)
            return;
        var cards = _draggedCards.Where(preview.Cards.ContainsKey).Select(node => preview.Cards[node]).ToArray();
        if (cards.Length == 0)
            return;
        var box = cards.Aggregate((a, b) => a.Union(b));
        foreach (var guide in _smartGuides)
        {
            var axis = guide.Axis;
            var anchors = guide.X ? new[] { box.Left, box.Center.X, box.Right } : [box.Top, box.Center.Y, box.Bottom];
            if (!anchors.Any(anchor => Math.Abs(anchor - axis) * _viewportScale <= 1))
                continue;
            var neighbor = guide.Neighbor;
            var low = guide.X ? Math.Min(box.Top, neighbor.Top) : Math.Min(box.Left, neighbor.Left);
            var high = guide.X ? Math.Max(box.Bottom, neighbor.Bottom) : Math.Max(box.Right, neighbor.Right);
            Point At(double value) => ToScreen(guide.X ? new Point(axis, value) : new Point(value, axis));
            Children.Add(new Line { StartPoint = At(low), EndPoint = At(high), Stroke = GeometryPreviewStroke,
                StrokeThickness = 1, IsHitTestVisible = false });
            var gap = guide.X ? Math.Max(box.Top, neighbor.Top) - Math.Min(box.Bottom, neighbor.Bottom)
                : Math.Max(box.Left, neighbor.Left) - Math.Min(box.Right, neighbor.Right);
            if (gap > 0)
            {
                var middle = guide.X ? (Math.Max(box.Top, neighbor.Top) + Math.Min(box.Bottom, neighbor.Bottom)) / 2
                    : (Math.Max(box.Left, neighbor.Left) + Math.Min(box.Right, neighbor.Right)) / 2;
                var screen = At(middle);
                Place(new TextBlock { Text = $"{gap:0.#}", Foreground = GeometryPreviewStroke, IsHitTestVisible = false },
                    screen.X + 5, screen.Y + 3);
            }
        }
    }
}
