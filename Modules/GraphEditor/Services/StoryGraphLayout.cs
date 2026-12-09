using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

internal static class StoryGraphLayout
{
    private const double ColumnGap = 135;
    private const double RowGap = 62;
    private const double Padding = 34;
    private const double Header = 50;

    private sealed class Group(GraphFileRegion? region)
    {
        public GraphFileRegion? Region { get; } = region;
        public List<Node> Nodes { get; } = new();
        public Dictionary<Node, Point> Positions { get; } = new();
        public Size Size { get; set; }
    }

    public static void ArrangeFlow(IReadOnlyList<Node> nodes, IReadOnlyList<Edge> edges)
    {
        if (nodes.Count == 0)
            return;
        var roots = nodes.OrderBy(node => node.Title == "start" ? 0 : 1)
            .ThenBy(node => node.SourceFilePath, StringComparer.Ordinal)
            .ThenBy(node => node.SourceStartLine).ThenBy(node => node.Title, StringComparer.Ordinal).ToArray();
        var outgoing = edges.OrderBy(edge => edge.SourceLink?.Kind switch
            {
                "fallthrough" => 0, "jump" => 1, "branch" or "menu" => 3, _ => 2
            })
            .ThenBy(edge => edge.SourceLink?.Line).ToLookup(edge => edge.Start, edge => edge.End);
        var incoming = edges.ToLookup(edge => edge.End, edge => edge.Start);
        var placed = new HashSet<Node>();
        var nextTop = 52d;
        var visited = new HashSet<Node>();
        foreach (var root in roots.Where(node => node.Title == "start" || !incoming.Contains(node)).Concat(roots))
        {
            if (!visited.Add(root))
                continue;
            var component = new List<Node> { root };
            for (var i = 0; i < component.Count; i++)
                foreach (var neighbor in outgoing[component[i]].Concat(incoming[component[i]]))
                    if (visited.Add(neighbor))
                        component.Add(neighbor);
            if (component.Count == 1 && !incoming.Contains(root) && !outgoing.Contains(root))
                continue;

            var ranks = BuildColumns(component, outgoing, incoming, root);
            var rankByNode = ranks.SelectMany((column, rank) => column.Select(node => (node, rank)))
                .ToDictionary(item => item.node, item => item.rank);
            var mainPath = new Dictionary<int, Node>();
            for (Node? node = root; node is not null;)
            {
                var rank = rankByNode[node];
                mainPath.Add(rank, node);
                node = outgoing[node].FirstOrDefault(next => rankByNode[next] > rank);
            }

            // The main path stays level while each column packs the ordered side branches.
            var x = 72d;
            for (var rank = 0; rank < ranks.Length; rank++)
            {
                var column = ranks[rank];
                var width = column.Max(node => node.Size.Width);
                var centerX = x + width / 2;
                if (mainPath.TryGetValue(rank, out var primary))
                {
                    (primary.X, primary.Y) = (centerX, 0);
                    var center = column.IndexOf(primary);
                    var y = -primary.Size.Height / 2 - RowGap;
                    for (var index = center - 1; index >= 0; index--)
                    {
                        var node = column[index];
                        (node.X, node.Y) = (centerX, y - node.Size.Height / 2);
                        y -= node.Size.Height + RowGap;
                    }
                    y = primary.Size.Height / 2 + RowGap;
                    for (var index = center + 1; index < column.Count; index++)
                    {
                        var node = column[index];
                        (node.X, node.Y) = (centerX, y + node.Size.Height / 2);
                        y += node.Size.Height + RowGap;
                    }
                }
                else
                {
                    var y = -(column.Sum(node => node.Size.Height) + RowGap * (column.Count - 1)) / 2;
                    foreach (var node in column)
                    {
                        (node.X, node.Y) = (centerX, y + node.Size.Height / 2);
                        y += node.Size.Height + RowGap;
                    }
                }
                x += width + ColumnGap;
            }

            var shift = nextTop - component.Min(node => node.UpPoint.Y);
            foreach (var node in component)
                node.Y += shift;
            nextTop = component.Max(node => node.DownPoint.Y) + RowGap * 2;
            placed.UnionWith(component);
        }

        var loose = roots.Where(node => !placed.Contains(node)).ToArray();
        if (loose.Length == 0)
            return;
        var count = (int)Math.Ceiling(Math.Sqrt(loose.Length));
        var looseWidth = loose.Max(node => node.Size.Width) + ColumnGap;
        var looseHeight = loose.Max(node => node.Size.Height) + RowGap;
        for (var index = 0; index < loose.Length; index++)
        {
            var node = loose[index];
            (node.X, node.Y) = (72 + looseWidth / 2 + index % count * looseWidth,
                nextTop + node.Size.Height / 2 + index / count * looseHeight);
        }
    }

