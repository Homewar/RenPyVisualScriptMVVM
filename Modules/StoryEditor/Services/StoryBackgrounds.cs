using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace RenPyVisualScriptMVVM.Modules.StoryEditor.Services;

// Resolve static image declarations only. Project Python is never executed for previews.
internal sealed class StoryBackgrounds
{
    private sealed record ImageRef(string Path, int Width = 0, int Height = 0);
    private readonly Dictionary<string, string> _paths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ImageRef> _images = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(int Line, string Action, string Name)> _commands = [];

    public static bool IsVideo(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".webm" or ".mp4" or ".ogv" or ".avi" or ".mkv";

    public StoryBackgrounds(string game, IEnumerable<string> files)
    {
        foreach (var file in files.OrderBy(f => f, StringComparer.Ordinal))
        {
            if (Path.GetExtension(file).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp")
                && !IsVideo(file)) continue;
            var relative = Path.GetRelativePath(game, file).Replace('\\', '/');
            _paths.TryAdd(relative, file);
            if (!relative.StartsWith("images/", StringComparison.OrdinalIgnoreCase)) continue;
            var name = Path.GetFileNameWithoutExtension(file);
            _images.TryAdd(name, new ImageRef(file));
            _images.TryAdd(name.Replace('_', ' '), new ImageRef(file));
        }
    }

    public void Read(string line, int number, bool currentFile)
    {
        if (line.StartsWith("image ", StringComparison.Ordinal))
        {
            var assignment = Regex.Match(line, @"^image\s+([\w -]+?)\s*=\s*(.+)$");
            if (!assignment.Success) return;
            var value = assignment.Groups[2].Value;
            var literal = Regex.Match(value, """^(?:(?:im\.Scale|Image|Transform)\s*\(\s*|Movie\s*\(.*?\bplay\s*=\s*)?["'](?<file>[^"']+)["']""");
            if (!literal.Success || !_paths.TryGetValue(literal.Groups["file"].Value.Replace('\\', '/'), out var path))
                return;
            var size = Regex.Match(value, """(?:im\.Scale\s*\(\s*["'][^"']+["']\s*,|size\s*=\s*\()\s*(\d+)\s*,\s*(\d+)""");
            int.TryParse(size.Groups[1].Value, out var width);
            int.TryParse(size.Groups[2].Value, out var height);
            _images[assignment.Groups[1].Value] = new ImageRef(path, width, height);
            return;
        }
        if (!currentFile) return;
        var command = Regex.Match(line, @"^(scene|show|hide)\b\s*([^#:]*)");
        if (!command.Success) return;
        var name = Regex.Split(command.Groups[2].Value, @"\s+(?:with|at|as|onlayer|zorder|behind)\b")[0].Trim();
        if (name.StartsWith("screen ", StringComparison.Ordinal) || name.StartsWith("layer ", StringComparison.Ordinal)) return;
        if (name.StartsWith("expression ", StringComparison.Ordinal)) name = name[11..].TrimStart();
        _commands.Add((number, command.Groups[1].Value, name.Trim('"', '\'')));
    }

    public IEnumerable<(int Line, string File)> Resolve(double width, double height)
    {
        // A full-screen show can cover a scene. Hiding it reveals the previous background.
        var layers = new List<(string Tag, string File)>();
        foreach (var (line, action, name) in _commands)
        {
            var tag = name.Split(' ')[0];
            if (action == "hide")
            {
                if (layers.RemoveAll(l => l.Tag == tag) == 0) continue;
            }
            else
            {
                _images.TryGetValue(name, out var image);
                if (image == null && _paths.TryGetValue(name, out var direct)) image = new ImageRef(direct);
                if (action == "scene") layers.Clear();
                else
                {
                    if (image == null || !(image.Width >= width && image.Height >= height ||
                        tag == "bg" || name.StartsWith("bg_", StringComparison.Ordinal) ||
                        name.EndsWith("_bg", StringComparison.Ordinal))) continue;
                    layers.RemoveAll(l => l.Tag == tag);
                }
                if (image != null) layers.Add((tag, image.Path));
            }
            yield return (line, layers.Count == 0 ? "" : layers[^1].File);
        }
    }
}
