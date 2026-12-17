using Avalonia;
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
            await WaitUntil(() => vm.FullPlainText.Contains("Other file") || vm.FullPlainText.Contains("One ◇◇◇Two"));
            vm.SelectedLabel = vm.Labels.Single(label => label.Name == "start");
            await WaitUntil(() => vm.FullPlainText.Contains("One ◇◇◇Two"));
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
            var mode = Assert.IsType<ComboBox>(view.FindControl<ComboBox>("StoryMode"));
            mode.SelectedIndex = 2;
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
            mode.SelectedIndex = 3;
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
        var routes = view.FindControl<ListBox>("StoryRoutes")!;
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
            Assert.Equal("All labels", vm.SelectedRoute?.Name);
            await ClickItem(routes, vm.Routes.Single(route => route.Name == "One scene"));
            await WaitUntil(() => vm.Labels.Count == 1 && editor.Text.Contains("First scene"));
            await ClickItem(routes, vm.Routes.Single(route => route.Name == "All labels"));
            await WaitUntil(() => vm.Labels.Count == 2 && editor.Text.Contains("First scene"));
            await ClickItem(labels, vm.Labels.Single(label => label.Name == "chapter"));
            await WaitUntil(() => editor.Text.Contains("Second scene"));
            Assert.Equal(vm.SelectedLabel, labels.SelectedItem);

            editor.Document.Replace(editor.Text.IndexOf("Second scene", StringComparison.Ordinal), "Second scene".Length, "Edited scene");
            await ClickItem(labels, vm.Labels.Single(label => label.Name == "start"));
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

            view.FindControl<ComboBox>("StoryMode")!.SelectedIndex = 2;
            await WaitUntil(() => source.Text == "First scene");
            source.Text = "{b}Invalid source";
            Assert.True(vm.HasPendingSourceDraft);
            await ClickItem(labels, vm.Labels.Single(label => label.Name == "chapter"));
            await Choose("Don't Save");
            await WaitUntil(() => editor.Text.Contains("Edited scene"));
            Assert.Equal("chapter", vm.SelectedLabel?.Name);
            Assert.False(vm.HasPendingSourceDraft);
            Assert.Contains("First scene", File.ReadAllText(script));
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

            view.FindControl<ComboBox>("StoryMode")!.SelectedIndex = 3;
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