    public static void Arrange(IReadOnlyList<Node> nodes, IReadOnlyList<Edge> edges, IReadOnlyList<GraphFileRegion> regions)
    {
        var groups = regions.Where(region => !region.Hidden)
            .OrderBy(region => region.Path, StringComparer.Ordinal).Select(region => new Group(region)).ToList();
        var bySection = groups.ToDictionary(group => group.Region!.SectionId);
        var unassigned = new Group(null);
        var owner = edges.Where(edge => !IsConnector(edge.Start) && IsConnector(edge.End)).ToLookup(edge => edge.End, edge => edge.Start);
        var byNode = new Dictionary<Node, Group>();

        foreach (var node in nodes)
        {
            var section = IsConnector(node) ? owner[node].FirstOrDefault()?.AssignedSection : node.AssignedSection;
            var group = section is { } id && bySection.TryGetValue(id, out var file) ? file : unassigned;
            group.Nodes.Add(node);
            byNode.Add(node, group);
        }
        if (unassigned.Nodes.Count > 0)
            groups.Add(unassigned);

        var start = nodes.FirstOrDefault(node => node.Title == "start" && !IsConnector(node));
        if (start is not null)
        {
            var first = byNode[start];
            groups.Remove(first);
            groups.Insert(0, first);
        }

        var localEdges = edges.Where(edge => byNode[edge.Start] == byNode[edge.End])
            .ToLookup(edge => byNode[edge.Start]);
        var boundaryEdges = edges.Where(edge => byNode[edge.Start] != byNode[edge.End]).ToArray();
        var arrivals = boundaryEdges.ToLookup(edge => byNode[edge.End], edge => edge.End);
        var departures = boundaryEdges.ToLookup(edge => byNode[edge.Start], edge => edge.Start);
        foreach (var group in groups)
            ArrangeGroup(group, localEdges[group], arrivals[group], departures[group], start);

        var transitions = boundaryEdges.Select(edge => (From: byNode[edge.Start], To: byNode[edge.End]))
            .Where(link => link.From != link.To).Distinct().ToArray();
        var outgoing = transitions.ToLookup(link => link.From, link => link.To);
        var incoming = transitions.ToLookup(link => link.To, link => link.From);
        var connected = groups.Where(group => outgoing.Contains(group) || incoming.Contains(group) ||
            start is not null && byNode[start] == group).ToArray();
        var x = 72d;
        var bottom = 52d;
        foreach (var column in BuildColumns(connected, outgoing, incoming, start is null ? null : byNode[start]))
        {
            var y = 52d;
            foreach (var group in column)
            {
                Place(group, x, y);
                y += group.Size.Height + 118;
            }
            x += column.Max(group => group.Size.Width) + 175;
            bottom = Math.Max(bottom, y);
        }

        // Files outside the connected story are packed in rows below it.
        var widthLimit = Math.Max(1250, Math.Min(2700, x - 72));
        x = 72;
        var top = bottom;
        foreach (var group in groups.Except(connected))
        {
            if (x > 72 && x + group.Size.Width > 72 + widthLimit)
            {
                top = bottom + 118;
                x = 72;
            }
            Place(group, x, top);
            bottom = Math.Max(bottom, top + group.Size.Height);
            x += group.Size.Width + 118;
        }
    }

    private static void ArrangeGroup(Group group, IEnumerable<Edge> edges, IEnumerable<Node> arrivals,
        IEnumerable<Node> departures, Node? start)
    {
        var pairs = edges.Where(edge => edge.Start != edge.End).Select(edge => (edge.Start, edge.End)).Distinct().ToArray();
        var outgoing = pairs.ToLookup(pair => pair.Start, pair => pair.End);
        var incoming = pairs.ToLookup(pair => pair.End, pair => pair.Start);
        var ordered = group.Nodes.OrderBy(node => node.SourceStartLine).ThenBy(node => node.Title, StringComparer.Ordinal).ToArray();
        var boundary = arrivals.Concat(departures).ToHashSet();
        var entry = start is not null && group.Nodes.Contains(start)
            ? start
            : arrivals.FirstOrDefault(node => !incoming.Contains(node));
        var linked = ordered.Where(node => node == entry || outgoing.Contains(node) ||
            incoming.Contains(node) || boundary.Contains(node)).ToArray();
        var columnWidth = ordered.Select(node => node.Size.Width).DefaultIfEmpty(Node.DefaultSize.Width).Max();
        var rowHeight = ordered.Select(node => node.Size.Height).DefaultIfEmpty(Node.DefaultSize.Height).Max();
        var columns = BuildColumns(linked, outgoing, incoming, entry);
        var rowCount = columns.Select(column => column.Count).DefaultIfEmpty(0).Max();

        for (var column = 0; column < columns.Length; column++)
        {
            var rows = columns[column];
            for (var row = 0; row < rows.Count; row++)
                PlaceAt(rows[row], column, row + (rowCount - rows.Count) / 2d);
        }

        var loose = ordered.Except(linked).ToArray();
        var looseColumns = Math.Min(4, Math.Max(1, (int)Math.Ceiling(Math.Sqrt(loose.Length))));
        for (var i = 0; i < loose.Length; i++)
            PlaceAt(loose[i], i % looseColumns, rowCount + i / looseColumns + (rowCount == 0 ? 0 : .25));

        var right = group.Positions.Select(entry => entry.Value.X + entry.Key.Size.Width / 2).DefaultIfEmpty(0).Max();
        var bottom = group.Positions.Select(entry => entry.Value.Y + entry.Key.Size.Height / 2).DefaultIfEmpty(0).Max();
        group.Size = new Size(Math.Max(360, right + Padding), Math.Max(185, bottom + Padding));

        void PlaceAt(Node node, int column, double row) =>
            group.Positions[node] = new Point(Padding + columnWidth / 2 + column * (columnWidth + ColumnGap),
                Header + rowHeight / 2 + row * (rowHeight + RowGap));
    }

