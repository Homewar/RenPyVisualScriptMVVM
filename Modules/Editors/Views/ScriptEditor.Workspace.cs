using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using RenPyVisualScriptMVVM.Modules.Editors.ViewModels;
using RenPyVisualScriptMVVM.Modules.GraphEditor.ViewModels;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Views;
using RenPyVisualScriptMVVM.Modules.StoryEditor.Views;

namespace RenPyVisualScriptMVVM.Modules.Editors.Views;

public partial class ScriptEditor
{
    private enum DockPosition { Center, Left, Right, Top, Bottom, Floating }

    private sealed record PaneLayout(DockPosition Position, DockPosition ReturnPosition,
        double Width = 860, double Height = 600, int? X = null, int? Y = null, bool Hidden = false);

    private sealed class WorkspaceLayout
    {
        public StoryTextEditorView.LayoutSettings? Story { get; init; }
        public Dictionary<string, PaneLayout> Panes { get; init; } = new();
        public Dictionary<DockPosition, double> Sizes { get; init; } = new();
    }

    private sealed class WorkspacePane(string title, Border frame, DockPanel header, DockPanel body, PaneLayout layout)
    {
        public string Title { get; } = title;
        public Border Frame { get; } = frame;
        public DockPanel Header { get; } = header;
        public DockPanel Body { get; } = body;
        public PaneLayout Layout { get; set; } = layout;
        public TabItem? Tab { get; set; }
        public Window? Window { get; set; }
    }

    private const string WorkspaceDragFormat = "application/x-renpy-workspace-pane";
    private readonly Dictionary<string, WorkspacePane> _workspacePanes = new();
    private readonly Dictionary<DockPosition, double> _dockSizes = new();
    private WorkspaceLayout _workspaceLayout = new();
    private ScriptEditorViewModel? _workspaceModel;
    private GraphEditorView? _workspaceGraph;
    private Grid _dockTargets = null!;
    private Point? _paneDragStart;
    private WorkspacePane? _draggingPane;
    private DockPosition? _dropDockPosition;
    private bool _syncingWorkspace;
    private bool _closingWorkspace;

