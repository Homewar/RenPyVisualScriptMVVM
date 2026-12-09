using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace RenPyVisualScriptMVVM.Modules.Editors.Services;

public sealed record ScriptPatch(string Path, string? ExpectedHash, byte[] Content, string Before, string After, bool Delete = false);

public static class ScriptFileWriter
{
    internal const string GraphMetadataPath = ".projectSettings/graph-view-state.json";
    internal const string GraphMetadataBackupPath = GraphMetadataPath + ".bak";
    internal const string GraphFoldedSectionsPath = ".projectSettings/graph-folded-sections.json";

    public static void Apply(string root, IReadOnlyList<ScriptPatch> patches, CancellationToken cancellationToken = default)
        => ApplyCore(root, patches, null, allowGraphMetadata: false, cancellationToken);

    internal static void ApplyGraph(string root, IReadOnlyList<ScriptPatch> patches, Action? validate)
        => ApplyCore(root, patches, validate, allowGraphMetadata: true, default);

    internal static bool IsGraphMetadata(string path) => path is GraphMetadataPath or GraphMetadataBackupPath or GraphFoldedSectionsPath;

    internal static string ResolveGraphMetadata(string root, bool backup = false) =>
        ResolveMetadata(root, backup ? GraphMetadataBackupPath : GraphMetadataPath);

