using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

internal static class StoryGlobalLayout
{
    internal sealed record Plan(IReadOnlyDictionary<Node, Point> Positions, IReadOnlyDictionary<Node, Guid> Sections,
        IReadOnlyDictionary<GraphFileRegion, Rect> Frames, IReadOnlyList<GraphFileRegion> NewSections, int RouteConflicts);

    private sealed class Section(GraphFileRegion region, bool fixedFrame)
    {
        public GraphFileRegion Region { get; } = region;
        public bool FixedFrame { get; } = fixedFrame;
        public List<Node> Members { get; } = new();
        public Rect Bounds { get; set; }
    }

    public static bool TryPlan(IReadOnlyList<Node> nodes, IReadOnlyList<Edge> edges, IReadOnlyList<GraphFileRegion> regions,
        Func<Edge, GraphManualEdgeRoute?> getRoute, bool byFile, out Plan? plan, out string? error)
    {
        plan = null;
        error = null;
        var framesById = regions.ToDictionary(region => region.SectionId);
        var framesByFile = regions.ToLookup(region => region.DocumentId);
        var incoming = edges.ToLookup(edge => edge.End);
        var outgoing = edges.ToLookup(edge => edge.Start);
        GraphFileRegion? FindParent(Node node)
        {
            if (node.SectionId is { } sectionId && framesById.TryGetValue(sectionId, out var saved) &&
                (node.IsLinkConnector || node.TargetDocumentId is not { } target || saved.DocumentId == target))
                return saved;
            if ((node.TargetDocumentId ?? node.SourceDocumentId) is { } document)
                return framesByFile[document].FirstOrDefault(region => !region.Hidden) ?? framesByFile[document].FirstOrDefault();
            return null;
        }

        var parents = nodes.Where(node => !node.IsLinkConnector).ToDictionary(node => node, FindParent);
        foreach (var connector in nodes.Where(node => node.IsLinkConnector))
        {
            var adjacent = incoming[connector].Select(edge => edge.Start).Concat(outgoing[connector].Select(edge => edge.End));
            parents[connector] = FindParent(connector) ?? adjacent.Select(node => parents.GetValueOrDefault(node)).FirstOrDefault(region => region is not null);
        }
        if (nodes.FirstOrDefault(node => parents[node] is null) is { } orphan)
        {
            error = $"Узел «{orphan.Title}» не связан с файловой областью.";
            return false;
        }

        // Calculate on copies. A rejected proposal never changes the live graph or generates a history entry.
        var copies = nodes.ToDictionary(node => node, node => CopyNode(node, parents[node]!));
        var layoutEdges = edges.Select(edge => new Edge(copies[edge.DisplayStart], copies[edge.End])
            { SourceLink = edge.DisplayLink }).ToList();
        var labelsById = nodes.Where(node => node.IsLabel).ToDictionary(node => node.NodeId);
        foreach (var node in nodes.Where(node => node.IsPython))
            if (node.SemanticNode?.EnclosingLabel is { } enclosing && labelsById.TryGetValue(enclosing.Id, out var label))
                layoutEdges.Add(new Edge(copies[label], copies[node]));

        var orderedCopies = nodes.Select(node => copies[node]).ToArray();
        if (byFile)
            StoryGraphLayout.Arrange(orderedCopies, layoutEdges, regions.Select(region => region.Copy()).ToArray());
        else
            StoryGraphLayout.ArrangeFlow(orderedCopies, layoutEdges);

        var pinned = nodes.Where(node => node.IsPositionLocked || IsFixed(parents[node]!) &&
            (!node.IsLinkConnector || node.SectionId == parents[node]!.SectionId)).ToHashSet();
        foreach (var node in pinned)
            (copies[node].X, copies[node].Y) = (node.X, node.Y);

        var routes = edges.Select(edge => (Edge: edge, Route: getRoute(edge))).Where(item => item.Route?.IsLocked == true)
            .Select(item => (item.Edge, Route: item.Route!)).ToArray();
        var protectedSegments = routes.SelectMany(item => LockedSegments(item.Route)).ToArray();
        var sectionIds = regions.Select(region => region.SectionId).ToHashSet();
        var membersByRegion = nodes.ToLookup(node => parents[node]!);
        var newSections = new List<GraphFileRegion>();
        var sections = new List<Section>();
        foreach (var region in regions)
        {
            var members = membersByRegion[region].ToArray();
            var fixedFrame = IsFixed(region);
            var existing = new Section(region, fixedFrame);
            sections.Add(existing);
            if (fixedFrame)
            {
                existing.Members.AddRange(members.Where(pinned.Contains));
                existing.Bounds = Frame(region);
                foreach (var node in members.Except(existing.Members))
                {
                    var fragment = NewSection(region, node);
                    fragment.Members.Add(node);
                    fragment.Bounds = Fit(fragment);
                    sections.Add(fragment);
                }
                continue;
            }
            if (members.Length == 0)
            {
                existing.Bounds = Frame(region);
                continue;
            }

            var placed = new List<Section> { existing };
            var membership = new Dictionary<Node, Section>();
            foreach (var node in members.OrderByDescending(pinned.Contains).ThenBy(node => copies[node].X)
                         .ThenBy(node => copies[node].Y).ThenBy(node => node.NodeId))
            {
                var match = placed.FirstOrDefault(piece => CanInclude(piece, node));
                if (match is null)
                {
                    match = NewSection(region, node);
                    placed.Add(match);
                    sections.Add(match);
                }
                match.Members.Add(node);
                membership.Add(node, match);
                match.Bounds = Fit(match);
            }

            bool CanInclude(Section piece, Node node)
            {
                if (piece.Members.Count == 0)
                    return true;
                if (piece.Members.Any(member => StoryGeometry.Overlaps(copies[node].Bounds, copies[member].Bounds, StoryGeometry.NodeGap)))
                    return false;
                if (!pinned.Contains(node) && piece.Members.Any(pinned.Contains) &&
                    protectedSegments.Any(segment => StoryGeometry.Overlaps(copies[node].Bounds, segment, 0)))
                    return false;
                var membersInPiece = piece.Members.Append(node).ToHashSet();
                var bounds = Fit(piece, membersInPiece);
                return !nodes.Any(other => !membersInPiece.Contains(other) &&
                           (parents[other] != region || membership.ContainsKey(other)) &&
                           StoryGeometry.Overlaps(bounds, copies[other].Bounds, 0)) &&
                    !regions.Any(other => other != region && IsFixed(other) && StoryGeometry.Overlaps(bounds, Frame(other), 0));
            }
        }

        var immovable = sections.Where(piece => piece.FixedFrame || piece.Members.Any(pinned.Contains)).ToArray();
        if (immovable.Any(piece => piece.Members.Any(node => !piece.Bounds.Contains(copies[node].Bounds))))
        {
            error = "Карточка выходит за границы закреплённой или скрытой области.";
            return false;
        }
        for (var index = 0; index < immovable.Length; index++)
            if (immovable.Skip(index + 1).Any(other => StoryGeometry.Overlaps(other.Bounds, immovable[index].Bounds, 0)))
            {
                error = "Границы неизменяемых областей пересекаются.";
                return false;
            }

        var occupied = immovable.Select(piece => piece.Bounds).ToList();
        foreach (var piece in sections.Except(immovable).OrderBy(piece => piece.Bounds.Top).ThenBy(piece => piece.Bounds.Left))
        {
            // Move sections only vertically when packing, so the layers retain their left-to-right order.
            var blocked = ForbiddenOffsets(piece.Bounds, occupied, StoryGeometry.NodeGap)
                .Concat(piece.Members.SelectMany(node => ForbiddenOffsets(copies[node].Bounds, protectedSegments, 0)));
            var dy = StoryGeometry.NearestFree(blocked);
            piece.Bounds = StoryGeometry.Move(piece.Bounds, new Vector(0, dy));
            foreach (var node in piece.Members)
                copies[node].Y += dy;
            occupied.Add(piece.Bounds);
        }

        var collidingPinned = pinned.OrderBy(node => node.NodeId).ToArray();
        for (var index = 0; index < collidingPinned.Length; index++)
            if (collidingPinned.Skip(index + 1).Any(other =>
                StoryGeometry.Overlaps(copies[other].Bounds, copies[collidingPinned[index]].Bounds, StoryGeometry.NodeGap)))
            {
                error = "Закреплённые карточки нарушают минимальный отступ.";
                return false;
            }

        var checkedEdges = edges.Select(edge => new Edge(copies[edge.Start], copies[edge.End])
            { VisualSource = copies[edge.DisplayStart], SourceLink = edge.SourceLink, VisualLink = edge.VisualLink }).ToArray();
        var edgeCopies = edges.Select((edge, index) => (edge, copy: checkedEdges[index])).ToDictionary(item => item.edge, item => item.copy);
        var ports = StoryPortLayout.Build(orderedCopies, checkedEdges);
        if (sections.Any(piece => piece.Members.Any(node => !piece.Bounds.Contains(copies[node].Bounds))))
        {
            error = "Не удалось разместить все карточки внутри файловых областей с учётом размеров портов.";
            return false;
        }
        var conflicts = routes.Count(item =>
        {
            var edge = edgeCopies[item.Edge];
            var connection = new StoryEdgeRouter.Connection(edge, ports.Output(edge), ports.Input(edge));
            return StoryEdgeRouter.RouteManual(connection, orderedCopies, item.Route).Conflict;
        });
        plan = new Plan(copies.ToDictionary(item => item.Key, item => item.Value.Position),
            sections.SelectMany(piece => piece.Members.Select(node => (node, piece.Region.SectionId))).ToDictionary(item => item.node, item => item.SectionId),
            sections.ToDictionary(piece => piece.Region, piece => piece.Bounds), newSections, conflicts);
        return true;

        Section NewSection(GraphFileRegion template, Node first)
        {
            var region = new GraphFileRegion
            {
                DocumentId = template.DocumentId, Path = template.Path, Color = template.Color, Diagnostic = template.Diagnostic,
                PendingCreate = template.PendingCreate, PendingRenameTo = template.PendingRenameTo
            };
            var ordinal = 0;
            do { region.SectionId = StoryGraphModel.StableId(template.SectionId, $"layout:{first.NodeId:N}:{ordinal++}"); }
            while (!sectionIds.Add(region.SectionId));
            newSections.Add(region);
            return new Section(region, fixedFrame: false);
        }

        Rect Fit(Section piece, IEnumerable<Node>? members = null) => StoryGeometry.ContentBounds(Frame(piece.Region),
            new Size(Math.Max(StoryGeometry.MinimumWidth, piece.Region.MinimumWidth), Math.Max(StoryGeometry.MinimumHeight, piece.Region.MinimumHeight)),
            (members ?? piece.Members).Select(node => copies[node].Bounds), keepExisting: false);
    }

