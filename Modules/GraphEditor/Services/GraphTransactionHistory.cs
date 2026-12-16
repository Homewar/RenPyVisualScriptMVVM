using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RenPyVisualScriptMVVM.Modules.Editors.Models;
using RenPyVisualScriptMVVM.Modules.Editors.Services;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

internal sealed record GraphTransactionResult(ProjectStructureSnapshot Snapshot, GraphViewState Layout,
    IReadOnlyList<string> Scripts, IReadOnlyList<ScriptRename> Renames, bool Recorded);

internal sealed class GraphTransactionHistory(string root, string? metadataRevision)
{
    private sealed record Entry(string Title, FileDelta[] Files, Dictionary<string, long> BufferRevisions, ScriptRename[] Renames,
        FileDelta? PreviousView);
    private readonly GraphHistory<Entry> _history = new();
    private string? _metadataRevision = metadataRevision;

    public int Position => _history.Position;
    public IEnumerable<string> Titles => _history.Entries.Select(entry => entry.Title);
    public string? MetadataRevision => _metadataRevision;
    public void ForgetRedo() => _history.ForgetRedo();

    public static ProjectStructureSnapshot ProjectScripts(ProjectStructureSnapshot baseline, IReadOnlyList<ScriptPatch> patches)
    {
        if (patches.Count == 0)
            return baseline;
        var documents = baseline.Documents.ToDictionary(document => document.Path, StringComparer.Ordinal);
        foreach (var patch in patches)
        {
            if (patch.Delete)
                documents.Remove(patch.Path);
            else
                documents[patch.Path] = new ScriptDocument(patch.Path, patch.Content);
        }
        // Match the on-disk reader's traversal, which sorts the name at each directory level.
        return RenPyStructureReader.ReadDocuments(documents.Values
            .OrderBy(document => document.Path.Replace('/', '\0'), StringComparer.Ordinal).ToArray());
    }

    public GraphTransactionResult Commit(ProjectStructureSnapshot baseline, ProjectStructureSnapshot projected,
        IReadOnlyList<ScriptPatch> scripts, GraphViewState layout, Dictionary<string, long> bufferRevisions,
        ScriptRename[] renames, Action validateBuffers, GraphViewState? previousView = null,
        string title = "Сохранить граф", bool recordHistory = true)
    {
        var metadata = GraphViewStateStore.ReadBytes(root);
        ValidateRevision(ScriptFileWriter.GraphMetadataPath, metadata, _metadataRevision);
        var previousLayout = GraphViewStateStore.ReadForWrite(root, metadata, out var recovered);
        layout.Version = previousLayout.Version;
        layout.AdditionalProperties = previousLayout.AdditionalProperties;
        var nextMetadata = GraphViewStateStore.Serialize(layout);
        _ = StoryGraphModel.Create(projected, layout, new Dictionary<Guid, GraphNodePosition>());
        var writes = scripts.ToList();
        byte[]? backup = null;
        if (metadata is null || !metadata.AsSpan().SequenceEqual(nextMetadata))
        {
            writes.Add(new ScriptPatch(ScriptFileWriter.GraphMetadataPath, _metadataRevision, nextMetadata, "", ""));
            if (metadata is not null && !recovered)
            {
                backup = GraphViewStateStore.ReadBytes(root, backup: true);
                if (backup is null || !backup.AsSpan().SequenceEqual(metadata))
                    writes.Add(new ScriptPatch(ScriptFileWriter.GraphMetadataBackupPath, Hash(backup), metadata, "", ""));
            }
        }

        var deltas = writes.Select(patch =>
        {
            var before = patch.Path switch
            {
                ScriptFileWriter.GraphMetadataPath => metadata,
                ScriptFileWriter.GraphMetadataBackupPath => backup,
                _ => ReadScript(patch.Path)
            };
            ValidateRevision(patch.Path, before, patch.ExpectedHash);
            return FileDelta.Create(patch.Path, before, patch.Delete ? null : patch.Content);
        }).ToArray();
        var viewDelta = previousView is null ? null : FileDelta.Create(ScriptFileWriter.GraphMetadataPath,
            nextMetadata, GraphViewStateStore.Serialize(previousView));

        validateBuffers();
        void ValidateDisk()
        {
            GraphRpyExporter.ValidateBaseline(root, baseline);
            GraphRpyExporter.ValidateCompiledRemovals(root, scripts);
            ValidateRevision(ScriptFileWriter.GraphMetadataPath, GraphViewStateStore.ReadBytes(root), _metadataRevision);
        }
        var requiresSourceBaseline = scripts.Count > 0 || previousView is not null;
        if (writes.Count == 0 && requiresSourceBaseline)
            ValidateDisk();
        ScriptFileWriter.ApplyGraph(root, writes, requiresSourceBaseline ? ValidateDisk : null);
        var recorded = deltas.Length > 0 || viewDelta is { } viewChange && viewChange.BeforeHash != viewChange.AfterHash;
        if (recorded && recordHistory)
            _history.Add(new Entry(title, deltas, new Dictionary<string, long>(bufferRevisions, StringComparer.OrdinalIgnoreCase),
                renames.ToArray(), viewDelta));
        _metadataRevision = Hash(nextMetadata);
        return new GraphTransactionResult(projected, layout, scripts.Select(patch => patch.Path).ToArray(), renames, recorded);
    }

