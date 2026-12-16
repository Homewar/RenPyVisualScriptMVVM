using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace RenPyVisualScriptMVVM.Modules.Editors.Services;

public sealed class ScriptDocument
{
    internal const string DetachedTransferMarker = "# graph-editor: detached ";
    internal const string GraphPythonMarker = "# graph-editor: python ";
    internal const string GraphCopiedLabelMarker = "# graph-editor: copied label";
    internal const string GraphCopiedPythonMarker = "# graph-editor: inspect copied python";
    internal const string GraphCopiedDirectPythonMarker = "# graph-editor: copied direct python";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private const string Identifier = @"[\p{L}\p{Nl}_][\p{L}\p{Nl}\p{Mn}\p{Mc}\p{Nd}\p{Pc}]*";
    private const string LabelName = $@"(?<name>\.{Identifier}|{Identifier}(?:\.{Identifier})?)";
    private static readonly Regex Label = new($@"^label\s+{LabelName}(?:\s*\(.*\))?(?:\s*hide)?\s*:$", RegexOptions.CultureInvariant);
    private static readonly Regex LabelStart = new($@"^label\s+{LabelName}(?=\s|\(|:|$)", RegexOptions.CultureInvariant);
    private static readonly Regex PythonBlock = new(
        @"^(?:init(?:\s+[+-]?\d+)?\s+)?python(?:\s+early)?(?:\s+hide)?(?:\s+in\s+[\w.]+)?\s*:$");
    private static readonly Regex Terminal = new(@"^(?:jump|return)\b");
    private static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase)
        { "tl", "cache", "saves" };

    public string Path { get; }
    public string Text { get; }
    public string Hash { get; }
    public bool HasBom { get; }
    public string Newline { get; }
    public IReadOnlyList<ScriptStatement> Statements { get; }
    public bool HasCompleteLexing { get; }
    public string? Diagnostic { get; }
    public bool IsStoryFile => !new[] { "screens.rpy", "gui.rpy", "options.rpy" }
        .Contains(System.IO.Path.GetFileName(Path), StringComparer.OrdinalIgnoreCase);

    public ScriptDocument(string path, byte[] bytes)
    {
        Path = path;
        Hash = ComputeHash(bytes);
        HasBom = bytes.AsSpan().StartsWith(Encoding.UTF8.GetPreamble());
        try
        {
            Text = Utf8.GetString(bytes.AsSpan(HasBom ? 3 : 0));
        }
        catch (DecoderFallbackException)
        {
            Text = Encoding.UTF8.GetString(bytes.AsSpan(HasBom ? 3 : 0));
            Newline = "\n";
            Statements = Array.Empty<ScriptStatement>();
            Diagnostic = "Source is not valid UTF-8; graph changes are disabled for this file.";
            return;
        }
        Newline = Regex.Match(Text, "\r\n|\n|\r").Value;
        if (Newline.Length == 0)
            Newline = "\n";
        (Statements, HasCompleteLexing) = ReadStatements(Text);
        if (!HasCompleteLexing)
            Diagnostic = "Incomplete or unbalanced source statements; graph changes are disabled for this file.";
    }

    public static string ComputeHash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    public byte[] Encode(string text) => HasBom
        ? Encoding.UTF8.GetPreamble().Concat(Utf8.GetBytes(text)).ToArray()
        : Utf8.GetBytes(text);

    public static IEnumerable<string> Enumerate(string root)
    {
        var game = System.IO.Path.Combine(root, "game");
        if (!Directory.Exists(game) || File.GetAttributes(game).HasFlag(FileAttributes.ReparsePoint))
            yield break;

        foreach (var file in Visit(game))
            yield return System.IO.Path.GetRelativePath(root, file).Replace('\\', '/');

        static IEnumerable<string> Visit(string directory)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory).OrderBy(x => x, StringComparer.Ordinal))
            {
                var flags = File.GetAttributes(entry);
                if (flags.HasFlag(FileAttributes.ReparsePoint))
                    continue;
                if (flags.HasFlag(FileAttributes.Directory))
                {
                    if (!Excluded.Contains(System.IO.Path.GetFileName(entry)))
                        foreach (var child in Visit(entry))
                            yield return child;
                }
                else if (System.IO.Path.GetExtension(entry).Equals(".rpy", StringComparison.OrdinalIgnoreCase))
                    yield return entry;
            }
        }
    }

    public static string GetNewRegionPath(string input)
    {
        var path = input.Trim().Replace('\\', '/');
        var name = System.IO.Path.GetFileName(path);
        if (string.IsNullOrWhiteSpace(name) || name.EndsWith('.'))
            throw new InvalidOperationException("Укажите имя файла, например game/chapter.");
        if (!path.Contains('/'))
            path = "game/" + path;
        if (!System.IO.Path.HasExtension(name))
            path += ".rpy";
        return path;
    }

    public static string ResolvePath(string root, string relative)
    {
        var parts = relative.Replace('\\', '/').Split('/');
        if (parts.Length < 2 || parts[0] != "game" ||
            !parts[^1].EndsWith(".rpy", StringComparison.OrdinalIgnoreCase) || parts[^1].Length <= 4)
            throw new InvalidOperationException($"Expected a .rpy path inside game/: {relative}");

        var path = System.IO.Path.GetFullPath(root);
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException($"Linked project root: {path}");
        foreach (var part in parts)
        {
            if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
                part.Any(c => c < 32 || "<>:\"|?*".Contains(c)) ||
                Regex.IsMatch(part.Split('.')[0], @"^(?:CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³]|CONIN\$|CONOUT\$)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
                Excluded.Contains(part))
                throw new InvalidOperationException($"Invalid script path: {relative}");
            path = System.IO.Path.Combine(path, part);
            try
            {
                if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidOperationException($"Linked script path: {path}");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return path;
    }

    public string? GetLabel(ScriptStatement statement)
    {
        var match = Label.Match(statement.Code);
        return match.Success ? match.Groups["name"].Value : null;
    }

    internal static bool IsLabelDeclaration(string code) =>
        code.StartsWith("label", StringComparison.Ordinal) && (code.Length == 5 || char.IsWhiteSpace(code[5]));

    internal static bool IsPythonBlock(ScriptStatement statement) => PythonBlock.IsMatch(statement.Code);

    internal Guid? GetGraphPythonId(ScriptStatement statement)
    {
        if (!IsPythonBlock(statement))
            return null;
        var source = Text.AsSpan(statement.Start, statement.End - statement.Start);
        var marker = source.LastIndexOf(GraphPythonMarker.AsSpan(), StringComparison.Ordinal);
        return marker >= 0 && Guid.TryParseExact(source[(marker + GraphPythonMarker.Length)..].Trim(), "N", out var id) &&
            id != Guid.Empty ? id : null;
    }

    public bool EndsWithTransfer(int first, int end)
    {
        if (end <= first + 1)
            return false;
        var indent = Statements[first + 1].Indent;
        var last = Statements.Skip(first + 1).Take(end - first - 1).LastOrDefault(s => s.Indent == indent);
        return last is not null && Terminal.IsMatch(last.Code);
    }

    private static (IReadOnlyList<ScriptStatement>, bool) ReadStatements(string text)
    {
        var statements = new List<ScriptStatement>();
        var code = new StringBuilder();
        var delimiters = new Stack<char>();
        var quote = '\0';
        var triple = false;
        var continued = false;
        var malformed = false;
        var start = 0;
        var line = 0;
        var startLine = 0;
        var indent = 0;

        foreach (Match physical in Regex.Matches(text, @"[^\r\n]*(?:\r\n|\r|\n|$)"))
        {
            if (physical.Length == 0)
                break;
            line++;
            var raw = physical.Value.TrimEnd('\r', '\n');
            if (quote == '\0' && (delimiters.Count > 0 || continued) && LabelStart.IsMatch(raw))
            {
                malformed = true;
                delimiters.Clear();
                continued = false;
                code.Clear();
            }
            if (quote == '\0' && delimiters.Count == 0 && !continued)
            {
                start = physical.Index;
                startLine = line;
                indent = raw.Length - raw.TrimStart(' ', '\t').Length;
            }
            continued = false;
            var mismatched = false;
            for (var i = 0; i < raw.Length; i++)
            {
                var c = raw[i];
                var three = i + 2 < raw.Length && raw[i + 1] == c && raw[i + 2] == c;
                if (quote != '\0')
                {
                    if (c == '\\')
                        i++;
                    else if (c == quote && (!triple || three))
                    {
                        quote = '\0';
                        if (triple)
                            i += 2;
                    }
                    continue;
                }
                if (c == '#')
                    break;
                if (c is '\'' or '"' or '`')
                {
                    code.Append("''");
                    quote = c;
                    triple = three;
                    if (triple)
                        i += 2;
                    continue;
                }
                if (c is '(' or '[' or '{')
                    delimiters.Push(c);
                if (c is ')' or ']' or '}')
                {
                    var expected = c switch { ')' => '(', ']' => '[', _ => '{' };
                    if (!delimiters.TryPop(out var opening) || opening != expected)
                    {
                        mismatched = true;
                        break;
                    }
                }
                if (c == '\\' && i == raw.Length - 1)
                    continued = true;
                else
                    code.Append(c);
            }

            if (mismatched)
            {
                malformed = true;
                delimiters.Clear();
                code.Clear();
                continue;
            }
            if (quote != '\0' || delimiters.Count != 0 || continued)
            {
                code.Append(' ');
                continue;
            }
            var value = code.ToString().Trim();
            if (value.Length > 0)
                statements.Add(new ScriptStatement(start, physical.Index + physical.Length, startLine, line, indent, value));
            code.Clear();
        }
        return (statements, !malformed && delimiters.Count == 0 && quote == '\0' && !continued);
    }
}

public sealed record ScriptStatement(int Start, int End, int Line, int EndLine, int Indent, string Code);
