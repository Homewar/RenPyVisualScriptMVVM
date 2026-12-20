using System;
using RenPyVisualScriptMVVM.Modules.StoryEditor.Models;
using RenPyVisualScriptMVVM.Modules.StoryEditor.ViewModels;
using Avalonia.Interactivity;
using RenPyVisualScriptMVVM.Modules.Editors.Controls;

namespace RenPyVisualScriptMVVM.Modules.StoryEditor.Views;

public partial class StoryTextEditorView
{
    private RichStoryText? _draftPreview;
    private RichStoryText? PreviewDialogue => MarkupActive && _draftPreview != null ? _draftPreview : _vm?.ActiveRichText;

    private void ReadMarkupPreview()
    {
        _draftPreview = null;
        if (!MarkupActive || !MarkupDirty || MarkupEditor.Document.LineCount != _markupLines.Length) return;
        var line = MarkupEditor.Document.GetLineByNumber(MarkupEditor.TextArea.Caret.Line);
        try { _draftPreview = StoryTextEditorWindowViewModel.ParseSceneLine(MarkupEditor.Document.GetText(line)); }
        catch (FormatException) { /* Keep the applied dialogue visible while a tag is incomplete. */ }
    }

    private bool MarkupActive => MarkupMode.IsChecked == true;
    private string[] _markupLines = [];
    private string _markupBaseline = "";
    private bool MarkupDirty => MarkupEditor.Text != _markupBaseline;

    private void InstallMarkupEditor()
    {
        GuardedSelectionLayer.Install(MarkupEditor.TextArea);
        ApplyVisibleSelectionColors(MarkupEditor);
        global::AvaloniaEdit.Search.SearchPanel.Install(MarkupEditor);
        var area = MarkupEditor.TextArea;
        var margin = new DialogueMargin(this, markup: true) { Width = 108, ClipToBounds = true, IsHitTestVisible = false };
        area.LeftMargins.Add(margin);
        area.TextView.VisualLinesChanged += (_, _) => margin.InvalidateVisual();
        area.TextView.ScrollOffsetChanged += (_, _) => margin.InvalidateVisual();
        area.Caret.PositionChanged += (_, _) =>
        {
            margin.InvalidateVisual();
            if (_isSyncingEditorText || !MarkupActive || _vm is not { } vm) return;
            var offset = vm.DialogueOffset(area.Caret.Line);
            if (offset >= 0) vm.SetActiveTextOffset(offset);
        };
        MarkupEditor.TextChanged += (_, _) =>
        {
            if (_isSyncingEditorText || !MarkupActive) return;
            UpdateMarkupState();
            ScheduleRichPreview();
        };
    }

    private void UpdateMarkupState()
    {
        var dirty = MarkupDirty;
        if (_vm != null) _vm.HasPendingSourceDraft = dirty;
        ApplyMarkup.IsEnabled = ResetMarkup.IsEnabled = dirty;
        MarkupMode.Content = dirty ? "● Разметка" : "</> Разметка";
    }

    private void LoadMarkup()
    {
        if (_vm is not { } vm) return;
        _markupLines = vm.SceneMarkup();
        _markupBaseline = string.Join("\n", _markupLines);
        SetEditorText(MarkupEditor, _markupBaseline);
        MarkupEditor.IsEnabled = _markupLines.Length > 0;
        _draftPreview = null;
        UpdateMarkupState();
    }

    private void MarkupModeClick(object? sender, RoutedEventArgs args)
    {
        if (_vm is not { IsSavingScene: false } vm)
        {
            MarkupMode.IsChecked = !MarkupActive;
            return;
        }
        _expanded = null;
        if (MarkupActive)
        {
            if (HasSourceDraft()) ApplySourceDraft();
            if (HasSourceDraft())
            {
                MarkupMode.IsChecked = false;
                UpdateStoryMode();
                return;
            }
            var line = Math.Max(1, vm.DialoguePosition.Number);
            LoadMarkup();
            UpdateStoryMode();
            MarkupEditor.TextArea.Focus();
            MarkupEditor.Select(MarkupEditor.Document.GetLineByNumber(Math.Min(line, MarkupEditor.Document.LineCount)).Offset, 0);
            MarkupEditor.TextArea.Caret.BringCaretToView();
        }
        else
        {
            var line = MarkupEditor.TextArea.Caret.Line;
            if (!CommitMarkup())
            {
                MarkupMode.IsChecked = true;
                return;
            }
            UpdateStoryMode();
            var offset = vm.DialogueOffset(line);
            var next = vm.DialogueOffset(line + 1);
            if (SelectionStart >= offset && (next < 0 || SelectionStart < next))
                JumpTo(SelectionStart, StoryTextEditor.SelectionLength);
            else
                JumpTo(Math.Max(0, offset));
        }
    }

    private bool CommitMarkup()
    {
        if (!MarkupDirty) return true;
        if (_vm is not { } vm) return false;
        var line = MarkupEditor.TextArea.Caret.Line;
        var caret = MarkupEditor.CaretOffset;
        if (!vm.ApplySceneMarkup(_markupLines, MarkupEditor.Text, out var error))
        {
            MarkupEditor.TextArea.Focus();
            if (error > 0)
            {
                var invalid = MarkupEditor.Document.GetLineByNumber(error);
                MarkupEditor.Select(invalid.Offset, invalid.Length);
                MarkupEditor.TextArea.Caret.BringCaretToView();
            }
            return false;
        }
        LoadMarkup();
        SyncEditorsFromViewModel();
        MarkupEditor.Select(Math.Min(caret, MarkupEditor.Document.TextLength), 0);
        var offset = vm.DialogueOffset(line);
        if (offset >= 0)
        {
            StoryTextEditor.Select(offset, 0);
            vm.SetActiveTextOffset(offset);
        }
        return true;
    }

    private void ResetMarkupClick(object? sender, RoutedEventArgs args)
    {
        LoadMarkup();
        ScheduleRichPreview();
        MarkupEditor.TextArea.Focus();
    }
    private void ApplyMarkupClick(object? sender, RoutedEventArgs args)
    {
        if (CommitMarkup()) MarkupEditor.TextArea.Focus();
    }
}
