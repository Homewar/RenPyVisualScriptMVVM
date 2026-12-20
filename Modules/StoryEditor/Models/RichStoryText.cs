using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace RenPyVisualScriptMVVM.Modules.StoryEditor.Models;

public sealed record StoryTextTag(string Name, string? Value = null)
{
    public string Open => Value is null ? "{" + Name + "}" : "{" + Name + "=" + Value + "}";
    public string Close => "{/" + Name + "}";
}

public sealed record StoryTextRun(int Start, int Length, IReadOnlyList<StoryTextTag> Tags, string? Special);

public sealed class RichStoryText
{
    private static readonly HashSet<string> FormatTags = new(StringComparer.Ordinal)
        { "b", "i", "u", "s", "font", "color", "size", "k", "cps", "outlinecolor", "a", "" };
    private static readonly HashSet<string> ScopedTags = new(FormatTags, StringComparer.Ordinal)
        { "alpha", "rb", "rt", "art", "plain", "shader", "instance" };
    private static readonly HashSet<string> Switches = new(StringComparer.Ordinal) { "b", "i", "u", "s" };
    public const char Marker = '\u25C7';

    private sealed record Atom(char Visible, string Source, StoryTextTag[] Tags, bool Special = false);
    private readonly Atom[] _atoms;
    private string? _serialized;
    public string Text { get; }

    private RichStoryText(Atom[] atoms, string? original = null)
    {
        _atoms = atoms;
        _serialized = original;
        Text = new string(atoms.Select(atom => atom.Visible).ToArray());
    }

    public string? SpecialAt(int offset) =>
        offset >= 0 && offset < _atoms.Length && _atoms[offset].Special ? _atoms[offset].Source : null;

    internal bool HasOrdinaryText(int start, int length) => _atoms.Skip(start).Take(length).Any(atom => !atom.Special);
    public bool HasSpecial(int start, int length) => _atoms.Skip(start).Take(length).Any(atom => atom.Special);
    public bool HasOpaqueScope(int start, int length) =>
        _atoms.Skip(start).Take(length).Any(atom => atom.Tags.Any(tag => !FormatTags.Contains(tag.Name)));

    public IReadOnlyList<StoryTextTag> TagsAt(int offset) =>
        _atoms.Length == 0 ? [] : _atoms[Math.Clamp(offset, 0, _atoms.Length - 1)].Tags;

    public static RichStoryText Parse(string source)
    {
        var atoms = new List<Atom>();
        var active = new List<StoryTextTag>();
        var openings = new Stack<(int SourceStart, int AtomCount)>();
        StoryTextTag[] tags = [];
        for (var i = 0; i < source.Length;)
        {
            var start = i;
            var ch = source[i++];
            if (ch is '{' or '[' && i < source.Length && source[i] == ch)
            {
                i++;
                atoms.Add(new Atom(ch, source[start..i], tags));
                continue;
            }

            if (ch == '[')
            {
                i = ReadInterpolation(source, i);
                atoms.Add(new Atom(Marker, source[start..i], tags, true));
                continue;
            }

            if (ch == '{')
            {
                var end = source.IndexOf('}', i);
                if (end < 0)
                    throw new FormatException("Unclosed text tag. Use {{ for a literal brace.");
                var content = source[i..end];
                i = end + 1;
                if (content.StartsWith('/'))
                {
                    if (active.Count == 0 || active[^1].Name != content[1..])
                        throw new FormatException($"Unexpected closing tag: {content}.");
                    var scope = active[^1];
                    var opening = openings.Pop();
                    active.RemoveAt(active.Count - 1);
                    tags = active.ToArray();
                    if (atoms.Count == opening.AtomCount && !FormatTags.Contains(scope.Name))
                        atoms.Add(new Atom(Marker, source[opening.SourceStart..i], tags, true));
                    continue;
                }
                var parts = content.Split('=', 2);
                var name = parts[0];
                if (ScopedTags.Contains(name) || source.IndexOf("{/" + name + "}", i, StringComparison.Ordinal) >= 0)
                {
                    active.Add(new StoryTextTag(name, parts.Length > 1 ? parts[1] : null));
                    openings.Push((start, atoms.Count));
                    tags = active.ToArray();
                    continue;
                }

                atoms.Add(new Atom(Marker, source[start..i], tags, true));
                continue;
            }

            if (ch is '\r' or '\n')
            {
                if (ch == '\r' && i < source.Length && source[i] == '\n')
                    i++;
                // A line break occupies one editable character within this dialogue.
                atoms.Add(new Atom('\n', source[start..i], tags));
            }
            else
                atoms.Add(new Atom(ch, source[start..i], tags));
        }
        return new RichStoryText(atoms.ToArray(), source);
    }

