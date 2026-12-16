using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;

public partial class GraphCanvas
{
    private sealed record RegionValues(GraphFileRegion Region, Rect Bounds, string Color, bool Hidden, string? RenameTo,
        double MinimumWidth, double MinimumHeight, bool Locked);
    private sealed record NodeValues(Node Node, Point Position, Guid? Target, Guid? Section, string Name,
        bool Hidden, string Status, bool Locked, string? Route, string[] Tags);
    private sealed record EdgeValues(Edge Edge, (ConnectorPosition, ConnectorPosition)? Ports);
    private sealed record RegionState(RegionValues[] Regions, NodeValues[] Nodes, Node[] Deleted, EdgeValues[] Edges,
        StoryRoute[] Routes, GraphNote[] Notes, GraphTransitionComment[] Comments, GraphBookmark[] Bookmarks,
        GraphWalkScenario[] Scenarios, GraphManualEdgeRoute[] ManualEdges, bool StoryFlow);

    private GraphHistory<DraftDelta> _draftHistory = new();
    private RegionState? _beforeEdit;
    private string? _draftTitle;

    internal bool HasDraftUndo => _draftHistory.Position > 0;
    internal int DraftPosition => _draftHistory.Position;
    internal string[] DraftTitles => _draftHistory.Entries.Select(delta => delta.Title).ToArray();
    internal event Action? DraftEdited;

    private RegionState CaptureRegionState() => new(
        Regions.Select(region => new RegionValues(region, RegionBounds(region), region.Color, region.Hidden,
            region.PendingRenameTo, region.MinimumWidth, region.MinimumHeight, region.IsPositionLocked)).ToArray(),
        Nodes.Select(node => new NodeValues(node, node.Position, node.TargetDocumentId, node.SectionId, node.Title,
            node.HiddenFromStoryGraph, node.LabelStatus, node.IsPositionLocked, node.RouteName, node.Tags.ToArray())).ToArray(),
        DeletedScriptNodes.ToArray(), Edges.Select(edge => new EdgeValues(edge,
            _edgeConnectorMap.TryGetValue(edge, out var ports) ? ports : null)).ToArray(),
        Routes.Select(route => new StoryRoute { Name = route.Name, NodeTitles = route.NodeTitles.ToList() }).ToArray(),
        Notes.Select(note => note.Copy()).ToArray(), _transitionComments.ToArray(), Bookmarks.ToArray(),
        WalkScenarios.ToArray(), _manualEdgeRoutes.Values.ToArray(), StoryFlowLayout);

    public void BeginRegionEdit(string? title = null)
    {
        if (_beforeEdit is not null)
            return;
        _beforeEdit = CaptureRegionState();
        _draftTitle = title;
    }

    private void EndRegionEdit()
    {
        if (_beforeEdit is not { } before)
            return;
        var delta = new DraftDelta(before, CaptureRegionState(), _draftTitle);
        _beforeEdit = null;
        _draftTitle = null;
        if (delta.IsEmpty)
            return;
        _draftHistory.Add(delta);
        DraftEdited?.Invoke();
    }

    public void ClearRegionHistory()
    {
        _draftHistory = new GraphHistory<DraftDelta>();
        _beforeEdit = null;
        _draftTitle = null;
        DeletedScriptNodes.Clear();
    }

    public bool UndoRegionEdit(bool redo)
    {
        EndRegionEdit();
        var target = DraftPosition + (redo ? 1 : -1);
        if (target < 0 || target > _draftHistory.Entries.Count)
            return false;
        CaptureDraftReplay()(target)();
        return true;
    }

    internal Func<int, Action> CaptureDraftReplay()
    {
        var history = _draftHistory;
        var state = CaptureRegionState();
        var position = history.Position;
        return target =>
        {
            var projected = state;
            foreach (var delta in history.Steps(position, target))
                projected = delta.Apply(projected, target > position);
            return () =>
            {
                _draftHistory = history;
                history.MoveTo(target);
                RestoreRegionState(projected);
            };
        };
    }

