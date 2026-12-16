using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Views;

public partial class GraphEditorView
{
    private sealed record HistoryRow(int Position, string Caption)
    {
        public override string ToString() => Caption;
    }

    private string[] HistoryTitles() =>
        (_transactions?.Titles ?? []).Concat(_parkedDraft?.Titles ?? GraphCanvas.DraftTitles).ToArray();

    private void OpenHistoryPanel(object? sender, RoutedEventArgs e)
    {
        SetGraphSidebarVisible(routes: false, visible: true);
        OpenRightPane("history");
    }

    private void RefreshHistoryPanel()
    {
        if (RightHistory?.IsVisible != true)
            return;

        var titles = HistoryTitles();
        var current = HistoryPosition;
        var savedCount = _transactions?.Titles.Count() ?? 0;
        var rows = new HistoryRow[titles.Length + 1];
        for (var index = 0; index < rows.Length; index++)
        {
            var title = index == 0 ? "Начальное состояние" : titles[index - 1];
            var status = index == current ? " · текущее" : index > current ? " · можно повторить" : "";
            var draft = index > savedCount ? " · черновик" : "";
            rows[index] = new HistoryRow(index, $"{index}. {title}{draft}{status}");
        }

        HistoryPositionText.Text = $"Шаг {current} из {titles.Length}";
        HistoryList.ItemsSource = rows;
        HistoryList.SelectedItem = rows[current];
        HistoryList.ScrollIntoView(rows[current]);
        var ready = _transactions is not null;
        HistoryUndo.IsEnabled = ready && current > 0;
        HistoryRedo.IsEnabled = ready && current < titles.Length;
        UpdateHistoryGo();
    }

    private void UpdateHistoryGo() => HistoryGo.IsEnabled = _transactions is not null &&
        HistoryList.SelectedItem is HistoryRow row && row.Position != HistoryPosition;

    private void HistorySelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (HistoryGo is not null)
            UpdateHistoryGo();
    }

    private async void HistoryUndoClicked(object? sender, RoutedEventArgs e) => await ReplayGraphAsync(redo: false);
    private async void HistoryRedoClicked(object? sender, RoutedEventArgs e) => await ReplayGraphAsync(redo: true);
    private async void HistoryGoClicked(object? sender, RoutedEventArgs e) => await ReplaySelectedHistoryRow();
    private async void HistoryRowActivated(object? sender, TappedEventArgs e) => await ReplaySelectedHistoryRow();

    private Task ReplaySelectedHistoryRow() => HistoryList.SelectedItem is HistoryRow row
        ? ReplayGraphToAsync(row.Position) : Task.CompletedTask;
}
