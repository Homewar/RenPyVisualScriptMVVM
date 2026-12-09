using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Avalonia.Media;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using RenPyVisualScriptMVVM.Modules.StoryEditor.Services;
using RenPyVisualScriptMVVM.Modules.StoryEditor.ViewModels;
using System.Collections;
using System.Diagnostics.CodeAnalysis;
using Avalonia.Media.Fonts;
using Avalonia.Platform;

namespace RenPyVisualScriptMVVM.Modules.StoryEditor.Views;

internal sealed class StoryFontResolver
{
    private readonly Dictionary<string, FontFamily?> _cache = new(StringComparer.Ordinal);
    private string? _project;
    private ProjectFontCollection? _collection;
    public void Clear()
    {
        _cache.Clear();
        if (_collection is not null)
        {
            FontManager.Current.RemoveFontCollection(_collection.Key);
            _collection = null;
        }
    }
    public string? Project
    {
        get => _project;
        set
        {
            if (_project == value)
                return;
            _project = value;
            Clear();
        }
    }

    public FontFamily? Find(string? reference, StoryPreviewProfile profile)
    {
        var name = profile.FontPath(reference);
        if (name is null || Project is null)
            return null;
        if (_cache.TryGetValue(name, out var found))
            return found;
        FontFamily? family = null;
        try
        {
            if (!Path.IsPathRooted(name))
            {
                var game = Path.Combine(Project, "game");
                var path = Path.GetFullPath(Path.Combine(game, name));
                var relative = Path.GetRelativePath(game, path);
                if (relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && File.Exists(path))
                {
                    if (_collection is null)
                    {
                        _collection = new ProjectFontCollection();
                        FontManager.Current.AddFontCollection(_collection);
                    }
                    family = _collection.Load(path);
                }
            }
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException
            or InvalidOperationException or NotSupportedException) { }
        _cache[name] = family;
        return family;
    }

    private sealed class ProjectFontCollection : IFontCollection
    {
        private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Family, FontSimulations Simulations), IGlyphTypeface> _faces = new();
        private readonly List<FontFamily> _families = [];
        // Avalonia 11.3's desktop runtime exposes the file-stream loader, but its reference assembly hides it.
        private delegate bool StreamFontLoader(IFontManagerImpl manager, Stream stream, FontSimulations simulations,
            [NotNullWhen(true)] out IGlyphTypeface? face);

        private static readonly StreamFontLoader? LoadStream = typeof(IFontManagerImpl)
            .GetMethod("TryCreateGlyphTypeface", new[] { typeof(Stream), typeof(FontSimulations), typeof(IGlyphTypeface).MakeByRefType() })
            ?.CreateDelegate<StreamFontLoader>();
        private IFontManagerImpl? _manager;
        public Uri Key { get; } = new("fonts:StoryEditor-" + Guid.NewGuid().ToString("N"));
        public int Count => _families.Count;
        public FontFamily this[int index] => _families[index];
        public void Initialize(IFontManagerImpl fontManager) => _manager = fontManager;

        public FontFamily? Load(string path)
        {
            using var source = File.OpenRead(path);
            if (_manager is null || LoadStream is null || !LoadStream(_manager, source, FontSimulations.None, out var face))
                return null;
            var name = "ProjectFont" + Count.ToString(CultureInfo.InvariantCulture);
            _files.Add(name, path);
            _faces.Add((name, FontSimulations.None), face);
            var family = new FontFamily(Key + "#" + name);
            _families.Add(family);
            return family;
        }

