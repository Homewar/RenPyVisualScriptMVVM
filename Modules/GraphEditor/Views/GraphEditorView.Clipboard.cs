using System;
using Avalonia.Interactivity;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Views;

public partial class GraphEditorView
{
    private GraphCanvas.SceneClipboardItem[] _sceneClipboard = [];

    private async void SplitSelectedScenes(object? sender, RoutedEventArgs e)
    {
        ViewOptionsButton.Flyout?.Hide();
        var scenes = GraphCanvas.SelectedScenes();
        if (scenes.Length == 0)
        {
            StatsTextBlock.Text = "???????? ????? ??? ???????? ? ????? ????.";
            return;
        }
        await EditRegionAsync(create: true, selection: scenes);
    }

    private void CopyGraphScenes(object? sender, RoutedEventArgs e)
    {
        ViewOptionsButton.Flyout?.Hide();
        if (!_saving && CaptureGraphScenes() is { Length: > 0 } scenes)
        {
            _sceneClipboard = scenes;
            StatsTextBlock.Text = $"Скопировано сцен: {scenes.Length}";
        }
        GraphCanvas.Focus();
    }

    private void PasteGraphScenes(object? sender, RoutedEventArgs e)
    {
        ViewOptionsButton.Flyout?.Hide();
        if (!_saving)
            PasteGraphScenes(_sceneClipboard, duplicate: false);
    }

    private void DuplicateGraphScenes(object? sender, RoutedEventArgs e)
    {
        ViewOptionsButton.Flyout?.Hide();
        if (!_saving && CaptureGraphScenes() is { Length: > 0 } scenes)
            PasteGraphScenes(scenes, duplicate: true);
    }

    private GraphCanvas.SceneClipboardItem[]? CaptureGraphScenes()
    {
        GraphSceneCopy? ReadOriginal(Node node)
        {
            if (node.SourceFilePath is null)
                return null;
            if (_subscribedViewModel is not { Snapshot: { } snapshot } vm || node.OriginalName is not { } original)
                throw new InvalidOperationException("Исходник сцены недоступен.");
            return GraphRpyExporter.DescribeCopy(snapshot, RelativePath(vm, node.SourceFilePath), node.SourceStartLine, original);
        }

        try
        {
            var scenes = GraphCanvas.CaptureScenes(ReadOriginal);
            if (scenes.Length == 0)
                StatsTextBlock.Text = "Выделите сцены на графе.";
            return scenes;
        }
        catch (InvalidOperationException error)
        {
            StatsTextBlock.Text = error.Message;
            return null;
        }
    }

    private void PasteGraphScenes(GraphCanvas.SceneClipboardItem[] scenes, bool duplicate)
    {
        var count = GraphCanvas.PasteScenes(scenes, duplicate);
        if (count > 0)
            StatsTextBlock.Text = $"Добавлено сцен: {count} · Ctrl+Z для отмены";
        GraphCanvas.Focus();
    }
}
