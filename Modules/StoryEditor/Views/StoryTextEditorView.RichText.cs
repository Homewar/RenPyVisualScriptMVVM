using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using RenPyVisualScriptMVVM.Modules.Editors.Services;
using RenPyVisualScriptMVVM.Modules.Editors.Services.Preview;
using RenPyVisualScriptMVVM.Modules.Editors.Services.Interfaces;
using RenPyVisualScriptMVVM.Modules.StoryEditor.Models;
using RenPyVisualScriptMVVM.Modules.StoryEditor.Services;
using Splat;

namespace RenPyVisualScriptMVVM.Modules.StoryEditor.Views;

public partial class StoryTextEditorView
{
    private const string RichClipboardFormat = "application/x-renpy-dialogue-markup";
    private readonly DispatcherTimer _previewTimer = new() { Interval = TimeSpan.FromMilliseconds(25) };
    private readonly Dictionary<string, string> _previewVariables = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Bitmap?> _previewImages = new(StringComparer.Ordinal);
    private readonly HashSet<string> _failedImages = new(StringComparer.Ordinal);
    private static readonly System.Threading.SemaphoreSlim PreviewDecoders = new(2);
    private int _previewImageVersion;
    private bool _refreshingFormatting, _previewQueued, _playing, _waiting;
    private int _revealed = int.MaxValue;
    private DateTime _nextGlyph;
    private string _sourceBaseline = "";
    private object? _sourceDialogue;
    private string? _previewProject;
    private IEditorDialogService Dialogs => Locator.Current.GetService<IEditorDialogService>() ?? new EditorDialogService();
    private Window? Owner => TopLevel.GetTopLevel(this) as Window;
    private int SelectionStart => StoryTextEditor.SelectionLength == 0 ? StoryTextEditor.CaretOffset : StoryTextEditor.SelectionStart;

    internal sealed record LayoutSettings(bool Side, bool Preview, bool Source, double BottomRatio, double SideRatio, double LabelWidth);
    private double _bottomRatio = .35, _sideRatio = .4;
    private bool _showingSplitPreview, _side;
    private bool UseSide => SideToggle.IsChecked == true && DocumentArea.Bounds.Width >= 780;

    private void SideClick(object? sender, RoutedEventArgs e) => UpdateStoryMode();

    private void CaptureSplit()
    {
        if (!_showingSplitPreview) return;
        var first = _side ? DocumentArea.ColumnDefinitions[0].Width.Value : DocumentArea.RowDefinitions[0].Height.Value;
        var last = _side ? DocumentArea.ColumnDefinitions[2].Width.Value : DocumentArea.RowDefinitions[2].Height.Value;
        if (first + last <= 0) return;
        var ratio = Math.Clamp(last / (first + last), .18, .8);
        if (_side) _sideRatio = ratio;
        else _bottomRatio = ratio;
    }

    internal LayoutSettings CaptureLayout()
    {
        CaptureSplit();
        return new(SideToggle.IsChecked == true, PreviewToggle.IsChecked == true, SourceToggle.IsChecked == true,
            _bottomRatio, _sideRatio, StoryLabelsPanel.IsVisible ? StoryLayout.ColumnDefinitions[0].Width.Value : _storyLabelsWidth.Value);
    }

    internal void RestoreLayout(LayoutSettings layout)
    {
        SideToggle.IsChecked = layout.Side;
        PreviewToggle.IsChecked = layout.Preview;
        SourceToggle.IsChecked = layout.Source;
        _bottomRatio = Math.Clamp(layout.BottomRatio, .18, .8);
        _sideRatio = Math.Clamp(layout.SideRatio, .18, .8);
        _storyLabelsWidth = new GridLength(Math.Clamp(layout.LabelWidth, 165, 600));
        StoryLayout.ColumnDefinitions[0].Width = _storyLabelsWidth;
        _showingSplitPreview = false;
        UpdateStoryMode();
    }

    private string? _expanded;
    private bool _beforeFocus;

    private void PanelClick(object? sender, RoutedEventArgs args)
    {
        if (sender == FocusToggle && FocusToggle.IsChecked == true)
        {
            _beforeFocus = StoryLabelsPanel.IsVisible;
            SetStoryLabelsVisible(false);
        }
        else
        {
            if (sender == FocusToggle || FocusToggle.IsChecked == true)
                SetStoryLabelsVisible(_beforeFocus);
            FocusToggle.IsChecked = false;
        }
        _expanded = null;
        UpdateStoryMode();
    }

    private void ExpandClick(object? sender, RoutedEventArgs args)
    {
        var panel = (sender as Button)?.Tag as string;
        _expanded = panel == _expanded ? null : panel;
        UpdateStoryMode();
    }

