using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RenPyVisualScriptMVVM.Core.Models;
using RenPyVisualScriptMVVM.Modules.Editors.Models;
using RenPyVisualScriptMVVM.Modules.Editors.Services;
using RenPyVisualScriptMVVM.Modules.Editors.Services.Interfaces;
using RenPyVisualScriptMVVM.Modules.Editors.ViewModels;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Views;
using RenPyVisualScriptMVVM.Modules.Projects.Models;
using RenPyVisualScriptMVVM.Modules.StoryEditor.Views;
using Splat;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RenPyVisualScriptMVVM.Modules.Editors.Views;

public partial class ScriptEditor : Window
{
    private const string FileNodeDragFormat = "application/x-renpy-file-node-path";
    private readonly IEditorDialogService _dialogService;
    private Point? _fileDragStartPoint;
    private FileNode? _fileDragNode;
    private bool _isCloseConfirmed;
    private bool _isClosePromptOpen;

    public ScriptEditor()
    {
        InitializeComponent();
        InitializeWorkspaceDock();
        _dialogService = Locator.Current.GetService<IEditorDialogService>() ?? new EditorDialogService();
        Closing += OnClosing;
        _explorerDebounce.Tick += ApplyExplorerDiskChanges;
        Opened += (_, _) =>
        {
            BindExplorerWatcher();
            RestoreExplorerDock();
        };
        DataContextChanged += (_, _) =>
        {
            BindWorkspaceModel();
            if (IsVisible && !_explorerClosed)
                BindExplorerWatcher();
        };
        Closed += (_, _) =>
        {
            _explorerClosed = true;
            StopExplorerWatcher();
            UnbindExplorerWatcher();
            CloseWorkspaceDock();
            ViewModel?.CancelExplorerScan();
            CloseLinkedEditorWindows();
            ExplorerAudioPlayer.SelectFile(null);
        };
    }

