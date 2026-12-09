using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.ComponentModel;
using RenPyVisualScriptMVVM.Modules.Editors.ViewModels;
using Avalonia.Threading;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using RenPyVisualScriptMVVM.Core.Models;
using RenPyVisualScriptMVVM.Modules.Editors.Controls;
using RenPyVisualScriptMVVM.Modules.Editors.Converters;
using RenPyVisualScriptMVVM.Modules.Editors.Models;
using RenPyVisualScriptMVVM.Modules.Projects.Models;

namespace RenPyVisualScriptMVVM.Modules.Editors.Views;

public partial class ScriptEditor
{
    private FileSystemWatcher? _explorerWatcher;
    private readonly HashSet<string> _explorerDiskChanges = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _explorerDebounce = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private bool _explorerFullRefresh, _applyingDiskChanges, _explorerClosed;

    private ScriptEditorViewModel? _watchedEditor;

    private void BindExplorerWatcher()
    {
        UnbindExplorerWatcher();
        _watchedEditor = ViewModel;
        if (_watchedEditor is not null)
        {
            _watchedEditor.PropertyChanged += ExplorerProjectChanged;
            _watchedEditor.Explorer.PropertyChanged += ExplorerResourceChanged;
        }
        SelectExplorerAudio();
        WatchExplorer();
    }

    private void UnbindExplorerWatcher()
    {
        if (_watchedEditor is not null)
        {
            _watchedEditor.PropertyChanged -= ExplorerProjectChanged;
            _watchedEditor.Explorer.PropertyChanged -= ExplorerResourceChanged;
        }
        _watchedEditor = null;
    }

