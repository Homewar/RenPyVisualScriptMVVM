using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using RenPyVisualScriptMVVM.Modules.Editors.Services.Interfaces;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;
using RenPyVisualScriptMVVM.Modules.GraphEditor.ViewModels;
using Splat;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Views;

public partial class GraphEditorView
{
    private const int MaxGraphClipboardBytes = 16 * 1024 * 1024;
    private byte[]? _graphClipboard;

    private async void SplitSelectedScenes(object? sender, RoutedEventArgs e)
    {
        ViewOptionsButton.Flyout?.Hide();
        var scenes = GraphCanvas.SelectedScenes();
        if (scenes.Length == 0)
        {
            StatsTextBlock.Text = "Выделите сцены для переноса в новый файл.";
            return;
        }
        await EditRegionAsync(create: true, selection: scenes);
    }

    private async void CopyGraphScenes(object? sender, RoutedEventArgs e) => await CaptureClipboardAsync(GraphCanvas.ClipboardCommand.Copy);
    private async void CutGraphScenes(object? sender, RoutedEventArgs e) => await CaptureClipboardAsync(GraphCanvas.ClipboardCommand.Cut);
    private async void DuplicateGraphScenes(object? sender, RoutedEventArgs e) => await CaptureClipboardAsync(GraphCanvas.ClipboardCommand.Duplicate);

