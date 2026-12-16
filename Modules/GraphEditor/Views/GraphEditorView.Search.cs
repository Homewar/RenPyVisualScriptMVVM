using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Input;
using RenPyVisualScriptMVVM.Modules.Editors.Models;
using RenPyVisualScriptMVVM.Modules.Editors.Services;
using Avalonia.Interactivity;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Views;

public partial class GraphEditorView
{
    private enum SearchMode { Scenes, Diagnostics, Characters, Variables, Readiness, Branches, Tags }

    private SearchMode _searchMode;
    private ProjectStructureSnapshot? _indexedVariablesSnapshot;
    private StoryVariableIndex? _variableIndex;

    private sealed record SearchResult(Node Node, string Caption)
    {
        public override string ToString() => Caption;
    }

    private void GraphFramesChanged(object? sender, RoutedEventArgs e)
    {
        if (GraphCanvas is null || sender is not Avalonia.Controls.Primitives.ToggleButton toggle)
            return;
        GraphCanvas.ShowFileFrames = toggle.IsChecked == true;
        GraphCanvas.RebuildChildren();
    }

    private void GraphLocalConnectionsChanged(object? sender, RoutedEventArgs e)
    {
        if (GraphCanvas is null || sender is not Avalonia.Controls.Primitives.ToggleButton toggle)
            return;
        GraphCanvas.ShowSelectionConnectionsOnly = toggle.IsChecked == true;
        GraphCanvas.RebuildChildren();
    }

    private void GraphSnapChanged(object? sender, RoutedEventArgs e)
    {
        if (GraphCanvas is null)
            return;
        if (sender == SnapGridToggle)
            GraphCanvas.SnapToGrid = SnapGridToggle.IsChecked == true;
        else if (sender == SnapItemsToggle)
            GraphCanvas.SnapToItems = SnapItemsToggle.IsChecked == true;
        else if (sender == SmartGuidesToggle)
            GraphCanvas.ShowSmartGuides = SmartGuidesToggle.IsChecked == true;
    }

    private void AnnotationsChanged(object? sender, RoutedEventArgs e)
    {
        if (GraphCanvas is not null && sender is Avalonia.Controls.Primitives.ToggleButton toggle)
            GraphCanvas.SetAnnotationVisibility(toggle.IsChecked == true);
    }

    private void LockGraphSelection(object? sender, RoutedEventArgs e) => LockGraphSelection(true);
    private void UnlockGraphSelection(object? sender, RoutedEventArgs e) => LockGraphSelection(false);

    private void LockGraphSelection(bool locked)
    {
        ViewOptionsButton.Flyout?.Hide();
        if (!_saving && !GraphCanvas.SetSelectionPositionLocked(locked))
            StatsTextBlock.Text = locked ? "Выберите незакреплённые узлы" : "Выберите закреплённые узлы";
    }

    private void ArrangeGraphSelection(object? sender, RoutedEventArgs e) => ArrangeGraphSubset(false);
    private void ArrangeGraphFile(object? sender, RoutedEventArgs e) => ArrangeGraphSubset(true);

    private void ArrangeGraphSubset(bool byFile)
    {
        ViewOptionsButton.Flyout?.Hide();
        if (!_saving && !GraphCanvas.ArrangeSubset(byFile))
            StatsTextBlock.Text = byFile ? "Выберите файл с двумя или более узлами" : "Выделите два или более узлов";
    }

    private void AlignSelectionClick(object? sender, RoutedEventArgs e)
    {
        SelectionTools.Flyout?.Hide();
        if (!_saving && sender is Avalonia.Controls.Button { Tag: string value } &&
            Enum.TryParse<Controls.GraphCanvas.Alignment>(value, out var alignment))
            GraphCanvas.AlignSelection(alignment);
        GraphCanvas.Focus();
    }

    private void OpenGraphSearch(object? sender, RoutedEventArgs e)
    {
        CloseFileOverview(this, e);
        CloseBookmarks(this, e);
        CloseChapters(this, e);
        GraphSearchPanel.IsVisible = true;
        RefreshGraphSearch();
        GraphSearchText.Focus();
        GraphSearchText.SelectAll();
    }

    private void CloseGraphSearch(object? sender, RoutedEventArgs e)
    {
        GraphSearchPanel.IsVisible = false;
        GraphCanvas.HighlightAnalysis(null);
        GraphCanvas.Focus();
    }

    private void GraphSearchChanged(object? sender, RoutedEventArgs e)
    {
        if (GraphSearchPanel?.IsVisible == true)
            RefreshGraphSearch();
    }