    private void RestoreRegionState(RegionState state)
    {
        StopGeometryAnimation();
        StoryFlowLayout = state.StoryFlow;
        Regions.Clear();
        Nodes.Clear();
        Edges.Clear();
        DeletedScriptNodes.Clear();
        foreach (var item in state.Regions)
        {
            (item.Region.X, item.Region.Y, item.Region.Width, item.Region.Height) =
                (item.Bounds.X, item.Bounds.Y, item.Bounds.Width, item.Bounds.Height);
            item.Region.Color = item.Color;
            item.Region.Hidden = item.Hidden;
            item.Region.PendingRenameTo = item.RenameTo;
            (item.Region.MinimumWidth, item.Region.MinimumHeight, item.Region.IsPositionLocked) =
                (item.MinimumWidth, item.MinimumHeight, item.Locked);
            Regions.Add(item.Region);
        }
        foreach (var item in state.Nodes)
        {
            (item.Node.X, item.Node.Y, item.Node.TargetDocumentId) = (item.Position.X, item.Position.Y, item.Target);
            item.Node.SectionId = item.Section;
            item.Node.Title = item.Name;
            item.Node.LabelStatus = item.Status;
            item.Node.Tags = item.Tags.ToArray();
            item.Node.IsPositionLocked = item.Locked;
            item.Node.HiddenFromStoryGraph = item.Hidden;
            Nodes.Add(item.Node);
        }
        _edgeConnectorMap.Clear();
        foreach (var item in state.Edges)
        {
            Edges.Add(item.Edge);
            if (item.Ports is { } ports)
                _edgeConnectorMap[item.Edge] = ports;
        }
        DeletedScriptNodes.AddRange(state.Deleted);
        LoadRoutes(state.Routes);
        foreach (var item in state.Nodes)
            item.Node.RouteName = item.Route;
        LoadNotes(state.Notes);
        LoadTransitionComments(state.Comments);
        LoadManualEdgeRoutes(state.ManualEdges);
        Bookmarks.Clear();
        Bookmarks.AddRange(state.Bookmarks);
        WalkScenarios.Clear();
        WalkScenarios.AddRange(state.Scenarios);
        ClearNodeSelection();
        NotifyGraphChanged();
        InvalidateGeometryRoutes();
        RebuildChildren();
    }

    private sealed class DraftDelta(RegionState before, RegionState after, string? title)
    {
        private readonly ListDelta<RegionValues> _regions = new(before.Regions, after.Regions);
        private readonly ListDelta<NodeValues> _nodes = new(before.Nodes, after.Nodes,
            (left, right) => left with { Tags = right.Tags } == right && left.Tags.SequenceEqual(right.Tags));
        private readonly ListDelta<Node> _deleted = new(before.Deleted, after.Deleted);
        private readonly ListDelta<EdgeValues> _edges = new(before.Edges, after.Edges);
        private readonly ListDelta<StoryRoute> _routes = new(before.Routes, after.Routes,
            (left, right) => left.Name == right.Name && left.NodeTitles.SequenceEqual(right.NodeTitles));
        private readonly ListDelta<GraphNote> _notes = new(before.Notes, after.Notes, NotesEqual);
        private readonly ListDelta<GraphTransitionComment> _comments = new(before.Comments, after.Comments);
        private readonly ListDelta<GraphBookmark> _bookmarks = new(before.Bookmarks, after.Bookmarks);
        private readonly ListDelta<GraphWalkScenario> _scenarios = new(before.Scenarios, after.Scenarios);
        private readonly ListDelta<GraphManualEdgeRoute> _manualEdges = new(before.ManualEdges, after.ManualEdges,
            (left, right) => left.Key == right.Key && left.IsLocked == right.IsLocked && left.Waypoints.SequenceEqual(right.Waypoints));
        private readonly bool? _storyFlow = before.StoryFlow == after.StoryFlow ? null : after.StoryFlow;

