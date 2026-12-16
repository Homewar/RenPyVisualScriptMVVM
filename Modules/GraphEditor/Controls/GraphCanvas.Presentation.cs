using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;

public partial class GraphCanvas
{
    private static readonly HashSet<string> TechnicalLabels = new(StringComparer.Ordinal)
    {
        "quit", "after_load", "before_load", "splashscreen", "before_main_menu", "main_menu", "after_warp",
        "hide_windows", "main_menu_screen", "load_screen", "save_screen", "preferences_screen", "joystick_preferences_screen"
    };

    private HashSet<Node> _shownNodes = new();
    private HashSet<Guid> _shownDocuments = new();
    private HashSet<Guid> _occupiedSections = new();
    private Edge[] _shownEdges = [];
    private Dictionary<Edge, Point[]> _drawnEdges = new();
    private ILookup<Node, Edge> _deferredIncoming = Enumerable.Empty<Edge>().ToLookup(edge => edge.End);
    private ILookup<Node, Edge> _deferredOutgoing = Enumerable.Empty<Edge>().ToLookup(edge => edge.Start);
    private bool _showTechnicalItems;

    private HashSet<Node>? _analysisNodes;
    private bool _dimEdgesOutsideAnalysis;

    public void HighlightAnalysis(IEnumerable<Node>? matches, bool dimEdges = false)
    {
        var next = matches?.ToHashSet();
        if (_dimEdgesOutsideAnalysis == dimEdges &&
            (next is null && _analysisNodes is null || next is not null && _analysisNodes?.SetEquals(next) == true))
            return;
        _analysisNodes = next;
        _dimEdgesOutsideAnalysis = dimEdges;
        RebuildChildren();
    }

    private bool IsAnalysisMatch(Node node) => _analysisNodes?.Contains(node) == true;
    private bool IsEdgeOutsideAnalysis(Edge edge) => _dimEdgesOutsideAnalysis &&
        (!IsAnalysisMatch(edge.Start) || !IsAnalysisMatch(edge.End));

    private HashSet<Edge> _walkTrail = new();

    public void HighlightWalk(IEnumerable<Edge> trail)
    {
        _walkTrail = trail.ToHashSet();
        RebuildChildren();
    }

    private Guid? _isolatedDocument;
    private HashSet<Guid>? _isolatedNodes;

