using System.Text.RegularExpressions;

namespace RenPyVisualScriptMVVM.Infrastructure.StoryStorage.Parsers;

// Use the same boundaries when indexing a say statement and patching its source.
internal static class RenPySayStatement
{
    private static readonly Regex Pattern = new(
        """\G(?<statement>(?<prefix>[ \t]*(?:(?<speaker>[\p{L}_][\p{L}\p{Nd}_]*)(?<gap>[ \t]*))?)(?<quote>['"])(?<text>(?:\\.|(?!\k<quote>)[^\\])*)\k<quote>(?<suffix>[ \t]*(?:#[^\r\n]*)?))(?<ending>\r\n|\r|\n|\z)""",
        RegexOptions.Compiled);

    public static Match Match(string source, int offset = 0) => Pattern.Match(source, offset);

    // Ren'Py folds physical line wrapping before decoding explicit \n escapes.
    public static string Decode(Match match) =>
        Regex.Unescape(Regex.Replace(match.Groups["text"].Value, @"[ \t]*[\r\n]+[ \t\r\n]*", " "));
}
