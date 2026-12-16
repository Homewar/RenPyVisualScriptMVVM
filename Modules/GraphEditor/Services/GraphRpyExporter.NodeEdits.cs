using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using RenPyVisualScriptMVVM.Modules.Editors.Models;
using RenPyVisualScriptMVVM.Modules.Editors.Services;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

public static partial class GraphRpyExporter
{
    internal sealed record NewCard(string Path, string? Label, bool CreateFile, string? Jump = null, Guid? PythonId = null);
    internal sealed record SourceLabel(string Path, int Line, string Name);
    internal sealed record LinkEdit(StructureLinkItem Link, string? Target);
    internal sealed record NewOutput(SourceLabel Label, string Target);
    internal sealed record PythonDeletion(string Path, int Line, int EndLine, Guid Id);
    internal sealed record NodeEdit(NewCard? Card = null, LinkEdit? Connection = null, NewOutput? Output = null,
        SourceLabel[]? Delete = null, PythonDeletion[]? DeletePython = null, bool Bypass = false, bool ClipboardCut = false);

    internal sealed record LinkShape(string File, string Source, string Target, string Kind, string? Transfer,
        string? Menu, string? Screen, string? Variant)
    {
        public static LinkShape From(StructureLinkItem link) => new(link.FileName, link.Source, link.Target, link.Kind,
            link.TransferKind, link.MenuName, link.ScreenName, link.Kind == "menu" ? link.Description :
            link.Kind == "branch" ? link.Description.Split('→', 2)[0].Trim() : null);
    }

    internal sealed record NodeEditPlan(IReadOnlyList<ScriptPatch> Patches, IReadOnlyList<LinkShape> Links,
        IReadOnlyList<LinkEdit> Rewrites, IReadOnlySet<string> DeletedNames)
    {
        public void Verify(ProjectStructureSnapshot projected)
        {
            var actual = projected.Links.Where(link => link.Target != InlineBranch).Select(LinkShape.From).ToLookup(link => link);
            var expected = Links.ToLookup(link => link);
            if (actual.Count != expected.Count || expected.Any(group => actual[group.Key].Count() != group.Count()))
                throw new InvalidOperationException("Правка затрагивает другие переходы или неявное продолжение. Откройте исходник сцены.");
            if (DeletedNames.Count == 0)
                return;
            foreach (var document in projected.Documents)
                foreach (var statement in document.Statements)
                {
                    var direct = EditableTransfer.Match(statement.Code);
                    var target = direct.Groups["target"].Value;
                    if (direct.Success && (DeletedNames.Contains(target) || target.StartsWith('.') &&
                        DeletedNames.Any(name => name.EndsWith(target, StringComparison.Ordinal))))
                        throw new InvalidOperationException($"{document.Path}:{statement.Line}: осталась ссылка на удаляемую метку.");
                    if (Regex.IsMatch(statement.Code, @"^(?:jump|call)\s+expression\b"))
                        throw new InvalidOperationException($"{document.Path}:{statement.Line}: вычисляемая цель может ссылаться на удаляемую метку.");
                    if (!PossibleLabelReference.IsMatch(statement.Code))
                        continue;
                    var raw = document.Text[statement.Start..statement.End];
                    foreach (Match call in PossibleLabelReference.Matches(raw))
                    {
                        var literal = Regex.Match(raw[(call.Index + call.Length)..], @"^\s*(['""])(?<name>[\w.]+)\1\s*(?=[,)])");
                        if (call.Value.StartsWith("Start", StringComparison.Ordinal) &&
                            raw[(call.Index + call.Length)..].TrimStart().StartsWith(')'))
                            continue;
                        if (!literal.Success || DeletedNames.Contains(literal.Groups["name"].Value))
                            throw new InvalidOperationException($"{document.Path}:{statement.Line}: возможная ссылка на метку в Python или screen.");
                    }
                }
        }
    }

    private const string InlineBranch = "(inline branch)";
    private const string DetachedMarker = ScriptDocument.DetachedTransferMarker;
    private static readonly Regex EditableTransfer = new(
        @"^(?<indent>[ \t]*)(?<kind>jump|call)[ \t]+(?<target>\.?[\p{L}_][\p{L}\p{M}\p{Nd}_]*(?:\.[\p{L}_][\p{L}\p{M}\p{Nd}_]*)?)(?![\w.])");
    private static readonly Regex PossibleLabelReference = new(
        @"\b(?:renpy\s*\.\s*(?:jump|call|jump_out_of_context|call_in_new_context|set_return_stack)|Jump|Call|Start)\s*\(");

