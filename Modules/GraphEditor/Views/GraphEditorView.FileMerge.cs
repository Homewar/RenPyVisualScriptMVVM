using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using RenPyVisualScriptMVVM.Modules.Editors.Services.Interfaces;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;
using Splat;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Views;

public partial class GraphEditorView
{
    private async Task MergeGraphFilesAsync(GraphFileRegion source, GraphFileRegion target)
    {
        if (_saving || _subscribedViewModel is null)
            return;
        if (source.DocumentId == target.DocumentId)
        {
            GraphCanvas.ApplySectionPlacement(target,
                GraphCanvas.Nodes.Where(node => node.AssignedSection == source.SectionId).ToArray(), source);
            return;
        }
        await TransferFileAndRemoveAsync(source, target, "Объединить файлы");
    }

    private async Task DeletePhysicalFileAsync(GraphFileRegion source)
    {
        if (_saving || _subscribedViewModel is not { Snapshot: { } snapshot } vm ||
            Locator.Current.GetService<IEditorDialogService>() is not { } dialogs)
            return;
        try
        {
            var choices = FileChoices(vm, source.Path);
            if (!source.Path.Equals(UnassignedFile, StringComparison.OrdinalIgnoreCase) &&
                !choices.Any(choice => string.Equals(choice.Path, UnassignedFile, StringComparison.OrdinalIgnoreCase)) &&
                !snapshot.Documents.Any(document => document.Path.Equals(UnassignedFile, StringComparison.OrdinalIgnoreCase)))
                choices = [new FileChoice("Перенести в unassigned.rpy (создать)", UnassignedFile, NewFile: true), .. choices];
            choices = [.. choices, new FileChoice("Перенести в новый файл…", NewFile: true), new FileChoice("Удалить узлы вместе с файлом")];
            var choice = await AskFileChoiceAsync($"Удаление {source.Path}", choices, UnassignedFile);
            if (choice is null || _closed || _subscribedViewModel != vm || !GraphCanvas.Regions.Contains(source))
                return;
            if (choice is { Path: null, NewFile: false })
            {
                var members = FileMembers(source);
                var ids = members.Select(node => node.NodeId).ToHashSet();
                var labelNames = members.Where(node => node.IsLabel).Select(node => node.Title).ToHashSet(StringComparer.Ordinal);
                var summary = FileRemovalSummary(source, members) + Environment.NewLine +
                    "Файл и все его области будут удалены вместе с узлами.";
                await RunSectionSourceOperationAsync("Удалить физический файл", summary,
                    (_, snapshot) => GraphRpyExporter.PlanDeleteFile(snapshot, source.Path),
                    (layout, _) =>
                    {
                        layout.Regions.RemoveAll(region => region.DocumentId == source.DocumentId);
                        layout.NodePositions.RemoveAll(position => ids.Contains(position.NodeId));
                        layout.TransitionComments.RemoveAll(comment => ids.Contains(comment.Key.Source.NodeId) || ids.Contains(comment.Key.Target.NodeId));
                        layout.ManualEdgeRoutes.RemoveAll(route => ids.Contains(route.Key.Source.NodeId) || ids.Contains(route.Key.Target.NodeId));
                        layout.WalkScenarios.RemoveAll(walk => ids.Contains(walk.Start.NodeId) || walk.Steps.Any(step => ids.Contains(step.Target.NodeId)));
                        foreach (var route in layout.Routes)
                            route.NodeTitles.RemoveAll(labelNames.Contains);
                    }, deletedNodesPath: source.Path);
                return;
            }

            var path = choice.Path ?? await ResolveChoiceAsync(dialogs, choice);
            if (path is null)
                return;
            if (path.Equals(source.Path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Выберите другой файл назначения.");
            var target = GraphCanvas.Regions.FirstOrDefault(region => region.Path == path &&
                !region.Hidden && !region.PendingCreate && !region.Missing) ?? CreateSection(vm, path, choice.NewFile);
            await TransferFileAndRemoveAsync(source, target, "Удалить физический файл");
        }
        catch (Exception error) when (error is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
        {
            await dialogs.ShowMessageAsync(Owner, "Удалить физический файл", error.Message);
        }
    }

    private Node[] FileMembers(GraphFileRegion source) => GraphCanvas.WithSectionChildren(GraphCanvas.Nodes
        .Where(node => !node.IsLinkConnector && node.SourceDocumentId == source.DocumentId));

    private string FileRemovalSummary(GraphFileRegion source, Node[] members)
    {
        var set = members.ToHashSet();
        var external = GraphCanvas.Edges.Count(edge => set.Contains(edge.Start) != set.Contains(edge.End));
        var sections = GraphCanvas.Regions.Count(section => section.DocumentId == source.DocumentId);
        return $"{source.Path}. Областей: {sections}. Узлов: {members.Count(node => !node.IsLinkConnector)}. Внешних связей: {external}." +
            Environment.NewLine + "В файле могут быть комментарии и конструкции, которые граф не показывает. Проверьте текст правок.";
    }

    private async Task TransferFileAndRemoveAsync(GraphFileRegion source, GraphFileRegion target, string title)
    {
        var members = FileMembers(source);
        var removed = GraphCanvas.Regions.Where(region => region.DocumentId == source.DocumentId).ToHashSet();
        if (GraphCanvas.PlanSectionPlacement(target, members, removed, out var error) is not { } plan)
        {
            StatsTextBlock.Text = error;
            return;
        }

        var summary = FileRemovalSummary(source, members) + Environment.NewLine +
            $"Содержимое будет добавлено в конец {target.Path}. Исходный файл и его области будут удалены.";
        await RunSectionSourceOperationAsync(title, summary,
            (root, snapshot) => GraphRpyExporter.PlanMerge(root, snapshot, source.Path, target.Path, target.PendingCreate),
            (layout, edit) =>
            {
                layout.Regions.RemoveAll(region => region.DocumentId == source.DocumentId);
                EnsureTargetRegion(layout, target);
                MovePositions(layout, edit, members, target);
                ApplySectionGeometry(layout, plan);
            }, target.PendingCreate ? [target.Path] : null);
    }
}
