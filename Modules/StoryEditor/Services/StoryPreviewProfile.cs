using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using RenPyVisualScriptMVVM.Modules.StoryEditor.Models;
using RenPyVisualScriptMVVM.Modules.Editors.Services;

namespace RenPyVisualScriptMVVM.Modules.StoryEditor.Services;

internal sealed record DialogueAppearance(string? Font, string Color, double Size, double Kerning = 0, bool Bold = false, bool Italic = false);

public sealed record StorySceneCue(int Line, string Summary);

internal sealed class StoryPreviewProfile
{
    private const string Quoted = "['\"]";
    private static readonly Regex FontAliasAssignment = new(
        """^(?:define(?:\s+[-+]?\d+)?\s+|\$\s*)?config\.font_name_map\s*\[\s*""" +
        """(?:"(?<name>[^"]+)"|'(?<name>[^']+)')\s*\]\s*=\s*""" +
        """(?:"(?<file>[^"]+)"|'(?<file>[^']+)')\s*(?:#.*)?$""",
        RegexOptions.CultureInvariant);
    private readonly Dictionary<string, string> _fontAliases = new(StringComparer.Ordinal);
    private readonly HashSet<string> _fontPaths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _fontPathsIgnoringCase = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _globals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _characters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, string>> _styles = new(StringComparer.Ordinal);
    private readonly List<(int Line, string File)> _scenes = new();
    public IReadOnlyList<StorySceneCue> Cues { get; private set; } = [];
    public string[] FontChoices => _fontPaths.Concat(_fontAliases.Keys).Distinct(StringComparer.Ordinal)
        .OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();

    public void IncludeFont(string relativePath)
    {
        var path = relativePath.Replace('\\', '/');
        _fontPaths.Add(path);
        _fontPathsIgnoringCase.TryAdd(path, path);
    }

    public string? FontPath(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
            return null;
        if (_fontAliases.TryGetValue(reference, out var filename))
            reference = filename;

        var path = reference.Replace('\\', '/');
        return FindFontPath(path) ?? FindFontPath("fonts/" + path) ?? path;
    }

    private string? FindFontPath(string path) =>
        _fontPaths.Contains(path) ? path : _fontPathsIgnoringCase.GetValueOrDefault(path);

    public string[] Styles => _styles.Keys.OrderBy(name => name).ToArray();
    public string? TextboxImage { get; private set; }
    public double Width => Number(_globals, "config.screen_width", 1280, 320, 7680);
    public double Height => Number(_globals, "config.screen_height", 720, 200, 4320);
    public double TextboxHeight => Number(_globals, "gui.textbox_height", Height * .27, 40, Height);
    public double DialogueWidth => Number(_globals, "gui.dialogue_width", Width * .72, 80, Width);
    public double DialogueX => Number(_globals, "gui.dialogue_xpos", (Width - DialogueWidth) / 2, 0, Width);
    public double DialogueY => Number(_globals, "gui.dialogue_ypos", TextboxHeight * .38, 0, Height);
    public double NameX => Number(_globals, "gui.name_xpos", DialogueX, 0, Width);
    public double NameY => Number(_globals, "gui.name_ypos", TextboxHeight * .12, 0, Height);
    public double Speed => Number(_globals, "preferences.text_cps", 30, 0, 500);
    public string? BackgroundAt(int line) => _scenes.LastOrDefault(scene => scene.Line <= line).File;

    public string SpeakerName(string code)
    {
        if (!_characters.TryGetValue(code, out var declaration))
            return code;
        var name = Regex.Match(declaration, "^\\s*['\"](?<name>[^'\"]+)['\"]");
        return name.Success ? name.Groups["name"].Value : code;
    }

    public DialogueAppearance Inherited(string speaker)
    {
        _characters.TryGetValue(speaker, out var definition);
        var appearance = new DialogueAppearance(Literal("gui.text_font"), Literal("gui.text_color") ?? "#FFFFFF",
            Number(_globals, "gui.text_size", 32, 6, 150));
        appearance = ApplyStyle(appearance, "say_dialogue", new HashSet<string>(StringComparer.Ordinal));
        if (definition is null)
            return appearance;
        var characterStyle = ReadArgument(definition, "what_style");
        if (characterStyle is not null)
            appearance = ApplyStyle(appearance, characterStyle, new HashSet<string>(StringComparer.Ordinal));
        return appearance with
        {
            Font = ReadArgument(definition, "what_font") ?? appearance.Font,
            Color = ReadArgument(definition, "what_color") ?? appearance.Color,
            Size = Size(ReadArgument(definition, "what_size"), appearance.Size)
        };
    }

