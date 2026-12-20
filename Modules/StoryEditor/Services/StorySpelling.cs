using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using WeCantSpell.Hunspell;

namespace RenPyVisualScriptMVVM.Modules.StoryEditor.Services;

internal sealed record SpellingIssue(int Start, string Word)
{
    internal int End => Start + Word.Length;
}

internal static class StorySpelling
{
    private static readonly Lazy<WordList> Russian = new(LoadRussian);
    private static readonly Regex Words = new(@"https?://\S+|www\.\S+|\w+(?:[-‑]\w+)*",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RussianWord = new(@"^[А-Яа-яЁё]+(?:[-‑][А-Яа-яЁё]+)*$", RegexOptions.Compiled);

    private static WordList LoadRussian()
    {
        var assembly = typeof(StorySpelling).Assembly;
        using var dic = assembly.GetManifestResourceStream("ru_RU.dic") ?? throw new FileNotFoundException("ru_RU.dic");
        using var aff = assembly.GetManifestResourceStream("ru_RU.aff") ?? throw new FileNotFoundException("ru_RU.aff");
        return WordList.CreateFromStreams(dic, aff);
    }

    private static string ProjectFile(string root) => Path.Combine(root, ".projectSettings", "story-dictionary.txt");

    internal static void AddWord(string root, string word)
    {
        if (!RussianWord.IsMatch(word)) return;
        var path = ProjectFile(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path) && File.ReadLines(path).Any(line => string.Equals(line.Trim(), word, StringComparison.OrdinalIgnoreCase)))
            return;
        File.AppendAllText(path, word + Environment.NewLine);
    }

    internal static IReadOnlyList<SpellingIssue> Check(string text, string? root, IEnumerable<string> names, CancellationToken token)
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
            foreach (Match part in Words.Matches(name))
                allowed.Add(part.Value);
        if (root != null && File.Exists(ProjectFile(root)))
            foreach (var word in File.ReadLines(ProjectFile(root))) allowed.Add(word.Trim());

        var checkedWords = new Dictionary<string, bool>(StringComparer.Ordinal);
        var issues = new List<SpellingIssue>();
        foreach (Match match in Words.Matches(text))
        {
            token.ThrowIfCancellationRequested();
            var word = match.Value;
            if (word.Length is < 2 or > 64 || !RussianWord.IsMatch(word) || allowed.Contains(word)) continue;
            if (!checkedWords.TryGetValue(word, out var valid))
            {
                valid = Russian.Value.Check(word.Replace('‑', '-'));
                checkedWords.Add(word, valid);
            }
            if (!valid) issues.Add(new SpellingIssue(match.Index, word));
        }
        return issues;
    }

    internal static string[] Suggestions(string word) =>
        Russian.Value.Suggest(word).Distinct(StringComparer.Ordinal).Take(5).ToArray();
}
