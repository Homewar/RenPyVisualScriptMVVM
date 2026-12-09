using System;
using System.Linq;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using RenPyVisualScriptMVVM.Modules.Editors.Services.Interfaces;
using Splat;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Views;

public partial class GraphEditorView
{
    private sealed record SceneIdentity(string Path, string Name, int Line, string Body, Node? Node = null);

    private void ReconcileLabelPositions(GraphViewState state, IEnumerable<Node> previous, ViewModels.GraphEditorWindowViewModel vm)
    {
        static string Body(IEnumerable<string> lines) => string.Join("\n", lines.Select(line => line.TrimEnd())).Trim();
        var old = previous.Where(node => node.SourceFilePath is not null && node.OriginalName is not null)
            .Select(node => new SceneIdentity(RelativePath(vm, node.SourceFilePath!), node.OriginalName!, node.SourceStartLine,
                Body(node.BodyLines), node)).ToArray();
        var current = vm.Snapshot!.Labels.Select(label =>
            new SceneIdentity(label.FilePath, label.Name, label.Line, Body(label.BodyLines))).ToArray();
        var oldKeys = old.ToLookup(label => (label.Path, label.Name));
        var newKeys = current.ToLookup(label => (label.Path, label.Name));
        var oldPositions = state.NodePositions.ToLookup(position => position.NodeId);
        var matched = new Dictionary<SceneIdentity, SceneIdentity>();
        var used = new HashSet<Node>();
        var versions = vm.PreviousSnapshot?.Documents.ToDictionary(document => document.Path, document => document.Hash, StringComparer.Ordinal);
        var unchanged = vm.Snapshot.Documents.Where(document => versions?.GetValueOrDefault(document.Path) == document.Hash)
            .Select(document => document.Path).ToHashSet(StringComparer.Ordinal);
        foreach (var rename in vm.ExternalRenames)
            if (versions?.GetValueOrDefault(rename.Before) is { } hash && vm.Snapshot.Documents.Any(document =>
                document.Path == rename.After && document.Hash == hash))
                unchanged.Add(rename.After);

        foreach (var label in current)
        {
            var key = (label.Path, label.Name);
            var prior = oldKeys[key].ToArray();
            if (prior.Length == 1 && newKeys[key].Count() == 1)
                Match(label, prior[0]);
            else if (unchanged.Contains(label.Path))
            {
                var sameLine = prior.Where(item => item.Line == label.Line).ToArray();
                if (sameLine.Length == 1)
                    Match(label, sameLine[0]);
            }
            else
            {
                var sameBody = prior.Where(item => item.Body == label.Body).ToArray();
                if (sameBody.Length == 1 && newKeys[key].Count(item => item.Body == label.Body) == 1)
                    Match(label, sameBody[0]);
            }
        }

        // A body match can identify a rename within a file or a move of an unchanged label to another file.
        var oldByBody = old.ToLookup(label => (label.Path, label.Body));
        var newByBody = current.ToLookup(label => (label.Path, label.Body));
        var oldByNameBody = old.ToLookup(label => (label.Name, label.Body));
        var newByNameBody = current.ToLookup(label => (label.Name, label.Body));
        foreach (var label in current.Where(label => !matched.ContainsKey(label)))
        {
            var key = (label.Path, label.Body);
            var movedKey = (label.Name, label.Body);
            if (label.Body.Length > 0 && label.Body is not ("pass" or "return") &&
                oldByBody[key].Count() == 1 && newByBody[key].Count() == 1)
                Match(label, oldByBody[key].First());
            else if (label.Body.Length > 0 && label.Body is not ("pass" or "return") &&
                oldByNameBody[movedKey].Count() == 1 && newByNameBody[movedKey].Count() == 1)
                Match(label, oldByNameBody[movedKey].First());
        }

        var removedIds = old.Where(label => !used.Contains(label.Node!)).Select(label => label.Node!.NodeId).ToHashSet();
        state.NodePositions.RemoveAll(position => removedIds.Contains(position.NodeId));
        foreach (var label in current.Where(label => !matched.ContainsKey(label) && oldKeys[(label.Path, label.Name)].Any()))
            state.NewLabelIdentities[(label.Path, label.Line)] = Guid.NewGuid();
        foreach (var (label, before) in matched)
        {
            if (oldPositions[before.Node!.NodeId].FirstOrDefault() is not { } position)
                continue;
            if (position.SourcePath != label.Path)
                position.SectionId = null;
            (position.SourcePath, position.NodeTitle, position.SourceLine) = (label.Path, label.Name, label.Line);
            if (before.Name != label.Name && old.Count(item => item.Name == before.Name) == 1 &&
                current.Count(item => item.Name == label.Name) == 1)
            {
                var legacyMenuPrefix = $"menu:{before.Name}:";
                foreach (var connector in state.NodePositions.Where(position =>
                    position.ConnectorKey?.StartsWith(legacyMenuPrefix, StringComparison.Ordinal) == true))
                    connector.ConnectorKey = $"menu:{before.Node.NodeId:N}:{connector.ConnectorKey![legacyMenuPrefix.Length..]}";
                foreach (var route in state.Routes)
                    for (var index = 0; index < route.NodeTitles.Count; index++)
                        if (route.NodeTitles[index] == before.Name)
                            route.NodeTitles[index] = label.Name;
            }
        }

        void Match(SceneIdentity label, SceneIdentity before)
        {
            if (used.Add(before.Node!))
                matched.Add(label, before);
        }
    }

