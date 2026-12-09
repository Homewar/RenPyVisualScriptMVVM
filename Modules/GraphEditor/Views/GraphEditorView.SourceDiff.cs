using System;
using System.Collections.Generic;
using System.Linq;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Views;

public partial class GraphEditorView
{
    private static void ApplySourceDiff(List<Node> nodes, List<Edge> edges, IReadOnlyList<Node> beforeNodes,
        IReadOnlyList<Edge> beforeEdges, GraphViewState layout, bool refreshPreviews)
    {
        static (Guid Start, Guid End, Guid VisualStart, string? Kind, string? Transfer, string? Variant) Key(Edge edge)
        {
            var transition = GraphCanvas.TransitionKey(edge);
            return (edge.Start.NodeId, edge.End.NodeId, edge.DisplayStart.NodeId, transition.Kind, transition.Transfer, transition.Variant);
        }

        var oldEdges = beforeEdges.ToLookup(Key);
        var newEdges = edges.ToLookup(Key);
        var previousNodes = beforeNodes.ToLookup(node => node.NodeId);
        var reuse = new Dictionary<Node, Node>();
        for (var index = 0; index < nodes.Count; index++)
        {
            var current = nodes[index];
            var candidates = previousNodes[current.NodeId].Take(2).ToArray();
            if (candidates.Length != 1 || candidates[0].IsPython != current.IsPython)
                continue;
            var previous = candidates[0];
            if (ReferenceEquals(previous, current))
                continue;
            reuse.Add(current, previous);
            nodes[index] = previous;
        }

        var remapped = new Dictionary<GraphTransitionKey, GraphTransitionKey>();
        var oldKeys = beforeEdges.Select(GraphCanvas.TransitionKey).ToLookup(key => key);
        for (var index = 0; index < edges.Count; index++)
        {
            var current = edges[index];
            var shape = Key(current);
            var candidates = oldEdges[shape].Take(2).ToArray();
            var start = reuse.GetValueOrDefault(current.Start, current.Start);
            var end = reuse.GetValueOrDefault(current.End, current.End);
            var visual = current.VisualSource is { } source ? reuse.GetValueOrDefault(source, source) : null;
            if (candidates.Length == 1 && newEdges[shape].Count() == 1)
            {
                var previous = candidates[0];
                var before = GraphCanvas.TransitionKey(previous);
                var after = GraphCanvas.TransitionKey(current);
                if (oldKeys[before].Count() == 1)
                    remapped[before] = after;
                previous.RefreshSource(current, start, end, visual);
                edges[index] = previous;
            }
            else
                current.RefreshSource(current, start, end, visual);
        }
        foreach (var (current, previous) in reuse)
            previous.RefreshSource(current, refreshPreviews);
        layout.TransitionComments = (layout.TransitionComments ?? []).Select(comment =>
            remapped.TryGetValue(comment.Key, out var key) ? comment with { Key = key } : comment).ToList();
        layout.ManualEdgeRoutes = (layout.ManualEdgeRoutes ?? []).Select(route =>
            remapped.TryGetValue(route.Key, out var key) ? route with { Key = key } : route).ToList();
    }
}
