using RenPyVisualScriptMVVM.Core.Models;
using RenPyVisualScriptMVVM.Modules.Editors.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Runtime.CompilerServices;
using System.Threading;

namespace RenPyVisualScriptMVVM.Modules.Editors.Services;

public sealed class RenPyStructureReader
{
    private static readonly Regex CharacterRegex = new(
        @"^\s*define\s+([A-Za-z_][A-Za-z0-9_]*)\s*=\s*Character\((?<args>.*)\)\s*$",
        RegexOptions.Compiled);

    private static readonly Regex FirstStringArgumentRegex = new(
        @"^\s*(?:""(?<value_dq>[^""]*)""|'(?<value_sq>[^']*)')",
        RegexOptions.Compiled);

    private static readonly Regex ColorRegex = new(
        @"color\s*=\s*(?:""(?<value_dq>[^""]*)""|'(?<value_sq>[^']*)')",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ScreenRegex = new(
        @"^\s*screen\s+([A-Za-z_][A-Za-z0-9_]*)\s*(?:\([^)]*\))?\s*:\s*$",
        RegexOptions.Compiled);

    private static readonly Regex PythonFunctionRegex = new(
        @"^\s*def\s+([A-Za-z_][A-Za-z0-9_]*)\s*\(",
        RegexOptions.Compiled);

    private static readonly Regex CallScreenRegex = new(
        @"^\s*call\s+screen\s+([A-Za-z_][A-Za-z0-9_]*)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ShowScreenRegex = new(
        @"^\s*show\s+screen\s+([A-Za-z_][A-Za-z0-9_]*)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ScreenCallbackRegex = new(
        @"\b(?:dragged|dropped|clicked|hovered|unhovered|alternate)\s+([A-Za-z_][A-Za-z0-9_]*)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private const string TransferLabel = @"\.?[\p{L}_][\p{L}\p{Nd}_]*(?:\.[\p{L}_][\p{L}\p{Nd}_]*)?";
    private static readonly Regex JumpRegex = new($@"^\s*jump\s+(?<target>{TransferLabel})(?![\w.])", RegexOptions.Compiled);
    private static readonly Regex CallRegex = new($@"^\s*call\s+(?<target>{TransferLabel})(?![\w.])", RegexOptions.Compiled);

    private static readonly Regex ExpressionTransfer = new(
        @"^\s*(?<kind>jump|call)\s+expression(?=\s|$)", RegexOptions.Compiled);
    private static readonly Regex PythonTransfer = new(
        @"^[ \t]*(?:\$\s*)?renpy\s*\.\s*(?<kind>jump|call)\s*\(", RegexOptions.Compiled);
    private const string PythonTrivia = @"(?:\s|#[^\r\n]*(?:\r\n|\r|\n|$))*";
    private static readonly Regex PythonLiteralTarget = new(
        $@"^{PythonTrivia}(?<quote>[""'])(?<target>{TransferLabel})\k<quote>{PythonTrivia}(?<delimiter>[),])",
        RegexOptions.Compiled);
    private static readonly Regex DeferredPythonBody = new(@"^(?:(?:async\s+)?def\s+|class\s+)", RegexOptions.Compiled);
    private static readonly Regex LiteralTarget = new(
        $@"^\s*[""'](?<target>{TransferLabel})[""']\s*(?<tail>.*)$", RegexOptions.Compiled);
    private static readonly Regex CallExpressionTail = new(@"^(?:pass\s*\(|from\s+)", RegexOptions.Compiled);

    private static readonly Regex ReturnRegex = new(
        @"^\s*return\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ScreenActionJumpRegex = new(
        @"\bJump\(\s*(?:""(?<target_dq>[^""]+)""|'(?<target_sq>[^']+)')\s*\)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ScreenActionCallRegex = new(
        @"\bCall\(\s*(?:""(?<target_dq>[^""]+)""|'(?<target_sq>[^']+)')\s*\)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex MenuChoiceRegex = new(
        @"^\s*(?:""(?<text_dq>[^""]+)""|'(?<text_sq>[^']+)')\s*(?:if\s+(?<condition>.+?))?\s*(?<colon>:)?\s*(?:#.*)?$",
        RegexOptions.Compiled);

    private static readonly Regex MenuHeaderRegex = new(
        $@"^\s*menu(?:\s+(?<name>{TransferLabel}))?(?:\s*\(.*\))?\s*:\s*(?:#.*)?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex IfHeaderRegex = new(
        @"^\s*if\b.*:\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ElifHeaderRegex = new(
        @"^\s*elif\b.*:\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ElseHeaderRegex = new(
        @"^\s*else\s*:\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly HashSet<string> ExcludedLabelNames = new(StringComparer.Ordinal)
    {
        "splashscreen",
        "before_main_menu",
        "main_menu",
        "navigation",
        "after_load"
    };

    public ProjectStructureSnapshot Read(string? projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath) || !Directory.Exists(projectPath))
            return new ProjectStructureSnapshot(Array.Empty<Character>(), Array.Empty<LabelOutlineItem>(), Array.Empty<StructureLinkItem>());

        var normalizedProjectPath = Path.GetFullPath(projectPath);
        var documents = ScriptDocument.Enumerate(normalizedProjectPath)
            .Select(path => new ScriptDocument(path, File.ReadAllBytes(Path.Combine(normalizedProjectPath, path))))
            .ToList();
        return ReadDocuments(documents);
    }

    internal static ProjectStructureSnapshot ReadDocuments(IReadOnlyList<ScriptDocument> documents)
        => new DocumentAnalysisCache().Read(documents, default);

    internal sealed class DocumentAnalysisCache
    {
        private readonly ConditionalWeakTable<ScriptDocument, FileAnalysis> _files = new();
        private Dictionary<string, IReadOnlyList<(string kind, string target)>> _screens = new();
        private int _screenVersion;

        private sealed class FileAnalysis
        {
            public FileAnalysis(ScriptDocument document)
            {
                Lines = Regex.Split(document.Text, "\r\n|\r|\n");
                var screenLines = IgnoreCopiedPython(document, Lines);
                Screens = BuildScreenTargets(screenLines, BuildPythonFunctionTargets(screenLines));
                UsesScreens = Lines.Any(line => CallScreenRegex.IsMatch(line) || ShowScreenRegex.IsMatch(line));
            }

            public string[] Lines { get; }
            public Dictionary<string, IReadOnlyList<(string kind, string target)>> Screens { get; }
            public bool UsesScreens { get; }
            public int ScreenVersion { get; set; }
            public (List<Character> Characters, List<LabelOutlineItem> Labels, List<StructureLinkItem> Links)? Projection { get; set; }
        }

        internal ProjectStructureSnapshot Read(IReadOnlyList<ScriptDocument> documents, CancellationToken token)
        {
            var files = new List<FileAnalysis>(documents.Count);
            foreach (var document in documents)
            {
                token.ThrowIfCancellationRequested();
                files.Add(_files.GetValue(document, source => new FileAnalysis(source)));
            }
            var screens = MergeScreenTargets(files.Select(file => file.Screens));
            if (screens.Count != _screens.Count || screens.Any(pair =>
                !_screens.TryGetValue(pair.Key, out var before) || !before.SequenceEqual(pair.Value)))
                _screenVersion++;
            _screens = screens;

            var characters = new List<Character>();
            var labels = new List<LabelOutlineItem>();
            var links = new List<StructureLinkItem>();
            for (var index = 0; index < documents.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var file = files[index];
                if (file.Projection is null || file.UsesScreens && file.ScreenVersion != _screenVersion)
                {
                    var projection = (new List<Character>(), new List<LabelOutlineItem>(), new List<StructureLinkItem>());
                    ParseFile(documents[index], file.Lines, screens, projection.Item1, projection.Item2, projection.Item3);
                    file.Projection = projection;
                    file.ScreenVersion = _screenVersion;
                }
                var (fileCharacters, fileLabels, fileLinks) = file.Projection.Value;
                characters.AddRange(fileCharacters);
                labels.AddRange(fileLabels);
                links.AddRange(fileLinks);
            }
            token.ThrowIfCancellationRequested();
            return new ProjectStructureSnapshot(characters, labels, links) { Documents = documents, Symbols = new ScriptSymbolIndex(documents, links) };
        }
    }

    private static void ParseFile(
        ScriptDocument document,
        string[] lines,
        IReadOnlyDictionary<string, IReadOnlyList<(string kind, string target)>> screenTargets,
        List<Character> characters,
        List<LabelOutlineItem> labels,
        List<StructureLinkItem> links)
    {
        var relativePath = document.Path;
        var fileName = Path.GetFileName(relativePath);
        var starts = document.Statements.Select(statement => statement.Line).ToHashSet();
        var syntaxLines = lines.Select((line, index) => starts.Contains(index + 1) ? line : "").ToArray();
        var screenLines = IgnoreCopiedPython(document, syntaxLines);
        var localPythonFunctionTargets = BuildPythonFunctionTargets(screenLines);
        var localScreenTargets = BuildScreenTargets(screenLines, localPythonFunctionTargets);

        for (var i = 0; i < lines.Length; i++)
        {
            var characterMatch = CharacterRegex.Match(syntaxLines[i]);
            if (!characterMatch.Success)
                continue;

            var codeName = characterMatch.Groups[1].Value;
            var args = characterMatch.Groups["args"].Value;
            var inGameName = ExtractFirstStringArgument(args);
            if (string.IsNullOrWhiteSpace(inGameName))
                continue;

            var color = ExtractColor(args);
            characters.Add(new Character(codeName, color, inGameName, relativePath, i + 1));
        }

        if (!document.IsStoryFile)
            return;

        var statements = document.Statements;
        var statementIndex = statements.Select((item, index) => (item.Start, index)).ToDictionary(pair => pair.Start, pair => pair.index);
        var boundaries = statements.Where(statement => statement.Indent == 0 &&
            (ScriptDocument.IsLabelDeclaration(statement.Code) || IsNonRuntimeStatement(statement))).ToList();
        string? owner = null;
        for (var i = 0; i < boundaries.Count; i++)
        {
            var header = boundaries[i];
            var labelName = document.GetLabel(header);
            if (labelName is null)
                continue;
            if (labelName.StartsWith('.'))
            {
                if (owner is null)
                    continue;
                labelName = owner + labelName;
            }
            else
                owner = labelName.Split('.', 2)[0];

            var next = i + 1 < boundaries.Count ? boundaries[i + 1] : null;
            var endIndex = (next?.Line ?? lines.Length + 1) - 2;
            while (endIndex >= header.EndLine && (string.IsNullOrWhiteSpace(lines[endIndex]) || lines[endIndex].StartsWith('#')))
                endIndex--;
            var startIndex = header.Line - 1;
            if (!IsGameLabel(labelName))
                continue;
            var bodyLines = lines.Skip(header.EndLine).Take(endIndex - header.EndLine + 1).ToList();
            var statementCount = bodyLines.Count(static line =>
            {
                var trimmed = line.Trim();
                return trimmed.Length > 0 && !trimmed.StartsWith('#');
            });

            labels.Add(new LabelOutlineItem(
                labelName,
                fileName,
                relativePath,
                statementCount,
                startIndex + 1,
                endIndex + 1,
                bodyLines));

            var headerIndex = IndexOf(header);
            var endStatement = next is null ? statements.Count : IndexOf(next);
            var nextRuntime = statements.Skip(endStatement).FirstOrDefault(statement =>
                statement.Indent == 0 && !IsNonRuntimeStatement(statement));
            var nextLabelName = nextRuntime is null ? null : document.GetLabel(nextRuntime);
            if (nextLabelName?.StartsWith('.') == true)
                nextLabelName = owner + nextLabelName;
            var bodyStatements = statements.Skip(headerIndex + 1).Take(endStatement - headerIndex - 1).ToArray();
            var unindented = bodyStatements.FirstOrDefault(statement => statement.Indent == 0);
            var blockEnd = unindented is null ? endStatement : IndexOf(unindented);
            var endsWithTransfer = document.EndsWithTransfer(headerIndex, blockEnd) ||
                unindented is not null && document.EndsWithTransfer(blockEnd - 1, endStatement);
            var rawHeader = document.Text.AsSpan(header.Start, header.End - header.Start);
            var copied = rawHeader.Contains(ScriptDocument.GraphCopiedLabelMarker.AsSpan(), StringComparison.Ordinal);
            var opaquePython = copied && rawHeader.Contains(ScriptDocument.GraphCopiedPythonMarker.AsSpan(), StringComparison.Ordinal) &&
                bodyStatements.Any(statement => ScriptDocument.IsPythonBlock(statement) || statement.Code.StartsWith('$'));
            var linkLines = ReadLinkLines(document, lines, bodyStatements, header.EndLine + 1, bodyLines.Count, opaquePython);
            ParseLinksForLabel(
                relativePath,
                labelName,
                header.EndLine + 1,
                endIndex + 1,
                linkLines,
                nextLabelName,
                screenTargets,
                localScreenTargets,
                endsWithTransfer,
                links, copied);
            if (opaquePython)
                links.Add(new StructureLinkItem("dynamic", labelName, "", "Проверьте внешние переходы в скопированном Python.",
                    relativePath, header.Line, isComputedTarget: true));

            int IndexOf(ScriptStatement item) => statementIndex[item.Start];
        }
    }

    private static bool IsNonRuntimeStatement(ScriptStatement statement) =>
        Regex.IsMatch(statement.Code, @"^(?:define|default|image|screen|init|transform|style|translate)\b");

    private static string[] IgnoreCopiedPython(ScriptDocument document, string[] lines)
    {
        if (!document.Text.Contains(ScriptDocument.GraphCopiedPythonMarker, StringComparison.Ordinal))
            return lines;
        var result = (string[])lines.Clone();
        var opaque = false;
        foreach (var statement in document.Statements)
        {
            if (statement.Indent == 0)
                opaque = (document.GetLabel(statement) is not null || document.GetGraphPythonId(statement).HasValue) &&
                    document.Text.AsSpan(statement.Start, statement.End - statement.Start)
                        .Contains(ScriptDocument.GraphCopiedPythonMarker.AsSpan(), StringComparison.Ordinal);
            else if (opaque)
                Array.Fill(result, "", statement.Line - 1, statement.EndLine - statement.Line + 1);
        }
        return result;
    }

    internal static bool IsPythonTransfer(ScriptStatement statement) => PythonTransfer.IsMatch(statement.Code);

    private static string[] ReadLinkLines(ScriptDocument document, string[] lines, ScriptStatement[] body, int start, int count,
        bool suppressPythonTransfers)
    {
        var result = new string[count];
        Array.Fill(result, "");
        int? pythonIndent = null;
        int? deferredIndent = null;
        foreach (var statement in body)
        {
            if (statement.Indent <= pythonIndent)
            {
                pythonIndent = null;
                deferredIndent = null;
            }
            if (statement.Indent <= deferredIndent)
                deferredIndent = null;
            if (deferredIndent.HasValue)
                continue;

            var line = lines[statement.Line - 1];
            var pythonTransfer = IsPythonTransfer(statement);
            if (pythonTransfer && suppressPythonTransfers &&
                !line.Contains(ScriptDocument.GraphCopiedDirectPythonMarker, StringComparison.Ordinal))
                continue;
            if (pythonIndent.HasValue)
            {
                if (DeferredPythonBody.IsMatch(statement.Code))
                    deferredIndent = statement.Indent;
                if (!pythonTransfer && !IfHeaderRegex.IsMatch(line) && !ElifHeaderRegex.IsMatch(line) && !ElseHeaderRegex.IsMatch(line) &&
                    !line.TrimStart().StartsWith("pass " + ScriptDocument.DetachedTransferMarker, StringComparison.Ordinal))
                    continue;
            }
            else if (ScriptDocument.IsPythonBlock(statement))
                pythonIndent = statement.Indent;

            result[statement.Line - start] = statement.EndLine == statement.Line ? line :
                pythonTransfer ? document.Text[statement.Start..statement.End].TrimEnd('\r', '\n') :
                MenuHeaderRegex.IsMatch(statement.Code) ? line[..statement.Indent] + statement.Code : line;
        }
        return result;
    }

    private static Dictionary<string, IReadOnlyList<(string kind, string target)>> BuildPythonFunctionTargets(IReadOnlyList<string> lines)
    {
        var result = new Dictionary<string, IReadOnlyList<(string kind, string target)>>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < lines.Count; i++)
        {
            var functionMatch = PythonFunctionRegex.Match(lines[i]);
            if (!functionMatch.Success)
                continue;

            var functionName = functionMatch.Groups[1].Value;
            var functionIndent = GetIndentWidth(lines[i]);
            var body = CollectIndentedBlock(lines, i + 1, functionIndent);
            var targets = ExtractTargetsFromLines(body);
            if (targets.Count > 0)
                result[functionName] = targets;
        }

        return result;
    }

