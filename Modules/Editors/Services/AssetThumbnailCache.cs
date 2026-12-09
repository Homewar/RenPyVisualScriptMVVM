using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using ImageMagick;
using RenPyVisualScriptMVVM.Modules.Editors.Models;
using RenPyVisualScriptMVVM.Modules.Editors.Services.Preview;

namespace RenPyVisualScriptMVVM.Modules.Editors.Services;

internal static class AssetThumbnailCache
{
    private const int Capacity = 12 * 1024 * 1024;
    private static readonly SemaphoreSlim Decoders = new(3);
    private static readonly object Sync = new();
    private static readonly Dictionary<(string Path, DateTime Modified, long Length), CachedThumbnail> Entries = new();
    private static readonly Queue<(string Path, DateTime Modified, long Length)> Age = new();
    private static int _used;

    private sealed record CachedThumbnail(byte[] Data, string Resolution);
    internal sealed record Preview(Bitmap Bitmap, string Resolution);

    public static async Task<Preview> LoadAsync(ResourceFileItem resource, CancellationToken cancellationToken)
        => await LoadAsync(() => resource, cancellationToken);

    internal static Task<Preview> LoadImageAsync(string path, CancellationToken cancellationToken)
        => LoadAsync(() => new ResourceFileItem(path, "", category: 0), cancellationToken);

    private static async Task<Preview> LoadAsync(Func<ResourceFileItem> resource, CancellationToken cancellationToken)
    {
        await Decoders.WaitAsync(cancellationToken);
        try { return await Task.Run(() => Load(resource(), cancellationToken), cancellationToken); }
        finally { Decoders.Release(); }
    }

    private static Preview Load(ResourceFileItem resource, CancellationToken cancellationToken)
    {
        var file = new FileInfo(resource.FullPath);
        var key = (resource.FullPath, file.LastWriteTimeUtc, file.Length);
        CachedThumbnail? cached;
        lock (Sync)
            Entries.TryGetValue(key, out cached);
        if (cached is not null)
        {
            using var buffer = new MemoryStream(cached.Data);
            return new Preview(new Bitmap(buffer), cached.Resolution);
        }

        var preview = Decode(resource, file, cancellationToken);
        var thumbnail = preview.Bitmap;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var buffer = new MemoryStream();
            thumbnail.Save(buffer);
            if (buffer.Length > Capacity)
                return preview;
            var encoded = buffer.ToArray();
            lock (Sync)
            {
                if (Entries.ContainsKey(key))
                    return preview;
                while (_used + encoded.Length > Capacity && Age.TryDequeue(out var expired))
                {
                    _used -= Entries[expired].Data.Length;
                    Entries.Remove(expired);
                }
                Entries.Add(key, new CachedThumbnail(encoded, preview.Resolution));
                Age.Enqueue(key);
                _used += encoded.Length;
            }
            return preview;
        }
        catch
        {
            thumbnail.Dispose();
            throw;
        }
    }

    private static Preview Decode(ResourceFileItem resource, FileInfo file, CancellationToken cancellationToken)
    {
        if (resource.IsVideo)
        {
            var (bitmap, resolution) = VideoFramePreview.Capture(file.FullName, cancellationToken);
            return new Preview(bitmap, resolution);
        }

        if (resource.IsFont)
        {
            var sample = CrossPlatformPreviewProvider.GetFontPreview(file.FullName, "Aa Bb Cc 123", 256, 76);
            return new Preview(sample ?? throw new InvalidOperationException("The font could not be loaded."), "");
        }

        var size = "";
        try
        {
            var dimensions = new MagickImageInfo(file.FullName);
            size = $"{dimensions.Width} × {dimensions.Height}";
        }
        catch (MagickException) { }

        using var input = file.OpenRead();
        return new Preview(Bitmap.DecodeToWidth(input, 256), size);
    }
}
