using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using RenPyVisualScriptMVVM.Modules.Editors.Services;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

internal sealed class StoryVariableIndex
{
    internal sealed record Usage(string Name, int Line, bool Writes, bool Reads);

    private const string Identifier = @"[\p{L}_][\p{L}\p{Nd}_]*(?:\.[\p{L}_][\p{L}\p{Nd}_]*)*";
    private static readonly Regex Declaration = new($@"^(?:define|default)\s+(?<name>{Identifier})\s*=(?!=)");
    private static readonly Regex Expression = new(@"^(?:\$\s*|(?:if|elif|while)\s+|(?:jump|call)\s+expression\s+)(?<code>.+)");
    private static readonly Regex Assignment = new($@"^(?<name>{Identifier})\s*(?<operator>\*\*=|//=|<<=|>>=|[+\-*/%@&|^]=|=(?!=))");
    private static readonly Regex Names = new(Identifier);

    private readonly Dictionary<string, Usage[]> _byPath;

    public StoryVariableIndex(IEnumerable<ScriptDocument> documents, IEnumerable<string> characters)
    {
        var source = documents.ToArray();
        var declarations = source.SelectMany(document => document.Statements)
            .Select(statement => Declaration.Match(statement.Code))
            .Where(match => match.Success)
            .Select(match => match.Groups["name"].Value)
            .Except(characters, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        _byPath = source.ToDictionary(document => document.Path, document => document.Statements
            .SelectMany(statement => Inspect(statement, declarations)).ToArray(), StringComparer.Ordinal);
    }

    public IEnumerable<Usage> InScene(string path, int firstLine, int lastLine)
    {
        if (!_byPath.TryGetValue(path, out var usages))
            yield break;
        var left = 0;
        var right = usages.Length;
        while (left < right)
        {
            var middle = left + (right - left) / 2;
            if (usages[middle].Line <= firstLine)
                left = middle + 1;
            else
                right = middle;
        }
        for (var index = left; index < usages.Length && usages[index].Line <= lastLine; index++)
            yield return usages[index];
    }

    private static IEnumerable<Usage> Inspect(ScriptStatement statement, HashSet<string> declarations)
    {
        var expression = Expression.Match(statement.Code);
        if (!expression.Success)
            yield break;

        var code = expression.Groups["code"].Value;
        var assignment = statement.Code.StartsWith('$') ? Assignment.Match(code) : Match.Empty;
        var target = assignment.Success ? assignment.Groups["name"].Value : null;
        var reads = Names.Matches(code[assignment.Length..]).Select(match => match.Value)
            .Where(declarations.Contains).ToHashSet(StringComparer.Ordinal);
        if (target is not null && declarations.Contains(target))
            yield return new Usage(target, statement.Line, true, reads.Remove(target) || assignment.Groups["operator"].Value != "=");
        foreach (var name in reads)
            yield return new Usage(name, statement.Line, false, true);
    }
}
