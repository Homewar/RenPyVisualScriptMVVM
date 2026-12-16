using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Media;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;

public partial class GraphCanvas
{
    internal event Action<Point, GraphFileRegion?, bool>? NodeCreationRequested;
    internal event Action<StoryPortLayout.Port, Node?, Point, GraphFileRegion?>? WireRequested;
    internal event Action<Edge>? DetachRequested;
    internal event Action<Edge>? InsertRequested;
    internal event Action<Edge>? TransitionPropertiesRequested;
    internal event Action<Node[], bool>? NodeDeletionRequested;
    private StoryPortLayout.Port? _wirePort;

    internal GeometryPlan? PlanNewCard(Node card, GraphFileRegion target, out string? error) =>
        PlanSectionDrop(target, [card], default, out error);

    internal void SelectCreatedCard(Guid id)
    {
        if (Nodes.Find(node => node.NodeId == id) is not { } node)
            return;
        if (node.SectionId is { } section && Regions.Find(region => region.SectionId == section) is { } region && IsFolded(region))
            ToggleSection(region);
        SelectSingleNode(node);
        if (!WorldViewport.Contains(node.Bounds))
            FocusWorldPoint(node.Position);
        Focus();
    }

    internal void DeleteDraftCards(Node[] cards)
    {
        var removed = cards.Where(node => Nodes.Contains(node) && node.IsGeneratedManually && node.SourceFilePath is null).ToHashSet();
        if (removed.Count == 0)
            return;
        BeginRegionEdit();
        foreach (var edge in Edges.Where(edge => removed.Contains(edge.Start) || removed.Contains(edge.End)).ToArray())
        {
            _manualEdgeRoutes.Remove(TransitionKey(edge));
            _edgeConnectorMap.Remove(edge);
            Edges.Remove(edge);
        }
        Nodes.RemoveAll(removed.Contains);
        ClearNodeSelection();
        NotifyGraphChanged();
    }

    internal static bool CanEditEdgeSource(Edge edge) => GraphRpyExporter.CanEditLink(edge.SourceLink) &&
        edge.End.IsLabel && !edge.DisplayStart.IsPython;

    private void OnConnectorPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Rectangle { DataContext: StoryPortLayout.Port port } ||
            e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed ||
            GetSelectionMode(e.KeyModifiers) != SelectionMode.Replace || _gesturePointer is not null)
            return;
        if (_wirePort is not null)
        {
            CompleteWire(ToWorld(e.GetPosition(this)));
            e.Handled = true;
            return;
        }
        if (port.Incoming)
        {
            if (port.Edge is not { } edge || !CanEditEdgeSource(edge))
                return;
            port = DisplayOutput(edge);
        }
        if (port.Edge is { } wired ? !CanEditEdgeSource(wired) :
            port.Link is { } link ? !GraphRpyExporter.CanEditLink(link) || port.Node.IsPython :
            !port.Node.IsLabel || port.Node.CopySource is not null)
            return;

        Focus();
        _wirePort = port;
        var start = ToScreen(port.Center);
        _tempLine = CreateRoundedPath([start, start], 10, SelectedEdgeBrush, 2);
        _tempLine.IsHitTestVisible = false;
        TrackPointer(e.Pointer, MouseButton.Left, e.GetPosition(this));
        RenderFrame();
        e.Handled = true;
    }

    private void CompleteWire(Point point)
    {
        if (_wirePort is not { } port)
            return;
        HitTestNode(point, out var target);
        target ??= _shownNodes.FirstOrDefault(node => node.IsLabel &&
            _portLayout[node].Any(input => input.Incoming && input.HitBounds.Contains(point)));
        _wirePort = null;
        _tempLine = null;
        StopTrackingPointer();
        RenderFrame();
        if (target is not null && !target.IsLabel)
        {
            GeometryRejected?.Invoke("Выберите целевую метку.");
            return;
        }
        WireRequested?.Invoke(port, target, point, RegionAt(point));
    }

    private void OpenTransitionProperties(Edge edge)
    {
        SelectedEdge = edge;
        TransitionPropertiesRequested?.Invoke(edge);
    }

    private void RequestNodeDeletion(bool bypass)
    {
        var nodes = _selectedNodes.Where(node => !node.IsLinkConnector).ToArray();
        if (nodes.Length > 0)
            NodeDeletionRequested?.Invoke(nodes, bypass);
    }

    private Node[] FindChapterCards(GraphNote chapter)
    {
        var ids = ChapterMembers(chapter);
        return Nodes.Where(node => !node.IsLinkConnector && ids.Contains(node.NodeId)).ToArray();
    }

    private MenuItem BuildDeleteNodesItem(Node[] nodes, bool bypass)
    {
        var item = new MenuItem
        {
            Header = bypass ? "Удалить и переподключить…" : "Удалить узлы…",
            IsEnabled = nodes.Length > 0
        };
        item.Click += (_, _) =>
        {
            CloseContextMenu();
            NodeDeletionRequested?.Invoke(nodes, bypass);
        };
        return item;
    }
}
