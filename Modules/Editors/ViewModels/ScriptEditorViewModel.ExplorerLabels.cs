using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using RenPyVisualScriptMVVM.Modules.Editors.Models;
using RenPyVisualScriptMVVM.Modules.Editors.Services;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

namespace RenPyVisualScriptMVVM.Modules.Editors.ViewModels;

public sealed partial class ScriptEditorViewModel
{
    public async Task ChangeExplorerLabelAsync(string path, LabelOutlineItem? label, string? name,
        Func<IReadOnlyList<ScriptPatch>, Task<bool>> confirm)
    {
        var root = ProjectPath ?? throw new InvalidOperationException("Open a project first.");
        var relative = Path.GetRelativePath(root, Path.GetFullPath(path, root)).Replace('\\', '/');
        var (snapshot, patches) = await Task.Run(() =>
        {
            var baseline = _fallbackStructureReader.Read(root);
            if (label is not null && !baseline.Labels.Any(candidate =>
                candidate.FilePath == relative && candidate.Name == label.Name && candidate.Line == label.Line))
                throw new IOException("This declaration changed on disk. Refresh the project and try again.");
            GraphExportNode[] nodes = name is null ? [] :
                [new GraphExportNode(name, label?.Name, label is null ? null : relative, label?.Line ?? 0, relative)];
            LabelDeletion[] deletions = label is not null && name is null ?
                [new LabelDeletion(relative, label.Line, label.Name)] : [];
            return (baseline, GraphRpyExporter.Plan(root, baseline, nodes, [], deletions));
        });
        if (patches.Count == 0 || !await confirm(patches))
            return;
        if (ProjectPath != root)
            throw new IOException("The active project changed.");
        if (StoryTextEditorVm.IsDocumentModified || StoryTextEditorVm.HasPendingSourceDraft || StoryTextEditorVm.IsSavingScene ||
            _activeGraphViewModel?.HasPendingGraphChanges?.Invoke() == true)
            throw new IOException("Save pending changes in the story editor or the graph before changing a label.");
        foreach (var patch in patches)
            VerifyExplorerMutation(Path.Combine(root, patch.Path));
        await Task.Run(() => GraphRpyExporter.Apply(root, patches, snapshot));
        OnGraphSaved(patches.Select(patch => patch.Path).ToArray());
        await RefreshOpenGraphFromProjectAsync(patches.Select(patch => patch.Path));
        if (name is not null)
        {
            var updated = await Task.Run(() => _fallbackStructureReader.Read(root));
            if (updated.Labels.FirstOrDefault(item => item.FilePath == relative && item.Name == name) is { } declaration)
                NavigateToFile(declaration.FilePath, declaration.Line);
        }
    }
}
