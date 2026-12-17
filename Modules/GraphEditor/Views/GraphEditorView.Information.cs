using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using RenPyVisualScriptMVVM.Modules.Editors.Services;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Views;

public partial class GraphEditorView
{
    private sealed record LabelRow(string Caption, Node? Node, LabelRow[] Children)
    {
        public bool IsFile => Node is null;
        public bool IsScene => Node is not null;
        public override string ToString() => Caption;
    }

    private sealed record GraphProblem(Node Node, string Text)
    {
        public override string ToString() => Text;
    }

    private readonly DispatcherTimer _hoverDelay = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private Node? _hoverCard;
    private bool _updatingLabelList;
    private GraphProblem[] _graphProblems = [];
    private int _cycleCount;
    private LabelRow[] _labelRows = [];
    private static readonly Regex SceneExit = new(@"^return(?:\s|$)|^\$\s*renpy\s*\.\s*(?:quit|full_restart)\s*\(");

    private void InitializeInformationPane()
    {
        GraphCanvas.PointerMoved += (_, args) =>
        {
            var card = GraphCanvas.PreviewCardAt(args.GetPosition(GraphCanvas));
            if (ReferenceEquals(_hoverCard, card))
                return;
            HideHover();
            _hoverCard = card;
            if (card is not null)
                _hoverDelay.Start();
        };
        GraphCanvas.AddHandler(PointerPressedEvent, (_, _) => HideHover(), RoutingStrategies.Tunnel);
        GraphCanvas.PointerExited += (_, _) => HideHover();
        GraphCanvas.PointerWheelChanged += (_, _) => HideHover();
        GraphCanvas.DetachedFromVisualTree += (_, _) => HideHover();
        GraphCanvas.PreviewsChanged += () => { if (HoverScenePanel.IsVisible) UpdateHover(); };
        _hoverDelay.Tick += (_, _) => { _hoverDelay.Stop(); UpdateHover(); };
        GraphCanvas.SelectionChanged += (_, _) => SyncRightLabelSelection();
        GraphCanvas.ChapterScopeChanged += (_, _) => RefreshRightLabels();
    }

    private void HideHover()
    {
        _hoverDelay.Stop();
        _hoverCard = null;
        HoverScenePanel.IsVisible = false;
        HoverSceneImage.Background = null;
    }

    private void UpdateHover()
    {
        if (_hoverCard is not { } node || !GraphCanvas.Nodes.Contains(node) || !GraphCanvas.IsStoryNodeShown(node))
        {
            HideHover();
            return;
        }
        var lines = node.BodyLines.Select(line => SayLineRegex.Match(line))
            .Where(match => match.Success && IsDialogueMatch(match)).ToArray();
        var background = node.BodyLines.Select(line => line.Trim())
            .FirstOrDefault(line => line.StartsWith("scene ", StringComparison.Ordinal))?[6..];
        var speakers = lines.Select(line => line.Groups["speaker"].Value).Where(name => name.Length > 0)
            .Select(FormatSpeaker).Distinct().ToArray();
        var targets = _subscribedViewModel?.Snapshot?.Links.Where(link => link.Source == (node.OriginalName ?? node.Title) &&
            link.Line >= node.SourceStartLine && link.Line <= node.SourceEndLine &&
            _subscribedViewModel.ProjectPath is not null && node.SourceFilePath is not null &&
            link.FileName == RelativePath(_subscribedViewModel, node.SourceFilePath))
            .Select(link => link.Target.Length == 0 ? "неизвестная цель" : link.Target)
            .Where(target => target != "(inline branch)").ToArray() ?? [];
        HoverSceneTitle.Text = node.Title;
        HoverSceneImage.Background = GraphCanvas.GetNodePreview(node);
        HoverSceneImage.IsVisible = HoverSceneImage.Background is not null;
        var file = _subscribedViewModel is { ProjectPath: not null } vm && node.SourceFilePath is { } path
            ? RelativePath(vm, path) : "";
        var excerpt = lines.Take(4).Select(line =>
        {
            var speaker = line.Groups["speaker"].Value;
            var text = StripRenPyTextTags(line.Groups["text"].Value);
            return speaker.Length == 0 ? text : $"{FormatSpeaker(speaker)} — {text}";
        });
        HoverSceneText.Text = string.Join(Environment.NewLine, new[] { file,
            $"Фон: {background ?? "—"}",
            $"Реплик: {lines.Length}",
            $"Персонажи: {(speakers.Length == 0 ? "—" : string.Join(", ", speakers))}",
            $"Переходы ({targets.Length}): {(targets.Length == 0 ? "—" : string.Join(", ", targets.Distinct().Take(8)))}" }.Concat(excerpt));
        HoverScenePanel.IsVisible = true;
    }