    private void UpdateStoryMode()
    {
        var focus = FocusToggle.IsChecked == true;
        var source = !MarkupActive && !focus && SourceToggle.IsChecked == true && _expanded != "preview";
        var preview = !focus && PreviewToggle.IsChecked == true && _expanded != "source";
        var split = preview && _expanded == null;
        CaptureSplit();
        _side = UseSide;
        Grid.SetRow(PreviewSplitter, _side ? 0 : 1);
        Grid.SetColumn(PreviewSplitter, _side ? 1 : 0);
        Grid.SetRow(StoryPreviewPanel, _side ? 0 : 2);
        Grid.SetColumn(StoryPreviewPanel, _side ? 2 : 0);
        PreviewSplitter.ResizeDirection = _side ? GridResizeDirection.Columns : GridResizeDirection.Rows;
        PreviewSplitter.Width = _side ? 6 : double.NaN;
        PreviewSplitter.Height = _side ? double.NaN : 6;
        PreviewSplitter.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch;
        PreviewSplitter.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        _showingSplitPreview = split;
        StoryTextEditor.IsVisible = !MarkupActive && _expanded == null;
        MarkupHost.IsVisible = MarkupActive && _expanded == null;
        SourceToggle.IsVisible = !MarkupActive;
        FormatToolbar.IsVisible = StoryTextEditor.IsVisible && !focus;
        if (!FormatToolbar.IsVisible) MoreButton.IsChecked = false;
        StorySourcePanel.IsVisible = source;
        StoryPreviewPanel.IsVisible = preview;
        PreviewSplitter.IsVisible = split;
        GridLength Part(bool show, double ratio) => show ? new GridLength(ratio, GridUnitType.Star) : new GridLength(0);
        var visual = _expanded != "preview";
        DocumentArea.ColumnDefinitions[0].MinWidth = split && _side ? 300 : 0;
        DocumentArea.RowDefinitions[0].MinHeight = split && !_side ? (source ? 170 : 96) : 0;
        DocumentArea.ColumnDefinitions[0].Width = Part(!_side || visual, 1 - _sideRatio);
        DocumentArea.ColumnDefinitions[1].Width = new GridLength(split && _side ? 6 : 0);
        DocumentArea.ColumnDefinitions[2].Width = Part(_side && preview, _sideRatio);
        DocumentArea.RowDefinitions[0].Height = Part(_side || visual, 1 - _bottomRatio);
        DocumentArea.RowDefinitions[1].Height = new GridLength(split && !_side ? 6 : 0);
        DocumentArea.RowDefinitions[2].Height = Part(!_side && preview, _bottomRatio);
        EditingArea.RowDefinitions[0].Height = _expanded == null ? GridLength.Star : new GridLength(0);
        // Keep the text viewport alive even when the toolbars wrap or the preview grows.
        EditingArea.RowDefinitions[0].MinHeight = visual && _expanded == null ? 88 : 0;
        EditingArea.RowDefinitions[1].MaxHeight = _expanded == "source" ? double.PositiveInfinity : 190;
        EditingArea.RowDefinitions[1].Height = source ? GridLength.Star : new GridLength(0);
        if (!preview) StopPreview();
        ScheduleRichPreview();
    }

    private void PreviewMode_OnChanged(object? sender, SelectionChangedEventArgs e) => ScheduleRichPreview();

