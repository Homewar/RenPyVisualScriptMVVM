using System;
using System.Collections.Generic;
using System.Linq;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;

public partial class GraphCanvas
{
    private readonly List<GraphTransitionComment> _transitionComments = new();

    internal static string[] NormalizeSceneTags(IEnumerable<string> tags) => tags
        .Where(tag => !string.IsNullOrWhiteSpace(tag)).Select(tag => tag.Trim())
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public bool SetSceneTags(Node node, IEnumerable<string> tags)
    {
        if (!Nodes.Contains(node) || IsDerivedNode(node))
            return false;
        var normalized = NormalizeSceneTags(tags);
        if (node.Tags.SequenceEqual(normalized, StringComparer.Ordinal))
            return false;
        BeginRegionEdit();
        node.Tags = normalized;
        NotifyGraphChanged();
        return true;
    }

    private static GraphWalkPoint TransitionEndpoint(Node node) => node.ConnectorKey is { } key
        ? new GraphWalkPoint(Guid.Empty, key) : new GraphWalkPoint(node.NodeId, null);

    internal static GraphTransitionKey TransitionKey(Edge edge)
    {
        var link = edge.SourceLink;
        // Menu captions disambiguate parallel choices. Label names are already represented by endpoint IDs.
        var variant = link?.Kind == "menu" ? link.Description
            : link?.Kind == "branch" ? link.Description.Split('→', 2)[0].Trim() : null;
        var kind = link?.Kind ?? (edge.Start.IsGeneratedManually && !IsDerivedNode(edge.End) ? "jump" : null);
        var transfer = link?.TransferKind ?? (kind == "jump" ? "jump" : null);
        return new GraphTransitionKey(TransitionEndpoint(edge.Start), TransitionEndpoint(edge.End), kind, transfer, variant,
            edge.Transition?.Id);
    }

    internal GraphTransitionKey? CaptureSelectedTransition() =>
        _selectedEdge is { } edge && CanAnnotateTransition(edge) ? TransitionKey(edge) : null;

    internal void RestoreTransitionSelection(GraphTransitionKey key)
    {
        var visible = _shownEdges.Where(edge => TransitionKey(edge) == key).Take(2).ToArray();
        if (visible.Length == 1 && CanAnnotateTransition(visible[0]))
            SelectedEdge = visible[0];
    }

    public bool CanAnnotateTransition(Edge edge)
    {
        if (!Edges.Contains(edge))
            return false;
        var key = TransitionKey(edge);
        return Edges.Count(candidate => candidate.Start == edge.Start && candidate.End == edge.End &&
            TransitionKey(candidate) == key) == 1;
    }

    public string TransitionComment(Edge edge)
    {
        if (!CanAnnotateTransition(edge))
            return "";
        return _transitionComments.FirstOrDefault(comment => comment.Key == TransitionKey(edge))?.Text ?? "";
    }

    public bool SetTransitionComment(Edge edge, string text)
    {
        if (!CanAnnotateTransition(edge))
            return false;
        var key = TransitionKey(edge);
        var previous = _transitionComments.FindIndex(item => item.Key == key);
        var value = text.Trim();
        if (previous < 0 && value.Length == 0 || previous >= 0 && _transitionComments[previous].Text == value)
            return false;
        BeginRegionEdit();
        if (previous >= 0)
            _transitionComments.RemoveAt(previous);
        if (value.Length > 0)
            _transitionComments.Add(new GraphTransitionComment(key, value));
        NotifyGraphChanged();
        return true;
    }

    private void MoveTransitionComment(Edge original, Edge replacement)
    {
        if (!CanAnnotateTransition(original))
            return;
        var key = TransitionKey(original);
        var index = _transitionComments.FindIndex(item => item.Key == key);
        var updated = TransitionKey(replacement);
        if (index >= 0 && !_transitionComments.Any(item => item.Key == updated))
            _transitionComments[index] = _transitionComments[index] with { Key = updated };
    }

    public void LoadTransitionComments(IEnumerable<GraphTransitionComment> comments)
    {
        _transitionComments.Clear();
        var current = Edges.Select(TransitionKey).ToLookup(key => key with { TransitionId = null });
        _transitionComments.AddRange(comments.Where(item => item?.Key is not null && !string.IsNullOrWhiteSpace(item.Text))
            .Select(item => item.Key.TransitionId == null && current[item.Key].Count() == 1
                ? item with { Key = current[item.Key].First() } : item)
            .DistinctBy(item => item.Key));
    }

    internal void NormalizeUniqueTransitionKeys(GraphViewState layout)
    {
        var known = Edges.Select(TransitionKey).ToLookup(key => key with { TransitionId = null });
        GraphTransitionKey DurableKey(GraphTransitionKey key)
        {
            var signature = key with { TransitionId = null };
            return known[signature].Count() == 1 && known[signature].Contains(key) ? signature : key;
        }
        layout.TransitionComments = layout.TransitionComments.Select(comment => comment with { Key = DurableKey(comment.Key) }).ToList();
        layout.ManualEdgeRoutes = layout.ManualEdgeRoutes.Select(route => route with { Key = DurableKey(route.Key) }).ToList();
    }
}
