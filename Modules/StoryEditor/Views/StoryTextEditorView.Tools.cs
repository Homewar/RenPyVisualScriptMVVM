using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit.Rendering;
using RenPyVisualScriptMVVM.Modules.StoryEditor.Models;

namespace RenPyVisualScriptMVVM.Modules.StoryEditor.Views;

public partial class StoryTextEditorView
{
    private sealed class DialogueMargin(StoryTextEditorView owner, bool numbers = false, bool markup = false) : Control
    {
        public override void Render(DrawingContext context)
        {
            var editor = markup ? owner.MarkupEditor : owner.StoryTextEditor;
            var view = editor.TextArea.TextView;
            if (!view.VisualLinesValid || owner._vm is not { } vm) return;
            foreach (var line in view.VisualLines)
            {
                var offset = markup ? vm.DialogueOffset(line.FirstDocumentLine.LineNumber) : line.FirstDocumentLine.Offset;
                var y = line.VisualTop - view.ScrollOffset.Y;
                if (!numbers && line.FirstDocumentLine.LineNumber == editor.TextArea.Caret.Line)
                    context.FillRectangle(Brushes.DeepSkyBlue, new Rect(0, y, 2, line.Height));
                if (offset < 0 || (!markup && !vm.IsDialogueStart(offset))) continue;
                if (numbers)
                {
                    var number = vm.SourceLineAt(offset);
                    var label = new FormattedText(number == 0 ? "+" : number.ToString(), CultureInfo.CurrentCulture,
                        FlowDirection.LeftToRight, Typeface.Default, 12, Brushes.LightSlateGray);
                    context.DrawText(label, new Point(2, y + 3 + (view.TranslatePoint(default, this)?.Y ?? 0)));
                    continue;
                }
                var code = vm.SpeakerAtOffset(offset);
                var text = new FormattedText(vm.SpeakerTitle(code), CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight, new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold),
                    14, code == "Narrator" ? Brushes.LightSlateGray : StoryRichColorizer.ToBrush(vm.PreviewProfile.NameColor(code)))
                    { MaxTextWidth = Bounds.Width - 12, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
                context.DrawText(text, new Point(7, y + 2));
            }
        }
    }

    internal Func<string, string, System.Threading.Tasks.Task>? ShowGraph { get; set; }
    private StoryTextLabelItem? _markedScene;
    private DialogueMargin? _margin;
    private enum PickerKind { Speaker, InlineSpeaker, Commands, Font }
    private PickerKind _pickerKind;
    private bool _browsingScenes;
    private readonly List<string> _recentFonts = new();
    private string? _lastQuery;
    private int _pickerStart, _pickerLength;
    private readonly List<(string Title, Action Run)> _actions = new();