    private sealed record FileScope(Guid? Id, string Path)
    {
        public override string ToString() => Path;
    }

    private sealed record FileTransition(Node Destination, string Caption)
    {
        public override string ToString() => Caption;
    }

    private bool _refreshingFileOverview;

    private void OpenFileOverview(object? sender, RoutedEventArgs e)
    {
        ViewOptionsButton.Flyout?.Hide();
        CloseGraphSearch(this, e);
        CloseBookmarks(this, e);
        CloseChapters(this, e);
        GraphOverviewPanel.IsVisible = true;
        RefreshFileOverview();
        GraphFileFilter.Focus();
    }

    private void CloseFileOverview(object? sender, RoutedEventArgs e)
    {
        GraphOverviewPanel.IsVisible = false;
        ShowFileGraphToggle.IsChecked = false;
    }

    private void ShowFileGraphChanged(object? sender, RoutedEventArgs e)
    {
        if (FileGraphMap is null || GraphZoomTools is null)
            return;
        var open = ShowFileGraphToggle.IsChecked == true;
        FileGraphMap.IsVisible = open;
        GraphFileTransitions.IsVisible = !open;
        GraphZoomTools.IsVisible = !open;
        RefreshChapterBreadcrumb();
        if (open)
        {
            CloseWalk(this, e);
            CloseScenePreview(this, e);
            FileGraphMap.UpdateFrom(GraphCanvas);
        }
    }

    private void OpenFileFromMap(Guid id)
    {
        var scope = GraphFileFilter.Items.OfType<FileScope>().FirstOrDefault(item => item.Id == id);
        if (scope is null)
            return;
        ShowFileGraphToggle.IsChecked = false;
        if (GraphFileFilter.SelectedItem is FileScope current && current.Id == scope.Id)
            FocusGraphFile(scope);
        else
            GraphFileFilter.SelectedItem = scope;
        GraphCanvas.Focus();
    }

    private void RefreshFileOverview()
    {
        if (!GraphOverviewPanel.IsVisible)
            return;
        var previous = (GraphFileFilter.SelectedItem as FileScope)?.Id;
        var scopes = GraphCanvas.Regions.Where(region => !region.Hidden).DistinctBy(region => region.DocumentId)
            .OrderBy(region => region.Path, StringComparer.OrdinalIgnoreCase)
            .Select(region => new FileScope(region.DocumentId, region.Path))
            .Prepend(new FileScope(null, "Все файлы")).ToArray();
        _refreshingFileOverview = true;
        try
        {
            GraphFileFilter.ItemsSource = scopes;
            GraphFileFilter.SelectedItem = scopes.FirstOrDefault(scope => scope.Id == previous) ?? scopes[0];
        }
        finally
        {
            _refreshingFileOverview = false;
        }
        RefreshFileTransitions();
        if (FileGraphMap.IsVisible)
            FileGraphMap.UpdateFrom(GraphCanvas);
    }

