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
    private static readonly System.Threading.SemaphoreSlim PreviewDecoders = new(2);
    private int _previewImageVersion;
    private bool _refreshingFormatting, _previewQueued, _playing, _waiting;
    private int _revealed = int.MaxValue;
    private DateTime _nextGlyph;
    private string _sourceBaseline = "";
    private (Guid Fragment, int Segment)? _sourceDialogue;
    private string? _previewProject;
    private IEditorDialogService Dialogs => Locator.Current.GetService<IEditorDialogService>() ?? new EditorDialogService();
    private Window? Owner => TopLevel.GetTopLevel(this) as Window;
    private int SelectionStart => StoryTextEditor.SelectionLength == 0 ? StoryTextEditor.CaretOffset : StoryTextEditor.SelectionStart;

    private GridLength _previewHeight = new(.55, GridUnitType.Star);
    private GridLength _visualHeight = GridLength.Star;
    private bool _showingSplitPreview;

    private void StoryMode_OnChanged(object? sender, SelectionChangedEventArgs args) => UpdateStoryMode();

    private void UpdateStoryMode()
    {
        if (StoryMode is null || PreviewSplitter is null)
            return;
        var mode = StoryMode.SelectedIndex;
        var split = mode is 0 or 3;
        if (_showingSplitPreview)
        {
            _visualHeight = DocumentArea.RowDefinitions[0].Height;
            _previewHeight = DocumentArea.RowDefinitions[2].Height;
        }
        _showingSplitPreview = split;
        StoryTextEditor.IsVisible = split || mode == 4;
        FormatToolbar.IsVisible = StoryTextEditor.IsVisible;
        StorySourcePanel.IsVisible = mode is 2 or 3 || HasSourceDraft();
        StoryPreviewPanel.IsVisible = split || mode == 1;
        PreviewSplitter.IsVisible = split;
        DocumentArea.RowDefinitions[0].Height = split ? _visualHeight :
            mode == 1 ? new GridLength(StorySourcePanel.IsVisible ? 150 : 0) : GridLength.Star;
        EditingArea.RowDefinitions[0].Height = StoryTextEditor.IsVisible ? GridLength.Star : new GridLength(0);
        EditingArea.RowDefinitions[1].Height = mode == 2 ? GridLength.Star : StorySourcePanel.IsVisible ? new GridLength(150) : new GridLength(0);
        DocumentArea.RowDefinitions[1].Height = new GridLength(split ? 6 : 0);
        DocumentArea.RowDefinitions[2].Height = split ? _previewHeight : mode == 1 ? GridLength.Star : new GridLength(0);
        if (!StoryPreviewPanel.IsVisible)
            StopPreview();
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
        StoryTextEditor.TextArea.TextView.Redraw();
        RefreshFormattingState();
        if (restoreFocus)
            StoryTextEditor.TextArea.Focus();
    }

    private void StoryFont_OnChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_refreshingFormatting && StoryFont?.SelectedItem is string font)
            Format("font", font);
    }

    private async void StoryImportFont_OnClick(object? sender, RoutedEventArgs e)
    {
        if (Owner is not { } owner || _vm is not { ImportProjectFont: not null } vm)
            return;
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import project font",
            FileTypeFilter = new[] { new FilePickerFileType("TrueType and OpenType") { Patterns = new[] { "*.ttf", "*.otf", "*.ttc" } } }
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is not { } path)
            return;
        try
        {
            if (await vm.AddProjectFontAsync(path) is { } font)
                Format("font", font);
        }
        catch (Exception error) { await Dialogs.ShowMessageAsync(owner, "Import project font", error.Message); }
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
        var value = await Dialogs.ShowTextInputDialogAsync(owner, "Text color", "Hex color", "#FFFFFF");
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
            StoryFont.SelectedItem = tags.LastOrDefault(tag => tag.Name == "font")?.Value;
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
        ItemsSource = new[]
        {
            Action("New dialogue · Shift+Enter", () =>
            {
                if (_vm is not null && _vm.InsertDialogueBreakAtOffset(StoryTextEditor.CaretOffset) is var caret && caret >= 0)
                {
                    _pendingCaretOffset = caret;
                    ScheduleEditorsSyncFromViewModel();
                }
            }),
            Prompt("Variable…", "Variable name", "player_name", value => Regex.IsMatch(value, @"^[\p{L}_][\p{L}\p{Nd}_.]*$") ? "[" + value + "]" : null),
            Prompt("Pause…", "Seconds", "1.5", value => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                && double.IsFinite(seconds) && seconds >= 0 ? "{w=" + seconds.ToString(CultureInfo.InvariantCulture) + "}" : null),
            Action("Wait for click", () => InsertMarkup("{w}")),
            Action("Line break", () => InsertMarkup("\n")),
            Prompt("Link to label", "Label name", "start", value => Regex.IsMatch(value, @"^[\p{L}_][\p{L}\p{Nd}_.]*$") ? value : null,
                formatting: "a"),
            Prompt("Text speed…", "Characters per second", "35", value => int.TryParse(value, out var speed) && speed > 0 && speed <= 500 ? "{cps=" + speed + "}" : null, "cps")
        }
    };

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
                await Dialogs.ShowMessageAsync(owner, label, "Enter a valid value.");
            else if (formatting is not null)
                Format(formatting, formatting == "a" ? "jump:" + value.Trim() : value.Trim());
            else
                InsertMarkup(markup);
        };
        return item;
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

    private (int Offset, string Source)? SpecialAtPointer(PointerEventArgs args)
    {
        if (_vm is null)
            return null;
        var textView = StoryTextEditor.TextArea.TextView;
        var point = args.GetPosition(textView) + textView.ScrollOffset;
        var position = textView.GetPositionFloor(point);
        if (position is not { } hit)
            return null;
        var offset = StoryTextEditor.Document.GetOffset(hit.Line, hit.Column);
        return _vm.SpecialAt(offset) is { } source ? (offset, source) : null;
    }

    private static string DescribeSpecial(string source)
    {
        if (source.StartsWith('['))
            return "Variable ? " + source[1..^1];
        if (source is "{w}" or "{p}")
            return "Wait for input";
        if (source.StartsWith("{w=") || source.StartsWith("{p="))
            return "Pause ? " + source[3..^1] + " s";
        return source is "\n" or "\r" or "\r\n" ? "Line break" : "Special element ? " + source;
    }

    private async Task ChangeStorySpecialAsync(int offset, string source)
    {
        if (Owner is not { } owner || _vm is not { } vm)
            return;
        if (source.StartsWith('['))
        {
            var variable = await Dialogs.ShowTextInputDialogAsync(owner, "Variable", "Expression", source[1..^1]);
            if (variable is not null && vm.SpecialAt(offset) == source)
                vm.ChangeSpecialAt(offset, "[" + variable + "]");
        }
        else if (source.StartsWith("{w=") || source.StartsWith("{p=") || source is "{w}" or "{p}")
        {
            var duration = await Dialogs.ShowTextInputDialogAsync(owner, "Pause", "Seconds (empty waits for input)",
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

    private void ShowStoryContextMenu((int Offset, string Source)? special)
    {
        if (special is { } marker && (marker.Source.StartsWith('[') || marker.Source.StartsWith("{w") || marker.Source.StartsWith("{p")))
        {
            new ContextMenu { ItemsSource = new[] { Action(DescribeSpecial(marker.Source) + "?",
                () => _ = ChangeStorySpecialAsync(marker.Offset, marker.Source)) } }.Open(StoryTextEditor);
            return;
        }
        new ContextMenu
        {
            ItemsSource = new[]
            {
                Action("Bold", () => Format("b")), Action("Italic", () => Format("i")),
                Action("Underline", () => Format("u")), Action("Clear formatting", () => Format("*")),
                new MenuItem
                {
                    Header = "Use inherited",
                    ItemsSource = new[] { Action("Font", () => Format("font", remove: true)),
                        Action("Size", () => Format("size", remove: true)), Action("Color", () => Format("color", remove: true)) }
                },
                new MenuItem { Header = "Insert", ItemsSource = CreateInsertionMenu().ItemsSource },
                Action("Copy", () => _ = CopyRichAsync()), Action("Paste", () => _ = PasteRichAsync())
            }
        }.Open(StoryTextEditor);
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
            case Key.C when StoryTextEditor.SelectionLength > 0: _ = CopyRichAsync(); return true;
            case Key.V: _ = PasteRichAsync(); return true;
            default: return false;
        }
    }

    private async Task CopyRichAsync()
    {
        if (Owner?.Clipboard is not { } clipboard || StoryTextEditor.SelectionLength == 0)
            return;
        try
        {
            var rich = _vm?.CopyFormatted(StoryTextEditor.SelectionStart, StoryTextEditor.SelectionLength);
            if (rich is null)
            {
                await clipboard.SetTextAsync(StoryTextEditor.SelectedText);
                return;
            }
            var content = new DataObject();
            content.Set(DataFormats.Text, rich.Text);
            content.Set(RichClipboardFormat, rich.ToRenPy());
            await clipboard.SetDataObjectAsync(content);
        }
        catch (Exception error) { if (Owner is { } owner) await Dialogs.ShowMessageAsync(owner, "Copy", error.Message); }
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
                var normalized = text.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');
                StoryTextEditor.Document.Replace(offset, StoryTextEditor.SelectionLength, normalized);
                StoryTextEditor.Select(offset + normalized.Length, 0);
            }
        }
        catch (Exception error) { if (Owner is { } owner) await Dialogs.ShowMessageAsync(owner, "Paste", error.Message); }
    }

    private bool HasSourceDraft() => SourceContextEditor is not null && (SourceContextEditor.Text ?? "") != _sourceBaseline;

    private void SyncSourceMarkup()
    {
        if (_vm is null || HasSourceDraft())
            return;
        _sourceBaseline = _vm.ActiveMarkup;
        _sourceDialogue = _vm.ActiveDialogueKey;
        SetEditorText(SourceContextEditor, _sourceBaseline);
        SourceDraftNotice.Text = "";
    }

    private void StoryApplySource_OnClick(object? sender, RoutedEventArgs e) => ApplySourceDraft();

    private void ApplySourceDraft()
    {
        if (_vm is null)
            return;
        if (_sourceDialogue != _vm.ActiveDialogueKey)
        {
            SourceDraftNotice.Text = "Select the dialogue the draft belongs to before applying it.";
            return;
        }
        if (_vm.ApplyActiveMarkup(SourceContextEditor.Text ?? ""))
        {
            _sourceBaseline = SourceContextEditor.Text ?? "";
            _vm.HasPendingSourceDraft = false;
            SyncSourceMarkup();
        }
        else
            SourceDraftNotice.Text = _vm.StatusText;
    }

    private void StoryDiscardSource_OnClick(object? sender, RoutedEventArgs e) => DiscardSourceDraft();

    private void DiscardSourceDraft()
    {
        if (_vm is not { } vm)
            return;
        _sourceBaseline = vm.ActiveMarkup;
        vm.HasPendingSourceDraft = false;
        SetEditorText(SourceContextEditor, _sourceBaseline);
        SyncSourceMarkup();
    }

    private async void StorySave_OnClick(object? sender, RoutedEventArgs e)
    {
        if (HasSourceDraft())
        {
            SourceDraftNotice.Text = "Apply the Source draft before saving.";
            return;
        }
        if (_vm is { } vm && vm.SaveAllCmd.CanExecute(null))
            await vm.SaveAllCmd.ExecuteAsync(null);
    }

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
            SyncSourceMarkup();
            RefreshFormattingState();
            StoryTextEditor.TextArea.TextView.Redraw();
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
        var kind = PreviewMode.SelectedIndex;
        PreviewStage.Width = profile.Width;
        PreviewStage.Height = kind >= 2 ? profile.Height : profile.TextboxHeight;
        var boxTop = kind >= 3 ? 0 : Math.Max(0, PreviewStage.Height - profile.TextboxHeight);
        PlacePreview(PreviewBackground, 0, 0, profile.Width, PreviewStage.Height);
        var background = kind >= 2 ? profile.BackgroundAt(vm.ActiveSourceLine) : null;
        PreviewBackground.Source = LoadPreviewImage(background);
        PlacePreview(PreviewDialogueBackground, 0, boxTop, profile.Width, kind >= 3 ? profile.Height : profile.TextboxHeight);
        PreviewDialogueBackground.IsVisible = kind != 0;
        PlacePreview(PreviewTextbox, 0, boxTop, profile.Width, profile.TextboxHeight);
        PreviewTextbox.Source = kind is 1 or 2 ? LoadPreviewImage(profile.TextboxImage) : null;
        var inherited = profile.Inherited(vm.ActiveSpeakerCode);
        PreviewSpeaker.Text = vm.ActiveSpeakerCode == "Narrator" ? "" : profile.SpeakerName(vm.ActiveSpeakerCode);
        PreviewSpeaker.IsVisible = kind is 1 or 2;
        PreviewSpeaker.Foreground = StoryRichColorizer.ToBrush(profile.NameColor(vm.ActiveSpeakerCode));
        PreviewSpeaker.FontSize = inherited.Size;
        Canvas.SetLeft(PreviewSpeaker, profile.NameX);
        Canvas.SetTop(PreviewSpeaker, boxTop + profile.NameY);
        PreviewText.Width = profile.DialogueWidth;
        Canvas.SetLeft(PreviewText, profile.DialogueX);
        Canvas.SetTop(PreviewText, kind is 0 or 3 or 4 ? 32 : boxTop + profile.DialogueY);
        PreviewText.Inlines?.Clear();
        var missing = new HashSet<string>();
        if (kind == 4)
        {
            var choices = vm.PreviewChoices();
            foreach (var choice in choices.Count > 0 ? choices : new[] { "No choices in this scene" })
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

        if (kind != 4 && vm.ActiveRichText is { } active)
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
        PreviewNotice.Text = "Static preview · dynamic screens and effects may differ" +
            (missing.Count == 0 ? "" : " · font unavailable: " + string.Join(", ", missing));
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
                using var stream = File.OpenRead(path);
                return Bitmap.DecodeToWidth(stream, 720);
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException) { }
        finally { PreviewDecoders.Release(); }
        if (version != _previewImageVersion)
        {
            decoded?.Dispose();
            return;
        }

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
        var name = await Dialogs.ShowTextInputDialogAsync(owner, "Preview variable", "Name", "player_name");
        if (string.IsNullOrWhiteSpace(name))
            return;
        var value = await Dialogs.ShowTextInputDialogAsync(owner, "Preview variable", "Test value", "");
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

    private void PreviewStop_OnClick(object? sender, RoutedEventArgs e)
    {
        _previewTimer.Stop();
        _waiting = _playing = false;
        PreviewContinue.IsVisible = false;
    }

    private void PreviewPlay_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_vm?.ActiveRichText is null)
            return;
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
        _revealed = int.MaxValue;
        if (PreviewContinue is not null)
            PreviewContinue.IsVisible = false;
    }

    private void AdvancePreview(object? sender, EventArgs e)
    {
        if (_waiting || DateTime.UtcNow < _nextGlyph || _vm?.ActiveRichText is not { } rich)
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