    internal static bool CanEditLink(StructureLinkItem? link) =>
        link is { ScreenName: null, IsComputedTarget: false } &&
        (link.TransferKind is "jump" or "call" && link.Kind is "jump" or "call" or "menu" or "branch" ||
         link.Kind == "fallthrough" || link.Kind == "menu" && link.Target == InlineBranch);

    internal static NodeEditPlan PlanNodeEdit(string root, ProjectStructureSnapshot snapshot, NodeEdit request)
    {
        var documents = snapshot.Documents.ToDictionary(document => document.Path, StringComparer.Ordinal);
        var symbols = snapshot.Symbols ?? new ScriptSymbolIndex(snapshot.Documents, snapshot.Links);
        var edits = new Dictionary<string, List<(int Start, int End, string Text)>>(StringComparer.Ordinal);
        var originalLinks = snapshot.Links.Where(link => link.Target != InlineBranch).ToList();
        var addedLinks = new List<LinkShape>();
        var rewrites = new List<LinkEdit>();
        var deleted = (request.Delete ?? []).ToDictionary(label => label.Name, StringComparer.Ordinal);
        var deletedTargets = deleted.Keys.ToHashSet(StringComparer.Ordinal);
        Action? createCard = null;

        ScriptDocument Document(string path) => documents.TryGetValue(path, out var document) &&
            document.IsStoryFile && document.HasCompleteLexing ? document :
            throw new InvalidOperationException($"{path}: проверяемый исходник недоступен.");

        if (request.Card is { } card)
        {
            ScriptDocument.ResolvePath(root, card.Path);
            if (card.CreateFile)
            {
                if (documents.Keys.Any(path => path.Equals(card.Path, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException($"Файл уже существует: {card.Path}");
                documents.Add(card.Path, new ScriptDocument(card.Path, []));
            }
            if (card.Label is { } name && (!NewLabel.IsMatch(name) || name.StartsWith('_') ||
                symbols.Find(ScriptSymbolKind.Label, name).Any() || snapshot.Labels.Any(label => label.Name == name)))
                throw new InvalidOperationException($"Недопустимое или занятое имя метки: {name}");
            var file = Document(card.Path);
            if (card.Jump is { } jump)
            {
                EnsureTarget(jump);
                VerifyArguments(jump, "jump");
                addedLinks.Add(new LinkShape(card.Path, card.Label!, jump, "jump", "jump", null, null, null));
            }
            var body = card.Label is null ? $"init python: {ScriptDocument.GraphPythonMarker}{card.PythonId:N}{file.Newline}    pass" :
                $"label {card.Label}:{file.Newline}    {(card.Jump is null ? "return" : "jump " + card.Jump)}";
            var separator = file.Text.Length == 0 ? "" : file.Newline + file.Newline;
            createCard = () =>
            {
                var existing = edits.TryGetValue(file.Path, out var changes) ? new ScriptDocument(file.Path,
                    BuildPatch(file, changes, existed: !card.CreateFile).Content) : file;
                var append = card.Label is null || CanAppend(existing);
                var position = append ? file.Text.Length : FindSafeInsertion(file);
                Add(file.Path, position, position, append ? separator + body + file.Newline :
                    body + file.Newline + file.Newline);
            };
        }

        if (request.Connection is { } change)
            ChangeLink(change);
        if (request.Output is { } output)
        {
            EnsureTarget(output.Target);
            VerifyArguments(output.Target, "jump");
            var file = Document(output.Label.Path);
            var (header, body) = FindLabel(file, output.Label);
            var implicitLink = originalLinks.SingleOrDefault(link => link.FileName == file.Path &&
                link.Source == output.Label.Name && link.Kind == "fallthrough");
            if (implicitLink is not null)
                ChangeLink(new LinkEdit(implicitLink, output.Target));
            else
            {
                var last = body.Length == 0 ? null : body.Last(statement => statement.Indent == body[0].Indent);
                if (last is { Code: "return" } && last == body[^1])
                    Add(file.Path, last.Start + last.Indent, last.Start + last.Indent + "return".Length, $"jump {output.Target}");
                else
                {
                    if (last is not null && Regex.IsMatch(last.Code, @"^(?:return|jump)\b"))
                        throw new InvalidOperationException("У сцены уже есть завершающий переход или return со значением.");
                    AppendToLabel(file, header, body, $"jump {output.Target}");
                }
                addedLinks.Add(new LinkShape(file.Path, output.Label.Name, output.Target, "jump", "jump", null, null, null));
            }
        }

        createCard?.Invoke();

        if (deleted.Count > 0)
        {
            var removedLabels = deleted.Values.Select(label =>
            {
                if (IsProtectedLabel(label.Name))
                    throw new InvalidOperationException($"«{label.Name}» используется как точка входа.");
                var file = Document(label.Path);
                var (start, end) = request.ClipboardCut
                    ? ReadCutRange(file, label)
                    : GetMovableBlock(documents.Values, file,
                        new GraphExportNode(label.Name, label.Name, label.Path, label.Line, null), isCopy: true);
                CheckPredecessor(file, label);
                return (Label: label, Start: start, End: end);
            }).ToArray();
            var incoming = originalLinks.Where(link => deletedTargets.Contains(link.Target) && !deleted.ContainsKey(link.Source)).ToArray();
            var successors = new Dictionary<string, string>(StringComparer.Ordinal);
            if (request.Bypass)
            {
                foreach (var label in deleted.Values)
                {
                    var (header, body) = FindLabel(Document(label.Path), label);
                    var jumps = originalLinks.Where(link => link.Source == label.Name && link.FileName == label.Path).ToArray();
                    if (header.Code.Contains('(') || body.Length != 1 || jumps is not [{ Kind: "jump", IsComputedTarget: false } jump] ||
                        body[0].Line != jump.TransferLine)
                        throw new InvalidOperationException($"«{label.Name}»: переподключение возможно только для метки с одним прямым jump.");
                    successors.Add(label.Name, jump.Target);
                }
                foreach (var name in successors.Keys)
                    EnsureTarget(Successor(name));
            }
            foreach (var link in incoming)
            {
                if (!request.ClipboardCut && link.Kind == "fallthrough" || request.Bypass && link.TransferKind != "jump")
                    throw new InvalidOperationException("Входящее продолжение или call требует ручного решения.");
                ChangeLink(new LinkEdit(link, request.Bypass ? Successor(link.Target) : null));
            }
            originalLinks.RemoveAll(link => deleted.ContainsKey(link.Source));
            foreach (var (label, start, end) in removedLabels)
                Add(label.Path, start, end, "");

            string Successor(string name)
            {
                var visited = new HashSet<string>(StringComparer.Ordinal);
                while (successors.TryGetValue(name, out var next))
                {
                    if (!visited.Add(name))
                        throw new InvalidOperationException("Удаляемые метки образуют замкнутую цепочку.");
                    name = next;
                }
                return name;
            }

            (int Start, int End) ReadCutRange(ScriptDocument file, SourceLabel label)
            {
                if (symbols.Find(ScriptSymbolKind.Label, label.Name).Take(2).Count() != 1)
                    throw new InvalidOperationException($"«{label.Name}»: имя метки неоднозначно.");
                var header = file.Statements.Single(statement => statement.Line == label.Line);
                var code = ReadClipboardSource(snapshot, label.Path, label.Line, label.Name, null);
                var end = header.Start + code.Length;
                var remaining = file.Statements.Where(statement => statement.Start >= end && statement.Indent == 0);
                if (file.GetLabel(header)?.StartsWith('.') == false)
                    foreach (var statement in remaining)
                    {
                        if (file.GetLabel(statement) is not { } raw)
                            continue;
                        var known = snapshot.Labels.FirstOrDefault(item => item.FilePath == file.Path && item.Line == statement.Line);
                        if (known is not null && deleted.ContainsKey(known.Name))
                            continue;
                        if (raw.StartsWith('.'))
                            throw new InvalidOperationException("Вырезание изменило бы область имени оставшейся локальной метки.");
                        break;
                    }
                foreach (var statement in file.Statements.Where(statement => statement.Start > header.Start && statement.End <= end))
                {
                    var menu = NamedMenu.Match(statement.Code);
                    var anchor = ReturnAnchor.Match(statement.Code);
                    if (menu.Success)
                        deletedTargets.Add(QualifyClipboardName(label.Name, menu.Groups["name"].Value));
                    if (anchor.Success && statement.Code.StartsWith("call ", StringComparison.Ordinal))
                        deletedTargets.Add(QualifyClipboardName(label.Name, anchor.Groups["name"].Value));
                }
                return (header.Start, end);
            }

            void CheckPredecessor(ScriptDocument file, SourceLabel label)
            {
                var top = file.Statements.Select((statement, index) => (statement, index))
                    .Where(item => item.statement.Indent == 0).ToArray();
                var position = Array.FindIndex(top, item => item.statement.Line == label.Line);
                var previous = top.Take(position).LastOrDefault(item => !IsNonRuntime(item.statement));
                if (previous.statement is null || file.EndsWithTransfer(previous.index, top.First(item => item.index > previous.index).index))
                    return;
                var predecessor = snapshot.Labels.FirstOrDefault(item => item.FilePath == file.Path && item.Line == previous.statement.Line);
                if (predecessor is not null && (deleted.ContainsKey(predecessor.Name) || request.ClipboardCut &&
                    originalLinks.Any(link => link.FileName == file.Path && link.Source == predecessor.Name &&
                        link.Target == label.Name && link.Kind == "fallthrough")))
                    return;
                throw new InvalidOperationException($"{file.Path}:{label.Line}: перед меткой есть непроверяемое продолжение.");
            }
        }

        foreach (var python in request.DeletePython ?? [])
        {
            var file = Document(python.Path);
            var block = file.Statements.Where(statement => statement.Line >= python.Line && statement.Line <= python.EndLine).ToArray();
            if (block is not [{ Indent: 0, Code: "init python:" } header, { Code: "pass" } body] || body.Indent == 0 ||
                file.GetGraphPythonId(header) != python.Id)
                throw new InvalidOperationException("Удаление Python с исполняемым содержимым доступно в редакторе исходника.");
            Add(file.Path, header.Start, body.End, "");
        }

        var patches = edits.Select(pair => BuildPatch(documents[pair.Key], pair.Value,
            snapshot.Documents.Contains(documents[pair.Key]))).ToArray();
        return new NodeEditPlan(patches, originalLinks.Select(LinkShape.From).Concat(addedLinks).ToArray(),
            rewrites, deletedTargets);

        void ChangeLink(LinkEdit edit)
        {
            var link = edit.Link;
            if (!snapshot.Links.Contains(link))
                throw new InvalidOperationException("Источник перехода требует ручной правки.");
            if (request.ClipboardCut && edit.Target is null && link.IsComputedTarget &&
                ReadClipboardPython(Document(link.FileName), link) is { } python)
            {
                var script = Document(link.FileName);
                var transfer = script.Statements.Single(statement => statement.Line == link.TransferLine);
                var raw = script.Text[transfer.Start..transfer.End];
                var token = DirectClipboardPython.Match(raw.TrimEnd('\r', '\n')).Groups["name"];
                var patch = Disconnect(script, transfer, raw, token.Index + token.Length + 1, python.Transfer, stop: false);
                Add(script.Path, patch.Start, patch.End, patch.Text);
                originalLinks.Remove(link);
                rewrites.Add(edit);
                return;
            }
            if (!CanEditLink(link))
                throw new InvalidOperationException("Источник перехода требует ручной правки.");
            if (edit.Target is { } newTarget)
                EnsureTarget(newTarget);
            var file = Document(link.FileName);
            var label = snapshot.Labels.Single(item => item.FilePath == link.FileName && item.Name == link.Source &&
                item.Line <= link.Line && item.EndLine >= link.Line);
            var (header, body) = FindLabel(file, new SourceLabel(file.Path, label.Line, label.Name));
            if (link.Kind == "fallthrough")
            {
                if ((body.LastOrDefault() ?? header).EndLine != link.Line)
                    throw new InvalidOperationException("Неявный переход проходит через границу блока.");
                AppendToLabel(file, header, body, edit.Target is null ? "return" : "jump " + edit.Target);
                if (edit.Target is { } target)
                {
                    VerifyArguments(target, "jump");
                    addedLinks.Add(new LinkShape(file.Path, link.Source, target, "jump", "jump", null, null, null));
                }
            }
            else if (link.Target == InlineBranch)
            {
                if (edit.Target is null)
                    throw new InvalidOperationException("У этого выхода ещё нет перехода.");
                var index = Array.FindIndex(body, statement => statement.Line == link.TransferLine);
                if (index < 0)
                    throw new InvalidOperationException("Вариант перехода больше не найден.");
                var statement = body[index];
                var transfer = link.TransferKind ?? "jump";
                if (link.Kind == "menu")
                {
                    var choice = body.Skip(index + 1).TakeWhile(item => item.Indent > statement.Indent).ToArray();
                    if (choice is [{ Code: "pass" } pass])
                        statement = pass;
                    else
                    {
                        if (choice.Length == 0 || choice.Any(item => item.Indent != choice[0].Indent ||
                            !IsSimpleMenuStatement(item.Code)))
                            throw new InvalidOperationException("Добавьте переход в исходник варианта. Место вставки не удалось подтвердить.");
                        VerifyArguments(edit.Target, "jump");
                        AddLine(file, choice[^1].End, Indent(file, choice[0]), "jump " + edit.Target);
                        addedLinks.Add(LinkShape.From(link) with { Target = edit.Target, Transfer = "jump" });
                        return;
                    }
                }
                if (statement.Code != "pass")
                    throw new InvalidOperationException("Вариант не имеет проверяемого места для перехода.");
                var raw = file.Text[statement.Start..statement.End];
                var marker = raw.IndexOf(DetachedMarker, StringComparison.Ordinal);
                if (marker >= 0 && raw[(marker + DetachedMarker.Length)..].StartsWith("call", StringComparison.Ordinal))
                    transfer = "call";
                VerifyArguments(edit.Target, transfer);
                var end = marker >= 0 ? marker + DetachedMarker.Length + transfer.Length : statement.Indent + 4;
                Add(file.Path, statement.Start + statement.Indent, statement.Start + end, transfer + " " + edit.Target);
                addedLinks.Add(LinkShape.From(link) with { Target = edit.Target, Transfer = transfer,
                    Variant = link.Kind == "branch" ? link.Description.Split('·', 2)[0].Trim() + " · " + transfer : link.Description });
            }
            else
            {
                var statement = body.SingleOrDefault(item => item.Line == link.TransferLine);
                if (statement is null)
                    throw new InvalidOperationException("Исходная инструкция больше не найдена.");
                var raw = file.Text[statement.Start..statement.End];
                var match = EditableTransfer.Match(raw);
                var token = match.Groups["target"];
                var qualified = token.Value.StartsWith('.') ? link.Source.Split('.', 2)[0] + token.Value : token.Value;
                if (!match.Success || token.Value == "expression" || qualified != link.Target ||
                    match.Groups["kind"].Value != link.TransferKind)
                    throw new InvalidOperationException("Для этого ребра не найден однозначный прямой jump или call.");
                if (edit.Target is { } target)
                {
                    var tail = raw[(token.Index + token.Length)..].TrimStart();
                    var arguments = link.TransferKind == "call" && tail.StartsWith('(') && !Regex.IsMatch(tail, @"^\(\s*\)");
                    VerifyArguments(target, link.TransferKind!, link.Target, arguments);
                    Add(file.Path, statement.Start + token.Index, statement.Start + token.Index + token.Length, target);
                    addedLinks.Add(LinkShape.From(link) with { Target = target });
                }
                else
                {
                    if (statement.Line != statement.EndLine)
                        throw new InvalidOperationException("Многострочный переход можно перенаправить. Для удаления откройте исходник.");
                    if (link.TransferKind == "call" && Regex.IsMatch(statement.Code, @"\bfrom\s+[\w.]+\s*$"))
                        throw new InvalidOperationException("Удаление call с from требует проверки метки возврата.");
                    var terminal = link.Kind == "jump" && statement == body[^1] && statement.Indent == body[0].Indent;
                    var placeholder = terminal ? "return" : "pass " + DetachedMarker + link.TransferKind;
                    var ending = raw.EndsWith("\r\n") ? "\r\n" : raw.EndsWith('\n') ? "\n" : raw.EndsWith('\r') ? "\r" : "";
                    var comment = FindComment(raw, token.Index + token.Length);
                    if (comment >= 0)
                        placeholder += " " + raw[comment..].TrimEnd('\r', '\n');
                    Add(file.Path, statement.Start, statement.End, Indent(file, statement) + placeholder + ending);
                }
            }
            originalLinks.Remove(link);
            rewrites.Add(edit);
        }

        void EnsureTarget(string target)
        {
            if (deleted.ContainsKey(target) || request.Card?.Label != target &&
                symbols.Find(ScriptSymbolKind.Label, target).Take(2).Count() != 1)
                throw new InvalidOperationException($"Цель перехода отсутствует или неоднозначна: {target}");
        }

        void VerifyArguments(string target, string transfer, string? oldTarget = null, bool hasArguments = false)
        {
            var expected = Parameters(target);
            if (expected.Length == 0 && !hasArguments ||
                transfer == "call" && oldTarget is not null && expected.Length > 0 && expected == Parameters(oldTarget))
                return;
            throw new InvalidOperationException($"«{target}»: совместимость аргументов перехода не подтверждена.");

            string Parameters(string name)
            {
                var header = symbols.Find(ScriptSymbolKind.Label, name).FirstOrDefault()?.Source.Code;
                if (header is null)
                    return "";
                var left = header.IndexOf('(');
                return left < 0 ? "" : header[(left + 1)..header.LastIndexOf(')')].Trim();
            }
        }

        void Add(string path, int start, int end, string text)
        {
            if (!edits.TryGetValue(path, out var changes))
                edits[path] = changes = new();
            changes.Add((start, end, text));
        }

        void AppendToLabel(ScriptDocument file, ScriptStatement header, ScriptStatement[] body, string instruction)
        {
            var position = (body.LastOrDefault() ?? header).End;
            var following = file.Statements.FirstOrDefault(statement => statement.Start >= position);
            if (following is not null && file.GetLabel(following) is null && !IsNonRuntime(following))
                throw new InvalidOperationException("За блоком метки есть самостоятельный исполняемый код.");
            var indentation = body.Length == 0 ? "    " : Indent(file, body[0]);
            AddLine(file, position, indentation, instruction);
        }

        void AddLine(ScriptDocument file, int position, string indentation, string instruction)
        {
            var separator = file.Text[position - 1] is '\r' or '\n' ? "" : file.Newline;
            Add(file.Path, position, position, separator + indentation + instruction + file.Newline);
        }
    }

    private static bool IsSimpleMenuStatement(string code) =>
        code == "pass" || Regex.IsMatch(code, @"^(?:[\w.]+\s+)?''(?:\s+with\s+[\w.]+)?$") ||
        Regex.IsMatch(code, @"^(?:scene|show|hide|play|queue|stop|pause|with)\b") &&
        !Regex.IsMatch(code, @"^(?:show|hide)\s+screen\b");

    private static bool CanAppend(ScriptDocument document)
    {
        try { EnsureAppendSafe(document); return true; }
        catch (InvalidOperationException) { return false; }
    }

    private static int FindSafeInsertion(ScriptDocument document)
    {
        var top = document.Statements.Select((statement, index) => (statement, index))
            .Where(item => item.statement.Indent == 0).ToArray();
        for (var index = top.Length - 1; index > 0; index--)
        {
            var (next, offset) = top[index];
            var (previous, previousOffset) = top[index - 1];
            if (document.GetLabel(next) is { } name && !name.Contains('.') &&
                document.GetLabel(previous) is not null && document.EndsWithTransfer(previousOffset, offset))
                return next.Start;
        }
        throw new InvalidOperationException($"{document.Path}: не найдено место, где новая метка не меняет неявное продолжение.");
    }

    private static string Indent(ScriptDocument file, ScriptStatement statement) =>
        file.Text.Substring(statement.Start, statement.Indent);

    private static int FindComment(string raw, int start)
    {
        var quote = '\0';
        for (var index = start; index < raw.Length; index++)
        {
            var c = raw[index];
            if (quote != '\0')
            {
                if (c == '\\')
                    index++;
                else if (c == quote)
                    quote = '\0';
            }
            else if (c is '\'' or '"' or '\u0060')
                quote = c;
            else if (c == '#')
                return index;
        }
        return -1;
    }

    private static (ScriptStatement Header, ScriptStatement[] Body) FindLabel(ScriptDocument file, SourceLabel label)
    {
        var header = file.Statements.SingleOrDefault(statement => statement.Line == label.Line && statement.Indent == 0);
        if (header is null || file.GetLabel(header) is not { } raw || raw != label.Name &&
            (!raw.StartsWith('.') || !label.Name.EndsWith(raw, StringComparison.Ordinal)))
            throw new InvalidOperationException($"{file.Path}:{label.Line}: объявление метки изменилось.");
        var body = file.Statements.SkipWhile(statement => statement != header).Skip(1)
            .TakeWhile(statement => statement.Indent > header.Indent).ToArray();
        return (header, body);
    }
}
