using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using RenPyVisualScriptMVVM.Modules.StoryEditor.Models;
using RenPyVisualScriptMVVM.Modules.StoryEditor.ViewModels;

namespace RenPyVisualScriptMVVM.Modules.StoryEditor.Views;

public partial class StoryTextEditorView
{
    private sealed record Position(StoryTextLabelItem Scene, int Offset, int Length = 0, int Line = 0, double Scroll = 0);
    private sealed record Hit(Position Target, string Description)
    {
        public override string ToString() => Description;
    }

    private readonly Stack<Position> _back = new(), _forward = new();
    private Position? _destination;
    private CancellationTokenSource? _search;

    private void ClearNavigation()
    {
        _back.Clear();
        _recentFonts.Clear();
        _forward.Clear();
        _destination = null;
        SceneQuery.Clear();
        Picker.IsVisible = false;
        RefreshHistory();
    }

    private void RefreshHistory()
    {
        NavBack.IsEnabled = _back.Count > 0;
        NavForward.IsEnabled = _forward.Count > 0;
    }

    private void RememberNavigation(StoryTextEditorWindowViewModel vm, object? selection, Position? destination, Stack<Position>? history)
    {
        if (vm.SelectedLabel is not { } current) return;
        if (selection is not StoryTextLabelItem target) return;
        var origin = new Position(current, SelectionStart, StoryTextEditor.SelectionLength, Scroll: StoryTextEditor.VerticalOffset);
        if (history != null) history.Pop();
        else _forward.Clear();
        (history == _back ? _forward : _back).Push(origin);
        _destination = destination ?? new Position(target, 0);
        RefreshHistory();
        SceneQuery.Clear();
    }

    private void OnSceneLoaded()
    {
        QueueSpelling();
        var location = _destination;
        _destination = null;
        SceneQuery.Clear();
        RefreshLocation();
        SyncEditorsFromViewModel();
        if (location != null && _vm?.SelectedLabel is { } label && location.Scene.Name == label.Name && location.Scene.FilePath == label.FilePath)
            RestoreLocation(location);
    }

    internal async Task OpenSourceLineAsync(StoryTextLabelItem scene, int line)
    {
        if (_vm is not { } vm) return;
        var target = new Position(scene, 0, Line: line);
        if (scene != vm.SelectedLabel)
        {
            await ChangeStorySceneAsync(vm, scene, target);
            return;
        }
        RememberNavigation(vm, scene, target, null);
        _destination = null;
        RestoreLocation(target);
    }

    private void RestoreLocation(Position position)
    {
        if (_vm == null) return;
        var offset = position.Line == 0 ? position.Offset : _vm.OffsetForLine(position.Line);
        if (_expanded != null)
        {
            _expanded = null;
            UpdateStoryMode();
        }
        if (MarkupActive)
        {
            _vm.SetActiveTextOffset(offset);
            var line = Math.Clamp(_vm.DialoguePosition.Number, 1, MarkupEditor.Document.LineCount);
            MarkupEditor.Select(MarkupEditor.Document.GetLineByNumber(line).Offset, 0);
            MarkupEditor.TextArea.Focus();
            MarkupEditor.TextArea.Caret.BringCaretToView();
            return;
        }
        JumpTo(offset, position.Length);
        if (position.Line == 0 && position.Scroll > 0) StoryTextEditor.ScrollToVerticalOffset(position.Scroll);
    }

    private void BackClick(object? sender, RoutedEventArgs e) => NavigateHistory(true);
    private void ForwardClick(object? sender, RoutedEventArgs e) => NavigateHistory(false);
    private async void NavigateHistory(bool back)
    {
        var history = back ? _back : _forward;
        if (!history.TryPeek(out var destination) || _vm is not { } vm || _isConfirmingSceneChange) return;
        var label = vm.SearchLabels(true).Where(l => l.Name == destination.Scene.Name && l.FilePath == destination.Scene.FilePath)
            .OrderBy(l => Math.Abs(l.Line - destination.Scene.Line)).FirstOrDefault();
        if (label == null) { history.Pop(); RefreshHistory(); return; }
        if (label == vm.SelectedLabel)
        {
            RememberNavigation(vm, label, destination, history);
            _destination = null;
            RestoreLocation(destination);
        }
        else await ChangeStorySceneAsync(vm, label, destination, history);
    }

