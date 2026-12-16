using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using RenPyVisualScriptMVVM.Modules.Editors.Models;
using RenPyVisualScriptMVVM.Modules.Editors.Services;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

public sealed record GraphSceneCopy(string Path, int Line, string Name, string SourceHash);
public sealed record GraphExportNode(string Name, string? OriginalName, string? SourcePath, int SourceLine, string? TargetPath, string? JumpTarget = null,
    GraphSceneCopy? Copy = null);
public sealed record LabelDeletion(string Path, int Line, string Name);
public sealed record ScriptRename(string SourcePath, string TargetPath);
public sealed record JumpRetarget(string Path, int Line, string OldTarget, string NewTarget);

public static partial class GraphRpyExporter
{
    private static readonly Regex NewLabel = new(@"^[\p{L}_][\p{L}\p{Nd}_]*$");
    private static readonly Regex ScopeSensitive = new(@"\blabel\s|\b(?:call|jump)\s+\.|\b(?:jump|call)\s+expression\b");

    private static readonly Regex LabelHeader = new(@"^\s*label\s+(?<name>[\p{L}_][\p{L}\p{Nd}_]*)\b");
    private static readonly Regex StaticTransfer = new(@"^\s*(?:jump|call)\s+(?<name>[\p{L}_][\p{L}\p{Nd}_]*)(?![\w.])");
    private static readonly Regex DynamicTransfer = new(@"\b(?:jump|call)\s+expression\b|\b(?:renpy\s*\.|Function\s*\(|(?:Jump|Call|Start)\s*\(\s*[^'])");
    private static readonly Regex FileSensitiveCode = new(@"\b(?:__file__|__name__)\b");
    private static readonly HashSet<string> ReservedEntryPoints = new(StringComparer.Ordinal)
        { "start", "quit", "after_load", "before_load", "splashscreen", "before_main_menu", "main_menu" };