    private static Dictionary<string, IReadOnlyList<(string kind, string target)>> BuildScreenTargets(
        IReadOnlyList<string> lines,
        IReadOnlyDictionary<string, IReadOnlyList<(string kind, string target)>> pythonFunctionTargets)
    {
        var result = new Dictionary<string, IReadOnlyList<(string kind, string target)>>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < lines.Count; i++)
        {
            var screenMatch = ScreenRegex.Match(lines[i]);
            if (!screenMatch.Success)
                continue;

            var screenName = screenMatch.Groups[1].Value;
            var screenIndent = GetIndentWidth(lines[i]);
            var body = CollectIndentedBlock(lines, i + 1, screenIndent);
            var targets = new List<(string kind, string target)>();

            foreach (var line in body)
            {
                if (IsCommentLine(line))
                    continue;

                targets.AddRange(ExtractTargetsFromLine(line));

                foreach (Match callbackMatch in ScreenCallbackRegex.Matches(line))
                {
                    var functionName = callbackMatch.Groups[1].Value;
                    if (pythonFunctionTargets.TryGetValue(functionName, out var functionTargets))
                        targets.AddRange(functionTargets);
                }
            }

            var distinctTargets = targets
                .Where(target => !string.IsNullOrWhiteSpace(target.target))
                .Distinct()
                .ToList();

            if (distinctTargets.Count > 0)
                result[screenName] = distinctTargets;
        }

