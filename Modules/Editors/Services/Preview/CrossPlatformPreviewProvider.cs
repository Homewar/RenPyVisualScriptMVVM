using Avalonia.Media.Imaging;
using ImageMagick;
using ImageMagick.Drawing;
using System.IO;

namespace RenPyVisualScriptMVVM.Modules.Editors.Services.Preview;

internal static class CrossPlatformPreviewProvider
{
    public static Bitmap? GetFontPreview(string path, string previewText, int width, int height)
    {
        try
        {
            using var image = new MagickImage(new MagickColor("#202022"), (uint)width, (uint)height);
            var drawables = new Drawables()
                .Font(path)
                .FontPointSize(18)
                .FillColor(new MagickColor("#E6E6E6"))
                .TextAlignment(TextAlignment.Left)
                .Text(10, (height / 2.0) + 6, previewText);

            drawables.Draw(image);

            using var stream = new MemoryStream();
            image.Write(stream, MagickFormat.Png32);
            stream.Position = 0;
            return new Bitmap(stream);
        }
        catch (MagickException)
        {
            return null;
        }
    }
}