    public string NameColor(string speaker) =>
        (_characters.TryGetValue(speaker, out var declaration) ? ReadArgument(declaration, "who_color") ?? ReadArgument(declaration, "color") : null)
        ?? Literal("gui.accent_color") ?? "#B6CDE5";

    public DialogueAppearance Resolve(DialogueAppearance appearance, IReadOnlyList<StoryTextTag> tags)
    {
        foreach (var tag in tags)
        {
            appearance = tag.Name switch
            {
                "" when tag.Value is { } style => ApplyStyle(appearance, style, new HashSet<string>(StringComparer.Ordinal)),
                "b" => appearance with { Bold = true },
                "i" => appearance with { Italic = true },
                "font" => appearance with { Font = tag.Value },
                "color" when tag.Value is not null => appearance with { Color = tag.Value },
                "size" => appearance with { Size = Size(tag.Value, appearance.Size) },
                "k" when double.TryParse(tag.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var spacing) && double.IsFinite(spacing) =>
                    appearance with { Kerning = Math.Clamp(spacing, -8, 30) },
                _ => appearance
            };
        }
        return appearance;
    }

    private DialogueAppearance ApplyStyle(DialogueAppearance appearance, string style, HashSet<string> visited)
    {
        if (!visited.Add(style) || !_styles.TryGetValue(style, out var properties))
            return appearance;
        if (properties.TryGetValue("is", out var parent))
            appearance = ApplyStyle(appearance, parent, visited);
        return appearance with
        {
            Font = ReadStyleValue(properties, "font") ?? appearance.Font,
            Color = ReadStyleValue(properties, "color") ?? appearance.Color,
            Size = Size(ReadStyleValue(properties, "size"), appearance.Size),
            Bold = ReadStyleValue(properties, "bold") is { } bold ? bold == "True" : appearance.Bold,
            Italic = ReadStyleValue(properties, "italic") is { } italic ? italic == "True" : appearance.Italic
        };
    }

    private string? ReadStyleValue(Dictionary<string, string> properties, string name) =>
        properties.TryGetValue(name, out var value) ? Literal(value) ?? value.Trim('\'', '"') : null;

    private string? Literal(string key) => _globals.TryGetValue(key, out var value) ? value.Trim('\'', '"') : null;
    private static string? ReadArgument(string text, string key)
    {
        var match = Regex.Match(text, $@"\b{key}\s*=\s*(?:{Quoted}(?<value>[^'""]*){Quoted}|(?<value>\d+))");
        return match.Success ? match.Groups["value"].Value : null;
    }