    public static IReadOnlyList<ScriptPatch> Plan(string root, ProjectStructureSnapshot snapshot,
        IReadOnlyList<GraphExportNode> nodes, IEnumerable<string> pendingFiles, IReadOnlyList<LabelDeletion>? deletions = null,
        IReadOnlyList<ScriptRename>? renames = null, IReadOnlyList<JumpRetarget>? retargets = null)
    {
        var documents = snapshot.Documents.ToDictionary(d => d.Path, StringComparer.Ordinal);
        var changes = new Dictionary<string, List<(int Start, int End, string Text)>>(StringComparer.Ordinal);
        var names = documents.Values.SelectMany(d => d.Statements.Select(d.GetLabel))
            .OfType<string>().ToHashSet(StringComparer.Ordinal);

        ScriptDocument GetTarget(string path)
        {
            ScriptDocument.ResolvePath(root, path);
            if (documents.TryGetValue(path, out var document))
            {
                if (documents.Keys.Any(other => other != path && other.Equals(path, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException($"Non-portable path collision: {path}");
                return document;
            }
            throw new InvalidOperationException($"Unknown target document: {path}");
        }

        void Add(string path, int start, int end, string text)
        {
            if (!changes.TryGetValue(path, out var edits))
                changes.Add(path, edits = new());
            edits.Add((start, end, text));
        }

        foreach (var pending in pendingFiles)
        {
            ScriptDocument.ResolvePath(root, pending);
            if (documents.Keys.Any(path => path.Equals(pending, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"Script path already exists: {pending}");
            documents.Add(pending, new ScriptDocument(pending, Array.Empty<byte>()));
            changes.Add(pending, new());
        }

        foreach (var deletion in deletions ?? Array.Empty<LabelDeletion>())
        {
            var document = GetTarget(deletion.Path);
            var removed = new GraphExportNode(deletion.Name, deletion.Name, deletion.Path, deletion.Line, null);
            if (IsProtectedLabel(deletion.Name))
                throw UnsafeMove(removed, "the label is an entry point");
            var (start, end) = GetMovableBlock(documents.Values, document, removed);
            var reference = new Regex($@"(?<![\w.]){Regex.Escape(deletion.Name)}(?![\w.])");
            foreach (var candidate in documents.Values)
            {
                var remaining = candidate == document ? candidate.Text.Remove(start, end - start) : candidate.Text;
                if (!candidate.HasCompleteLexing || reference.IsMatch(remaining) || candidate.Statements.Any(statement =>
                    Regex.IsMatch(statement.Code, @"\b(?:python|expression|Function)\b|\$|\b(?:Jump|Call|Start)\s*\(\s*[^']")))
                    throw UnsafeMove(removed, $"possible incoming reference in {candidate.Path}");
            }
            Add(document.Path, start, end, "");
        }

        if (nodes.Any(node => node.Copy is not null) &&
            (deletions is { Count: > 0 } || retargets is { Count: > 0 } ||
             nodes.Any(node => node.SourcePath is not null && node.Name != node.OriginalName)))
            throw new InvalidOperationException("Save copied scenes separately from label deletes, renames, and changed jumps.");

        foreach (var node in nodes)
        {
            if (node.SourcePath is null)
            {
                var destination = GetTarget(node.TargetPath ?? throw new InvalidOperationException($"Unassigned: {node.Name}"));
                if (!NewLabel.IsMatch(node.Name) || node.Name.StartsWith('_') || !names.Add(node.Name))
                    throw new InvalidOperationException($"Invalid or duplicate label: {node.Name}");
                if (node.Copy is { } copy)
                {
                    if (node.JumpTarget is not null)
                        throw new InvalidOperationException($"{node.Name}: save the copied scene before editing its transitions.");
                    var original = GetTarget(copy.Path);
                    if (original.Hash != copy.SourceHash)
                        throw new InvalidOperationException($"{copy.Path}: source has changed since the scene was copied.");
                    var block = ReadCopyBlock(documents.Values, original, copy);
                    var name = LabelHeader.Match(block).Groups["name"];
                    Append(destination, block[..name.Index] + node.Name + block[(name.Index + name.Length)..]);
                    continue;
                }

                var transfer = node.JumpTarget is null ? "return" : $"jump {node.JumpTarget}";
                if (node.JumpTarget is { } jump &&
                    (!NewLabel.IsMatch(jump) || nodes.Count(candidate => candidate.Name == jump) != 1))
                    throw new InvalidOperationException($"Ambiguous jump target: {node.Name} → {jump}");
                Append(destination, $"label {node.Name}:{destination.Newline}    {transfer}{destination.Newline}");
                continue;
            }

            if (node.Name != node.OriginalName)
            {
                var original = node.OriginalName ?? throw UnsafeMove(node, "original label is unknown");
                if (node.SourcePath != node.TargetPath || IsProtectedLabel(original) || IsProtectedLabel(node.Name) ||
                    !NewLabel.IsMatch(original) || !NewLabel.IsMatch(node.Name) || !names.Add(node.Name))
                    throw UnsafeMove(node, "protected label, conflicting name, or simultaneous move");
                PlanLabelRename(documents.Values, GetTarget(node.SourcePath), node, Add);
            }
            if (node.SourcePath == node.TargetPath)
                continue;

            var source = GetTarget(node.SourcePath);
            var target = GetTarget(node.TargetPath ?? throw new InvalidOperationException($"Unassigned: {node.Name}"));
            EnsureAppendSafe(target);
            var (start, finish) = GetMovableBlock(documents.Values, source, node);
            if (source.Statements.Any(statement => statement.Start >= start && statement.End <= finish &&
                (DynamicTransfer.IsMatch(statement.Code) || FileSensitiveCode.IsMatch(statement.Code))))
                throw UnsafeMove(node, "a computed transfer or filename-dependent expression requires review");
            Add(source.Path, start, finish, "");
            Append(target, source.Text[start..finish]);
        }

        foreach (var retarget in retargets ?? Array.Empty<JumpRetarget>())
        {
            var document = GetTarget(retarget.Path);
            var statement = document.Statements.SingleOrDefault(item => item.Line == retarget.Line);
            if (statement is null || !document.HasCompleteLexing || !NewLabel.IsMatch(retarget.NewTarget) ||
                nodes.Count(node => node.Name == retarget.NewTarget) != 1 ||
                !statement.Code.StartsWith("jump ", StringComparison.Ordinal))
                throw new InvalidOperationException($"{retarget.Path}:{retarget.Line}: jump target cannot be verified.");
            var match = StaticTransfer.Match(document.Text[statement.Start..statement.End]);
            var target = match.Groups["name"];
            if (target.Value != retarget.OldTarget || target.Value == "expression")
                throw new InvalidOperationException($"{retarget.Path}:{retarget.Line}: expected a direct jump.");
            Add(document.Path, statement.Start + target.Index, statement.Start + target.Index + target.Length, retarget.NewTarget);
        }

        var patches = changes.Select(pair =>
        {
            var document = documents[pair.Key];
            return BuildPatch(document, pair.Value, snapshot.Documents.Contains(document));
        }).ToArray();

        var plan = patches.ToList();
        var destinationNames = documents.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var rename in renames ?? Array.Empty<ScriptRename>())
        {
            var source = GetTarget(rename.SourcePath);
            var targetPath = ScriptDocument.ResolvePath(root, rename.TargetPath);
            if (!snapshot.Documents.Contains(source) || !destinationNames.Add(rename.TargetPath) ||
                File.Exists(targetPath) || Directory.Exists(targetPath))
                throw new InvalidOperationException($"Rename path collision: {rename.TargetPath}");
            if (File.Exists(Path.ChangeExtension(targetPath, ".rpyc")))
                throw new InvalidOperationException($"Compiled script already occupies the target: {rename.TargetPath}c");
            var updated = plan.Find(patch => patch.Path == source.Path);
            var bytes = updated?.Content ?? source.Encode(source.Text);
            var parsed = new ScriptDocument(rename.TargetPath, bytes);
            if (!parsed.HasCompleteLexing || !parsed.IsStoryFile || parsed.Statements.Any(statement =>
                (statement.Indent == 0 && parsed.GetLabel(statement) is null) ||
                Regex.IsMatch(statement.Code, @"^(?:init|define|default|translate|image|screen|style|transform)\b")))
                throw new InvalidOperationException($"{source.Path}: renaming a file with declarations or executable top-level code needs order analysis.");
            if (updated is not null)
                plan.Remove(updated);
            plan.Add(new ScriptPatch(rename.TargetPath, null, bytes, "", parsed.Text));
            plan.Add(new ScriptPatch(source.Path, source.Hash, Array.Empty<byte>(), source.Text, "", Delete: true));
        }
        return plan;

        void Append(ScriptDocument target, string block)
        {
            EnsureAppendSafe(target);
            Add(target.Path, target.Text.Length, target.Text.Length, target.Newline + target.Newline + block);
        }
    }

    private static ScriptPatch BuildPatch(ScriptDocument document, List<(int Start, int End, string Text)> changes, bool existed)
    {
        var text = document.Text;
        var edits = changes.Select((edit, order) => (edit, order)).OrderByDescending(item => item.edit.Start)
            .ThenByDescending(item => item.edit.End).ThenByDescending(item => item.order);
        var boundary = text.Length;
        foreach (var (edit, _) in edits)
        {
            if (edit.End > boundary)
                throw new InvalidOperationException($"{document.Path}: overlapping operations. Save the changes separately.");
            text = text[..edit.Start] + edit.Text + text[edit.End..];
            boundary = edit.Start;
        }
        var content = document.Encode(text);
        if (!new ScriptDocument(document.Path, content).HasCompleteLexing)
            throw new InvalidOperationException($"Cannot verify script syntax: {document.Path}");
        return new ScriptPatch(document.Path, existed ? document.Hash : null, content, document.Text, text);
    }

    public static IReadOnlyList<ScriptPatch> PlanMerge(string root, ProjectStructureSnapshot snapshot,
        string sourcePath, string targetPath, bool createTarget = false)
    {
        if (string.Equals(sourcePath, targetPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Choose two different files.");

        var source = snapshot.Documents.Single(document => document.Path == sourcePath);
        var target = createTarget ? new ScriptDocument(targetPath, []) :
            snapshot.Documents.Single(document => document.Path == targetPath);
        var fullSource = ScriptDocument.ResolvePath(root, sourcePath);
        ScriptDocument.ResolvePath(root, targetPath);
        if (File.Exists(Path.ChangeExtension(fullSource, ".rpyc")))
            throw new InvalidOperationException($"{sourcePath}: a compiled .rpyc exists. Clear the compiled file before merging.");

        EnsureAppendSafe(source);
        EnsureAppendSafe(target);
        var labels = source.Statements.Where(statement => statement.Indent == 0).ToArray();
        if (labels.Any(statement => source.GetLabel(statement) is null) ||
            labels.FirstOrDefault() is { } first && source.GetLabel(first)?.StartsWith('.') == true ||
            source.Statements.Any(statement => DynamicTransfer.IsMatch(statement.Code) || FileSensitiveCode.IsMatch(statement.Code)))
            throw new InvalidOperationException($"{sourcePath}: top-level declarations, dynamic transfers, or a leading local label require manual review.");

        var names = labels.Select(source.GetLabel).OfType<string>().Where(name => !name.StartsWith('.')).ToHashSet(StringComparer.Ordinal);
        if (snapshot.Documents.SelectMany(document => document.Statements.Select(document.GetLabel))
            .OfType<string>().Where(names.Contains).GroupBy(name => name, StringComparer.Ordinal).Any(group => group.Count() > 1))
            throw new InvalidOperationException($"{sourcePath}: duplicate label names must be resolved first.");

        var merged = target.Text.Length == 0 || source.Text.Length == 0
            ? target.Text + source.Text : target.Text + target.Newline + target.Newline + source.Text;
        var bytes = createTarget ? source.Encode(merged) : target.Encode(merged);
        if (!new ScriptDocument(targetPath, bytes).HasCompleteLexing)
            throw new InvalidOperationException($"{targetPath}: cannot verify the merged script syntax.");
        return
        [
            new ScriptPatch(targetPath, createTarget ? null : target.Hash, bytes, target.Text, merged),
            new ScriptPatch(sourcePath, source.Hash, [], source.Text, "", Delete: true)
        ];
    }

    internal static IReadOnlyList<ScriptPatch> PlanDeleteFile(ProjectStructureSnapshot snapshot, string path)
    {
        var source = snapshot.Documents.Single(document => document.Path == path);
        if (!source.IsStoryFile || !source.HasCompleteLexing)
            throw new InvalidOperationException($"{path}: структура файла не подтверждена.");

        var labels = source.Statements.Where(statement => statement.Indent == 0).ToArray();
        foreach (var statement in labels)
        {
            if (source.GetLabel(statement) is not { } name || IsProtectedLabel(name))
                throw new InvalidOperationException($"{path}:{statement.Line}: файл содержит защищённую метку или код вне графа.");
            GetMovableBlock(snapshot.Documents, source, new GraphExportNode(name, name, path, statement.Line, null));
        }

        var names = labels.Select(source.GetLabel).ToHashSet(StringComparer.Ordinal);
        if (names.Count > 0)
        {
            var alternatives = string.Join("|", names.Select(name => Regex.Escape(name!)));
            var reference = new Regex($@"(?<![\w.])(?:{alternatives})(?![\w.])");
            foreach (var other in snapshot.Documents.Where(document => document != source))
            {
                if (!other.HasCompleteLexing || reference.IsMatch(other.Text) || other.Statements.Any(statement =>
                    DynamicTransfer.IsMatch(statement.Code)))
                    throw new InvalidOperationException($"{other.Path}: возможна внешняя ссылка на удаляемые метки.");
            }
        }
        return [new ScriptPatch(path, source.Hash, [], source.Text, "", Delete: true)];
    }

    internal static void VerifyFileTransitions(ProjectStructureSnapshot before, ProjectStructureSnapshot after, string? removed = null)
    {
        var expected = before.Links.Where(link => link.FileName != removed).Select(Signature).ToLookup(link => link);
        var actual = after.Links.Select(Signature).ToLookup(link => link);
        if (expected.Count != actual.Count || expected.Any(group => actual[group.Key].Count() != group.Count()))
            throw new InvalidOperationException("Операция меняет переходы сценария. Проверьте неявные переходы и локальные метки.");

        static (string, string, string, string?, string?, string?, string, bool) Signature(StructureLinkItem link) =>
            (link.Source, link.Target, link.Kind, link.TransferKind, link.MenuName, link.ScreenName, link.Description, link.IsComputedTarget);
    }

    internal static void ValidateCompiledRemovals(string root, IEnumerable<ScriptPatch> patches)
    {
        foreach (var patch in patches.Where(patch => patch.Delete))
        {
            var compiled = Path.ChangeExtension(ScriptDocument.ResolvePath(root, patch.Path), ".rpyc");
            if (File.Exists(compiled))
                throw new IOException($"Путь занят скомпилированным файлом Ren’Py: {compiled}");
        }
    }

    internal static GraphSceneCopy DescribeCopy(ProjectStructureSnapshot snapshot, string path, int line, string name)
    {
        var document = snapshot.Documents.FirstOrDefault(source => source.Path == path)
            ?? throw new InvalidOperationException($"Unknown source document: {path}");
        var copy = new GraphSceneCopy(path, line, name, document.Hash);
        ReadCopyBlock(snapshot.Documents, document, copy);
        return copy;
    }

    private static string ReadCopyBlock(IEnumerable<ScriptDocument> documents, ScriptDocument source, GraphSceneCopy copy)
    {
        var original = new GraphExportNode(copy.Name, copy.Name, copy.Path, copy.Line, null);
        var (start, end) = GetMovableBlock(documents, source, original, isCopy: true);
        var block = source.Text[start..end];
        var header = LabelHeader.Match(block);
        if (!header.Success || header.Groups["name"].Value != copy.Name ||
            source.Statements.Any(statement => statement.Start >= start && statement.Start < end &&
                Regex.IsMatch(statement.Code, @"^call\b.*\bfrom\s+[\p{L}_]")))
            throw new InvalidOperationException($"{copy.Path}:{copy.Line}: the scene contains a declaration that cannot be duplicated safely.");
        return block;
    }

    private static bool IsProtectedLabel(string name) =>
        ReservedEntryPoints.Contains(name) || name.StartsWith('_') || name.EndsWith("_screen", StringComparison.Ordinal);

    private static void PlanLabelRename(IEnumerable<ScriptDocument> documents, ScriptDocument source,
        GraphExportNode node, Action<string, int, int, string> add)
    {
        var original = node.OriginalName!;
        var token = new Regex($@"(?<!\w){Regex.Escape(original)}(?!\w)");
        var declarationCount = documents.Sum(document => document.Statements.Count(statement => document.GetLabel(statement) == original));
        if (declarationCount != 1 || !source.Statements.Any(statement => statement.Line == node.SourceLine && statement.Indent == 0 && source.GetLabel(statement) == original))
            throw UnsafeMove(node, "ambiguous declaration");

        foreach (var document in documents)
        {
            if (!document.HasCompleteLexing)
                throw UnsafeMove(node, $"cannot verify references in {document.Path}");
            foreach (var statement in document.Statements)
            {
                if (DynamicTransfer.IsMatch(statement.Code))
                    throw UnsafeMove(node, $"{document.Path}:{statement.Line}: possible dynamic reference");
                var text = document.Text[statement.Start..statement.End];
                if (!token.IsMatch(text))
                    continue;
                var match = document == source && statement.Line == node.SourceLine
                    ? LabelHeader.Match(text)
                    : StaticTransfer.Match(text);
                var group = match.Groups["name"];
                if (group.Value != original || token.Matches(text).Count != 1 ||
                    (document == source && statement.Line == node.SourceLine &&
                        document.Statements.SkipWhile(item => item.Start <= statement.Start)
                            .Where(item => item.Indent == 0)
                            .TakeWhile(item => document.GetLabel(item) is not { } name || name.StartsWith('.'))
                            .Any(item => document.GetLabel(item)?.StartsWith('.') == true)))
                    throw UnsafeMove(node, $"{document.Path}:{statement.Line}: reference needs manual review");
                add(document.Path, statement.Start + group.Index, statement.Start + group.Index + group.Length, node.Name);
            }
        }
    }

    private static (int Start, int End) GetMovableBlock(IEnumerable<ScriptDocument> documents,
        ScriptDocument source, GraphExportNode node, bool isCopy = false)
    {
        var top = source.Statements.Select((s, i) => (s, i)).Where(item => item.s.Indent == 0).ToList();
        var position = top.FindIndex(item => item.s.Line == node.SourceLine);
        if (position < 0 || !source.HasCompleteLexing || !source.IsStoryFile ||
            source.GetLabel(top[position].s) is not { } name || name != node.OriginalName || name.Contains('.') ||
            source.Statements.Count(s => source.GetLabel(s) == name) != 1 ||
            documents.Sum(d => d.Statements.Count(s => d.GetLabel(s) == name)) != 1)
            throw UnsafeMove(node, "ambiguous label or source range");

        var (header, first) = top[position];
        var end = position + 1 < top.Count ? top[position + 1].i : source.Statements.Count;
        var predecessor = top.Take(position).LastOrDefault(item => !IsNonRuntime(item.s));
        if (!source.EndsWithTransfer(first, end) ||
            (!isCopy && predecessor.s is not null && !source.EndsWithTransfer(predecessor.i,
                top.First(item => item.i > predecessor.i).i)))
            throw UnsafeMove(node, "this block may depend on implicit control flow");
        if (documents.Any(document => document.Statements.Any(statement =>
                document.GetLabel(statement)?.StartsWith(name + ".", StringComparison.Ordinal) == true))
            || (position + 1 < top.Count && source.GetLabel(top[position + 1].s)?.StartsWith('.') == true)
            || source.Statements.Skip(first + 1).Take(end - first - 1).Any(s => ScopeSensitive.IsMatch(s.Code)))
            throw UnsafeMove(node, "local labels or dynamic transfers require scope analysis");

        var finish = source.Statements[end - 1].End;
        var limit = position + 1 < top.Count ? top[position + 1].s.Start : source.Text.Length;
        foreach (Match trailing in Regex.Matches(source.Text[finish..limit], @"\G(?:[ \t]*\r?\n)*[ \t]+#[^\r\n]*(?:\r\n|\r|\n|$)"))
            finish += trailing.Length;
        return (header.Start, finish);
    }

    private static bool IsNonRuntime(ScriptStatement statement) =>
        Regex.IsMatch(statement.Code, @"^(?:define|default|image|screen|init|transform|style|translate)\b");

    private static void EnsureAppendSafe(ScriptDocument document)
    {
        var top = document.Statements.Select((s, i) => (s, i)).Where(item => item.s.Indent == 0).ToArray();
        var lastRuntime = top.LastOrDefault(item => !IsNonRuntime(item.s));
        if (!document.IsStoryFile || !document.HasCompleteLexing ||
            (lastRuntime.s is not null && !document.EndsWithTransfer(lastRuntime.i,
                top.FirstOrDefault(item => item.i > lastRuntime.i, (s: lastRuntime.s, i: document.Statements.Count)).i)))
            throw new InvalidOperationException($"{document.Path}: appending a label may change implicit control flow.");
    }

    private static InvalidOperationException UnsafeMove(GraphExportNode node, string reason) =>
        new($"{node.SourcePath}:{node.SourceLine}: cannot move {node.Name}: {reason}.");

    public static void Apply(string root, IReadOnlyList<ScriptPatch> patches, ProjectStructureSnapshot? baseline = null)
    {
        if (baseline is not null && patches.Count > 0)
            ValidateBaseline(root, baseline);
        ScriptFileWriter.Apply(root, patches);
    }

    internal static void ValidateBaseline(string root, ProjectStructureSnapshot baseline)
    {
        var catalog = ScriptDocument.Enumerate(root).ToHashSet(StringComparer.Ordinal);
        if (!catalog.SetEquals(baseline.Documents.Select(document => document.Path)) ||
            baseline.Documents.Any(document => ScriptDocument.ComputeHash(
                File.ReadAllBytes(ScriptDocument.ResolvePath(root, document.Path))) != document.Hash))
            throw new IOException("The project scripts changed during review. Reload the source before saving the graph.");
    }
}
