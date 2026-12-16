using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

internal sealed class StoryEdgeRouteCache
{
    private sealed record Entry(StoryEdgeRouter.Connection Connection, GraphManualEdgeRoute? Manual, Point[] Path, bool Conflict);
    private Dictionary<Node, Rect> _obstacles = new();
    private Dictionary<Edge, Entry> _entries = new();
    public Dictionary<Edge, Point[]> Paths { get; private set; } = new();

    public bool HasConflict(Edge edge) => _entries.TryGetValue(edge, out var entry) && entry.Conflict;

    public void Update(Node[] nodes, StoryEdgeRouter.Connection[] connections, Func<Edge, GraphManualEdgeRoute?> getManual)
    {
        var obstacles = nodes.ToDictionary(node => node, node => node.Bounds);
        var changed = _obstacles.Where(pair => !obstacles.TryGetValue(pair.Key, out var bounds) || bounds != pair.Value).Select(pair => pair.Value)
            .Concat(obstacles.Where(pair => !_obstacles.TryGetValue(pair.Key, out var bounds) || bounds != pair.Value).Select(pair => pair.Value))
            .Select(bounds => bounds.Inflate(StoryEdgeRouter.ObstaclePadding + 24)).ToArray();
        var next = new Dictionary<Edge, Entry>(connections.Length);
        var pending = new List<StoryEdgeRouter.Connection>();
        foreach (var connection in connections)
        {
            var edge = connection.Edge;
            var manual = getManual(edge);
            if (_entries.TryGetValue(edge, out var entry) && entry.Connection == connection &&
                entry.Manual == manual && !changed.Any(bounds => StoryEdgeRouter.Touches(entry.Path, bounds) ||
                    DirectCorridor(connection).Intersects(bounds)))
            {
                next.Add(edge, entry);
                continue;
            }
            // A moved card can cover a saved bend. Keep the saved route, but route the
            // visible edge alongside automatic tracks until the bend is usable again.
            if (manual is not null && (manual.IsLocked || !manual.Waypoints.Any(point =>
                    obstacles.Values.Any(bounds => bounds.Inflate(StoryEdgeRouter.ObstaclePadding)
                        .Contains(new Point(point.X, point.Y))))))
            {
                var (path, conflict) = StoryEdgeRouter.RouteManual(connection, nodes, manual);
                if (!conflict || manual.IsLocked)
                {
                    next.Add(edge, new Entry(connection, manual, path, conflict));
                    continue;
                }
            }
            pending.Add(connection);
        }
        if (pending.Count > 0)
        {
            var automatic = StoryEdgeRouter.Route(nodes, pending, separateTracks: true, next.Values.Select(entry => entry.Path));
            foreach (var connection in pending)
            {
                var path = automatic[connection.Edge];
                next.Add(connection.Edge, new Entry(connection, null, path, StoryEdgeRouter.HasConflict(connection, path, nodes)));
            }
        }
        _obstacles = obstacles;
        _entries = next;
        Paths = connections.ToDictionary(connection => connection.Edge, connection => next[connection.Edge].Path);
    }

    public void Clear()
    {
        _entries.Clear();
        _obstacles.Clear();
        Paths.Clear();
    }

    private static Rect DirectCorridor(StoryEdgeRouter.Connection connection) =>
        new Rect(connection.StartPoint, connection.EndPoint).Normalize().Inflate(1);
}
