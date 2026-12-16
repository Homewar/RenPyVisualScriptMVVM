using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

internal static class StoryEdgeRouter
{
    internal readonly record struct Connection(Edge Edge, Node Start, Node End, Point StartPoint, Point EndPoint,
        bool StartRight, bool EndRight, double StartStub, double EndStub)
    {
        public Connection(Edge edge, StoryPortLayout.Port output, StoryPortLayout.Port input)
            : this(edge, output.Node, input.Node, output.Center, input.Center, output.Right, input.Right, output.Stub, input.Stub) { }
    }

    private readonly record struct FileMapPort(Edge Edge, bool Outgoing)
    {
        public Node Node => Outgoing ? Edge.Start : Edge.End;
        public Node Opposite => Outgoing ? Edge.End : Edge.Start;
        public bool Right => Node.X <= Opposite.X;
    }

    public static Dictionary<Edge, Point[]> RouteFileMap(IReadOnlyList<Node> nodes, IReadOnlyList<Edge> edges)
    {
        var points = new Dictionary<FileMapPort, (Point Point, double Stub)>();
        foreach (var group in edges.SelectMany(edge => new[] { new FileMapPort(edge, true), new FileMapPort(edge, false) })
                     .GroupBy(port => (port.Node, port.Right)))
        {
            var ordered = group.OrderBy(port => port.Opposite.Y).ThenBy(port => port.Opposite.X).ToArray();
            var center = group.Key.Right ? group.Key.Node.RightPoint : group.Key.Node.LeftPoint;
            var spacing = ordered.Length <= 1 ? 0 : Math.Min(16, (group.Key.Node.Size.Height - 16) / (ordered.Length - 1));
            for (var index = 0; index < ordered.Length; index++)
                points[ordered[index]] = (center + new Vector(0, (index - (ordered.Length - 1) / 2d) * spacing), 20 + index % 6 * 6);
        }
        var connections = edges.Select(edge =>
        {
            var output = new FileMapPort(edge, true);
            var input = new FileMapPort(edge, false);
            return new Connection(edge, edge.Start, edge.End, points[output].Point, points[input].Point,
                output.Right, input.Right, points[output].Stub, points[input].Stub);
        }).ToArray();
        return Route(nodes, connections, separateTracks: true);
    }

    private readonly record struct Segment(Point A, Point B)
    {
        public bool Horizontal => A.Y == B.Y;
        public double Axis => Horizontal ? A.Y : A.X;
        public double Min => Horizontal ? Math.Min(A.X, B.X) : Math.Min(A.Y, B.Y);
        public double Max => Horizontal ? Math.Max(A.X, B.X) : Math.Max(A.Y, B.Y);

        public bool Crosses(Rect bounds) => Horizontal
            ? Axis > bounds.Top && Axis < bounds.Bottom && Min < bounds.Right && Max > bounds.Left
            : Axis > bounds.Left && Axis < bounds.Right && Min < bounds.Bottom && Max > bounds.Top;
    }

    public const double ObstaclePadding = 6;
    private const double TurnCost = 12;
    private const double CrossingCost = 32;
    private const double SharedTrackCost = 1.4;

    public static Dictionary<Edge, Point[]> Route(IReadOnlyList<Node> nodes, IReadOnlyList<Connection> connections,
        bool separateTracks, IEnumerable<Point[]>? existingTracks = null)
    {
        var space = new RoutingSpace(nodes.Select(node => node.Bounds.Inflate(ObstaclePadding)).ToArray(),
            separateTracks ? existingTracks : null, separateTracks);
        var result = new Dictionary<Edge, Point[]>();
        var bends = new Dictionary<Edge, double>();
        foreach (var group in connections.Where(c => c.StartPoint.Y != c.EndPoint.Y && c.StartRight != c.EndRight)
                     .GroupBy(c => (c.Start, c.End, Down: c.EndPoint.Y > c.StartPoint.Y)))
        {
            if (group.Count() < 2)
                continue;
            var links = group.OrderBy(c => c.StartPoint.Y).ToArray();
            var first = links[0];
            var gap = Math.Abs(first.EndPoint.X - first.StartPoint.X);
            var room = gap - 2 * links.Max(c => Math.Max(c.StartStub, c.EndStub));
            if (room <= 0)
                continue;
            var step = Math.Min(12, room / (links.Length - 1));
            var direction = first.StartRight == group.Key.Down ? -1 : 1;
            var center = (first.StartPoint.X + first.EndPoint.X) / 2;
            for (var i = 0; i < links.Length; i++)
                bends[links[i].Edge] = center + direction * step * (i - (links.Length - 1) / 2d);
        }
        foreach (var connection in connections.OrderBy(link => link.End.X <= link.Start.X))
        {
            var (exit, entry) = Leads(connection, nodes);
            var interior = space.Find(exit, entry, horizontalLeads: true,
                preferredX: bends.TryGetValue(connection.Edge, out var bend) ? bend : null);
            var path = Simplify([connection.StartPoint, .. interior, connection.EndPoint]);
            if (path.Length < 2)
                path = [connection.StartPoint, connection.EndPoint];
            result.Add(connection.Edge, path);
            if (separateTracks)
                space.AddTrack(path);
        }
        return result;
    }