        public string Title => title ?? (!_manualEdges.IsEmpty ? "Настроить маршрут перехода" :
            !_notes.IsEmpty || !_comments.IsEmpty ? "Изменить заметки или группы" :
            !_edges.IsEmpty || !_deleted.IsEmpty ? "Изменить узлы или переходы" :
            !_routes.IsEmpty ? "Изменить сюжетные маршруты" :
            !_bookmarks.IsEmpty ? "Изменить закладки" :
            !_scenarios.IsEmpty ? "Изменить сценарии прохождения" :
            !_regions.IsEmpty ? "Изменить области" : "Изменить карточки или компоновку");

        public bool IsEmpty => _regions.IsEmpty && _nodes.IsEmpty && _deleted.IsEmpty && _edges.IsEmpty &&
            _routes.IsEmpty && _notes.IsEmpty && _comments.IsEmpty && _bookmarks.IsEmpty && _scenarios.IsEmpty &&
            _manualEdges.IsEmpty && _storyFlow is null;

        public RegionState Apply(RegionState state, bool redo) => new(
            _regions.Apply(state.Regions, redo), _nodes.Apply(state.Nodes, redo), _deleted.Apply(state.Deleted, redo),
            _edges.Apply(state.Edges, redo), _routes.Apply(state.Routes, redo), _notes.Apply(state.Notes, redo),
            _comments.Apply(state.Comments, redo), _bookmarks.Apply(state.Bookmarks, redo), _scenarios.Apply(state.Scenarios, redo),
            _manualEdges.Apply(state.ManualEdges, redo),
            _storyFlow is { } flow ? flow == redo : state.StoryFlow);

        private static bool NotesEqual(GraphNote left, GraphNote right) =>
            left.GroupId == right.GroupId && left.ParentGroupId == right.ParentGroupId && left.Kind == right.Kind &&
            left.Text == right.Text && left.Color == right.Color && left.X == right.X && left.Y == right.Y &&
            left.Width == right.Width && left.Height == right.Height && left.Members.SequenceEqual(right.Members) &&
            left.Description == right.Description && left.RegionId == right.RegionId && left.Transition == right.Transition &&
            left.Collapsed == right.Collapsed && left.Emphasized == right.Emphasized &&
            left.FallbackX == right.FallbackX && left.FallbackY == right.FallbackY;
    }

    private sealed class ListDelta<T>
    {
        private sealed record Change(int Offset, T[] Removed, T[] Inserted);
        private readonly List<Change> _changes = new();
        private readonly Func<T, T, bool> _equal;

        public bool IsEmpty => _changes.Count == 0;

        public ListDelta(T[] before, T[] after, Func<T, T, bool>? equal = null)
        {
            _equal = equal ?? EqualityComparer<T>.Default.Equals;
            var common = Math.Min(before.Length, after.Length);
            var first = 0;
            while (first < common && _equal(before[first], after[first]))
                first++;

            if (before.Length != after.Length)
            {
                var suffix = 0;
                while (suffix < common - first && _equal(before[^(suffix + 1)], after[^(suffix + 1)]))
                    suffix++;
                _changes.Add(new Change(first, before[first..(before.Length - suffix)], after[first..(after.Length - suffix)]));
                return;
            }
            while (first < common)
            {
                var end = first + 1;
                while (end < common && !_equal(before[end], after[end]))
                    end++;
                _changes.Add(new Change(first, before[first..end], after[first..end]));
                first = end;
                while (first < common && _equal(before[first], after[first]))
                    first++;
            }
        }

        public T[] Apply(T[] current, bool redo)
        {
            if (IsEmpty)
                return current;
            var result = current.ToList();
            foreach (var change in Enumerable.Reverse(_changes))
            {
                var remove = redo ? change.Removed : change.Inserted;
                var insert = redo ? change.Inserted : change.Removed;
                if (change.Offset > result.Count - remove.Length ||
                    !remove.Select((item, index) => _equal(item, result[change.Offset + index])).All(matches => matches))
                    throw new IOException("Черновой шаг истории не соответствует текущему графу.");
                result.RemoveRange(change.Offset, remove.Length);
                result.InsertRange(change.Offset, insert);
            }
            return result.ToArray();
        }
    }
}