    private void SelectRightPane(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string pane })
            OpenRightPane(pane);
    }

    private void OpenRightPane(string pane)
    {
        foreach (var button in InspectorTabs.Children.OfType<Button>())
        {
            button.Classes.Set("active", Equals(button.Tag, pane));
            if (Equals(button.Tag, pane))
                InspectorTitle.Text = Avalonia.Automation.AutomationProperties.GetName(button)?.ToUpperInvariant();
        }
        var leavingPaths = RightPaths.IsVisible && pane != "paths";
        RightLabels.IsVisible = pane == "labels";
        RightDiagnostics.IsVisible = pane == "diagnostics";
        RightInfo.IsVisible = pane == "info";
        RightPaths.IsVisible = pane == "paths";
        RightProperties.IsVisible = pane == "properties";
        RightHistory.IsVisible = pane == "history";
        if (leavingPaths)
            ClearReachable();
        RefreshHistoryPanel();
    }

    private void RightLabelFilterChanged(object? sender, RoutedEventArgs e) => RefreshRightLabels();

    private void RefreshRightLabels()
    {
        if (RightLabelTree is null || RightLabelList is null || GraphCanvas is null || _updatingLabelList)
            return;
        var query = (RightLabelQuery.Text ?? "").Trim();
        var warnings = _warningNodes;
        var nodes = GraphCanvas.Nodes.Where(node => node.IsLabel).ToArray();
        string FileName(Node node) => _subscribedViewModel is { ProjectPath: not null } vm && node.SourceFilePath is { } path
            ? RelativePath(vm, path) : "Без файла";
        _labelRows = nodes.Where(node => (RightWarningsOnly.IsChecked != true || warnings.Contains(node)) &&
                (RightVisibleOnly.IsChecked != true || GraphCanvas.IsStoryNodeShown(node)) &&
                (query.Length == 0 || node.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 FileName(node).Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 node.Tags.Any(tag => tag.Contains(query, StringComparison.OrdinalIgnoreCase))))
            .OrderBy(node => node.Title, StringComparer.OrdinalIgnoreCase)
            .Select(node => new LabelRow(warnings.Contains(node) ? $"⚠ {node.Title}" : node.Title, node, [])).ToArray();
        _updatingLabelList = true;
        try
        {
            LabelCount.Text = _labelRows.Length.ToString();
            NoLabels.IsVisible = _labelRows.Length == 0;
            RightLabelTree.IsVisible = RightTreeToggle.IsChecked == true;
            RightLabelList.IsVisible = !RightLabelTree.IsVisible;
            RightLabelList.ItemsSource = _labelRows;
            RightLabelTree.ItemsSource = _labelRows.GroupBy(row => FileName(row.Node!)).OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
                .Select(group => new LabelRow(group.Key, null, group.ToArray())).ToArray();
        }
        finally { _updatingLabelList = false; }
        SyncRightLabelSelection();
        RefreshGraphInformation();
    }

    private void SyncRightLabelSelection()
    {
        if (_updatingLabelList || RightLabelList is null || RightLabelTree is null)
            return;
        _updatingLabelList = true;
        try
        {
            var row = _labelRows.FirstOrDefault(item => item.Node == GraphCanvas.SelectedNode);
            RightLabelList.SelectedItem = row;
            RightLabelTree.SelectedItem = row;
        }
        finally { _updatingLabelList = false; }
    }

    private LabelRow? CurrentLabelRow => (RightLabelTree.IsVisible ? RightLabelTree.SelectedItem : RightLabelList.SelectedItem) as LabelRow;

    private void RightLabelSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (!_updatingLabelList && CurrentLabelRow?.Node is { } node)
            GraphCanvas.SelectedNode = node;
    }

    private void RightLabelFocused(object? sender, TappedEventArgs e)
    {
        if (CurrentLabelRow?.Node is { } node)
            FocusInformationNode(node);
    }

    private void RightLabelContext(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control control)
            return;
        var row = e.Source is Control source
            ? (source as ListBoxItem ?? source.FindAncestorOfType<ListBoxItem>())?.DataContext as LabelRow ??
              (source as TreeViewItem ?? source.FindAncestorOfType<TreeViewItem>())?.DataContext as LabelRow
            : null;
        if ((row ?? CurrentLabelRow)?.Node is not { } node)
            return;
        var focus = new MenuItem { Header = "Показать на холсте" };
        focus.Click += (_, _) => FocusInformationNode(node);
        var code = new MenuItem { Header = "Открыть исходник", IsEnabled = node.SourceFilePath is not null };
        code.Click += (_, _) => { GraphCanvas.SelectedNode = node; GraphCanvas.NavigateToSelectedDeclaration(); };
        new ContextMenu { ItemsSource = new[] { focus, code } }.Open(control);
        e.Handled = true;
    }

    private void FocusInformationNode(Node node)
    {
        GraphCanvas.RevealNodeSection(node);
        NavigateToGraphNode(node);
    }

    private void RightProblemFocused(object? sender, TappedEventArgs e)
    {
        if (RightDiagnostics.SelectedItem is GraphProblem issue)
            FocusInformationNode(issue.Node);
    }

    private void RightProblemSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (RightDiagnostics.SelectedItem is GraphProblem issue)
            GraphCanvas.SelectedNode = issue.Node;
    }

    private void RefreshGraphDiagnostics()
    {
        HideHover();
        var nodes = GraphCanvas.Nodes;
        var labels = nodes.Where(node => node.IsLabel).ToArray();
        var edges = GraphCanvas.Edges;
        var cycles = StoryGraphAnalysis.Analyze(nodes, edges, null).Cycles;
        _cycleCount = cycles.Count;
        var problems = new List<GraphProblem>();
        var warnings = new HashSet<Node>();
        var incoming = edges.ToLookup(edge => edge.End, edge => edge.Start);
        var outgoing = edges.ToLookup(edge => edge.Start, edge => edge.End);
        var documents = _subscribedViewModel?.Snapshot?.Documents.ToDictionary(document => document.Path, StringComparer.Ordinal);
        var exits = ReachBack(labels.Where(HasExit));
        var unknown = ReachBack(nodes.Where(node => node.UnconnectedOutputs.Any(output => output.Link.Target != "(inline branch)")));
        foreach (var cycle in cycles)
        {
            var anchor = cycle.FirstOrDefault(node => node.IsLabel) ?? cycle[0];
            var names = string.Join(", ", cycle.Take(6).Select(node => node.Title));
            problems.Add(new GraphProblem(anchor, cycle.Length == 1 ? $"Петля · {names}" : $"Циклическая компонента · {names}"));
            if (!cycle.Any(exits.Contains))
            {
                warnings.UnionWith(cycle);
                var members = cycle.ToHashSet();
                var leavesCycle = cycle.Any(node => outgoing[node].Any(target => !members.Contains(target)));
                var message = cycle.Any(unknown.Contains) ? "Выход или завершение неизвестны" :
                    leavesCycle ? "Завершение после выхода не обнаружено" : "Выход из цикла не обнаружен";
                problems.Add(new GraphProblem(anchor, $"⚠ {message} · {names}"));
            }
        }
        foreach (var label in labels.Where(label => !exits.Contains(label) && !warnings.Contains(label)))
        {
            warnings.Add(label);
            problems.Add(new GraphProblem(label, unknown.Contains(label) ? $"⚠ Цель или завершение неизвестны · {label.Title}" :
                $"⚠ Завершение не обнаружено · {label.Title}"));
        }
        _graphProblems = problems.ToArray();
        _warningNodes = warnings;
        RightDiagnostics.ItemsSource = _graphProblems;
        GraphCanvas.SetDiagnosticSections(warnings);
        RefreshRightLabels();

        HashSet<Node> ReachBack(IEnumerable<Node> roots)
        {
            var seen = roots.ToHashSet();
            var queue = new Queue<Node>(seen);
            while (queue.TryDequeue(out var node))
                foreach (var parent in incoming[node])
                    if (seen.Add(parent))
                        queue.Enqueue(parent);
            return seen;
        }

        bool HasExit(Node node)
        {
            if (_subscribedViewModel is not { ProjectPath: not null } vm || node.SourceFilePath is not { } path ||
                documents?.GetValueOrDefault(RelativePath(vm, path)) is not { } document)
                return false;
            int? python = null;
            var statements = document.Statements;
            var first = 0;
            var end = statements.Count;
            while (first < end)
            {
                var middle = first + (end - first) / 2;
                if (statements[middle].Line <= node.SourceStartLine)
                    first = middle + 1;
                else
                    end = middle;
            }
            for (var index = first; index < statements.Count && statements[index].Line <= node.SourceEndLine; index++)
            {
                var statement = statements[index];
                if (statement.Indent <= python)
                    python = null;
                if (ScriptDocument.IsPythonBlock(statement))
                    python = statement.Indent;
                else if (python is null && SceneExit.IsMatch(statement.Code))
                    return true;
            }
            return false;
        }
    }

    private HashSet<Node> _warningNodes = [];

    private void RefreshGraphInformation()
    {
        if (RightInfo is null)
            return;
        var nodes = GraphCanvas.Nodes.Count(node => !node.IsLinkConnector);
        RightInfo.Text = $"Узлы: {GraphCanvas.VisibleCardCount} / {nodes}\n" +
            $"Грани: {GraphCanvas.VisibleLinkCount} / {GraphCanvas.Edges.Count}\n" +
            $"Физические файлы: {GraphCanvas.VisibleFileCount} / {GraphCanvas.PhysicalFileCount}\n" +
            $"Области: {GraphCanvas.VisibleSectionCount} / {GraphCanvas.Regions.Count}\n" +
            $"Метки в списке: {_labelRows.Length} / {GraphCanvas.Nodes.Count(node => node.IsLabel)}\n" +
            $"Циклические компоненты: {_cycleCount}\nПредупреждения: {_graphProblems.Count(issue => issue.Text.StartsWith('⚠'))}";
    }

    private void ShowReachable(object? sender, RoutedEventArgs e)
    {
        if (GraphCanvas.SelectedNode is not { IsLabel: true } node)
        {
            RightPathsText.Text = "Выберите исходную метку.";
            return;
        }
        var reachable = StoryGraphAnalysis.ReachableFrom(GraphCanvas.Edges, node);
        GraphCanvas.HighlightAnalysis(reachable, dimEdges: true);
        RightPathsText.Text = $"{node.Title} · достижимых меток: {reachable.Count(item => item.IsLabel)}";
    }

    private void ClearReachable(object? sender, RoutedEventArgs e) => ClearReachable();

    private void ClearReachable()
    {
        GraphCanvas.HighlightAnalysis(null);
        RightPathsText.Text = "Анализ статической достижимости от выбранной метки.";
    }
}