    private static Node CopyNode(Node node, GraphFileRegion region)
    {
        var copy = new Node
        {
            NodeId = node.NodeId, Title = node.Title, Size = node.Size, SourceFilePath = node.SourceFilePath,
            SourceStartLine = node.SourceStartLine, SemanticNode = node.SemanticNode, TargetDocumentId = region.DocumentId,
            SectionId = region.SectionId, IsMenuConnector = node.IsMenuConnector, IsScreenConnector = node.IsScreenConnector
        };
        copy.UnconnectedOutputs.AddRange(node.UnconnectedOutputs);
        return copy;
    }

    private static bool IsFixed(GraphFileRegion region) => region.IsPositionLocked || region.Hidden || region.Missing;
    private static Rect Frame(GraphFileRegion region) => new(region.X, region.Y, region.Width, region.Height);

    private static IEnumerable<Rect> LockedSegments(GraphManualEdgeRoute route)
    {
        var points = route.Waypoints.Select(point => new Point(point.X, point.Y)).ToArray();
        foreach (var point in points)
            yield return new Rect(point, point).Inflate(StoryEdgeRouter.ObstaclePadding);
        for (var index = 1; index < points.Length; index++)
        {
            var a = points[index - 1];
            var b = points[index];
            var bend = new Point(b.X, a.Y);
            yield return new Rect(a, bend).Normalize().Inflate(StoryEdgeRouter.ObstaclePadding);
            yield return new Rect(bend, b).Normalize().Inflate(StoryEdgeRouter.ObstaclePadding);
        }
    }

    private static IEnumerable<(double Low, double High)> ForbiddenOffsets(Rect bounds, IEnumerable<Rect> obstacles, double gap) =>
        obstacles.Where(obstacle => bounds.Left < obstacle.Right + gap && bounds.Right > obstacle.Left - gap)
            .Select(obstacle => (obstacle.Top - bounds.Bottom - gap, obstacle.Bottom - bounds.Top + gap));

}
