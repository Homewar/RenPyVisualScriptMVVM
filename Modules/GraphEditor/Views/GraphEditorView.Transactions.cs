using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using RenPyVisualScriptMVVM.Modules.Editors.Models;
using RenPyVisualScriptMVVM.Modules.Editors.Services;
using RenPyVisualScriptMVVM.Modules.Editors.Services.Interfaces;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;
using RenPyVisualScriptMVVM.Modules.GraphEditor.ViewModels;
using Splat;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Views;

public partial class GraphEditorView
{
    internal sealed record GraphSourceEdit(ProjectStructureSnapshot Baseline, ProjectStructureSnapshot Projected,
        IReadOnlyList<ScriptPatch> Patches, Dictionary<string, long> BufferRevisions);

    internal static async Task<GraphSourceEdit> PrepareGraphSourceEditAsync(GraphEditorWindowViewModel vm,
        Func<string, ProjectStructureSnapshot, IReadOnlyList<ScriptPatch>> prepare, IEnumerable<string>? newPaths = null,
        IEnumerable<string>? dependencies = null)
    {
        vm.ValidateSourceWrite();
        if (vm is not { ProjectPath: { } root, Snapshot: { } baseline })
            throw new IOException("Снимок источника недоступен.");
        var bufferRevisions = CaptureBuffers(vm, baseline.Documents.Select(document => document.Path)
            .Concat(newPaths ?? []).Concat(dependencies ?? []));
        var (patches, projected) = await Task.Run(() =>
        {
            var plan = prepare(root, baseline);
            return (plan, GraphTransactionHistory.ProjectScripts(baseline, plan));
        });
        var affected = patches.Select(patch => patch.Path).Concat(dependencies ?? []).Distinct(StringComparer.OrdinalIgnoreCase);
        return new GraphSourceEdit(baseline, projected, patches,
            affected.ToDictionary(path => path, path => bufferRevisions.GetValueOrDefault(path), StringComparer.OrdinalIgnoreCase));
    }

    private GraphTransactionHistory? _transactions;
    private sealed record ParkedDraft(int Position, ProjectStructureSnapshot Snapshot, Action Restore);
    private ParkedDraft? _parkedDraft;

    private static Dictionary<string, long> CaptureBuffers(GraphEditorWindowViewModel vm, IEnumerable<string> paths)
        => paths.Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(path => path, path => vm.GetBufferRevision?.Invoke(path) ?? 0L, StringComparer.OrdinalIgnoreCase);

    private static void ValidateBuffers(GraphEditorWindowViewModel vm, IReadOnlyDictionary<string, long> revisions)
    {
        foreach (var (path, revision) in revisions)
            if (vm.IsDocumentDirty?.Invoke(path) == true || (vm.GetBufferRevision?.Invoke(path) ?? 0L) != revision)
                throw new IOException($"Буфер редактора изменился или содержит несохранённые правки: {path}");
    }

    private GraphViewState CaptureLayout(GraphEditorWindowViewModel vm)
    {
        GraphCanvas.SyncRouteNodes();
        var state = GraphCanvas.BuildViewState();
        GraphCanvas.NormalizeUniqueTransitionKeys(state);
        foreach (var position in state.NodePositions.Where(position => position.SourcePath is not null))
            position.SourcePath = RelativePath(vm, position.SourcePath!);
        return state;
    }

    private static void UpdateSourceLines(GraphViewState state, ProjectStructureSnapshot snapshot)
    {
        var labels = snapshot.Labels.ToLookup(label => (label.FilePath, label.Name));
        foreach (var position in state.NodePositions.Where(position => position is { ConnectorKey: null, SourcePath: not null }))
        {
            var matches = labels[(position.SourcePath!, position.NodeTitle)];
            if (matches.Count() == 1)
                position.SourceLine = matches.First().Line;
        }
    }

    internal GraphTransactionResult CommitGraphSourceEdit(GraphEditorWindowViewModel vm, GraphSourceEdit edit, GraphViewState layout,
        ScriptRename[] renames, GraphViewState? previousView = null) =>
        CommitGraph(vm, edit.Baseline, edit.Projected, edit.Patches, layout, edit.BufferRevisions, renames, previousView);