    private void StoryFormat_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: string tag })
            Format(tag);
    }

    private void Format(string tag, string? value = null, bool remove = false, bool restoreFocus = true)
    {
        _vm?.ApplyFormatting(SelectionStart, StoryTextEditor.SelectionLength, tag, value, remove);
        RefreshFormattingState();
        if (restoreFocus)
            StoryTextEditor.TextArea.Focus();
    }

    private async void StoryImportFont_OnClick(object? sender, RoutedEventArgs e)
    {
        if (Owner is not { } owner || _vm is not { ImportProjectFont: not null } vm)
            return;
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Импорт шрифта",
            FileTypeFilter = new[] { new FilePickerFileType("TrueType and OpenType") { Patterns = new[] { "*.ttf", "*.otf", "*.ttc" } } }
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is not { } path)
            return;
        try
        {
            if (await vm.AddProjectFontAsync(path) is { } font)
                Format("font", font);
        }
        catch (Exception error) { await Dialogs.ShowMessageAsync(owner, "Импорт шрифта", error.Message); }
    }

    private void StoryStyle_OnChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_refreshingFormatting && StoryStyle?.SelectedItem is string style)
            Format("", style);
    }

    private void StoryFontSize_OnChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (!_refreshingFormatting && e.NewValue is { } value)
            Format("size", value.ToString(CultureInfo.InvariantCulture), restoreFocus: false);
    }

    private async void StoryColor_OnClick(object? sender, RoutedEventArgs e)
    {
        if (Owner is not { } owner)
            return;
        var value = await Dialogs.ShowTextInputDialogAsync(owner, "Цвет текста", "Цвет HEX", "#FFFFFF");
        if (value is not null && Regex.IsMatch(value, "^#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$"))
            Format("color", value);
    }

    private void RefreshFormattingState()
    {
        if (_vm is null || _isSyncingEditorText || StoryFontSize is null)
            return;
        _refreshingFormatting = true;
        try
        {
            var tags = _vm.FormattingAt(SelectionStart, StoryTextEditor.SelectionLength);
            BoldButton.IsChecked = tags.Any(tag => tag.Name == "b");
            ItalicButton.IsChecked = tags.Any(tag => tag.Name == "i");
            UnderlineButton.IsChecked = tags.Any(tag => tag.Name == "u");
            StrikeButton.IsChecked = tags.Any(tag => tag.Name == "s");
            var font = tags.LastOrDefault(tag => tag.Name == "font")?.Value;
            CurrentFont.Text = font == null ? "Шрифт" : Path.GetFileName(font);
            ToolTip.SetTip(StoryFont, $"{font ?? "Шрифт по умолчанию"} · Ctrl+Shift+F");
            StoryStyle.SelectedItem = tags.LastOrDefault(tag => tag.Name == "")?.Value;
            var size = tags.LastOrDefault(tag => tag.Name == "size")?.Value;
            if (StoryFontSize.IsKeyboardFocusWithin == false)
                StoryFontSize.Value = int.TryParse(size, out var parsed) ? parsed : null;
        }
        finally { _refreshingFormatting = false; }
    }

    private void StoryInsert_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control anchor)
            CreateInsertionMenu().Open(anchor);
    }

    private ContextMenu CreateInsertionMenu() => new()
    {
        ItemsSource = (MenuItem[])[Action("Новая реплика · Shift+Enter", AddDialogue), .. InsertionCommands(), .. TextEffects()]
    };

    private MenuItem[] InsertionCommands() =>
    [
        Prompt("Переменная…", "Имя переменной", "player_name", value => Regex.IsMatch(value, @"^[\p{L}_][\p{L}\p{Nd}_.]*$") ? "[" + value + "]" : null),
        Prompt("Пауза…", "Секунды", "1.5", value => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            && double.IsFinite(seconds) && seconds >= 0 ? "{w=" + seconds.ToString(CultureInfo.InvariantCulture) + "}" : null),
        Action("Ожидать нажатия", () => InsertMarkup("{w}")),
        Action("Перенос строки · Enter", InsertLineBreak),
    ];

    private MenuItem[] TextEffects() =>
    [
        Prompt("Ссылка на сцену", "Имя метки", "start", value => Regex.IsMatch(value, @"^[\p{L}_][\p{L}\p{Nd}_.]*$") ? value : null,
            formatting: "a"),
        Prompt("Скорость текста…", "Символов в секунду", "35", value => int.TryParse(value, out var speed) && speed > 0 && speed <= 500 ? "{cps=" + speed + "}" : null, "cps")
    ];

    private static MenuItem Action(string label, Action action)
    {
        var item = new MenuItem { Header = label };
        item.Click += (_, _) => action();
        return item;
    }

    private MenuItem Prompt(string label, string field, string initial, Func<string, string?> build, string? formatting = null)
    {
        var item = new MenuItem { Header = label };
        item.Click += async (_, _) =>
        {
            if (Owner is not { } owner)
                return;
            var value = await Dialogs.ShowTextInputDialogAsync(owner, label, field, initial);
            if (value is null)
                return;
            if (build(value.Trim()) is not { } markup)
                await Dialogs.ShowMessageAsync(owner, label, "Проверьте введённое значение.");
            else if (formatting is not null)
                Format(formatting, formatting == "a" ? "jump:" + value.Trim() : value.Trim());
            else
                InsertMarkup(markup);
        };
        return item;
    }

    private void InsertLineBreak()
    {
        if (StoryTextEditor.IsReadOnly || _vm is null) return;
        var start = SelectionStart;
        var length = StoryTextEditor.SelectionLength;
        if (_vm.DialogueCount(start, length) != 1 || (length > 0 && !_vm.IsEditableTextRange(start, length)))
            return;
        StoryTextEditor.Document.Replace(start, length, "\n");
        StoryTextEditor.Select(start + 1, 0);
        StoryTextEditor.TextArea.Focus();
        StoryTextEditor.TextArea.Caret.BringCaretToView();
    }

    private void InsertMarkup(string markup)
    {
        if (_vm?.InsertFormatted(SelectionStart, StoryTextEditor.SelectionLength, RichStoryText.Parse(markup)) == true)
        {
            _pendingCaretOffset = _vm.ConsumePendingCaretOffset();
            ScheduleEditorsSyncFromViewModel();
            StoryTextEditor.TextArea.Focus();
        }
    }

    private int? OffsetAtPointer(PointerEventArgs args)
    {
        var textView = StoryTextEditor.TextArea.TextView;
        if (!textView.VisualLinesValid) return null;
        var point = args.GetPosition(textView) + textView.ScrollOffset;
        var position = textView.GetPositionFloor(point);
        return position is { } hit ? StoryTextEditor.Document.GetOffset(hit.Line, hit.Column) : null;
    }

    private (int Offset, string Source)? SpecialAtPointer(PointerEventArgs args) =>
        OffsetAtPointer(args) is int offset && _vm?.SpecialAt(offset) is { } source ? (offset, source) : null;

    private static string DescribeSpecial(string source)
    {
        if (source.StartsWith('['))
            return "Переменная · " + source[1..^1];
        if (source is "{w}" or "{p}")
            return "Ожидание ввода";
        if (source.StartsWith("{w=") || source.StartsWith("{p="))
            return "Пауза · " + source[3..^1] + " s";
        return source is "\n" or "\r" or "\r\n" ? "Перенос строки" : "Элемент · " + source;
    }

    private async Task ChangeStorySpecialAsync(int offset, string source)
    {
        if (Owner is not { } owner || _vm is not { } vm)
            return;
        if (source.StartsWith('['))
        {
            var variable = await Dialogs.ShowTextInputDialogAsync(owner, "Переменная", "Выражение", source[1..^1]);
            if (variable is not null && vm.SpecialAt(offset) == source)
                vm.ChangeSpecialAt(offset, "[" + variable + "]");
        }
        else if (source.StartsWith("{w=") || source.StartsWith("{p=") || source is "{w}" or "{p}")
        {
            var duration = await Dialogs.ShowTextInputDialogAsync(owner, "Пауза", "Seconds (empty waits for input)",
                source.Length == 3 ? "" : source[3..^1]);
            if (duration is null || vm.SpecialAt(offset) != source)
                return;
            if (string.IsNullOrWhiteSpace(duration))
                vm.ChangeSpecialAt(offset, source[..2] + "}");
            else if (double.TryParse(duration, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
                double.IsFinite(seconds) && seconds >= 0)
                vm.ChangeSpecialAt(offset, source[..2] + "=" + seconds.ToString(CultureInfo.InvariantCulture) + "}");
        }
    }

    private MenuItem SelectionFormatting(RichStoryText text)
    {
        var items = new List<Control>
        {
            Action("Жирный · Ctrl+B", () => Format("b")), Action("Курсив · Ctrl+I", () => Format("i")),
            Action("Подчёркнутый · Ctrl+U", () => Format("u")), Action("Зачёркнутый", () => Format("s")),
            new Separator(),
            Prompt("Размер…", "Размер от 6 до 150", StoryFontSize.Value?.ToString() ?? "24",
                value => int.TryParse(value, out var size) && size is >= 6 and <= 150 ? size.ToString() : null, "size"),
            Action("Цвет…", () => StoryColor_OnClick(null, new())),
        };
        if (_vm?.ProjectStyles is { Count: > 0 } styles)
            items.Add(new MenuItem { Header = "Стиль", ItemsSource = styles.Select(style => Action(style, () => Format("", style))).ToArray() });
        items.Add(new Separator());
        items.AddRange(TextEffects());
        var tags = text.Runs().SelectMany(run => run.Tags).Select(tag => tag.Name).ToHashSet();
        if (tags.Count > 0)
        {
            items.Add(new Separator());
            var reset = new MenuItem { Header = "Вернуть настройки персонажа" };
            foreach (var (name, title) in new[] { ("font", "Шрифт"), ("size", "Размер"), ("color", "Цвет"), ("", "Стиль") })
                if (tags.Contains(name)) reset.Items.Add(Action(title, () => Format(name, remove: true)));
            if (reset.Items.Count > 0) items.Add(reset);
            items.Add(Action("Сбросить форматирование", () => Format("*")));
        }
        return new MenuItem { Header = "Форматирование", ItemsSource = items };
    }

    internal Control[] BuildStoryCommands((int Offset, string Source)? special = null, bool canPaste = false)
    {
        if (_vm is not { } vm) return [];
        var start = SelectionStart;
        var length = StoryTextEditor.SelectionLength;
        var editable = !StoryTextEditor.IsReadOnly && !vm.IsSavingScene;
        var replace = editable && vm.CanReplaceText(start, length);
        var commands = new List<Control>();
        void Separate()
        {
            if (commands.Count > 0) commands.Add(new Separator());
        }

        if (length > 0)
        {
            if (editable && vm.CanFormatSelection(start, length))
            {
                if (vm.ProjectFonts.Any() || vm.ImportProjectFont != null || vm.FormattingAt(start, length).Any(t => t.Name == "font"))
                    commands.Add(Action("Шрифт · Ctrl+Shift+F", () => OpenPicker(PickerKind.Font)));
                if (vm.CopyFormatted(start, length) is { } text)
                    commands.Add(SelectionFormatting(text));
            }
            Separate();
            if (replace) commands.Add(Action("Вырезать", () => _ = CopyRichAsync(cut: true)));
            commands.Add(Action("Копировать", () => _ = CopyRichAsync()));
        }
        else if (editable && vm.DialogueCount(start, 0) == 1)
        {
            if (special is { } marker && (marker.Source.StartsWith('[') || marker.Source.StartsWith("{w") || marker.Source.StartsWith("{p")))
            {
                commands.Add(Action("Изменить · " + DescribeSpecial(marker.Source), () => _ = ChangeStorySpecialAsync(marker.Offset, marker.Source)));
                Separate();
            }
            if (vm.SpeakerCodes.Count > 1)
                commands.Add(Action("Кто говорит? · Ctrl+Space", () => OpenPicker(PickerKind.Speaker)));
            if (vm.CanSplitDialogue(start))
                commands.Add(Action("Новая реплика · Shift+Enter", AddDialogue));
            if (replace) commands.Add(new MenuItem { Header = "Вставить в сюжет", ItemsSource = InsertionCommands() });
        }
        if (replace && canPaste) commands.Add(Action("Вставить из буфера", () => _ = PasteRichAsync()));
        if (editable && (vm.CanUndoRichEdit || vm.CanRedoRichEdit))
        {
            Separate();
            if (vm.CanUndoRichEdit) commands.Add(Action("Отменить · Ctrl+Z", () => vm.UndoRichEdit(false)));
            if (vm.CanRedoRichEdit) commands.Add(Action("Повторить · Ctrl+Y", () => vm.UndoRichEdit(true)));
        }
        if (commands.LastOrDefault() is Separator) commands.RemoveAt(commands.Count - 1);
        return commands.ToArray();
    }

    private async void ShowStoryContextMenu((int Offset, string Source)? special, int? offset)
    {
        if (StoryTextEditor.SelectionLength == 0 && offset is int position)
            StoryTextEditor.Select(position, 0);
        var start = SelectionStart;
        var length = StoryTextEditor.SelectionLength;
        var vm = _vm;
        var canPaste = false;
        if (vm?.CanReplaceText(start, length) == true && Owner?.Clipboard is { } clipboard)
        {
            try { canPaste = !string.IsNullOrEmpty(await clipboard.GetTextAsync()); }
            catch (Exception) { /* Clipboard may be locked by another application. */ }
        }
        if (vm != _vm || start != SelectionStart || length != StoryTextEditor.SelectionLength || Owner == null) return;
        var commands = BuildStoryCommands(special, canPaste);
        if (offset is int index && IssueAt(index) is { } issue &&
            (length == 0 || (start <= issue.Start && issue.End <= start + length)) &&
            vm?.CanReplaceText(issue.Start, issue.Word.Length) == true && !StoryTextEditor.IsReadOnly)
            OpenSpellingMenu(issue, commands);
        else if (commands.Length > 0)
            new ContextMenu { ItemsSource = commands }.Open(StoryTextEditor);
    }

    private bool HandleFormattingKey(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.B: Format("b"); return true;
            case Key.I: Format("i"); return true;
            case Key.U: Format("u"); return true;
            case Key.Z: _vm?.UndoRichEdit(e.KeyModifiers.HasFlag(KeyModifiers.Shift)); return true;
            case Key.Y: _vm?.UndoRichEdit(redo: true); return true;
            case Key.X when StoryTextEditor.SelectionLength > 0: _ = CopyRichAsync(cut: true); return true;
            case Key.C when StoryTextEditor.SelectionLength > 0: _ = CopyRichAsync(); return true;
            case Key.V: _ = PasteRichAsync(); return true;
            default: return false;
        }
    }

    private async Task CopyRichAsync(bool cut = false)
    {
        if (Owner?.Clipboard is not { } clipboard || StoryTextEditor.SelectionLength == 0)
            return;
        try
        {
            var start = SelectionStart;
            var original = StoryTextEditor.SelectedText;
            var model = _vm;
            var rich = model?.CopyFormatted(StoryTextEditor.SelectionStart, StoryTextEditor.SelectionLength);
            if (rich is null)
            {
                if (cut) return;
                await clipboard.SetTextAsync(StoryTextEditor.SelectedText);
                return;
            }
            var content = new DataObject();
            content.Set(DataFormats.Text, rich.Text);
            content.Set(RichClipboardFormat, rich.ToRenPy());
            await clipboard.SetDataObjectAsync(content);
            if (cut && _vm == model && SelectionStart == start && StoryTextEditor.SelectedText == original && _vm is { IsSavingScene: false })
                StoryTextEditor.SelectedText = "";
        }
        catch (Exception error) { if (Owner is { } owner) await Dialogs.ShowMessageAsync(owner, "Копировать", error.Message); }
    }

    private async Task PasteRichAsync()
    {
        if (Owner?.Clipboard is not { } clipboard)
            return;
        try
        {
            if (await clipboard.GetDataAsync(RichClipboardFormat) is string markup)
                InsertMarkup(markup);
            else if (await clipboard.GetTextAsync() is { } text)
            {
                var offset = SelectionStart;
                var normalized = text.ReplaceLineEndings("\n");
                StoryTextEditor.Document.Replace(offset, StoryTextEditor.SelectionLength, normalized);
                StoryTextEditor.Select(offset + normalized.Length, 0);
            }
        }
        catch (Exception error) { if (Owner is { } owner) await Dialogs.ShowMessageAsync(owner, "Вставить из буфера", error.Message); }
    }

    private bool HasSourceDraft() => SourceContextEditor is not null && (SourceContextEditor.Text ?? "") != _sourceBaseline;

    private void SyncSourceMarkup()
    {
        if (_vm is null || HasSourceDraft())
            return;
        _sourceBaseline = _vm.ActiveMarkup;
        _sourceDialogue = _vm.DraftOwner;
        SourceTitle.Text = $"{_vm.SpeakerTitle(_vm.ActiveSpeakerCode)} · реплика {_vm.DialoguePosition.Number} · строка {_vm.ActiveSourceLine}";
        SourceContextEditor.IsEnabled = _sourceDialogue is not null;
        SetEditorText(SourceContextEditor, _sourceBaseline);
        SourceDraftNotice.Text = "";
    }

    private void StoryApplySource_OnClick(object? sender, RoutedEventArgs e) => ApplySourceDraft();

    private void ApplySourceDraft()
    {
        if (_vm is null)
            return;
        if (!HasSourceDraft()) return;
        var start = _vm.DraftOffset(_sourceDialogue);
        var previousLength = _vm.FullPlainText.Length;
        if (_vm.ApplyDraft(_sourceDialogue, _sourceBaseline, SourceContextEditor.Text ?? ""))
        {
            var delta = _vm.FullPlainText.Length - previousLength;
            if (delta != 0 && start < SelectionStart && _sourceDialogue != _vm.DraftOwner)
            {
                var offset = SelectionStart + delta;
                var length = StoryTextEditor.SelectionLength;
                SetEditorText(StoryTextEditor, _vm.FullPlainText);
                offset = Math.Clamp(offset, 0, _vm.FullPlainText.Length);
                StoryTextEditor.Select(offset, Math.Min(length, _vm.FullPlainText.Length - offset));
            }
            _sourceBaseline = SourceContextEditor.Text ?? "";
            _vm.HasPendingSourceDraft = false;
            SyncSourceMarkup();
            RefreshLocation();
        }
        else
        {
            SourceToggle.IsChecked = true;
            PanelClick(SourceToggle, new RoutedEventArgs());
            SourceDraftNotice.Text = _vm.StatusText;
            SourceContextEditor.TextArea.Focus();
        }
    }

    private async void CopyDraftClick(object? sender, RoutedEventArgs args)
    {
        if (Owner?.Clipboard is not { } clipboard) return;
        try { await clipboard.SetTextAsync(SourceContextEditor.Text ?? ""); }
        catch (Exception ex) { SourceDraftNotice.Text = ex.Message; }
    }

    private void ReturnToDraft(object? sender, RoutedEventArgs e)
    {
        if (_vm?.DraftOffset(_sourceDialogue) is not >= 0) return;
        _expanded = null;
        UpdateStoryMode();
        JumpTo(_vm.DraftOffset(_sourceDialogue));
    }

    private void StoryDiscardSource_OnClick(object? sender, RoutedEventArgs e) => DiscardSourceDraft();

    private void DiscardSourceDraft()
    {
        if (_vm is not { } vm)
            return;
        if (MarkupActive) LoadMarkup();
        _sourceBaseline = vm.ActiveMarkup;
        vm.HasPendingSourceDraft = false;
        SetEditorText(SourceContextEditor, _sourceBaseline);
        SyncSourceMarkup();
        RefreshLocation();
    }

    internal async Task<bool> SaveStoryAsync()
    {
        if (_vm is not { } vm || vm.IsSavingScene) return false;
        if (MarkupActive && !CommitMarkup()) return false;
        if (HasSourceDraft()) ApplySourceDraft();
        var position = vm.SelectedLabel is { } scene ? new Position(scene, SelectionStart, StoryTextEditor.SelectionLength,
            Scroll: StoryTextEditor.VerticalOffset) : null;
        if (vm.HasPendingSourceDraft || !vm.SaveAllCmd.CanExecute(null)) return false;
        await vm.SaveAllCmd.ExecuteAsync(null);
        if (_vm == vm && position != null && !vm.HasUnsavedSceneChanges && vm.SelectedLabel?.Name == position.Scene.Name
            && vm.SelectedLabel.FilePath == position.Scene.FilePath)
            RestoreLocation(position);
        return _vm == vm && !vm.HasUnsavedSceneChanges;
    }

    private async void StorySave_OnClick(object? sender, RoutedEventArgs e) => await SaveStoryAsync();

    private void StoryCue_OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: StorySceneCue cue } &&
            _vm?.SelectedLabel is { } label && _vm.ProjectPath is { } root)
            Locator.Current.GetService<IEditorNavigationService>()?.NavigateTo(Path.Combine(root, label.FilePath), cue.Line);
    }

    private void StoryOpenScript_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_vm?.SelectedLabel is { } label && _vm.ProjectPath is { } root)
            Locator.Current.GetService<IEditorNavigationService>()?.NavigateTo(Path.Combine(root, label.FilePath), _vm.ActiveSourceLine);
    }

    private void ScheduleRichPreview()
    {
        if (_previewQueued)
            return;
        _previewQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _previewQueued = false;
            if (!this.IsAttachedToVisualTree())
                return;
            ReadMarkupPreview();
            SyncSourceMarkup();
            RefreshFormattingState();
            if (_playing)
                StopPreview();
            RenderPreview();
        }, DispatcherPriority.Background);
    }

    private void RenderPreview()
    {
        if (_vm is not { } vm || StoryPreviewPanel?.IsVisible != true)
            return;
        var profile = vm.PreviewProfile;
        _richColorizer.Fonts.Project = vm.ProjectPath;
        if (_previewProject != vm.ProjectPath)
        {
            if (_previewProject is not null)
                _previewVariables.Clear();
            _previewProject = vm.ProjectPath;
            ClearImages();
        }
        var sceneBackground = profile.BackgroundAt(vm.ActiveSourceLine);
        var kind = PreviewMode.SelectedIndex == 5
            ? (string.IsNullOrEmpty(sceneBackground) ? 1 : 2)
            : PreviewMode.SelectedIndex;
        PreviewStage.Width = profile.Width;
        PreviewStage.Height = kind >= 2 ? profile.Height : profile.TextboxHeight;
        var boxTop = kind >= 3 ? 0 : Math.Max(0, PreviewStage.Height - profile.TextboxHeight);
        PlacePreview(PreviewBackground, 0, 0, profile.Width, PreviewStage.Height);
        var background = kind >= 2 ? sceneBackground : null;
        PreviewBackground.Source = LoadPreviewImage(background);
        PlacePreview(PreviewDialogueBackground, 0, boxTop, profile.Width, kind >= 3 ? profile.Height : profile.TextboxHeight);
        PreviewDialogueBackground.IsVisible = kind != 0;
        PlacePreview(PreviewTextbox, 0, boxTop, profile.Width, profile.TextboxHeight);
        PreviewTextbox.Source = kind is 1 or 2 ? LoadPreviewImage(profile.TextboxImage) : null;
        var inherited = profile.Inherited(vm.ActiveSpeakerCode);
        PreviewSpeaker.Text = vm.ActiveSpeakerCode == "Narrator" ? "" : profile.SpeakerName(vm.ActiveSpeakerCode);
        PreviewSpeaker.IsVisible = kind is 1 or 2 && !string.IsNullOrWhiteSpace(PreviewSpeaker.Text);
        PreviewSpeaker.Foreground = StoryRichColorizer.ToBrush(profile.NameColor(vm.ActiveSpeakerCode));
        PreviewSpeaker.FontSize = inherited.Size;
        Canvas.SetLeft(PreviewSpeaker, profile.NameX);
        Canvas.SetTop(PreviewSpeaker, boxTop + profile.NameY);
        PreviewText.Width = profile.DialogueWidth;
        Canvas.SetLeft(PreviewText, profile.DialogueX);
        var textTop = kind is 0 or 3 or 4 ? 32 : boxTop + profile.DialogueY;
        if (PreviewSpeaker.IsVisible)
        {
            // Project coordinates may assume a separate namebox. Reserve the actual
            // rendered name height in our shared canvas before placing the first line.
            PreviewSpeaker.Measure(Size.Infinity);
            var gap = Math.Max(4, Math.Ceiling(PreviewSpeaker.FontSize * .2));
            textTop = Math.Max(textTop, Canvas.GetTop(PreviewSpeaker) + PreviewSpeaker.DesiredSize.Height + gap);
        }
        Canvas.SetTop(PreviewText, textTop);
        PreviewText.Inlines?.Clear();
        var missing = new HashSet<string>();
        if (kind == 4)
        {
            var choices = vm.PreviewChoices();
            foreach (var choice in choices.Count > 0 ? choices : new[] { "В этой сцене нет выбора" })
                PreviewText.Inlines?.Add(new Run(choice + "\n\n")
                {
                    Foreground = Brushes.White, FontSize = inherited.Size,
                    FontFamily = _richColorizer.Fonts.Find(inherited.Font, profile) ?? FontFamily.Default
                });
        }
        else if (kind == 3)
        {
            foreach (var (speaker, dialogue) in vm.PreviousDialogues())
            {
                if (speaker != "Narrator")
                    PreviewText.Inlines?.Add(new Run(profile.SpeakerName(speaker) + ": ") { Foreground = StoryRichColorizer.ToBrush(profile.NameColor(speaker)), FontSize = inherited.Size });
                AppendDialogue(dialogue, profile.Inherited(speaker), int.MaxValue);
                PreviewText.Inlines?.Add(new Run("\n\n") { FontSize = inherited.Size });
            }
            if (vm.ActiveSpeakerCode != "Narrator")
                PreviewText.Inlines?.Add(new Run(PreviewSpeaker.Text + ": ") { Foreground = PreviewSpeaker.Foreground, FontSize = inherited.Size });
        }

        if (kind != 4 && PreviewDialogue is { } active)
            AppendDialogue(active, inherited, _revealed);

        void AppendDialogue(RichStoryText rich, DialogueAppearance baseline, int reveal)
        {
            foreach (var run in rich.Runs().TakeWhile(run => run.Start < reveal))
            {
                var style = profile.Resolve(baseline, run.Tags);
                var family = _richColorizer.Fonts.Find(style.Font, profile);
                if (family is null && style.Font is { } font)
                    missing.Add(font);
                var content = run.Special is null
                    ? rich.Text.Substring(run.Start, Math.Min(run.Length, reveal - run.Start))
                    : RenderSpecial(run.Special);
                var span = new Run(content)
                {
                    Foreground = StoryRichColorizer.ToBrush(style.Color), FontSize = style.Size,
                    FontFamily = family ?? FontFamily.Default, FontWeight = style.Bold ? FontWeight.Bold : FontWeight.Normal,
                    FontStyle = style.Italic ? FontStyle.Italic : FontStyle.Normal,
                    TextDecorations = StoryRichColorizer.Decorations(run.Tags.Select(tag => tag.Name))
                };
                PreviewText.Inlines?.Add(span);
            }
        }
        var description = string.IsNullOrEmpty(background) ? "Предпросмотр"
            : _failedImages.Contains(background) ? $"Не удалось показать фон {Path.GetFileName(background)}"
            : PreviewBackground.Source == null ? "Загрузка фона…"
            : (StoryBackgrounds.IsVideo(background) ? "Кадр из " : "Фон · ") + Path.GetFileName(background);
        PreviewNotice.Text = description + " · динамические эффекты могут отличаться" +
            (_previewVariables.Count == 0 ? "" : " · тестовые значения: " + string.Join(", ", _previewVariables.Keys)) +
            (missing.Count == 0 ? "" : " · недоступен шрифт: " + string.Join(", ", missing));
    }

    private string RenderSpecial(string value)
    {
        if (value is "\n" or "\r" or "\r\n")
            return "\n";
        if (!value.StartsWith('['))
            return "";
        var expression = value[1..^1];
        return _previewVariables.GetValueOrDefault(expression, value);
    }

    private static void PlacePreview(Control control, double x, double y, double width, double height)
    {
        Canvas.SetLeft(control, x);
        Canvas.SetTop(control, y);
        control.Width = width;
        control.Height = height;
    }

    private Bitmap? LoadPreviewImage(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        if (_previewImages.TryGetValue(path, out var cached))
            return cached;
        if (_previewImages.Count >= 8)
            ClearImages();
        _previewImages[path] = null;
        _ = DecodePreviewImageAsync(path, _previewImageVersion);
        return null;
    }

    private async Task DecodePreviewImageAsync(string path, int version)
    {
        Bitmap? decoded = null;
        await PreviewDecoders.WaitAsync();
        try
        {
            if (version != _previewImageVersion)
                return;
            decoded = await Task.Run(() =>
            {
                if (StoryBackgrounds.IsVideo(path))
                    return VideoFramePreview.Capture(path, default, 960).Bitmap;
                using var stream = File.OpenRead(path);
                return Bitmap.DecodeToWidth(stream, 960);
            });
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine($"Story preview failed for {path}: {error}");
        }
        finally { PreviewDecoders.Release(); }
        if (version != _previewImageVersion)
        {
            decoded?.Dispose();
            return;
        }

        if (decoded == null) _failedImages.Add(path);
        _previewImages[path] = decoded;
        RenderPreview();
    }

    private void ClearImages()
    {
        _previewImageVersion++;
        PreviewBackground.Source = null;
        PreviewTextbox.Source = null;
        foreach (var bitmap in _previewImages.Values)
            bitmap?.Dispose();
        _previewImages.Clear();
        _failedImages.Clear();
    }

    private void ReleaseStoryPreview()
    {
        StopPreview();
        ClearImages();
        // Avalonia can measure the old runs on reattach before ScheduleRichPreview runs.
        // Drop references to the project's typefaces before unregistering the collection.
        PreviewText.Inlines?.Clear();
        StoryTextEditor.TextArea.TextView.Redraw();
        _richColorizer.Fonts.Clear();
    }

    private async void PreviewVariable_OnClick(object? sender, RoutedEventArgs e)
    {
        if (Owner is not { } owner)
            return;
        var name = await Dialogs.ShowTextInputDialogAsync(owner, "Тестовая переменная", "Имя", "player_name");
        if (string.IsNullOrWhiteSpace(name))
            return;
        var value = await Dialogs.ShowTextInputDialogAsync(owner, "Тестовая переменная", "Значение", "");
        if (value is not null)
        {
            _previewVariables[name.Trim()] = value;
            RenderPreview();
        }
    }

    private double _previewZoom = 1;

    private void PreviewZoom_OnChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        _previewZoom = e.NewValue;
        ApplyPreviewZoom();
    }

    private void PreviewPanel_OnSizeChanged(object? sender, SizeChangedEventArgs e) => ApplyPreviewZoom();

    private void ApplyPreviewZoom()
    {
        if (PreviewViewport is not null && StoryPreviewPanel.Bounds.Width > 20)
            PreviewViewport.MaxWidth = (StoryPreviewPanel.Bounds.Width - 16) * _previewZoom;
    }

    private void PreviewPlay_OnClick(object? sender, RoutedEventArgs e)
    {
        if (PreviewDialogue is null)
            return;
        if (_playing) { PreviewReveal_OnClick(sender, e); return; }
        PlayButton.Content = "■ Стоп";
        _playing = true;
        _waiting = false;
        _revealed = 0;
        _nextGlyph = DateTime.UtcNow;
        PreviewContinue.IsVisible = false;
        _previewTimer.Tick -= AdvancePreview;
        _previewTimer.Tick += AdvancePreview;
        _previewTimer.Start();
        RenderPreview();
    }

    private void PreviewReveal_OnClick(object? sender, RoutedEventArgs e)
    {
        StopPreview();
        RenderPreview();
    }

    private void PreviewContinue_OnClick(object? sender, RoutedEventArgs e)
    {
        _waiting = false;
        PreviewContinue.IsVisible = false;
    }

    private void StopPreview()
    {
        _previewTimer.Stop();
        _playing = _waiting = false;
        if (PlayButton != null) PlayButton.Content = "▶ Пуск";
        _revealed = int.MaxValue;
        if (PreviewContinue is not null)
            PreviewContinue.IsVisible = false;
    }

    private void AdvancePreview(object? sender, EventArgs e)
    {
        if (_vm is null || _waiting || DateTime.UtcNow < _nextGlyph || PreviewDialogue is not { } rich)
            return;
        if (_revealed >= rich.Text.Length)
        {
            StopPreview();
            return;
        }
        var run = rich.Runs().FirstOrDefault(item => item.Start <= _revealed && _revealed < item.Start + item.Length);
        _revealed += char.IsHighSurrogate(rich.Text[_revealed]) && _revealed + 1 < rich.Text.Length ? 2 : 1;
        var speed = _vm.PreviewProfile.Speed;
        var cps = run?.Tags.LastOrDefault(tag => tag.Name == "cps")?.Value;
        if (double.TryParse(cps, NumberStyles.Float, CultureInfo.InvariantCulture, out var selected) && double.IsFinite(selected) && selected > 0)
            speed = selected;
        var delay = speed <= 0 ? 0 : 1000 / speed;
        if (run?.Special is "{w}" or "{p}")
            PreviewContinue.IsVisible = _waiting = true;
        else if (run?.Special is { } special && Regex.Match(special, @"^\{[wp]=(\d+(?:\.\d+)?)\}$") is { Success: true } pause
                 && double.TryParse(pause.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && double.IsFinite(seconds))
            delay += Math.Clamp(seconds, 0, 3600) * 1000;
        _nextGlyph = DateTime.UtcNow.AddMilliseconds(delay);
        RenderPreview();
    }
}