    public GraphTransactionResult ReplayTo(int target, Action<IReadOnlyDictionary<string, long>> validateBuffers,
        Action validateSourceWrite, Action<ProjectStructureSnapshot> validateDestination)
    {
        var redo = target > Position;
        var entries = _history.Steps(Position, target).ToArray();
        byte[]? Read(string path) => path switch
        {
            ScriptFileWriter.GraphMetadataBackupPath => GraphViewStateStore.ReadBytes(root, backup: true),
            ScriptFileWriter.GraphMetadataPath => GraphViewStateStore.ReadBytes(root),
            _ => ReadScript(path)
        };
        var metadata = Read(ScriptFileWriter.GraphMetadataPath);
        ValidateRevision(ScriptFileWriter.GraphMetadataPath, metadata, _metadataRevision);
        var original = new Dictionary<string, byte[]?>(StringComparer.Ordinal)
        {
            [ScriptFileWriter.GraphMetadataPath] = metadata
        };
        var projected = new Dictionary<string, byte[]?>(original, StringComparer.Ordinal);
        var renames = new List<ScriptRename>();
        foreach (var entry in entries)
        {
            validateBuffers(entry.BufferRevisions);
            foreach (var delta in entry.Files)
            {
                if (!projected.TryGetValue(delta.Path, out var current))
                    original[delta.Path] = current = Read(delta.Path);
                var patch = delta.Replay(current, redo);
                projected[delta.Path] = patch.Delete ? null : patch.Content;
            }
            renames.AddRange(redo ? entry.Renames : entry.Renames.Reverse()
                .Select(rename => new ScriptRename(rename.TargetPath, rename.SourcePath)));
        }

        var writes = projected.Where(file => Hash(file.Value) != Hash(original[file.Key]))
            .Select(file => new ScriptPatch(file.Key, Hash(original[file.Key]), file.Value ?? [], "", "", Delete: file.Value is null))
            .ToArray();
        var scripts = writes.Where(patch => !ScriptFileWriter.IsGraphMetadata(patch.Path)).ToArray();
        var touchedScripts = original.Keys.Where(path => !ScriptFileWriter.IsGraphMetadata(path)).ToArray();
        if (touchedScripts.Length > 0)
            validateSourceWrite();

        var targetMetadata = projected[ScriptFileWriter.GraphMetadataPath];
        var viewBytes = targetMetadata;
        // A source operation can capture the draft layout that existed immediately before it.
        // Use that layout for the same destination when arriving from either direction.
        if (target < _history.Entries.Count && _history.Entries[target] is { PreviousView: { } view } next)
        {
            var delta = next.Files.FirstOrDefault(file => file.Path == ScriptFileWriter.GraphMetadataPath);
            var nextMetadata = delta is null ? targetMetadata : delta.Replay(targetMetadata, redo: true).Content;
            viewBytes = view.Replay(nextMetadata, redo: true).Content;
        }
        var layout = GraphViewStateStore.Decode(root, viewBytes);
        var baseline = new RenPyStructureReader().Read(root);
        var snapshot = ProjectScripts(baseline, scripts);
        _ = StoryGraphModel.Create(snapshot, layout, new Dictionary<Guid, GraphNodePosition>());
        validateDestination(snapshot);

        void ValidateDisk()
        {
            if (touchedScripts.Length > 0)
            {
                GraphRpyExporter.ValidateBaseline(root, baseline);
                GraphRpyExporter.ValidateCompiledRemovals(root, scripts);
            }
            foreach (var (path, bytes) in original)
                ValidateRevision(path, Read(path), Hash(bytes));
        }
        if (writes.Length == 0)
            ValidateDisk();
        else
            ScriptFileWriter.ApplyGraph(root, writes, ValidateDisk);
        _metadataRevision = Hash(targetMetadata);
        _history.MoveTo(target);
        return new GraphTransactionResult(snapshot, layout, touchedScripts, renames, Recorded: true);
    }

    private byte[]? ReadScript(string path)
    {
        var fullPath = ScriptDocument.ResolvePath(root, path);
        return File.Exists(fullPath) ? File.ReadAllBytes(fullPath) : null;
    }

    private static string? Hash(byte[]? bytes) => bytes is null ? null : ScriptDocument.ComputeHash(bytes);

    private static void ValidateRevision(string path, byte[]? bytes, string? expected)
    {
        if (Hash(bytes) != expected)
            throw new IOException($"Файл изменился после чтения графа: {path}");
    }

    // Keep only the changed byte range, with null revisions distinguishing an absent file from an empty one.
    private sealed record FileDelta(string Path, string? BeforeHash, string? AfterHash, int Offset, byte[] Removed, byte[] Inserted)
    {
        public static FileDelta Create(string path, byte[]? before, byte[]? after)
        {
            var oldBytes = before.AsSpan();
            var newBytes = after.AsSpan();
            var prefix = oldBytes.CommonPrefixLength(newBytes);
            var suffix = 0;
            var trailing = Math.Min(oldBytes.Length, newBytes.Length) - prefix;
            while (suffix < trailing && oldBytes[^(suffix + 1)] == newBytes[^(suffix + 1)])
                suffix++;
            return new FileDelta(path, Hash(before), Hash(after), prefix,
                oldBytes[prefix..(oldBytes.Length - suffix)].ToArray(), newBytes[prefix..(newBytes.Length - suffix)].ToArray());
        }

        public ScriptPatch Replay(byte[]? current, bool redo)
        {
            var expected = redo ? BeforeHash : AfterHash;
            ValidateRevision(Path, current, expected);
            if ((redo ? AfterHash : BeforeHash) is null)
                return new ScriptPatch(Path, expected, [], "", "", Delete: true);

            var removed = redo ? Removed : Inserted;
            var inserted = redo ? Inserted : Removed;
            var bytes = current.AsSpan();
            var next = new byte[bytes.Length - removed.Length + inserted.Length];
            bytes[..Offset].CopyTo(next);
            inserted.CopyTo(next.AsSpan(Offset));
            bytes[(Offset + removed.Length)..].CopyTo(next.AsSpan(Offset + inserted.Length));
            return new ScriptPatch(Path, expected, next, "", "");
        }
    }
}
