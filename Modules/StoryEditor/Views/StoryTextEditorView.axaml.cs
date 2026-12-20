using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using RenPyVisualScriptMVVM.Modules.Editors.Controls;
using RenPyVisualScriptMVVM.Modules.Editors.Views;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.StoryEditor.Models;
using RenPyVisualScriptMVVM.Modules.StoryEditor.ViewModels;
using System;
using System.ComponentModel;
using System.Collections.Generic;
using Avalonia.Controls.Primitives;
using System.Threading.Tasks;

namespace RenPyVisualScriptMVVM.Modules.StoryEditor.Views;

public partial class StoryTextEditorView : UserControl
{

    private readonly StoryRichColorizer _richColorizer = new();
    private StoryTextEditorWindowViewModel? _vm;
    private bool _isSyncingEditorText;
    private bool _handlingDocumentChange;
    private bool _isEditorSyncPending;
    private bool _viewModelSubscribed;
    private bool _isConfirmingSceneChange;
    private int? _pendingCaretOffset;
    private int _lastCaretOffset;
    private int _lastSelectionStart;
    private int _lastSelectionLength;
    private bool _compactStoryLayout;
    private GridLength _storyLabelsWidth = new(270);

    public StoryTextEditorView()
    {
        InitializeComponent();
        GuardedSelectionLayer.Install(StoryTextEditor.TextArea);
        GuardedSelectionLayer.Install(SourceContextEditor.TextArea);
        UpdateStoryMode();
        SizeChanged += (_, args) =>
        {
            if (args.NewSize.Width <= 0 || _compactStoryLayout == (args.NewSize.Width < 680))
                return;
            _compactStoryLayout = args.NewSize.Width < 680;
            SetStoryLabelsVisible(!_compactStoryLayout && FocusToggle.IsChecked != true);
        };
        DocumentArea.SizeChanged += (_, _) =>
        {
            if (_side != UseSide) UpdateStoryMode();
        };
        InstallStoryTools();
        InstallMarkupEditor();
        InstallSpelling();
        StoryTextEditor.TextArea.TextView.LineTransformers.Add(_richColorizer);
        global::AvaloniaEdit.Search.SearchPanel.Install(StoryTextEditor);
        StoryTextEditor.Document.Changed += OnVisualDocumentChanged;
        StoryTextEditor.TextArea.SelectionChanged += (_, _) => RefreshFormattingState();
        SourceContextEditor.TextChanged += (_, _) =>
        {
            if (!_isSyncingEditorText)
            {
                if (_vm is not null)
                    _vm.HasPendingSourceDraft = HasSourceDraft();
                SourceDraftNotice.Text = HasSourceDraft() ? "Черновик · Ctrl+S применит разметку и сохранит сцену." : "";
                RefreshLocation();
            }
        };
        DetachedFromVisualTree += (_, _) =>
        {
            CancelSpelling();
            _search?.Cancel();
            UnsubscribeFromViewModel();
            ReleaseStoryPreview();
        };
        ApplyVisibleSelectionColors(StoryTextEditor);
        ApplyVisibleSelectionColors(SourceContextEditor);
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        DataContextChanged += OnDataContextChanged;
        AttachedToVisualTree += async (_, _) =>
        {
            SubscribeToViewModel();
            SyncStoryNavigation();
            SyncEditorsFromViewModel();
            if (_vm is { } vm)
                await vm.InitializeAsync();
            QueueSpelling();
            ScheduleRichPreview();
        };
        StoryTextEditor.TextArea.AddHandler(KeyDownEvent, OnStoryTextEditorKeyDown, RoutingStrategies.Tunnel);
        StoryTextEditor.AddHandler(PointerPressedEvent, OnStoryTextEditorPointerPressed, RoutingStrategies.Tunnel);
        StoryTextEditor.PointerMoved += (_, args) =>
        {
            var special = SpecialAtPointer(args);
            ToolTip.SetTip(StoryTextEditor, special is { } marker ? DescribeSpecial(marker.Source) : null);
        };
        StoryTextEditor.TextArea.Caret.PositionChanged += OnStoryTextEditorCaretPositionChanged;
    }

    private static void ApplyVisibleSelectionColors(AvaloniaEdit.TextEditor editor)
    {
        editor.TextArea.SelectionBrush = new SolidColorBrush(Color.FromRgb(45, 105, 190));
        editor.TextArea.SelectionForeground = Brushes.White;
        editor.TextArea.TextView.Redraw();
    }