    public static (Point Exit, Point Entry) Leads(Connection connection, IEnumerable<Node> nodes) => (
        Lead(connection.StartPoint, connection.Start, connection.StartRight, connection.StartStub, nodes),
        Lead(connection.EndPoint, connection.End, connection.EndRight, connection.EndStub, nodes));

    private static Point Lead(Point point, Node owner, bool right, double preferred, IEnumerable<Node> nodes)
    {
        var distance = preferred;
        foreach (var node in nodes)
        {
            if (node == owner)
                continue;
            var obstacle = node.Bounds.Inflate(ObstaclePadding);
            if (point.Y <= obstacle.Top || point.Y >= obstacle.Bottom ||
                (right ? obstacle.Right <= point.X : obstacle.Left >= point.X))
                continue;
            var free = right ? obstacle.Left - point.X : point.X - obstacle.Right;
            // In a narrow facing gap both ports must fit their horizontal leads.
            distance = Math.Min(distance, Math.Max(0, Math.Min(free, (free + ObstaclePadding) / 2)));
        }
        return point + new Vector(right ? distance : -distance, 0);
    }

    internal static (Point[] Path, bool Conflict) RouteManual(Connection connection, IReadOnlyList<Node> nodes,
        GraphManualEdgeRoute route)
    {
        var (exit, entry) = Leads(connection, nodes);
        var obstacles = nodes.Select(node => node.Bounds.Inflate(ObstaclePadding)).ToArray();
        RoutingSpace? space = null;
        var path = BuildManualPath(connection, exit, entry, route.Waypoints, route.IsLocked ? null : Detour);
        return (path, HasConflict(connection, path, nodes));

        Point[] Detour(Point[] pair)
        {
            if (!Segments(pair).Any(segment => obstacles.Any(segment.Crosses)))
                return pair;
            space ??= new RoutingSpace(obstacles, null, separateTracks: false);
            return space.Find(pair[0], pair[^1]);
        }
    }

    internal static Point[] PreviewManual(Connection connection, Point exit, Point entry, GraphRoutePoint[] waypoints) =>
        BuildManualPath(connection, exit, entry, waypoints, null);

    private static Point[] BuildManualPath(Connection connection, Point exit, Point entry, GraphRoutePoint[] waypoints,
        Func<Point[], Point[]>? detour)
    {
        Point[] anchors = [exit, .. waypoints.Select(point => new Point(point.X, point.Y)), entry];
        var result = new List<Point> { connection.StartPoint };
        AppendWithoutLoop(result, exit);
        for (var index = 1; index < anchors.Length; index++)
        {
            var first = anchors[index - 1];
            var last = anchors[index];
            Point[] pair = first.X == last.X || first.Y == last.Y
                ? [first, last] : [first, new Point(last.X, first.Y), last];
            foreach (var point in detour is null ? pair : detour(pair))
                AppendWithoutLoop(result, point);
        }
        AppendWithoutLoop(result, connection.EndPoint);
        var path = Simplify(result);
        return path.Length > 1 ? path : [connection.StartPoint, connection.EndPoint];
    }

