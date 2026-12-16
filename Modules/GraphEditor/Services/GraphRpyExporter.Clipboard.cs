using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using RenPyVisualScriptMVVM.Modules.Editors.Models;
using RenPyVisualScriptMVVM.Modules.Editors.Services;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

public static partial class GraphRpyExporter
{
    private const string ClipboardName = @"\.?[\p{L}_][\p{L}\p{M}\p{Nd}_]*(?:\.[\p{L}_][\p{L}\p{M}\p{Nd}_]*)?";
    private static readonly Regex CopiedLabelHeader = new($@"^label\s+(?<name>{ClipboardName})");
    private static readonly Regex NamedMenu = new($@"^[ \t]*menu[ \t]+(?<name>{ClipboardName})(?=[ \t]*[:(])");
    private static readonly Regex ReturnAnchor = new($@"\bfrom[ \t]+(?<name>{ClipboardName})[ \t]*$");
    private static readonly Regex LiteralClipboardTarget = new($@"^\s*(?<quote>['""])(?<name>{ClipboardName})\k<quote>");
    private static readonly Regex DirectClipboardPython = new(
        $@"^[ \t]*(?:\$\s*)?renpy\s*\.\s*(?<kind>jump|call)\s*\(\s*(?<quote>['""])(?<name>{ClipboardName})\k<quote>\s*,?\s*\)\s*(?:#[^\r\n]*)?$");

    internal sealed record ClipboardPlan(IReadOnlyList<ScriptPatch> Patches, Dictionary<Guid, string> Names,
        Dictionary<string, string> Targets, Guid[] OpaqueCards)
    {
        public void Verify(ProjectStructureSnapshot before, ProjectStructureSnapshot after, GraphClipboard selection, string path)
        {
            var inserted = Names.Values.ToHashSet(StringComparer.Ordinal);
            var original = before.Links.Select(LinkShape.From).ToLookup(link => link);
            var unchanged = after.Links.Where(link => link.FileName != path || !inserted.Contains(link.Source))
                .Select(LinkShape.From).ToLookup(link => link);
            if (original.Count != unchanged.Count || original.Any(group => unchanged[group.Key].Count() != group.Count()))
                throw new InvalidOperationException("Вставка изменила бы переходы существующих сцен.");

            var targets = Targets.Values.ToHashSet(StringComparer.Ordinal);
            var newLinks = after.Links.Where(link => link.FileName == path && inserted.Contains(link.Source) &&
                link.Target.Length > 0 && link.Target != InlineBranch).ToLookup(link => (link.Source, link.Target, link.TransferKind));
            if (newLinks.Any(group => !targets.Contains(group.Key.Target)))
                throw new InvalidOperationException("Во вставленных сценах обнаружен внешний переход.");
            var expected = selection.Links.ToLookup(link => (Source: Names[link.Source], Target: Targets[link.Target],
                Transfer: link.Kind == "fallthrough" ? "jump" : link.Transfer));
            if (expected.Any(group => newLinks[group.Key].Count() < group.Count()))
                throw new InvalidOperationException("Не удалось восстановить все внутренние переходы.");

            foreach (var card in selection.Cards.Where(card => !card.Python))
                if (after.Labels.Count(label => label.FilePath == path && label.Name == Names[card.Id]) != 1)
                    throw new InvalidOperationException("Не удалось подтвердить новую метку.");
        }
    }