    public void FocusStoryTextEditor()
    {
        StoryTextEditor.Focus();
        StoryTextEditor.TextArea.Focus();
        RestoreLastEditorPosition();

        Dispatcher.UIThread.Post(RestoreLastEditorPosition, DispatcherPriority.Background);
    }

    private void SubscribeToViewModel()
    {
        if (_vm is null || _viewModelSubscribed)
            return;
        _vm.SceneLoaded += OnSceneLoaded;
        _vm.AppearanceChanged += RefreshDialogueAppearance;
        _vm.PropertyChanged += OnViewModelPropertyChanged;
        _viewModelSubscribed = true;
    }

    private void UnsubscribeFromViewModel()
    {
        if (_vm is not null && _viewModelSubscribed)
        {
            _vm.SceneLoaded -= OnSceneLoaded;
            _vm.AppearanceChanged -= RefreshDialogueAppearance;
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
        }
        _viewModelSubscribed = false;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        UnsubscribeFromViewModel();
        if (_vm is not null)
            ReleaseStoryPreview();

        ClearNavigation();
        CancelSpelling();
        MarkupMode.IsChecked = false;
        UpdateStoryMode();
        _vm = DataContext as StoryTextEditorWindowViewModel;
        _sourceBaseline = "";
        _sourceDialogue = null;
        SetEditorText(SourceContextEditor, "");
        SyncStoryNavigation();

        if (_vm is not null)
        {
            SubscribeToViewModel();
            _richColorizer.ViewModel = _vm;
            _richColorizer.Fonts.Project = _vm.ProjectPath;
            SyncEditorsFromViewModel();
            QueueSpelling();
        }
        else
        {
            _richColorizer.ViewModel = null;
            _richColorizer.Fonts.Project = null;
            SetEditorText(StoryTextEditor, string.Empty);
            SetEditorText(SourceContextEditor, string.Empty);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(StoryTextEditorWindowViewModel.IsDocumentModified)
            or nameof(StoryTextEditorWindowViewModel.SelectedLabel) or nameof(StoryTextEditorWindowViewModel.ActiveSpeakerCode)
            or nameof(StoryTextEditorWindowViewModel.ActiveMarkup))
            RefreshLocation();
        if (e.PropertyName is nameof(StoryTextEditorWindowViewModel.SelectedLabel)
            or nameof(StoryTextEditorWindowViewModel.SelectedRoute))
            SyncStoryNavigation();
        if (e.PropertyName == nameof(StoryTextEditorWindowViewModel.SelectedRoute) && !string.IsNullOrEmpty(SceneQuery.Text))
            SceneQuery.Clear();
        if (e.PropertyName == nameof(StoryTextEditorWindowViewModel.StatusText))
            ResolveConflict.IsVisible = _vm?.CodeConflict == true;
        if (e.PropertyName == nameof(StoryTextEditorWindowViewModel.ProjectPath))
        {
            CancelSpelling();
            ClearNavigation();
            _sourceBaseline = "";
            _sourceDialogue = null;
            SetEditorText(SourceContextEditor, "");
            ReleaseStoryPreview();
        }
        if (e.PropertyName is nameof(StoryTextEditorWindowViewModel.ActiveMarkup)
            or nameof(StoryTextEditorWindowViewModel.ActiveRichText)
            or nameof(StoryTextEditorWindowViewModel.ProjectFonts)
            or nameof(StoryTextEditorWindowViewModel.ActiveSpeakerCode))
            ScheduleRichPreview();
        if (!_handlingDocumentChange && e.PropertyName == nameof(StoryTextEditorWindowViewModel.FullPlainText))
        {
            _pendingCaretOffset ??= _vm?.ConsumePendingCaretOffset();
            ScheduleEditorsSyncFromViewModel();
        }
    }

    private void ToggleStoryLabels_OnClick(object? sender, RoutedEventArgs e) =>
        SetStoryLabelsVisible(!StoryLabelsPanel.IsVisible);

    private void SetStoryLabelsVisible(bool visible)
    {
        if (StoryLabelsPanel.IsVisible == visible)
            return;

        var column = StoryLayout.ColumnDefinitions[0];
        if (!visible)
            _storyLabelsWidth = column.Width;

        StoryLabelsPanel.IsVisible = StoryLabelsSplitter.IsVisible = visible;
        column.MinWidth = visible ? 165 : 0;
        column.MaxWidth = _compactStoryLayout ? Math.Max(165, Bounds.Width * .46) : double.PositiveInfinity;
        column.Width = visible ? _storyLabelsWidth : new GridLength(0);
        StoryLayout.ColumnDefinitions[1].Width = new GridLength(visible ? 8 : 0);
    }