    private static void AppendWithoutLoop(List<Point> path, Point point)
    {
        var tip = path[^1];
        if (tip == point)
            return;
        var next = new Segment(tip, point);
        for (var index = 1; index < path.Count; index++)
        {
            var previous = new Segment(path[index - 1], path[index]);
            if (!TryIntersection(previous, next, out var intersection) || intersection == tip)
                continue;
            path.RemoveRange(index, path.Count - index);
            if (path[^1] != intersection)
                path.Add(intersection);
            break;
        }
        if (path[^1] != point)
            path.Add(point);
    }

    private static bool TryIntersection(Segment previous, Segment next, out Point point)
    {
        point = default;
        if (previous.Horizontal != next.Horizontal)
        {
            var horizontal = previous.Horizontal ? previous : next;
            var vertical = previous.Horizontal ? next : previous;
            point = new Point(vertical.Axis, horizontal.Axis);
            return point.X >= horizontal.Min && point.X <= horizontal.Max &&
                   point.Y >= vertical.Min && point.Y <= vertical.Max;
        }
        if (previous.Axis != next.Axis)
            return false;
        var low = Math.Max(previous.Min, next.Min);
        var high = Math.Min(previous.Max, next.Max);
        if (low > high)
            return false;
        var coordinate = next.Horizontal
            ? Math.Clamp(next.B.X, low, high)
            : Math.Clamp(next.B.Y, low, high);
        point = next.Horizontal ? new Point(coordinate, next.Axis) : new Point(next.Axis, coordinate);
        return true;
    }

    internal static bool Touches(Point[] path, Rect bounds) => Segments(path).Any(segment => segment.Crosses(bounds));

    internal static bool HasConflict(Connection connection, Point[] path, IReadOnlyList<Node> nodes)
    {
        for (var index = 1; index < path.Length; index++)
        {
            var segment = new Segment(path[index - 1], path[index]);
            if (nodes.Any(node => (index != 1 || node != connection.Start) &&
                (index != path.Length - 1 || node != connection.End) && segment.Crosses(node.Bounds.Inflate(ObstaclePadding))))
                return true;
        }
        return false;
    }

    private sealed class RoutingSpace
    {
        private readonly Rect[] _obstacles;
        private readonly (Rect[] Rects, double[] Starts, double MaxSize) _byX;
        private readonly (Rect[] Rects, double[] Starts, double MaxSize) _byY;
        private readonly double[] _channelsX;
        private readonly double[] _channelsY;
        private readonly bool _separateTracks;
        private readonly Dictionary<(bool Horizontal, double Axis), List<Segment>> _tracks = new();
        private readonly List<Segment> _horizontal = new();
        private readonly List<Segment> _vertical = new();

        public RoutingSpace(Rect[] obstacles, IEnumerable<Point[]>? tracks, bool separateTracks)
        {
            _obstacles = obstacles;
            _separateTracks = separateTracks;
            var byX = obstacles.OrderBy(rect => rect.Left).ToArray();
            var byY = obstacles.OrderBy(rect => rect.Top).ToArray();
            _byX = (byX, byX.Select(rect => rect.Left).ToArray(), byX.Select(rect => rect.Width).DefaultIfEmpty().Max());
            _byY = (byY, byY.Select(rect => rect.Top).ToArray(), byY.Select(rect => rect.Height).DefaultIfEmpty().Max());
            _channelsX = obstacles.SelectMany(rect => new[] { rect.Left - 6, rect.Right + 6 }).Distinct().Order().ToArray();
            _channelsY = obstacles.SelectMany(rect => new[] { rect.Top - 6, rect.Bottom + 6 }).Distinct().Order().ToArray();
            if (tracks is not null)
                foreach (var track in tracks)
                    AddTrack(track);
        }

        public void AddTrack(Point[] path)
        {
            foreach (var segment in Segments(path))
            {
                var key = (segment.Horizontal, segment.Axis);
                if (!_tracks.TryGetValue(key, out var sameTrack))
                    _tracks.Add(key, sameTrack = new List<Segment>());
                sameTrack.Add(segment);
                (segment.Horizontal ? _horizontal : _vertical).Add(segment);
            }
        }

        public int CollisionCount(IReadOnlyList<Point> path) => Segments(path).Sum(Collisions);

