using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using RenPyVisualScriptMVVM.Modules.Editors.Models;
using RenPyVisualScriptMVVM.Modules.Editors.Services;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

internal sealed record GraphSourceBuffers(IReadOnlyDictionary<string, string> Code, IReadOnlySet<string> StoryDrafts)
{
    public static GraphSourceBuffers Empty { get; } = new(new Dictionary<string, string>(), new HashSet<string>());
    public bool IsDirty => Code.Count > 0 || StoryDrafts.Count > 0;
}

internal sealed class GraphSourceSynchronizer
{
    internal sealed record State(Dictionary<string, ScriptDocument> Disk, Dictionary<string, ScriptDocument> GoodDisk,
        ProjectStructureSnapshot Effective,
        Dictionary<string, string> Outdated, IReadOnlySet<string> PreviewPaths);

    private readonly RenPyStructureReader.DocumentAnalysisCache _analysis = new();
    private sealed record Diagnostic(string? Message);
    private static readonly ConditionalWeakTable<ScriptDocument, Diagnostic> Diagnostics = new();

    public static State FromSnapshot(ProjectStructureSnapshot snapshot)
    {
        var disk = snapshot.Documents.ToDictionary(document => document.Path, StringComparer.Ordinal);
        var outdated = disk.Values.Select(document => (document.Path, Diagnostic: GetDiagnostic(document)))
            .Where(item => item.Diagnostic is not null).ToDictionary(item => item.Path, item => item.Diagnostic!, StringComparer.Ordinal);
        var effective = outdated.Count == 0 ? snapshot : RenPyStructureReader.ReadDocuments(snapshot.Documents
            .Select(document => outdated.ContainsKey(document.Path) ? new ScriptDocument(document.Path, []) : document).ToArray());
        return new State(disk, disk.Where(pair => !outdated.ContainsKey(pair.Key)).ToDictionary(), effective,
            outdated, new HashSet<string>());
    }

    public State Read(string root, State previous, IReadOnlySet<string> changed, IReadOnlyDictionary<string, string> renamedFrom, bool scan,
        GraphSourceBuffers buffers, CancellationToken cancellationToken)
    {
        var catalog = ScriptDocument.Enumerate(root).ToHashSet(StringComparer.Ordinal);
        var disk = new Dictionary<string, ScriptDocument>(StringComparer.Ordinal);
        foreach (var path in catalog.OrderBy(path => path.Replace('/', '\0'), StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            previous.Disk.TryGetValue(path, out var document);
            if (document is null || scan || changed.Contains(path))
            {
                var bytes = File.ReadAllBytes(ScriptDocument.ResolvePath(root, path));
                if (document is null || ScriptDocument.ComputeHash(bytes) != document.Hash)
                    document = new ScriptDocument(path, bytes);
            }
            disk.Add(path, document);
        }

        var previousFiles = previous.Effective.Documents.ToDictionary(document => document.Path, StringComparer.Ordinal);
        var goodDisk = new Dictionary<string, ScriptDocument>(StringComparer.Ordinal);
        var effective = new List<ScriptDocument>(disk.Count);
        var outdated = new Dictionary<string, string>(StringComparer.Ordinal);
        var previews = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, document) in disk)
        {
            cancellationToken.ThrowIfCancellationRequested();
            previousFiles.TryGetValue(path, out var before);
            var candidate = document;
            var diskDiagnostic = GetDiagnostic(document);
            if (diskDiagnostic is null)
                goodDisk.Add(path, document);
            else if (previous.GoodDisk.TryGetValue(path, out var lastGood))
                goodDisk.Add(path, lastGood);
            else if (!previous.Disk.ContainsKey(path) && renamedFrom.TryGetValue(path, out var oldPath) &&
                !catalog.Contains(oldPath) && previous.GoodDisk.TryGetValue(oldPath, out var oldDocument))
                goodDisk.Add(path, new ScriptDocument(path, oldDocument.Encode(oldDocument.Text)));
            string? bufferDiagnostic = null;
            if (buffers.Code.TryGetValue(path, out var text))
            {
                previews.Add(path);
                try
                {
                    var bytes = document.Encode(text);
                    var hash = ScriptDocument.ComputeHash(bytes);
                    candidate = hash == before?.Hash ? before : hash == document.Hash ? document : new ScriptDocument(path, bytes);
                }
                catch (EncoderFallbackException)
                {
                    bufferDiagnostic = "Буфер содержит незавершённый символ Unicode.";
                }
            }
            var diagnostic = bufferDiagnostic ?? GetDiagnostic(candidate);
            if (diagnostic is not null)
            {
                outdated[path] = diagnostic;
                candidate = previews.Contains(path) && before is not null && GetDiagnostic(before) is null ? before
                    : goodDisk.GetValueOrDefault(path) ?? EmptyDocument(path, before);
            }
            else if (buffers.StoryDrafts.Contains(path))
                outdated[path] = previews.Contains(path) ? "У файла есть черновики в обоих редакторах."
                    : "Черновик редактора сюжета будет применён к графу после сохранения сцены.";
            effective.Add(candidate);
        }
        var diskPaths = disk.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in buffers.Code.Keys.Concat(buffers.StoryDrafts).Where(path => !diskPaths.Contains(path)))
            outdated[path] = "Файл отсутствует на диске. Открытый буфер сохранён в редакторе.";

        var result = previous.Effective.Documents.Select(document => (document.Path, document.Hash))
            .SequenceEqual(effective.Select(document => (document.Path, document.Hash)))
            ? previous.Effective : _analysis.Read(effective, cancellationToken);
        return new State(disk, goodDisk, result, outdated, previews);
    }

    private static ScriptDocument EmptyDocument(string path, ScriptDocument? before) =>
        before is { Text.Length: 0 } ? before : new ScriptDocument(path, []);

    internal static string? GetDiagnostic(ScriptDocument document) =>
        Diagnostics.GetValue(document, source => new Diagnostic(Inspect(source))).Message;

    private static string? Inspect(ScriptDocument document)
    {
        if (document.Diagnostic is { } diagnostic)
            return diagnostic;
        var statements = document.Statements;
        for (var index = 0; index < statements.Count; index++)
        {
            var statement = statements[index];
            if (statement.Indent != 0 || !IsLabelDeclaration(statement.Code))
                continue;
            if (!statement.Code.EndsWith(':') ||
                index + 1 == statements.Count || statements[index + 1].Indent <= statement.Indent)
                return $"Незавершённое объявление label, строка {statement.Line}.";
        }
        return null;
    }

    private static bool IsLabelDeclaration(string code) =>
        code.StartsWith("label", StringComparison.Ordinal) && (code.Length == 5 || char.IsWhiteSpace(code[5]));
}
