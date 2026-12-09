using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

internal static class StoryGeometry
{
    public const double NodeGap = 14;
    public const double MinimumWidth = 250;
    public const double MinimumHeight = 150;
    private const double Epsilon = .0000001;
    private const double SidePadding = 20;
    private const double HeaderPadding = 36;

    public static Rect ContentBounds(Rect anchor, Size minimum, IEnumerable<Rect> children, bool keepExisting)
    {
        Rect? accumulated = keepExisting ? anchor : null;
        foreach (var child in children)
        {
            var padded = new Rect(child.X - SidePadding, child.Y - HeaderPadding,
                child.Width + 2 * SidePadding, child.Height + HeaderPadding + SidePadding);
            accumulated = accumulated?.Union(padded) ?? padded;
        }
        var bounds = accumulated ?? new Rect(anchor.Position, default(Size));
        return new Rect(bounds.Position, new Size(Math.Max(bounds.Width, minimum.Width), Math.Max(bounds.Height, minimum.Height)));
    }

    public static Rect Resize(Rect original, Size minimum, IEnumerable<Rect> children)
    {
        var right = original.Left + minimum.Width;
        var bottom = original.Top + minimum.Height;
        foreach (var child in children)
        {
            right = Math.Max(right, child.Right + SidePadding);
            bottom = Math.Max(bottom, child.Bottom + SidePadding);
        }
        return new Rect(original.Left, original.Top, right - original.Left, bottom - original.Top);
    }

    public static bool Overlaps(Rect first, Rect second, double gap) =>
        first.Left < second.Right + gap - Epsilon && second.Left < first.Right + gap - Epsilon &&
        first.Top < second.Bottom + gap - Epsilon && second.Top < first.Bottom + gap - Epsilon;

    public static Rect Move(Rect bounds, Vector delta) => new(bounds.Position + delta, bounds.Size);

    public static Vector NearestOffset(IReadOnlyCollection<Rect> moving, IReadOnlyCollection<Rect> obstacles, double gap)
    {
        if (!moving.Any(card => obstacles.Any(obstacle => Overlaps(card, obstacle, gap))))
            return default;

        // Each pair forbids an open rectangle of possible translations. The nearest point outside
        // their union lies on an axis or on one of the vertical boundaries.
        var forbidden = (from card in moving
                         from obstacle in obstacles
                         let left = obstacle.Left - card.Right - gap
                         let top = obstacle.Top - card.Bottom - gap
                         select new Rect(left, top, obstacle.Width + card.Width + 2 * gap,
                             obstacle.Height + card.Height + 2 * gap)).ToArray();
        var best = new Vector(NearestFree(forbidden.Where(rect => rect.Top < -Epsilon && rect.Bottom > Epsilon)
            .Select(rect => (rect.Left, rect.Right))), 0);
        foreach (var x in forbidden.SelectMany(rect => new[] { rect.Left, rect.Right }).Append(0)
                     .Where(x => Math.Abs(x) <= best.Length).Distinct().OrderBy(x => Math.Abs(x)))
        {
            if (Math.Abs(x) > best.Length)
                break;
            var y = NearestFree(forbidden.Where(rect => x > rect.Left + Epsilon && x < rect.Right - Epsilon)
                .Select(rect => (rect.Top, rect.Bottom)));
            var candidate = new Vector(x, y);
            if (candidate.Length < best.Length - Epsilon ||
                Math.Abs(candidate.Length - best.Length) <= Epsilon && (y, x).CompareTo((best.Y, best.X)) < 0)
                best = candidate;
        }
        return best;
    }

    internal static double NearestFree(IEnumerable<(double Low, double High)> intervals)
    {
        var low = 0d;
        var high = 0d;
        foreach (var interval in intervals.OrderBy(interval => interval.Low))
        {
            if (interval.High <= Epsilon)
                continue;
            if (interval.Low >= high - Epsilon)
                break;
            if (high == 0)
                low = interval.Low;
            high = Math.Max(high, interval.High);
        }
        return -low <= high ? low : high;
    }

    public readonly record struct Axis(bool Horizontal, int Sign)
    {
        public static Axis From(Vector delta) => Math.Abs(delta.X) >= Math.Abs(delta.Y)
            ? new Axis(true, delta.X < 0 ? -1 : 1)
            : new Axis(false, delta.Y < 0 ? -1 : 1);

        public double Start(Rect bounds) => Horizontal
            ? (Sign > 0 ? bounds.Left : -bounds.Right)
            : (Sign > 0 ? bounds.Top : -bounds.Bottom);
        public double End(Rect bounds) => Start(bounds) + (Horizontal ? bounds.Width : bounds.Height);
        public Vector Towards(double distance) => Horizontal ? new Vector(distance * Sign, 0) : new Vector(0, distance * Sign);
    }

    // Fixed proposals drive the sweep. Only rectangles actually touched by the chain are displaced.
    public static bool TryPush<T>(IReadOnlyDictionary<T, Rect> obstacles, IReadOnlyDictionary<T, Rect> proposals,
        Func<T, bool> locked, Axis axis, double gap, out Dictionary<T, Rect> shifted, out T? blocker) where T : class
    {
        shifted = new Dictionary<T, Rect>();
        blocker = null;
        var drivers = proposals.Values.ToList();
        var settled = new List<Rect>();
        foreach (var (key, original) in obstacles.Where(pair => !proposals.ContainsKey(pair.Key))
                     .OrderBy(pair => axis.Start(pair.Value)))
        {
            var candidate = original;
            var minimum = RequiredStart(candidate, drivers);
            while (minimum > axis.Start(candidate) + Epsilon)
            {
                if (locked(key))
                {
                    blocker = key;
                    return false;
                }
                candidate = Move(original, axis.Towards(minimum - axis.Start(original)));
                minimum = Math.Max(RequiredStart(candidate, drivers), RequiredStart(candidate, settled));
            }
            if (candidate != original)
            {
                shifted.Add(key, candidate);
                drivers.Add(candidate);
            }
            settled.Add(candidate);
        }
        return true;

        double RequiredStart(Rect bounds, IEnumerable<Rect> rectangles)
        {
            var start = axis.Start(bounds);
            foreach (var other in rectangles)
                if (Overlaps(bounds, other, gap))
                    start = Math.Max(start, axis.End(other) + gap);
            return start;
        }
    }
}
