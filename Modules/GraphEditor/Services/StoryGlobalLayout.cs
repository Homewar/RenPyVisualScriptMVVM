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
        Func<Edge, GraphManualEdgeRoute?> getRoute, bool byFile, out Plan? plan, out string? error,
        Func<GraphFileRegion, bool>? regroup = null)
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
        var pinned = nodes.Where(node => node.IsPositionLocked || IsFixed(parents[node]!) &&
            (!node.IsLinkConnector || node.SectionId == parents[node]!.SectionId)).ToHashSet();
        // Rebuild file runs from the script instead of treating previous layout fragments
        // as permanent barriers. Reuse section identities when a file splits again.
        var spare = new Dictionary<GraphFileRegion, Queue<GraphFileRegion>>();
        if (regroup is not null)
        {
            var anchored = pinned.Select(node => parents[node]!).ToHashSet();
            var owner = new Dictionary<GraphFileRegion, GraphFileRegion>();
            foreach (var group in regions.Where(r => !IsFixed(r) && !anchored.Contains(r) && regroup(r))
                         .GroupBy(r => (r.DocumentId, r.Color, r.PendingCreate, r.PendingRenameTo)))
            {
                var first = group.First();
                spare[first] = new Queue<GraphFileRegion>(group.Skip(1));
                foreach (var item in group.Skip(1))
                    owner.Add(item, first);
            }
            foreach (var node in nodes)
                if (owner.TryGetValue(parents[node]!, out var primary))
                    parents[node] = primary;
            regions = regions.Where(r => !owner.ContainsKey(r)).ToArray();
        }
        var copies = nodes.ToDictionary(node => node, node => CopyNode(node, parents[node]!, pinned.Contains(node)));
        var layoutEdges = edges.Select(edge => new Edge(copies[edge.DisplayStart], copies[edge.End])
            { SourceLink = edge.DisplayLink }).ToList();
        var orderedCopies = nodes.Select(node => copies[node]).ToArray();
        var orderingPorts = StoryPortLayout.Build(orderedCopies, layoutEdges);
        var labelsById = nodes.Where(node => node.IsLabel).ToDictionary(node => node.NodeId);
        foreach (var node in nodes.Where(node => node.IsPython))
            if (node.SemanticNode?.EnclosingLabel is { } enclosing && labelsById.TryGetValue(enclosing.Id, out var label))
                layoutEdges.Add(new Edge(copies[label], copies[node]));

        if (byFile)
            StoryGraphLayout.Arrange(orderedCopies, layoutEdges, regions.Select(region => region.Copy()).ToArray(), orderingPorts);
        else
            StoryGraphLayout.ArrangeFlow(orderedCopies, layoutEdges, orderingPorts);

        foreach (var node in pinned)
            (copies[node].X, copies[node].Y) = (node.X, node.Y);

        var routes = edges.Select(edge => (Edge: edge, Route: getRoute(edge))).Where(item => item.Route?.IsLocked == true)
            .Select(item => (item.Edge, Route: item.Route!)).ToArray();
        var protectedSegments = routes.SelectMany(item => LockedSegments(item.Route)).ToArray();
        var sectionIds = framesById.Keys.ToHashSet();
        var connected = layoutEdges.SelectMany(e => new[] { e.Start, e.End }).ToHashSet();
        var columns = connected.Select(n => n.X).Distinct().Order()
            .Select((x, index) => (x, index)).ToDictionary(pair => pair.x, pair => pair.index);
        var membersByRegion = nodes.ToLookup(node => parents[node]!);
        // Reserve the actual frame width before testing whether a file needs to split.
        // Only move whole single-row files, leaving branch columns and pinned cards intact.
        var rows = regions.Where(region => !byFile && !IsFixed(region) && membersByRegion.Contains(region) &&
                !membersByRegion[region].Any(pinned.Contains))
            .Select(region => (Region: region, Cards: membersByRegion[region].Select(node => copies[node]).ToArray()))
            .Where(file => file.Cards.All(card => card.Y == file.Cards[0].Y))
            .GroupBy(file => file.Cards[0].Y);
        foreach (var row in rows)
        {
            var files = row.Select(file => (file.Region, file.Cards,
                Bounds: StoryGeometry.ContentBounds(Frame(file.Region),
                    Minimum(file.Region), file.Cards.Select(card => card.Bounds), false)))
                .OrderBy(file => file.Bounds.Left).ToArray();
            // A -> B -> A needs separate sections. Moving B past the whole of A
            // would reverse the second transition before CanInclude can split A.
            if (files.Zip(files.Skip(1), (left, next) =>
                    left.Cards.Max(card => card.RightPoint.X) > next.Cards.Min(card => card.LeftPoint.X)).Any(overlap => overlap))
                continue;
            var right = double.NegativeInfinity;
            foreach (var file in files)
            {
                var dx = Math.Max(0, right + StoryGeometry.NodeGap - file.Bounds.Left);
                foreach (var card in file.Cards)
                    card.X += dx;
                right = file.Bounds.Right + dx;
            }
        }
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
                if (!byFile && connected.Contains(copies[node]) != connected.Contains(copies[piece.Members[0]]))
                    return false;
                // In story mode each horizontal run has its own frame. A short
                // branch in another row must not stretch the entire chapter.
                if (!byFile && connected.Contains(copies[node]) && !pinned.Contains(node))
                {
                    if (copies[node].Y != copies[piece.Members[0]].Y ||
                        columns[copies[node].X] > columns[copies[piece.Members[^1]].X] + 1)
                        return false;
                }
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
        var shelfX = 72d;
        var shelfY = sections.Where(s => s.Members.Count > 0).Select(s => s.Bounds.Bottom).DefaultIfEmpty().Max() + 120;
        var shelfBottom = shelfY;
        foreach (var piece in sections.Except(immovable).OrderBy(piece => piece.Members.Count == 0)
                     .ThenBy(piece => piece.Bounds.Top).ThenBy(piece => piece.Bounds.Left))
        {
            if (piece.Members.Count == 0)
            {
                if (shelfX > 72 && shelfX + piece.Bounds.Width > 2000)
                    (shelfX, shelfY) = (72, shelfBottom + 48);
                piece.Bounds = new Rect(new Point(shelfX, shelfY), piece.Bounds.Size);
                shelfBottom = Math.Max(shelfBottom, piece.Bounds.Bottom);
                shelfX += piece.Bounds.Width + 48;
            }
            // Move sections only vertically when packing, so the layers retain their left-to-right order.
            var blocked = ForbiddenOffsets(piece.Bounds, occupied, StoryGeometry.NodeGap)
                .Concat(piece.Members.SelectMany(node => ForbiddenOffsets(copies[node].Bounds, protectedSegments, 0)));
            var dy = StoryGeometry.NearestFree(blocked);
            piece.Bounds = StoryGeometry.Move(piece.Bounds, new Vector(0, dy));
            foreach (var node in piece.Members)
                copies[node].Y += dy;
            occupied.Add(piece.Bounds);
        }

        // Align the finished sections, including fragments created for returns to a file.
        // Grow only the frame so port positions and protected routes stay unchanged.
        var movable = sections.Except(immovable).Where(piece => piece.Members.Count > 0).ToArray();
        foreach (var row in movable.GroupBy(piece => byFile ? piece.Bounds.Top : piece.Members.Min(n => copies[n].Y)))
        {
            var top = row.Min(piece => piece.Bounds.Top);
            foreach (var piece in row)
                Expand(piece, new Rect(piece.Bounds.Left, top, piece.Bounds.Width, piece.Bounds.Bottom - top));

            // A file spanning several branches should not stretch a single-row neighbor.
            foreach (var band in row.GroupBy(piece => byFile
                         ? piece.Members.Select(n => copies[n].Y).Distinct().Count()
                         : piece.Members.Max(n => copies[n].Y)))
            {
                var bottom = band.Max(piece => piece.Bounds.Bottom);
                foreach (var piece in band)
                    Expand(piece, new Rect(piece.Bounds.Left, piece.Bounds.Top, piece.Bounds.Width, bottom - piece.Bounds.Top));
            }
        }
        foreach (var column in movable.GroupBy(piece => (piece.Members.Min(n => copies[n].X),
                     piece.Members.Max(n => copies[n].X))))
        {
            var left = column.Min(piece => piece.Bounds.Left);
            var right = column.Max(piece => piece.Bounds.Right);
            foreach (var piece in column)
                Expand(piece, new Rect(left, piece.Bounds.Top, right - left, piece.Bounds.Height));
        }

        void Expand(Section piece, Rect frame)
        {
            if (piece.Bounds != frame && !sections.Any(other => other != piece &&
                    StoryGeometry.Overlaps(frame, other.Bounds, StoryGeometry.NodeGap)))
                piece.Bounds = frame;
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
            if (spare.TryGetValue(template, out var pool) && pool.TryDequeue(out var reused))
                return new Section(reused, fixedFrame: false);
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

        static Size Minimum(GraphFileRegion region) => new(Math.Max(StoryGeometry.MinimumWidth, region.MinimumWidth),
            Math.Max(StoryGeometry.MinimumHeight, region.MinimumHeight));

        Rect Fit(Section piece, IEnumerable<Node>? members = null) =>
            StoryGeometry.ContentBounds(Frame(piece.Region), Minimum(piece.Region),
                (members ?? piece.Members).Select(node => copies[node].Bounds), keepExisting: false);
    }

    private static Node CopyNode(Node node, GraphFileRegion region, bool pinned)
    {
        var copy = new Node
        {
            NodeId = node.NodeId, Title = node.Title, Size = node.Size, SourceFilePath = node.SourceFilePath,
            SourceStartLine = node.SourceStartLine, SemanticNode = node.SemanticNode, TargetDocumentId = region.DocumentId,
            SectionId = region.SectionId, IsMenuConnector = node.IsMenuConnector, IsScreenConnector = node.IsScreenConnector,
            IsPositionLocked = pinned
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