    private void GraphSearchModeChanged(object? sender, Avalonia.Controls.SelectionChangedEventArgs e)
    {
        if (sender is not Avalonia.Controls.ComboBox combo || e.AddedItems.Count == 0)
            return;
        _searchMode = (SearchMode)combo.Items.IndexOf(e.AddedItems[0]);
        if (GraphSearchPanel?.IsVisible == true)
            RefreshGraphSearch();
    }

    private void RefreshGraphSearch()
    {
        const int displayLimit = 200;
        var query = GraphSearchText.Text?.Trim() ?? "";
        var nodes = GraphCanvas.Nodes.Where(node => node.IsLabel)
            .ToLookup(node => node.OriginalName ?? node.Title, StringComparer.Ordinal);
        var mode = _searchMode;
        var scenes = nodes.SelectMany(group => group);
        GraphSearchText.Watermark = mode switch
        {
            SearchMode.Characters => "Имя или код персонажа",
            SearchMode.Variables => "Имя переменной",
            SearchMode.Readiness => "Статус или название сцены",
            SearchMode.Tags => "Название тега",
            SearchMode.Scenes => "Метка, файл или текст сцены",
            _ => "Фильтр результатов"
        };
        IEnumerable<SearchResult> results = mode switch
        {
            SearchMode.Diagnostics => FindTransitionIssues(nodes).Concat(FindStructuralIssues(nodes))
                .Concat(FindResourceIssues(scenes)),
            SearchMode.Characters => FindSpeakers(scenes, Matches),
            SearchMode.Variables => FindVariables(scenes, Matches),
            SearchMode.Readiness => scenes.Select(node => new SearchResult(node, $"{node.Title} · {node.LabelStatus}")),
            SearchMode.Branches => FindBranches(scenes),
            SearchMode.Tags => scenes.SelectMany(node => node.Tags.Where(Matches)
                .Select(tag => new SearchResult(node, $"{node.Title} · {tag}"))),
            _ => scenes.Where(node => query.Length == 0 || Matches(node.Title) || Matches(node.SourceFilePath) ||
                    node.BodyLines.Any(Matches) || node.Tags.Any(Matches))
                .Select(node => new SearchResult(node, $"{node.Title} · {Path.GetFileName(node.SourceFilePath)}:{node.SourceStartLine}"))
        };

        if (mode is SearchMode.Diagnostics or SearchMode.Readiness or SearchMode.Branches)
            results = results.Where(result => Matches(result.Caption));
        var matches = results.OrderBy(result => result.Node.Title, StringComparer.OrdinalIgnoreCase).ToArray();
        GraphCanvas.HighlightAnalysis(mode == SearchMode.Scenes ? null : matches.Select(result => result.Node));
        GraphSearchResults.ItemsSource = matches.Take(displayLimit).ToArray();
        GraphSearchResults.SelectedIndex = matches.Length > 0 ? 0 : -1;
        GraphSearchCount.Text = matches.Length > displayLimit
            ? $"Показано {displayLimit} из {matches.Length}" : $"Найдено {matches.Length}";

        bool Matches(string? value) => value?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
    }

    private IEnumerable<SearchResult> FindSpeakers(IEnumerable<Node> scenes, Func<string?, bool> matches)
    {
        foreach (var node in scenes)
        {
            var speakers = node.BodyLines.Select(line => SayLineRegex.Match(line)).Where(IsDialogueMatch)
                .Select(match => match.Groups["speaker"].Value).Where(IsValidSpeaker)
                .Select(FormatSpeaker).Where(matches).Distinct(StringComparer.Ordinal);
            foreach (var speaker in speakers)
                yield return new SearchResult(node, $"{node.Title} · {speaker}");
        }
    }

    private IEnumerable<SearchResult> FindVariables(IEnumerable<Node> scenes, Func<string?, bool> matches)
    {
        if (_subscribedViewModel is not { Snapshot: { } snapshot } vm)
            yield break;
        if (_variableIndex is null || _indexedVariablesSnapshot != snapshot)
        {
            _variableIndex = new StoryVariableIndex(snapshot.Documents, snapshot.Characters.Select(character => character.Name));
            _indexedVariablesSnapshot = snapshot;
        }
        foreach (var node in scenes)
        {
            if (node.SourceFilePath is not { } path)
                continue;
            foreach (var group in _variableIndex.InScene(RelativePath(vm, path), node.SourceStartLine, node.SourceEndLine)
                .Where(usage => matches(usage.Name)).GroupBy(usage => usage.Name))
            {
                var reads = group.Count(usage => usage.Reads);
                var writes = group.Count(usage => usage.Writes);
                yield return new SearchResult(node, $"{node.Title} · {group.Key} · чтение {reads}, запись {writes}");
            }
        }
    }

