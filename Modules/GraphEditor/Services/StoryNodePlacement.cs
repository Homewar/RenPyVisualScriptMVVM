using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

internal sealed class StoryNodePlacement
{
    private const double CellSize = 256;
    private readonly Dictionary<(int X, int Y), List<Rect>> _cells = new();

    public StoryNodePlacement(IEnumerable<Node> obstacles)
    {
        foreach (var node in obstacles)
            Add(node);
    }

    public void Add(Node node)
    {
        var bounds = Bounds(node.Position, node.Size).Inflate(StoryGeometry.NodeGap);
        foreach (var cell in Cells(bounds))
        {
            if (!_cells.TryGetValue(cell, out var contents))
                _cells.Add(cell, contents = new List<Rect>());
            contents.Add(bounds);
        }
    }

    public bool IsClear(Node node) => !Collisions(Bounds(node.Position, node.Size)).Any();

    public Point Place(Node node, Point preferred)
    {
        var original = Bounds(preferred, node.Size);
        if (!Collisions(original).Any())
            return preferred;
        var down = FindClearCenter(original, preferred.Y, below: true);
        var up = FindClearCenter(original, preferred.Y, below: false);
        return new Point(preferred.X, down - preferred.Y <= preferred.Y - up ? down : up);
    }

    private double FindClearCenter(Rect original, double center, bool below)
    {
        while (true)
        {
            var hit = Collisions(new Rect(original.X, center - original.Height / 2, original.Width, original.Height)).ToArray();
            if (hit.Length == 0)
                return center;
            var next = below
                ? hit.Max(bounds => bounds.Bottom) + original.Height / 2 + 1
                : hit.Min(bounds => bounds.Top) - original.Height / 2 - 1;
            center = next == center ? (below ? Math.BitIncrement(center) : Math.BitDecrement(center)) : next;
        }
    }

    private IEnumerable<Rect> Collisions(Rect bounds)
    {
        foreach (var cell in Cells(bounds))
            if (_cells.TryGetValue(cell, out var items))
                foreach (var item in items)
                    if (item.Intersects(bounds))
                        yield return item;
    }

    private static Rect Bounds(Point center, Size size) =>
        new(center.X - size.Width / 2, center.Y - size.Height / 2, size.Width, size.Height);

    private static IEnumerable<(int X, int Y)> Cells(Rect bounds)
    {
        static int Index(double value) => (int)Math.Clamp(Math.Floor(value / CellSize), int.MinValue + 1d, int.MaxValue - 1d);
        var lastX = Index(bounds.Right);
        var lastY = Index(bounds.Bottom);
        for (var y = Index(bounds.Top); y <= lastY; y++)
            for (var x = Index(bounds.Left); x <= lastX; x++)
                yield return (x, y);
    }
}
