using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using RenPyVisualScriptMVVM.Modules.Editors.Services;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;

public partial class GraphCanvas
{
    private readonly Dictionary<string, Task<ImageBrush?>> _previews = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _previewLoad;
    private bool _previewRefreshQueued;
    internal event Action? PreviewsChanged;

    internal ImageBrush? GetNodePreview(Node node)
    {
        if (node.ImageBackground is { } image)
            return image;
        if (node.ResolvePreviewPath is not { } resolve)
            return null;

        _previewLoad ??= new CancellationTokenSource();
        node.PreviewRequest ??= LoadNodePreviewAsync(resolve, _previewLoad.Token);
        return node.PreviewRequest.IsCompletedSuccessfully ? node.PreviewRequest.Result : null;
    }

    private async Task<ImageBrush?> LoadNodePreviewAsync(Func<Task<string?>> resolve, CancellationToken cancellationToken)
    {
        try
        {
            if (await resolve() is not { } path || cancellationToken.IsCancellationRequested)
                return null;
            if (!_previews.TryGetValue(path, out var preview))
                _previews[path] = preview = DecodePreviewAsync(path, cancellationToken);
            var image = await preview;
            if (image is not null && !cancellationToken.IsCancellationRequested && !_previewRefreshQueued)
            {
                _previewRefreshQueued = true;
                Dispatcher.UIThread.Post(() =>
                {
                    if (cancellationToken.IsCancellationRequested)
                        return;
                    _previewRefreshQueued = false;
                    RebuildChildren();
                    PreviewsChanged?.Invoke();
                }, DispatcherPriority.Background);
            }
            return image;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine($"Graph thumbnail: {error.Message}");
            return null;
        }
    }

    private static async Task<ImageBrush?> DecodePreviewAsync(string path, CancellationToken cancellationToken)
    {
        var preview = await AssetThumbnailCache.LoadImageAsync(path, cancellationToken);
        if (cancellationToken.IsCancellationRequested)
        {
            preview.Bitmap.Dispose();
            return null;
        }
        return new ImageBrush { Source = preview.Bitmap, Stretch = Stretch.UniformToFill };
    }

    internal void ClearPreviews()
    {
        _previewLoad?.Cancel();
        _previewLoad?.Dispose();
        _previewLoad = null;
        foreach (var preview in _previews.Values)
            if (preview.IsCompletedSuccessfully && preview.Result?.Source is Bitmap bitmap)
                bitmap.Dispose();
        _previews.Clear();
        _previewRefreshQueued = false;
    }
}