    internal static string ReadClipboardSource(ProjectStructureSnapshot snapshot, string path, int line, string name, Guid? python)
    {
        var file = snapshot.Documents.Single(document => document.Path == path);
        var header = file.Statements.SingleOrDefault(statement => statement.Line == line && statement.Indent == 0);
        if (!file.HasCompleteLexing || header is null ||
            (python is { } id ? file.GetGraphPythonId(header) != id :
                file.GetLabel(header) is not { } raw || raw != name &&
                (!raw.StartsWith('.') || !name.EndsWith(raw, StringComparison.Ordinal))))
            throw new InvalidOperationException($"{path}:{line}: исходник узла изменился или его нельзя выделить целиком.");
        var following = file.Statements.SkipWhile(statement => statement != header).Skip(1).ToArray();
        var body = following.TakeWhile(statement => statement.Indent > header.Indent).ToArray();
        var next = following.Skip(body.Length).FirstOrDefault();
        if (python is null && next is not null && file.GetLabel(next) is null && !IsNonRuntime(next) ||
            body.Any(statement => file.GetLabel(statement) is not null))
            throw new InvalidOperationException($"{path}:{line}: скопируйте вложенный или общий исполняемый код в редакторе исходника.");

        var end = (body.LastOrDefault() ?? header).End;
        var limit = next?.Start ?? file.Text.Length;
        foreach (Match comment in Regex.Matches(file.Text[end..limit], @"\G(?:[ \t]*(?:\r\n|\r|\n))*[ \t]+#[^\r\n]*(?:\r\n|\r|\n|$)"))
            end += comment.Length;
        return file.Text[header.Start..end];
    }

    internal static string[] ClipboardMenuNames(GraphClipboardCard card)
    {
        if (card.Python)
            return [];
        return ReadCard(card).Statements.Where(statement => NamedMenu.IsMatch(statement.Code))
            .Select(statement => QualifyClipboardName(card.Name, NamedMenu.Match(statement.Code).Groups["name"].Value)).ToArray();
    }

    internal static bool IsClipboardReference(ScriptDocument file, StructureLinkItem link)
    {
        if (link.Kind == "fallthrough")
            return true;
        var statement = file.Statements.FirstOrDefault(item => item.Line == link.TransferLine);
        return link.ScreenName is null && statement is not null && (EditableTransfer.IsMatch(statement.Code) ||
            ReadClipboardPython(file, link) is not null);
    }

    internal static GraphClipboardPythonLink? ReadClipboardPython(ScriptDocument file, StructureLinkItem link, int startLine = 1)
    {
        if (link.ScreenName is not null || link.TransferKind is not ("jump" or "call") ||
            file.Statements.FirstOrDefault(statement => statement.Line == link.TransferLine) is not { } statement)
            return null;
        var match = DirectClipboardPython.Match(file.Text[statement.Start..statement.End].TrimEnd('\r', '\n'));
        var target = match.Groups["name"].Value;
        return match.Success && !target.StartsWith('.') && target == link.Target && match.Groups["kind"].Value == link.TransferKind
            ? new GraphClipboardPythonLink(statement.Line - startLine + 1, target, link.TransferKind) : null;
    }