    internal static string ResolveMetadata(string root, string relative)
    {
        if (!IsGraphMetadata(relative))
            throw new IOException($"Unknown graph metadata: {relative}");
        var path = Path.GetFullPath(root);
        foreach (var component in new[] { "", ".projectSettings", Path.GetFileName(relative) })
        {
            path = Path.Combine(path, component);
            try
            {
                if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException($"Linked graph metadata path: {path}");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return path;
    }

    private static void ApplyCore(string root, IReadOnlyList<ScriptPatch> patches, Action? validate,
        bool allowGraphMetadata, CancellationToken cancellationToken)
    {
        if (patches.Count == 0)
            return;
        if (patches.Select(patch => patch.Path.Replace('\\', '/')).Distinct(StringComparer.OrdinalIgnoreCase).Count() != patches.Count)
            throw new IOException("The write plan contains conflicting script paths.");
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var mutexPath = OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root;
        using var mutex = new Mutex(false, "RenPyVisualScriptMVVM-" +
            ScriptDocument.ComputeHash(System.Text.Encoding.UTF8.GetBytes(mutexPath)));
        try { mutex.WaitOne(); }
        catch (AbandonedMutexException) { }
        try { Write(root, patches, validate, allowGraphMetadata, cancellationToken); }
        finally { mutex.ReleaseMutex(); }
    }

    private static void Write(string root, IReadOnlyList<ScriptPatch> patches, Action? validate,
        bool allowGraphMetadata, CancellationToken cancellationToken)
    {
        bool IsMetadata(ScriptPatch patch) => allowGraphMetadata && IsGraphMetadata(patch.Path);
        string Resolve(ScriptPatch patch) => IsMetadata(patch)
            ? ResolveMetadata(root, patch.Path) : ScriptDocument.ResolvePath(root, patch.Path);

        var settings = Path.Combine(root, ".projectSettings");
        var recovery = Path.Combine(settings, "graph-recovery");
        foreach (var directory in new[] { settings, recovery })
            if (Directory.Exists(directory) && File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"Linked recovery directory: {directory}");
        var transaction = Path.Combine(root, ".projectSettings", "graph-recovery", Guid.NewGuid().ToString("N"));
        var prepared = new List<(ScriptPatch Patch, string Path, string Temp, string Backup)>();
        var applied = new Stack<(ScriptPatch Patch, string Path, string Temp, string Backup)>();
        var keepRecovery = false;

        static string? ReadHash(string path) => File.Exists(path) ? ScriptDocument.ComputeHash(File.ReadAllBytes(path)) : null;

        void Validate(ScriptPatch patch, string path)
        {
            var actual = ReadHash(path);
            if (actual != patch.ExpectedHash || Directory.Exists(path) || patch.Delete && actual is null)
                throw new IOException($"File changed on disk: {patch.Path}");
            if (!IsMetadata(patch) && patch.ExpectedHash is null && ScriptDocument.Enumerate(root)
                .Any(existing => existing.Equals(patch.Path, StringComparison.OrdinalIgnoreCase)))
                throw new IOException($"Script path collision: {patch.Path}");
        }

        foreach (var patch in patches)
            Validate(patch, Resolve(patch));

        try
        {
            if (Directory.Exists(recovery) &&
                Directory.EnumerateDirectories(recovery).Any(path => File.Exists(Path.Combine(path, "journal.json"))))
                throw new IOException($"A previous script write is still active or needs recovery: {recovery}");
            Directory.CreateDirectory(transaction);
            foreach (var patch in patches)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = Resolve(patch);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                var backup = Path.Combine(transaction, prepared.Count + ".bak");
                prepared.Add((patch, path, temp, backup));
                using var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                stream.Write(patch.Content);
                stream.Flush(flushToDisk: true);
            }
            var journal = JsonSerializer.SerializeToUtf8Bytes(prepared.Select(item => new
            {
                item.Patch.Path, item.Patch.ExpectedHash, item.Temp, item.Backup,
                NewHash = item.Patch.Delete ? null : ScriptDocument.ComputeHash(item.Patch.Content)
            }));
            using (var stream = new FileStream(Path.Combine(transaction, "journal.json"), FileMode.CreateNew, FileAccess.Write))
            {
                stream.Write(journal);
                stream.Flush(flushToDisk: true);
            }

            validate?.Invoke();
            foreach (var item in prepared)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Validate(item.Patch, Resolve(item.Patch));
                if (item.Patch.Delete)
                    File.Move(item.Path, item.Backup);
                else if (item.Patch.ExpectedHash is null)
                    File.Move(item.Temp, item.Path);
                else
                    File.Replace(item.Temp, item.Path, item.Backup);
                applied.Push(item);
                if (item.Patch.ExpectedHash is { } expected &&
                    ScriptDocument.ComputeHash(File.ReadAllBytes(item.Backup)) != expected)
                    throw new IOException($"Script changed during replacement: {item.Patch.Path}");
            }
            foreach (var item in applied)
            {
                var path = Resolve(item.Patch);
                var expected = item.Patch.Delete ? null : ScriptDocument.ComputeHash(item.Patch.Content);
                if (ReadHash(path) != expected || Directory.Exists(path))
                    throw new IOException($"File changed during transaction: {item.Patch.Path}");
            }
        }
        catch (Exception error)
        {
            var failures = new List<string>();
            foreach (var item in applied)
            {
                try
                {
                    Resolve(item.Patch);
                    if (item.Patch.Delete)
                    {
                        File.Move(item.Backup, item.Path);
                        continue;
                    }
                    if (!File.ReadAllBytes(item.Path).AsSpan().SequenceEqual(item.Patch.Content))
                        throw new IOException("File changed during rollback.");
                    if (item.Patch.ExpectedHash is null)
                        File.Delete(item.Path);
                    else
                        File.Move(item.Backup, item.Path, overwrite: true);
                }
                catch (Exception rollbackError)
                {
                    failures.Add($"{item.Patch.Path}: {rollbackError.Message}");
                }
            }
            keepRecovery = failures.Count > 0;
            if (keepRecovery)
                throw new IOException($"{error.Message}\nRecovery: {transaction}\n{string.Join("\n", failures)}", error);
            throw;
        }
        finally
        {
            if (!keepRecovery)
            {
                foreach (var item in prepared)
                    TryCleanup(() => File.Delete(item.Temp));
                TryCleanup(() =>
                {
                    if (Directory.Exists(transaction))
                    {
                        foreach (var entry in Directory.EnumerateFiles(transaction))
                            File.Delete(entry);
                        Directory.Delete(transaction);
                    }
                });
            }
        }
    }

    private static void TryCleanup(Action cleanup)
    {
        try { cleanup(); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