    private static List<T>[] BuildColumns<T>(IReadOnlyList<T> items, ILookup<T, T> outgoing, ILookup<T, T> incoming,
        T? entry) where T : class
    {
        var order = items.Select((item, index) => (item, index)).ToDictionary(pair => pair.item, pair => pair.index);
        // A depth-first traversal identifies loop backs without cutting forward alternatives.
        var backEdges = new HashSet<(T Start, T End)>();
        var finished = new HashSet<T>();
        var active = new HashSet<T>();
        var stack = new Stack<(T Item, IEnumerator<T> Children)>();
        var seeds = (entry is null ? items : items.Prepend(entry)).Where(order.ContainsKey);
        foreach (var seed in seeds)
        {
            if (finished.Contains(seed))
                continue;
            Push(seed);
            while (stack.TryPeek(out var frame))
            {
                if (!frame.Children.MoveNext())
                {
                    frame.Children.Dispose();
                    stack.Pop();
                    active.Remove(frame.Item);
                    finished.Add(frame.Item);
                    continue;
                }

                var next = frame.Children.Current;
                if (active.Contains(next))
                    backEdges.Add((frame.Item, next));
                else if (!finished.Contains(next))
                    Push(next);
            }
        }

        var indegree = items.ToDictionary(item => item, item => incoming[item].Count(other => !backEdges.Contains((other, item))));
        var ready = new SortedSet<int>(items.Where(item => indegree[item] == 0).Select(item => order[item]));
        var ranks = items.ToDictionary(item => item, _ => 0);
        var columns = new List<List<T>>();

        while (ready.Count > 0)
        {
            var index = ready.Min;
            ready.Remove(index);
            var item = items[index];
            var rank = ranks[item];
            while (columns.Count <= rank)
                columns.Add(new List<T>());
            columns[rank].Add(item);
            foreach (var next in outgoing[item])
            {
                if (backEdges.Contains((item, next)))
                    continue;
                ranks[next] = Math.Max(ranks[next], rank + 1);
                if (--indegree[next] == 0)
                    ready.Add(order[next]);
            }
        }

        void Push(T item)
        {
            active.Add(item);
            stack.Push((item, outgoing[item].GetEnumerator()));
        }

        var rows = columns.SelectMany(column => column.Select((item, index) =>
            (item, position: (index + .5) / column.Count))).ToDictionary(pair => pair.item, pair => pair.position);
        for (var pass = 0; pass < 4; pass++)
        {
            var forward = pass % 2 == 0;
            foreach (var column in forward ? columns : columns.AsEnumerable().Reverse())
            {
                var scores = column.ToDictionary(item => item, item =>
                    (forward ? incoming[item] : outgoing[item])
                    .Where(other => forward ? ranks[other] < ranks[item] : ranks[other] > ranks[item])
                    .Select(other => rows[other]).DefaultIfEmpty(rows[item]).Average());
                column.Sort((a, b) =>
                {
                    var result = scores[a].CompareTo(scores[b]);
                    return result == 0 ? order[a].CompareTo(order[b]) : result;
                });
                for (var i = 0; i < column.Count; i++)
                    rows[column[i]] = (i + .5) / column.Count;
            }
        }
        return columns.ToArray();
    }

    private static bool IsConnector(Node node) => node.IsMenuConnector || node.IsScreenConnector;

    private static void Place(Group group, double x, double y)
    {
        if (group.Region is { } region)
            (region.X, region.Y, region.Width, region.Height) = (x, y, group.Size.Width, group.Size.Height);
        foreach (var (node, point) in group.Positions)
            (node.X, node.Y) = (x + point.X, y + point.Y);
    }
}