        return result;
    }

    private static Dictionary<string, IReadOnlyList<(string kind, string target)>> MergeScreenTargets(
        IEnumerable<Dictionary<string, IReadOnlyList<(string kind, string target)>>> files)
    {
        var result = new Dictionary<string, List<(string kind, string target)>>(StringComparer.OrdinalIgnoreCase);

        foreach (var screenTargets in files)
        {

            foreach (var (screenName, targets) in screenTargets)
            {
                if (!result.TryGetValue(screenName, out var collectedTargets))
                {
                    collectedTargets = new List<(string kind, string target)>();
                    result[screenName] = collectedTargets;
                }

                foreach (var target in targets)
                {
                    if (!collectedTargets.Contains(target))
                        collectedTargets.Add(target);
                }
            }
        }

        return result.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<(string kind, string target)>)pair.Value,
            StringComparer.OrdinalIgnoreCase);
    }

    private static void ParseLinksForLabel(
        string relativePath,
        string currentLabel,
        int bodyStartLine,
        int bodyEndLine,
        IReadOnlyList<string> bodyLines,
        string? nextLabelName,
        IReadOnlyDictionary<string, IReadOnlyList<(string kind, string target)>> screenTargets,
        IReadOnlyDictionary<string, IReadOnlyList<(string kind, string target)>> localScreenTargets,
        bool endsWithTransfer,
        List<StructureLinkItem> links, bool skipScreenFallback)
    {
        int? currentMenuLine = null;
        var currentMenuIndent = -1;
        string? currentMenuName = null;
        var hasExplicitTransfer = false;
        var hasMenu = false;
        var conditionStack = new Stack<(int groupLine, int indent, string branchKind)>();

        for (var i = 0; i < bodyLines.Count; i++)
        {
            var line = bodyLines[i];
            var lineNumber = bodyStartLine + i;
            var indent = GetIndentWidth(line);
            var trimmed = line.Trim();

            if (trimmed.Length > 0 && !trimmed.StartsWith('#'))
            {
                while (conditionStack.Count > 0 && ShouldExitConditionScope(conditionStack.Peek().indent, indent, trimmed))
                    conditionStack.Pop();
            }

            if (currentMenuLine.HasValue && trimmed.Length > 0 && !trimmed.StartsWith('#') && indent <= currentMenuIndent)
            {
                currentMenuLine = null;
                currentMenuIndent = -1;
                currentMenuName = null;
            }

            if (trimmed.Length == 0 || IsCommentLine(line))
                continue;

            if (IfHeaderRegex.IsMatch(line))
            {
                conditionStack.Push((lineNumber, indent, "if"));
                continue;
            }

            if (ElifHeaderRegex.IsMatch(line))
            {
                var groupLine = ReplaceConditionBranch(conditionStack, indent, lineNumber, "elif");
                conditionStack.Push((groupLine, indent, "elif"));
                continue;
            }

            if (ElseHeaderRegex.IsMatch(line))
            {
                var groupLine = ReplaceConditionBranch(conditionStack, indent, lineNumber, "else");
                conditionStack.Push((groupLine, indent, "else"));
                continue;
            }

            if (MenuHeaderRegex.IsMatch(line))
            {
                var menuMatch = MenuHeaderRegex.Match(line);
                hasMenu = true;
                currentMenuLine = lineNumber;
                currentMenuIndent = indent;
                currentMenuName = menuMatch.Groups["name"].Success ? QualifyTarget(currentLabel, menuMatch.Groups["name"].Value) : null;
                continue;
            }

            var callScreenMatch = CallScreenRegex.Match(line);
            var showScreenMatch = ShowScreenRegex.Match(line);
            if (callScreenMatch.Success || showScreenMatch.Success)
            {
                var screenName = callScreenMatch.Success
                    ? callScreenMatch.Groups[1].Value
                    : showScreenMatch.Groups[1].Value;
                if (screenTargets.TryGetValue(screenName, out var targets))
                {
                    foreach (var targetInfo in targets)
                    {
                        if (!IsGameLabel(targetInfo.target))
                            continue;

                        hasExplicitTransfer = true;
                        var description = $"screen {screenName} → {targetInfo.target}";
                        links.Add(new StructureLinkItem(targetInfo.kind, currentLabel, targetInfo.target, description, relativePath, lineNumber, screenName: screenName));
                    }
                }

                continue;
            }

            if (ReadTransfer(line) is { } transfer)
            {
                // A transfer within a menu is attached to its choice below.
                if (!currentMenuLine.HasValue)
                {
                    if (transfer.Target is null)
                    {
                        hasExplicitTransfer = true;
                        links.Add(new StructureLinkItem("dynamic", currentLabel, "", line.Split(['\r', '\n'], 2)[0].Trim(), relativePath, lineNumber,
                            transferKind: transfer.Kind, isComputedTarget: true));
                    }
                    else
                    {
                        var target = QualifyTarget(currentLabel, transfer.Target);
                        if (IsGameLabel(target))
                        {
                            hasExplicitTransfer = true;
                            var conditional = TryGetConditionalContext(conditionStack, indent, out var context);
                            var description = conditional ? $"{context.branchKind} · {transfer.Kind} → {target}"
                                : $"{transfer.Kind} → {target}";
                            links.Add(new StructureLinkItem(conditional ? "branch" : transfer.Kind,
                                currentLabel, target, description, relativePath, lineNumber,
                                conditional ? context.groupLine : null, transferKind: transfer.Kind,
                                isComputedTarget: transfer.IsComputed));
                        }
                    }
                }
                continue;
            }

            if (ReturnRegex.IsMatch(line))
            {
                if (!currentMenuLine.HasValue)
                    hasExplicitTransfer = true;

                continue;
            }

            if (!currentMenuLine.HasValue && trimmed.StartsWith("pass " + ScriptDocument.DetachedTransferMarker, StringComparison.Ordinal))
            {
                hasExplicitTransfer = true;
                var type = trimmed[("pass ".Length + ScriptDocument.DetachedTransferMarker.Length)..].Split(' ', 2)[0];
                if (type is "jump" or "call" && TryGetConditionalContext(conditionStack, indent, out var detached))
                    links.Add(new StructureLinkItem("branch", currentLabel, "(inline branch)", detached.branchKind,
                        relativePath, lineNumber, detached.groupLine, transferKind: type));
                continue;
            }

            var menuChoiceMatch = MenuChoiceRegex.Match(line);
            if (menuChoiceMatch.Success)
            {
                var choiceIndent = indent;
                var hasChoiceBlock = HasIndentedBlock(bodyLines, i + 1, choiceIndent);
                if (!menuChoiceMatch.Groups["colon"].Success && !hasChoiceBlock)
                    continue;

                var choiceText = menuChoiceMatch.Groups["text_dq"].Success
                    ? menuChoiceMatch.Groups["text_dq"].Value
                    : menuChoiceMatch.Groups["text_sq"].Value;
                var targets = TryFindMenuTargets(bodyLines, i + 1, choiceIndent);
                if (targets.Count == 0)
                {
                    links.Add(new StructureLinkItem("menu", currentLabel, "(inline branch)", choiceText, relativePath, lineNumber, currentMenuLine ?? lineNumber, menuName: currentMenuName));
                }
                else
                {
                    foreach (var (choiceTransfer, bodyIndex) in targets)
                    {
                        var target = choiceTransfer.Target is null ? "" : QualifyTarget(currentLabel, choiceTransfer.Target);
                        if (choiceTransfer.Target is null || IsGameLabel(target))
                            links.Add(new StructureLinkItem(choiceTransfer.Target is null ? "dynamic" : "menu",
                                currentLabel, target, choiceText, relativePath, lineNumber, currentMenuLine ?? lineNumber,
                                menuName: currentMenuName, transferKind: choiceTransfer.Kind, isComputedTarget: choiceTransfer.IsComputed,
                                transferLine: bodyStartLine + bodyIndex));
                    }
                }
            }
        }

        if (!skipScreenFallback && !hasExplicitTransfer
            && !hasMenu
            && bodyLines.Any(line => !string.IsNullOrWhiteSpace(line) && !IsCommentLine(line))
            && TryAddSingleLocalScreenFallback(relativePath, currentLabel, bodyEndLine, localScreenTargets, links))
        {
            return;
        }

        if (!endsWithTransfer
            && !string.IsNullOrWhiteSpace(nextLabelName)
            && IsGameLabel(nextLabelName))
        {
            links.Add(new StructureLinkItem("fallthrough", currentLabel, nextLabelName!, $"next → {nextLabelName}", relativePath, bodyEndLine));
        }
    }

    private static bool TryAddSingleLocalScreenFallback(
        string relativePath,
        string currentLabel,
        int lineNumber,
        IReadOnlyDictionary<string, IReadOnlyList<(string kind, string target)>> localScreenTargets,
        List<StructureLinkItem> links)
    {
        if (localScreenTargets.Count != 1)
            return false;

        var screen = localScreenTargets.Single();
        var added = false;
        foreach (var targetInfo in screen.Value)
        {
            if (!IsGameLabel(targetInfo.target))
                continue;

            links.Add(new StructureLinkItem(
                targetInfo.kind,
                currentLabel,
                targetInfo.target,
                $"screen {screen.Key} callback в†’ {targetInfo.target}",
                relativePath,
                lineNumber,
                screenName: screen.Key));
            added = true;
        }

        return added;
    }

    private static List<(ParsedTransfer, int)> TryFindMenuTargets(IReadOnlyList<string> bodyLines, int startIndex, int choiceIndent)
    {
        var targets = new List<(ParsedTransfer, int)>();

        for (var i = startIndex; i < bodyLines.Count; i++)
        {
            var line = bodyLines[i];
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                continue;

            var indent = GetIndentWidth(line);
            if (indent <= choiceIndent)
                break;

            if (ReadTransfer(line) is { } transfer)
                targets.Add((transfer, i));
        }

        return targets;
    }

    private static bool HasIndentedBlock(IReadOnlyList<string> bodyLines, int startIndex, int parentIndent)
    {
        for (var i = startIndex; i < bodyLines.Count; i++)
        {
            var line = bodyLines[i];
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                continue;

            return GetIndentWidth(line) > parentIndent;
        }

        return false;
    }

    private static bool ShouldExitConditionScope(int conditionIndent, int currentIndent, string trimmedLine)
    {
        if (currentIndent > conditionIndent)
            return false;

        if (currentIndent == conditionIndent && (ElifHeaderRegex.IsMatch(trimmedLine) || ElseHeaderRegex.IsMatch(trimmedLine)))
            return false;

        return true;
    }

    private static int ReplaceConditionBranch(Stack<(int groupLine, int indent, string branchKind)> conditionStack, int indent, int lineNumber, string branchKind)
    {
        while (conditionStack.Count > 0)
        {
            var current = conditionStack.Pop();
            if (current.indent == indent)
                return current.groupLine;

            if (current.indent < indent)
            {
                conditionStack.Push(current);
                break;
            }
        }

        return lineNumber;
    }

    private static bool TryGetConditionalContext(
        Stack<(int groupLine, int indent, string branchKind)> conditionStack,
        int currentIndent,
        out (int groupLine, string branchKind) context)
    {
        foreach (var item in conditionStack)
        {
            if (currentIndent > item.indent)
            {
                context = (item.groupLine, item.branchKind);
                return true;
            }
        }

        context = default;
        return false;
    }

    private static List<string> CollectIndentedBlock(IReadOnlyList<string> lines, int startIndex, int parentIndent)
    {
        var block = new List<string>();

        for (var i = startIndex; i < lines.Count; i++)
        {
            var line = lines[i];
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                block.Add(line);
                continue;
            }

            var indent = GetIndentWidth(line);
            if (indent <= parentIndent)
                break;

            block.Add(line);
        }

        return block;
    }

    private static List<(string kind, string target)> ExtractTargetsFromLines(IEnumerable<string> lines)
    {
        var targets = new List<(string kind, string target)>();
        foreach (var line in lines)
            targets.AddRange(ExtractTargetsFromLine(line));

        return targets;
    }

    private static List<(string kind, string target)> ExtractTargetsFromLine(string line)
    {
        var targets = new List<(string kind, string target)>();
        if (IsCommentLine(line))
            return targets;

        foreach (Match jumpActionMatch in ScreenActionJumpRegex.Matches(line))
        {
            var target = ExtractLinkTarget(jumpActionMatch);
            if (!string.IsNullOrWhiteSpace(target))
                targets.Add(("jump", target));
        }

        foreach (Match callActionMatch in ScreenActionCallRegex.Matches(line))
        {
            var target = ExtractLinkTarget(callActionMatch);
            if (!string.IsNullOrWhiteSpace(target))
                targets.Add(("call", target));
        }

        if (ReadTransfer(line) is { Target: { } resolvedTarget } transfer)
            targets.Add((transfer.Kind, resolvedTarget));

        return targets;
    }

    private sealed record ParsedTransfer(string Kind, string? Target, bool IsComputed = false);

    private static ParsedTransfer? ReadTransfer(string line)
    {
        var python = PythonTransfer.Match(line);
        if (python.Success)
        {
            var kind = python.Groups["kind"].Value;
            var literal = PythonLiteralTarget.Match(line[python.Length..]);
            var target = literal.Success && (kind == "call" || literal.Groups["delimiter"].Value == ")")
                ? literal.Groups["target"].Value : null;
            return new ParsedTransfer(kind, target, true);
        }
        var expression = ExpressionTransfer.Match(line);
        if (expression.Success)
        {
            var kind = expression.Groups["kind"].Value;
            var literal = LiteralTarget.Match(line[expression.Length..]);
            var tail = literal.Groups["tail"].Value;
            var literalOnly = tail.Length == 0 || tail.StartsWith('#') || kind == "call" && CallExpressionTail.IsMatch(tail);
            return new ParsedTransfer(kind, literal.Success && literalOnly ? literal.Groups["target"].Value : null, true);
        }

        var jump = JumpRegex.Match(line);
        if (jump.Success)
            return new ParsedTransfer("jump", ExtractLinkTarget(jump));
        var call = CallRegex.Match(line);
        return call.Success && call.Groups["target"].Value != "screen" ? new ParsedTransfer("call", ExtractLinkTarget(call)) : null;
    }

    private static string QualifyTarget(string owner, string target) =>
        target.StartsWith('.') ? owner.Split('.')[0] + target : target;

    private static string ExtractLinkTarget(Match match)
    {
        if (match.Groups["target"].Success)
            return match.Groups["target"].Value;

        if (match.Groups["target_dq"].Success)
            return match.Groups["target_dq"].Value;

        if (match.Groups["target_sq"].Success)
            return match.Groups["target_sq"].Value;

        return "";
    }

    private static bool IsCommentLine(string line)
    {
        return line.TrimStart().StartsWith('#');
    }

    private static int GetIndentWidth(string line)
    {
        var count = 0;
        while (count < line.Length && char.IsWhiteSpace(line[count]))
            count++;

        return count;
    }

    private static bool IsGameLabel(string labelName)
    {
        if (string.IsNullOrWhiteSpace(labelName))
            return false;

        if (ExcludedLabelNames.Contains(labelName))
            return false;

        return !labelName.StartsWith("_", StringComparison.Ordinal);
    }

    private static string ExtractFirstStringArgument(string args)
    {
        var match = FirstStringArgumentRegex.Match(args);
        if (!match.Success)
            return "";

        if (match.Groups["value_dq"].Success)
            return match.Groups["value_dq"].Value;

        if (match.Groups["value_sq"].Success)
            return match.Groups["value_sq"].Value;

        return "";
    }

    private static string ExtractColor(string args)
    {
        var match = ColorRegex.Match(args);
        if (!match.Success)
            return "";

        if (match.Groups["value_dq"].Success)
            return match.Groups["value_dq"].Value;

        if (match.Groups["value_sq"].Success)
            return match.Groups["value_sq"].Value;

        return "";
    }
}
