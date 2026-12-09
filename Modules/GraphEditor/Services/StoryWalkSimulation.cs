using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using RenPyVisualScriptMVVM.Modules.Editors.Services;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

internal static class StoryWalkSimulation
{
    internal sealed record Result(bool? Available, Dictionary<string, string> Values, string? Condition);
    private sealed record Branch(int Indent, bool? Taken, bool? Active, string Expression);

    private const string Name = @"[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*";
    private const string Operand = @"(?:-?[0-9]+|" + Name + ")";
    private static readonly Regex NamePattern = new($"^(?:{Name})$");
    private static readonly Regex Default = new($@"^default\s+(?<name>{Name})\s*=\s*(?<value>-?[0-9]+|True|False)$");
    private static readonly Regex Assignment = new($@"^\$\s*(?<name>{Name})\s*(?<operator>\+=|-=|=)\s*(?<value>{Operand})$");
    private static readonly Regex Header = new(@"^(?<kind>if|elif)\s+(?<expression>.+):$|^(?<kind>else):$");
    private static readonly Regex Comparison = new($@"^(?<left>{Operand})\s*(?<operator>==|!=|<=|>=|<|>)\s*(?<right>{Operand})$");
    private static readonly Regex Transfer = new(@"^(?:jump|return)\b");
    private static readonly Regex Unsupported = new(@"^(?:\$|call\b|python\b|menu\b|while\b|for\b|show\s+screen\b)");
    private static readonly Regex Ordinary = new($@"^(?:pass$|(?:{Name}\s+)?'')");

    public static bool IsName(string name) => NamePattern.IsMatch(name);