    private static int ReadInterpolation(string text, int start)
    {
        var depth = 1;
        char quote = '\0';
        for (var i = start; i < text.Length; i++)
        {
            var value = text[i];
            if (quote != '\0')
            {
                if (value == '\\')
                    i++;
                else if (value == quote)
                    quote = '\0';
                continue;
            }
            if (value is '\'' or '"')
                quote = value;
            else if (value == '[')
                depth++;
            else if (value == ']' && --depth == 0)
                return i + 1;
        }
        throw new FormatException("Unclosed interpolation. Use [[ for a literal bracket.");
    }

    public RichStoryText Slice(int start, int length) =>
        start == 0 && length == _atoms.Length ? this : new RichStoryText(_atoms.AsSpan(start, length).ToArray());

    public RichStoryText Replace(int start, int length, string text, IReadOnlyList<StoryTextTag>? typingStyle = null)
    {
        var tags = typingStyle?.ToArray() ?? TagsAt(start > 0 && length == 0 ? start - 1 : start).ToArray();
        var inserted = text.Select(ch => new Atom(ch, ch switch
        {
            '{' => "{{", '[' => "[[", _ => ch.ToString()
        }, tags));
        return new RichStoryText(_atoms.Take(start).Concat(inserted).Concat(_atoms.Skip(start + length)).ToArray());
    }

    public RichStoryText Replace(int start, int length, RichStoryText inserted) =>
        new(_atoms.Take(start).Concat(inserted._atoms).Concat(_atoms.Skip(start + length)).ToArray());

    public RichStoryText ReplaceSpecial(int offset, RichStoryText special)
    {
        var atoms = (Atom[])_atoms.Clone();
        atoms[offset] = atoms[offset] with { Source = special._atoms[0].Source };
        return new RichStoryText(atoms);
    }

    public RichStoryText Format(int start, int length, string name, string? value, bool remove = false)
    {
        if (name != "*" && !FormatTags.Contains(name))
            throw new ArgumentException("Unsupported formatting property.", nameof(name));
        var selection = _atoms.Skip(start).Take(length).ToArray();
        var toggleOff = Switches.Contains(name) && selection.All(atom => atom.Tags.Any(tag => tag.Name == name));
        var formatted = selection.Select(atom =>
        {
            var other = atom.Tags.Where(tag => name == "*" ? !FormatTags.Contains(tag.Name) : tag.Name != name);
            return atom with { Tags = (name == "*" || remove || toggleOff ? other : other.Append(new StoryTextTag(name, value))).ToArray() };
        });
        return new RichStoryText(_atoms.Take(start).Concat(formatted).Concat(_atoms.Skip(start + length)).ToArray());
    }

    public IEnumerable<StoryTextRun> Runs()
    {
        for (var index = 0; index < _atoms.Length;)
        {
            var first = _atoms[index];
            var end = index + 1;
            while (!first.Special && end < _atoms.Length && !_atoms[end].Special && _atoms[end].Tags.SequenceEqual(first.Tags))
                end++;
            yield return new StoryTextRun(index, end - index, first.Tags, first.Special ? first.Source : null);
            index = end;
        }
    }

    public string ToRenPy()
    {
        if (_serialized is not null)
            return _serialized;
        var result = new StringBuilder();
        StoryTextTag[] active = [];
        foreach (var atom in _atoms)
        {
            var common = 0;
            while (common < active.Length && common < atom.Tags.Length && active[common] == atom.Tags[common])
                common++;
            for (var index = active.Length - 1; index >= common; index--)
                result.Append(active[index].Close);
            for (var index = common; index < atom.Tags.Length; index++)
                result.Append(atom.Tags[index].Open);
            result.Append(atom.Source);
            active = atom.Tags;
        }
        for (var index = active.Length - 1; index >= 0; index--)
            result.Append(active[index].Close);
        return _serialized = result.ToString();
    }
}
