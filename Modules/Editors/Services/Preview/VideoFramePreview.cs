using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Avalonia.Media.Imaging;
using LibVLCSharp.Shared;

namespace RenPyVisualScriptMVVM.Modules.Editors.Services.Preview;

internal static class VideoFramePreview
{
    private static readonly Lazy<LibVLC> Decoder = new(() =>
        MediaPreviewEngine.Create("--vout=dummy", "--no-audio", "--avcodec-hw=none",
            "--no-sub-autodetect-file", "--no-metadata-network-access"));

    public static (Bitmap Bitmap, string Resolution) Capture(string path, CancellationToken cancellationToken, uint snapshotWidth = 256)
    {
        var filename = Path.Combine(Path.GetTempPath(), $"renpy-frame-{Guid.NewGuid():N}.png");
        using var media = new Media(Decoder.Value, path, FromType.FromPath);
        using var player = new MediaPlayer(Decoder.Value) { EnableHardwareDecoding = false, Media = media };
        try
        {
            if (!player.Play())
                throw new InvalidOperationException("The video could not be opened.");

            var elapsed = Stopwatch.StartNew();
            while (elapsed.Elapsed < TimeSpan.FromSeconds(3))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (player.State is VLCState.Error or VLCState.Ended)
                    break;
                if (player.VoutCount > 0 && player.TakeSnapshot(0, filename, snapshotWidth, 0))
                {
                    using var input = File.OpenRead(filename);
                    uint width = 0, height = 0;
                    var resolution = player.Size(0, ref width, ref height) ? $"{width} × {height}" : "";
                    return (new Bitmap(input), resolution);
                }

                cancellationToken.WaitHandle.WaitOne(35);
            }
            throw new InvalidOperationException("No video frame could be decoded.");
        }
        finally
        {
            player.Stop();
            File.Delete(filename);
        }
    }
}