    public static bool TryNormalize(string value, out string normalized)
    {
        if (value is "True" or "False")
        {
            normalized = value;
            return true;
        }

        if (long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
        {
            normalized = number.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        normalized = "";
        return false;
    }

    public static Dictionary<string, string> Defaults(IEnumerable<ScriptDocument> documents) => documents
        .SelectMany(document => document.Statements).Select(statement => Default.Match(statement.Code))
        .Where(match => match.Success).GroupBy(match => match.Groups["name"].Value, StringComparer.Ordinal)
        .Where(group => group.Count() == 1 && TryNormalize(group.First().Groups["value"].Value, out _))
        .ToDictionary(group => group.Key, group => group.First().Groups["value"].Value, StringComparer.Ordinal);

    public static Result Evaluate(ScriptDocument document, int labelLine, int transitionLine,
        IReadOnlyDictionary<string, string> state)
    {
        var values = new Dictionary<string, string>(state, StringComparer.Ordinal);
        var branches = new Stack<Branch>();
        bool? reachable = true;
        var statements = document.Statements;
        var left = 0;
        var right = statements.Count;
        while (left < right)
        {
            var middle = left + (right - left) / 2;
            if (statements[middle].Line <= labelLine)
                left = middle + 1;
            else
                right = middle;
        }

        for (var index = left; index < statements.Count && statements[index].Line <= transitionLine; index++)
        {
            var statement = statements[index];
            var header = Header.Match(statement.Code);
            var kind = header.Groups["kind"].Value;
            Branch? sibling = null;
            while (branches.TryPeek(out var frame) && frame.Indent >= statement.Indent)
            {
                branches.Pop();
                if (frame.Indent == statement.Indent)
                    sibling = frame;
            }

            var active = Active(branches);
            if (statement.Line == transitionLine)
            {
                var condition = branches.Count > 0
                    ? string.Join(" / ", branches.Reverse().Select(branch => branch.Expression)) : null;
                return new Result(And(reachable, active), values, condition);
            }

            if (header.Success)
            {
                var expression = header.Groups["expression"].Value;
                var passed = kind == "else" ? true : Condition(expression, values);
                var previous = kind == "if" ? false : sibling?.Taken;
                branches.Push(new Branch(statement.Indent, Or(previous, passed), And(Negate(previous), passed),
                    kind == "else" ? "else" : $"{kind} {expression}"));
                continue;
            }

            if (active == false || reachable == false)
                continue;
            var assignment = Assignment.Match(statement.Code);
            if (assignment.Success)
                Update(assignment, values, active);
            else if (Transfer.IsMatch(statement.Code))
                reachable = And(reachable, Negate(active));
            else if (Unsupported.IsMatch(statement.Code) || !Ordinary.IsMatch(statement.Code))
            {
                // Arbitrary code may change variables or leave the scene.
                values.Clear();
                reachable = null;
            }
        }
        return new Result(null, values, null);
    }

    public static Result EvaluateMenuChoice(ScriptDocument document, int labelLine, int menuLine, int choiceLine,
        IReadOnlyDictionary<string, string> state, bool entered)
    {
        if (menuLine >= choiceLine)
            return new Result(null, new(), null);
        var menu = entered ? new Result(true, new(state, StringComparer.Ordinal), null)
            : Evaluate(document, labelLine, menuLine, state);
        var choice = document.Statements.FirstOrDefault(statement => statement.Line == choiceLine);
        if (choice is null)
            return new Result(null, new(), null);
        var guard = Regex.Match(choice.Code, @"^''\s+if\s+(?<expression>.+):$");
        var expression = guard.Groups["expression"].Value;
        var passed = guard.Success ? Condition(expression, menu.Values) : choice.Code == "'':" ? true : (bool?)null;
        // The graph edge identifies the choice, while its body can contain further statements.
        return new Result(And(menu.Available, passed), new(), guard.Success ? $"if {expression}" : menu.Condition);
    }

    private static bool? Active(IEnumerable<Branch> branches) =>
        branches.Aggregate((bool?)true, (active, branch) => And(active, branch.Active));

    private static bool? Condition(string expression, IReadOnlyDictionary<string, string> values)
    {
        if (expression.StartsWith("not ", StringComparison.Ordinal))
            return Negate(ConditionAtom(expression[4..].Trim(), values));
        var comparison = Comparison.Match(expression);
        if (!comparison.Success)
            return ConditionAtom(expression, values);
        if (!Read(comparison.Groups["left"].Value, values, out var left) ||
            !Read(comparison.Groups["right"].Value, values, out var right))
            return null;
        return comparison.Groups["operator"].Value switch
        {
            "==" => left == right, "!=" => left != right, "<" => left < right, ">" => left > right,
            "<=" => left <= right, ">=" => left >= right, _ => null
        };
    }

    private static bool? ConditionAtom(string text, IReadOnlyDictionary<string, string> values) =>
        Read(text, values, out var value) ? value != 0 : null;

    private static bool Read(string input, IReadOnlyDictionary<string, string> values, out long value)
    {
        value = 0;
        if (!TryNormalize(input, out var text) &&
            (!values.TryGetValue(input, out var previous) || !TryNormalize(previous, out text)))
            return false;
        if (text is "True" or "False")
        {
            value = text == "True" ? 1 : 0;
            return true;
        }
        return long.TryParse(text, CultureInfo.InvariantCulture, out value);
    }

    private static void Update(Match assignment, Dictionary<string, string> values, bool? active)
    {
        var name = assignment.Groups["name"].Value;
        var operand = assignment.Groups["value"].Value;
        var operation = assignment.Groups["operator"].Value;
        if (active != true || !Read(operand, values, out var right))
        {
            values.Remove(name);
            return;
        }

        if (operation == "=")
        {
            values[name] = TryNormalize(operand, out var literal) ? literal : values[operand];
            return;
        }

        if (!Read(name, values, out var left))
            return;
        try
        {
            values[name] = (operation == "+=" ? checked(left + right) : checked(left - right))
                .ToString(CultureInfo.InvariantCulture);
        }
        catch (OverflowException)
        {
            values.Remove(name);
        }
    }

    private static bool? Negate(bool? value) => value.HasValue ? !value.Value : null;
    private static bool? And(bool? left, bool? right) => left == false || right == false ? false : left == true && right == true ? true : null;
    private static bool? Or(bool? left, bool? right) => Negate(And(Negate(left), Negate(right)));
}