    private async void SceneTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Control control && control.FindAncestorOfType<ListBoxItem>()?.DataContext is StoryTextLabelItem label
            && _vm is { } vm && label != vm.SelectedLabel && !_isConfirmingSceneChange)
            await ChangeStorySceneAsync(vm, label);
    }

    private void FindSceneClick(object? sender, RoutedEventArgs e)
    {
        SetStoryLabelsVisible(true);
        SceneQuery.Focus();
        SceneQuery.SelectAll();
    }

    private async void SceneQueryChanged(object? sender, TextChangedEventArgs e) => await SearchScenes(false);
    private async void SearchAllClick(object? sender, RoutedEventArgs e) => await SearchScenes(true);
    private async Task SearchScenes(bool all)
    {
        _search?.Cancel();
        var query = SceneQuery.Text?.Trim() ?? "";
        SceneResults.IsVisible = query.Length > 0;
        StoryLabels.IsVisible = !SceneResults.IsVisible;
        SceneResults.ItemsSource = null;
        SearchAll.IsVisible = false;
        if (query.Length == 0 || _vm is not { } vm) return;
        using var search = new CancellationTokenSource();
        _search = search;
        try
        {
            var labels = vm.SearchLabels(all).ToDictionary(l => l.Id);
            var results = labels.Values.Where(l => l.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || l.FilePath.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Select(l => new Hit(new Position(l, 0), $"{l.Name}\n{l.FilePath}")).ToList();
            SceneResults.ItemsSource = results.ToArray();
            SceneResults.SelectedIndex = results.Count > 0 ? 0 : -1;
            await Task.Delay(180, search.Token);
            var ids = labels.Keys.ToHashSet();
            // The index represents the last save. Prefer the live document for the open scene.
            if (vm.SelectedLabel is { } current && ids.Remove(current.Id))
            {
                var codes = vm.MatchSpeakers(query).ToHashSet();
                foreach (var (offset, speaker, text) in vm.CurrentDialogues())
                {
                    if (!codes.Contains(speaker) && !text.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                    results.Add(DialogueHit(new Position(current, offset), vm.SpeakerTitle(speaker), text, query));
                }
            }
            var matches = await vm.SearchAsync(query, ids, search.Token);
            if (search.IsCancellationRequested || vm != _vm) return;
            var selected = SceneResults.SelectedIndex;
            foreach (var match in matches)
            {
                var scene = labels[match.LabelId];
                var speaker = vm.SpeakerTitle(match.OriginalSpeakerCode.Length == 0 ? "Narrator" : match.OriginalSpeakerCode);
                results.Add(DialogueHit(new Position(scene, 0, Line: match.SourceLine), speaker, match.PlainText, query));
            }
            SceneResults.ItemsSource = results;
            SceneResults.SelectedIndex = results.Count > 0 ? Math.Max(0, selected) : -1;
            SearchAll.IsVisible = results.Count == 0;
            SearchAll.IsEnabled = !all && vm.SelectedRoute != vm.Routes.FirstOrDefault();
            SearchAll.Content = SearchAll.IsEnabled ? "Искать во всех ветках" : "Нет совпадений";
        }
        catch (OperationCanceledException) when (search.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (search.IsCancellationRequested) return;
            SearchAll.IsVisible = SearchAll.IsEnabled = true;
            SearchAll.Content = "Повторить поиск";
            ToolTip.SetTip(SearchAll, error.Message);
        }
        finally { if (_search == search) _search = null; }
    }

    private static Hit DialogueHit(Position position, string speaker, string text, string query)
    {
        var index = text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        var from = Math.Max(0, index - 8);
        var excerpt = text[from..Math.Min(text.Length, from + Math.Max(36, query.Length + 8))];
        return new Hit(position, $"{position.Scene.Name} · {speaker}\n{excerpt}");
    }

    private async void OpenSearchHit(object? sender, TappedEventArgs? e)
    {
        if (SceneResults.SelectedItem is not Hit hit || _vm is not { } vm) return;
        if (hit.Target.Scene == vm.SelectedLabel)
        {
            RememberNavigation(vm, hit.Target.Scene, hit.Target, null);
            _destination = null;
            RestoreLocation(hit.Target);
        }
        else await ChangeStorySceneAsync(vm, hit.Target.Scene, hit.Target);
    }
}
