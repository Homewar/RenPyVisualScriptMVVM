using System;
using System.IO;
using System.Threading;
using LibVLCSharp.Shared;
using RenPyVisualScriptMVVM.Modules.Editors.Models;
using RenPyVisualScriptMVVM.Modules.Editors.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;

namespace RenPyVisualScriptMVVM.Modules.Editors.Controls;

public sealed class AssetThumbnail : Image
{
    public static readonly StyledProperty<ResourceFileItem?> ResourceProperty =
        AvaloniaProperty.Register<AssetThumbnail, ResourceFileItem?>(nameof(Resource));

    private CancellationTokenSource? _load;
    private Bitmap? _bitmap;

    public ResourceFileItem? Resource { get => GetValue(ResourceProperty); set => SetValue(ResourceProperty, value); }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Load();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Reset();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if ((change.Property == ResourceProperty || change.Property == IsVisibleProperty) && this.IsAttachedToVisualTree())
            Load();
    }

    private void Reset()
    {
        _load?.Cancel();
        _load = null;
        Source = null;
        ToolTip.SetTip(this, null);
        _bitmap?.Dispose();
        _bitmap = null;
    }

    private async void Load()
    {
        Reset();
        if (!IsVisible || Resource is not { HasThumbnail: true } resource)
            return;
        using var load = new CancellationTokenSource();
        _load = load;
        try
        {
            var preview = await AssetThumbnailCache.LoadAsync(resource, load.Token);
            if (_load != load || load.IsCancellationRequested)
                preview.Bitmap.Dispose();
            else
            {
                Source = _bitmap = preview.Bitmap;
                if (preview.Resolution.Length > 0)
                    ToolTip.SetTip(this, $"{resource.Name} · {preview.Resolution}");
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or VLCException or TypeInitializationException
            or DllNotFoundException or BadImageFormatException)
        {
            if (_load == load && !load.IsCancellationRequested)
                ToolTip.SetTip(this, "Thumbnail unavailable");
        }
        finally
        {
            if (_load == load)
                _load = null;
        }
    }
}