    private static string WorkspaceLayoutPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "RenPyVisualScriptMVVM", "workspace-layout.json");

    private void InitializeWorkspaceDock()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime)
        {
            try
            {
                if (JsonSerializer.Deserialize<WorkspaceLayout>(File.ReadAllText(WorkspaceLayoutPath)) is { } layout)
                    _workspaceLayout = new WorkspaceLayout
                    {
                        Story = layout.Story, Panes = layout.Panes ?? new(), Sizes = layout.Sizes ?? new()
                    };
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        }

        foreach (var (position, size) in _workspaceLayout.Sizes)
            if (double.IsFinite(size) && size > 0)
                _dockSizes[position] = size;

        StoryTextEditorHost.ShowGraph = ShowStoryGraphAsync;
        if (_workspaceLayout.Story is { } storySettings) StoryTextEditorHost.RestoreLayout(storySettings);
        DockStaging.Children.Clear();
        RegisterPane("Explorer", "Project Explorer", ExplorerDock, DockPosition.Right);
        RegisterPane("Story", "Story Text", StoryTextEditorHost, DockPosition.Center);

        CenterDock.SelectionChanged += (_, e) =>
        {
            if (ReferenceEquals(e.Source, CenterDock))
                SyncCenterSelection();
        };
        CenterDock.SelectedItem = ScriptsWorkspace;
        WorkspaceGrid.SizeChanged += (_, _) => UpdateDockLimits();
        CreateDockTargets();
    }

    private void RestoreExplorerDock()
    {
        var explorer = _workspacePanes["Explorer"];
        if (!explorer.Layout.Hidden)
            ShowPane(explorer);

        var story = _workspacePanes["Story"];
        if (!story.Layout.Hidden)
            ShowPane(story);
        CenterDock.SelectedItem = ScriptsWorkspace;
    }

    private WorkspacePane RegisterPane(string id, string title, Control view, DockPosition defaultPosition)
    {
        var stored = _workspaceLayout.Panes.GetValueOrDefault(id);
        var layout = stored is not null && Enum.IsDefined(stored.Position) && Enum.IsDefined(stored.ReturnPosition) &&
                     stored.ReturnPosition != DockPosition.Floating
            ? stored
            : new PaneLayout(defaultPosition, defaultPosition, Hidden: id != "Explorer");
        var header = new DockPanel { LastChildFill = true, Margin = new Thickness(8, 2) };
        var menu = new MenuFlyout();
        var options = new Button { Content = "⋯", Flyout = menu };
        options.Classes.Add("icon");
        ToolTip.SetTip(options, "Panel placement");
        DockPanel.SetDock(options, Dock.Right);
        header.Children.Add(options);
        var handle = new Border
        {
            Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.SizeAll),
            Child = new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center }
        };
        ((TextBlock)handle.Child).Classes.Add("panelTitle");
        ToolTip.SetTip(handle, "Drag to dock this panel");
        header.Children.Add(handle);
        DockPanel.SetDock(header, Dock.Top);

        var body = new DockPanel { Children = { view } };
        var frame = new Border { Child = body, DataContext = DataContext };
        frame.Bind(BackgroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("WorkbenchPanel"));
        var pane = new WorkspacePane(title, frame, header, body, layout);
        _workspacePanes.Add(id, pane);

        AddPlacement("Float in Window", DockPosition.Floating);
        AddPlacement("Dock Left", DockPosition.Left);
        AddPlacement("Dock Right", DockPosition.Right);
        AddPlacement("Dock Top", DockPosition.Top);
        AddPlacement("Dock Bottom", DockPosition.Bottom);
        AddPlacement("Dock as Tab", DockPosition.Center);
        var hide = new MenuItem { Header = "Hide Panel" };
        hide.Click += (_, _) => HidePane(pane);
        menu.Items.Add(new Separator());
        menu.Items.Add(hide);

        handle.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed)
                _paneDragStart = e.GetPosition(handle);
        };
        handle.PointerReleased += (_, _) => _paneDragStart = null;
        handle.PointerMoved += (_, e) => DragPane(pane, handle, e);
        return pane;

        void AddPlacement(string label, DockPosition position)
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) => MovePane(pane, position);
            menu.Items.Add(item);
        }
    }

    private void BindWorkspaceModel()
    {
        if (_workspaceModel is not null)
        {
            _workspaceModel.PropertyChanged -= WorkspaceModelChanged;
            _workspaceModel.PresentGraph = null;
        }
        if (_workspaceModel != ViewModel)
            CloseDockedGraph();
        _workspaceModel = ViewModel;
        foreach (var pane in _workspacePanes.Values)
        {
            pane.Frame.DataContext = DataContext;
            if (pane.Window is { } window)
                window.DataContext = DataContext;
        }
        if (_workspaceModel is not null)
        {
            _workspaceModel.PropertyChanged += WorkspaceModelChanged;
            _workspaceModel.PresentGraph = PresentGraph;
            WorkspaceModelChanged(null, new PropertyChangedEventArgs(nameof(ScriptEditorViewModel.MainEditorSelectedIndex)));
        }
    }

    private void WorkspaceModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_syncingWorkspace || e.PropertyName != nameof(ScriptEditorViewModel.MainEditorSelectedIndex))
            return;
        switch (_workspaceModel?.MainEditorSelectedIndex)
        {
            case 0: CenterDock.SelectedItem = ScriptsWorkspace; break;
            case 1: ShowPane(_workspacePanes["Story"]); break;
        }
    }

    private void SyncCenterSelection()
    {
        if (_syncingWorkspace || _workspaceModel is not { } vm)
            return;

        _syncingWorkspace = true;
        try
        {
            var selected = CenterDock.SelectedItem;
            vm.MainEditorSelectedIndex = ReferenceEquals(selected, _workspacePanes["Story"].Tab) && selected is not null ? 1
                : ReferenceEquals(selected, ScriptsWorkspace) ? 0 : 2;
        }
        finally { _syncingWorkspace = false; }
    }

    private void ShowStoryPane_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not null)
            ShowPane(_workspacePanes["Story"]);
    }

    private void PresentGraph(GraphEditorWindowViewModel model)
    {
        if (_workspaceGraph is null)
        {
            _workspaceGraph = new GraphEditorView { DataContext = model };
            _workspaceGraph.CloseRequested += CloseDockedGraph;
            RegisterPane("Graph", "Story Graph", _workspaceGraph, DockPosition.Center);
        }
        ShowPane(_workspacePanes["Graph"]);
    }

    private void CloseDockedGraph()
    {
        if (_workspaceGraph is not { } view)
            return;

        var pane = _workspacePanes["Graph"];
        CaptureFloatingLayout(pane);
        _workspaceLayout.Panes["Graph"] = pane.Layout;
        view.Finish();
        RemovePaneHost(pane);
        _workspacePanes.Remove("Graph");
        _workspaceGraph = null;
    }

    private void ShowPane(WorkspacePane pane)
    {
        if (pane.Window is { } window)
        {
            if (window.WindowState == WindowState.Minimized)
                window.WindowState = WindowState.Normal;
            window.Activate();
            SyncCenterSelection();
            return;
        }
        if (pane.Tab is { Parent: TabControl tabs } tab)
        {
            tabs.SelectedItem = tab;
            SyncCenterSelection();
            return;
        }
        MovePane(pane, pane.Layout.Position);
    }

    private void MovePane(WorkspacePane pane, DockPosition position)
    {
        if (_closingWorkspace || position == DockPosition.Floating && !IsVisible)
            return;
        if (pane.Layout.Position == position && (pane.Window is not null || pane.Tab is not null))
        {
            ShowPane(pane);
            return;
        }

        CaptureFloatingLayout(pane);
        RemovePaneHost(pane);
        pane.Layout = pane.Layout with
        {
            Position = position,
            ReturnPosition = position == DockPosition.Floating ? pane.Layout.ReturnPosition : position,
            Hidden = false
        };

        if (position == DockPosition.Floating)
        {
            FloatPane(pane);
            return;
        }

        var tabs = DockTabs(position);
        var tab = new TabItem { Header = pane.Header };
        pane.Tab = tab;
        tab.Content = pane.Frame;
        tabs.Items.Add(tab);
        ResizeDock(position);
        tabs.SelectedItem = tab;
        SyncCenterSelection();
    }

    private void FloatPane(WorkspacePane pane)
    {
        var layout = pane.Layout;
        pane.Body.Children.Insert(0, pane.Header);
        var window = new Window
        {
            Title = pane.Title, DataContext = DataContext, Content = pane.Frame,
            Width = Math.Clamp(double.IsFinite(layout.Width) ? layout.Width : 860, 320, 2400),
            Height = Math.Clamp(double.IsFinite(layout.Height) ? layout.Height : 600, 260, 1800),
            MinWidth = 320, MinHeight = 260,
            ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        if (layout.X is int x && layout.Y is int y && Screens.All.Any(screen => screen.WorkingArea.Contains(new PixelPoint(x, y))))
        {
            window.Position = new PixelPoint(x, y);
            window.WindowStartupLocation = WindowStartupLocation.Manual;
        }

        pane.Window = window;
        var returnToDock = false;
        window.Closing += (_, args) =>
        {
            if (pane.Window != window)
                return;
            CaptureFloatingLayout(pane);
            if (pane.Title == "Story Graph" && _workspaceGraph?.IsSaving == true)
            {
                args.Cancel = true;
                return;
            }
            returnToDock = args.CloseReason is not (WindowCloseReason.OwnerWindowClosing or
                WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown);
        };
        window.Closed += (_, _) =>
        {
            if (pane.Window != window || !returnToDock)
                return;
            RemovePaneHost(pane);
            MovePane(pane, pane.Layout.ReturnPosition);
        };
        window.Show(this);
    }

    private static void CaptureFloatingLayout(WorkspacePane pane)
    {
        if (pane.Window is { WindowState: WindowState.Normal } window)
            pane.Layout = pane.Layout with
            {
                Width = window.Bounds.Width, Height = window.Bounds.Height,
                X = window.Position.X, Y = window.Position.Y
            };
    }

    private void HidePane(WorkspacePane pane)
    {
        CaptureFloatingLayout(pane);
        pane.Layout = pane.Layout with { Hidden = true };
        RemovePaneHost(pane);
    }

    private void RemovePaneHost(WorkspacePane pane)
    {
        if (pane.Tab is { Parent: TabControl tabs } tab)
        {
            RememberDockSize(pane.Layout.Position);
            if (tabs == CenterDock && tabs.SelectedItem == tab)
                tabs.SelectedItem = ScriptsWorkspace;
            pane.Tab = null;
            tab.Header = null;
            tab.Content = null;
            tabs.Items.Remove(tab);
            ResizeDock(pane.Layout.Position);
        }
        if (pane.Window is { } window)
        {
            pane.Window = null;
            pane.Body.Children.Remove(pane.Header);
            window.Content = null;
            if (window.IsVisible)
                window.Close();
        }
    }

    private TabControl DockTabs(DockPosition position) => position switch
    {
        DockPosition.Left => LeftDock, DockPosition.Right => RightDock,
        DockPosition.Top => TopDock, DockPosition.Bottom => BottomDock, _ => CenterDock
    };

    private void ResizeDock(DockPosition position)
    {
        if (position == DockPosition.Center)
            return;

        var tabs = DockTabs(position);
        var shown = tabs.Items.Count > 0;
        tabs.IsVisible = shown;
        var size = shown ? _dockSizes.GetValueOrDefault(position, DefaultDockSize(position)) : 0;
        var host = WorkspaceGrid;

        switch (position)
        {
            case DockPosition.Left:
            case DockPosition.Right:
                var column = host.ColumnDefinitions[Grid.GetColumn(tabs)];
                column.MinWidth = shown ? 180 : 0;
                column.Width = new GridLength(Math.Clamp(size, column.MinWidth, 850));
                (position == DockPosition.Left ? LeftDockSplitter : RightDockSplitter).IsVisible = shown;
                break;
            case DockPosition.Top:
            case DockPosition.Bottom:
                var row = host.RowDefinitions[Grid.GetRow(tabs)];
                row.MinHeight = shown ? 130 : 0;
                row.Height = new GridLength(Math.Clamp(size, row.MinHeight, 620));
                (position == DockPosition.Top ? TopDockSplitter : BottomDockSplitter).IsVisible = shown;
                break;
        }
        UpdateDockLimits();
    }

    private void UpdateDockLimits()
    {
        var grid = WorkspaceGrid;
        foreach (var column in new[] { grid.ColumnDefinitions[1], grid.ColumnDefinitions[5] })
            column.MaxWidth = grid.Bounds.Width > 0 ? Math.Max(column.MinWidth, grid.Bounds.Width * .43) : 850;
        foreach (var row in new[] { grid.RowDefinitions[0], grid.RowDefinitions[4] })
            row.MaxHeight = grid.Bounds.Height > 0 ? Math.Max(row.MinHeight, grid.Bounds.Height * .41) : 620;
    }

    private static double DefaultDockSize(DockPosition position) =>
        position is DockPosition.Left or DockPosition.Right ? 360 : 290;

    private void RememberDockSize(DockPosition position)
    {
        if (position is DockPosition.Center or DockPosition.Floating)
            return;

        var tabs = DockTabs(position);
        var size = position is DockPosition.Left or DockPosition.Right ? tabs.Bounds.Width : tabs.Bounds.Height;
        if (tabs.IsVisible && size > 0)
            _dockSizes[position] = size;
    }

    private void ResetWorkspace_OnClick(object? sender, RoutedEventArgs e)
    {
        _workspaceLayout = new();
        Restore("Explorer", DockPosition.Right);
        Restore("Story", DockPosition.Center);
        Restore("Graph", DockPosition.Center);
        _dockSizes.Clear();
        foreach (var position in new[] { DockPosition.Left, DockPosition.Right, DockPosition.Top, DockPosition.Bottom })
            ResizeDock(position);
        CenterDock.SelectedItem = ScriptsWorkspace;

        void Restore(string id, DockPosition position)
        {
            if (!_workspacePanes.TryGetValue(id, out var pane))
                return;
            var shown = pane.Window is not null || pane.Tab is not null || id == "Explorer";
            RemovePaneHost(pane);
            pane.Layout = new PaneLayout(position, position, Hidden: !shown);
            if (shown)
                ShowPane(pane);
        }
    }

    private void CloseWorkspaceDock()
    {
        _closingWorkspace = true;
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime)
        {
            foreach (var (id, pane) in _workspacePanes)
            {
                CaptureFloatingLayout(pane);
                RememberDockSize(pane.Layout.Position);
                _workspaceLayout.Panes[id] = pane.Layout;
            }
            try
            {
                var path = WorkspaceLayoutPath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, JsonSerializer.Serialize(new WorkspaceLayout
                {
                    Story = StoryTextEditorHost.CaptureLayout(), Panes = _workspaceLayout.Panes, Sizes = _dockSizes
                }));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        CloseDockedGraph();
        if (_workspaceModel is not null)
        {
            _workspaceModel.PropertyChanged -= WorkspaceModelChanged;
            _workspaceModel.PresentGraph = null;
        }
    }

    private void CreateDockTargets()
    {
        _dockTargets = new Grid { IsVisible = false, ZIndex = 20 };
        Grid.SetColumn(_dockTargets, 1);
        Grid.SetColumnSpan(_dockTargets, 5);
        Grid.SetRowSpan(_dockTargets, 5);
        WorkspaceGrid.Children.Add(_dockTargets);

        AddTarget(DockPosition.Top, HorizontalAlignment.Center, VerticalAlignment.Top);
        AddTarget(DockPosition.Bottom, HorizontalAlignment.Center, VerticalAlignment.Bottom);
        AddTarget(DockPosition.Left, HorizontalAlignment.Left, VerticalAlignment.Center);
        AddTarget(DockPosition.Right, HorizontalAlignment.Right, VerticalAlignment.Center);
        AddTarget(DockPosition.Center, HorizontalAlignment.Center, VerticalAlignment.Center);

        void AddTarget(DockPosition position, HorizontalAlignment horizontal, VerticalAlignment vertical)
        {
            var target = new Border
            {
                HorizontalAlignment = horizontal, VerticalAlignment = vertical, Margin = new Thickness(14),
                Padding = new Thickness(16, 10), CornerRadius = new CornerRadius(5),
                Child = new TextBlock { Text = position == DockPosition.Center ? "Dock as Tab" : $"Dock {position}" }
            };
            target.Bind(BackgroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("WorkbenchSelection"));
            DragDrop.SetAllowDrop(target, true);
            target.AddHandler(DragDrop.DragOverEvent, (_, e) =>
            {
                if (e.Data.Get(WorkspaceDragFormat) is string)
                {
                    e.DragEffects = DragDropEffects.Move;
                    e.Handled = true;
                }
            });
            target.AddHandler(DragDrop.DropEvent, (_, e) =>
            {
                if (_draggingPane is not null && e.Data.Get(WorkspaceDragFormat) is string)
                {
                    _dropDockPosition = position;
                    e.DragEffects = DragDropEffects.Move;
                    e.Handled = true;
                }
            });
            _dockTargets.Children.Add(target);
        }
    }

    private async void DragPane(WorkspacePane pane, Control handle, PointerEventArgs e)
    {
        if (_paneDragStart is not { } start || _draggingPane is not null)
            return;
        var point = e.GetCurrentPoint(handle);
        if (!point.Properties.IsLeftButtonPressed)
        {
            _paneDragStart = null;
            return;
        }
        var distance = point.Position - start;
        if (Math.Abs(distance.X) < 6 && Math.Abs(distance.Y) < 6)
            return;

        _paneDragStart = null;
        _draggingPane = pane;
        _dropDockPosition = null;
        _dockTargets.IsVisible = true;
        try
        {
            var data = new DataObject();
            data.Set(WorkspaceDragFormat, pane.Title);
            await DragDrop.DoDragDrop(e, data, DragDropEffects.Move);
            if (_dropDockPosition is { } dock)
                MovePane(pane, dock);
        }
        finally
        {
            _dockTargets.IsVisible = false;
            _draggingPane = null;
        }
    }
}
