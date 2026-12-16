using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using RenPyVisualScriptMVVM.Modules.Editors.Services;
using RenPyVisualScriptMVVM.Modules.Editors.Services.Interfaces;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;
using RenPyVisualScriptMVVM.Modules.GraphEditor.ViewModels;
using Splat;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Views;

public partial class GraphEditorView
{
    private sealed record LabelChoice(Node? Target, string? NewName = null)
    {
        public override string ToString() => Target is null ? "" : $"{Target.Title}  ·  {Path.GetFileName(Target.SourceFilePath)}";
    }

    private async Task CreateGraphCardAsync(Point point, GraphFileRegion? region, bool python, string? requestedName = null,
        StoryPortLayout.Port? connect = null, Edge? insert = null)
    {
        if (_saving || _subscribedViewModel is not { Snapshot: { } snapshot } vm ||
            Locator.Current.GetService<IEditorDialogService>() is not { } dialogs)
            return;
        try
        {
            if (region is null)
                region = await PickCardRegionAsync(vm, point, dialogs);
            if (region is null || _closed || _saving || _subscribedViewModel != vm || vm.Snapshot != snapshot)
                return;
            if (region.Missing || region.PendingCreate && GraphCanvas.Regions.Contains(region))
                throw new InvalidOperationException("Сначала восстановите или сохраните файл выбранной области.");

            var title = python ? "Python" : string.IsNullOrWhiteSpace(requestedName) ? NewLabelName(vm) : requestedName.Trim();
            var card = new Node { Title = title, X = point.X, Y = point.Y, SectionId = region.SectionId,
                TargetDocumentId = region.DocumentId };
            if (GraphCanvas.PlanNewCard(card, region, out var error) is not { } placement)
                throw new InvalidOperationException(error ?? "В области нет места для карточки.");
            var creation = new GraphRpyExporter.NewCard(region.Path, python ? null : title, region.PendingCreate,
                insert?.End.Title, python ? card.NodeId : null);
            var request = new GraphRpyExporter.NodeEdit(Card: creation);
            if (connect is { } port)
                request = WithConnection(request, vm, port, title);
            if (insert is { SourceLink: { } link })
                request = request with { Connection = new GraphRpyExporter.LinkEdit(link, title) };
            await RunNodeEditAsync(insert is null ? "Создать узел" : "Вставить метку", title, request, confirm: insert is not null,
                (layout, edit) =>
                {
                    EnsureTargetRegion(layout, region);
                    var document = edit.Projected.Documents.Single(source => source.Path == region.Path);
                    var declaration = python
                        ? document.Statements.Single(statement => document.GetGraphPythonId(statement) == card.NodeId).Line
                        : edit.Projected.Labels.Single(label => label.FilePath == region.Path && label.Name == title).Line;
                    var bounds = placement.Cards[card];
                    layout.NodePositions.Add(new GraphNodePosition
                    {
                        NodeId = card.NodeId, NodeTitle = title, SourcePath = region.Path, SourceLine = declaration,
                        SectionId = region.SectionId, ConnectorKey = python ? $"python:{card.NodeId:N}" : null,
                        X = bounds.Center.X, Y = bounds.Center.Y, SourceRevision = python ? document.Hash : null
                    });
                    ApplySectionGeometry(layout, placement);
                    if (GraphCanvas.ActiveChapter is { } chapter && layout.Notes.Find(note => note.GroupId == chapter.GroupId) is { } saved)
                        saved.Members = [.. saved.Members, card.NodeId];
                }, afterPublish: () => GraphCanvas.SelectCreatedCard(card.NodeId));
        }
        catch (Exception error) when (error is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
        {
            await dialogs.ShowMessageAsync(Owner, "Создание узла", error.Message);
        }
    }

    private async Task<GraphFileRegion?> PickCardRegionAsync(GraphEditorWindowViewModel vm, Point point, IEditorDialogService dialogs)
    {
        var choices = FileChoices(vm).Where(choice => !string.Equals(choice.Path, UnassignedFile, StringComparison.OrdinalIgnoreCase));
        var unassigned = FileChoices(vm).FirstOrDefault(choice => string.Equals(choice.Path, UnassignedFile, StringComparison.OrdinalIgnoreCase))
            ?? new FileChoice("unassigned.rpy (создать)", UnassignedFile, NewFile: true);
        var choice = await AskFileChoiceAsync("Файл нового узла",
            [unassigned, .. choices, new FileChoice("Новый файл…", NewFile: true)], UnassignedFile);
        if (choice is null)
            return null;
        var path = choice.Path ?? await ResolveChoiceAsync(dialogs, choice);
        if (path is null)
            return null;
        return GraphCanvas.Regions.Where(region => region.Path == path && !region.Hidden && !region.Missing && !region.PendingCreate)
            .MinBy(region => ((Vector)(GraphCanvas.RegionBounds(region).Center - point)).Length) ??
            CreateSection(vm, path, choice.NewFile, new Rect(point - new Vector(48, 76), new Size(360, 200)));
    }

    private string NewLabelName(GraphEditorWindowViewModel vm)
    {
        var snapshot = vm.Snapshot!;
        var used = GraphCanvas.Nodes.Where(node => node.IsLabel).Select(node => node.Title)
            .Concat(snapshot.Labels.Select(label => label.Name)).ToHashSet(StringComparer.Ordinal);
        for (var index = 1; ; index++)
        {
            var name = $"N{index}";
            if (!used.Contains(name) && snapshot.Symbols?.Find(ScriptSymbolKind.Label, name).Any() != true)
                return name;
        }
    }

    private async Task WireGraphAsync(StoryPortLayout.Port port, Node? target, Point point, GraphFileRegion? region)
    {
        if (_saving || _subscribedViewModel is not { Snapshot: { } snapshot } vm)
            return;
        if (target is null)
        {
            var choice = await ChooseLabelAsync("Цель перехода", allowCreate: true);
            if (choice is null || _closed || vm != _subscribedViewModel || snapshot != vm.Snapshot)
                return;
            if (choice.Target is null)
            {
                await CreateGraphCardAsync(point, region, python: false, requestedName: choice.NewName, connect: port);
                return;
            }
            target = choice.Target;
        }
        if (port.Edge?.End == target)
            return;
        if (!GraphCanvas.Nodes.Contains(port.Node) || !GraphCanvas.Nodes.Contains(target) || !target.IsLabel)
            return;
        if (port.IsFree && port.Node.IsGeneratedManually && port.Node.CopySource is null)
        {
            if (!GraphCanvas.Edges.Any(edge => edge.Start == port.Node))
                GraphCanvas.AddEdge(port.Node, target);
            return;
        }
        if (target.SourceFilePath is null || port.IsFree && port.Node.SourceFilePath is null)
        {
            StatsTextBlock.Text = "Сначала сохраните исходную и целевую сцены.";
            return;
        }
        var request = WithConnection(new GraphRpyExporter.NodeEdit(), vm, port, target.Title);
        await RunNodeEditAsync("Подключить переход", $"{port.Node.Title} → {target.Title}", request, confirm: false);
    }

    private static GraphRpyExporter.NodeEdit WithConnection(GraphRpyExporter.NodeEdit request, GraphEditorWindowViewModel vm,
        StoryPortLayout.Port port, string title) =>
        port.Edge?.SourceLink is { } existing ? request with { Connection = new GraphRpyExporter.LinkEdit(existing, title) } :
        port.Link is { } unconnected ? request with { Connection = new GraphRpyExporter.LinkEdit(unconnected, title) } :
        request with { Output = new GraphRpyExporter.NewOutput(DescribeLabel(vm, port.Node), title) };

    private async Task<LabelChoice?> ChooseLabelAsync(string title, bool allowCreate)
    {
        var options = GraphCanvas.Nodes.Where(node => node.IsLabel && node.SourceFilePath is not null)
            .GroupBy(node => node.Title, StringComparer.Ordinal).Where(group => group.Count() == 1)
            .Select(group => new LabelChoice(group.First())).OrderBy(item => item.Target!.Title, StringComparer.OrdinalIgnoreCase).ToArray();
        var search = new TextBox { Watermark = "Имя метки", MinWidth = 390 };
        var results = new ListBox { ItemsSource = options, Height = 220 };
        var open = new Button { Content = "Подключить", IsDefault = true, IsEnabled = false };
        var create = new Button { Content = "Создать метку", IsVisible = allowCreate };
        var cancel = new Button { Content = "Отмена", IsCancel = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, create, open } };
        var window = new Window
        {
            Title = title, SizeToContent = SizeToContent.WidthAndHeight, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel { Margin = new Thickness(18), Spacing = 8, Children = { search, results, buttons } }
        };
        search.TextChanged += (_, _) =>
        {
            var filter = (search.Text ?? "").Trim();
            results.ItemsSource = options.Where(choice => choice.ToString().Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
            results.SelectedIndex = results.ItemCount > 0 ? 0 : -1;
        };
        results.SelectionChanged += (_, _) => open.IsEnabled = results.SelectedItem is LabelChoice;
        open.Click += (_, _) => window.Close(results.SelectedItem);
        create.Click += (_, _) => window.Close(new LabelChoice(null, search.Text));
        cancel.Click += (_, _) => window.Close(null);
        window.Opened += (_, _) => search.Focus();
        results.SelectedIndex = options.Length == 0 ? -1 : 0;
        return await window.ShowDialog<LabelChoice?>(Owner);
    }

    private async Task PromptEdgeTargetAsync(Edge edge)
    {
        if (_saving || !GraphCanvas.CanEditEdgeSource(edge) || _subscribedViewModel?.Snapshot is not { } snapshot)
            return;
        var choice = await ChooseLabelAsync("Перенаправить переход", allowCreate: false);
        if (choice?.Target is { } target && target != edge.End && GraphCanvas.Edges.Contains(edge) &&
            _subscribedViewModel?.Snapshot == snapshot)
            await RunNodeEditAsync("Перенаправить переход", $"{edge.Start.Title} → {target.Title}",
                new GraphRpyExporter.NodeEdit(Connection: new GraphRpyExporter.LinkEdit(edge.SourceLink!, target.Title)), confirm: true);
    }

    private Task DetachGraphEdgeAsync(Edge edge) =>
        !GraphCanvas.CanEditEdgeSource(edge) || !GraphCanvas.Edges.Contains(edge) ? Task.CompletedTask :
        RunNodeEditAsync("Удалить переход", GraphCanvas.GetTransitionCaption(edge),
            new GraphRpyExporter.NodeEdit(Connection: new GraphRpyExporter.LinkEdit(edge.SourceLink!, null)), confirm: true);

    private async Task InsertGraphLabelAsync(Edge edge)
    {
        if (_saving || edge.SourceLink is not { Kind: "jump", IsComputedTarget: false } ||
            !GraphCanvas.CanEditEdgeSource(edge) || !GraphCanvas.Edges.Contains(edge))
            return;
        var point = new Point((edge.Start.X + edge.End.X) / 2, (edge.Start.Y + edge.End.Y) / 2);
        var section = GraphCanvas.Regions.Find(region => region.SectionId == edge.Start.AssignedSection);
        if (section is null || section.IsPositionLocked)
        {
            StatsTextBlock.Text = "Для вставки нужна доступная область исходной метки.";
            return;
        }
        await CreateGraphCardAsync(point, section, python: false, insert: edge);
    }

    private async Task DeleteGraphNodesAsync(Node[] selection, bool bypass, bool clipboardCut = false, GraphFileRegion? cutRegion = null)
    {
        if (_saving || _subscribedViewModel is not { ProjectPath: not null } vm ||
            Locator.Current.GetService<IEditorDialogService>() is not { } dialogs)
            return;
        if (selection.Any(node => !GraphCanvas.Nodes.Contains(node)))
            return;
        if (selection.Length == 0)
        {
            if (cutRegion is not null)
                await RunSectionSourceOperationAsync("Вырезать область", cutRegion.Path, (_, _) => [],
                    (layout, _) => RemoveCutRegion(layout, cutRegion));
            return;
        }
        var selectedLabels = selection.Where(node => node.IsLabel).Select(node => node.NodeId).ToHashSet();
        selection = selection.Where(node => node.SemanticNode?.EnclosingLabel is not { } owner ||
            !selectedLabels.Contains(owner.Id)).ToArray();
        var members = GraphCanvas.WithSectionChildren(selection).ToHashSet();
        members.UnionWith(GraphCanvas.Edges.Where(edge => members.Contains(edge.Start) && edge.End.IsMenuConnector)
            .Select(edge => edge.End).ToArray());
        var edges = GraphCanvas.Edges.Count(edge => members.Contains(edge.Start) || members.Contains(edge.End));
        var count = members.Count(node => !node.IsLinkConnector);
        var summary = $"Узлов: {count}. Связей: {edges}.";
        if (selection.All(node => node.IsGeneratedManually && node.SourceFilePath is null))
        {
            if (!bypass && await dialogs.ShowConfirmDialogAsync(Owner, "Удалить черновики узлов", summary, "Удалить"))
                GraphCanvas.DeleteDraftCards(selection);
            return;
        }
        if (selection.Any(node => node.SourceFilePath is null || node.IsPython && node.SemanticNode?.EnclosingLabel is not null) ||
            bypass && selection.Any(node => !node.IsLabel))
        {
            await dialogs.ShowMessageAsync(Owner, "Удалить узлы",
                "Сохраните черновики. Вложенный Python удаляется вместе со сценой или в редакторе исходника.");
            return;
        }
        var labels = selection.Where(node => node.IsLabel).Select(node => DescribeLabel(vm, node)).ToArray();
        var python = selection.Where(node => node.IsPython).Select(node => new GraphRpyExporter.PythonDeletion(
            RelativePath(vm, node.SourceFilePath!), node.SourceStartLine, node.SourceEndLine, node.NodeId)).ToArray();
        var ids = members.Select(node => node.NodeId).ToHashSet();
        var connectors = members.Select(node => node.ConnectorKey).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var names = labels.Select(label => label.Name).ToHashSet(StringComparer.Ordinal);
        bool IsRemoved(GraphWalkPoint point) => ids.Contains(point.NodeId) ||
            point.ConnectorKey is { } connector && connectors.Contains(connector);
        await RunNodeEditAsync(clipboardCut ? "Вырезать узлы" : bypass ? "Удалить с переподключением" : "Удалить узлы", summary,
            new GraphRpyExporter.NodeEdit(Delete: labels, DeletePython: python, Bypass: bypass, ClipboardCut: clipboardCut), confirm: true,
            (layout, _) =>
            {
                layout.NodePositions.RemoveAll(position => ids.Contains(position.NodeId));
                foreach (var route in layout.Routes)
                    route.NodeTitles.RemoveAll(names.Contains);
                foreach (var note in layout.Notes)
                    note.Members = (note.Members ?? []).Where(id => !ids.Contains(id)).ToArray();
                layout.WalkScenarios.RemoveAll(walk => IsRemoved(walk.Start) || walk.Steps.Any(step => IsRemoved(step.Target)));
                layout.ManualEdgeRoutes.RemoveAll(route => IsRemoved(route.Key.Source) || !bypass && IsRemoved(route.Key.Target));
                GraphCanvas.PreserveTransitionComments(layout, key => IsRemoved(key.Source) || !bypass && IsRemoved(key.Target));
                if (cutRegion is not null)
                    RemoveCutRegion(layout, cutRegion);
            });
    }

    private static void RemoveCutRegion(GraphViewState layout, GraphFileRegion source)
    {
        var saved = layout.Regions.Find(region => region.SectionId == source.SectionId);
        if (saved is null)
            return;
        if (layout.Regions.Any(region => region != saved && region.DocumentId == saved.DocumentId && !region.Hidden))
            layout.Regions.Remove(saved);
        else
            saved.Hidden = true;
    }

    private static GraphRpyExporter.SourceLabel DescribeLabel(GraphEditorWindowViewModel vm, Node node) =>
        new(RelativePath(vm, node.SourceFilePath ?? throw new InvalidOperationException("Сначала сохраните исходную метку.")),
            node.SourceStartLine, node.OriginalName ?? node.Title);

    private Task RunNodeEditAsync(string title, string summary, GraphRpyExporter.NodeEdit request,
        bool confirm, Action<GraphViewState, GraphSourceEdit>? update = null, Action? afterPublish = null)
    {
        GraphRpyExporter.NodeEditPlan? plan = null;
        return RunSectionSourceOperationAsync(title, summary, (root, snapshot) =>
            (plan = GraphRpyExporter.PlanNodeEdit(root, snapshot, request)).Patches,
            (layout, edit) =>
            {
                update?.Invoke(layout, edit);
                UpdateEditedTransitionMetadata(layout, plan!);
            }, request.Card is { CreateFile: true } card ? [card.Path] : null,
            verify: edit => plan!.Verify(edit.Projected), confirm: confirm, afterPublish: afterPublish);
    }

    private void UpdateEditedTransitionMetadata(GraphViewState layout, GraphRpyExporter.NodeEditPlan plan)
    {
        foreach (var edit in plan.Rewrites)
        {
            if (GraphCanvas.Edges.FirstOrDefault(edge => ReferenceEquals(edge.SourceLink, edit.Link)) is not { } edge)
                continue;
            var key = GraphCanvas.TransitionKey(edge);
            var durable = key with { TransitionId = null };
            var target = layout.NodePositions.Where(position => position.ConnectorKey is null && position.NodeTitle == edit.Target)
                .Take(2).ToArray();
            var updated = target is [{ } match] ? durable with { Target = new GraphWalkPoint(match.NodeId, null),
                Kind = key.Kind == "fallthrough" ? "jump" : key.Kind, Transfer = key.Kind == "fallthrough" ? "jump" : key.Transfer } : null;
            if (updated is not null && plan.Links.Count(link => link.File == edit.Link.FileName &&
                link.Source == edit.Link.Source && link.Target == edit.Target && link.Kind == updated.Kind &&
                link.Menu == edit.Link.MenuName && link.Variant == updated.Variant) != 1)
                updated = null;
            bool Matches(GraphTransitionKey candidate) => candidate == key || candidate == durable;
            if (updated is null)
                GraphCanvas.PreserveTransitionComments(layout, Matches);
            else
                foreach (var note in layout.Notes.Where(note => note.Transition is { } anchor && Matches(anchor)))
                    note.Transition = updated;
            layout.TransitionComments = layout.TransitionComments
                .Where(comment => updated is not null || !Matches(comment.Key))
                .Select(comment => Matches(comment.Key) && updated is not null ? comment with { Key = updated } : comment).ToList();
            layout.ManualEdgeRoutes = layout.ManualEdgeRoutes
                .Where(route => updated is not null || !Matches(route.Key))
                .Select(route => Matches(route.Key) && updated is not null ? route with { Key = updated } : route).ToList();
        }
    }

    private void ShowGraphTransitionProperties(Edge edge)
    {
        SetGraphSidebarVisible(routes: false, visible: true);
        OpenRightPane("properties");
        UpdateTransitionInspector();
    }

    private async void RetargetInspectedEdge(object? sender, RoutedEventArgs e)
    {
        if (GraphCanvas.SelectedEdge is { } edge)
            await PromptEdgeTargetAsync(edge);
    }

    private async void DetachInspectedEdge(object? sender, RoutedEventArgs e)
    {
        if (GraphCanvas.SelectedEdge is { } edge)
            await DetachGraphEdgeAsync(edge);
    }
}
