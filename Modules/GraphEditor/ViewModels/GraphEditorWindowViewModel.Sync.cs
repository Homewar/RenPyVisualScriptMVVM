using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RenPyVisualScriptMVVM.Modules.Editors.Models;
using RenPyVisualScriptMVVM.Modules.Editors.Services;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.ViewModels;

public sealed partial class GraphEditorWindowViewModel
{
    private readonly GraphSourceSynchronizer _synchronizer = new();
    private readonly SemaphoreSlim _refreshGate = new(1);
    private readonly HashSet<string> _changedPaths = new(StringComparer.Ordinal);
    private readonly HashSet<string> _editorPaths = new(StringComparer.Ordinal);
    private readonly HashSet<(string Before, string After)> _observedRenames = new();
    private CancellationTokenSource? _refresh;
    private GraphSourceSynchronizer.State? _sourceState;
    private IReadOnlyDictionary<string, ScriptDocument> _publishedDisk = new Dictionary<string, ScriptDocument>();
    private IReadOnlyDictionary<string, ScriptDocument> _publishedGoodDisk = new Dictionary<string, ScriptDocument>();
    private bool _rescan;
    private bool _deferred;
    private bool _discardDraft;
    private bool _detached;
    private bool _readFailed;
    private string? _syncStatus;

    internal Func<GraphSourceBuffers>? CaptureSourceBuffers { get; set; }
    internal IReadOnlyDictionary<string, string> OutdatedSources => _sourceState?.Outdated ??
        (IReadOnlyDictionary<string, string>)new Dictionary<string, string>();
    internal IReadOnlyList<(string Before, string After)> ExternalRenames { get; private set; } = [];
    internal IReadOnlyList<ScriptDocument> RemovedDiskDocuments { get; private set; } = [];
    internal string? SyncStatus => _syncStatus;
    internal bool IsPreviewingSource { get; private set; }
    internal event Action? SyncStatusChanged;

    public Task RefreshSnapshotFromProjectAsync() => RequestSourceRefresh(rescan: true);

