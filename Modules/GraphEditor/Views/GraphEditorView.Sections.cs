using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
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
    private const string UnassignedFile = "game/unassigned.rpy";

    private sealed record FileChoice(string Caption, string? Path = null, bool NewFile = false)
    {
        public override string ToString() => Caption;
    }

    private void ToggleSectionTool(object? sender, RoutedEventArgs e)
    {
        ViewOptionsButton.Flyout?.Hide();
        GraphCanvas.SectionTool = DrawSectionToggle.IsChecked == true;
        if (GraphCanvas.SectionTool)
            StatsTextBlock.Text = "Протяните рамку файловой области на холсте.";
        GraphCanvas.Focus();
    }

    private async Task CreateDrawnSectionAsync(Rect bounds)
    {
        if (_saving || _subscribedViewModel is not { } vm)
            return;
        var choices = FileChoices(vm).Append(new FileChoice("Новый файл…", NewFile: true)).ToArray();
        if (await AskFileChoiceAsync("Нарисованная область", choices) is { } choice)
            await EditRegionAsync(choice.NewFile, bounds, [], choice.Path);
    }

    private async Task EditRegionAsync(bool create, Rect? bounds = null, Node[]? selection = null, string? chosenPath = null)
    {
        ViewOptionsButton.Flyout?.Hide();
        if (_saving || _subscribedViewModel is not { ProjectPath: not null } vm ||
            Locator.Current.GetService<IEditorDialogService>() is not { } dialogs)
            return;
        selection ??= [];
        try
        {
            var preferred = selection.Select(node => node.TargetDocumentId ?? node.SourceDocumentId).Distinct().ToArray();
            var preferredPath = preferred.Length == 1
                ? GraphCanvas.Regions.FirstOrDefault(region => region.DocumentId == preferred[0])?.Path : null;
            var path = chosenPath;
            if (path is null && create)
            {
                var input = await dialogs.ShowTextInputDialogAsync(Owner, "Создать файловую область",
                    "Имя .rpy или путь внутри game/.", "game/");
                if (input is null)
                    return;
                path = ScriptDocument.GetNewRegionPath(input);
            }
            if (path is null)
                path = (await AskFileChoiceAsync("Добавить область существующего файла", FileChoices(vm), preferredPath))?.Path;
            if (path is null || _saving || _closed || _subscribedViewModel != vm || selection.Any(node => !GraphCanvas.Nodes.Contains(node)))
                return;
            if (!create && bounds is null && selection.Length == 0 &&
                GraphCanvas.Regions.FirstOrDefault(region => region.Path == path && region.Hidden && !region.Missing) is { } hidden)
            {
                GraphCanvas.ShowHiddenSection(hidden);
                GraphCanvas.FocusWorldPoint(GraphCanvas.RegionBounds(hidden).Center);
                return;
            }
            var target = CreateSection(vm, path, create, bounds);
            if (selection.Length > 0)
                await MoveSectionNodesAsync(selection, target);
            else if (GraphCanvas.ApplySectionPlacement(target, []))
                GraphCanvas.FocusWorldPoint(GraphCanvas.RegionBounds(target).Center);
        }
        catch (Exception error) when (error is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
        {
            await dialogs.ShowMessageAsync(Owner, "Файловая область", error.Message);
        }
    }

    private GraphFileRegion CreateSection(GraphEditorWindowViewModel vm, string path, bool create, Rect? bounds = null)
    {
        var full = ScriptDocument.ResolvePath(vm.ProjectPath!, path);
        var existing = GraphCanvas.Regions.FirstOrDefault(region => region.Path == path);
        var document = vm.Snapshot?.Documents.FirstOrDefault(item => item.Path == path && item.IsStoryFile);
        if (create && (File.Exists(full) || Directory.Exists(full) || File.Exists(Path.ChangeExtension(full, ".rpyc")) ||
            GraphCanvas.Regions.Any(region => region.Path.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(region.PendingRenameTo, path, StringComparison.OrdinalIgnoreCase))))
            throw new IOException($"Путь уже занят: {path}");
        if (!create && (document is null || existing?.Missing == true))
            throw new IOException($"Файл отсутствует или ещё не прочитан: {path}");
        var frame = bounds ?? new Rect(GraphCanvas.Regions.Where(region => !region.Hidden)
            .Select(region => region.X + region.Width).DefaultIfEmpty(0).Max() + 80, 0, 360, 200);
        var target = new GraphFileRegion
        {
            Path = path, Color = existing?.Color ?? "#78ADEC", PendingCreate = create,
            X = frame.X, Y = frame.Y, Width = frame.Width, Height = frame.Height
        };
        if (!create)
            target.DocumentId = existing?.DocumentId ?? StoryGraphModel.StableId(Guid.Empty, "file:" + path);
        return target;
    }

    private FileChoice[] FileChoices(GraphEditorWindowViewModel vm, string? excluded = null) =>
        (vm.Snapshot?.Documents ?? []).Where(doc => doc.IsStoryFile &&
            !doc.Path.Equals(excluded, StringComparison.OrdinalIgnoreCase) &&
            !GraphCanvas.Regions.Any(region => region.Path == doc.Path && region.Missing))
            .OrderBy(doc => doc.Path, StringComparer.OrdinalIgnoreCase).Select(doc => new FileChoice(doc.Path, doc.Path)).ToArray();

    private async Task<FileChoice?> AskFileChoiceAsync(string title, FileChoice[] choices, string? preferred = null)
    {
        if (choices.Length == 0)
        {
            StatsTextBlock.Text = "Нет доступных файлов сценария.";
            return null;
        }
        var selector = new ComboBox
        {
            ItemsSource = choices, SelectedItem = choices.FirstOrDefault(choice =>
                string.Equals(choice.Path, preferred, StringComparison.OrdinalIgnoreCase)) ?? choices[0],
            HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 350, MaxWidth = 700
        };
        var ok = new Button { Content = "Продолжить", IsDefault = true };
        var cancel = new Button { Content = "Отмена", IsCancel = true };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8, Children = { cancel, ok }
        };
        var window = new Window
        {
            Title = title, SizeToContent = SizeToContent.WidthAndHeight, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel { Margin = new Thickness(18), Spacing = 12, Children = { selector, buttons } }
        };
        ok.Click += (_, _) => window.Close(selector.SelectedItem);
        cancel.Click += (_, _) => window.Close(null);
        return await window.ShowDialog<FileChoice?>(Owner);
    }

    private async Task MoveSectionNodesAsync(Node[] selection, GraphFileRegion target, GraphCanvas.GeometryPlan? plan = null)
    {
        if (_saving || _subscribedViewModel is not { } vm || selection.Length == 0 || target.Missing ||
            selection.Any(node => !GraphCanvas.Nodes.Contains(node)))
            return;
        var members = GraphCanvas.WithSectionChildren(selection);
        var crossFile = members.Where(node => !node.IsLinkConnector && node.SourceFilePath is not null &&
            node.SourceDocumentId != target.DocumentId).ToArray();
        if (crossFile.Length == 0)
        {
            GraphCanvas.ApplySectionPlacement(target, members, plan: plan);
            return;
        }
        if (members.Any(node => node.IsLabel && node.SourceFilePath is null) ||
            !TryDescribeMoves(vm, crossFile, target.Path, out var moves))
        {
            StatsTextBlock.Text = "Перенос между файлами требует целых сохранённых label. Выделите владельца фрагмента Python.";
            return;
        }
        if (target.PendingCreate && GraphCanvas.Regions.Contains(target))
        {
            StatsTextBlock.Text = "Сохраните новый файл графа перед переносом в него.";
            return;
        }
        string? error = null;
        plan ??= GraphCanvas.PlanSectionPlacement(target, members, null, out error);
        if (plan is null)
        {
            StatsTextBlock.Text = error;
            return;
        }
        string[] newPaths = target.PendingCreate ? [target.Path] : [];
        await RunSectionSourceOperationAsync("Переместить узлы",
            $"Будут перенесены {moves.Length} label в {target.Path}.",
            (root, snapshot) => GraphRpyExporter.Plan(root, snapshot, moves, newPaths),
            (layout, edit) =>
            {
                EnsureTargetRegion(layout, target);
                MovePositions(layout, edit, members, target);
                ApplySectionGeometry(layout, plan);
            }, newPaths);
    }

    private static bool TryDescribeMoves(GraphEditorWindowViewModel vm, Node[] nodes, string path, out GraphExportNode[] moves)
    {
        var labels = nodes.Where(node => node.IsLabel).ToArray();
        var owners = labels.Select(node => node.NodeId).ToHashSet();
        moves = labels.Where(node => node.SourceFilePath is not null && node.OriginalName == node.Title)
            .Select(node => new GraphExportNode(node.Title, node.OriginalName, RelativePath(vm, node.SourceFilePath!),
                node.SourceStartLine, path)).OrderBy(node => node.SourcePath?.Replace('/', '\0'), StringComparer.Ordinal)
            .ThenBy(node => node.SourceLine).ToArray();
        return labels.Length == moves.Length && moves.Length > 0 &&
            nodes.All(node => node.IsLabel || node.SemanticNode?.EnclosingLabel is { } owner && owners.Contains(owner.Id));
    }

    private async Task ChangeSectionFileAsync(GraphFileRegion source)
    {
        if (_saving || _subscribedViewModel is not { } vm || Locator.Current.GetService<IEditorDialogService>() is not { } dialogs)
            return;
        var choice = await AskFileChoiceAsync("Сменить файл области",
            FileChoices(vm, source.Path).Append(new FileChoice("Новый файл…", NewFile: true)).ToArray());
        if (choice is null || _closed || _subscribedViewModel != vm || !GraphCanvas.Regions.Contains(source))
            return;
        try
        {
            var path = await ResolveChoiceAsync(dialogs, choice);
            if (path is null)
                return;
            var target = CreateSection(vm, path, choice.NewFile, GraphCanvas.RegionBounds(source));
            target.SectionId = source.SectionId;
            (target.MinimumWidth, target.MinimumHeight, target.IsPositionLocked) =
                (source.MinimumWidth, source.MinimumHeight, source.IsPositionLocked);
            var members = GraphCanvas.Nodes.Where(node => node.AssignedSection == source.SectionId).ToArray();
            if (source.PendingCreate && members.All(node => node.SourceFilePath is null || node.IsLinkConnector) ||
                members.Length == 0 && !choice.NewFile)
            {
                GraphCanvas.RebindDraftSection(source, target, members);
                return;
            }
            var cross = members.Where(node => !node.IsLinkConnector).ToArray();
            GraphExportNode[] moves = [];
            if (cross.Length > 0 && !TryDescribeMoves(vm, cross, path, out moves))
                throw new InvalidOperationException("Сменить файл можно для целых сохранённых label вместе с их фрагментами.");
            string[] newPaths = choice.NewFile ? [path] : [];
            await RunSectionSourceOperationAsync("Сменить файл области", $"Область будет связана с {path}.",
                (root, snapshot) => GraphRpyExporter.Plan(root, snapshot, moves, newPaths),
                (layout, edit) =>
                {
                    layout.Regions.RemoveAll(item => item.SectionId == source.SectionId);
                    EnsureTargetRegion(layout, target);
                    MovePositions(layout, edit, members, target);
                }, newPaths);
        }
        catch (Exception error) when (error is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
        {
            await dialogs.ShowMessageAsync(Owner, "Сменить файл области", error.Message);
        }
    }

    private async Task RenameRegionAsync(GraphFileRegion region)
    {
        if (_saving || _subscribedViewModel is not { ProjectPath: not null } vm ||
            Locator.Current.GetService<IEditorDialogService>() is not { } dialogs)
            return;
        var value = await dialogs.ShowTextInputDialogAsync(Owner, "Переименовать файл",
            "Новый путь внутри game/.", region.Path);
        if (value is null || _closed || _subscribedViewModel != vm || !GraphCanvas.Regions.Contains(region))
            return;
        try
        {
            var path = ScriptDocument.GetNewRegionPath(value);
            if (path == region.Path)
                return;
            CreateSection(vm, path, create: true);
            ScriptRename[] renames = [new(region.Path, path)];
            await RunSectionSourceOperationAsync("Переименовать файл", $"{region.Path} → {path}.",
                (project, snapshot) => GraphRpyExporter.Plan(project, snapshot, [], [], renames: renames),
                (layout, edit) =>
                {
                    foreach (var section in layout.Regions.Where(section => section.DocumentId == region.DocumentId))
                        section.Path = path;
                    var revision = edit.Projected.Documents.Single(document => document.Path == path).Hash;
                    foreach (var position in layout.NodePositions.Where(position => position.SourcePath == region.Path))
                    {
                        position.SourcePath = path;
                        if (position.SourceFingerprint is not null)
                            position.SourceRevision = revision;
                    }
                }, [path], renames: renames);
        }
        catch (Exception error) when (error is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
        {
            await dialogs.ShowMessageAsync(Owner, "Переименовать файл", error.Message);
        }
    }

    private async Task<string?> ResolveChoiceAsync(IEditorDialogService dialogs, FileChoice choice)
    {
        if (!choice.NewFile)
            return choice.Path;
        var input = await dialogs.ShowTextInputDialogAsync(Owner, "Новый файл", "Имя .rpy или путь внутри game/.", "game/");
        return input is null ? null : ScriptDocument.GetNewRegionPath(input);
    }

    private static GraphFileRegion EnsureTargetRegion(GraphViewState layout, GraphFileRegion target)
    {
        if (layout.Regions.Find(region => region.SectionId == target.SectionId) is { } existing)
            return existing;
        var added = target.Copy();
        added.PendingCreate = false;
        layout.Regions.Add(added);
        return added;
    }

    private static void ApplySectionGeometry(GraphViewState layout, GraphCanvas.GeometryPlan plan)
    {
        var positions = layout.NodePositions.ToDictionary(item => item.NodeId);
        foreach (var (node, bounds) in plan.Cards)
            if (positions.TryGetValue(node.NodeId, out var position))
                (position.X, position.Y) = (bounds.Center.X, bounds.Center.Y);
        foreach (var (region, bounds) in plan.Sections)
        {
            var saved = layout.Regions.First(item => item.SectionId == region.SectionId);
            GraphCanvas.SetRegionBounds(saved, bounds);
        }
    }

    private static void MovePositions(GraphViewState layout, GraphSourceEdit edit,
        IReadOnlyCollection<Node> moved, GraphFileRegion target)
    {
        var members = moved.ToDictionary(node => node.NodeId);
        var newLabels = edit.Projected.Labels.Where(label => label.FilePath == target.Path).ToLookup(label => label.Name);
        var document = edit.Projected.Documents.Single(item => item.Path == target.Path);
        foreach (var position in layout.NodePositions)
        {
            if (!members.TryGetValue(position.NodeId, out var node))
                continue;
            position.SectionId = target.SectionId;
            if (node.IsLinkConnector || position.SourcePath == target.Path)
                continue;
            position.SourcePath = target.Path;
            if (node.SemanticNode?.EnclosingLabel is not { Label: { } owner })
                continue;
            if (newLabels[owner.Name].SingleOrDefault() is not { } projected)
                throw new InvalidOperationException($"Не удалось сопоставить фрагмент Python метки {owner.Name}.");
            position.SourceLine += projected.Line - owner.Line;
            position.SourceRevision = document.Hash;
        }
    }

    private void KeepRetainedPythonPositions(GraphViewState layout, GraphSourceEdit edit)
    {
        var affected = edit.Patches.Where(patch => !patch.Delete).Select(patch => patch.Path).ToHashSet(StringComparer.Ordinal);
        var nodes = GraphCanvas.Nodes.Where(node => node.IsPython).ToDictionary(node => node.NodeId);
        var documents = edit.Projected.Documents.ToDictionary(document => document.Path, StringComparer.Ordinal);
        var labels = edit.Projected.Labels.ToLookup(label => (label.FilePath, label.Name));
        foreach (var position in layout.NodePositions)
        {
            if (position.SourcePath is not { } path || !affected.Contains(path) || !nodes.TryGetValue(position.NodeId, out var node) ||
                node.SemanticNode is not { EnclosingLabel.Label: { } owner } fragment || fragment.Source.File.Path != path)
                continue;
            var matches = labels[(path, owner.Name)].Take(2).ToArray();
            if (matches.Length != 1)
                continue;
            position.SourceLine += matches[0].Line - owner.Line;
            position.SourceRevision = documents[path].Hash;
        }
    }

    private async Task RunSectionSourceOperationAsync(string title, string summary,
        Func<string, Editors.Models.ProjectStructureSnapshot, IReadOnlyList<ScriptPatch>> prepare,
        Action<GraphViewState, GraphSourceEdit> update, string[]? newPaths = null, string? deletedNodesPath = null,
        ScriptRename[]? renames = null, Action<GraphSourceEdit>? verify = null, bool confirm = true, Action? afterPublish = null,
        Func<string?>? previewNote = null)
    {
        if (_saving || _openingConflict || _subscribedViewModel is not { } vm || _transactions is null ||
            Locator.Current.GetService<IEditorDialogService>() is not { } dialogs)
            return;
        if (HasPendingChanges())
        {
            await dialogs.ShowMessageAsync(Owner, title, "Сначала сохраните или отмените правки сценария в графе.");
            return;
        }

        _saving = true;
        GraphCanvas.IsEnabled = false;
        try
        {
            var before = CaptureLayout(vm);
            var after = CaptureLayout(vm);
            var edit = await PrepareGraphSourceEditAsync(vm, prepare, newPaths);
            GraphRpyExporter.ValidateCompiledRemovals(vm.ProjectPath!, edit.Patches);
            if (verify is null)
                GraphRpyExporter.VerifyFileTransitions(edit.Baseline, edit.Projected, deletedNodesPath);
            else
                verify(edit);
            update(after, edit);
            KeepRetainedPythonPositions(after, edit);
            var note = previewNote?.Invoke();
            var preview = summary + (note is null ? "" : Environment.NewLine + note) + Environment.NewLine + Environment.NewLine +
                string.Join(Environment.NewLine + Environment.NewLine, edit.Patches.Select(DescribePatch));
            if (confirm && !await dialogs.ShowConfirmDialogAsync(Owner, title, preview, "Применить") || _closed || _closeAfterSave)
                return;
            PublishTransaction(vm, CommitGraphSourceEdit(vm, edit, after, renames ?? [], before, title));
            afterPublish?.Invoke();
        }
        catch (Exception error)
        {
            var message = deletedNodesPath is null ? error.Message : summary + Environment.NewLine + Environment.NewLine + error.Message;
            await dialogs.ShowMessageAsync(Owner, title, message);
        }
        finally
        {
            _saving = false;
            GraphCanvas.IsEnabled = true;
            vm.ResumeSourceRefresh();
            if (_closeAfterSave)
                CloseRequested?.Invoke();
        }
    }

    private void RevealSectionFile(GraphFileRegion region)
    {
        if (_subscribedViewModel?.ProjectPath is not { } root)
            return;
        try
        {
            var path = ScriptDocument.ResolvePath(root, region.Path);
            if (!File.Exists(path))
                throw new FileNotFoundException($"Файл отсутствует: {region.Path}");
            var explorer = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            explorer.ArgumentList.Add("/select," + path);
            using var process = Process.Start(explorer);
        }
        catch (Exception error)
        {
            StatsTextBlock.Text = error.Message;
        }
    }

    private async Task ResizeSectionAsync(GraphFileRegion region)
    {
        if (_saving || Locator.Current.GetService<IEditorDialogService>() is not { } dialogs)
            return;
        var input = await dialogs.ShowTextInputDialogAsync(Owner, "Размер области",
            "Ширина и высота в единицах графа через пробел (минимум 250 × 150).",
            FormattableString.Invariant($"{Math.Round(region.Width)} {Math.Round(region.Height)}"));
        if (input is null || !GraphCanvas.Regions.Contains(region))
            return;
        var size = input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (size.Length != 2 || !double.TryParse(size[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var width) ||
            !double.TryParse(size[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var height) ||
            !double.IsFinite(width) || !double.IsFinite(height) ||
            width < StoryGeometry.MinimumWidth || height < StoryGeometry.MinimumHeight)
        {
            await dialogs.ShowMessageAsync(Owner, "Размер области", "Введите допустимые ширину и высоту.");
            return;
        }
        GraphCanvas.ResizeFileRegion(region, new Size(width, height));
    }

    private void LoadSectionFolding(string? root)
    {
        GraphCanvas.LoadFoldedSections([]);
        if (root is null)
            return;
        try { GraphCanvas.LoadFoldedSections(GraphViewStateStore.ReadFoldedSections(root)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            StatsTextBlock.Text = error.Message;
        }
    }

    private void SaveSectionFolding(GraphFileRegion region, bool folded)
    {
        if (_subscribedViewModel?.ProjectPath is not { } root)
            return;
        try { GraphViewStateStore.SetSectionFolded(root, region.SectionId, folded); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            StatsTextBlock.Text = error.Message;
        }
    }
}