    private ScriptEditorViewModel? ViewModel => DataContext as ScriptEditorViewModel;

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_workspaceGraph?.IsSaving == true)
        {
            e.Cancel = true;
            return;
        }
        if (_isCloseConfirmed || ViewModel is not { } vm)
            return;
        if (!vm.HasUnsavedChanges && !vm.StoryTextEditorVm.IsDocumentModified && !vm.StoryTextEditorVm.HasPendingSourceDraft
            && !vm.StoryTextEditorVm.IsSavingScene)
            return;

        e.Cancel = true;
        if (_isClosePromptOpen)
            return;

        if (!await ConfirmSaveChangesAsync(vm) || !await ConfirmStoryChangesAsync(vm))
            return;

        _isCloseConfirmed = true;
        Close();
    }

    private async void OpenProject_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (ViewModel is not { } vm)
            return;

        if (!await ConfirmSaveChangesAsync(vm) || !await ConfirmStoryChangesAsync(vm))
            return;

        if (!await vm.OpenProjectFromMenuAsync())
            return;

        CloseLinkedEditorWindows();
    }

    private async System.Threading.Tasks.Task<bool> ConfirmSaveChangesAsync(ScriptEditorViewModel vm)
    {
        if (!vm.HasUnsavedChanges)
            return true;

        SaveChangesDialogResult? result;
        try
        {
            _isClosePromptOpen = true;
            var dialog = new SaveChangesDialog(vm.UnsavedTabCount);
            result = await dialog.ShowDialog<SaveChangesDialogResult?>(this);
        }
        finally
        {
            _isClosePromptOpen = false;
        }

        if (result is null or SaveChangesDialogResult.Cancel)
            return false;

        if (result == SaveChangesDialogResult.Save)
        {
            try
            {
                vm.SaveModifiedTabs();
            }
            catch (Exception ex)
            {
                await _dialogService.ShowMessageAsync(this, "Save failed", ex.Message);
                return false;
            }
        }

        return true;
    }

    private async System.Threading.Tasks.Task<bool> ConfirmStoryChangesAsync(ScriptEditorViewModel vm)
    {
        var story = vm.StoryTextEditorVm;
        if (story.IsSavingScene)
            return false;
        if (!story.IsDocumentModified && !story.HasPendingSourceDraft)
            return true;

        _isClosePromptOpen = true;
        try
        {
            var dialog = new SaveChangesDialog(1) { Title = "Unsaved story dialogue" };
            var result = await dialog.ShowDialog<SaveChangesDialogResult?>(this);
            if (result == SaveChangesDialogResult.DontSave)
                return true;
            if (result != SaveChangesDialogResult.Save)
                return false;
            return await StoryTextEditorHost.SaveStoryAsync();
        }
        finally { _isClosePromptOpen = false; }
    }

    private async void OpenStoryLine_OnRequested(object? sender, int line)
    {
        if (sender is not AvaloniaEdit { DataContext: TabItemModel tab } || ViewModel is not { } vm) return;
        var story = vm.StoryTextEditorVm;
        if (tab.IsModified)
        {
            if (!await _dialogService.ShowConfirmDialogAsync(this, "Переход в сюжет",
                    "Сохранить изменения кода, чтобы открыть актуальную строку в сюжете?", "Сохранить и перейти")) return;
            try
            {
                tab.SaveToDisk(vm.ProjectPath, tab.ScriptText);
                tab.FileSavedCommand.Execute(null);
            }
            catch (Exception error)
            {
                await _dialogService.ShowMessageAsync(this, "Ошибка сохранения", error.Message);
                return;
            }
        }
        var update = vm.ScriptIndexUpdate;
        if (update == null) await story.InitializeAsync();
        else
        {
            await update;
            await story.InitializeFromScriptIndexAsync();
        }
        if (ViewModel != vm || tab.IsModified || !vm.Tabs.Contains(tab)) return;
        var scene = story.SceneAtSourceLine(tab.FilePath, line);
        if (scene == null)
        {
            await _dialogService.ShowMessageAsync(this, "Переход в сюжет", "Для этой строки не найдена сцена в редакторе сюжета.");
            return;
        }
        ShowPane(_workspacePanes["Story"]);
        await StoryTextEditorHost.OpenSourceLineAsync(scene, line);
    }

    internal async Task ShowStoryGraphAsync(string name, string path)
    {
        if (ViewModel is not { } vm) return;
        await vm.OpenGraphWindowAsync();
        _workspaceGraph?.FocusLabel(name, path);
    }

    private void CloseLinkedEditorWindows()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime lifetime)
            return;

        foreach (var window in lifetime.Windows.ToArray())
        {
            if (ReferenceEquals(window, this))
                continue;

            if (window is GraphEditorWindow)
                window.Close();
        }
    }

    private void CharacterList_OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: Character character })
            ViewModel?.NavigateToFile(character.FilePath, character.Line);
    }

    private void CharacterList_OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ViewModel?.IsStoryTabVisible != true)
            return;

        Dispatcher.UIThread.Post(
            () => StoryTextEditorHost.FocusStoryTextEditor(),
            DispatcherPriority.Input);
    }

    private void LabelList_OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: LabelOutlineItem label })
            ViewModel?.NavigateToFile(label.FilePath, label.Line);
    }

    private void TransitionItems_OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: TransitionPanelItem transition })
            ViewModel?.NavigateToFile(transition.FileName, transition.Line);
    }

    private void TransitionChoice_OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Control)?.DataContext is StructureLinkItem choice)
            ViewModel?.NavigateToFile(choice.FileName, choice.Line);
    }

    private async void CreateCharacter_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (ViewModel is null)
            return;

        var request = await _dialogService.ShowCreateCharacterDialogAsync(this, BuildCharacterImageItems());
        if (request is null)
            return;

        try
        {
            ViewModel.CreateCharacter(request);
        }
        catch (Exception ex)
        {
            await _dialogService.ShowMessageAsync(this, "Create character error", ex.Message);
        }
    }

    private async void EditCharacter_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (ViewModel is null || ExplorerItem(sender) is not Character character)
            return;

        var request = await _dialogService.ShowEditCharacterDialogAsync(
            this,
            BuildCharacterImageItems(),
            ViewModel.BuildCharacterEditRequest(character));

        if (request is null)
            return;

        try
        {
            ViewModel.UpdateCharacter(character, request);
        }
        catch (Exception ex)
        {
            await _dialogService.ShowMessageAsync(this, "Edit character error", ex.Message);
        }
    }

    private async void CreateFile_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (ViewModel is null)
            return;

        var targetNode = ResolveFileNodeFromMenu(sender) ?? ViewModel.SelectedFileNode;
        var fileName = await _dialogService.ShowTextInputDialogAsync(this, "Create file", "File name", "script.rpy");
        if (string.IsNullOrWhiteSpace(fileName))
            return;

        try
        {
            ViewModel.CreateFile(fileName, targetNode);
        }
        catch (Exception ex)
        {
            await _dialogService.ShowMessageAsync(this, "Create file error", ex.Message);
        }
    }

    private async void CreateFolder_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (ViewModel is null)
            return;

        var targetNode = ResolveFileNodeFromMenu(sender) ?? ViewModel.SelectedFileNode;
        var folderName = await _dialogService.ShowTextInputDialogAsync(this, "Create folder", "Folder name", "new_folder");
        if (string.IsNullOrWhiteSpace(folderName))
            return;

        try
        {
            ViewModel.CreateFolder(folderName, targetNode);
        }
        catch (Exception ex)
        {
            await _dialogService.ShowMessageAsync(this, "Create folder error", ex.Message);
        }
    }

    private async void DeleteFileSystemEntryAsync(FileNode? targetNode)
    {
        if (ViewModel is null || targetNode is null)
            return;

        var targetType = targetNode.IsDirectory ? "folder" : "file";
        var confirmed = await _dialogService.ShowConfirmDialogAsync(
            this,
            "Delete",
            $"Delete {targetType} '{targetNode.Name}'? References in Ren?Py scripts may become invalid.",
            "Delete");

        if (!confirmed)
            return;

        try
        {
            ViewModel.DeleteFileSystemEntry(targetNode);
        }
        catch (Exception ex)
        {
            await _dialogService.ShowMessageAsync(this, "Delete error", ex.Message);
        }
    }

    private void FileNodeContextMenu_OnOpened(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (ViewModel is null || sender is not ContextMenu contextMenu)
            return;

        var targetNode = ResolveFileNodeFromMenu(contextMenu);
        if (targetNode is not null)
            ViewModel.SelectedFileNode = targetNode;

        var isEditableNode = targetNode is not null && !targetNode.IsRoot;
        foreach (var item in contextMenu.Items.OfType<MenuItem>())
        {
            if (string.Equals(item.Header?.ToString(), "Rename", StringComparison.Ordinal)
                || string.Equals(item.Header?.ToString(), "Delete", StringComparison.Ordinal))
            {
                item.IsEnabled = isEditableNode;
            }
        }
    }

    private void RenameFile_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        RenameFileSystemEntryAsync(ResolveFileNodeFromMenu(sender) ?? ViewModel?.SelectedFileNode);
    }

    private void DeleteFile_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        DeleteFileSystemEntryAsync(ResolveFileNodeFromMenu(sender) ?? ViewModel?.SelectedFileNode);
    }

    private async void RenameFileSystemEntryAsync(FileNode? targetNode)
    {
        if (ViewModel is null || targetNode is null || targetNode.IsRoot)
            return;

        var newName = await _dialogService.ShowTextInputDialogAsync(this, "Rename", "New name", targetNode.Name);
        if (string.IsNullOrWhiteSpace(newName))
            return;

        if (newName.Trim() == targetNode.Name || !await _dialogService.ShowConfirmDialogAsync(this, "Rename item",
                $"Rename '{targetNode.Name}'? References in Ren?Py scripts may need to be updated.", "Rename"))
            return;
        try
        {
            ViewModel.RenameFileSystemEntry(targetNode, newName);
        }
        catch (Exception ex)
        {
            await _dialogService.ShowMessageAsync(this, "Rename error", ex.Message);
        }
    }

    private void FileTree_OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (ViewModel?.SelectedFileNode is null)
            return;

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key is Key.C or Key.X or Key.V)
        {
            if (e.Key == Key.V)
                _ = PasteExplorerEntryAsync(ViewModel.SelectedFileNode);
            else
                StageExplorerEntry(ViewModel.SelectedFileNode, cut: e.Key == Key.X);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Delete)
        {
            DeleteFileSystemEntryAsync(ViewModel.SelectedFileNode);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F2 && !ViewModel.SelectedFileNode.IsRoot)
        {
            RenameFileSystemEntryAsync(ViewModel.SelectedFileNode);
            e.Handled = true;
        }
    }

    private void FileNode_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not FileNode node || node.IsRoot)
            return;

        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed)
            return;

        _fileDragStartPoint = point.Position;
        _fileDragNode = node;
    }

    private async void FileNode_OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_fileDragStartPoint is null || _fileDragNode is null)
            return;

        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed)
        {
            _fileDragStartPoint = null;
            _fileDragNode = null;
            return;
        }

        var distance = point.Position - _fileDragStartPoint.Value;
        if (Math.Abs(distance.X) < 6 && Math.Abs(distance.Y) < 6)
            return;

        var dragNode = _fileDragNode;
        _fileDragStartPoint = null;
        _fileDragNode = null;

        var data = new DataObject();
        data.Set(FileNodeDragFormat, dragNode.FullPath);

        await DragDrop.DoDragDrop(e, data, DragDropEffects.Move);
        e.Handled = true;
    }

    private void FileNode_OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = DragDropEffects.None;
        if (ViewModel is { } vm && sender is Control { DataContext: FileNode target })
        {
            if (e.Data.Get(FileNodeDragFormat) is string sourcePath)
                e.DragEffects = vm.CanMoveFileSystemEntry(sourcePath, target) ? DragDropEffects.Move : DragDropEffects.None;
            else if (e.Data.GetFiles()?.OfType<IStorageFile>().Any() == true)
                e.DragEffects = DragDropEffects.Copy;
        }
        e.Handled = true;
    }

    private async void FileNode_OnDrop(object? sender, DragEventArgs e)
    {
        if (ViewModel is not { } vm || sender is not Control { DataContext: FileNode target })
            return;
        e.Handled = true;
        try
        {
            if (e.Data.Get(FileNodeDragFormat) is string sourcePath)
            {
                var source = vm.FileTreeVm.FindNode(sourcePath);
                if (source is not null && vm.CanMoveFileSystemEntry(sourcePath, target) && await ConfirmExplorerMoveAsync(source))
                    vm.MoveFileSystemEntry(source, target);
            }
            else if (e.Data.GetFiles() is { } files)
            {
                var paths = files.OfType<IStorageFile>().Select(file => file.TryGetLocalPath()).OfType<string>().ToArray();
                if (paths.Length > 0)
                    await vm.CopyExplorerFilesAsync(paths, target);
            }
        }
        catch (Exception ex)
        {
            await _dialogService.ShowMessageAsync(this, "File operation", ex.Message);
        }
    }

    private async void CreateFile_FromNode(FileNode targetNode)
    {
        if (ViewModel is null)
            return;

        var fileName = await _dialogService.ShowTextInputDialogAsync(this, "Create file", "File name", "script.rpy");
        if (string.IsNullOrWhiteSpace(fileName))
            return;

        try
        {
            ViewModel.CreateFile(fileName, targetNode);
        }
        catch (Exception ex)
        {
            await _dialogService.ShowMessageAsync(this, "Create file error", ex.Message);
        }
    }

    private static FileNode? ResolveFileNodeFromMenu(object? source)
    {
        if (source is ContextMenu contextMenu)
        {
            if (contextMenu.PlacementTarget is StyledElement { DataContext: FileNode contextNode })
                return contextNode;
        }

        if (source is MenuItem { Parent: ContextMenu parentMenu })
        {
            if (parentMenu.PlacementTarget is StyledElement { DataContext: FileNode menuNode })
                return menuNode;
        }

        return (source as StyledElement)?.DataContext as FileNode;
    }

    private IReadOnlyList<CharacterImageOption> BuildCharacterImageItems()
    {
        var items = new List<CharacterImageOption>
        {
            new("(none)", null)
        };

        if (ViewModel?.AvailableCharacterImages is null)
            return items;

        foreach (var image in ViewModel.AvailableCharacterImages)
        {
            var imageName = Path.GetFileNameWithoutExtension(image.Name);
            if (items.Any(item => string.Equals(item.Value, imageName, StringComparison.OrdinalIgnoreCase)))
                continue;

            items.Add(new CharacterImageOption(imageName, imageName, image.FullPath));
        }

        return items;
    }

    private void ToggleExplorer_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var explorer = _workspacePanes["Explorer"];
        if (explorer.Tab is not null)
            HidePane(explorer);
        else
            ShowPane(explorer);
    }

    private void FindFile_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        ShowPane(_workspacePanes["Explorer"]);
        ExplorerTabs.SelectedIndex = 1;
        Dispatcher.UIThread.Post(() => ExplorerFileSearch.Focus(), DispatcherPriority.Input);
    }

    private void ShowCode_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        CenterDock.SelectedItem = ScriptsWorkspace;
    }

    private async void GoToLine_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (ViewModel?.SelectedTab is not { } tab)
            return;
        var input = await _dialogService.ShowTextInputDialogAsync(this, "Go to Line", "Line number", "");
        if (input is null)
            return;
        if (int.TryParse(input, out var line) && line > 0)
        {
            ViewModel.MainEditorSelectedIndex = 0;
            tab.RequestNavigation(line);
        }
        else
            await _dialogService.ShowMessageAsync(this, "Go to Line", "Enter a positive line number.");
    }

    private async void CloseDocument_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: TabItemModel tab } || ViewModel is not { } vm)
            return;
        if (tab.IsModified)
        {
            var dialog = new SaveChangesDialog(1);
            var result = await dialog.ShowDialog<SaveChangesDialogResult?>(this);
            if (result is null or SaveChangesDialogResult.Cancel)
                return;
            if (result == SaveChangesDialogResult.Save)
            {
                try
                {
                    tab.SaveToDisk(vm.ProjectPath, tab.ScriptText);
                    tab.FileSavedCommand.Execute(null);
                }
                catch (Exception error)
                {
                    await _dialogService.ShowMessageAsync(this, "Save failed", error.Message);
                    return;
                }
            }
        }
        tab.CloseCommand.Execute(null);
    }
}