    private void ExplorerProjectChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ScriptEditorViewModel.ProjectPath))
            return;
        _stagedEntry = null;
        ExplorerAudioPlayer.SelectFile(null);
        WatchExplorer();
    }

    private void ExplorerResourceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ProjectExplorerViewModel.SelectedAsset) or nameof(ProjectExplorerViewModel.Category))
            SelectExplorerAudio();
    }

    private void SelectExplorerAudio()
    {
        var explorer = _watchedEditor?.Explorer;
        ExplorerAudioPlayer.SelectFile(explorer is { IsAudioCategory: true, SelectedAsset: { IsAudio: true } selected }
            ? selected.FullPath
            : null);
    }

    private void WatchExplorer()
    {
        StopExplorerWatcher();
        if (ViewModel?.ProjectPath is not { } root || !Directory.Exists(root))
            return;
        _explorerWatcher = new FileSystemWatcher(root)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
        };
        _explorerWatcher.Created += ExplorerDiskChanged;
        _explorerWatcher.Deleted += ExplorerDiskChanged;
        _explorerWatcher.Changed += ExplorerDiskChanged;
        _explorerWatcher.Renamed += ExplorerDiskChanged;
        _explorerWatcher.Error += (sender, _) => Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(sender, _explorerWatcher))
                return;
            _explorerFullRefresh = true;
            _explorerDebounce.Start();
        });
        _explorerWatcher.EnableRaisingEvents = true;
    }

    private void StopExplorerWatcher()
    {
        _explorerWatcher?.Dispose();
        _explorerWatcher = null;
        _explorerDebounce.Stop();
        _explorerDiskChanges.Clear();
        _explorerFullRefresh = false;
    }

    private void ExplorerDiskChanged(object sender, FileSystemEventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        if (_explorerClosed || !ReferenceEquals(sender, _explorerWatcher))
            return;
        Queue(e.FullPath);
        if (e is RenamedEventArgs renamed)
            Queue(renamed.OldFullPath);
        if (_explorerDiskChanges.Count > 0)
        {
            _explorerDebounce.Stop();
            _explorerDebounce.Start();
        }

        void Queue(string path)
        {
            var relative = Path.GetRelativePath(_explorerWatcher!.Path, path);
            if (relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(segment => segment.StartsWith('.') || segment is "cache" or "saves"))
                return;
            if (Path.GetExtension(path) is not (".tmp" or ".rpyc"))
                _explorerDiskChanges.Add(path);
        }
    });

    private async void ApplyExplorerDiskChanges(object? sender, EventArgs args)
    {
        if (_applyingDiskChanges)
            return;
        _explorerDebounce.Stop();
        if (_explorerClosed || ViewModel is not { } vm)
            return;
        var paths = _explorerDiskChanges.ToArray();
        var full = _explorerFullRefresh;
        _explorerDiskChanges.Clear();
        _explorerFullRefresh = false;
        _applyingDiskChanges = true;
        try { await vm.ApplyExplorerDiskChangesAsync(paths, full); }
        catch (Exception error) { Debug.WriteLine(error); }
        finally { _applyingDiskChanges = false; }
    }

    private void ExplorerSymbolQuery_OnChanged(object? sender, TextChangedEventArgs e)
    {
        if (sender is not TextBox { Text.Length: > 0 })
            return;
        ExplorerCharacters.IsExpanded = ExplorerLabels.IsExpanded = ExplorerLinks.IsExpanded = true;
    }

    private void ExplorerFileQuery_OnChanged(object? sender, TextChangedEventArgs e)
    {
        if (ViewModel is not { } vm || sender is not TextBox { Text.Length: > 0 })
            return;
        foreach (var node in vm.Explorer.Files)
            RevealMatches(node);
    }

    private static void RevealMatches(FileNode node)
    {
        if (!node.VisibleChildren.Any())
            return;
        node.IsExpanded = true;
        foreach (var child in node.VisibleChildren)
            RevealMatches(child);
    }

    private void ExplorerCollapse_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm)
            return;
        foreach (var node in vm.FileTreeNodes)
            Collapse(node);
    }

    private static void Collapse(FileNode node)
    {
        node.IsExpanded = node.IsRoot;
        foreach (var child in node.Children)
            Collapse(child);
    }

    private void ExplorerAssets_OnSizeChanged(object? sender, SizeChangedEventArgs e) =>
        ViewModel?.Explorer.SetAssetWidth(Math.Max(0, e.NewSize.Width - 22));

    private void ExplorerThumbnail_OnValueChanged(object? sender, RangeBaseValueChangedEventArgs e) =>
        ViewModel?.Explorer.SetAssetWidth(Math.Max(0, ExplorerAssets.Bounds.Width - 22));

    private static object? ExplorerItem(object? sender) =>
        sender is MenuItem { Parent: ContextMenu { PlacementTarget: StyledElement target } }
            ? target.DataContext : (sender as Control)?.DataContext;

    private async void ExplorerOpen_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm)
            return;
        switch (ExplorerItem(sender))
        {
            case Character character: vm.NavigateToFile(character.FilePath, character.Line); break;
            case LabelOutlineItem label: vm.NavigateToFile(label.FilePath, label.Line); break;
            case FileNode { IsDirectory: true } directory: directory.IsExpanded = !directory.IsExpanded; break;
            case FileNode file: vm.NavigateToFile(file.FullPath); break;
            case ResourceFileItem resource: await OpenAssetAsync(resource); break;
        }
    }

    private async void ExplorerFocusLabel_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ExplorerItem(sender) is not LabelOutlineItem label || ViewModel is not { } vm)
            return;
        await vm.OpenGraphWindowAsync();
        _workspaceGraph?.FocusLabel(label.Name, Path.Combine(vm.ProjectPath ?? "", label.FilePath));
    }

    private async void ExplorerCopy_OnClick(object? sender, RoutedEventArgs e)
    {
        var text = ExplorerItem(sender) switch
        {
            Character character => character.Name,
            LabelOutlineItem label => label.Name,
            FileNode file => ViewModel?.ProjectPath is { } root ? Path.GetRelativePath(root, file.FullPath) : file.FullPath,
            ResourceFileItem resource => resource.RelativePath,
            _ => null
        };
        if (Clipboard is not null && text is not null)
            await Clipboard.SetTextAsync(text);
    }

    private async void ExplorerCopyAbsolute_OnClick(object? sender, RoutedEventArgs e)
    {
        if (Clipboard is not null && ExplorerItem(sender) is FileNode file)
            await Clipboard.SetTextAsync(file.FullPath);
    }

    private async void ExplorerReveal_OnClick(object? sender, RoutedEventArgs e)
    {
        var folder = ExplorerItem(sender) switch
        {
            FileNode { IsDirectory: true } directory => directory.FullPath,
            FileNode file => Path.GetDirectoryName(file.FullPath),
            ResourceFileItem resource => Path.GetDirectoryName(resource.FullPath),
            _ => null
        };
        if (folder is null)
            return;
        try { using var process = Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true }); }
        catch (Exception ex) { await _dialogService.ShowMessageAsync(this, "File manager", ex.Message); }
    }

    private FileNode? _stagedEntry;
    private bool _stagedCut;

    private void ExplorerStageCopy_OnClick(object? sender, RoutedEventArgs e) =>
        StageExplorerEntry(ResolveFileNodeFromMenu(sender) ?? ViewModel?.SelectedFileNode, cut: false);

    private void ExplorerStageCut_OnClick(object? sender, RoutedEventArgs e) =>
        StageExplorerEntry(ResolveFileNodeFromMenu(sender) ?? ViewModel?.SelectedFileNode, cut: true);

    private void StageExplorerEntry(FileNode? node, bool cut)
    {
        if (node is null || node.IsRoot || (node.IsDirectory && !cut))
            return;
        _stagedEntry = node;
        _stagedCut = cut;
    }

    private async void ExplorerPaste_OnClick(object? sender, RoutedEventArgs e) =>
        await PasteExplorerEntryAsync(ResolveFileNodeFromMenu(sender) ?? ViewModel?.SelectedFileNode);

    private async Task PasteExplorerEntryAsync(FileNode? target)
    {
        if (ViewModel is not { } vm || _stagedEntry is not { } source || target is null)
            return;
        try
        {
            if (_stagedCut)
            {
                if (!vm.CanMoveFileSystemEntry(source.FullPath, target))
                    throw new InvalidOperationException("Cannot move this item to the selected destination.");
                if (!await ConfirmExplorerMoveAsync(source))
                    return;
                vm.MoveFileSystemEntry(source, target);
                _stagedEntry = null;
            }
            else
                await vm.CopyExplorerFilesAsync(new[] { source.FullPath }, target);
        }
        catch (Exception error) { await _dialogService.ShowMessageAsync(this, "Paste", error.Message); }
    }

    private async void ExplorerDuplicate_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ExplorerItem(sender) is not FileNode { IsDirectory: false, Parent: { } parent } file ||
            ViewModel is not { } vm)
            return;
        var name = await _dialogService.ShowTextInputDialogAsync(this, "Duplicate file", "New name",
            Path.GetFileNameWithoutExtension(file.Name) + "_copy" + Path.GetExtension(file.Name));
        if (string.IsNullOrWhiteSpace(name))
            return;
        try { await vm.CopyExplorerFilesAsync(new[] { file.FullPath }, parent, name); }
        catch (Exception error) { await _dialogService.ShowMessageAsync(this, "Duplicate file", error.Message); }
    }

    private Task<bool> ConfirmExplorerMoveAsync(FileNode source) =>
        _dialogService.ShowConfirmDialogAsync(this, "Move item",
            $"Move '{source.Name}'? References in Ren?Py scripts may need to be updated.", "Move");

    private void ExplorerShowInFiles_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ExplorerItem(sender) is not ResourceFileItem resource || ViewModel is not { } vm ||
            vm.FileTreeVm.FindNode(resource.FullPath) is not { } node)
            return;
        vm.Explorer.FileQuery = "";
        for (var parent = node.Parent; parent is not null; parent = parent.Parent)
            parent.IsExpanded = true;
        ExplorerTabs.SelectedIndex = 1;
        ExplorerTree.SelectedItem = node;
    }

    private void ExplorerAsset_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ViewModel is { } vm && sender is Control { DataContext: ResourceFileItem asset })
            vm.Explorer.SelectedAsset = asset;
    }

    private async void ExplorerAddLabel_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel?.ProjectPath is not { } root)
            return;
        var path = await _dialogService.ShowTextInputDialogAsync(this, "New label", "Existing Ren?Py script path",
            ViewModel.SelectedTab?.FilePath is { } tabPath && Path.GetExtension(tabPath) == ".rpy"
                ? Path.GetRelativePath(root, tabPath) : "game/script.rpy");
        if (!string.IsNullOrWhiteSpace(path))
            await EditExplorerLabelAsync(path, null, delete: false);
    }

    private async void ExplorerRenameLabel_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ExplorerItem(sender) is LabelOutlineItem label)
            await EditExplorerLabelAsync(label.FilePath, label, delete: false);
    }

    private async void ExplorerDeleteLabel_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ExplorerItem(sender) is LabelOutlineItem label)
            await EditExplorerLabelAsync(label.FilePath, label, delete: true);
    }

    private async Task EditExplorerLabelAsync(string path, LabelOutlineItem? label, bool delete)
    {
        if (ViewModel is not { } vm)
            return;
        var action = delete ? "Delete label" : label is null ? "New label" : "Rename label";
        var name = delete ? null : await _dialogService.ShowTextInputDialogAsync(this, action, "Identifier", label?.Name ?? "");
        if (!delete && (string.IsNullOrWhiteSpace(name) || name == label?.Name))
            return;
        try
        {
            await vm.ChangeExplorerLabelAsync(path, label, name?.Trim(), patches =>
                _dialogService.ShowConfirmDialogAsync(this, action,
                    "Apply this change to the following scripts?" + Environment.NewLine +
                    string.Join(Environment.NewLine, patches.Select(patch => patch.Path)), "Apply"));
        }
        catch (Exception error) { await _dialogService.ShowMessageAsync(this, action, error.Message); }
    }

    private async void ExplorerImport_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { ProjectPath: { } root } vm ||
            (vm.SelectedFileNode ?? vm.FileTreeVm.FindNode(Path.Combine(root, "game")) ?? vm.FileTreeNodes.FirstOrDefault()) is not { } target)
            return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Import resources into {(target.IsDirectory ? target.Name : target.Parent?.Name)}", AllowMultiple = true
        });
        var paths = files.Select(file => file.TryGetLocalPath()).OfType<string>().ToArray();
        if (paths.Length == 0)
            return;
        try { await vm.CopyExplorerFilesAsync(paths, target); }
        catch (Exception error) { await _dialogService.ShowMessageAsync(this, "Import resources", error.Message); }
    }

    private void ExplorerFindLinks_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm && ExplorerItem(sender) is LabelOutlineItem label)
        {
            vm.Explorer.SymbolQuery = label.Name;
            ExplorerLinks.IsExpanded = true;
        }
    }

    private async void ExplorerPreview_OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: ResourceFileItem resource })
        {
            e.Handled = true;
            await OpenAssetAsync(resource);
        }
    }

    private async void ExplorerPlayMedia_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: ResourceFileItem resource })
            await OpenAssetAsync(resource);
    }

    private async Task OpenAssetAsync(ResourceFileItem resource)
    {
        try
        {
            if (resource.IsAudio)
            {
                if (ViewModel is { } vm)
                    vm.Explorer.SelectedAsset = resource;
                ExplorerAudioPlayer.SelectFile(resource.FullPath);
                ExplorerAudioPlayer.TogglePlayback();
                return;
            }

            if (resource.IsVideo)
            {
                var player = new MediaPreviewControl();
                player.EnableVideo();
                player.SelectFile(resource.FullPath);
                var videoDialog = CreateAssetPreviewWindow(resource.Name, player, width: 820, height: 560);
                videoDialog.Closing += (_, _) => player.StopPlayback();
                videoDialog.Opened += (_, _) => Dispatcher.UIThread.Post(() =>
                {
                    if (videoDialog.IsVisible)
                        player.TogglePlayback();
                }, DispatcherPriority.Loaded);
                await videoDialog.ShowDialog(this);
                return;
            }

            Control? preview = resource.IsImage
                ? new AnimatedImagePreview { FilePath = resource.FullPath, Stretch = Stretch.Uniform }
                : null;
            if (resource.IsFont)
            {
                var sample = (IImage?)new FontPreviewConverter().Convert(resource.FullPath, typeof(IImage), null,
                    System.Globalization.CultureInfo.CurrentCulture);
                preview = sample is not null
                    ? new Image { Source = sample, Stretch = Stretch.Uniform }
                    : new TextBlock { Text = "Font preview unavailable" };
            }

            if (preview is not null)
                await CreateAssetPreviewWindow(resource.Name, preview, width: 660, height: 460).ShowDialog(this);
            else
                ViewModel?.NavigateToFile(resource.FullPath);
        }
        catch (Exception ex)
        {
            await _dialogService.ShowMessageAsync(this, "Resource preview", ex.Message);
        }
    }

    private static Window CreateAssetPreviewWindow(string title, Control preview, double width, double height) => new()
    {
        Title = title,
        Width = width,
        Height = height,
        MinWidth = 340,
        MinHeight = 200,
        WindowStartupLocation = WindowStartupLocation.CenterOwner,
        Content = new Border { Padding = new Thickness(8), Child = preview }
    };
}