        private int Collisions(Segment segment)
        {
            var (rects, starts, maxSize) = segment.Horizontal ? _byY : _byX;
            var count = 0;
            for (var index = LowerBound(starts, segment.Axis - maxSize); index < starts.Length && starts[index] < segment.Axis; index++)
                if (segment.Crosses(rects[index]))
                    count++;
            return count;
        }

        private double SharedLength(Segment segment)
        {
            var shared = 0d;
            if (_tracks.TryGetValue((segment.Horizontal, segment.Axis), out var sameTrack))
                foreach (var other in sameTrack)
                    shared += Math.Max(0, Math.Min(other.Max, segment.Max) - Math.Max(other.Min, segment.Min));
            return shared;
        }

        private double Cost(Segment segment)
        {
            var cost = segment.Max - segment.Min;
            if (!_separateTracks)
                return cost;
            cost += SharedTrackCost * SharedLength(segment);
            foreach (var other in segment.Horizontal ? _vertical : _horizontal)
                if (other.Axis > segment.Min && other.Axis < segment.Max && segment.Axis > other.Min && segment.Axis < other.Max)
                    cost += CrossingCost;
            return cost;
        }

        public Point[] Find(Point start, Point end, bool horizontalLeads = false, double? preferredX = null)
        {
            if (start == end)
                return [start];
            // A perpendicular crossing alone shouldn't introduce four bends.
            if (horizontalLeads && start.Y == end.Y)
            {
                var direct = new Segment(start, end);
                if (Collisions(direct) == 0 && SharedLength(direct) == 0)
                    return [start, end];
            }
            Point[] best = [];
            var fewest = int.MaxValue;
            var bestCost = double.PositiveInfinity;
            void Offer(params Point[] points)
            {
                var candidate = Simplify(points);
                var collisions = 0;
                var cost = 0d;
                if (horizontalLeads)
                {
                    if (candidate[0].Y != candidate[1].Y)
                        cost += TurnCost;
                    if (candidate[^1].Y != candidate[^2].Y)
                        cost += TurnCost;
                }
                Segment? previous = null;
                foreach (var segment in Segments(candidate))
                {
                    collisions += Collisions(segment);
                    if (collisions > fewest)
                        return;
                    cost += Cost(segment);
                    if (previous is { } before && (before.Horizontal != segment.Horizontal ||
                        before.A == segment.B))
                        cost += TurnCost;
                    previous = segment;
                }
                if (collisions < fewest || cost < bestCost)
                    (best, fewest, bestCost) = (candidate, collisions, cost);
            }

            var middleX = (start.X + end.X) / 2;
            if (preferredX is { } xBend && xBend > Math.Min(start.X, end.X) && xBend < Math.Max(start.X, end.X))
                Offer(start, new Point(xBend, start.Y), new Point(xBend, end.Y), end);
            var middleY = (start.Y + end.Y) / 2;
            // A clear straight track without penalties already meets the length lower bound.
            if (start.Y == end.Y || start.X == end.X)
            {
                Offer(start, end);
                if (fewest == 0 && bestCost == Math.Abs(start.X - end.X) + Math.Abs(start.Y - end.Y))
                    return best;
            }
            // Prefer a centered bend on ties, away from both cards.
            if (horizontalLeads && start.X != end.X && start.Y != end.Y)
                Offer(start, new Point(middleX, start.Y), new Point(middleX, end.Y), end);
            var channelCount = _separateTracks ? 24 : 12;
            foreach (var x in NearestChannels(_channelsX, middleX).Take(channelCount)
                         .Concat(new[] { start.X, end.X, middleX, middleX - 8, middleX + 8 }).Distinct())
                Offer(start, new Point(x, start.Y), new Point(x, end.Y), end);
            foreach (var y in NearestChannels(_channelsY, middleY).Take(channelCount)
                         .Concat(new[] { start.Y, end.Y, middleY, middleY - 8, middleY + 8 }).Distinct())
                Offer(start, new Point(start.X, y), new Point(end.X, y), end);

            if (fewest > 0 && Search(start, end) is { } clear)
                return clear;
            return best;
        }

        private readonly record struct SearchState(int X, int Y, int Axis);