    private GraphTransactionResult CommitGraph(GraphEditorWindowViewModel vm, ProjectStructureSnapshot baseline,
        ProjectStructureSnapshot projected, IReadOnlyList<ScriptPatch> patches, GraphViewState state,
        Dictionary<string, long> revisions, ScriptRename[] renames, GraphViewState? previousView = null)
    {
        if (patches.Count > 0)
            UpdateSourceLines(state, projected);
        return _transactions!.Commit(baseline, projected, patches, state, revisions, renames, () =>
        {
            if (_closed || _closeAfterSave || vm != _subscribedViewModel || !ReferenceEquals(vm.Snapshot, baseline))
                throw new IOException("Снимок проекта изменился во время подготовки операции.");
            if (patches.Count > 0)
                vm.ValidateSourceWrite();
            ValidateBuffers(vm, revisions);
        }, previousView);
    }

    private void PublishTransaction(GraphEditorWindowViewModel vm, GraphTransactionResult result)
    {
        foreach (var rename in result.Renames)
            vm.DocumentRenamed?.Invoke(Path.Combine(vm.ProjectPath!, rename.SourcePath), Path.Combine(vm.ProjectPath!, rename.TargetPath));
        if (result.Scripts.Count > 0)
            vm.ReloadSnapshot(result.Snapshot);
        try { ApplyGraph(preserveCurrentViewport: true, transactionLayout: result.Layout); }
        finally
        {
            if (result.Scripts.Count > 0)
                vm.NotifyGraphSaved(result.Scripts);
        }
    }

    private async Task ReplayGraphAsync(bool redo)
    {
        if (_saving || _openingConflict || _subscribedViewModel is not { } vm || _transactions is null)
            return;
        if (GraphCanvas.UndoRegionEdit(redo))
        {
            RefreshBookmarks();
            RefreshWalkScenarios();
            UpdateRoutesPanel();
            GraphCanvas.RebuildChildren();
            return;
        }
        if (HasPendingChanges())
            return;
        if (vm.IsPreviewingSource)
        {
            if (Locator.Current.GetService<IEditorDialogService>() is { } activeDialogs)
                await activeDialogs.ShowMessageAsync(Owner, "История графа", "Сохраните или отмените текст в редакторе кода перед применением сохранённой операции.");
            return;
        }

        _saving = true;
        try
        {
            ParkedDraft? park = null;
            if (!redo && GraphCanvas.CaptureDraftRedo() is { } restore && vm.Snapshot is { } snapshot)
            {
                var edges = _originalEdges.ToArray();
                park = new ParkedDraft(_transactions.Position, snapshot, () =>
                {
                    _originalEdges.Clear();
                    _originalEdges.UnionWith(edges);
                    restore();
                });
            }
            if (_transactions.Replay(redo, revisions => ValidateBuffers(vm, revisions), vm.ValidateSourceWrite) is not { } result)
                return;
            _parkedDraft = park ?? _parkedDraft;
            PublishTransaction(vm, result);
            if (redo && _parkedDraft is { } draft && draft.Position == _transactions.Position)
            {
                _parkedDraft = null;
                var versions = result.Snapshot.Documents.ToDictionary(document => document.Path, document => document.Hash, StringComparer.Ordinal);
                if (versions.Count == draft.Snapshot.Documents.Count && draft.Snapshot.Documents.All(document =>
                    versions.GetValueOrDefault(document.Path) == document.Hash))
                {
                    draft.Restore();
                    GraphCanvas.RebuildChildren();
                }
            }
        }
        catch (Exception error)
        {
            if (Locator.Current.GetService<IEditorDialogService>() is { } dialogs)
                await dialogs.ShowMessageAsync(Owner, redo ? "Повтор операции графа" : "Отмена операции графа", error.Message);
        }
        finally
        {
            _saving = false;
            vm.ResumeSourceRefresh();
            if (_closeAfterSave)
                CloseRequested?.Invoke();
        }
    }
}
