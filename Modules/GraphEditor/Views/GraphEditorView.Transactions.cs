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
    private sealed record ParkedDraft(int Position, ProjectStructureSnapshot Snapshot, string[] Titles, Func<int, Action> Prepare);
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
        ScriptRename[] renames, GraphViewState? previousView = null, string? title = null) =>
        CommitGraph(vm, edit.Baseline, edit.Projected, edit.Patches, layout, edit.BufferRevisions, renames, previousView, title);

    private GraphTransactionResult CommitGraph(GraphEditorWindowViewModel vm, ProjectStructureSnapshot baseline,
        ProjectStructureSnapshot projected, IReadOnlyList<ScriptPatch> patches, GraphViewState state,
        Dictionary<string, long> revisions, ScriptRename[] renames, GraphViewState? previousView = null,
        string? title = null, bool recordHistory = true)
    {
        if (patches.Count > 0)
            UpdateSourceLines(state, projected);
        var drafts = GraphCanvas.DraftTitles.Take(GraphCanvas.DraftPosition).ToArray();
        title ??= patches.Count > 0 ? "Сохранить правки сценария" :
            drafts.Length > 1 ? $"Сохранить правки графа ({drafts.Length})" :
            drafts.FirstOrDefault() ?? "Сохранить компоновку";
        var result = _transactions!.Commit(baseline, projected, patches, state, revisions, renames, () =>
        {
            if (_closed || _closeAfterSave || vm != _subscribedViewModel || !ReferenceEquals(vm.Snapshot, baseline))
                throw new IOException("Снимок проекта изменился во время подготовки операции.");
            if (patches.Count > 0)
                vm.ValidateSourceWrite();
            ValidateBuffers(vm, revisions);
        }, previousView, title, recordHistory);
        if (result.Recorded && recordHistory)
            _parkedDraft = null;
        return result;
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

    private int HistoryPosition => (_transactions?.Position ?? 0) + GraphCanvas.DraftPosition;

    private Task ReplayGraphAsync(bool redo) => ReplayGraphToAsync(HistoryPosition + (redo ? 1 : -1));

    private async Task ReplayGraphToAsync(int target)
    {
        if (_saving || _openingConflict || GraphCanvas.IsGeometryGesture ||
            _subscribedViewModel is not { } vm || _transactions is not { } history ||
            target < 0 || target > HistoryTitles().Length || target == HistoryPosition)
            return;

        _saving = true;
        RefreshHistoryPanel();
        try
        {
            var savedCount = history.Titles.Count();
            if (_parkedDraft is null && history.Position == savedCount && target >= savedCount)
            {
                GraphCanvas.CaptureDraftReplay()(target - history.Position)();
                return;
            }

            var diskTarget = Math.Min(target, savedCount);
            if (vm.IsPreviewingSource)
                throw new IOException("Сохраните или отмените правки в редакторе кода перед переходом по истории.");
            if (!GraphCanvas.HasDraftUndo && HasPendingChanges())
                throw new IOException("Сохраните или отмените неподтверждённые правки графа перед переходом по истории.");

            var park = _parkedDraft;
            if (GraphCanvas.DraftTitles is { Length: > 0 } titles && vm.Snapshot is { } snapshot)
            {
                var prepare = GraphCanvas.CaptureDraftReplay();
                _ = prepare(0);
                var edges = _originalEdges.ToArray();
                park = new ParkedDraft(history.Position, snapshot, titles, draftTarget =>
                {
                    var restore = prepare(draftTarget);
                    return () =>
                    {
                        _originalEdges.Clear();
                        _originalEdges.UnionWith(edges);
                        restore();
                    };
                });
            }

            Action? restoreDraft = null;
            var resumeDraft = park is not null && diskTarget == park.Position;
            if (resumeDraft)
                restoreDraft = park!.Prepare(target - diskTarget);
            var result = history.ReplayTo(diskTarget, revisions => ValidateBuffers(vm, revisions), vm.ValidateSourceWrite, snapshot =>
            {
                if (!resumeDraft)
                    return;
                var versions = snapshot.Documents.ToDictionary(document => document.Path, document => document.Hash, StringComparer.Ordinal);
                if (versions.Count != park!.Snapshot.Documents.Count ||
                    park.Snapshot.Documents.Any(document => versions.GetValueOrDefault(document.Path) != document.Hash))
                    throw new IOException("Исходники изменились и черновые шаги истории больше не соответствуют графу.");
            });
            _parkedDraft = resumeDraft ? null : park;
            result.Layout.ChapterNavigation = GraphCanvas.CaptureChapterNavigation();
            PublishTransaction(vm, result);
            restoreDraft?.Invoke();
        }
        catch (Exception error)
        {
            if (Locator.Current.GetService<IEditorDialogService>() is { } dialogs)
                await dialogs.ShowMessageAsync(Owner, "История графа", error.Message);
            else
                StatsTextBlock.Text = error.Message;
        }
        finally
        {
            _saving = false;
            RefreshHistoryPanel();
            vm.ResumeSourceRefresh();
            if (_closeAfterSave)
                CloseRequested?.Invoke();
        }
    }
}