    private void InstallStoryTools()
    {
        ToolStrip.SizeChanged += (_, args) =>
        {
            var narrow = args.NewSize.Width < 855;
            Grid.SetRow(FormatToolbar, narrow ? 1 : 0);
            Grid.SetColumn(FormatToolbar, narrow ? 0 : 2);
            Grid.SetColumnSpan(FormatToolbar, narrow ? 4 : 1);
            FileLocation.IsVisible = args.NewSize.Width > (narrow ? 500 : 975);
        };
        SceneResults.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<Hit>((hit, _) =>
        {
            var block = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
            if (hit is null) return block;
            var term = SceneQuery.Text?.Trim() ?? "";
            var index = hit.Description.LastIndexOf(term, StringComparison.OrdinalIgnoreCase);
            if (index < 0 || term.Length == 0) block.Text = hit.Description;
            else
            {
                block.Inlines!.Add(new Avalonia.Controls.Documents.Run(hit.Description[..index]));
                block.Inlines.Add(new Avalonia.Controls.Documents.Run(hit.Description.Substring(index, term.Length))
                    { FontWeight = FontWeight.Bold, Foreground = Brushes.LightSkyBlue });
                block.Inlines.Add(new Avalonia.Controls.Documents.Run(hit.Description[(index + term.Length)..]));
            }
            return block;
        });
        var area = StoryTextEditor.TextArea;
        _margin = new DialogueMargin(this) { Width = 108, ClipToBounds = true, IsHitTestVisible = false };
        area.LeftMargins.Add(_margin);
        var numbers = new DialogueMargin(this, true);
        LineNumbers.Child = numbers;
        LineNumbers.PointerPressed += (_, e) =>
        {
            if (_vm == null || !area.TextView.VisualLinesValid) return;
            var y = e.GetPosition(area.TextView).Y + area.TextView.ScrollOffset.Y;
            var line = area.TextView.VisualLines.FirstOrDefault(l => y >= l.VisualTop && y < l.VisualTop + l.Height);
            if (line == null || _vm.SourceLineAt(line.FirstDocumentLine.Offset) == 0) return;
            JumpTo(line.FirstDocumentLine.Offset);
            StoryOpenScript_OnClick(null, new());
        };
        void RedrawMargins(object? sender, EventArgs args)
        {
            _margin.InvalidateVisual();
            numbers.InvalidateVisual();
        }
        area.TextView.VisualLinesChanged += RedrawMargins;
        area.TextView.ScrollOffsetChanged += RedrawMargins;
        area.TextEntering += (_, e) =>
        {
            if (e.Text != ":" || StoryTextEditor.SelectionLength != 0 || _vm?.IsDialogueStart(SelectionStart) != true) return;
            e.Handled = true;
            OpenPicker(PickerKind.InlineSpeaker);
        };
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (Picker.IsVisible && !Picker.Bounds.Contains(e.GetPosition(StoryLayout)))
                ClosePicker(false);
        }, RoutingStrategies.Tunnel);
    }

    private void RefreshLocation()
    {
        _margin?.InvalidateVisual();
        var changed = _vm?.HasUnsavedSceneChanges == true;
        DialogueNumber.Text = _vm?.DialoguePosition is { Number: > 0 } pos ? $"{pos.Number} / {pos.Total}" : "";
        if (_markedScene != _vm?.SelectedLabel) _markedScene?.MarkChanged(false);
        _markedScene = _vm?.SelectedLabel;
        _markedScene?.MarkChanged(changed);
        ResolveConflict.IsVisible = changed && _vm?.CodeConflict == true;
        ChangedDot.IsVisible = changed;
        var label = _vm?.SelectedLabel;
        LocationText.Text = label?.Name ?? "Выбрать сцену";
        FileLocation.Text = label == null ? "" : $"{Path.GetFileName(label.FilePath)}:{_vm?.ActiveSourceLine}";
        ToolTip.SetTip(LocationButton, label == null ? "Найти сцену" :
            $"{_vm?.SelectedRoute?.Name} / {label.Name} / {label.FilePath}:{_vm?.ActiveSourceLine} · Найти сцену");
        SourceToggle.Content = HasSourceDraft() ? "● Панель реплики" : "Панель реплики";
    }

    private void AddDialogueClick(object? sender, RoutedEventArgs e) => AddDialogue();
    private void AddDialogue()
    {
        if (_vm?.InsertDialogueBreakAtOffset(StoryTextEditor.CaretOffset) is not int caret || caret < 0) return;
        _pendingCaretOffset = caret;
        SyncEditorsFromViewModel();
        ApplyPendingCaretOffset();
        JumpTo(caret);
    }

    private void JumpTo(int offset, int length = 0)
    {
        offset = Math.Clamp(offset, 0, StoryTextEditor.Document.TextLength);
        StoryTextEditor.Select(offset, Math.Clamp(length, 0, StoryTextEditor.Document.TextLength - offset));
        StoryTextEditor.TextArea.Focus();
        StoryTextEditor.TextArea.Caret.BringCaretToView();
        _vm?.SetActiveTextOffset(StoryTextEditor.CaretOffset);
    }

    private void SpeakerClick(object? sender, RoutedEventArgs e) => OpenPicker(PickerKind.Speaker);
    private void CommandsClick(object? sender, RoutedEventArgs e) => OpenPicker(PickerKind.Commands);
    private void FontClick(object? sender, RoutedEventArgs e) => OpenPicker(PickerKind.Font, StoryFont);

    private void OpenPicker(PickerKind kind, Control? anchor = null)
    {
        if (_vm is not { IsSavingScene: false } vm) return;
        _pickerStart = SelectionStart;
        _pickerLength = StoryTextEditor.SelectionLength;
        var count = vm.DialogueCount(_pickerStart, _pickerLength);
        if (kind != PickerKind.Commands && count == 0) return;
        _pickerKind = kind;
        PickerTitle.Text = kind switch
        {
            PickerKind.Commands => "Команды",
            PickerKind.Font => _pickerLength == 0 ? "Шрифт для набора" : "Шрифт выделенного текста",
            _ => $"Кто говорит?  ·  Реплик: {count}"
        };
        PickerQuery.Watermark = kind switch
        {
            PickerKind.Commands => "Найти команду",
            PickerKind.Font => "Название файла или псевдоним",
            _ => "Имя или код персонажа"
        };
        var view = StoryTextEditor.TextArea.TextView;
        var point = anchor != null ? anchor.TranslatePoint(new Point(0, anchor.Bounds.Height + 3), StoryLayout)
            : kind != PickerKind.Commands && view.VisualLinesValid
            ? view.TranslatePoint(view.GetVisualPosition(StoryTextEditor.TextArea.Caret.Position, VisualYPosition.LineBottom) - view.ScrollOffset, StoryLayout)
            : null;
        Picker.Margin = new Thickness(Math.Clamp(point?.X ?? (Bounds.Width - 300) / 2, 0, Math.Max(0, Bounds.Width - 306)),
            Math.Clamp(point?.Y ?? 45, 0, Math.Max(0, Bounds.Height - 250)), 0, 0);
        _lastQuery = null;
        Picker.IsVisible = true;
        PickerQuery.Text = kind == PickerKind.InlineSpeaker ? ":" : "";
        PickerQuery.CaretIndex = PickerQuery.Text.Length;
        UpdatePicker();
        PickerQuery.Focus();
    }

    private void PickerChanged(object? sender, TextChangedEventArgs e)
    {
        if (Picker.IsVisible) UpdatePicker();
    }

    private void UpdatePicker()
    {
        if (_vm is not { } vm) return;
        var query = PickerQuery.Text ?? "";
        if (_lastQuery == query) return;
        _lastQuery = query;
        _actions.Clear();
        if (_pickerKind == PickerKind.Font)
        {
            var term = query.Trim();
            var fonts = vm.ProjectFonts
                .Where(f => f.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    vm.PreviewProfile.FontPath(f)?.Contains(term, StringComparison.OrdinalIgnoreCase) == true)
                .OrderBy(f => f.Equals(term, StringComparison.OrdinalIgnoreCase) ? -1 :
                    _recentFonts.Contains(f) ? _recentFonts.IndexOf(f) : int.MaxValue);
            foreach (var font in fonts)
            {
                var file = vm.PreviewProfile.FontPath(font);
                var title = file == null || font == file ? font : $"{font}  ·  {Path.GetFileName(file)}";
                _actions.Add((title, () =>
                {
                    _recentFonts.Remove(font);
                    _recentFonts.Insert(0, font);
                    Format("font", font);
                }));
            }
            if ("По умолчанию".Contains(term, StringComparison.OrdinalIgnoreCase))
                _actions.Insert(Math.Min(3, _actions.Count), ("По умолчанию", () => Format("font", remove: true)));
            if (vm.ImportProjectFont != null && term.Length == 0)
                _actions.Add(("Импортировать шрифт…", () => StoryImportFont_OnClick(null, new())));
            PickerTitle.Text = _actions.Count == 0 ? "Шрифт не найден" :
                _pickerLength == 0 ? "Шрифт для набора" : "Шрифт выделенного текста";
        }
        else if (_pickerKind == PickerKind.Commands)
        {
            void Add(string title, Action run)
            {
                if (title.Contains(query, StringComparison.OrdinalIgnoreCase)) _actions.Add((title, run));
            }
            Add("Поиск по сюжету", () => FindSceneClick(null, new()));
            Add("Сохранить · Ctrl+S", () => _ = SaveStoryAsync());
            Add("Открыть файл", () => StoryOpenScript_OnClick(null, new()));
            Add("Перейти в граф", () => OpenGraphClick(null, new()));
            Add("Режим разметки сцены · Ctrl+Shift+M", () => TogglePanel(MarkupMode));
            if (!MarkupActive) Add("Панель разметки реплики", () => TogglePanel(SourceToggle));
            Add("Просмотр", () => TogglePanel(PreviewToggle));
            Add("Фокус", () => TogglePanel(FocusToggle));
            if (StoryTextEditor.IsVisible)
            {
                Add("Новая реплика · Shift+Enter", AddDialogue);
                Add("Кто говорит? · Ctrl+Space", () => OpenPicker(PickerKind.Speaker));
                Add("Шрифт · Ctrl+Shift+F", () => OpenPicker(PickerKind.Font));
            }
        }
        else
        {
            foreach (var code in vm.MatchSpeakers(query.TrimStart(':')))
            {
                var name = vm.SpeakerTitle(code);
                _actions.Add((name == code || code == "Narrator" ? name : $"{name}  ·  {code}",
                    () => vm.AssignSpeaker(_pickerStart, _pickerLength, code)));
            }
        }
        PickerItems.ItemsSource = _actions.Select(a => a.Title).ToArray();
        PickerItems.SelectedIndex = _actions.Count == 0 ? -1 : 0;
        var single = _pickerKind == PickerKind.InlineSpeaker && _actions.Count == 1;
        PickerItems.IsVisible = !single;
        if (_pickerKind == PickerKind.InlineSpeaker)
            PickerTitle.Text = single ? _actions[0].Title + "   ⇥" : _actions.Count == 0 ? "Нет совпадений" : "Кто говорит?";
    }

    private void TogglePanel(Avalonia.Controls.Primitives.ToggleButton button)
    {
        button.IsChecked = button.IsChecked != true;
        if (button == MarkupMode) MarkupModeClick(button, new());
        else PanelClick(button, new());
    }

    private void PickerTapped(object? sender, TappedEventArgs e) => ClosePicker(true);
    private void ClosePicker(bool accept)
    {
        UpdatePicker();
        var index = PickerItems.SelectedIndex;
        if (accept && index < 0) return;
        Picker.IsVisible = false;
        if (StoryTextEditor.IsVisible) StoryTextEditor.TextArea.Focus();
        if (accept) _actions[index].Run();
        else if (_pickerKind == PickerKind.InlineSpeaker && PickerQuery.Text is { Length: > 0 } literal)
        {
            StoryTextEditor.Document.Insert(_pickerStart, literal);
            JumpTo(_pickerStart + literal.Length);
        }
    }

    private bool HandleToolsKey(KeyEventArgs e)
    {
        if (Picker.IsVisible)
        {
            UpdatePicker();
            if (e.Key == Key.S && e.KeyModifiers == KeyModifiers.Control)
            {
                ClosePicker(false);
                return false;
            }
            if (e.Key is Key.Up or Key.Down) MoveResult(PickerItems, e.Key);
            else if (e.Key is Key.Tab or Key.Enter or Key.Escape) ClosePicker(e.Key != Key.Escape);
            else return false;
        }
        else if (e.Key == Key.P && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift)) OpenPicker(PickerKind.Commands);
        else if (e.Key == Key.F && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && StoryTextEditor.TextArea.IsFocused) OpenPicker(PickerKind.Font);
        else if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.Control && IsStoryEditorFocused()) OpenPicker(PickerKind.Speaker);
        else if (e.KeyModifiers == KeyModifiers.Alt && e.Key is Key.Left or Key.Right) NavigateHistory(e.Key == Key.Left);
        else if (e.Key == Key.Escape && (_expanded != null || FocusToggle.IsChecked == true))
        {
            if (FocusToggle.IsChecked == true) TogglePanel(FocusToggle);
            else { _expanded = null; UpdateStoryMode(); }
            StoryTextEditor.TextArea.Focus();
        }
        else if (StoryLabels.IsKeyboardFocusWithin || (SceneQuery.IsKeyboardFocusWithin && string.IsNullOrWhiteSpace(SceneQuery.Text)))
        {
            if (e.Key is Key.Up or Key.Down)
            {
                _browsingScenes = true;
                try { MoveResult(StoryLabels, e.Key); }
                finally { _browsingScenes = false; }
            }
            else if (e.Key == Key.Enter && _vm is { } vm && StoryLabels.SelectedItem is StoryTextLabelItem scene)
            {
                if (scene == vm.SelectedLabel) StoryTextEditor.TextArea.Focus();
                else _ = ChangeStorySceneAsync(vm, scene);
            }
            else if (e.Key == Key.Escape) { SyncStoryNavigation(); StoryTextEditor.TextArea.Focus(); }
            else return false;
        }
        else if (SceneQuery.IsKeyboardFocusWithin || SceneResults.IsKeyboardFocusWithin)
        {
            if (e.Key is Key.Up or Key.Down) MoveResult(SceneResults, e.Key);
            else if (e.Key == Key.Enter) OpenSearchHit(null, null);
            else if (e.Key == Key.Escape) { SceneQuery.Clear(); StoryTextEditor.TextArea.Focus(); }
            else return false;
        }
        else return false;
        e.Handled = true;
        return true;
    }

    private static void MoveResult(ListBox list, Key key)
    {
        if (list.ItemCount == 0) return;
        list.SelectedIndex = Math.Clamp(list.SelectedIndex + (key == Key.Down ? 1 : -1), 0, list.ItemCount - 1);
        list.ScrollIntoView(list.SelectedIndex);
    }

    private async void OpenGraphClick(object? sender, RoutedEventArgs e)
    {
        if (ShowGraph is { } show && _vm?.SelectedLabel is { } scene && _vm.ProjectPath is { } root)
            await show(scene.Name, Path.Combine(root, scene.FilePath));
    }
}