    private IEnumerable<SearchResult> FindResourceIssues(IEnumerable<Node> scenes)
    {
        if (_subscribedViewModel is not { Snapshot.Symbols: { } symbols } vm)
            yield break;
        var byPath = scenes.Where(node => node.SourceFilePath is not null)
            .ToLookup(node => RelativePath(vm, node.SourceFilePath!), StringComparer.Ordinal);
        foreach (var reference in symbols.References.Where(reference =>
            reference.Kind is ScriptSymbolKind.Screen or ScriptSymbolKind.Image &&
            reference.Resolution is ReferenceResolution.Missing or ReferenceResolution.Ambiguous))
        {
            var reason = reference.Resolution == ReferenceResolution.Missing ? "проверьте объявление" : "несколько объявлений";
            foreach (var node in byPath[reference.Path].Where(node => node.SourceStartLine < reference.Line && reference.Line <= node.SourceEndLine))
                yield return new SearchResult(node, $"{node.Title} · строка {reference.Line} · {reason} {reference.Name}");
        }
    }

    private IEnumerable<SearchResult> FindBranches(IEnumerable<Node> scenes)
    {
        var outgoing = GraphCanvas.Edges.ToLookup(edge => edge.Start, edge => edge.End);
        foreach (var node in scenes)
        {
            var paths = outgoing[node].SelectMany(target => target.IsMenuConnector ? outgoing[target] : [target])
                .Distinct().Count();
            if (paths > 1)
                yield return new SearchResult(node, $"{node.Title} · разные цели переходов: {paths}");
            else if (paths == 0 && node.BodyLines.Any(line => line.Trim() == "return"))
                yield return new SearchResult(node, $"{node.Title} · возможная концовка или возврат из call");
        }
    }

    private IEnumerable<SearchResult> FindTransitionIssues(ILookup<string, Node> nodes)
    {
        foreach (var group in nodes.Where(group => group.Skip(1).Any()))
            foreach (var node in group)
                yield return new SearchResult(node, $"Повтор метки {node.Title} · {Path.GetFileName(node.SourceFilePath)}:{node.SourceStartLine}");

        if (_subscribedViewModel?.Snapshot is not { } snapshot)
            yield break;

        foreach (var link in snapshot.Links)
        {
            var message = link.Kind switch
            {
                "dynamic" => "Цель вычисляется при запуске",
                "jump" or "call" or "branch" or "menu" when link.Target.Length > 0 &&
                    link.Target != "(inline branch)" && !nodes.Contains(link.Target) => $"Проверьте цель {link.Target}",
                _ => null
            };
            if (message is null)
                continue;
            foreach (var node in nodes[link.Source])
                yield return new SearchResult(node, $"{node.Title} · строка {link.Line} · {message}");
        }
    }

    private IEnumerable<SearchResult> FindStructuralIssues(ILookup<string, Node> labels)
    {
        var entry = labels["start"].Take(2).ToArray();
        var analysis = StoryGraphAnalysis.Analyze(GraphCanvas.Nodes, GraphCanvas.Edges,
            entry.Length == 1 ? entry[0] : null);
        foreach (var cycle in analysis.Cycles)
        {
            var anchor = cycle.Where(node => node.IsLabel)
                .OrderBy(node => node.Title, StringComparer.Ordinal).FirstOrDefault();
            if (anchor is not null)
                yield return new SearchResult(anchor, $"{anchor.Title} · возможный цикл ({cycle.Length} узлов)");
        }
        if (entry.Length != 1)
            yield break;
        foreach (var node in labels.SelectMany(group => group))
            if (!analysis.Reachable.Contains(node) && !node.HiddenFromStoryGraph)
                yield return new SearchResult(node, $"{node.Title} · нет статического пути от start");
    }

    private void GraphSearchResultTapped(object? sender, TappedEventArgs e) => NavigateGraphSearch();

    private void GraphSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
            CloseGraphSearch(sender, e);
        else if (e.Key == Key.Enter)
            NavigateGraphSearch();
        else if (e.Key == Key.Down && sender == GraphSearchText)
            GraphSearchResults.Focus();
        else
            return;
        e.Handled = true;
    }

    private void NavigateGraphSearch()
    {
        if (GraphSearchResults.SelectedItem is not SearchResult result || !GraphCanvas.Nodes.Contains(result.Node))
            return;
        if (_searchMode == SearchMode.Scenes)
            CloseGraphSearch(this, new RoutedEventArgs());
        NavigateToGraphNode(result.Node);
    }
}