        public bool TryGetGlyphTypeface(string familyName, FontStyle style, FontWeight weight, FontStretch stretch,
            [NotNullWhen(true)] out IGlyphTypeface? glyphTypeface)
        {
            glyphTypeface = null;
            if (!_files.TryGetValue(familyName, out var path))
                return false;
            var original = _faces[(familyName, FontSimulations.None)];
            var simulation = (style != FontStyle.Normal && original.Style == FontStyle.Normal ? FontSimulations.Oblique : FontSimulations.None)
                | (weight >= FontWeight.Bold && original.Weight < FontWeight.Bold ? FontSimulations.Bold : FontSimulations.None);
            if (_faces.TryGetValue((familyName, simulation), out glyphTypeface))
                return true;
            using var source = File.OpenRead(path);
            glyphTypeface = _manager is not null && LoadStream is not null &&
                LoadStream(_manager, source, simulation, out var styled) ? styled : original;
            _faces[(familyName, simulation)] = glyphTypeface;
            return true;
        }

        public bool TryMatchCharacter(int codepoint, FontStyle style, FontWeight weight, FontStretch stretch,
            string? familyName, CultureInfo? culture, out Typeface typeface)
        {
            if (familyName is not null && TryGetGlyphTypeface(familyName, style, weight, stretch, out var glyph)
                && glyph.TryGetGlyph((uint)codepoint, out _))
            {
                typeface = new Typeface(new FontFamily(Key + "#" + familyName), style, weight, stretch);
                return true;
            }
            typeface = default;
            return false;
        }

        public IEnumerator<FontFamily> GetEnumerator() => _families.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public void Dispose()
        {
            foreach (var face in _faces.Values.Distinct())
                face.Dispose();
            _faces.Clear();
            _files.Clear();
            _families.Clear();
        }
    }

}

internal sealed class StoryRichColorizer : DocumentColorizingTransformer
{
    public StoryTextEditorWindowViewModel? ViewModel { get; set; }
    public StoryFontResolver Fonts { get; } = new();

    protected override void ColorizeLine(DocumentLine line)
    {
        if (ViewModel is not { } vm)
            return;
        Fonts.Project = vm.ProjectPath;
        foreach (var run in vm.ReadRichRuns(line.Offset, line.EndOffset))
        {
            var start = Math.Max(line.Offset, run.Start);
            var end = Math.Min(line.EndOffset, run.Start + run.Length);
            if (end <= start)
                continue;
            var appearance = vm.PreviewProfile.Resolve(vm.PreviewProfile.Inherited(vm.SpeakerAtOffset(run.Start)), run.Tags);
            var family = Fonts.Find(appearance.Font, vm.PreviewProfile);
            ChangeLinePart(start, end, element =>
            {
                var properties = element.TextRunProperties;
                properties.SetTypeface(new Typeface(family ?? FontFamily.Default,
                    appearance.Italic ? FontStyle.Italic : FontStyle.Normal,
                    appearance.Bold ? FontWeight.Bold : FontWeight.Normal));
                properties.SetFontRenderingEmSize(Math.Clamp(appearance.Size * .63, 9, 96));
                properties.SetForegroundBrush(run.Special is null ? ToBrush(appearance.Color) : Brushes.LightSkyBlue);
                var decorations = Decorations(run.Tags.Select(tag => tag.Name));
                if (decorations is not null)
                    properties.SetTextDecorations(decorations);
            });
        }
    }

    public static IBrush ToBrush(string color)
    {
        if (color.StartsWith('#') && color.Length is 5 or 9)
        {
            var digits = color[1..];
            if (digits.Length == 4)
                digits = string.Concat(digits.Select(ch => new string(ch, 2)));
            color = "#" + digits[6..] + digits[..6];
        }
        else if (color.StartsWith('#') && color.Length == 4)
            color = "#" + string.Concat(color[1..].Select(ch => new string(ch, 2)));
        return Color.TryParse(color, out var value) ? new SolidColorBrush(value) : Brushes.White;
    }

    public static TextDecorationCollection? Decorations(IEnumerable<string> tags)
    {
        var names = tags.ToHashSet();
        if (!names.Contains("u") && !names.Contains("s"))
            return null;
        var result = new TextDecorationCollection();
        if (names.Contains("u"))
            foreach (var decoration in TextDecorations.Underline)
                result.Add(decoration);
        if (names.Contains("s"))
            foreach (var decoration in TextDecorations.Strikethrough)
                result.Add(decoration);
        return result;
    }
}