    internal async Task RequestSourceRefresh(IEnumerable<string>? paths = null, bool fromEditor = false,
        bool rescan = false, bool immediate = false, bool discardGraphDraft = false,
        (string Before, string After)? renamed = null)
    {
        if (_detached || ProjectPath is not { Length: > 0 } root || _sourceState is null)
            return;
        if (paths is not null)
            foreach (var path in paths)
            {
                var relative = SourcePath(root, path);
                if (relative is null)
                    continue;
                _changedPaths.Add(relative);
                if (fromEditor)
                    _editorPaths.Add(relative);
            }
        if (renamed is { } rename && SourcePath(root, rename.Before) is { } oldPath &&
            SourcePath(root, rename.After) is { } newPath && oldPath != newPath)
            _observedRenames.Add((oldPath, newPath));
        _rescan |= rescan;
        _discardDraft |= discardGraphDraft;
        _refresh?.Cancel();
        using var request = new CancellationTokenSource();
        _refresh = request;
        var token = request.Token;
        try
        {
            if (!immediate)
                await Task.Delay(320, token);
            await _refreshGate.WaitAsync(token);
            try
            {
                var before = _sourceState;
                var pathsToRead = _changedPaths.ToHashSet(StringComparer.Ordinal);
                var renames = _observedRenames.Where(rename =>
                        _observedRenames.Count(other => other.Before == rename.Before || other.After == rename.After) == 1)
                    .ToDictionary(rename => rename.After, rename => rename.Before, StringComparer.Ordinal);
                var scan = _rescan;
                var buffers = CaptureSourceBuffers?.Invoke() ?? GraphSourceBuffers.Empty;
                GraphSourceSynchronizer.State scanned;
                try
                {
                    scanned = await Task.Run(() => _synchronizer.Read(root, before!, pathsToRead, renames, scan, buffers, token), token);
                }
                catch (IOException) when (!token.IsCancellationRequested)
                {
                    await Task.Delay(100, token);
                    scanned = await Task.Run(() => _synchronizer.Read(root, before!, pathsToRead, renames, true, buffers, token), token);
                }
                token.ThrowIfCancellationRequested();
                var diagnosticsChanged = before!.Outdated.Count != scanned.Outdated.Count ||
                    scanned.Outdated.Any(pair => before.Outdated.GetValueOrDefault(pair.Key) != pair.Value);
                _sourceState = scanned;
                _readFailed = false;
                _changedPaths.Clear();
                _rescan = false;
                var discard = _discardDraft;
                _discardDraft = false;
                PublishSourceState(scanned, discard, diagnosticsChanged);
            }
            finally { _refreshGate.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (IOException error) when (!immediate && !token.IsCancellationRequested)
        {
            // Save-by-replace can temporarily remove a file after enumeration.
            _rescan = true;
            _readFailed = true;
            SetSyncStatus($"Источник пока недоступен: {error.Message}");
        }
        catch (Exception error) when (!immediate && !token.IsCancellationRequested)
        {
            _readFailed = true;
            SetSyncStatus($"Не удалось обновить граф: {error.Message}");
        }
        finally
        {
            if (ReferenceEquals(_refresh, request))
                _refresh = null;
        }
    }

    internal void ResumeSourceRefresh()
    {
        if ((_deferred || _rescan) && _refresh is null)
            _ = RequestSourceRefresh();
    }

    private void PublishSourceState(GraphSourceSynchronizer.State state, bool discardGraphDraft, bool diagnosticsChanged)
    {
        var removed = _publishedDisk.Values.Where(document => !state.Disk.ContainsKey(document.Path)).ToArray();
        var added = state.Disk.Values.Where(document => !_publishedDisk.ContainsKey(document.Path)).ToArray();
        var changed = removed.Select(document => document.Path)
            .Concat(state.Disk.Values.Where(document =>
                !_publishedDisk.TryGetValue(document.Path, out var before) || before.Hash != document.Hash)
                .Select(document => document.Path)).ToArray();
        var shapeChanged = !ReferenceEquals(_snapshot, state.Effective);
        _deferred = !discardGraphDraft && shapeChanged && HasPendingGraphChanges?.Invoke() == true;
        if (_deferred)
        {
            SetSyncStatus("Источник изменился. Сохраните геометрию или отмените правки графа, чтобы обновить его.");
            return;
        }

        var known = _observedRenames.Where(rename => removed.Any(document => document.Path == rename.Before) &&
                added.Any(document => document.Path == rename.After) &&
                _observedRenames.Count(other => other.Before == rename.Before || other.After == rename.After) == 1).ToArray();
        _observedRenames.Clear();
        ExternalRenames = known.Concat(removed.Where(document => known.All(rename => rename.Before != document.Path))
            .Select(document => (Old: document,
                Matches: added.Where(candidate => candidate.Hash == document.Hash && known.All(rename => rename.After != candidate.Path)).Take(2).ToArray()))
            .Where(item => item.Matches.Length == 1 && removed.Count(document => document.Hash == item.Old.Hash) == 1)
            .Select(item => (item.Old.Path, item.Matches[0].Path))).ToArray();
        RemovedDiskDocuments = removed.Where(document => ExternalRenames.All(rename => rename.Before != document.Path))
            .Select(document => _publishedGoodDisk.GetValueOrDefault(document.Path, document)).ToArray();
        _publishedDisk = state.Disk;
        _publishedGoodDisk = state.GoodDisk;
        IsPreviewingSource = state.PreviewPaths.Count > 0;
        var external = changed.Where(path => !_editorPaths.Contains(path)).ToArray();
        _editorPaths.Clear();
        var redrawOnly = !shapeChanged && !discardGraphDraft;
        var status = state.Outdated.Count > 0 ? $"Граф неактуален для файлов: {string.Join(", ", state.Outdated.Keys)}."
            : state.PreviewPaths.Count > 0 ? "Предпросмотр несохранённого текста из редактора кода." : null;
        var refreshDiagnostics = redrawOnly && (_syncStatus != status || diagnosticsChanged);
        SetSyncStatus(status, notify: false);

        if (shapeChanged || discardGraphDraft)
        {
            PreviousSnapshot = _snapshot;
            ApplySnapshot(state.Effective, _projectName, ProjectPath);
            SnapshotRefreshed?.Invoke();
        }
        else if (refreshDiagnostics)
            SyncStatusChanged?.Invoke();
        if (external.Length > 0)
            NotifyExternalDocumentsChanged(external);
    }

    internal void ValidateSourceWrite()
    {
        if (CaptureSourceBuffers?.Invoke().IsDirty == true)
            throw new IOException("Сохраните или отмените несохранённые правки в редакторах исходника.");
        if (_readFailed || _deferred || OutdatedSources.Count > 0 || _sourceState?.PreviewPaths.Count > 0)
            throw new IOException("Граф использует устаревшую ревизию. Обновите исходник перед записью.");
    }

    private void SetSyncStatus(string? value, bool notify = true)
    {
        if (_syncStatus == value)
            return;
        _syncStatus = value;
        if (notify)
            SyncStatusChanged?.Invoke();
    }

    private static string? SourcePath(string root, string path)
    {
        var relative = Path.GetRelativePath(root, Path.GetFullPath(path, root)).Replace('\\', '/');
        return relative.StartsWith("game/", StringComparison.OrdinalIgnoreCase) &&
            Path.GetExtension(relative).Equals(".rpy", StringComparison.OrdinalIgnoreCase) ? relative : null;
    }
}