    internal static ClipboardPlan PlanClipboardPaste(string root, ProjectStructureSnapshot snapshot, GraphClipboard selection,
        string path, bool createFile, IReadOnlyDictionary<Guid, Guid> ids)
    {
        ScriptDocument.ResolvePath(root, path);
        if (createFile && snapshot.Documents.Any(document => path.Equals(document.Path, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"Файл уже существует: {path}");
        var destination = createFile ? new ScriptDocument(path, []) : snapshot.Documents.Single(document => document.Path == path);
        if (!destination.IsStoryFile || !destination.HasCompleteLexing)
            throw new InvalidOperationException("Файл назначения не позволяет безопасно вставить сценарий.");
        if (selection.Cards.Length == 0)
            return new ClipboardPlan([], new(), new(StringComparer.Ordinal), []);

        var names = new Dictionary<Guid, string>();
        var targets = new Dictionary<string, string>(StringComparer.Ordinal);
        var used = snapshot.Links.Select(link => link.Target).ToHashSet(StringComparer.Ordinal);
        foreach (var file in snapshot.Documents)
            foreach (var statement in file.Statements)
            {
                if (file.GetLabel(statement) is { } name)
                    used.Add(name);
                var menu = NamedMenu.Match(statement.Code);
                if (menu.Success)
                    used.Add(menu.Groups["name"].Value);
                var anchor = ReturnAnchor.Match(statement.Code);
                if (anchor.Success)
                    used.Add(anchor.Groups["name"].Value);
            }
        foreach (var card in selection.Cards.Where(card => !card.Python))
        {
            var name = UniqueName(card.Name);
            names.Add(card.Id, name);
            if (!targets.TryAdd(card.Name, name))
                throw new InvalidOperationException($"В выделении несколько меток с именем «{card.Name}».");
            foreach (var menu in ClipboardMenuNames(card))
                if (!targets.TryAdd(menu, UniqueName(menu)))
                    throw new InvalidOperationException($"Имя меню «{menu}» неоднозначно.");
        }
        var opaque = new List<Guid>();
        var blocks = selection.Cards.OrderBy(card => card.Path, StringComparer.Ordinal).ThenBy(card => card.Line)
            .Select(Rewrite).ToArray();
        var atEnd = names.Count == 0 || CanAppend(destination);
        var position = atEnd ? destination.Text.Length : FindSafeInsertion(destination);
        var separator = destination.Newline + destination.Newline;
        var text = (position > 0 && atEnd ? separator : "") +
            string.Join(separator, blocks.Select(block => block.TrimEnd('\r', '\n'))) +
            (atEnd ? destination.Newline : separator);
        var patch = BuildPatch(destination, [(position, position, text)], existed: !createFile);
        return new ClipboardPlan([patch], names, targets, opaque.ToArray());

        string UniqueName(string original)
        {
            var stem = original.Replace('.', '_').TrimStart('_');
            var prefix = (NewLabel.IsMatch(stem) ? stem : "scene") + "_copy";
            var name = prefix;
            for (var suffix = 2; !used.Add(name); suffix++)
                name = prefix + suffix;
            return name;
        }

        string Rewrite(GraphClipboardCard card)
        {
            var file = ReadCard(card);
            var header = file.Statements[0];
            var headerText = file.Text[header.Start..header.End].TrimEnd('\r', '\n');
            if (card.Python)
            {
                if (file.GetGraphPythonId(header) is not { } original)
                    throw new InvalidOperationException("Буфер содержит неполный Python-блок.");
                var executable = file.Statements.Skip(1).Any(statement => statement.Code != "pass");
                if (executable)
                    opaque.Add(card.Id);
                var marker = headerText.LastIndexOf(ScriptDocument.GraphPythonMarker, StringComparison.Ordinal);
                var markerStart = header.Start + marker;
                var end = markerStart + ScriptDocument.GraphPythonMarker.Length + original.ToString("N").Length;
                var warning = executable && !headerText.Contains(ScriptDocument.GraphCopiedPythonMarker, StringComparison.Ordinal)
                    ? ScriptDocument.GraphCopiedPythonMarker + " " : "";
                return file.Text[..markerStart] + warning + ScriptDocument.GraphPythonMarker +
                    ids[card.Id].ToString("N") + file.Text[end..];
            }

            var pythonLinks = card.PythonLinks.ToDictionary(link => link.Line);
            var hasOpaquePython = HasOpaquePython(file, pythonLinks);
            if (hasOpaquePython)
                opaque.Add(card.Id);
            var declaration = CopiedLabelHeader.Match(headerText).Groups["name"];
            if (!declaration.Success)
                throw new InvalidOperationException("Не удалось выделить объявление копируемой метки.");
            var changes = new List<(int Start, int End, string Text)> { (header.Start + declaration.Index,
                header.Start + declaration.Index + declaration.Length, names[card.Id]) };
            if (!headerText.Contains(ScriptDocument.GraphCopiedLabelMarker, StringComparison.Ordinal))
                changes.Add((header.Start + headerText.Length, header.Start + headerText.Length,
                    " " + ScriptDocument.GraphCopiedLabelMarker +
                    (hasOpaquePython ? " " + ScriptDocument.GraphCopiedPythonMarker : "")));
            else if (hasOpaquePython && !headerText.Contains(ScriptDocument.GraphCopiedPythonMarker, StringComparison.Ordinal))
                changes.Add((header.Start + headerText.Length, header.Start + headerText.Length, " " + ScriptDocument.GraphCopiedPythonMarker));

            var body = file.Statements.Skip(1).ToArray();
            var terminal = body.Length == 0 ? null : body.Last(statement => statement.Indent == body[0].Indent);
            var terminalTransfer = terminal is not null && Regex.IsMatch(terminal.Code, @"^(?:jump|return)\b");
            var namedMenus = ClipboardMenuNames(card).Length > 0;
            int? pythonIndent = null;
            foreach (var statement in body)
            {
                var raw = file.Text[statement.Start..statement.End];
                if (pythonLinks.TryGetValue(statement.Line, out var python))
                {
                    var match = DirectClipboardPython.Match(raw.TrimEnd('\r', '\n'));
                    var literal = match.Groups["name"];
                    if (!match.Success || literal.Value != python.Target || match.Groups["kind"].Value != python.Transfer)
                        throw new InvalidOperationException($"«{card.Name}»: исходная инструкция Python не совпадает со снимком.");
                    if (targets.TryGetValue(python.Target, out var renamed))
                    {
                        changes.Add((statement.Start + literal.Index, statement.Start + literal.Index + literal.Length, renamed));
                        if (!raw.Contains(ScriptDocument.GraphCopiedDirectPythonMarker, StringComparison.Ordinal))
                        {
                            var end = statement.Start + raw.TrimEnd('\r', '\n').Length;
                            changes.Add((end, end, " " + ScriptDocument.GraphCopiedDirectPythonMarker));
                        }
                    }
                    else
                        changes.Add(Disconnect(file, statement, raw, literal.Index + literal.Length + 1, python.Transfer, stop: false));
                    continue;
                }
                if (statement.Indent <= pythonIndent)
                    pythonIndent = null;
                if (pythonIndent.HasValue)
                    continue;
                if (ScriptDocument.IsPythonBlock(statement))
                {
                    pythonIndent = statement.Indent;
                    continue;
                }
                if (Regex.IsMatch(statement.Code, @"^(?:call|show)\s+screen\b|^init\b"))
                    throw new InvalidOperationException($"«{card.Name}»: вызовы screen и вложенный init требуют ручного переноса.");
                var menuToken = NamedMenu.Match(raw).Groups["name"];
                if (menuToken.Success)
                {
                    var qualified = QualifyClipboardName(card.Name, menuToken.Value);
                    changes.Add((statement.Start + menuToken.Index, statement.Start + menuToken.Index + menuToken.Length, targets[qualified]));
                    continue;
                }
                var transfer = EditableTransfer.Match(raw);
                if (!transfer.Success)
                {
                    if (Regex.IsMatch(statement.Code, @"^(?:jump|call)\b"))
                        throw new InvalidOperationException($"«{card.Name}»: непроверяемый jump или call.");
                    continue;
                }
                var kind = transfer.Groups["kind"].Value;
                var token = transfer.Groups["target"];
                var tokenStart = token.Index;
                var quoted = token.Value == "expression";
                if (quoted)
                {
                    var start = token.Index + token.Length;
                    var literal = LiteralClipboardTarget.Match(raw[start..]);
                    var tail = raw[(start + literal.Length)..].TrimStart();
                    if (!literal.Success || tail.Length > 0 && !tail.StartsWith('#') &&
                        (kind != "call" || !Regex.IsMatch(tail, @"^(?:pass\s*\(|from\s+)")))
                        throw new InvalidOperationException($"«{card.Name}»: вычисляемый переход Ren’Py требует ручного переноса.");
                    token = literal.Groups["name"];
                    tokenStart = start + token.Index;
                }
                if (token.Value.StartsWith('.') && namedMenus)
                    throw new InvalidOperationException($"«{card.Name}»: локальная ссылка после именованного menu требует проверки области имён.");
                var target = QualifyClipboardName(card.Name, token.Value);
                if (targets.TryGetValue(target, out var redirected))
                {
                    changes.Add((statement.Start + tokenStart, statement.Start + tokenStart + token.Length, redirected));
                    if (kind == "call" && ReturnAnchor.IsMatch(statement.Code))
                    {
                        if (statement.Line != statement.EndLine)
                            throw new InvalidOperationException($"«{card.Name}»: многострочный call с именованным возвратом требует ручного переноса.");
                        var comment = FindComment(raw, tokenStart + token.Length);
                        var anchor = ReturnAnchor.Match((comment < 0 ? raw : raw[..comment]).TrimEnd()).Groups["name"];
                        if (!anchor.Success)
                            throw new InvalidOperationException($"«{card.Name}»: не удалось проверить метку возврата.");
                        changes.Add((statement.Start + anchor.Index, statement.Start + anchor.Index + anchor.Length, UniqueName(anchor.Value)));
                    }
                    continue;
                }
                if (statement.Line != statement.EndLine)
                    throw new InvalidOperationException($"«{card.Name}»: внешний многострочный переход требует ручного отделения.");
                changes.Add(Disconnect(file, statement, raw, tokenStart + token.Length + (quoted ? 1 : 0), kind,
                    statement == terminal && kind == "jump"));
            }
            if (!terminalTransfer)
            {
                var offset = file.Text.Length;
                var newline = offset > 0 && file.Text[^1] is '\r' or '\n' ? "" : file.Newline;
                var indentation = body.Length == 0 ? "    " : Indent(file, body[0]);
                var instruction = card.Following is { } following && targets.TryGetValue(following, out var nextCopy)
                    ? $"jump {nextCopy}" : "return";
                changes.Add((offset, offset, newline + indentation + instruction + file.Newline));
            }
            return BuildPatch(file, changes, existed: true).After;
        }
    }

    private static (int Start, int End, string Text) Disconnect(ScriptDocument file, ScriptStatement statement,
        string raw, int afterTarget, string transfer, bool stop)
    {
        var ending = raw.EndsWith("\r\n") ? "\r\n" : raw.EndsWith('\n') ? "\n" : raw.EndsWith('\r') ? "\r" : "";
        var hash = FindComment(raw, afterTarget);
        var preserved = hash < 0 ? "" : " " + raw[hash..].TrimEnd('\r', '\n');
        var replacement = stop ? "return" : "pass " + DetachedMarker + transfer;
        return (statement.Start, statement.End, Indent(file, statement) + replacement + preserved + ending);
    }

    private static bool HasOpaquePython(ScriptDocument file, Dictionary<int, GraphClipboardPythonLink> known)
    {
        int? pythonIndent = null;
        foreach (var statement in file.Statements.Skip(1))
        {
            if (statement.Indent <= pythonIndent)
                pythonIndent = null;
            if (ScriptDocument.IsPythonBlock(statement))
                pythonIndent = statement.Indent;
            else if ((pythonIndent.HasValue && statement.Code != "pass" || statement.Code.StartsWith('$')) && !known.ContainsKey(statement.Line))
                return true;
        }
        return false;
    }

    private static ScriptDocument ReadCard(GraphClipboardCard card)
    {
        var document = new ScriptDocument(card.Path, Encoding.UTF8.GetBytes(card.Code));
        if (!document.HasCompleteLexing || document.Statements.Count == 0 || document.Statements[0].Indent != 0 ||
            document.Statements.Skip(1).Any(statement => statement.Indent == 0 || document.GetLabel(statement) is not null))
            throw new InvalidOperationException($"«{card.Name}»: буфер не содержит целый изолированный блок.");
        return document;
    }

    private static string QualifyClipboardName(string owner, string target) =>
        target.StartsWith('.') ? owner.Split('.', 2)[0] + target : target;
}
