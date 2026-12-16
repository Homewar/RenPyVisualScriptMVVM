using System.Collections.Generic;
using System.Linq;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

internal static class StoryGraphAnalysis
{
    internal sealed record Result(HashSet<Node> Reachable, IReadOnlyList<Node[]> Cycles);

    public static HashSet<Node> ReachableFrom(IEnumerable<Edge> edges, Node entry)
    {
        var reachable = new HashSet<Node>();
        Visit(entry, edges.ToLookup(edge => edge.Start, edge => edge.End), reachable);
        return reachable;
    }

    public static Result Analyze(IEnumerable<Node> nodes, IEnumerable<Edge> edges, Node? entry)
    {
        var outgoing = edges.ToLookup(edge => edge.Start, edge => edge.End);
        var incoming = edges.ToLookup(edge => edge.End, edge => edge.Start);
        var reachable = new HashSet<Node>();
        if (entry is not null)
            Visit(entry, outgoing, reachable);

        // Finish each DFS branch before adding its parent to the reverse traversal order.
        var order = new List<Node>();
        var visited = new HashSet<Node>();
        var pending = new Stack<(Node Node, bool Finished)>();
        foreach (var root in nodes)
        {
            pending.Push((root, false));
            while (pending.TryPop(out var item))
            {
                if (item.Finished)
                {
                    order.Add(item.Node);
                    continue;
                }
                if (!visited.Add(item.Node))
                    continue;
                pending.Push((item.Node, true));
                foreach (var next in outgoing[item.Node])
                    if (!visited.Contains(next))
                        pending.Push((next, false));
            }
        }

        visited.Clear();
        var cycles = new List<Node[]>();
        for (var index = order.Count - 1; index >= 0; index--)
        {
            var root = order[index];
            if (visited.Contains(root))
                continue;
            var component = Visit(root, incoming, visited);
            if (component.Length > 1 || component.Length == 1 && outgoing[root].Contains(root))
                cycles.Add(component);
        }
        return new Result(reachable, cycles);
    }

    private static Node[] Visit(Node root, ILookup<Node, Node> links, HashSet<Node> visited)
    {
        var component = new List<Node>();
        var pending = new Stack<Node>();
        if (visited.Add(root))
            pending.Push(root);
        while (pending.TryPop(out var node))
        {
            component.Add(node);
            foreach (var next in links[node])
                if (visited.Add(next))
                    pending.Push(next);
        }
        return component.ToArray();
    }
}