    private void GraphFileSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_refreshingFileOverview || GraphFileFilter.SelectedItem is not FileScope scope)
            return;
        if (FileGraphMap.IsVisible)
            ShowFileGraphToggle.IsChecked = false;
        FocusGraphFile(scope);
    }

    private void FocusGraphFile(FileScope scope)
    {
        GraphCanvas.IsolateDocument(scope.Id);
        GraphCanvas.FitNodes();
        RefreshFileTransitions();
        UpdateStats();
    }

    private void RefreshFileTransitions()
    {
        var selectedFile = (GraphFileFilter.SelectedItem as FileScope)?.Id;
        var files = GraphCanvas.Regions.DistinctBy(region => region.DocumentId).ToDictionary(region => region.DocumentId, region => region.Path);
        // A menu or screen connector inherits its caller's file for outgoing transitions.
        var callers = GraphCanvas.Edges.Where(edge => edge.End.IsMenuConnector || edge.End.IsScreenConnector)
            .ToLookup(edge => edge.End, edge => edge.Start);
        GraphFileTransitions.ItemsSource = GraphCanvas.Edges
            .SelectMany(edge => callers.Contains(edge.Start)
                ? callers[edge.Start].Select(caller => (Source: caller, edge.End, edge.SourceLink))
                : [(Source: edge.Start, edge.End, edge.SourceLink)])
            .Where(item => !item.End.IsMenuConnector && !item.End.IsScreenConnector)
            .Select(item => (item.Source, item.End, item.SourceLink,
                From: item.Source.TargetDocumentId ?? item.Source.SourceDocumentId,
                To: item.End.TargetDocumentId ?? item.End.SourceDocumentId))
            .Where(item => item.From.HasValue && item.To.HasValue && item.From != item.To &&
                (!selectedFile.HasValue || item.From == selectedFile || item.To == selectedFile))
            .Select(item => new FileTransition(selectedFile == item.To ? item.Source : item.End,
                $"{files.GetValueOrDefault(item.From!.Value)}/{item.Source.Title} → " +
                $"{files.GetValueOrDefault(item.To!.Value)}/{item.End.Title}" +
                (item.SourceLink is { Description.Length: > 0 } link ? $" · {link.Description}" : "")))
            .Distinct().OrderBy(item => item.Caption, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private void GraphFileTransitionTapped(object? sender, TappedEventArgs e) => NavigateFileTransition();

    private void GraphFileTransitionKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        NavigateFileTransition();
        e.Handled = true;
    }

    private void NavigateFileTransition()
    {
        if (GraphFileTransitions.SelectedItem is FileTransition transition)
            NavigateToGraphNode(transition.Destination);
    }

    private void NavigateToGraphNode(Node node)
    {
        if (!GraphCanvas.IsStoryNodeShown(node))
            ClearGraphIsolation(this, new RoutedEventArgs());
        if (!GraphCanvas.IsStoryNodeShown(node))
            TechnicalItemsToggle.IsChecked = true;
        GraphCanvas.SelectedNode = node;
        GraphCanvas.FocusWorldPoint(node.Position);
    }

    private void IsolateGraphSelection(object? sender, RoutedEventArgs e) => IsolateGraph(e, branch: false);
    private void IsolateGraphBranch(object? sender, RoutedEventArgs e) => IsolateGraph(e, branch: true);

    private void IsolateGraph(RoutedEventArgs e, bool branch)
    {
        ViewOptionsButton.Flyout?.Hide();
        if (branch ? GraphCanvas.IsolateBranch() : GraphCanvas.IsolateSelection())
        {
            if (GraphOverviewPanel.IsVisible)
                CloseFileOverview(this, e);
            GraphCanvas.FitNodes();
            UpdateStats();
        }
    }

    private void ClearGraphIsolation(object? sender, RoutedEventArgs e)
    {
        ViewOptionsButton.Flyout?.Hide();
        _refreshingFileOverview = true;
        try
        {
            if (GraphFileFilter.ItemCount > 0)
                GraphFileFilter.SelectedIndex = 0;
        }
        finally
        {
            _refreshingFileOverview = false;
        }
        GraphCanvas.IsolateDocument(null);
        RefreshFileOverview();
        UpdateStats();
    }

    private void OpenBookmarks(object? sender, RoutedEventArgs e)
    {
        ViewOptionsButton.Flyout?.Hide();
        CloseFileOverview(this, e);
        CloseGraphSearch(this, e);
        CloseChapters(this, e);
        BookmarkPanel.IsVisible = true;
        RefreshBookmarks();
        BookmarkName.Focus();
    }

    private void CloseBookmarks(object? sender, RoutedEventArgs e) => BookmarkPanel.IsVisible = false;

    private void RefreshBookmarks() => BookmarkResults.ItemsSource = GraphCanvas.Bookmarks.ToArray();

    private void SaveBookmark(object? sender, RoutedEventArgs e)
    {
        if (_saving)
            return;
        var name = BookmarkName.Text?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            BookmarkName.Focus();
            return;
        }
        var bookmark = GraphCanvas.CaptureBookmark(name);
        GraphCanvas.BeginRegionEdit();
        var index = GraphCanvas.Bookmarks.FindIndex(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
            GraphCanvas.Bookmarks[index] = bookmark;
        else
            GraphCanvas.Bookmarks.Add(bookmark);
        RefreshBookmarks();
        BookmarkResults.SelectedItem = bookmark;
        GraphCanvas.NotifyGraphChanged();
    }

    private void BookmarkTapped(object? sender, TappedEventArgs e) => GoToBookmark(sender, e);

    private void GoToBookmark(object? sender, RoutedEventArgs e)
    {
        if (BookmarkResults.SelectedItem is GraphBookmark bookmark)
            GraphCanvas.FocusBookmark(bookmark);
    }

    private void RemoveBookmark(object? sender, RoutedEventArgs e)
    {
        if (_saving || BookmarkResults.SelectedItem is not GraphBookmark bookmark)
            return;
        GraphCanvas.BeginRegionEdit();
        GraphCanvas.Bookmarks.Remove(bookmark);
        RefreshBookmarks();
        GraphCanvas.NotifyGraphChanged();
    }

    private void OpenScenePreview(object? sender, RoutedEventArgs e)
    {
        ViewOptionsButton.Flyout?.Hide();
        CloseWalk(this, e);
        ScenePreviewPanel.IsVisible = true;
        RefreshScenePreview();
    }

    private void CloseScenePreview(object? sender, RoutedEventArgs e) => ScenePreviewPanel.IsVisible = false;

    private async System.Threading.Tasks.Task PromptEdgeTargetAsync(Edge edge)
    {
        if (_saving || Locator.Current.GetService<IEditorDialogService>() is not { } dialogs)
            return;
        var name = await dialogs.ShowTextInputDialogAsync(Owner, "Перенаправить переход", "Имя целевой метки", edge.End.Title);
        if (string.IsNullOrWhiteSpace(name) || name.Trim() == edge.End.Title || _saving)
            return;
        var matches = GraphCanvas.Nodes.Where(node => node.IsLabel &&
            node.Title == name.Trim()).Take(2).ToArray();
        if (matches.Length != 1 || !GraphCanvas.RetargetEdge(edge, matches[0]))
            await dialogs.ShowMessageAsync(Owner, "Перенаправить переход", "Проверьте имя метки и доступность исходного перехода.");
    }

    private void OpenSceneSource(object? sender, RoutedEventArgs e) => GraphCanvas.NavigateToSelectedDeclaration();

    private async void OpenSceneInStoryEditor(object? sender, RoutedEventArgs e)
    {
        if (GraphCanvas.SelectedNode is not { SourceFilePath: { } path, OriginalName: { } name } ||
            _subscribedViewModel?.OpenStorySceneAsync is not { } open)
            return;
        if (await open(name, path))
        {
            GraphCanvas.ActivateScriptEditor();
        }
        else
        {
            ScenePreviewTitle.Text = "Не удалось открыть сцену в редакторе сюжета";
        }
    }

    private void RefreshScenePreview()
    {
        if (!ScenePreviewPanel.IsVisible)
            return;
        var node = GraphCanvas.SelectedNode;
        ScenePreviewTitle.Text = node?.Title ?? "Выберите сцену";
        SceneSourceButton.IsEnabled = node is { IsMenuConnector: false, IsScreenConnector: false, SourceStartLine: > 0 };
        SceneStoryButton.IsEnabled = SceneSourceButton.IsEnabled && node?.OriginalName is not null &&
            _subscribedViewModel?.OpenStorySceneAsync is not null;
        var image = node?.SourceFilePath is null ? null : GraphCanvas.GetNodePreview(node);
        ScenePreviewImage.Background = image;
        ScenePreviewImage.IsVisible = image is not null;
        ScenePreviewBody.Text = node is null ? "" : string.Join(Environment.NewLine, node.BodyLines
            .Select(line =>
            {
                var match = SayLineRegex.Match(line);
                if (!match.Success || !IsDialogueMatch(match))
                    return line.TrimEnd();
                var speaker = match.Groups["speaker"].Value;
                var dialogue = StripRenPyTextTags(match.Groups["text"].Value);
                return string.IsNullOrEmpty(speaker) ? dialogue : $"{FormatSpeaker(speaker)} — {dialogue}";
            }));
    }
}