    private static double Size(string? value, double inherited)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var size) || !double.IsFinite(size))
            return inherited;
        return Math.Clamp(value!.StartsWith('+') || value.StartsWith('-') ? inherited + size : size, 6, 150);
    }

    private static double Number(Dictionary<string, string> values, string key, double fallback, double min, double max) =>
        values.TryGetValue(key, out var text) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
        && double.IsFinite(number) ? Math.Clamp(number, min, max) : fallback;

    public static StoryPreviewProfile Load(string? project, StoryTextLabelItem? label)
    {
        var result = new StoryPreviewProfile();
        if (string.IsNullOrWhiteSpace(project))
            return result;
        var game = Path.Combine(project, "game");
        if (!Directory.Exists(game))
            return result;
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            var files = Directory.EnumerateFiles(game, "*", options).Where(path =>
                !Path.GetRelativePath(game, path).Split(Path.DirectorySeparatorChar).Any(part => part is "tl" or "saves" or "cache")).ToArray();
            foreach (var path in files.OrderBy(path => path, StringComparer.Ordinal))
            {
                if (Path.GetExtension(path).ToLowerInvariant() is ".ttf" or ".otf" or ".ttc" or ".woff" or ".woff2")
                {
                    result.IncludeFont(Path.GetRelativePath(game, path));
                }
            }
            result.TextboxImage = FindAsset(game, "gui/textbox.png");
            var images = new Dictionary<string, string>(StringComparer.Ordinal);
            var scenePath = label is null ? null : Path.GetFullPath(Path.Combine(project, label.FilePath));
            if (scenePath is not null && label is not null && files.Contains(scenePath))
            {
                var script = new ScriptDocument(label.FilePath, File.ReadAllBytes(scenePath));
                result.Cues = script.Statements.Where(statement => statement.Line > label.Line)
                    .TakeWhile(statement => statement.Indent > 0)
                    .Where(statement => Regex.IsMatch(statement.Code, @"^(scene|show|hide|play|queue|stop|pause|menu|if|elif|else|jump|call|return|python)\b|^\$"))
                    .Select(statement =>
                    {
                        var line = script.Text[statement.Start..statement.End].Split('\n', '\r')[0].Trim();
                        return new StorySceneCue(statement.Line, line.StartsWith('$') ? "Python statement" : line);
                    }).ToArray();
            }
            var refs = new List<(int Line, string Name)>();
            foreach (var script in files.Where(path => Path.GetExtension(path).Equals(".rpy", StringComparison.OrdinalIgnoreCase)))
            {
                string? styleName = null;
                var lineNumber = 0;
                foreach (var raw in File.ReadLines(script))
                {
                    lineNumber++;
                    var line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith('#'))
                        continue;
                    if (!char.IsWhiteSpace(raw[0]))
                        styleName = null;
                    if (line.Contains("config.font_name_map", StringComparison.Ordinal))
                    {
                        var alias = FontAliasAssignment.Match(line);
                        if (alias.Success)
                            result._fontAliases[alias.Groups["name"].Value] = alias.Groups["file"].Value;
                    }
                    var gui = Regex.Match(line, "^define\\s+((?:gui|config|preferences)\\.[\\w]+)\\s*=\\s*(['\"][^'\"]*['\"]|[-+]?\\d+(?:\\.\\d+)?)\\s*(?:#.*)?$");
                    if (gui.Success)
                        result._globals[gui.Groups[1].Value] = gui.Groups[2].Value;
                    var init = Regex.Match(line, @"^gui\.init\(\s*(\d+)\s*,\s*(\d+)\s*\)");
                    if (init.Success)
                    {
                        result._globals["config.screen_width"] = init.Groups[1].Value;
                        result._globals["config.screen_height"] = init.Groups[2].Value;
                    }
                    var character = Regex.Match(line, @"^define\s+(\w+)\s*=\s*Character\((.*)\)\s*(?:#.*)?$");
                    if (character.Success)
                        result._characters[character.Groups[1].Value] = character.Groups[2].Value;
                    var style = Regex.Match(line, @"^style\s+(\w+)(?:\s+is\s+(\w+))?\s*:");
                    if (style.Success)
                    {
                        styleName = style.Groups[1].Value;
                        if (!result._styles.TryGetValue(styleName, out var group))
                            result._styles[styleName] = group = new(StringComparer.Ordinal);
                        if (style.Groups[2].Success)
                            group["is"] = style.Groups[2].Value;
                    }
                    else if (styleName is not null)
                    {
                        var property = Regex.Match(line, @"^(font|color|size|bold|italic)\s+(.+)$");
                        if (property.Success)
                            result._styles[styleName][property.Groups[1].Value] = property.Groups[2].Value;
                    }
                    var image = Regex.Match(line, "^image\\s+([\\w ]+)\\s*=\\s*['\"]([^'\"]+)['\"]");
                    if (image.Success && FindAsset(game, image.Groups[2].Value) is { } imagePath)
                        images[image.Groups[1].Value.Trim()] = imagePath;
                    if (script == scenePath && label is not null && lineNumber >= label.Line)
                    {
                        var scene = Regex.Match(line, @"^scene(?:\s+([\w ]+))?(?:#.*)?$");
                        if (scene.Success)
                            refs.Add((lineNumber, scene.Groups[1].Value.Trim()));
                    }
                }
            }
            foreach (var (line, image) in refs)
            {
                images.TryGetValue(image, out var path);
                path ??= files.FirstOrDefault(file => Path.GetExtension(file).ToLowerInvariant() is ".png" or ".jpg" or ".webp"
                    && Path.GetFileNameWithoutExtension(file).Replace('_', ' ').Equals(image, StringComparison.OrdinalIgnoreCase));
                result._scenes.Add((line, path ?? ""));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
        return result;
    }

    private static string? FindAsset(string game, string filename)
    {
        if (Path.IsPathRooted(filename))
            return null;
        var path = Path.GetFullPath(Path.Combine(game, filename));
        var relative = Path.GetRelativePath(game, path);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && File.Exists(path) ? path : null;
    }
}