    private async Task CaptureClipboardAsync(GraphCanvas.ClipboardCommand command, GraphFileRegion? region = null)
    {
        ViewOptionsButton.Flyout?.Hide();
        if (_saving || _subscribedViewModel is not { ProjectPath: { } root, Snapshot: { } snapshot } vm ||
            Locator.Current.GetService<IEditorDialogService>() is not { } dialogs)
            return;
        try
        {
            var selection = GraphCanvas.GetClipboardCards(region);
            var roots = selection.Where(node => node.SemanticNode?.EnclosingLabel is null).ToArray();
            if (selection.Any(node => node.SemanticNode?.EnclosingLabel is { } owner &&
                !roots.Any(rootNode => rootNode.NodeId == owner.Id)))
                throw new InvalidOperationException("Для копирования вложенного Python выделите его сцены-владельцы.");
            if (roots.Length == 0 && region is null)
                throw new InvalidOperationException("Выделите узлы или используйте меню файловой области.");
            if (region is { Missing: true } or { PendingCreate: true } ||
                roots.Any(node => node.SourceFilePath is null || node.IsLabel && node.OriginalName != node.Title))
                throw new InvalidOperationException("Сначала сохраните исходники выбранных узлов.");
            var bounds = region is not null ? GraphCanvas.RegionBounds(region) :
                roots.Select(node => node.Bounds).Aggregate((left, right) => left.Union(right));
            var byPath = snapshot.Documents.ToDictionary(document => document.Path, StringComparer.Ordinal);
            var outgoing = snapshot.Links.ToLookup(link => (link.FileName, link.Source));
            var cards = roots.Select(node =>
            {
                var path = RelativePath(vm, node.SourceFilePath!);
                var name = node.OriginalName ?? node.Title;
                var raw = GraphRpyExporter.ReadClipboardSource(snapshot, path, node.SourceStartLine, name,
                    node.IsPython ? node.NodeId : null);
                var menuPositions = GraphCanvas.Edges.Where(edge => edge.Start == node && edge.End.IsMenuConnector)
                    .Select(edge => new GraphClipboardMenu(edge.End.MenuName!, edge.End.X - bounds.X, edge.End.Y - bounds.Y,
                        edge.End.Size.Width, edge.End.Size.Height)).ToArray();
                var following = outgoing[(path, name)].FirstOrDefault(link => link.Kind == "fallthrough")?.Target;
                var pythonLinks = outgoing[(path, name)].Select(link => GraphRpyExporter.ReadClipboardPython(byPath[path], link,
                    node.SourceStartLine)).OfType<GraphClipboardPythonLink>().DistinctBy(link => link.Line).ToArray();
                return new GraphClipboardCard(node.NodeId, name, path, node.AssignedSection, node.SourceStartLine, raw,
                    node.IsPython, following, node.X - bounds.X, node.Y - bounds.Y, node.Size.Width, node.Size.Height,
                    node.Tags.ToArray(), menuPositions, pythonLinks);
            }).ToArray();
            var targets = cards.Where(card => !card.Python).Select(card => card.Name)
                .Concat(cards.SelectMany(GraphRpyExporter.ClipboardMenuNames)).ToHashSet(StringComparer.Ordinal);
            var links = cards.Where(card => !card.Python).SelectMany(card => outgoing[(card.Path, card.Name)]
                .Where(link => targets.Contains(link.Target) && GraphRpyExporter.IsClipboardReference(byPath[card.Path], link))
                .Select(link => new GraphClipboardLink(card.Id, link.Target, link.Kind, link.TransferKind))).ToArray();
            var section = region is null ? null : new GraphClipboardSection(region.Path, region.Color, region.Width, region.Height,
                region.MinimumWidth, region.MinimumHeight);
            var clip = new GraphClipboard(GraphClipboard.CurrentVersion, cards, links, section);
            if (command == GraphCanvas.ClipboardCommand.Duplicate)
            {
                var preferred = roots.Select(node => node.AssignedSection).Distinct().ToArray();
                var area = preferred.Length == 1 ? GraphCanvas.Regions.Find(item => item.SectionId == preferred[0]) : null;
                await PasteClipboardAsync(clip, bounds.BottomLeft + new Vector(0, 28), area);
                return;
            }

            var payload = JsonSerializer.SerializeToUtf8Bytes(clip);
            if (payload.Length > MaxGraphClipboardBytes)
                throw new InvalidOperationException("Выделение слишком велико для буфера графа.");
            if (command == GraphCanvas.ClipboardCommand.Cut && cards.Length > 0)
            {
                await Task.Run(() =>
                {
                    var probe = $"game/graph_clipboard_{Guid.NewGuid():N}.rpy";
                    var check = GraphRpyExporter.PlanClipboardPaste(root, snapshot, clip, probe, createFile: true,
                        cards.ToDictionary(card => card.Id, _ => Guid.NewGuid()));
                    check.Verify(snapshot, GraphTransactionHistory.ProjectScripts(snapshot, check.Patches), clip, probe);
                });
            }
            if (_closed || _saving || vm != _subscribedViewModel || vm.Snapshot != snapshot)
                return;
            _graphClipboard = payload;
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                var data = new DataObject();
                data.Set(GraphClipboard.Format, payload);
                await clipboard.SetDataObjectAsync(data);
            }
            StatsTextBlock.Text = region is null ? $"Скопировано узлов: {cards.Length}" : "Область скопирована";
            if (command == GraphCanvas.ClipboardCommand.Cut && !_closed && vm == _subscribedViewModel && vm.Snapshot == snapshot)
                await DeleteGraphNodesAsync(roots, bypass: false, clipboardCut: true, cutRegion: region);
        }
        catch (Exception error) when (error is JsonException or IOException or InvalidOperationException or ArgumentException or
            UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            await dialogs.ShowMessageAsync(Owner, "Буфер графа", error.Message);
        }
        finally
        {
            if (!_closed)
                GraphCanvas.Focus();
        }
    }

    private async void PasteGraphScenes(object? sender, RoutedEventArgs e)
    {
        ViewOptionsButton.Flyout?.Hide();
        if (_saving)
            return;
        var point = GraphCanvas.ClipboardPoint;
        var region = GraphCanvas.ClipboardRegionAt(point);
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            var data = clipboard is null ? _graphClipboard : await clipboard.GetDataAsync(GraphClipboard.Format) ?? _graphClipboard;
            var bytes = data switch { byte[] buffer => buffer, string value => Encoding.UTF8.GetBytes(value), _ => null };
            if (bytes is null)
            {
                StatsTextBlock.Text = "В буфере нет выделения графа.";
                return;
            }
            if (bytes.Length > MaxGraphClipboardBytes ||
                JsonSerializer.Deserialize<GraphClipboard>(bytes) is not { } clip || !IsClipboardValid(clip))
                throw new InvalidOperationException("Буфер графа повреждён или записан другой версией.");
            await PasteClipboardAsync(clip, point, region);
        }
        catch (Exception error) when (error is JsonException or IOException or InvalidOperationException or ArgumentException or
            UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            StatsTextBlock.Text = error.Message;
        }
    }

    private async Task PasteClipboardAsync(GraphClipboard clip, Point point, GraphFileRegion? target)
    {
        if (_saving || _subscribedViewModel is not { Snapshot: { } snapshot } vm ||
            Locator.Current.GetService<IEditorDialogService>() is not { } dialogs)
            return;
        if (clip.Section is { } section)
        {
            var frame = new Rect(point, new Size(section.Width, section.Height));
            target = CreateSection(vm, section.Path, create: false, frame);
            target.MinimumWidth = section.MinimumWidth;
            target.MinimumHeight = section.MinimumHeight;
            if (GraphCanvas.Regions.All(region => region.Path != section.Path) && Avalonia.Media.Color.TryParse(section.Color, out _))
                target.Color = section.Color;
        }
        else if (target is null)
        {
            target = await PickCardRegionAsync(vm, point, dialogs);
        }
        if (target is null || _closed || _saving || vm != _subscribedViewModel || vm.Snapshot != snapshot)
            return;
        if (target.Missing || target.PendingCreate && GraphCanvas.Regions.Contains(target))
            throw new InvalidOperationException("Сначала восстановите или сохраните файл назначения.");

        var origin = clip.Section is not null ? GraphCanvas.RegionBounds(target).TopLeft : point;
        var cards = clip.Cards.ToDictionary(card => card.Id, card => NewCard(card.X, card.Y, new Size(card.Width, card.Height)));
        var menus = clip.Cards.SelectMany(card => card.Menus.Select(menu =>
            (Card: card, Menu: menu, Node: NewCard(menu.X, menu.Y, new Size(menu.Width, menu.Height))))).ToArray();
        var positions = cards.Values.Concat(menus.Select(menu => menu.Node)).ToArray();
        if (GraphCanvas.PlanClipboardPlacement(target, positions, clip.Section is not null, out var error) is not { } placement)
            throw new InvalidOperationException(error ?? "В области нет места для копий.");
        var ids = cards.ToDictionary(pair => pair.Key, pair => pair.Value.NodeId);
        GraphRpyExporter.ClipboardPlan? plan = null;
        await RunSectionSourceOperationAsync("Вставить выделение", $"Узлов: {cards.Count}. Файл: {target.Path}.",
            (root, current) => (plan = GraphRpyExporter.PlanClipboardPaste(root, current, clip, target.Path,
                target.PendingCreate, ids)).Patches, (layout, edit) =>
            {
                EnsureTargetRegion(layout, target);
                foreach (var card in clip.Cards)
                {
                    var node = cards[card.Id];
                    var title = card.Python ? "Python" : plan!.Names[card.Id];
                    var document = edit.Projected.Documents.Single(source => source.Path == target.Path);
                    var line = card.Python ? document.Statements.Single(statement => document.GetGraphPythonId(statement) == node.NodeId).Line :
                        edit.Projected.Labels.Single(label => label.FilePath == target.Path && label.Name == title).Line;
                    AddPosition(layout, node, title, target.Path, line, card.Python ? $"python:{node.NodeId:N}" : null, card.Tags);
                }
                foreach (var (card, menu, node) in menus)
                {
                    var original = menu.Name.StartsWith('.') ? card.Name.Split('.', 2)[0] + menu.Name : menu.Name;
                    if (plan!.Targets.TryGetValue(original, out var name))
                        AddPosition(layout, node, name, null, 0, $"menu:{ids[card.Id]:N}:{name}", []);
                }
                ApplySectionGeometry(layout, placement);
                if (GraphCanvas.ActiveChapter is { } chapter && layout.Notes.Find(note => note.GroupId == chapter.GroupId) is { } saved)
                    saved.Members = [.. saved.Members, .. ids.Values];
            }, target.PendingCreate ? [target.Path] : null, verify: edit => plan!.Verify(edit.Baseline, edit.Projected, clip, target.Path),
            confirm: cards.Count > 0, afterPublish: () =>
            {
                GraphCanvas.SelectPastedCards(ids.Values.ToArray(), target);
                StatsTextBlock.Text = plan!.OpaqueCards.Length > 0
                    ? $"Вставлено узлов: {cards.Count}. Проверьте внешние вызовы Python."
                    : cards.Count == 0 ? "Область вставлена" : $"Вставлено узлов: {cards.Count}";
            }, previewNote: () => plan!.OpaqueCards.Length > 0
                ? "Непроверяемые вызовы Python сохранены в исходнике. Проверьте их цели перед запуском."
                : null);
        if (!_closed && !_closeAfterSave)
            GraphCanvas.Focus();

        Node NewCard(double x, double y, Size size) => new()
        {
            X = origin.X + x, Y = origin.Y + y, Size = size, SectionId = target.SectionId, TargetDocumentId = target.DocumentId
        };

        void AddPosition(GraphViewState layout, Node node, string title, string? path, int line, string? connector, string[] tags)
        {
            var bounds = placement.Cards[node];
            layout.NodePositions.Add(new GraphNodePosition
            {
                NodeId = node.NodeId, NodeTitle = title, SourcePath = path, SourceLine = line, ConnectorKey = connector,
                SectionId = target.SectionId, X = bounds.Center.X, Y = bounds.Center.Y, Tags = tags
            });
        }
    }

    private static bool IsClipboardValid(GraphClipboard clip)
    {
        static bool ValidSize(double width, double height) =>
            width > 0 && height > 0 && double.IsFinite(width) && double.IsFinite(height);
        return clip.Version == GraphClipboard.CurrentVersion && clip.Cards is not null && clip.Links is not null &&
            (clip.Cards.Length > 0 || clip.Section is not null) &&
            (clip.Section is null || !string.IsNullOrWhiteSpace(clip.Section.Path) && ValidSize(clip.Section.Width, clip.Section.Height) &&
                ValidSize(clip.Section.MinimumWidth, clip.Section.MinimumHeight)) &&
            clip.Cards.All(card => card is not null && card.Id != Guid.Empty && !string.IsNullOrWhiteSpace(card.Name) &&
                !string.IsNullOrWhiteSpace(card.Path) && !string.IsNullOrWhiteSpace(card.Code) &&
                double.IsFinite(card.X) && double.IsFinite(card.Y) && ValidSize(card.Width, card.Height) &&
                card.Tags is not null && card.PythonLinks is not null && card.PythonLinks.All(link => link is not null &&
                    link.Line > 1 && !string.IsNullOrWhiteSpace(link.Target) && link.Transfer is "jump" or "call") &&
                card.Menus is not null && card.Menus.All(menu => menu is not null &&
                    !string.IsNullOrWhiteSpace(menu.Name) && double.IsFinite(menu.X) && double.IsFinite(menu.Y) &&
                    ValidSize(menu.Width, menu.Height))) &&
            clip.Cards.Select(card => card.Id).Distinct().Count() == clip.Cards.Length &&
            clip.Links.All(link => link is not null && clip.Cards.Any(card => card.Id == link.Source && !card.Python) &&
                !string.IsNullOrWhiteSpace(link.Target));
    }
}