    private void SyncStoryNavigation()
    {
        StoryRoutes.SelectedItem = _vm?.SelectedRoute;
        StoryLabels.SelectedItem = _vm?.SelectedLabel;
    }

    private void StoryNavigation_OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_browsingScenes || _vm is not { } vm || sender is not SelectingItemsControl list || e.AddedItems.Count == 0)
            return;

        var selection = e.AddedItems[0];
        if (ReferenceEquals(selection, list == StoryRoutes ? (object?)vm.SelectedRoute : vm.SelectedLabel))
            return;

        // Wait until Avalonia has finished updating the selection before restoring or replacing it.
        Dispatcher.UIThread.Post(async () =>
        {
            if (_vm == vm && ReferenceEquals(list.SelectedItem, selection) && !ReferenceEquals(vm.SelectedLabel, selection))
                await ChangeStorySceneAsync(vm, selection);
        });
    }

    private async Task ChangeStorySceneAsync(StoryTextEditorWindowViewModel vm, object? selection, Position? destination = null, Stack<Position>? history = null)
    {
        if (_isConfirmingSceneChange || vm.IsSavingScene)
        {
            SyncStoryNavigation();
            return;
        }

        var discard = false;
        if (vm.HasUnsavedSceneChanges)
        {
            SyncStoryNavigation();
            if (Owner is not { } owner)
                return;

            var project = vm.ProjectPath;
            _isConfirmingSceneChange = true;
            try
            {
                var dialog = new SaveChangesDialog("Сохранить изменения перед переходом к другой сцене?");
                var result = await dialog.ShowDialog<SaveChangesDialogResult>(owner);
                if (_vm != vm || project != vm.ProjectPath || result == SaveChangesDialogResult.Cancel)
                    return;

                discard = result == SaveChangesDialogResult.DontSave;
                if (discard && vm.HasPendingSourceDraft)
                    DiscardSourceDraft();
                if (!discard && (!await SaveStoryAsync() || _vm != vm || project != vm.ProjectPath))
                    return;
            }
            finally
            {
                _isConfirmingSceneChange = false;
            }
        }

        RememberNavigation(vm, selection, destination, history);
        if (selection is StoryTextLabelItem label)
            vm.SelectLabel(label, discard);
        else if (selection is StoryRoute route)
            vm.SelectRoute(route, discard);
        SyncStoryNavigation();
    }

    private void RefreshDialogueAppearance()
    {
        if (!_handlingDocumentChange)
            StoryTextEditor.TextArea.TextView.Redraw();
    }

    private void OnVisualDocumentChanged(object? sender, DocumentChangeEventArgs e)
    {
        if (_isSyncingEditorText || _vm is null)
            return;
        // AvaloniaEdit invalidates the changed lines itself. A full Redraw here also
        // discards the lines used by both margins in the middle of a document update.
        _handlingDocumentChange = true;
        try { _vm.ApplyVisualEdit(e.Offset, e.RemovalLength, e.InsertedText.Text); }
        finally { _handlingDocumentChange = false; }
        if (StoryTextEditor.Text != _vm.FullPlainText)
            ScheduleEditorsSyncFromViewModel();
    }

    private void OnStoryTextEditorKeyDown(object? sender, KeyEventArgs e)
    {
        TryHandleStoryEditorKey(e);
    }

    private void OnStoryTextEditorCaretPositionChanged(object? sender, EventArgs e)
    {
        if (_isSyncingEditorText)
            return;

        RememberEditorPosition();
        _vm?.SetActiveTextOffset(StoryTextEditor.TextArea.Caret.Offset);
        RefreshFormattingState();
    }

    private void RememberEditorPosition()
    {
        var documentLength = StoryTextEditor.Document?.TextLength ?? 0;
        _lastCaretOffset = Math.Clamp(StoryTextEditor.TextArea.Caret.Offset, 0, documentLength);
        _lastSelectionStart = Math.Clamp(StoryTextEditor.SelectionStart, 0, documentLength);
        _lastSelectionLength = Math.Clamp(
            StoryTextEditor.SelectionLength,
            0,
            Math.Max(0, documentLength - _lastSelectionStart));
    }

    private void RestoreLastEditorPosition()
    {
        var documentLength = StoryTextEditor.Document?.TextLength ?? 0;
        var selectionStart = Math.Clamp(_lastSelectionStart, 0, documentLength);
        var selectionLength = Math.Clamp(_lastSelectionLength, 0, Math.Max(0, documentLength - selectionStart));

        StoryTextEditor.SelectionStart = selectionStart;
        StoryTextEditor.SelectionLength = selectionLength;
        StoryTextEditor.TextArea.Caret.Offset = Math.Clamp(_lastCaretOffset, 0, documentLength);
    }

    private void OnStoryTextEditorPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var currentPoint = e.GetCurrentPoint(StoryTextEditor);
        if (!currentPoint.Properties.IsRightButtonPressed)
            return;

        ShowStoryContextMenu(SpecialAtPointer(e), OffsetAtPointer(e));
        e.Handled = true;
    }

    private void SyncEditorsFromViewModel()
    {
        if (_vm is null)
            return;

        var replaced = StoryTextEditor.Text != _vm.FullPlainText;
        if (replaced)
        {
            RememberEditorPosition();
            SetEditorText(StoryTextEditor, _vm.FullPlainText);
        }
        if (MarkupActive && !MarkupDirty) LoadMarkup();
        SyncSourceMarkup();
        if (replaced && !_pendingCaretOffset.HasValue)
        {
            RestoreLastEditorPosition();
            _vm.SetActiveTextOffset(StoryTextEditor.CaretOffset);
        }

        if (!replaced)
            StoryTextEditor.TextArea.TextView.Redraw();
        ScheduleRichPreview();
    }

    private void ScheduleEditorsSyncFromViewModel()
    {
        if (_isEditorSyncPending)
            return;

        _isEditorSyncPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _isEditorSyncPending = false;
            SyncEditorsFromViewModel();
            ApplyPendingCaretOffset();
        }, DispatcherPriority.Background);
    }

    private void ApplyPendingCaretOffset()
    {
        if (!_pendingCaretOffset.HasValue)
            return;

        var document = StoryTextEditor.Document;
        if (document is null)
            return;

        StoryTextEditor.TextArea.Caret.Offset = Math.Clamp(_pendingCaretOffset.Value, 0, document.TextLength);
        _pendingCaretOffset = null;
    }

    private void SetEditorText(AvaloniaEdit.TextEditor editor, string text)
    {
        text ??= string.Empty;
        if (string.Equals(editor.Text, text, StringComparison.Ordinal))
            return;

        _isSyncingEditorText = true;
        try
        {
            editor.Text = text;
        }
        finally
        {
            _isSyncingEditorText = false;
        }
    }

    private async void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.M && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift))
        {
            e.Handled = true;
            TogglePanel(MarkupMode);
            return;
        }
        if (MarkupEditor.TextArea.IsFocused && e.Key == Key.Enter && !MarkupEditor.IsReadOnly)
        {
            e.Handled = true;
            if (e.KeyModifiers == KeyModifiers.Control) CommitMarkup();
            else
            {
                var start = MarkupEditor.SelectionStart;
                MarkupEditor.Document.Replace(start, MarkupEditor.SelectionLength, @"\n");
                MarkupEditor.Select(start + 2, 0);
            }
            return;
        }
        if (StoryTextEditor.TextArea.IsFocused && HandleSpellingKey(e)) return;
        if (HandleToolsKey(e) || (IsStoryEditorFocused() && TryHandleStoryEditorKey(e)))
            return;
        if (e.Key == Key.S && e.KeyModifiers == KeyModifiers.Control)
        {
            e.Handled = true;
            await SaveStoryAsync();
        }
    }

    private bool TryHandleStoryEditorKey(KeyEventArgs e)
    {
        if (_vm is null)
            return false;

        if (e.Handled)
            return true;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && HandleFormattingKey(e))
        {
            e.Handled = true;
            return true;
        }

        if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None && StoryTextEditor.TextArea.IsFocused)
        {
            InsertLineBreak();
            e.Handled = true;
            return true;
        }

        if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            AddDialogue();
            e.Handled = true;
            return true;
        }

        if (e.Key is not (Key.Back or Key.Delete) || e.KeyModifiers != KeyModifiers.None)
            return false;

        if (!StoryTextEditor.TextArea.Selection.IsEmpty)
            return false;

        var deleteForward = e.Key == Key.Delete;
        if (!_vm.DeleteDialogueBreakAtOffset(StoryTextEditor.TextArea.Caret.Offset, deleteForward, out var caretOffset))
            return false;

        if (caretOffset >= 0)
            _pendingCaretOffset = caretOffset;

        ScheduleEditorsSyncFromViewModel();
        e.Handled = true;
        return true;
    }

    private bool IsStoryEditorFocused()
    {
        return StoryTextEditor.IsKeyboardFocusWithin
               || StoryTextEditor.TextArea.IsKeyboardFocusWithin;
    }
}
