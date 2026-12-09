using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using RenPyVisualScriptMVVM.Modules.Editors.Services.Interfaces;
using Splat;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Views;

public partial class GraphEditorView
{
    private sealed record ChapterEntry(Guid Id, string Title)
    {
        public override string ToString() => Title;
    }

    private void OpenChapters(object? sender, RoutedEventArgs e)
    {
        ViewOptionsButton.Flyout?.Hide();
        CloseGraphSearch(this, e);
        CloseFileOverview(this, e);
        CloseBookmarks(this, e);
        ChapterPanel.IsVisible = true;
        RefreshChapters();
        ChapterList.Focus();
    }

    private void CloseChapters(object? sender, RoutedEventArgs e) => ChapterPanel.IsVisible = false;

    private void RefreshChapters()
    {
        RefreshChapterBreadcrumb();
        if (!ChapterPanel.IsVisible)
            return;

        var previous = (ChapterList.SelectedItem as ChapterEntry)?.Id;
        var chapters = GraphCanvas.CurrentChapters.OrderBy(note => note.Text, StringComparer.OrdinalIgnoreCase)
            .Select(note => new ChapterEntry(note.GroupId, note.Text)).ToArray();
        ChapterList.ItemsSource = chapters;
        ChapterList.SelectedItem = chapters.FirstOrDefault(entry => entry.Id == previous);
        RemoveChapterSelectionButton.IsVisible = GraphCanvas.ActiveChapter is not null;
    }

    private void RefreshChapterBreadcrumb()
    {
        var path = GraphCanvas.ChapterPath.ToArray();
        ChapterBreadcrumb.IsVisible = path.Length > 0 && !FileGraphMap.IsVisible;
        ChapterBreadcrumbItems.Children.Clear();
        if (!ChapterBreadcrumb.IsVisible)
            return;

        AddBreadcrumb("Проект", () => GraphCanvas.ReturnToChapter(null));
        var selectedScene = GraphCanvas.SelectedNode is { IsLabel: true } node &&
            GraphCanvas.IsStoryNodeShown(node) ? node.Title : null;
        foreach (var chapter in path)
        {
            if (GraphCanvas.ActiveChapter?.GroupId != chapter.GroupId)
                AddBreadcrumb(chapter.Text, () => GraphCanvas.ReturnToChapter(chapter.GroupId));
            else
                AddBreadcrumb(chapter.Text, selectedScene is null ? null : GraphCanvas.FocusChapterOverview);
        }
        if (selectedScene is not null)
            AddBreadcrumb(selectedScene, null);
    }

    private void AddBreadcrumb(string caption, Action? open)
    {
        if (ChapterBreadcrumbItems.Children.Count > 0)
            ChapterBreadcrumbItems.Children.Add(new TextBlock { Text = "›", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });

        if (open is null)
        {
            ChapterBreadcrumbItems.Children.Add(new TextBlock
            {
                Text = caption, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            });
            return;
        }

        var button = new Button { Content = caption, Classes = { "graphTool" } };
        button.Click += (_, _) => open();
        ChapterBreadcrumbItems.Children.Add(button);
    }

    private void CreateChapter(object? sender, RoutedEventArgs e)
    {
        if (_saving)
            return;
        if (GraphCanvas.CreatePlanningChapter(ChapterName.Text ?? "", allowEmpty: true) is not { } chapter)
        {
            ChapterName.Focus();
            return;
        }
        ChapterName.Clear();
        ChapterList.SelectedItem = ChapterList.Items.OfType<ChapterEntry>().FirstOrDefault(entry => entry.Id == chapter.GroupId);
    }

    private void EnterSelectedChapter(object? sender, RoutedEventArgs e)
    {
        if (ChapterList.SelectedItem is ChapterEntry entry)
            GraphCanvas.EnterChapter(entry.Id);
    }

    private void ChapterTapped(object? sender, TappedEventArgs e) => EnterSelectedChapter(sender, e);

    private void ChapterKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        EnterSelectedChapter(sender, e);
        e.Handled = true;
    }

    private async void RenameSelectedChapter(object? sender, RoutedEventArgs e)
    {
        if (_saving || ChapterList.SelectedItem is not ChapterEntry entry ||
            Locator.Current.GetService<IEditorDialogService>() is not { } dialogs)
            return;
        var name = await dialogs.ShowTextInputDialogAsync(Owner, "Переименовать главу", "Название главы", entry.Title);
        if (!_saving && name is not null)
            GraphCanvas.RenamePlanningChapter(entry.Id, name);
    }

    private void DeleteSelectedChapter(object? sender, RoutedEventArgs e)
    {
        if (!_saving && ChapterList.SelectedItem is ChapterEntry entry)
            GraphCanvas.DeletePlanningChapter(entry.Id);
    }

    private void RemoveChapterSelection(object? sender, RoutedEventArgs e)
    {
        if (!_saving && !GraphCanvas.RemoveSelectionFromChapter())
            StatsTextBlock.Text = "Выделите сцены, включённые в эту главу.";
    }
}