    public void IsolateDocument(Guid? document)
    {
        ClearChapterScope();
        _isolatedDocument = document;
        _isolatedNodes = null;
        ApplyIsolation();
        ChapterScopeChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool IsolateSelection()
    {
        if (_selectedNodes.Count == 0)
            return false;
        ClearChapterScope();
        _isolatedNodes = _selectedNodes.Select(node => node.NodeId).ToHashSet();
        _isolatedDocument = null;
        ApplyIsolation();
        ChapterScopeChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public bool IsolateBranch()
    {
        if (_selectedNode is null)
            return false;
        ClearChapterScope();
        _isolatedDocument = null;
        _isolatedNodes = BuildReachableNodes(_selectedNode).Select(node => node.NodeId).ToHashSet();
        ApplyIsolation();
        ChapterScopeChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private void ApplyIsolation()
    {
        CloseContextMenu();
        RefreshStoryVisibility();
        if (_selectedNodes.Any(node => !_shownNodes.Contains(node)))
            ClearNodeSelection();
        else
            RebuildChildren();
    }

    public bool ShowSelectionConnectionsOnly { get; set; }
    public bool ShowAllConnections { get; set; } = true;
    public bool ShowTechnicalItems
    {
        get => _showTechnicalItems;
        set
        {
            if (_showTechnicalItems == value)
                return;
            _showTechnicalItems = value;
            CloseContextMenu();
            RefreshStoryVisibility();
            if (_selectedEdge is { } edge && !_shownEdges.Contains(edge))
                _selectedEdge = null;
            if (_selectedNodes.Any(node => !_shownNodes.Contains(node)))
                ClearNodeSelection();
            else
                RebuildChildren();
        }
    }

    public bool IsStoryNodeShown(Node node) => _shownNodes.Contains(node);
    public int VisibleLinkCount => _shownEdges.Length;

    private bool IsStoryRegionShown(GraphFileRegion region) => !region.Hidden &&
        (_isolatedDocument.HasValue || _isolatedNodes is not null || _activeGroupId.HasValue
            ? _isolatedDocument == region.DocumentId || _shownDocuments.Contains(region.DocumentId)
            : ShowTechnicalItems || region.PendingCreate || region.Missing || IsFolded(region) ||
              _shownDocuments.Contains(region.DocumentId) || !region.IsTechnicalOnly && !_occupiedSections.Contains(region.SectionId));

    private static bool IsTechnicalLabel(Node node) =>
        node.IsLabel && (node.HiddenFromStoryGraph || IsTechnicalName(node.OriginalName ?? node.Title));

    private static bool IsTechnicalName(string label)
    {
        var separator = label.IndexOf('.');
        return TechnicalLabels.Contains(separator < 0 ? label : label[..separator]);
    }

    private void RefreshStoryVisibility()
    {
        if (ShowTechnicalItems)
            _shownNodes = Nodes.ToHashSet();
        else
        {
            _shownNodes = Nodes.Where(node => !node.IsLinkConnector && !IsTechnicalLabel(node) &&
                node.SemanticNode?.EnclosingLabel is null).ToHashSet();
            IncludePythonFragments(_shownNodes, Nodes);
            foreach (var edge in Edges)
            {
                if (edge.End.IsLinkConnector && _shownNodes.Contains(edge.Start) ||
                    edge.Start.IsLinkConnector && _shownNodes.Contains(edge.End))
                {
                    if (edge.Start.IsLinkConnector)
                        _shownNodes.Add(edge.Start);
                    if (edge.End.IsLinkConnector)
                        _shownNodes.Add(edge.End);
                }
            }
        }
        var chapterMembers = ActiveChapter is { } chapter ? ChapterMembers(chapter) : null;
        if (_isolatedDocument.HasValue || _isolatedNodes is not null || chapterMembers is not null)
        {
            var scope = _shownNodes.Where(node => (chapterMembers ?? _isolatedNodes)?.Contains(node.NodeId) == true ||
                _isolatedDocument.HasValue && (node.TargetDocumentId ?? node.SourceDocumentId) == _isolatedDocument)
                .ToHashSet();
            IncludePythonFragments(scope, _shownNodes);
            foreach (var edge in Edges)
            {
                if (scope.Contains(edge.Start) && !edge.Start.IsLinkConnector &&
                    edge.End.IsLinkConnector && _shownNodes.Contains(edge.End))
                    scope.Add(edge.End);
                if (scope.Contains(edge.End) && !edge.End.IsLinkConnector &&
                    edge.Start.IsLinkConnector && _shownNodes.Contains(edge.Start))
                    scope.Add(edge.Start);
            }
            _shownNodes = scope;
        }
        _shownDocuments = _shownNodes.Where(node => node.TargetDocumentId.HasValue)
            .Select(node => node.TargetDocumentId!.Value).ToHashSet();
        _occupiedSections = Nodes.Where(node => node.AssignedSection.HasValue).Select(node => node.AssignedSection!.Value).ToHashSet();
        _shownEdges = Edges.Where(edge => _shownNodes.Contains(edge.Start) &&
            _shownNodes.Contains(edge.DisplayStart) && _shownNodes.Contains(edge.End)).ToArray();
        ApplyFoldedVisibility();
    }

    private static void IncludePythonFragments(HashSet<Node> scope, IEnumerable<Node> candidates)
    {
        var owners = scope.Where(node => node.IsLabel).Select(node => node.NodeId).ToHashSet();
        scope.UnionWith(candidates.Where(node => node.SemanticNode?.EnclosingLabel is { } owner && owners.Contains(owner.Id)).ToArray());
    }

    private void PrepareConnectionDisplay()
    {
        EnsureEdgeRoutes();
        var documents = _shownNodes.ToDictionary(node => node, node => node.TargetDocumentId ?? node.SourceDocumentId);
        foreach (var edge in _shownEdges.Where(edge => !HasSectionPort(edge) && !edge.Start.IsLinkConnector && edge.End.IsLinkConnector))
            documents[edge.End] ??= documents[edge.Start];

        bool Nearby(Edge edge)
        {
            if (HasSectionPort(edge))
                return true;
            var from = edge.DisplayStart;
            var to = edge.End;
            if (from == to || documents[from] != documents[to])
                return false;
            var a = _portLayout.Output(edge).Center;
            var b = _portLayout.Input(edge).Center;
            return b.X - a.X is >= 18 and <= 175 && Math.Abs(b.Y - a.Y) <= 175 ||
                to.UpPoint.Y - from.DownPoint.Y is >= 14 and <= 110 && Math.Abs(to.X - from.X) <= 56;
        }

        bool Emphasized(Edge edge) => IsRouteSelected(edge) || _walkTrail.Contains(edge);
        bool Included(Edge edge) => !ShowSelectionConnectionsOnly || _selectedNodes.Count == 0 ||
            IsEdgeIncidentToSelection(edge) || Emphasized(edge);

        var visible = _shownEdges.Where(Included).ToArray();
        _drawnEdges = visible.Where(edge => ShowAllConnections || Emphasized(edge) || GetManualRoute(edge) is not null || Nearby(edge))
            .ToDictionary(edge => edge, edge => _routeCache.Paths[edge]);

        var deferred = visible.Where(edge => !_drawnEdges.ContainsKey(edge)).ToArray();
        _deferredIncoming = deferred.ToLookup(edge => edge.End);
        _deferredOutgoing = deferred.ToLookup(edge => edge.DisplayStart);
    }

    private bool HasConnectionBadges(Node node) => _viewportScale >= (IsDerivedNode(node) ? .62 : .52) && !_isViewportNavigating &&
        (_deferredIncoming.Contains(node) || _deferredOutgoing.Contains(node));

    private static readonly IBrush BadgeSurface = Brush.Parse("#192633");
    private static readonly IBrush BadgeBorder = Brush.Parse("#59758C");
    private static readonly IBrush BadgeText = Brush.Parse("#CDE7FB");

    private void DrawConnectionBadges(Node node)
    {
        if (!HasConnectionBadges(node))
            return;

        var left = ToScreen(node.LeftPoint).X;
        var right = ToScreen(node.RightPoint).X;
        var bottom = ToScreen(node.DownPoint).Y;
        var incoming = _deferredIncoming[node].ToArray();
        var outgoing = _deferredOutgoing[node].ToArray();
        AddBadge(incoming, incomingDirection: true);
        AddBadge(outgoing, incomingDirection: false);

        void AddBadge(Edge[] edges, bool incomingDirection)
        {
            if (edges.Length == 0)
                return;
            var direction = incomingDirection ? "Входящие" : "Исходящие";
            var width = Math.Max(27, 44 * _viewportScale);
            var height = Math.Max(14, 19 * _viewportScale);
            var button = new Button
            {
                Classes = { "graphConnectionBadge" },
                DataContext = node, Width = width, Height = height,
                Content = incomingDirection ? $"← {edges.Length}" : $"{edges.Length} →",
                FontSize = Math.Max(9, 10.5 * _viewportScale), Background = BadgeSurface,
                BorderBrush = BadgeBorder, BorderThickness = new Thickness(1), Foreground = BadgeText,
                CornerRadius = new CornerRadius(4), Focusable = true
            };
            Avalonia.Automation.AutomationProperties.SetName(button, $"{direction} ({edges.Length}): {node.Title}");
            ToolTip.SetTip(button, $"{direction} · " + string.Join(", ", edges
                .Select(edge => incomingDirection ? edge.Start.Title : edge.End.Title).Distinct().Take(5)));

            var flyout = new MenuFlyout();
            foreach (var edge in edges)
                flyout.Items.Add(BuildTransitionMenuItem(edge, incomingDirection, showActions: false));
            button.Flyout = flyout;
            Children.Add(button);
            SetLeft(button, incomingDirection ? left + 8 * _viewportScale : right - width - 8 * _viewportScale);
            SetTop(button, bottom - height - 5 * _viewportScale);
        }
    }

    private MenuItem BuildTransitionMenuItem(Edge edge, bool incoming, bool showActions = true)
    {
        var other = incoming ? edge.DisplayStart : edge.End;
        var file = Path.GetFileName(other.SourceFilePath);
        var choice = edge.SourceLink is { Kind: "menu" or "branch" } link ? $" · {link.Description}" : "";
        var item = new MenuItem { Header = other.Title + (string.IsNullOrEmpty(file) ? "" : $" ({file})") + choice };
        if (!showActions)
        {
            item.Click += (_, _) => Follow();
            return item;
        }

        var follow = new MenuItem { Header = "Перейти к узлу" };
        follow.Click += (_, _) => Follow();
        var reveal = new MenuItem { Header = "Показать линию" };
        reveal.Click += (_, _) =>
        {
            CloseContextMenu();
            SelectedEdge = edge;
        };
        item.Items.Add(follow);
        item.Items.Add(reveal);
        return item;

        void Follow()
        {
            CloseContextMenu();
            SelectedNode = other;
            FocusWorldPoint(other.Position);
        }
    }

    private MenuItem BuildTransitionsMenu(Node node)
    {
        var item = new MenuItem { Header = "Переходы" };
        foreach (var edge in _shownEdges.Where(edge => edge.Start == node || edge.DisplayStart == node || edge.End == node))
            item.Items.Add(BuildTransitionMenuItem(edge, edge.End == node && edge.DisplayStart != node));
        item.IsEnabled = item.Items.Count > 0;
        return item;
    }

    private MenuItem BuildVisibilityMenu(Node node)
    {
        var item = new MenuItem
        {
            Header = node.HiddenFromStoryGraph
                ? "Вернуть в сюжетный вид"
                : "Скрыть из графа",
            IsEnabled = (node.OriginalName ?? node.Title) != "start" && !IsTechnicalName(node.OriginalName ?? node.Title)
        };
        item.Click += (_, _) =>
        {
            CloseContextMenu();
            BeginRegionEdit();
            node.HiddenFromStoryGraph = !node.HiddenFromStoryGraph;
            ClearNodeSelection();
            NotifyGraphChanged();
        };
        return item;
    }
}
