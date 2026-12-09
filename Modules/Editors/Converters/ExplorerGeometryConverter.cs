using System;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace RenPyVisualScriptMVVM.Modules.Editors.Converters;

public sealed class ExplorerGeometryConverter : IValueConverter
{
    private static readonly Geometry Folder = Geometry.Parse("M1 3 H6 L8 5 H15 V13 H1 Z");
    private static readonly Geometry OpenFolder = Geometry.Parse("M1 3 H6 L8 5 H14 V7 H16 L13 14 H1 Z");
    private static readonly Geometry Code = Geometry.Parse("M5 3 L0 8 L5 13 L6 11 L3 8 L6 5 Z M11 3 L16 8 L11 13 L10 11 L13 8 L10 5 Z");
    private static readonly Geometry Image = Geometry.Parse("M1 2 H15 V14 H1 Z M3 12 H13 L9 7 L7 10 L5 8 Z");
    private static readonly Geometry Audio = Geometry.Parse("M6 3 L14 1 V11 A3 3 0 1 1 12 9 V5 L8 6 V13 A3 3 0 1 1 6 11 Z");
    private static readonly Geometry Font = Geometry.Parse("M1 2 H15 V6 H13 V4 H9 V13 H11 V15 H5 V13 H7 V4 H3 V6 H1 Z");
    private static readonly Geometry Text = Geometry.Parse("M2 1 H10 L14 5 V15 H2 Z M4 7 V8 H12 V7 Z M4 10 V11 H11 V10 Z");
    private static readonly Geometry Archive = Geometry.Parse("M1 2 H15 V6 H1 Z M2 7 H14 V15 H2 Z M6 9 V11 H10 V9 Z");

    private static readonly Geometry Jump = Geometry.Parse("M2 7 H10 L7 4 L8 2 L15 8 L8 14 L7 12 L10 9 H2 Z");
    private static readonly Geometry Call = Geometry.Parse("M2 3 H4 V9 H10 L7 6 L8 4 L15 10 L8 16 L7 14 L10 11 H2 Z");
    private static readonly Geometry Branch = Geometry.Parse("M2 2 H4 V7 H8 V3 H14 V5 H10 V11 H14 V13 H8 V9 H4 V14 H2 Z");

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        "jump" => Jump, "call" => Call, "branch" => Branch,
        "open" => OpenFolder, "folder" => Folder,
        ".rpy" or ".py" or ".json" => Code,
        ".png" or ".jpg" or ".jpeg" or ".webp" => Image,
        ".ogg" or ".mp3" or ".wav" => Audio,
        ".ttf" or ".otf" => Font, ".bak" or ".rpyc" => Archive,
        _ => Text
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