        private Point[]? Search(Point start, Point end)
        {
            // Search the rectilinear grid lazily. Its vertices are clearance channels and the two anchors.
            if (_obstacles.Any(rect => Inside(rect, start) || Inside(rect, end)))
                return null;
            var xs = _channelsX.Append(start.X).Append(end.X).Distinct().Order().ToArray();
            var ys = _channelsY.Append(start.Y).Append(end.Y).Distinct().Order().ToArray();
            var source = new SearchState(Array.BinarySearch(xs, start.X), Array.BinarySearch(ys, start.Y), 0);
            var targetX = Array.BinarySearch(xs, end.X);
            var targetY = Array.BinarySearch(ys, end.Y);
            var queue = new PriorityQueue<(SearchState State, double Cost), (double Score, int Tie)>();
            var costs = new Dictionary<SearchState, double> { [source] = 0 };
            var cameFrom = new Dictionary<SearchState, SearchState>();
            var tie = 0;
            queue.Enqueue((source, 0), (0, tie++));
            var expanded = 0;
            while (queue.TryDequeue(out var item, out _))
            {
                var (state, cost) = item;
                if (cost > costs[state])
                    continue;
                if (++expanded > 12_000)
                    return null;
                if (state.X == targetX && state.Y == targetY)
                {
                    var path = new List<Point> { end };
                    while (cameFrom.TryGetValue(state, out var parent))
                    {
                        state = parent;
                        path.Add(new Point(xs[state.X], ys[state.Y]));
                    }
                    path.Reverse();
                    return Simplify(path);
                }

                TryVisit(state.X + 1, state.Y, 1);
                TryVisit(state.X - 1, state.Y, 1);
                TryVisit(state.X, state.Y + 1, 2);
                TryVisit(state.X, state.Y - 1, 2);

                void TryVisit(int x, int y, int axis)
                {
                    if ((uint)x >= (uint)xs.Length || (uint)y >= (uint)ys.Length)
                        return;
                    var point = new Point(xs[x], ys[y]);
                    var segment = new Segment(new Point(xs[state.X], ys[state.Y]), point);
                    if (Collisions(segment) > 0)
                        return;
                    var next = new SearchState(x, y, axis);
                    var nextCost = cost + Cost(segment) + (state.Axis == 0 || state.Axis == axis ? 0 : TurnCost);
                    if (costs.TryGetValue(next, out var known) && known <= nextCost)
                        return;
                    costs[next] = nextCost;
                    cameFrom[next] = state;
                    var estimate = Math.Abs(end.X - point.X) + Math.Abs(end.Y - point.Y);
                    queue.Enqueue((next, nextCost), (nextCost + estimate, tie++));
                }
            }
            return null;
        }

        private static bool Inside(Rect rect, Point point) =>
            point.X > rect.Left && point.X < rect.Right && point.Y > rect.Top && point.Y < rect.Bottom;
    }

    private static int LowerBound(double[] sorted, double value)
    {
        var low = 0;
        var high = sorted.Length;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (sorted[middle] < value)
                low = middle + 1;
            else
                high = middle;
        }
        return low;
    }

    private static IEnumerable<double> NearestChannels(double[] channels, double center)
    {
        var right = LowerBound(channels, center);
        var left = right - 1;
        while (left >= 0 || right < channels.Length)
        {
            if (right == channels.Length || left >= 0 && center - channels[left] <= channels[right] - center)
                yield return channels[left--];
            else
                yield return channels[right++];
        }
    }

    private static IEnumerable<Segment> Segments(IReadOnlyList<Point> points)
    {
        for (var index = 1; index < points.Count; index++)
            if (points[index - 1] != points[index])
                yield return new Segment(points[index - 1], points[index]);
    }

    private static Point[] Simplify(IEnumerable<Point> points)
    {
        var result = new List<Point>();
        foreach (var point in points)
        {
            if (result.Count > 0 && result[^1] == point)
                continue;
            if (result.Count >= 2)
            {
                var a = result[^2];
                var b = result[^1];
                if (a.X == b.X && b.X == point.X && (b.Y - a.Y) * (point.Y - b.Y) > 0 ||
                    a.Y == b.Y && b.Y == point.Y && (b.X - a.X) * (point.X - b.X) > 0)
                {
                    result[^1] = point;
                    continue;
                }
            }
            result.Add(point);
        }
        return result.ToArray();
    }
}
