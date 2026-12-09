using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using RenPyVisualScriptMVVM.Modules.StoryEditor.Views;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;
using RenPyVisualScriptMVVM.Modules.GraphEditor.ViewModels;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Views;
using RenPyVisualScriptMVVM.Core.Models;
using RenPyVisualScriptMVVM.Core.Services.Interfaces;
using RenPyVisualScriptMVVM.Modules.Editors.Controls;
using RenPyVisualScriptMVVM.Modules.Editors.Models;
using RenPyVisualScriptMVVM.Modules.Editors.Services;
using RenPyVisualScriptMVVM.Modules.Editors.ViewModels;
using RenPyVisualScriptMVVM.Modules.Editors.Views;
using Xunit;
using RenPyVisualScriptMVVM.Modules.Projects.Models;

namespace GraphSync.Tests;

public sealed class ProjectExplorerTests
{
    [AvaloniaFact]
    public void ExplorerLoadsTabsAndFiltersSymbolsAndAssets()
    {
        var context = new ProjectContext();
        var vm = new ScriptEditorViewModel(context, null!, new IDESettings(), null!,
            new EditorNavigationService(), null!, null!, null!);
        vm.CharacterList.Add(new Character("e", "#ABCDEF", "Eileen", "game/characters.rpy", 1));
        vm.LabelList.Add(new LabelOutlineItem("start", "script.rpy", "game/script.rpy", 5, 1, 5, []));
        vm.LabelList.Add(new LabelOutlineItem("chapter", "chapter.rpy", "game/chapter.rpy", 3, 1, 3, []));
        vm.ImageResources.Add(new ResourceFileItem("game/images/forest.png", "", 0));
        var root = new FileNode(Path.GetTempPath(), isRoot: true);
        root.Children.Add(new FileNode(Path.Combine(root.FullPath, "scene.rpy"), root));
        root.Children.Add(new FileNode(Path.Combine(root.FullPath, "notes.txt"), root));
        vm.FileTreeNodes.Add(root);
        vm.Explorer.Refresh();
        var window = new ScriptEditor { DataContext = vm, Width = 1280, Height = 850 };
        window.Show();
        try
        {
            var tabs = Assert.IsType<TabControl>(window.FindControl<TabControl>("ExplorerTabs"));
            var explorer = Assert.IsType<TabControl>(window.FindControl<TabControl>("RightDock"));
            var workspace = Assert.IsType<Grid>(window.FindControl<Grid>("WorkspaceGrid"));
            var activityBar = Assert.IsType<Border>(workspace.Children[0]);
            var tools = Assert.IsType<StackPanel>(activityBar.Child);
            var toggle = Assert.IsType<Button>(tools.Children[0]);
            toggle.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.False(explorer.IsVisible);
            Assert.Equal(0, workspace.ColumnDefinitions[Grid.GetColumn(explorer)].Width.Value);
            toggle.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.True(explorer.IsVisible);
            Assert.Equal(360, workspace.ColumnDefinitions[Grid.GetColumn(explorer)].Width.Value);
            Assert.Equal(3, tabs.ItemCount);
            vm.Explorer.SymbolQuery = "Eileen";
            Assert.Single(vm.Explorer.Characters);
            Assert.Empty(vm.Explorer.LabelGroups);
            vm.Explorer.SymbolQuery = "chapter.rpy";
            Assert.Single(vm.Explorer.LabelGroups);
            tabs.SelectedIndex = 1;
            vm.Explorer.FileQuery = "scene";
            Assert.Single(vm.Explorer.Files);
            Assert.Equal("scene.rpy", Assert.Single(root.VisibleChildren).Name);
            vm.Explorer.FileQuery = "missing";
            Assert.Empty(vm.Explorer.Files);
            tabs.SelectedIndex = 2;
            Assert.Single(vm.Explorer.AssetRows);
            vm.Explorer.AssetQuery = ".ogg";
            Assert.Empty(vm.Explorer.Assets);
            vm.Explorer.AssetQuery = "forest";
            Assert.Single(vm.Explorer.Assets);
            vm.Explorer.Grid = false;
            Assert.Single(vm.Explorer.Assets);
            Assert.False(vm.Explorer.Grid);
            tabs.SelectedIndex = 0;
            Assert.Equal("chapter.rpy", vm.Explorer.SymbolQuery);
            Assert.Equal("forest", vm.Explorer.AssetQuery);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void AudioUsesTheTrackListAndClearsTheTransportWhenLeavingTheCategory()
    {
        var context = new ProjectContext();
        var vm = new ScriptEditorViewModel(context, null!, new IDESettings(), null!,
            new EditorNavigationService(), null!, null!, null!);
        var missingPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "theme.ogg");
        var track = new ResourceFileItem(missingPath, "", 1);
        vm.AudioResources.Add(track);
        var window = new ScriptEditor { DataContext = vm, Width = 1280, Height = 850 };
        window.Show();
        try
        {
            window.FindControl<TabControl>("ExplorerTabs")!.SelectedIndex = 2;
            var player = window.FindControl<MediaPreviewControl>("ExplorerAudioPlayer")!;
            Assert.False(player.IsVisible);

            vm.Explorer.Category = 1;
            Assert.False(vm.Explorer.UseAssetGrid);
            Assert.True(vm.Explorer.Grid);
            Assert.True(player.IsVisible);
            vm.Explorer.SelectedAsset = track;
            Assert.Equal("theme.ogg", player.FindControl<TextBlock>("TrackName")!.Text);
            Assert.True(player.FindControl<Button>("PlayButton")!.IsEnabled);
            player.TogglePlayback();
            Assert.Contains("could not be found", player.FindControl<TextBlock>("PlaybackError")!.Text);

            vm.Explorer.Category = 2;
            Assert.True(vm.Explorer.UseAssetGrid);
            Assert.False(player.IsVisible);
            Assert.False(player.FindControl<Button>("PlayButton")!.IsEnabled);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ExplorerAndStoryKeepTheSameControlsWhenChangingDock()
    {
        var vm = new ScriptEditorViewModel(new ProjectContext(), null!, new IDESettings(), null!,
            new EditorNavigationService(), null!, null!, null!);
        var window = new ScriptEditor { DataContext = vm, Width = 1280, Height = 850 };
        window.Show();
        try
        {
            var explorer = window.FindControl<Grid>("ExplorerDock")!;
            var explorerTabs = window.FindControl<TabControl>("ExplorerTabs")!;
            var left = window.FindControl<TabControl>("LeftDock")!;
            var right = window.FindControl<TabControl>("RightDock")!;
            var center = window.FindControl<TabControl>("CenterDock")!;
            var bottom = window.FindControl<TabControl>("BottomDock")!;
            explorerTabs.SelectedIndex = 1;

            Choose(PlacementMenu(Assert.IsType<TabItem>(right.SelectedItem)), "Dock Left");
            Assert.Empty(right.Items);
            var docked = Assert.IsType<TabItem>(left.SelectedItem);
            Assert.Contains(explorer, Assert.IsType<Border>(docked.Content).GetLogicalDescendants());
            Assert.Equal(1, explorerTabs.SelectedIndex);

            Choose(PlacementMenu(docked), "Float in Window");
            Assert.Empty(left.Items);
            var floating = Assert.Single(window.OwnedWindows, child => child.Title == "Project Explorer");
            var floatFrame = Assert.IsType<Border>(floating.Content);
            Assert.Contains(explorer, floatFrame.GetLogicalDescendants());
            floating.Close();
            docked = Assert.IsType<TabItem>(left.SelectedItem);
            Assert.Contains(explorer, Assert.IsType<Border>(docked.Content).GetLogicalDescendants());

            vm.OpenStoryTextEditorCmd.Execute(null);
            var story = window.FindControl<StoryTextEditorView>("StoryTextEditorHost")!;
            var storyTab = Assert.IsType<TabItem>(center.SelectedItem);
            Assert.Contains(story, Assert.IsType<Border>(storyTab.Content).GetLogicalDescendants());
            Choose(PlacementMenu(storyTab), "Dock Bottom");
            Assert.Same(window.FindControl<TabItem>("ScriptsWorkspace"), center.SelectedItem);
            Assert.Contains(story, Assert.IsType<Border>(Assert.IsType<TabItem>(bottom.SelectedItem).Content).GetLogicalDescendants());
            Assert.Same(vm.StoryTextEditorVm, story.DataContext);
        }
        finally { window.Close(); }

        static MenuFlyout PlacementMenu(TabItem tab) =>
            Assert.IsType<MenuFlyout>(Assert.IsType<DockPanel>(tab.Header).Children.OfType<Button>().Single().Flyout);

        static void Choose(MenuFlyout menu, string choice) =>
            menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, choice)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }

    [AvaloniaFact]
    public async Task DockedGraphRetainsTheCanvasAndViewportWhenFloating()
    {
        var root = Directory.CreateTempSubdirectory("renpy-dock-graph-").FullName;
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        File.WriteAllText(Path.Combine(game, "script.rpy"), "label start:\n    return\n");
        var vm = new ScriptEditorViewModel(new ProjectContext(), null!, new IDESettings(), null!,
            new EditorNavigationService(), null!, null!, null!);
        var graph = new GraphEditorWindowViewModel();
        graph.LoadSnapshot(new RenPyStructureReader().Read(root), "Dock test", root);
        var window = new ScriptEditor { DataContext = vm, Width = 1280, Height = 850 };
        window.Show();
        try
        {
            vm.PresentGraph!(graph);
            var center = window.FindControl<TabControl>("CenterDock")!;
            var graphTab = Assert.IsType<TabItem>(center.SelectedItem);
            var view = Assert.Single(Assert.IsType<Border>(graphTab.Content).GetLogicalDescendants().OfType<GraphEditorView>());
            var canvas = view.FindControl<GraphCanvas>("GraphCanvas")!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (canvas.Bounds.Width <= 0 || canvas.Bounds.Height <= 0)
                await Task.Delay(20, timeout.Token);

            var node = Assert.Single(canvas.Nodes, candidate => candidate.Title == "start");
            canvas.ApplyViewport(38, 75, 1.5);

            var options = Assert.IsType<DockPanel>(graphTab.Header).Children.OfType<Button>().Single();
            var menu = Assert.IsType<MenuFlyout>(options.Flyout);
            menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Float in Window"))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

            var floating = Assert.Single(window.OwnedWindows, child => child.Title == "Story Graph");
            Assert.Contains(view, Assert.IsType<Border>(floating.Content).GetLogicalDescendants());
            Assert.Same(node, Assert.Single(canvas.Nodes, candidate => candidate.Title == "start"));
            Assert.Equal(1.5, canvas.ViewportZoom);

            floating.Close();
            Assert.Contains(view, Assert.IsType<Border>(Assert.IsType<TabItem>(center.SelectedItem).Content).GetLogicalDescendants());
            Assert.Equal(1.5, canvas.ViewportZoom);
        }
        finally
        {
            window.Close();
            Directory.Delete(root, recursive: true);
        }
    }
}
