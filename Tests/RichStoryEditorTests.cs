using Avalonia;
using RenPyVisualScriptMVVM.Core.Models;
using RenPyVisualScriptMVVM.Modules.Editors.Services;
using RenPyVisualScriptMVVM.Modules.Editors.ViewModels;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.VisualTree;
using RenPyVisualScriptMVVM.Core.Services.Interfaces;
using RenPyVisualScriptMVVM.Infrastructure.StoryStorage.Logging;
using RenPyVisualScriptMVVM.Infrastructure.StoryStorage.Parsers;
using RenPyVisualScriptMVVM.Infrastructure.StoryStorage.Services;
using RenPyVisualScriptMVVM.Modules.Editors.Views;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.Shell.Services.Interfaces;
using RenPyVisualScriptMVVM.Modules.StoryEditor.Models;
using RenPyVisualScriptMVVM.Modules.StoryEditor.ViewModels;
using RenPyVisualScriptMVVM.Modules.StoryEditor.Views;
using Xunit;

namespace GraphSync.Tests;

public sealed class RichStoryEditorTests
{
    [AvaloniaFact]
    public async Task InlineAndSelectionSpeakersRoundTripWithOwnedDraft()
    {
        var root = Path.Combine(Path.GetTempPath(), "renpy-story-test", Guid.NewGuid().ToString("N"));
        var script = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "game")).FullName, "script.rpy");
        File.WriteAllText(script, """
            define a = Character("Анна")
            define l = Character("Лев")
            label start:
                "Первая"
                l "Вторая"
                "Третья"
                return
            """);
        var vm = new StoryTextEditorWindowViewModel(new ProjectContext { ProjectName = "Tools", ProjectPath = root },
            new StoryStorageService(new RenPyStoryParser(), new DatabaseLogService()), new TestDialogs());
        var view = new StoryTextEditorView { DataContext = vm };
        var window = new Window { Width = 1000, Height = 720, Content = view };
        try
        {
            window.Show();
            var editor = view.FindControl<AvaloniaEdit.TextEditor>("StoryTextEditor")!;
            await WaitUntil(() => editor.Text.Contains("Третья"));
            Assert.StartsWith("Первая", editor.Text);
            editor.TextArea.Focus();
            editor.CaretOffset = 0;
            window.KeyTextInput(":");
            window.KeyTextInput("ан");
            Assert.True(view.FindControl<Border>("Picker")!.IsVisible);
            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            Assert.Equal("a", vm.Fragments[0].SpeakerCode);
            Assert.StartsWith("Первая", editor.Text);
            var third = editor.Text.IndexOf("Третья", StringComparison.Ordinal);
            editor.Select(1, third - 1);
            window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.Control);
            window.KeyTextInput("лев");
            Assert.True(view.FindControl<Border>("Picker")!.IsVisible);
            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            Assert.Equal(new[] { "l", "l", "" }, vm.Fragments.Select(f => f.SpeakerCode));
            Assert.Equal(third - 1, editor.SelectionLength);
            window.KeyPressQwerty(PhysicalKey.Z, RawInputModifiers.Control);
            Assert.Equal(new[] { "a", "l", "" }, vm.Fragments.Select(f => f.SpeakerCode));
            editor.Select(0, 0);
            var source = view.FindControl<AvaloniaEdit.TextEditor>("SourceContextEditor")!;
            await WaitUntil(() => source.Text == "Первая");
            source.Text = "{b}Первая!{/b}";
            editor.CaretOffset = third;
            window.KeyPressQwerty(PhysicalKey.S, RawInputModifiers.Control);
            await WaitUntil(() => !vm.IsSavingScene && !vm.HasPendingSourceDraft && editor.Text.Contains("Третья"));
            var saved = File.ReadAllText(script);
            Assert.Contains("a \"{b}Первая!{/b}\"", saved);
            third++;
            Assert.Contains("l \"Вторая\"", saved);
            Assert.Equal(third, editor.CaretOffset);
            Assert.DoesNotContain(":ан", saved);
            var query = view.FindControl<TextBox>("SceneQuery")!;
            query.Text = "вТОРая";
            await WaitUntil(() => view.FindControl<ListBox>("SceneResults")!.ItemCount == 1);
            query.Focus();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.Equal("l", vm.ActiveSpeakerCode);
            window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.Alt);
            Assert.Equal(third, editor.CaretOffset);
            window.KeyTextInput(":");
            window.KeyTextInput("буквально");
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Assert.Contains(":буквальноТретья", vm.FullPlainText);
            window.KeyPressQwerty(PhysicalKey.Z, RawInputModifiers.Control);
            await WaitUntil(() => !editor.Text.Contains(":буквально"));
            editor.Select("Первая!".Length, 0);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Shift);
            window.KeyTextInput(":");
            window.KeyTextInput("р");
            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            window.KeyTextInput("Снова");
            Assert.Equal("Narrator", vm.ActiveSpeakerCode);
            Assert.Equal(new[] { "a", "" }, vm.Fragments[0].SegmentSpeakerCodes);
            Assert.Contains("Снова", vm.FullPlainText);
            var authorStart = editor.CaretOffset - "Снова".Length;
            Assert.True(vm.IsDialogueStart(authorStart));
            Assert.Equal("Автор", vm.SpeakerTitle(vm.SpeakerAtOffset(authorStart)));
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.False(vm.IsDialogueStart(editor.CaretOffset));
            window.KeyTextInput("продолжение");
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Shift);
            Assert.True(vm.IsDialogueStart(editor.CaretOffset));
            Assert.Equal("Автор", vm.SpeakerTitle(vm.ActiveSpeakerCode));
            Assert.DoesNotContain("Автор", editor.Text);
            window.KeyPressQwerty(PhysicalKey.P, RawInputModifiers.Control | RawInputModifiers.Shift);
            window.KeyTextInput("фокус");
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.False(view.FindControl<Border>("StoryPreviewPanel")!.IsVisible);
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Assert.True(view.FindControl<Border>("StoryPreviewPanel")!.IsVisible);
        }
        finally
        {
            window.Close();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void UnchangedDialoguePreservesTagsEscapesAndSpecialTokens()
    {
        const string source = "{font=fonts/A.ttf}{b}Привет {color=#fa0}мир{/color}{/b}{/font} [[x] {{literal} [actor['name']] {w=1.25}{custom=token} 😀";
        var document = RichStoryText.Parse(source);
        Assert.Equal(source, document.ToRenPy());
        Assert.Equal("\u041f\u0440\u0438\u0432\u0435\u0442 \u043c\u0438\u0440 [x] {literal} ◇ ◇◇ 😀", document.Text);
        Assert.Contains(document.Runs(), run => run.Tags.Any(tag => tag.Name == "color") && run.Tags.Any(tag => tag.Name == "b"));
        Assert.Contains(document.Runs(), run => run.Special == "[actor['name']]");
    }

    [Fact]
    public void OverlappingFormattingAndPartialClearProduceBalancedMarkup()
    {
        var original = RichStoryText.Parse("{font=A.ttf}ab{b}cd{/b}{/font}{font=B.ttf}ef{/font}");
        var changed = original.Format(1, 4, "color", "#dce8ff")
            .Format(2, 1, "*", null)
            .Format(3, 1, "size", "42");
        var again = RichStoryText.Parse(changed.ToRenPy());
        Assert.Equal("abcdef", again.Text);
        Assert.Empty(again.TagsAt(2));
        Assert.Equal("42", Assert.Single(again.TagsAt(3), tag => tag.Name == "size").Value);
        Assert.Equal("B.ttf", Assert.Single(again.TagsAt(4), tag => tag.Name == "font").Value);
    }

    [Fact]
    public void LiteralInsertionAndFormattedPastePreserveMeaning()
    {
        var original = RichStoryText.Parse("{b}aa{/b}{i}aa{/i} {w}");
        var pasted = RichStoryText.Parse("{color=#aabbcc}Y{/color}");
        var changed = original.Replace(0, 1, "[{").Replace(3, 0, pasted);
        var reparsed = RichStoryText.Parse(changed.ToRenPy());
        Assert.Equal("[{aYaa ◇", reparsed.Text);
        Assert.Contains(reparsed.Runs(), run => run.Special == "{w}");
        Assert.Equal("#aabbcc", Assert.Single(reparsed.TagsAt(3), tag => tag.Name == "color").Value);
    }

    [Fact]
    public void EmptyCustomTagsSurviveEditingAndReplacementPreservesTheScope()
    {
        var text = RichStoryText.Parse("lead {custom=stop}{/custom}{b}{w=2}{/b}");
        var changed = text.Replace(0, 4, "new");
        var pause = changed.Text.Length - 1;
        var replaced = changed.ReplaceSpecial(pause, RichStoryText.Parse("{w}"));
        Assert.Equal("new {custom=stop}{/custom}{b}{w}{/b}", replaced.ToRenPy());
        Assert.Throws<FormatException>(() => RichStoryText.Parse("{b}bad{/u}"));
    }

    [AvaloniaFact]
    public async Task VisualUndoSourceAndSavePreserveTheScriptAndOtherFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "renpy-story-test", Guid.NewGuid().ToString("N"));
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        var script = Path.Combine(game, "script.rpy");
        var secondary = Path.Combine(game, "chapter.rpy");
        var original = "label start:\r\n    e \"{b}One{/b} [name]{w=1}\\nTwo\" # keep\r\n    return\r\n";
        var other = "label chapter:\n    \"Other file\"\n    return\n";
        File.WriteAllText(script, original);
        File.WriteAllText(secondary, other);
        File.WriteAllText(Path.Combine(game, "gui.rpy"), "define gui.text_color = \"#ABCDEF\"\n    gui.init(1920, 1080)\n");

        var context = new ProjectContext { ProjectName = "Story test", ProjectPath = root };
        var storage = new StoryStorageService(new RenPyStoryParser(), new DatabaseLogService());
        var vm = new StoryTextEditorWindowViewModel(context, storage, new TestDialogs());
        var view = new StoryTextEditorView { DataContext = vm };
        var window = new Window { Width = 1000, Height = 700, Content = view };
        try
        {
            window.Show();
            await WaitUntil(() => vm.FullPlainText.Contains("Other file") || vm.FullPlainText.Contains("One ◇◇\nTwo"));
            vm.SelectedLabel = vm.Labels.Single(label => label.Name == "start");
            await WaitUntil(() => vm.FullPlainText.Contains("One ◇◇\nTwo"));
            Assert.False(vm.IsDocumentModified);
            await vm.SaveAllCmd.ExecuteAsync(null);
            Assert.Equal(original, File.ReadAllText(script));
            var offset = vm.FullPlainText.IndexOf("One", StringComparison.Ordinal);
            var editor = Assert.IsType<AvaloniaEdit.TextEditor>(view.FindControl<AvaloniaEdit.TextEditor>("StoryTextEditor"));
            await WaitUntil(() => editor.Text.Contains("One"));
            var livePreview = view.FindControl<TextBlock>("PreviewText")!;
            Assert.True(view.FindControl<Border>("StoryPreviewPanel")!.IsVisible);
            Assert.True(view.FindControl<GridSplitter>("PreviewSplitter")!.IsVisible);
            Assert.True(editor.IsVisible);
            editor.Document.Replace(offset, 3, "Hello");
            await WaitUntil(() => livePreview.Inlines?.OfType<Avalonia.Controls.Documents.Run>().Any(run => run.Text == "Hello") == true);
            Assert.True(vm.IsDocumentModified);
            Assert.Equal(original, File.ReadAllText(script));
            Assert.StartsWith("{b}Hello{/b}", vm.ActiveMarkup);
            vm.ApplyFormatting(offset, 5, "color", "#AABBCC");
            Assert.Contains("{color=#AABBCC}", vm.ActiveMarkup);
            vm.UndoRichEdit(false);
            Assert.DoesNotContain("{color=", vm.ActiveMarkup);
            vm.UndoRichEdit(true);
            Assert.Contains("{color=#AABBCC}", vm.ActiveMarkup);
            vm.SelectedLabel = vm.Labels.Single(label => label.Name == "chapter");
            Assert.Equal("start", vm.SelectedLabel?.Name);
            Assert.Contains(vm.SceneCues, cue => cue.Summary == "return");
            var pause = vm.FullPlainText.IndexOf("\u25C7\u25C7", StringComparison.Ordinal) + 1;
            Assert.Equal("{w=1}", vm.SpecialAt(pause));
            Assert.True(vm.ChangeSpecialAt(pause, "{w=2}"));
            var valid = vm.ActiveMarkup;
            var sourceToggle = view.FindControl<Avalonia.Controls.Primitives.ToggleButton>("SourceToggle")!;
            sourceToggle.IsChecked = true;
            sourceToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var source = Assert.IsType<AvaloniaEdit.TextEditor>(view.FindControl<AvaloniaEdit.TextEditor>("SourceContextEditor"));
            var apply = Assert.IsType<Button>(view.FindControl<Button>("ApplyStorySource"));
            await WaitUntil(() => source.Text == valid);
            source.Text = "{b}Wrong{/i}";
            Assert.True(vm.HasPendingSourceDraft);
            apply.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(valid, vm.ActiveMarkup);
            Assert.Contains("Unexpected closing tag", vm.StatusText);
            source.Text = valid.Replace("Hello", "Changed");
            apply.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.False(vm.HasPendingSourceDraft);
            Assert.True(sourceToggle.IsChecked);
            var preview = Assert.IsType<TextBlock>(view.FindControl<TextBlock>("PreviewText"));
            await WaitUntil(() => preview.Inlines?.OfType<Avalonia.Controls.Documents.Run>().Any(run => run.Text == "Changed") == true);
            await vm.SaveAllCmd.ExecuteAsync(null);
            await WaitUntil(() => !vm.IsDocumentModified);
            var saved = File.ReadAllText(script);
            Assert.False(vm.IsSavingScene);
            Assert.Contains("Changed", saved);
            Assert.Contains("[name]{w=2}\\nTwo", saved);
            Assert.Contains("\" # keep\r\n    return\r\n", saved);
            Assert.Equal(other, File.ReadAllText(secondary));
        }
        finally
        {
            window.Close();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task LabelPickerOpensScenesOutsideRoutesAndHandlesUnsavedChanges()
    {
        var root = Path.Combine(Path.GetTempPath(), "renpy-story-test", Guid.NewGuid().ToString("N"));
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        var script = Path.Combine(game, "script.rpy");
        File.WriteAllText(script, "label start:\n    \"First scene\"\n    return\n\nlabel chapter:\n    \"Second scene\"\n    return\n");
        var settings = Directory.CreateDirectory(Path.Combine(root, ".projectSettings")).FullName;
        File.WriteAllText(Path.Combine(settings, "graph-view-state.json"), System.Text.Json.JsonSerializer.Serialize(new GraphViewState
        {
            Routes = [new StoryRoute { Name = "One scene", NodeTitles = ["start"] }]
        }));

        var context = new ProjectContext { ProjectName = "Navigation test", ProjectPath = root };
        var storage = new StoryStorageService(new RenPyStoryParser(), new DatabaseLogService());
        var vm = new StoryTextEditorWindowViewModel(context, storage, new TestDialogs());
        var view = new StoryTextEditorView { DataContext = vm };
        var window = new Window { Width = 1000, Height = 700, Content = view };
        var labels = view.FindControl<ListBox>("StoryLabels")!;
        var routes = view.FindControl<ComboBox>("StoryRoutes")!;
        var editor = view.FindControl<AvaloniaEdit.TextEditor>("StoryTextEditor")!;
        var source = view.FindControl<AvaloniaEdit.TextEditor>("SourceContextEditor")!;

        async Task ClickItem(ListBox list, object item)
        {
            var index = list.Items.IndexOf(item);
            Assert.True(index >= 0);
            await WaitUntil(() => list.ContainerFromIndex(index) is ListBoxItem { Bounds.Width: > 0 });
            var container = (ListBoxItem)list.ContainerFromIndex(index)!;
            var point = container.TranslatePoint(new Point(container.Bounds.Width / 2, container.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
        }

        async Task Choose(string action)
        {
            await WaitUntil(() => window.OwnedWindows.OfType<SaveChangesDialog>().Any());
            var dialog = Assert.Single(window.OwnedWindows.OfType<SaveChangesDialog>());
            var button = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), button => Equals(button.Content, action));
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntil(() => !window.OwnedWindows.OfType<SaveChangesDialog>().Any());
        }

        try
        {
            window.Show();
            await WaitUntil(() => editor.Text.Contains("First scene"));
            Assert.Equal("Все ветки", vm.SelectedRoute?.Name);
            routes.SelectedItem = vm.Routes.Single(route => route.Name == "One scene");
            await WaitUntil(() => vm.Labels.Count == 1 && editor.Text.Contains("First scene"));
            var query = view.FindControl<TextBox>("SceneQuery")!;
            query.Text = "second scene";
            var all = view.FindControl<Button>("SearchAll")!;
            await WaitUntil(() => all.IsVisible && all.IsEnabled);
            all.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntil(() => view.FindControl<ListBox>("SceneResults")!.ItemCount == 1);
            query.Focus();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            await WaitUntil(() => vm.Labels.Count == 2);
            Assert.Equal("Все ветки", vm.SelectedRoute?.Name);
            await WaitUntil(() => editor.Text.Contains("Second scene"));
            Assert.Equal(vm.SelectedLabel, labels.SelectedItem);

            editor.Document.Replace(editor.Text.IndexOf("Second scene", StringComparison.Ordinal), "Second scene".Length, "Edited scene");
            view.FindControl<TextBox>("SceneQuery")!.Focus();
            window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
            Assert.Equal("chapter", vm.SelectedLabel?.Name);
            Assert.Empty(window.OwnedWindows.OfType<SaveChangesDialog>());
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            await Choose("Cancel");
            Assert.Equal("chapter", vm.SelectedLabel?.Name);
            Assert.Equal(vm.SelectedLabel, labels.SelectedItem);
            Assert.True(vm.IsDocumentModified);

            await ClickItem(labels, vm.Labels.Single(label => label.Name == "start"));
            await Choose("Save");
            await WaitUntil(() => editor.Text.Contains("First scene"));
            Assert.Equal("start", vm.SelectedLabel?.Name);
            Assert.Equal(vm.SelectedLabel, labels.SelectedItem);
            Assert.Contains("Edited scene", File.ReadAllText(script));

            var toggle = view.FindControl<Avalonia.Controls.Primitives.ToggleButton>("SourceToggle")!;
            toggle.IsChecked = true;
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntil(() => source.Text == "First scene");
            source.Text = "{b}Invalid source";
            Assert.True(vm.HasPendingSourceDraft);
            await ClickItem(labels, vm.Labels.Single(label => label.Name == "chapter"));
            await Choose("Don't Save");
            await WaitUntil(() => editor.Text.Contains("Edited scene"));
            Assert.Equal("chapter", vm.SelectedLabel?.Name);
            Assert.False(vm.HasPendingSourceDraft);
            Assert.Contains("First scene", File.ReadAllText(script));
            window.Width = 1366;
            var side = view.FindControl<Avalonia.Controls.Primitives.ToggleButton>("SideToggle")!;
            side.IsChecked = true;
            side.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var preview = view.FindControl<Border>("StoryPreviewPanel")!;
            await WaitUntil(() => Grid.GetColumn(preview) == 2 && preview.Bounds.Width > 0);
            Assert.True(view.CaptureLayout().Side);
            window.Width = 950;
            await WaitUntil(() => Grid.GetRow(preview) == 2 && preview.Bounds.Height > 0);
        }
        finally
        {
            window.Close();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task FontAliasUsesTheProjectTypefaceInTheEditorAndPreview()
    {
        var root = Path.Combine(Path.GetTempPath(), "renpy-story-test", Guid.NewGuid().ToString("N"));
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        var fonts = Directory.CreateDirectory(Path.Combine(game, "fonts")).FullName;
        using (var source = AssetLoader.Open(new Uri("avares://Avalonia.Fonts.Inter/Assets/Inter-Regular.ttf")))
        using (var target = File.Create(Path.Combine(fonts, "clacon2.ttf")))
            source.CopyTo(target);

        File.WriteAllText(Path.Combine(game, "fonts.rpy"), """
            define config.font_name_map["cla"] = "Clacon2.ttf" # project font
            """);
        File.WriteAllText(Path.Combine(game, "script.rpy"), """
            label start:
                "Plain {font=cla}Custom{/font} {font=fonts/clacon2.ttf}Direct{/font}"
                return
            """);
        var context = new ProjectContext { ProjectName = "Font test", ProjectPath = root };
        var storage = new StoryStorageService(new RenPyStoryParser(), new DatabaseLogService());
        var vm = new StoryTextEditorWindowViewModel(context, storage, new TestDialogs());
        var view = new StoryTextEditorView { DataContext = vm };
        var window = new Window { Width = 1000, Height = 700, Content = view };
        try
        {
            window.Show();
            var editor = view.FindControl<AvaloniaEdit.TextEditor>("StoryTextEditor")!;
            await WaitUntil(() => editor.Text.Contains("Plain Custom Direct"));
            var textView = editor.TextArea.TextView;
            await WaitUntil(() => textView.VisualLinesValid && textView.VisualLines.SelectMany(line => line.Elements)
                .Any(element => element.TextRunProperties.Typeface.FontFamily.Key?.Source.Scheme == "fonts"));
            Assert.Contains("cla", vm.ProjectFonts);

            var families = textView.VisualLines.SelectMany(line => line.Elements)
                .Select(element => element.TextRunProperties.Typeface.FontFamily)
                .Where(family => family.Key?.Source.Scheme == "fonts")
                .Distinct().ToArray();
            var editorFont = Assert.Single(families);
            Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface(editorFont), out var face));
            Assert.Equal("Inter", face!.FamilyName);

            Assert.True(view.FindControl<Border>("StoryPreviewPanel")!.IsVisible);
            var preview = view.FindControl<TextBlock>("PreviewText")!;
            await WaitUntil(() => preview.Inlines?.OfType<Avalonia.Controls.Documents.Run>().Any(run => run.Text == "Direct") == true);
            var runs = preview.Inlines!.OfType<Avalonia.Controls.Documents.Run>().ToArray();
            Assert.Equal(editorFont, Assert.Single(runs, run => run.Text == "Custom").FontFamily);
            Assert.Equal(editorFont, Assert.Single(runs, run => run.Text == "Direct").FontFamily);
            Assert.Equal(FontFamily.Default, Assert.Single(runs, run => run.Text == "Plain ").FontFamily);
            // Switching back from the graph can measure the preview before the queued render.
            window.Content = null;
            window.UpdateLayout();
            Assert.False(view.IsAttachedToVisualTree());
            Assert.False(FontManager.Current.TryGetGlyphTypeface(new Typeface(editorFont), out _));
            Assert.True(await vm.NavigateToLabelAsync("start", Path.Combine(game, "script.rpy")));
            window.Content = view;
            window.UpdateLayout();
            preview.InvalidateMeasure();
            preview.Measure(new Size(900, 500));
            await WaitUntil(() => preview.Inlines!.OfType<Avalonia.Controls.Documents.Run>()
                .Any(run => run.Text == "Direct" && run.FontFamily != editorFont));
            var restored = preview.Inlines!.OfType<Avalonia.Controls.Documents.Run>().Single(run => run.Text == "Direct");
            Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface(restored.FontFamily), out var restoredFace));
            Assert.Equal("Inter", restoredFace!.FamilyName);
            Assert.Contains("{font=cla}", vm.ActiveMarkup);
            Assert.False(vm.IsDocumentModified);
        }
        finally
        {
            window.Close();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public void SelectionRenderWaitsForTheTextViewToRebuildItsLines()
    {
        var view = new StoryTextEditorView();
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            var editor = view.FindControl<AvaloniaEdit.TextEditor>("StoryTextEditor")!;
            editor.Text = "Selected text";
            editor.Select(0, 8);
            var textView = editor.TextArea.TextView;
            var layer = textView.Layers[0];

            textView.EnsureVisualLines();
            Assert.True(RenderSelection(layer).Count > 0);

            textView.Redraw();
            Assert.False(textView.VisualLinesValid);
            Assert.Empty(RenderSelection(layer));

            textView.EnsureVisualLines();
            Assert.True(RenderSelection(layer).Count > 0);
            Assert.Equal(8, editor.SelectionLength);
        }
        finally { window.Close(); }

        static DrawingCollection RenderSelection(Control layer)
        {
            var group = new DrawingGroup();
            using (var context = group.Open())
                layer.Render(context);
            return group.Children;
        }
    }

    [AvaloniaFact]
    public async Task CodeShortcutOpensMatchingDialogueInAnotherScene()
    {
        var root = Directory.CreateTempSubdirectory("renpy-code-story-").FullName;
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "game")).FullName, "script.rpy");
        File.WriteAllText(path, "label start:\n    \"First\"\nlabel next_scene:\n    \"Second\"\n    \"Target\"\n    return\n");
        var log = new DatabaseLogService();
        var context = new ProjectContext { ProjectName = "Code navigation", ProjectPath = root };
        var storage = new StoryStorageService(new RenPyStoryParser(), log);
        var vm = new ScriptEditorViewModel(context, null!, new IDESettings(), null!,
            new EditorNavigationService(), storage, new TestDialogs(), log);
        var window = new ScriptEditor { DataContext = vm, Width = 1280, Height = 800 };
        try
        {
            window.Show();
            var run = window.FindControl<Button>("RunProjectButton")!;
            Assert.Same(vm.RunProjectCmd, run.Command);
            Assert.Contains(window.FindControl<Grid>("WorkspaceGrid")!, run.GetVisualAncestors());
            vm.NavigateToFile(path, 5);
            await WaitUntil(() => window.GetVisualDescendants().OfType<RenPyVisualScriptMVVM.Modules.Editors.Views.AvaloniaEdit>().Any());
            var code = window.GetVisualDescendants().OfType<RenPyVisualScriptMVVM.Modules.Editors.Views.AvaloniaEdit>().First();
            var text = code.FindControl<AvaloniaEdit.TextEditor>("textEditor")!;
            await WaitUntil(() => text.Document.LineCount >= 5);
            text.TextArea.Focus();
            text.CaretOffset = text.Document.GetLineByNumber(5).Offset;
            window.KeyPressQwerty(PhysicalKey.F12, RawInputModifiers.None);
            var view = window.FindControl<StoryTextEditorView>("StoryTextEditorHost")!;
            var editor = view.FindControl<AvaloniaEdit.TextEditor>("StoryTextEditor")!;
            await WaitUntil(() => editor.Text.Contains("Target"));
            Assert.Equal("next_scene", vm.StoryTextEditorVm.SelectedLabel?.Name);
            Assert.Equal(5, vm.StoryTextEditorVm.ActiveSourceLine);
            Assert.Equal(editor.Text.IndexOf("Target", StringComparison.Ordinal), editor.CaretOffset);
            Assert.Null(vm.StoryTextEditorVm.SceneAtSourceLine(Path.Combine(root, "game", "other.rpy"), 5));

            vm.NavigateToFile(path, 5);
            await WaitUntil(() => window.GetVisualDescendants().OfType<RenPyVisualScriptMVVM.Modules.Editors.Views.AvaloniaEdit>().Any());
            code = window.GetVisualDescendants().OfType<RenPyVisualScriptMVVM.Modules.Editors.Views.AvaloniaEdit>().First();
            text = code.FindControl<AvaloniaEdit.TextEditor>("textEditor")!;
            text.TextArea.Focus();
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);
            text.Document.Insert(0, "# shifted\n");
            text.CaretOffset = text.Document.GetLineByNumber(6).Offset;
            window.KeyPressQwerty(PhysicalKey.S, RawInputModifiers.Control);
            await WaitUntil(() => vm.ScriptIndexUpdate != null);
            Assert.Equal(6, text.TextArea.Caret.Line);
            window.KeyPressQwerty(PhysicalKey.F12, RawInputModifiers.None);
            await WaitUntil(() => vm.StoryTextEditorVm.ActiveSourceLine == 6);
            Assert.Equal(editor.Text.IndexOf("Target", StringComparison.Ordinal), editor.CaretOffset);
        }
        finally
        {
            window.Close();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [AvaloniaFact]
    public async Task GraphNavigationLoadsOnlyTheRequestedSceneAndAttachingDoesNotReindex()
    {
        var root = Directory.CreateTempSubdirectory("renpy-graph-story-").FullName;
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        var path = Path.Combine(game, "script.rpy");
        File.WriteAllText(path, "label start:\n    \"First scene\"\n    jump next_scene\nlabel next_scene:\n    \"Second scene\"\n    return\n");
        var log = new DatabaseLogService();
        var indexOnUiThread = false;
        log.EntryAdded += entry =>
        {
            if (entry.Operation == nameof(StoryStorageService.RebuildProjectIndexAsync) &&
                Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
                indexOnUiThread = true;
        };
        var context = new ProjectContext { ProjectName = "Graph navigation", ProjectPath = root };
        var storage = new StoryStorageService(new RenPyStoryParser(), log);
        var vm = new StoryTextEditorWindowViewModel(context, storage, new TestDialogs());
        var view = new StoryTextEditorView { DataContext = vm };
        var window = new Window { Width = 1000, Height = 700, Content = view };
        try
        {
            Assert.True(await vm.NavigateToLabelAsync("next_scene", path));
            window.Show();
            await vm.InitializeAsync();
            var editor = view.FindControl<AvaloniaEdit.TextEditor>("StoryTextEditor")!;
            await WaitUntil(() => editor.Text.Contains("Second scene"));
            Assert.Equal("next_scene", vm.SelectedLabel?.Name);
            Assert.False(indexOnUiThread);
            Assert.Single(log.Entries, entry => entry.Operation == nameof(StoryStorageService.RebuildProjectIndexAsync)
                && entry.Message.StartsWith("Start."));
            Assert.Single(log.Entries, entry => entry.Operation == nameof(StoryStorageService.ReadStoryTextFragmentsAsync));
        }
        finally
        {
            window.Close();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task ReindexWhileStoryIsOpenKeepsScenesReadableAndPendingEditsSaveable()
    {
        var root = Directory.CreateTempSubdirectory("renpy-reindex-").FullName;
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        var script = Path.Combine(game, "script.rpy");
        File.WriteAllText(script, "label start:\n    \"First\"\nlabel next_scene:\n    \"Second\"\n");
        var storage = new StoryStorageService(new RenPyStoryParser(), new DatabaseLogService());
        var vm = new StoryTextEditorWindowViewModel(new ProjectContext { ProjectName = "Reindex", ProjectPath = root },
            storage, new TestDialogs());
        var view = new StoryTextEditorView { DataContext = vm };
        var window = new Window { Width = 1000, Height = 720, Content = view };
        try
        {
            window.Show();
            var editor = view.FindControl<AvaloniaEdit.TextEditor>("StoryTextEditor")!;
            await WaitUntil(() => editor.Text == "First");
            var next = vm.Labels.Single(l => l.Name == "next_scene");
            File.AppendAllText(script, "    \"Third\"\n");
            await storage.RebuildProjectIndexAsync(root);
            vm.SelectedLabel = next;
            await WaitUntil(() => vm.StatusText.StartsWith("next_scene"));
            Assert.Contains("Second", editor.Text);
            Assert.Contains("Third", editor.Text);
            editor.Document.Replace(0, 6, "Edited");
            await storage.RebuildProjectIndexAsync(root);
            Assert.True(await view.SaveStoryAsync());
            Assert.Contains("Edited", File.ReadAllText(script));
            vm.SelectedLabel = vm.Labels.Single(l => l.Name == "start");
            await WaitUntil(() => editor.Text == "First");
        }
        finally
        {
            window.Close();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [AvaloniaFact]
    public async Task LongSceneKeepsVisibleLinesDuringTypingAndScrolling()
    {
        var root = Directory.CreateTempSubdirectory("renpy-scroll-").FullName;
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        var script = Path.Combine(game, "script.rpy");
        File.WriteAllLines(script, new[] { "define a = Character('Анна')", "label start:" }
            .Concat(Enumerable.Range(1, 180).Select(i => $"    a \"{i} " +
                string.Concat(Enumerable.Repeat("Поезд уже ушёл. ", i % 4 == 0 ? 14 : 1)) + "\"")));
        var storage = new StoryStorageService(new RenPyStoryParser(), new DatabaseLogService());
        var vm = new StoryTextEditorWindowViewModel(new ProjectContext { ProjectName = "Scroll", ProjectPath = root },
            storage, new TestDialogs());
        var view = new StoryTextEditorView { DataContext = vm };
        var window = new Window { Width = 1100, Height = 720, Content = view };
        try
        {
            window.Show();
            var editor = view.FindControl<AvaloniaEdit.TextEditor>("StoryTextEditor")!;
            await WaitUntil(() => editor.Text.Contains("180 Поезд"));
            var text = editor.TextArea.TextView;
            editor.TextArea.Focus();
            void Frame(int n)
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                using var frame = window.CaptureRenderedFrame();
                Assert.True(text.Bounds.Height > 40, $"Frame {n}: {text.Bounds}");
                Assert.True(text.VisualLinesValid);
                Assert.NotEmpty(text.VisualLines);
                Assert.True(text.VisualLines.First().VisualTop <= text.ScrollOffset.Y + 1);
                var last = text.VisualLines.Last();
                Assert.True(last.VisualTop + last.Height >= text.ScrollOffset.Y + text.Bounds.Height - 1 ||
                    last.LastDocumentLine.LineNumber == editor.Document.LineCount);
            }
            Frame(0);
            for (int i = 1; i <= 24; i++)
            {
                var point = text.TranslatePoint(new Point(120, 80), window)!.Value;
                window.MouseMove(point);
                window.MouseWheel(point, new Vector(0, -3));
                Frame(i);
                Assert.True(text.ScrollOffset.Y > 0, $"step {i} offset {editor.VerticalOffset}, extent {editor.ExtentHeight}, view {text.Bounds.Height}");
                var line = text.VisualLines[1].FirstDocumentLine;
                editor.CaretOffset = line.EndOffset;
                window.KeyTextInput("Да");
                Frame(-1);
                Assert.Equal(editor.Text, vm.FullPlainText);
                Assert.Equal(180, editor.Document.LineCount);
            }
            Assert.True(text.VisualLines.First().FirstDocumentLine.LineNumber > 30);
            for (var i = 0; i < 25; i++)
            {
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Shift);
                window.KeyTextInput($"Продолжение {i}");
                Frame(-1);
                Assert.Contains(text.VisualLines, l => l.FirstDocumentLine.LineNumber == editor.TextArea.Caret.Line);
                Assert.Equal(181 + i, editor.Document.LineCount);
            }
            window.Width = 875;
            window.Height = 440;
            var toggle = view.FindControl<Avalonia.Controls.Primitives.ToggleButton>("SourceToggle")!;
            toggle.IsChecked = true;
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Frame(25);
            window.KeyTextInput("Ещё текст");
            Frame(26);
            var wheelPoint = text.TranslatePoint(new Point(120, 25), window)!.Value;
            window.MouseMove(wheelPoint);
            for (var i = 0; i < 4; i++)
            {
                window.MouseWheel(wheelPoint, new Vector(0, -500));
                Frame(27 + i);
            }
            Assert.Equal(editor.Document.LineCount, text.VisualLines.Last().LastDocumentLine.LineNumber);
            window.MouseWheel(wheelPoint, new Vector(0, 500));
            Frame(31);
            Assert.Equal(1, text.VisualLines.First().FirstDocumentLine.LineNumber);
        }
        finally
        {
            window.Close();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [AvaloniaFact]
    public async Task EnterWrapsOneSpeechAndPreviewSeparatesSpeakerFromDialogue()
    {
        var root = Directory.CreateTempSubdirectory("renpy-break-").FullName;
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        var script = Path.Combine(game, "script.rpy");
        File.WriteAllText(script, "define e = Character('Эйлин')\nlabel start:\n    e \"Приветмир\" # keep\n    return\n");
        File.WriteAllText(Path.Combine(game, "gui.rpy"),
            "define gui.name_ypos = 5\ndefine gui.dialogue_ypos = 9\ndefine gui.text_size = 40\ndefine gui.textbox_height = 230\n");
        var vm = new StoryTextEditorWindowViewModel(new ProjectContext { ProjectName = "Break", ProjectPath = root },
            new StoryStorageService(new RenPyStoryParser(), new DatabaseLogService()), new TestDialogs());
        var view = new StoryTextEditorView { DataContext = vm };
        var window = new Window { Width = 1100, Height = 720, Content = view };
        try
        {
            window.Show();
            var editor = view.FindControl<AvaloniaEdit.TextEditor>("StoryTextEditor")!;
            var speaker = view.FindControl<TextBlock>("PreviewSpeaker")!;
            var text = view.FindControl<TextBlock>("PreviewText")!;
            await WaitUntil(() => editor.Text == "Приветмир" && speaker.Text == "Эйлин");
            editor.TextArea.Focus();
            editor.CaretOffset = 6;
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.Equal("Привет\nмир", editor.Text);
            Assert.Equal(7, editor.CaretOffset);
            Assert.Equal("e", vm.ActiveSpeakerCode);
            Assert.Equal(1, vm.DialoguePosition.Total);
            window.KeyPressQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
            Assert.Equal("Приветмир", editor.Text);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            window.KeyTextInput("мой ");
            await WaitUntil(() => string.Concat(text.Inlines!.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text)) == "Привет\nмой мир");
            foreach (var mode in new[] { 1, 2 })
            {
                view.FindControl<ComboBox>("PreviewMode")!.SelectedIndex = mode;
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                using var frame = window.CaptureRenderedFrame();
                Assert.True(speaker.Bounds.Height > 0);
                Assert.True(text.Bounds.Top > speaker.Bounds.Bottom);
                Assert.True(text.Bounds.Bottom <= view.FindControl<Canvas>("PreviewStage")!.Height);
            }
            Assert.True(await view.SaveStoryAsync());
            Assert.Contains("    e \"Привет\\nмой мир\" # keep", File.ReadAllText(script));
            Assert.Single(vm.Fragments);
            Assert.Equal("Привет\nмой мир", editor.Text);
            editor.CaretOffset = editor.Text.Length;
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Shift);
            window.KeyTextInput("Дальше");
            Assert.Equal(2, vm.DialoguePosition.Total);
            Assert.True(await view.SaveStoryAsync());
            Assert.Contains("    e \"Привет\\nмой мир\" # keep\n    e \"Дальше\"", File.ReadAllText(script));
        }
        finally
        {
            window.Close();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [AvaloniaFact]
    public async Task RussianSpellcheckCorrectsVisibleWordsAndKeepsProjectExceptionsLocal()
    {
        var root = Directory.CreateTempSubdirectory("renpy-spelling-").FullName;
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        var script = Path.Combine(game, "script.rpy");
        File.WriteAllText(script, "define a = Character('Эльфарион')\nlabel start:\n    a \"{b}превет{/b}, Эльфарион! [никнеймм] Мистраллика.\"\n");
        var vm = new StoryTextEditorWindowViewModel(new ProjectContext { ProjectName = "Spelling", ProjectPath = root },
            new StoryStorageService(new RenPyStoryParser(), new DatabaseLogService()), new TestDialogs());
        var view = new StoryTextEditorView { DataContext = vm };
        var window = new Window { Width = 1100, Height = 720, Content = view };
        try
        {
            window.Show();
            var editor = view.FindControl<AvaloniaEdit.TextEditor>("StoryTextEditor")!;
            await WaitUntil(() => view.SpellingIssues.Count > 0);
            Assert.Equal(new[] { "превет", "Мистраллика" }, view.SpellingIssues.Select(i => i.Word));
            Assert.False(vm.IsDocumentModified);
            using var frame = window.CaptureRenderedFrame();
            var point = editor.TextArea.TextView.TranslatePoint(new Point(14, 10), window)!.Value;
            window.MouseMove(point);
            window.MouseDown(point, MouseButton.Right);
            window.MouseUp(point, MouseButton.Right);
            MenuItem? Find(string header) => view.ActiveSpellingMenu?.Items.OfType<MenuItem>()
                .FirstOrDefault(item => Equals(item.Header, header));
            await WaitUntil(() => Find("привет") != null);
            Find("привет")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await WaitUntil(() => view.SpellingIssues.Count == 1);
            Assert.Equal("{b}привет{/b}, Эльфарион! [никнеймм] Мистраллика.", vm.ActiveMarkup);
            editor.TextArea.Focus();
            window.KeyPressQwerty(PhysicalKey.Z, RawInputModifiers.Control);
            await WaitUntil(() => view.SpellingIssues.Count == 2);
            Assert.StartsWith("{b}превет{/b}", vm.ActiveMarkup);
            window.KeyPressQwerty(PhysicalKey.Y, RawInputModifiers.Control);
            await WaitUntil(() => view.SpellingIssues.Count == 1);
            window.KeyPressQwerty(PhysicalKey.F7, RawInputModifiers.None);
            Assert.Equal("Мистраллика", editor.SelectedText);
            window.KeyPressQwerty(PhysicalKey.Period, RawInputModifiers.Control);
            Find("Добавить «Мистраллика» в словарь проекта")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await WaitUntil(() => view.SpellingIssues.Count == 0);
            Assert.Contains("Мистраллика", File.ReadAllText(Path.Combine(root, ".projectSettings", "story-dictionary.txt")));
            Assert.True(await view.SaveStoryAsync());
            Assert.Contains("{b}привет{/b}, Эльфарион! [никнеймм] Мистраллика.", File.ReadAllText(script));
            Assert.Empty(RenPyVisualScriptMVVM.Modules.StoryEditor.Services.StorySpelling.Check("мистраллика", root, [], default));
            Assert.Single(RenPyVisualScriptMVVM.Modules.StoryEditor.Services.StorySpelling.Check("мистраллика", null, [], default));
        }
        finally
        {
            window.Close();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [AvaloniaFact]
    public async Task CompactCharacterDialogueAndWrappedLinesRoundTrip()
    {
        var root = Directory.CreateTempSubdirectory("renpy-compact-").FullName;
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        var script = Path.Combine(game, "script.rpy");
        const string original = "define jack = Character('Джек')\r\nlabel start:\r\n" +
            "    \"Вечер.\"\r\n    jack\"{font=cla} Кто это?\" # keep\r\n" +
            "    emily'Это я,\r\n        Эмили.'\r\n    jack  \"Привет!\"\r\n" +
            "    voice \"voice.ogg\"\r\n    menu:\r\n        \"Выбор\":\r\n            pass\r\n" +
            "label end:\r\n    jack\"Пока!\"\r\n";
        File.WriteAllText(script, original);
        var storage = new StoryStorageService(new RenPyStoryParser(), new DatabaseLogService());
        var vm = new StoryTextEditorWindowViewModel(new ProjectContext { ProjectName = "Compact", ProjectPath = root },
            storage, new TestDialogs());
        try
        {
            await vm.InitializeAsync();
            Assert.Equal(new[] { "", "jack", "emily", "jack" }, vm.Fragments.Select(f => f.SpeakerCode));
            Assert.Equal(new[] { 3, 4, 5, 7 }, vm.Fragments.Select(f => f.SourceLine));
            Assert.Equal("Джек", vm.SpeakerTitle("jack"));
            Assert.Contains("Это я, Эмили.", vm.FullPlainText);
            Assert.Equal(1, vm.Labels.Single(l => l.Name == "end").FragmentCount);
            Assert.False(vm.IsDocumentModified);
            Assert.Equal(original, File.ReadAllText(script));
            vm.ApplyVisualEdit(vm.FullPlainText.IndexOf("Кто", StringComparison.Ordinal), 3, "Что");
            vm.ApplyVisualEdit(vm.FullPlainText.IndexOf("Это я", StringComparison.Ordinal), 5, "Здесь");
            await vm.SaveAllCmd.ExecuteAsync(null);
            Assert.Equal(original.Replace("Кто это?", "Что это?{/font}").Replace("Это я,\r\n        Эмили.", "Здесь, Эмили."),
                File.ReadAllText(script));
            Assert.Equal(4, vm.Fragments.Count);
            Assert.Equal("emily", vm.SpeakerAtOffset(vm.FullPlainText.IndexOf("Здесь", StringComparison.Ordinal)));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [AvaloniaFact]
    public async Task AutoPreviewTracksSceneTransitionsFullScreenShowsAndInheritedMovie()
    {
        var root = Directory.CreateTempSubdirectory("renpy-backdrops-").FullName;
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        var images = Directory.CreateDirectory(Path.Combine(game, "images")).FullName;
        var script = Path.Combine(game, "script.rpy");
        File.WriteAllText(script, """
            image room = Movie(size=(1280,720),play="images/room.webm")
            image street = im.Scale("images/StreetView.png", 1280, 720)
            image person = im.Scale("images/actor.png", 400, 720)
            label start:
                scene street with pixellate
                show person at right
                "First"
                scene room
                show street
                "Second"
            label next_scene:
                hide street
                "Third"
                scene bg park with fade
                "Fourth"
                scene
                "Fifth"
            """);
        using (var stream = AssetLoader.Open(new Uri("avares://RenPyVisualScriptMVVM/Assets/Icons/graph_editor.png")))
        using (var file = File.Create(Path.Combine(images, "StreetView.png")))
            stream.CopyTo(file);
        File.WriteAllBytes(Path.Combine(images, "actor.png"), []);
        File.WriteAllBytes(Path.Combine(images, "Room.webm"), []);
        File.WriteAllBytes(Path.Combine(images, "bg_park.png"), []);
        var vm = new StoryTextEditorWindowViewModel(new ProjectContext { ProjectName = "Backdrops", ProjectPath = root },
            new StoryStorageService(new RenPyStoryParser(), new DatabaseLogService()), new TestDialogs());
        var view = new StoryTextEditorView { DataContext = vm };
        var window = new Window { Width = 1230, Height = 720, Content = view };
        try
        {
            window.Show();
            var background = view.FindControl<Image>("PreviewBackground")!;
            await WaitUntil(() => background.Source != null);
            Assert.Equal("StreetView.png", Path.GetFileName(vm.PreviewProfile.BackgroundAt(7)));
            Assert.Equal("StreetView.png", Path.GetFileName(vm.PreviewProfile.BackgroundAt(10)));
            var next = vm.Labels.Single(l => l.Name == "next_scene");
            var profile = RenPyVisualScriptMVVM.Modules.StoryEditor.Services.StoryPreviewProfile.Load(root, next);
            Assert.Equal("Room.webm", Path.GetFileName(profile.BackgroundAt(13)));
            Assert.Equal("bg_park.png", Path.GetFileName(profile.BackgroundAt(15)));
            Assert.True(string.IsNullOrEmpty(profile.BackgroundAt(17)));
            var toolbar = view.FindControl<Border>("FormatToolbar")!;
            Assert.Equal(0, Grid.GetRow(toolbar));
            window.Width = 920;
            await WaitUntil(() => Grid.GetRow(toolbar) == 1);
            Assert.True(toolbar.Bounds.Width > 0);
            view.FindControl<ComboBox>("PreviewMode")!.SelectedIndex = 1;
            await WaitUntil(() => background.Source == null);
        }
        finally
        {
            window.Close();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [AvaloniaFact]
    public async Task StoryContextMenuKeepsEditingGroupsOnMarkersAndFormatsSelection()
    {
        var root = Directory.CreateTempSubdirectory("renpy-menu-").FullName;
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        File.WriteAllText(Path.Combine(game, "script.rpy"), """
            label start:
                "Текст{w}"
            """);
        var vm = new StoryTextEditorWindowViewModel(new ProjectContext { ProjectName = "Menu", ProjectPath = root },
            new StoryStorageService(new RenPyStoryParser(), new DatabaseLogService()), new TestDialogs());
        var view = new StoryTextEditorView { DataContext = vm };
        var window = new Window { Width = 1000, Height = 720, Content = view };
        try
        {
            window.Show();
            var editor = view.FindControl<AvaloniaEdit.TextEditor>("StoryTextEditor")!;
            await WaitUntil(() => editor.Text.Contains("Текст"));
            editor.Select(5, 0);
            var menu = view.BuildStoryCommands((5, "{w}"));
            Assert.StartsWith("Изменить", Assert.IsType<MenuItem>(menu[0]).Header!.ToString());
            Assert.IsType<Separator>(menu[1]);
            var items = menu.OfType<MenuItem>().ToArray();
            Assert.Contains(items, item => Equals(item.Header, "Вставить в сюжет"));
            Assert.DoesNotContain(items, item => Equals(item.Header, "Форматирование"));
            Assert.DoesNotContain(items, item => Equals(item.Header, "Вырезать"));
            Assert.DoesNotContain(items, item => Equals(item.Header, "Отменить · Ctrl+Z"));
            editor.Select(5, 1);
            Assert.Equal("Копировать", Assert.Single(view.BuildStoryCommands(canPaste: true).OfType<MenuItem>()).Header);
            editor.Select(0, 5);
            var selection = view.BuildStoryCommands((5, "{w}")).OfType<MenuItem>().ToArray();
            Assert.Contains(selection, item => Equals(item.Header, "Вырезать"));
            Assert.DoesNotContain(selection, item => Equals(item.Header, "Вставить из буфера"));
            Assert.Contains(view.BuildStoryCommands(canPaste: true).OfType<MenuItem>(), item => Equals(item.Header, "Вставить из буфера"));
            var format = selection.Single(item => Equals(item.Header, "Форматирование"));
            Assert.DoesNotContain(format.Items.OfType<MenuItem>(), item => Equals(item.Header, "Сбросить форматирование"));
            var strike = format.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Зачёркнутый"));
            strike.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Contains(vm.FormattingAt(0, 5), tag => tag.Name == "s");
            Assert.Contains(view.BuildStoryCommands().OfType<MenuItem>(), item => Equals(item.Header, "Отменить · Ctrl+Z"));
            vm.UndoRichEdit(false);
            Assert.Contains(view.BuildStoryCommands().OfType<MenuItem>(), item => Equals(item.Header, "Повторить · Ctrl+Y"));
        }
        finally
        {
            window.Close();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [AvaloniaFact]
    public async Task SceneMarkupValidatesAllDialoguesBeforeSwitchingOrSaving()
    {
        var root = Directory.CreateTempSubdirectory("renpy-markup-").FullName;
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        var script = Path.Combine(game, "script.rpy");
        File.WriteAllText(script, """
            define a = Character("Анна")
            label start:
                "{b}Первая{/b}"
                a "Вторая"
                return
            """);
        var vm = new StoryTextEditorWindowViewModel(new ProjectContext { ProjectName = "Markup", ProjectPath = root },
            new StoryStorageService(new RenPyStoryParser(), new DatabaseLogService()), new TestDialogs());
        var view = new StoryTextEditorView { DataContext = vm };
        var window = new Window { Width = 1200, Height = 720, Content = view };
        try
        {
            window.Show();
            var editor = view.FindControl<AvaloniaEdit.TextEditor>("StoryTextEditor")!;
            var raw = view.FindControl<AvaloniaEdit.TextEditor>("MarkupEditor")!;
            await WaitUntil(() => editor.Text.Contains("Вторая"));
            editor.TextArea.Focus();
            void Toggle() => window.KeyPressQwerty(PhysicalKey.M, RawInputModifiers.Control | RawInputModifiers.Shift);
            Toggle();
            Assert.False(editor.IsVisible);
            Assert.Equal("{b}Первая{/b}\nВторая", raw.Text);
            raw.Text = "Изменено\n{i}Ошибка{/b}";
            Assert.True(vm.HasPendingSourceDraft);
            Toggle();
            Assert.False(editor.IsVisible);
            Assert.Contains("Первая", vm.FullPlainText);
            raw.Text = "Изменено\\nпродолжение\n{i}Вторая{/i}";
            Toggle();
            Assert.True(editor.IsVisible);
            Assert.Contains("Изменено\nпродолжение", editor.Text);
            Assert.False(vm.HasPendingSourceDraft);
            Toggle();
            Assert.Equal(2, raw.Document.LineCount);
            raw.Select(raw.Text.Length, 0);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.EndsWith(@"\n", raw.Text);
            raw.Text = raw.Text[..^2];
            raw.Text = raw.Text.Replace("Вторая", "Ответ");
            Assert.True(await view.SaveStoryAsync());
            Assert.Contains("a \"{i}Ответ{/i}\"", File.ReadAllText(script));
            Assert.False(vm.HasPendingSourceDraft);
        }
        finally
        {
            window.Close();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [AvaloniaFact]
    public async Task QuickFontSupportsSelectionResetUndoAndTyping()
    {
        var root = Directory.CreateTempSubdirectory("renpy-quickfont-").FullName;
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        var fonts = Directory.CreateDirectory(Path.Combine(game, "fonts")).FullName;
        using (var source = AssetLoader.Open(new Uri("avares://Avalonia.Fonts.Inter/Assets/Inter-Regular.ttf")))
        using (var target = File.Create(Path.Combine(fonts, "Clacon2.ttf")))
            source.CopyTo(target);
        File.WriteAllText(Path.Combine(game, "script.rpy"), """
            define config.font_name_map["cla"] = "Clacon2.ttf"
            label start:
                "{b}Первая{/b}"
                "Вторая"
            """);
        var vm = new StoryTextEditorWindowViewModel(new ProjectContext { ProjectName = "Fonts", ProjectPath = root },
            new StoryStorageService(new RenPyStoryParser(), new DatabaseLogService()), new TestDialogs());
        var view = new StoryTextEditorView { DataContext = vm };
        var window = new Window { Width = 1230, Height = 720, Content = view };
        try
        {
            window.Show();
            var editor = view.FindControl<AvaloniaEdit.TextEditor>("StoryTextEditor")!;
            await WaitUntil(() => editor.Text.Contains("Вторая"));
            void ChooseFont()
            {
                window.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.Control | RawInputModifiers.Shift);
                Assert.True(view.FindControl<Border>("Picker")!.IsVisible);
                window.KeyTextInput("cla");
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            }
            editor.TextArea.Focus();
            editor.Select(0, 6);
            ChooseFont();
            Assert.Equal(6, editor.SelectionLength);
            Assert.Contains(vm.FormattingAt(0, 6), t => t.Name == "font" && t.Value == "cla");
            view.FindControl<Button>("StoryFont")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.KeyTextInput("умолч");
            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            Assert.DoesNotContain(vm.FormattingAt(0, 6), t => t.Name == "font");
            Assert.Contains(vm.FormattingAt(0, 6), t => t.Name == "b");
            editor.Select(0, editor.Text.Length);
            var multi = view.BuildStoryCommands(canPaste: true).OfType<MenuItem>().Select(item => item.Header).ToArray();
            Assert.Contains("Шрифт · Ctrl+Shift+F", multi);
            Assert.DoesNotContain("Вырезать", multi);
            Assert.DoesNotContain("Форматирование", multi);
            Assert.DoesNotContain("Вставить из буфера", multi);
            ChooseFont();
            Assert.Equal("cla", view.FindControl<TextBlock>("CurrentFont")!.Text);
            Assert.Contains(vm.FormattingAt(0, 6), t => t.Value == "cla");
            Assert.Contains(vm.FormattingAt(editor.Text.Length - 6, 6), t => t.Value == "cla");
            window.KeyPressQwerty(PhysicalKey.Z, RawInputModifiers.Control);
            Assert.DoesNotContain(vm.FormattingAt(0, 6), t => t.Name == "font");
            Assert.DoesNotContain(vm.FormattingAt(editor.Text.Length - 6, 6), t => t.Name == "font");
            editor.Select(editor.Text.Length, 0);
            ChooseFont();
            window.KeyTextInput("!");
            Assert.Contains("{font=cla}!{/font}", vm.ActiveMarkup);
        }
        finally
        {
            window.Close();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!condition())
            await Task.Delay(20, timeout.Token);
    }

    private sealed class TestDialogs : IApplicationDialogService
    {
        public Task ShowMessageAsync(string title, string message) => Task.CompletedTask;
        public Task ShowErrorAsync(string title, string message, Exception? exception = null) =>
            Task.FromException(new InvalidOperationException(message, exception));
    }
}
