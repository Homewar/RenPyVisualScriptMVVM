using Avalonia;
using Avalonia.Threading;
using RenPyVisualScriptMVVM.Modules.Editors.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.VisualTree;
using RenPyVisualScriptMVVM.Core.Models;
using RenPyVisualScriptMVVM.Modules.Editors.Services.Interfaces;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;
using RenPyVisualScriptMVVM.Modules.GraphEditor.ViewModels;
using RenPyVisualScriptMVVM.Modules.Shell.Services.Interfaces;
using RenPyVisualScriptMVVM.Modules.Shell.ViewModels;
using Splat;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Views
{
    public partial class GraphEditorView : UserControl
    {
        private const string InProgressStatus = "В разработке";
        private static readonly string[] LabelStatuses = ["Запланировано", "Черновик", InProgressStatus, "Требует проверки", "Готов", "Требует переработки"];
        private const int FallbackTextCps = 30;
        private static readonly Regex SayLineRegex = new(@"^\s*(?:(?<speaker>[A-Za-z_][A-Za-z0-9_]*)\b(?<attributes>(?:\s+@?[A-Za-z_][A-Za-z0-9_]*)*)\s*)?(?<quote>['""])(?<text>(?:\\.|(?!\k<quote>).)*)\k<quote>(?<suffix>.*)$", RegexOptions.Compiled);
        private static readonly Regex WordRegex = new(@"\S+", RegexOptions.Compiled);
        private static readonly Regex TextTagRegex = new(@"\{[^{}]*\}", RegexOptions.Compiled);
        private static readonly Regex TextCpsRegex = new(@"(?m)^(?!\s*#)\s*(?:define|default)\s+preferences\.text_cps\s*=\s*(?<value>\d+)\s*$", RegexOptions.Compiled);
        private static readonly HashSet<string> NonSpeakerKeywords = new(StringComparer.OrdinalIgnoreCase)
        {
            "call",
            "define",
            "default",
            "extend",
            "hide",
            "image",
            "jump",
            "menu",
            "play",
            "queue",
            "return",
            "scene",
            "show",
            "stop",
            "voice",
            "window",
            "with"
        };

        private bool _isUpdatingLabelInspector;
        private bool _fitAfterLayout;
        private bool _fitStoryAfterLayout;
        private bool _compactLayout;
        private GridLength _routesWidth = new(245);
        private GridLength _detailsWidth = new(265);

        internal Window Owner => (Window)TopLevel.GetTopLevel(this)!;
        internal bool IsSaving => _saving;
        internal event Action? CloseRequested;

        public GraphEditorView()
        {
            InitializeComponent();
            SetGraphSidebarVisible(routes: true, false);
            SetGraphSidebarVisible(routes: false, false);
            SizeChanged += (_, e) =>
            {
                GraphToolbar.Classes.Set("compact", e.NewSize.Width < 820);
                if (e.NewSize.Width <= 0 || _compactLayout == (e.NewSize.Width < 780))
                    return;
                _compactLayout = e.NewSize.Width < 780;
                if (_compactLayout)
                {
                    SetGraphSidebarVisible(routes: true, false);
                    SetGraphSidebarVisible(routes: false, false);
                }
            };
            AttachedToVisualTree += (_, _) => StartMonitor();
            GraphCanvas.SizeChanged += (_, _) =>
            {
                if (!_fitAfterLayout || GraphCanvas.Bounds.Width <= 0 || GraphCanvas.Bounds.Height <= 0)
                    return;
                _fitAfterLayout = false;
                if (_fitStoryAfterLayout)
                    GraphCanvas.FitStory();
                else
                    GraphCanvas.FitNodes();
            };
            GraphCanvas.RestoreMissingRegionRequested += async region => await RestoreMissingRegionAsync(region);
            GraphCanvas.AcceptMissingRegionRequested += async region => await AcceptMissingRegionAsync(region);
            GraphCanvas.RenameRegionRequested += async region => await RenameRegionAsync(region);
            GraphCanvas.MergeRegionsRequested += async (source, target) => await MergeGraphFilesAsync(source, target);
            GraphCanvas.EdgeRetargetRequested += async edge => await PromptEdgeTargetAsync(edge);
            GraphCanvas.NodeCreationRequested += async (point, region, python) => await CreateGraphCardAsync(point, region, python);
            GraphCanvas.WireRequested += async (port, target, point, region) => await WireGraphAsync(port, target, point, region);
            GraphCanvas.DetachRequested += async edge => await DetachGraphEdgeAsync(edge);
            GraphCanvas.InsertRequested += async edge => await InsertGraphLabelAsync(edge);
            GraphCanvas.TransitionPropertiesRequested += ShowGraphTransitionProperties;
            GraphCanvas.NodeDeletionRequested += async (nodes, bypass) => await DeleteGraphNodesAsync(nodes, bypass);
            GraphCanvas.SectionClipboardRequested += async (command, region) => await CaptureClipboardAsync(command, region);
            GraphCanvas.EditRegionColorRequested += async region => await EditRegionColorAsync(region);
            GraphCanvas.DeleteFileRequested += async region => await DeletePhysicalFileAsync(region);
            GraphCanvas.MoveSectionNodesRequested += async (nodes, region, plan) => await MoveSectionNodesAsync(nodes, region, plan);
            GraphCanvas.ChangeSectionFileRequested += async region => await ChangeSectionFileAsync(region);
            GraphCanvas.RevealFileRequested += RevealSectionFile;
            GraphCanvas.ResizeRegionRequested += async region => await ResizeSectionAsync(region);
            GraphCanvas.FileRegionRequested += async (create, bounds, nodes) => await EditRegionAsync(create, bounds, nodes);
            GraphCanvas.SectionDrawn += async bounds => await CreateDrawnSectionAsync(bounds);
            GraphCanvas.SectionToolCompleted += () => DrawSectionToggle.IsChecked = false;
            GraphCanvas.SectionFoldChanged += SaveSectionFolding;
            GraphCanvas.OpenRegionRequested += region =>
            {
                if (_subscribedViewModel?.ProjectPath is { } root && !region.PendingCreate && !region.Missing)
                    Locator.Current.GetService<IEditorNavigationService>()?.NavigateTo(Path.Combine(root, region.Path), 1);
            };
            DataContextChanged += OnDataContextChanged;
            KeyDown += OnWindowKeyDown;
            FileGraphMap.FileActivated += OpenFileFromMap;
            GraphCanvas.DraftEdited += () =>
            {
                _transactions?.ForgetRedo();
                _parkedDraft = null;
            };
            GraphCanvas.PointerInteractionEnded += () => _subscribedViewModel?.ResumeSourceRefresh();
            GraphCanvas.GeometryRejected += message => StatsTextBlock.Text = message;
            GraphCanvas.GraphChanged += (_, _) =>
            {
                UpdateStats();
                RefreshGraphDiagnostics();
                RefreshHistoryPanel();
                if (!_saving && !HasPendingChanges() && !GraphCanvas.HasDraftUndo && !GraphCanvas.IsGeometryGesture)
                    _subscribedViewModel?.ResumeSourceRefresh();
                RefreshFileOverview();
                RefreshChapters();
                if (GraphSearchPanel.IsVisible)
                    RefreshGraphSearch();
            };
            GraphCanvas.ChapterScopeChanged += (_, _) =>
            {
                RefreshChapters();
                UpdateStats();
            };
            InitializeInformationPane();
            GraphCanvas.SelectionChanged += (_, _) => RefreshScenePreview();
            GraphCanvas.PreviewsChanged += RefreshScenePreview;
            GraphCanvas.SelectionChanged += (_, _) => RefreshChapterBreadcrumb();
            GraphCanvas.SelectionChanged += (_, _) => UpdateLabelInspector();
            GraphCanvas.SelectionChanged += (_, _) =>
            {
                var count = GraphCanvas.SelectedCardCount;
                MultiSelectionPanel.IsVisible = count >= 2;
                SelectionTools.Content = $"Выбрано {count} · Выровнять и закрепить ▴";
                DistributeHorizontalButton.IsEnabled = DistributeVerticalButton.IsEnabled = count >= 3;
            };
            RoutesListBox.SelectionChanged += (_, _) => OnRouteSelectionChanged();
            RoutesListBox.DoubleTapped += OnRoutesListBoxDoubleTapped;
        }

        private GraphEditorWindowViewModel? _subscribedViewModel;
        private readonly HashSet<Edge> _originalEdges = new();
        private readonly Dictionary<string, ScriptDocument> _missingSources = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (Node[] Nodes, Edge[] Edges)> _missingCards = new(StringComparer.Ordinal);
        private FileSystemWatcher? _monitor;
        private GraphViewState? _reloadLayout;
        private string? _reloadMetadataRevision;
        private bool _discardGraphOnRefresh;
        private bool _saving;
        private bool _closed;
        private bool _openingConflict;
        private bool _confirmingLayout;
        private bool _closeAfterSave;
        private int _originalNodeCount;

        private bool HasPendingChanges() =>
            GraphCanvas.Regions.Any(region => region.PendingCreate || region.PendingRenameTo is not null)
            || GraphCanvas.Nodes.Any(node => node.IsLabel &&
                (node.SourceFilePath is null || node.Title != node.OriginalName ||
                node.TargetDocumentId is not null && node.SourceDocumentId != node.TargetDocumentId))
            || !_originalEdges.SetEquals(GraphCanvas.Edges)
            || _originalNodeCount !=
                GraphCanvas.Nodes.Count(node => !node.IsGeneratedManually && node.IsLabel);

        private void ToggleRoutes_OnClick(object? sender, RoutedEventArgs e) =>
            SetGraphSidebarVisible(routes: true, !RoutesPanel.IsVisible);

        private void ToggleDetails_OnClick(object? sender, RoutedEventArgs e) =>
            SetGraphSidebarVisible(routes: false, !DetailsPanel.IsVisible);

        private void SetGraphSidebarVisible(bool routes, bool visible)
        {
            var panel = routes ? RoutesPanel : DetailsPanel;
            if (panel.IsVisible == visible)
                return;

            if (visible && _compactLayout)
                SetGraphSidebarVisible(!routes, false);

            var column = GraphLayout.ColumnDefinitions[routes ? 0 : 4];
            ref var width = ref (routes ? ref _routesWidth : ref _detailsWidth);
            if (!visible)
                width = column.Width;

            panel.IsVisible = visible;
            var tab = routes ? RoutesTab : DetailsTab;
            tab.Classes.Set("active", visible);
            var label = (visible ? "Скрыть " : "Показать ") + (routes ? "маршруты" : "сведения");
            ToolTip.SetTip(tab, label);
            Avalonia.Automation.AutomationProperties.SetName(tab, label);
            (routes ? RoutesSplitter : DetailsSplitter).IsVisible = visible;
            GraphLayout.ColumnDefinitions[routes ? 1 : 3].Width = new GridLength(visible ? 8 : 0);
            column.MinWidth = visible ? (_compactLayout ? 140 : routes ? 205 : 220) : 0;
            column.MaxWidth = _compactLayout ? Math.Max(140, Bounds.Width * .57) : double.PositiveInfinity;
            column.Width = visible ? width : new GridLength(0);
        }

        internal void Finish()
        {
            if (_closed)
                return;
            try { SaveViewStateOnClose(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine(error);
            }
            StopMonitor();
            ScenePreviewImage.Background = null;
            GraphCanvas.ClearPreviews();
            if (_subscribedViewModel is { } vm)
            {
                vm.SnapshotRefreshed -= OnSnapshotRefreshed;
                vm.SyncStatusChanged -= RefreshSourceStatus;
                vm.Detach();
                vm.Closed?.Invoke();
            }
        }

        private void StartMonitor()
        {
            if (_closed || _monitor is not null || _subscribedViewModel?.ProjectPath is not { } path || !Directory.Exists(Path.Combine(path, "game")))
                return;
            _monitor = new FileSystemWatcher(Path.Combine(path, "game")) { IncludeSubdirectories = true };
            _monitor.Changed += OnFileEvent;
            _monitor.Created += OnFileEvent;
            _monitor.Deleted += OnFileEvent;
            _monitor.Renamed += OnFileEvent;
            _monitor.Error += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                if (!_closed)
                    _ = _subscribedViewModel?.RequestSourceRefresh(rescan: true);
            });
            _monitor.EnableRaisingEvents = true;
        }

        private void OnFileEvent(object sender, FileSystemEventArgs e)
        {
            string[] paths = e is RenamedEventArgs change ? [change.OldFullPath, change.FullPath] : [e.FullPath];
            var scripts = paths.Where(path => Path.GetExtension(path).Equals(".rpy", StringComparison.OrdinalIgnoreCase)).ToArray();
            var assets = paths.Any(GraphEditorWindowViewModel.IsImageFile);
            var catalogChange = e.ChangeType != WatcherChangeTypes.Changed &&
                scripts.Length == 0 && !assets && paths.Any(path => !Path.GetExtension(path).Equals(".rpyc", StringComparison.OrdinalIgnoreCase));
            if (scripts.Length == 0 && !catalogChange && !assets)
                return;
            Dispatcher.UIThread.Post(() =>
            {
                if (_closed || !ReferenceEquals(sender, _monitor) || _subscribedViewModel is not { } vm)
                    return;
                if (assets || catalogChange)
                {
                    vm.InvalidateImageIndex();
                    ScenePreviewImage.Background = null;
                    GraphCanvas.ClearPreviews();
                    foreach (var node in GraphCanvas.Nodes)
                        node.PreviewRequest = null;
                    GraphCanvas.RebuildChildren();
                    RefreshScenePreview();
                }
                if (scripts.Length > 0 || catalogChange)
                    _ = vm.RequestSourceRefresh(scripts, renamed: e is RenamedEventArgs rename ?
                        (rename.OldFullPath, rename.FullPath) : null);
            });
        }

        private void StopMonitor()
        {
            _closed = true;
            _monitor?.Dispose();
            _monitor = null;
        }
        private async void OnSaveClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await SaveGraphAsync();
        private async void OnCreateRegionClick(object? sender, RoutedEventArgs e) => await EditRegionAsync(create: true);
        private async void OnAddRegionClick(object? sender, RoutedEventArgs e) => await EditRegionAsync(create: false);

        private async Task RestoreMissingRegionAsync(GraphFileRegion region)
        {
            if (_saving || _openingConflict || _subscribedViewModel is not { Snapshot: { } baseline } vm ||
                Locator.Current.GetService<IEditorDialogService>() is not { } dialogs)
                return;
            if (HasPendingChanges() || vm.IsDocumentDirty?.Invoke(region.Path) == true)
            {
                await dialogs.ShowMessageAsync(Owner, "Восстановить файл", "Сначала разрешите несохранённые изменения.");
                return;
            }
            if (!_missingSources.TryGetValue(region.Path, out var document) || GraphSourceSynchronizer.GetDiagnostic(document) is not null)
            {
                await dialogs.ShowMessageAsync(Owner, "Восстановить файл", $"Исходник для восстановления недоступен: {region.Path}");
                return;
            }
            _saving = true;
            GraphCanvas.IsEnabled = false;
            try
            {
                if (!await dialogs.ShowConfirmDialogAsync(Owner, "Восстановить файл",
                    $"Записать последнюю прочитанную версию файла {region.Path}?", "Восстановить"))
                    return;
                var edit = await PrepareGraphSourceEditAsync(vm, (_, _) =>
                    [new ScriptPatch(region.Path, null, document.Encode(document.Text), "", document.Text)], [region.Path]);
                var layout = CaptureLayout(vm);
                foreach (var item in layout.Regions.Where(item => item.Path == region.Path))
                    item.Missing = false;
                PublishTransaction(vm, CommitGraphSourceEdit(vm, edit, layout, [], CaptureLayout(vm), "Восстановить файл"));
            }
            catch (Exception error)
            {
                await dialogs.ShowMessageAsync(Owner, "Восстановить файл", error.Message);
            }
            finally
            {
                _saving = false;
                GraphCanvas.IsEnabled = true;
                vm.ResumeSourceRefresh();
                if (_closeAfterSave) CloseRequested?.Invoke();
            }
        }

        private async Task AcceptMissingRegionAsync(GraphFileRegion region)
        {
            if (_saving || _openingConflict || _subscribedViewModel is not { Snapshot: { } snapshot } vm ||
                Locator.Current.GetService<IEditorDialogService>() is not { } dialogs)
                return;
            if (HasPendingChanges())
            {
                await dialogs.ShowMessageAsync(Owner, "Принять удаление", "Сначала разрешите несохранённые изменения.");
                return;
            }
            var members = GraphCanvas.Nodes.Where(node => node.SourceDocumentId == region.DocumentId).ToHashSet();
            var names = members.Select(node => node.OriginalName).ToHashSet(StringComparer.Ordinal);
            var incoming = snapshot.Symbols?.References.FirstOrDefault(reference => reference.Path != region.Path &&
                (names.Contains(reference.Name) || reference.Resolution == ReferenceResolution.Dynamic));
            if (incoming is not null || GraphCanvas.Edges.Any(edge => !members.Contains(edge.Start) && members.Contains(edge.End)))
            {
                await dialogs.ShowMessageAsync(Owner, "Принять удаление", "Остались входящие или динамические ссылки на узлы файла.");
                return;
            }
            _saving = true;
            GraphCanvas.IsEnabled = false;
            try
            {
                if (!await dialogs.ShowConfirmDialogAsync(Owner, "Принять удаление", $"Убрать область {region.Path} и её узлы из графа?", "Убрать"))
                    return;
                var state = CaptureLayout(vm);
                var removed = members.Select(node => node.NodeId).ToHashSet();
                state.Regions.RemoveAll(item => item.DocumentId == region.DocumentId);
                state.NodePositions.RemoveAll(position => removed.Contains(position.NodeId));
                PublishTransaction(vm, CommitGraph(vm, snapshot, snapshot, [], state,
                    new(StringComparer.OrdinalIgnoreCase), [], CaptureLayout(vm), "Принять удаление файла"));
            }
            catch (Exception error)
            {
                await dialogs.ShowMessageAsync(Owner, "Принять удаление", error.Message);
            }
            finally
            {
                _saving = false;
                GraphCanvas.IsEnabled = true;
                vm.ResumeSourceRefresh();
                if (_closeAfterSave) CloseRequested?.Invoke();
            }
        }

        private async Task EditRegionColorAsync(GraphFileRegion region)
        {
            if (Locator.Current.GetService<IEditorDialogService>() is not { } dialogs)
                return;
            var color = await dialogs.ShowTextInputDialogAsync(Owner, "Цвет области", "Цвет в формате #RRGGBB", region.Color);
            if (color is null)
                return;
            if (!Avalonia.Media.Color.TryParse(color, out _))
            {
                await dialogs.ShowMessageAsync(Owner, "Цвет области", "Введите корректный цвет.");
                return;
            }
            GraphCanvas.BeginRegionEdit();
            foreach (var section in GraphCanvas.Regions.Where(section => section.Path == region.Path))
                section.Color = color;
            GraphCanvas.NotifyGraphChanged();
            GraphCanvas.RebuildChildren();
        }

        private GraphFileRegion AddRegion(string path)
        {
            var region = new GraphFileRegion
            {
                Path = path,
                X = GraphCanvas.Regions.Select(item => item.X + item.Width).Append(0).Max() + 80,
                Y = 0
            };
            GraphCanvas.Regions.Add(region);
            return region;
        }

        private void OnDataContextChanged(object? sender, EventArgs e)
        {
            ScenePreviewImage.Background = null;
            GraphCanvas.ClearPreviews();
            if (_subscribedViewModel is { } previous)
            {
                previous.SnapshotRefreshed -= OnSnapshotRefreshed;
                previous.SyncStatusChanged -= RefreshSourceStatus;
            }
            _monitor?.Dispose();
            _monitor = null;

            _subscribedViewModel = DataContext as GraphEditorWindowViewModel;
            if (_subscribedViewModel is not null)
            {
                _subscribedViewModel.SnapshotRefreshed += OnSnapshotRefreshed;
                _subscribedViewModel.SyncStatusChanged += RefreshSourceStatus;
                _subscribedViewModel.HasPendingGraphChanges = () => _saving || GraphCanvas.IsGeometryGesture ||
                    HasPendingChanges() || GraphCanvas.HasDraftUndo;
                _subscribedViewModel.CloseRequested = () =>
                {
                    if (_saving)
                        _closeAfterSave = true;
                    else
                        CloseRequested?.Invoke();
                };
            }

            GraphCanvas.IsolateDocument(null);
            GraphCanvas.ClearCameraHistory();
            BookmarkPanel.IsVisible = false;
            ChapterPanel.IsVisible = false;
            CloseScenePreview(this, new RoutedEventArgs());
            CloseWalk(this, new RoutedEventArgs());
            CloseFileOverview(this, new RoutedEventArgs());
            var root = _subscribedViewModel?.ProjectPath;
            var layout = GraphViewStateStore.Load(root, out var metadataRevision);
            _transactions = root is null ? null : new GraphTransactionHistory(root, metadataRevision);
            LoadSectionFolding(root);
            _parkedDraft = null;
            _missingCards.Clear();
            _missingSources.Clear();
            ApplyGraph(preserveCurrentViewport: false, transactionLayout: layout);
            if (this.IsAttachedToVisualTree())
                StartMonitor();
        }

        private void OnSnapshotRefreshed()
        {
            if (_subscribedViewModel is not { ProjectPath: { } root } vm)
                return;
            if (_discardGraphOnRefresh)
            {
                _discardGraphOnRefresh = false;
                GraphCanvas.Regions.RemoveAll(region => region.PendingCreate);
                foreach (var region in GraphCanvas.Regions)
                    region.PendingRenameTo = null;
                foreach (var region in GraphCanvas.Regions.Where(region => GraphCanvas.DeletedScriptNodes.Any(
                    node => node.SourceDocumentId == region.DocumentId)))
                    region.Hidden = false;
                GraphCanvas.Nodes.RemoveAll(node => node.IsGeneratedManually);
                _parkedDraft = null;
                if (_reloadLayout is not null)
                    _transactions = new GraphTransactionHistory(root, _reloadMetadataRevision);
            }
            foreach (var removed in vm.RemovedDiskDocuments)
                _missingSources[removed.Path] = removed;
            foreach (var (before, after) in vm.ExternalRenames)
            {
                foreach (var region in GraphCanvas.Regions.Where(region => region.Path == before))
                    region.Path = after;
                foreach (var node in GraphCanvas.Nodes.Where(node => node.SourceFilePath is not null &&
                    RelativePath(vm, node.SourceFilePath) == before))
                    node.SourceFilePath = Path.Combine(root, after);
                vm.DocumentRenamed?.Invoke(Path.Combine(root, before), Path.Combine(root, after));
            }
            var restoredLayout = _reloadLayout;
            _reloadLayout = null;
            ApplyGraph(preserveCurrentViewport: true, transactionLayout: restoredLayout, incremental: restoredLayout is null);
        }

        private void RefreshSourceStatus()
        {
            if (_subscribedViewModel is not { } vm)
                return;
            foreach (var region in GraphCanvas.Regions)
                region.Diagnostic = vm.OutdatedSources.GetValueOrDefault(region.Path);
            GraphCanvas.RebuildChildren();
            UpdateStats();
        }

        private void ApplyGraph(bool preserveCurrentViewport, GraphViewState? transactionLayout = null, bool incremental = false)
        {
            if (DataContext is not GraphEditorWindowViewModel vm)
                return;

            var selectedNodeId = preserveCurrentViewport ? GraphCanvas.SelectedNode?.NodeId : null;
            var selectedTransition = preserveCurrentViewport ? GraphCanvas.CaptureSelectedTransition() : null;
            var selectedEdge = incremental ? GraphCanvas.SelectedEdge : null;
            var currentViewState = preserveCurrentViewport && transactionLayout is null
                ? GraphCanvas.BuildViewState()
                : null;

            var oldNodes = preserveCurrentViewport ? GraphCanvas.Nodes.ToArray() : Array.Empty<Node>();
            var oldEdges = preserveCurrentViewport ? GraphCanvas.Edges.ToArray() : Array.Empty<Edge>();
            if (WalkPanel.IsVisible)
                CloseWalk(this, new RoutedEventArgs());
            var knownDocuments = vm.Snapshot?.Documents.Select(document => document.Path).ToHashSet(StringComparer.Ordinal);
            var removedGroups = oldNodes.Where(node => node.SourceFilePath is not null &&
                knownDocuments?.Contains(RelativePath(vm, node.SourceFilePath)) == false)
                .GroupBy(node => RelativePath(vm, node.SourceFilePath!));
            foreach (var group in removedGroups)
            {
                var cards = group.ToHashSet();
                _missingCards[group.Key] = (group.ToArray(),
                    oldEdges.Where(edge => cards.Contains(edge.Start) || cards.Contains(edge.End)).ToArray());
            }
            var missingPaths = transactionLayout is null
                ? removedGroups.Select(group => group.Key)
                : transactionLayout.Regions.Where(region => region.Missing && knownDocuments?.Contains(region.Path) == false)
                    .Select(region => region.Path);
            var cached = missingPaths.Distinct(StringComparer.Ordinal).Where(_missingCards.ContainsKey)
                .Select(path => _missingCards[path]).ToArray();
            var missingNodes = cached.SelectMany(group => group.Nodes).ToHashSet();
            if (currentViewState is not null && vm.Snapshot is not null)
            {
                foreach (var position in currentViewState.NodePositions.Where(position => position.SourcePath is not null))
                    position.SourcePath = RelativePath(vm, position.SourcePath!);
                ReconcileLabelPositions(currentViewState, oldNodes.Where(node => !missingNodes.Contains(node)), vm);
            }
            var viewState = transactionLayout ?? currentViewState ?? GraphViewStateStore.Load(vm.ProjectPath);
            var camera = viewState;
            if (preserveCurrentViewport)
            {
                camera = new GraphViewState();
                GraphCanvas.StoreCamera(camera);
            }
            var (nodes, edges) = vm.BuildGraph(viewState, out var positions);
            var missingPositions = viewState.NodePositions.ToLookup(position => position.NodeId);
            foreach (var node in missingNodes)
            {
                if (missingPositions[node.NodeId].FirstOrDefault() is not { } position)
                    continue;
                (node.X, node.Y, node.SectionId) = (position.X, position.Y, position.SectionId);
                node.IsPositionLocked = position.IsPositionLocked;
                node.HiddenFromStoryGraph = position.HiddenFromStoryGraph;
                node.LabelStatus = position.LabelStatus;
                node.Tags = position.Tags ?? [];
            }
            nodes.AddRange(missingNodes);
            var rebuilt = nodes.Where(node => node.SourceFilePath is not null)
                .ToLookup(node => (node.SourceFilePath, node.OriginalName));
            var cardsById = nodes.ToLookup(node => node.NodeId);
            foreach (var edge in cached.SelectMany(group => group.Edges).Distinct())
            {
                var start = rebuilt[(edge.Start.SourceFilePath, edge.Start.OriginalName)].Take(2).ToArray();
                var end = rebuilt[(edge.End.SourceFilePath, edge.End.OriginalName)].Take(2).ToArray();
                if (start.Length == 1 && end.Length == 1)
                    edges.Add(new Edge(start[0], end[0]) { SourceLink = edge.SourceLink, Transition = edge.Transition,
                        VisualLink = edge.VisualLink, VisualSource = edge.VisualSource is { } visual ? cardsById[visual.NodeId].FirstOrDefault() : null });
            }
            StoryPortLayout.Measure(nodes, edges);
            GraphCanvas.ResetGraphInteraction(preserveRoutingCache: incremental);
            if (incremental)
            {
                var previously = vm.PreviousSnapshot?.Documents.ToDictionary(document => document.Path, document => document.Hash,
                    StringComparer.Ordinal);
                var now = vm.Snapshot!.Documents.ToDictionary(document => document.Path, document => document.Hash, StringComparer.Ordinal);
                var refreshPreviews = vm.Snapshot.Documents.Any(document => previously?.GetValueOrDefault(document.Path) != document.Hash &&
                    document.Statements.Any(statement => statement.Code.StartsWith("image ", StringComparison.Ordinal))) ||
                    vm.PreviousSnapshot?.Documents.Any(document => now.GetValueOrDefault(document.Path) != document.Hash &&
                        document.Statements.Any(statement => statement.Code.StartsWith("image ", StringComparison.Ordinal))) == true;
                ApplySourceDiff(nodes, edges, oldNodes, oldEdges, viewState, refreshPreviews);
            }
            GraphCanvas.ClearRegionHistory();
            GraphCanvas.Nodes.Clear();
            GraphCanvas.Edges.Clear();
            GraphCanvas.Nodes.AddRange(nodes);
            GraphCanvas.Edges.AddRange(edges);
            _originalNodeCount = nodes.Count(node => node.IsLabel);
            _originalEdges.Clear();
            _originalEdges.UnionWith(edges);
            GraphCanvas.Regions.Clear();
            GraphCanvas.Regions.AddRange(viewState.Regions);
            foreach (var sections in GraphCanvas.Regions.GroupBy(region => region.Path, StringComparer.Ordinal))
            {
                var color = sections.First().Color;
                foreach (var region in sections)
                    region.Color = color;
            }
            var files = vm.Snapshot?.Documents.Where(document => document.IsStoryFile)
                .ToDictionary(document => document.Path, StringComparer.Ordinal) ?? new Dictionary<string, ScriptDocument>();
            var paths = files.Keys.ToHashSet(StringComparer.Ordinal);
            foreach (var region in GraphCanvas.Regions)
                region.Missing = !region.PendingCreate && !paths.Contains(region.Path);
            GraphCanvas.StoryFlowLayout = viewState.StoryFlowLayout == true;
            var autoLayout = !preserveCurrentViewport && vm.AutoLayoutNewGraphs &&
                viewState.NodePositions.Count == 0 && viewState.Regions.Count == 0;
            var unplaced = new List<(GraphFileRegion Region, Node Node)>();
            var positioned = new HashSet<Node>();
            var membersBySection = nodes.ToLookup(node => node.SectionId);
            var occupiedDocuments = nodes.Select(node => node.TargetDocumentId).ToHashSet();
            foreach (var section in vm.Graph?.Sections ?? [])
            {
                var path = section.File.Path;
                var knownRegion = GraphCanvas.Regions.Find(item => item.SectionId == section.Id);
                var region = knownRegion ?? AddRegion(path);
                region.DocumentId = section.File.Id;
                region.SectionId = section.Id;
                region.Diagnostic = vm.OutdatedSources.GetValueOrDefault(region.Path) ?? section.File.Document?.Diagnostic;
                var members = membersBySection[section.Id].ToArray();
                region.IsTechnicalOnly = members.Length == 0 && section.File.Document is { Statements.Count: > 0 } &&
                    !occupiedDocuments.Contains(region.DocumentId);
                var previous = members.Where(node => positions.ContainsKey(node.NodeId)).Select(node => positions[node.NodeId]).ToArray();
                if (knownRegion is null && previous.Length > 0)
                    (region.X, region.Y) = (previous.Min(position => position.X) - 130, previous.Min(position => position.Y) - 90);
                foreach (var node in members)
                {
                    node.SourceDocumentId = region.DocumentId;
                    node.TargetDocumentId = region.Hidden ? null : region.DocumentId;
                    if (!positions.TryGetValue(node.NodeId, out var position))
                    {
                        unplaced.Add((region, node));
                        continue;
                    }
                    (node.X, node.Y) = (position.X, position.Y);
                    node.LabelStatus = position.LabelStatus;
                    node.Tags = Controls.GraphCanvas.NormalizeSceneTags(position.Tags ?? []);
                    node.IsPositionLocked = position.IsPositionLocked;
                    node.HiddenFromStoryGraph = position.HiddenFromStoryGraph;
                    positioned.Add(node);
                }
                if (knownRegion is null && previous.Length > 0)
                    Controls.GraphCanvas.SetRegionBounds(region, Controls.GraphCanvas.FitRegionContent(region,
                        members.Where(positioned.Contains), keepExisting: true));
            }

            var savedConnectors = viewState.NodePositions.Where(position => position.ConnectorKey is not null)
                .ToLookup(position => position.ConnectorKey, StringComparer.Ordinal);
            var connectors = nodes.Where(node => node.IsScreenConnector || node.IsMenuConnector).ToArray();
            foreach (var connector in connectors)
            {
                if (savedConnectors[connector.ConnectorKey].FirstOrDefault() is not { } existing)
                    continue;
                (connector.X, connector.Y) = (existing.X, existing.Y);
                if (GraphCanvas.Regions.Any(region => region.SectionId == existing.SectionId))
                    connector.SectionId = existing.SectionId;
                positioned.Add(connector);
            }
            GraphCanvas.LoadManualEdgeRoutes(viewState.ManualEdgeRoutes ?? []);
            string? layoutMessage = null;
            autoLayout = autoLayout && GraphCanvas.TryArrangeStory(remember: false, byFile: false, out layoutMessage);
            if (!autoLayout)
            {
                foreach (var (region, node) in unplaced)
                {
                    PlaceNewNode(region, node, positioned);
                    positioned.Add(node);
                }
                var entrances = edges.ToLookup(edge => edge.End, edge => edge.Start);
                foreach (var connector in connectors)
                {
                    var owner = entrances[connector].FirstOrDefault(candidate => !candidate.IsLinkConnector);
                    var region = GraphCanvas.Regions.Find(item => item.SectionId == owner?.SectionId);
                    if (positioned.Contains(connector))
                    {
                        if (connector.SectionId is null && region is not null &&
                            Controls.GraphCanvas.RegionBounds(region).Contains(connector.Bounds))
                            connector.SectionId = region.SectionId;
                        continue;
                    }
                    if (region is not null)
                    {
                        connector.SectionId = region.SectionId;
                        PlaceNewNode(region, connector, positioned);
                    }
                    else
                    {
                        var preferred = owner?.Position ?? new Point(125, 50);
                        var fallback = new StoryNodePlacement(positioned).Place(connector, preferred);
                        (connector.X, connector.Y) = (fallback.X, fallback.Y);
                    }
                    positioned.Add(connector);
                }
                GraphCanvas.FitFileFrames(reset: false);
            }
            GraphCanvas.LoadRoutes(viewState.Routes);
            GraphCanvas.LoadNotes(viewState.Notes);
            GraphCanvas.LoadTransitionComments(viewState.TransitionComments ?? []);
            GraphCanvas.Bookmarks.Clear();
            if (viewState.Bookmarks is not null)
                GraphCanvas.Bookmarks.AddRange(viewState.Bookmarks.Where(item => item is not null &&
                    !string.IsNullOrWhiteSpace(item.Name) && double.IsFinite(item.X) &&
                    double.IsFinite(item.Y) && item.Scale is >= 0.05 and <= 3));
            GraphCanvas.WalkScenarios.Clear();
            if (viewState.WalkScenarios is not null)
                GraphCanvas.WalkScenarios.AddRange(viewState.WalkScenarios.Where(scenario => scenario is not null &&
                    !string.IsNullOrWhiteSpace(scenario.Name) && scenario.Start is not null && scenario.Steps is not null));
            RefreshBookmarks();
            GraphCanvas.RebuildChildren();
            if (selectedNodeId.HasValue && nodes.FirstOrDefault(node => node.NodeId == selectedNodeId) is { } selected &&
                GraphCanvas.IsStoryNodeShown(selected))
                GraphCanvas.SelectedNode = selected;
            else if (selectedEdge is not null && edges.Contains(selectedEdge))
                GraphCanvas.RestoreTransitionSelection(Controls.GraphCanvas.TransitionKey(selectedEdge));
            else if (selectedTransition is not null)
                GraphCanvas.RestoreTransitionSelection(selectedTransition);
            GraphGridToggle.IsChecked = camera.ShowGrid ?? true;
            SnapGridToggle.IsChecked = GraphCanvas.SnapToGrid = camera.SnapToGrid ?? false;
            SnapItemsToggle.IsChecked = GraphCanvas.SnapToItems = camera.SnapToItems ?? false;
            SmartGuidesToggle.IsChecked = GraphCanvas.ShowSmartGuides = camera.ShowSmartGuides ?? true;
            AnnotationsToggle.IsChecked = GraphCanvas.ShowAnnotations = camera.ShowAnnotations ?? true;
            MinimapToggle.IsChecked = camera.ShowMinimap ?? true;
            GraphCanvas.ZoomThresholds = camera.ZoomThresholds ?? new GraphZoomThresholds();
            if (camera.HasViewport)
            {
                _fitAfterLayout = false;
                GraphCanvas.RestoreCamera(camera);
            }
            else
            {
                if (GraphCanvas.Bounds.Width > 0 && GraphCanvas.Bounds.Height > 0)
                {
                    if (autoLayout)
                        GraphCanvas.FitStory();
                    else
                        GraphCanvas.FitNodes();
                }
                else
                {
                    _fitAfterLayout = true;
                    _fitStoryAfterLayout = autoLayout;
                }
            }
            if (currentViewState is null)
                GraphCanvas.LoadChapterNavigation(viewState.ChapterNavigation);
            GraphCanvas.NotifyGraphChanged();
            UpdateRoutesPanel();
            UpdateLabelInspector();
            if (GraphSearchPanel.IsVisible)
                RefreshGraphSearch();
            if (layoutMessage is not null)
                StatsTextBlock.Text = layoutMessage;
        }

        private async void OnWindowKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.P && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift))
            {
                ViewOptionsButton.Flyout?.ShowAt(ViewOptionsButton);
                e.Handled = true;
                return;
            }
            if (e.Source is Visual source && (source is TextBox || source.FindAncestorOfType<TextBox>() is not null))
                return;
            if (e.Key == Key.F && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                OpenGraphSearch(this, e);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Up && e.KeyModifiers == KeyModifiers.Alt)
            {
                e.Handled = GraphCanvas.LeaveChapter();
                return;
            }

            if (e.Key == Key.Left && e.KeyModifiers == KeyModifiers.Alt)
            {
                e.Handled = GraphCanvas.CameraBack();
                return;
            }

            if (!_saving && GraphCanvas.IsKeyboardFocusWithin && e.KeyModifiers == KeyModifiers.Control)
            {
                switch (e.Key)
                {
                    case Key.C:
                        CopyGraphScenes(this, e);
                        e.Handled = true;
                        return;
                    case Key.X:
                        CutGraphScenes(this, e);
                        e.Handled = true;
                        return;
                    case Key.V:
                        PasteGraphScenes(this, e);
                        e.Handled = true;
                        return;
                    case Key.D:
                        DuplicateGraphScenes(this, e);
                        e.Handled = true;
                        return;
                }
            }

            if (e.Key == Key.L && e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                e.Handled = true;
                await ArrangeGraphAsync();
                return;
            }

            if (GraphCanvas.IsKeyboardFocusWithin &&
                ((e.Key is Key.Z or Key.Y) && e.KeyModifiers == KeyModifiers.Control ||
                 e.Key == Key.Z && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift)))
            {
                e.Handled = true;
                await ReplayGraphAsync(e.Key == Key.Y || e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                return;
            }

            if (e.Key == Key.R && e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                await ReloadGraphAsync();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.R && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                e.Handled = GraphCanvas.TryBeginRenameSelectedNode();
                return;
            }

            if (e.Key == Key.S && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                await SaveGraphAsync();
                e.Handled = true;
            }
        }

        private async Task ReloadGraphAsync()
        {
            if (_saving || _openingConflict || _subscribedViewModel is not { ProjectPath: { } root } vm ||
                Locator.Current.GetService<IEditorDialogService>() is not { } dialogs)
                return;
            _openingConflict = true;
            try
            {
                if (!await dialogs.ShowConfirmDialogAsync(Owner, "Перечитать сценарий",
                    "Перечитать файлы с диска и отбросить несохранённые изменения сценария в графе?", "Перечитать"))
                    return;
                var layout = GraphViewStateStore.Load(root, out var metadataRevision);
                var metadataChanged = _transactions?.MetadataRevision != metadataRevision;
                _reloadLayout = metadataChanged ? layout : null;
                _reloadMetadataRevision = metadataRevision;
                _discardGraphOnRefresh = true;
                await vm.RequestSourceRefresh(rescan: true, immediate: true, discardGraphDraft: true);
            }
            catch (Exception error)
            {
                _discardGraphOnRefresh = false;
                _reloadLayout = null;
                await dialogs.ShowMessageAsync(Owner, "Перечитать сценарий", error.Message);
            }
            finally
            {
                _openingConflict = false;
            }
        }

        private static string RelativePath(GraphEditorWindowViewModel vm, string path) =>
            Path.GetRelativePath(vm.ProjectPath!, path).Replace('\\', '/');

        private void PlaceNewNode(GraphFileRegion region, Node node, IReadOnlyCollection<Node> placed)
        {
            var stepX = node.Size.Width + 68;
            var stepY = node.Size.Height + 50;
            var columns = Math.Clamp((int)((region.Width - 55) / stepX) + 1, 1, 12);
            var rowLimit = Math.Max(1, (int)(region.Height / stepY) + 2);
            for (var row = 0; row < rowLimit; row++)
            {
                for (var column = 0; column < columns; column++)
                {
                    var x = region.X + node.Size.Width / 2 + 30 + column * stepX;
                    var y = region.Y + node.Size.Height / 2 + 52 + row * stepY;
                    var bounds = new Rect(region.X, region.Y,
                        Math.Max(region.Width, x - region.X + node.Size.Width / 2 + 30),
                        Math.Max(region.Height, y - region.Y + node.Size.Height / 2 + 30));
                    if (OverlapsNode(node, x, y, placed) || (!region.Hidden &&
                        !Controls.GraphCanvas.RegionBounds(region).Contains(bounds) && (region.IsPositionLocked ||
                        GraphCanvas.Regions.Any(other => other != region && !other.Hidden &&
                            StoryGeometry.Overlaps(Controls.GraphCanvas.RegionBounds(other), bounds, 0)))))
                        continue;
                    (node.X, node.Y) = (x, y);
                    if (!region.Hidden)
                        (region.Width, region.Height) = (bounds.Width, bounds.Height);
                    return;
                }
            }

            (node.X, node.Y) = (region.X + node.Size.Width / 2 + 30, region.Y + region.Height + node.Size.Height / 2 + 40);
            GraphCanvas.PlaceInSeparateSection(region, node, placed);
        }

        private static bool OverlapsNode(Node node, double x, double y, IEnumerable<Node> placed)
        {
            var bounds = new Rect(x - node.Size.Width / 2, y - node.Size.Height / 2, node.Size.Width, node.Size.Height);
            return placed.Any(other => StoryGeometry.Overlaps(bounds, other.Bounds, StoryGeometry.NodeGap));
        }

        private async Task SaveGraphAsync()
        {
            if (_saving || _openingConflict || _subscribedViewModel is not { ProjectPath: { } root, Snapshot: { } snapshot } vm ||
                Locator.Current.GetService<IEditorDialogService>() is not { } dialogs)
                return;
            _saving = true;
            GraphCanvas.IsEnabled = false;
            try
            {
                if (!HasPendingChanges())
                {
                    if (vm.IsPreviewingSource)
                        throw new IOException("Сохраните или отмените текст в редакторе кода перед сохранением компоновки.");
                    if (GraphCanvas.HasDraftUndo && CommitGraph(vm, snapshot, snapshot, [], CaptureLayout(vm), [], []).Recorded)
                        GraphCanvas.ClearRegionHistory();
                    else if (!GraphCanvas.HasDraftUndo && !_transactions!.Titles.Any() && _parkedDraft is null &&
                             GraphCanvas.DraftTitles.Length == 0)
                        CommitGraph(vm, snapshot, snapshot, [], CaptureLayout(vm), [], [], recordHistory: false);
                    return;
                }
                var deleted = GraphCanvas.DeletedScriptNodes.ToHashSet();
                var affectedEdges = _originalEdges.Where(edge => !deleted.Contains(edge.Start) &&
                    !deleted.Contains(edge.End) && !GraphCanvas.Edges.Contains(edge))
                    .Concat(GraphCanvas.Edges.Where(edge => !_originalEdges.Contains(edge) && !edge.Start.IsGeneratedManually));
                var retargets = new List<JumpRetarget>();
                foreach (var group in affectedEdges.GroupBy(edge => edge.Start))
                {
                    var original = _originalEdges.Where(edge => edge.Start == group.Key).ToArray();
                    var current = GraphCanvas.Edges.Where(edge => edge.Start == group.Key).ToArray();
                    if (original.Length != 1 || current.Length != 1 ||
                        original[0].SourceLink is not { Kind: "jump" } link ||
                        !current[0].End.IsLabel ||
                        group.Key.SourceDocumentId != group.Key.TargetDocumentId)
                        throw new InvalidOperationException("Разрешено перенаправить одиночный явный jump. Для других ветвей используйте редактор сценария.");
                    retargets.Add(new JumpRetarget(link.FileName, link.Line, link.Target, current[0].End.Title));
                }
                if (GraphCanvas.Edges.Where(edge => edge.Start.IsGeneratedManually && edge.Start.CopySource is null)
                    .GroupBy(edge => edge.Start).Any(group => group.Count() > 1))
                    throw new InvalidOperationException("Новому узлу можно назначить один явный jump.");
                var nodes = GraphCanvas.Nodes.Where(node => node.IsLabel).ToList();
                var exportNodes = nodes.Select(node => new GraphExportNode(node.Title, node.OriginalName,
                    node.SourceFilePath is null ? null : RelativePath(vm, node.SourceFilePath), node.SourceStartLine,
                    GraphCanvas.Regions.Find(region => region.DocumentId == node.TargetDocumentId)?.Path ??
                        (node.SourceFilePath is null ? null : RelativePath(vm, node.SourceFilePath)),
                    node.IsGeneratedManually && node.CopySource is null
                        ? GraphCanvas.Edges.FirstOrDefault(edge => edge.Start == node)?.End.Title : null,
                    node.CopySource)).ToArray();
                var deletions = deleted.Select(node => new LabelDeletion(RelativePath(vm, node.SourceFilePath!),
                    node.SourceStartLine, node.OriginalName!)).ToArray();
                var pending = GraphCanvas.Regions.Where(region => region.PendingCreate).Select(region => region.Path)
                    .Distinct(StringComparer.Ordinal).ToArray();
                var renames = GraphCanvas.Regions.Where(region => region.PendingRenameTo is not null).DistinctBy(region => region.DocumentId)
                    .Select(region => new ScriptRename(region.Path, region.PendingRenameTo!)).ToArray();
                var edit = await PrepareGraphSourceEditAsync(vm, (project, baseline) =>
                    GraphRpyExporter.Plan(project, baseline, exportNodes, pending, deletions, renames, retargets),
                    pending.Concat(renames.Select(rename => rename.TargetPath)),
                    exportNodes.Select(node => node.Copy?.Path).OfType<string>());
                var patches = edit.Patches;

                var preview = string.Join(Environment.NewLine + Environment.NewLine, patches.Select(DescribePatch));
                var orphaned = renames.Select(rename => Path.ChangeExtension(rename.SourcePath, ".rpyc"))
                    .Where(path => File.Exists(Path.Combine(root, path))).ToArray();
                if (orphaned.Length > 0)
                    preview += Environment.NewLine + Environment.NewLine +
                        "После перемещения могут исполняться устаревшие скомпилированные сценарии. Проверьте эти файлы перед запуском проекта:" +
                        Environment.NewLine + string.Join(Environment.NewLine, orphaned);
                if (patches.Count > 0 && !await dialogs.ShowConfirmDialogAsync(Owner, "Сохранить сценарий", preview, "Сохранить"))
                    return;
                if (_closed || _closeAfterSave)
                    return;
                var state = CaptureLayout(vm);
                var positions = state.NodePositions.ToDictionary(position => position.NodeId);
                for (var index = 0; index < nodes.Count; index++)
                {
                    var target = exportNodes[index].TargetPath;
                    if (target is not null)
                        positions[nodes[index].NodeId].SourcePath = renames.FirstOrDefault(rename => rename.SourcePath == target)?.TargetPath ?? target;
                }
                foreach (var region in state.Regions)
                {
                    region.PendingCreate = false;
                    if (region.PendingRenameTo is not { } renamed)
                        continue;
                    region.Path = renamed;
                    region.PendingRenameTo = null;
                }
                foreach (var position in state.NodePositions.Where(position => position.ConnectorKey?.StartsWith("python:", StringComparison.Ordinal) == true))
                    if (renames.FirstOrDefault(rename => rename.SourcePath == position.SourcePath) is { } renamed)
                        position.SourcePath = renamed.TargetPath;
                var result = CommitGraphSourceEdit(vm, edit, state, renames);
                if (patches.Count > 0)
                    PublishTransaction(vm, result);
                else if (result.Recorded)
                    GraphCanvas.ClearRegionHistory();
            }
            catch (Exception error)
            {
                await dialogs.ShowMessageAsync(Owner, "Ошибка синхронизации", error.Message);
            }
            finally
            {
                _saving = false;
                GraphCanvas.IsEnabled = true;
                RefreshHistoryPanel();
                vm.ResumeSourceRefresh();
                if (_closeAfterSave) CloseRequested?.Invoke();
            }
        }

        private static string DescribePatch(ScriptPatch patch)
        {
            var before = Regex.Split(patch.Before, @"\r\n|\r|\n");
            var after = Regex.Split(patch.After, @"\r\n|\r|\n");
            var first = 0;
            while (first < Math.Min(before.Length, after.Length) && before[first] == after[first])
                first++;
            var suffix = 0;
            while (suffix < Math.Min(before.Length, after.Length) - first && before[^(suffix + 1)] == after[^(suffix + 1)])
                suffix++;
            return string.Join(Environment.NewLine, new[] { $"{patch.Path}  ·  {first + 1}" }
                .Concat(before.Skip(first).Take(before.Length - first - suffix).Select(line => "- " + line))
                .Concat(after.Skip(first).Take(after.Length - first - suffix).Select(line => "+ " + line)));
        }

        private void GraphZoomOut_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
            GraphCanvas.SetCenteredZoom(GraphCanvas.ViewportZoom / 1.2);

        private void GraphZoomIn_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
            GraphCanvas.SetCenteredZoom(GraphCanvas.ViewportZoom * 1.2);

        private void GraphResetZoom_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
            GraphCanvas.SetCenteredZoom(1);

        private async void AutoLayout_OnClick(object? sender, RoutedEventArgs e) => await ArrangeGraphAsync();

        private async void FileLayout_OnClick(object? sender, RoutedEventArgs e) => await ArrangeGraphAsync(byFile: true);

        private async Task ArrangeGraphAsync(bool byFile = false)
        {
            if (_saving || _openingConflict || _confirmingLayout || GraphCanvas.IsGeometryGesture ||
                GraphCanvas.Nodes.Count == 0 || Locator.Current.GetService<IEditorDialogService>() is not { } dialogs)
                return;

            var vm = _subscribedViewModel;
            _confirmingLayout = true;
            try
            {
                ViewOptionsButton.Flyout?.Hide();
                if (!await dialogs.ShowConfirmDialogAsync(Owner, byFile ? "Разложить по файлам" : "Разложить по сюжету",
                    "Свободные области одного файла могут объединиться. Незакреплённые линии между перемещёнными сценами будут перестроены. Отменить можно через Ctrl+Z.", "Разложить") ||
                    _closed || _saving || vm != _subscribedViewModel)
                    return;
                if (!GraphCanvas.TryArrangeStory(remember: true, byFile, out var message))
                {
                    if (message is not null)
                        await dialogs.ShowMessageAsync(Owner, "Компоновка не применена", message);
                    return;
                }
                GraphCanvas.FitGraph();
                StatsTextBlock.Text = message ?? "Узлы разложены · Ctrl+Z для отмены";
            }
            finally
            {
                _confirmingLayout = false;
            }
        }

        private void GraphFit_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => GraphCanvas.FitGraph();

        private void CreatePlanningGroup(object? sender, RoutedEventArgs e)
        {
            ViewOptionsButton.Flyout?.Hide();
            if (!_saving && !GraphCanvas.GroupSelectedNodes())
                StatsTextBlock.Text = "Выделите несколько меток";
        }

        private void CreatePlanningDraft(object? sender, RoutedEventArgs e)
        {
            ViewOptionsButton.Flyout?.Hide();
            if (!_saving)
                GraphCanvas.CreateDraftNote();
        }

        private void GraphCameraBack(object? sender, RoutedEventArgs e) => GraphCanvas.CameraBack();

        private void GraphFocusStart_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => GraphCanvas.FocusEntryPoint();

        private void GraphGrid_OnChanged(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            if (GraphCanvas is null || sender is not Avalonia.Controls.Primitives.ToggleButton toggle)
                return;
            GraphCanvas.ShowGrid = toggle.IsChecked == true;
            GraphCanvas.RebuildChildren();
        }

        private void Minimap_OnChanged(object? sender, RoutedEventArgs e)
        {
            if (GraphCanvas is null || Minimap is null || sender is not Avalonia.Controls.Primitives.ToggleButton toggle)
                return;
            GraphCanvas.ShowMinimap = Minimap.IsVisible = toggle.IsChecked == true;
        }

        private void AllConnections_OnChanged(object? sender, RoutedEventArgs e)
        {
            if (GraphCanvas is null || AllConnectionsToggle is null)
                return;
            GraphCanvas.ShowAllConnections = AllConnectionsToggle.IsChecked == true;
            GraphCanvas.RebuildChildren();
        }

        private void TechnicalItems_OnChanged(object? sender, RoutedEventArgs e)
        {
            if (GraphCanvas is null || TechnicalItemsToggle is null)
                return;
            GraphCanvas.ShowTechnicalItems = TechnicalItemsToggle.IsChecked == true;
            UpdateStats();
            RefreshRightLabels();
        }

        public void FocusLabel(string name, string path)
        {
            var node = GraphCanvas.Nodes.FirstOrDefault(item => item.OriginalName == name &&
                string.Equals(item.SourceFilePath, Path.GetFullPath(path), OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
            if (node is null)
                return;
            NavigateToGraphNode(node);
        }

        private void UpdateStats()
        {
            var unassigned = GraphCanvas.Nodes.Count(node => GraphCanvas.IsStoryNodeShown(node) && node.TargetDocumentId is null &&
                node.IsLabel);
            var duplicateLabels = _subscribedViewModel?.Snapshot?.Symbols?.DuplicateLabels.Count() ?? 0;
            var missing = GraphCanvas.Regions.Where(region => region.Missing).DistinctBy(region => region.DocumentId).Count();
            var labels = GraphCanvas.Nodes.Where(node => node.IsLabel)
                .Select(node => node.NodeId).ToHashSet();
            var python = _subscribedViewModel?.Graph?.Nodes.Count(node => node.Kind == StoryNodeKind.Python &&
                (node.EnclosingLabel == null || labels.Contains(node.EnclosingLabel.Id))) ?? 0;
            StatsTextBlock.Text = (_subscribedViewModel?.SyncStatus is { } sync ? sync + "   " : "") +
                $"Узлы: {labels.Count + python} (метки: {labels.Count}, Python: {python})   Связи: {GraphCanvas.VisibleLinkCount}" +
                (unassigned > 0 ? $"   Без назначения: {unassigned}" : "") +
                (missing > 0 ? $"   Отсутствуют файлы: {missing}" : "") +
                (duplicateLabels > 0 ? $"   Конфликты label: {duplicateLabels}" : "");
            UpdateRoutesPanel();
            UpdateLabelInspector();
        }

        private void UpdateLabelInspector()
        {
            _isUpdatingLabelInspector = true;
            try
            {
                var node = GraphCanvas.SelectedNode;
                var hasLabel = node?.IsLabel == true;

                UpdateTransitionInspector();
                UpdateTagInspector(hasLabel ? node : null);
                LabelStatusComboBox.IsEnabled = hasLabel;
                SelectedLabelNameTextBlock.Text = hasLabel ? node!.Title : "Выберите сцену";

                if (hasLabel)
                {
                    var status = LabelStatuses.Contains(node!.LabelStatus) ? node.LabelStatus : InProgressStatus;
                    SelectLabelStatus(status);
                    UpdateLabelStats(node);
                }
                else
                {
                    SelectLabelStatus(null);
                    LabelSpeakersItemsControl.ItemsSource = new[] { "No speakers" };
                    TextLineCountTextBlock.Text = "0";
                    WordCountTextBlock.Text = "0";
                    CharacterCountTextBlock.Text = "0";
                    StatementCountTextBlock.Text = "0";
                    ReadTimeTextBlock.Text = "0s";
                    BodyLineCountTextBlock.Text = "0";
                    OutgoingLinkCountTextBlock.Text = "0";
                    ToolTip.SetTip(BodyLineCountTextBlock, null);
                    ToolTip.SetTip(OutgoingLinkCountTextBlock, null);
                    LabelFileTextBlock.Text = "-";
                }
            }
            finally
            {
                _isUpdatingLabelInspector = false;
            }
        }

        private void SelectLabelStatus(string? status)
        {
            foreach (var item in LabelStatusComboBox.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(item.Content?.ToString(), status, StringComparison.Ordinal))
                {
                    LabelStatusComboBox.SelectedItem = item;
                    return;
                }
            }

            LabelStatusComboBox.SelectedItem = null;
        }

        private void UpdateLabelStats(Node node)
        {
            var bodyLines = node.BodyLines ?? new List<string>();
            var sayLines = bodyLines
                .Select(line => SayLineRegex.Match(line))
                .Where(match => match.Success)
                .Where(IsDialogueMatch)
                .ToList();

            var textLines = sayLines
                .Select(match => StripRenPyTextTags(Regex.Unescape(match.Groups["text"].Value)))
                .ToList();

            var speakers = sayLines
                .Select(match => match.Groups["speaker"].Success ? match.Groups["speaker"].Value : string.Empty)
                .Where(speaker => IsValidSpeaker(speaker))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(speaker => speaker, StringComparer.OrdinalIgnoreCase)
                .Select(FormatSpeaker)
                .ToList();

            LabelSpeakersItemsControl.ItemsSource = speakers.Count == 0
                ? new[] { "Narrator / no speaker" }
                : speakers;

            var plainText = string.Join(" ", textLines);
            TextLineCountTextBlock.Text = textLines.Count.ToString();
            WordCountTextBlock.Text = WordRegex.Matches(plainText).Count.ToString();
            CharacterCountTextBlock.Text = plainText.Length.ToString();
            ReadTimeTextBlock.Text = FormatReadTime(plainText.Length, GetEffectiveTextCps());
            BodyLineCountTextBlock.Text = bodyLines.Count.ToString();
            StatementCountTextBlock.Text = bodyLines.Count(line =>
            {
                var trimmed = line.Trim();
                return trimmed.Length > 0 && !trimmed.StartsWith('#');
            }).ToString();
            OutgoingLinkCountTextBlock.Text = GraphCanvas.Edges.Count(edge => edge.Start == node).ToString();
            if (_subscribedViewModel?.Graph is { } graph)
            {
                var fragments = graph.Nodes.Where(item => item.EnclosingLabel?.Id == node.NodeId).ToArray();
                var owners = fragments.Select(item => item.Id).Append(node.NodeId).ToHashSet();
                var unresolved = graph.Transitions.Where(edge => owners.Contains(edge.Output.NodeId) && edge.Input == null &&
                    edge.Link.Target != "(inline branch)").Select(edge =>
                    $"{edge.Source.File.Path}:{edge.Source.FirstLine} · {edge.Link.Description} · цель не определена");
                ToolTip.SetTip(OutgoingLinkCountTextBlock, string.Join(Environment.NewLine, unresolved) is { Length: > 0 } links ? links : null);
                ToolTip.SetTip(BodyLineCountTextBlock, fragments.Length == 0 ? null : string.Join(Environment.NewLine,
                    fragments.Select(item => $"Python · {item.Source.File.Path}:{item.Source.FirstLine}–{item.Source.LastLine}")));
            }
            LabelFileTextBlock.Text = string.IsNullOrWhiteSpace(node.SourceFilePath)
                ? "-"
                : Path.GetFileName(node.SourceFilePath);
        }

        private static string StripRenPyTextTags(string text)
        {
            return TextTagRegex.Replace(text, string.Empty);
        }

        private int GetEffectiveTextCps()
        {
            if (DataContext is not GraphEditorWindowViewModel vm)
                return FallbackTextCps;

            var optionsPath = ResolveOptionsRpyPath(vm.ProjectPath);
            if (string.IsNullOrWhiteSpace(optionsPath) || !File.Exists(optionsPath))
                return FallbackTextCps;

            try
            {
                var match = TextCpsRegex.Match(File.ReadAllText(optionsPath));
                if (match.Success
                    && int.TryParse(match.Groups["value"].Value, out var cps)
                    && cps > 0)
                {
                    return cps;
                }
            }
            catch
            {
                return FallbackTextCps;
            }

            return FallbackTextCps;
        }

        private static string? ResolveOptionsRpyPath(string? projectPath)
        {
            if (string.IsNullOrWhiteSpace(projectPath))
                return null;

            var direct = Path.Combine(projectPath, "game", "options.rpy");
            if (File.Exists(direct))
                return direct;

            try
            {
                return Directory.EnumerateFiles(projectPath, "options.rpy", SearchOption.AllDirectories)
                    .FirstOrDefault(path => path.EndsWith($"{Path.DirectorySeparatorChar}game{Path.DirectorySeparatorChar}options.rpy", StringComparison.OrdinalIgnoreCase));
            }
            catch
            {
                return null;
            }
        }

        private static string FormatReadTime(int characterCount, int cps)
        {
            if (characterCount <= 0)
                return "0s";

            var seconds = Math.Ceiling(characterCount / (double)Math.Max(1, cps));
            var time = TimeSpan.FromSeconds(seconds);
            var formatted = time.TotalMinutes >= 1
                ? $"{(int)time.TotalMinutes}m {time.Seconds}s"
                : $"{time.Seconds}s";

            return $"{formatted} @ {cps} CPS";
        }

        private string FormatSpeaker(string speaker)
        {
            if (DataContext is not GraphEditorWindowViewModel { Snapshot: not null } vm)
                return speaker;

            var character = vm.Snapshot.Characters.FirstOrDefault(character =>
                string.Equals(character.Name, speaker, StringComparison.OrdinalIgnoreCase));

            if (character is null || string.IsNullOrWhiteSpace(character.InGameName))
                return speaker;

            return $"{speaker} - {character.InGameName}";
        }

        private static bool IsValidSpeaker(string speaker)
        {
            return !string.IsNullOrWhiteSpace(speaker)
                   && !NonSpeakerKeywords.Contains(speaker);
        }

        private static bool IsDialogueMatch(Match match)
        {
            var suffix = match.Groups["suffix"].Value.TrimStart();
            if (suffix.StartsWith(':'))
                return false;

            var speaker = match.Groups["speaker"].Success ? match.Groups["speaker"].Value : string.Empty;
            return string.IsNullOrWhiteSpace(speaker)
                   || speaker.Equals("extend", StringComparison.OrdinalIgnoreCase)
                   || IsValidSpeaker(speaker);
        }

        private void OnLabelStatusSelectionChanged(object? sender, SelectionChangedEventArgs e)
        {
            if (_isUpdatingLabelInspector || _saving)
                return;

            if (GraphCanvas.SelectedNode is not { IsLabel: true } node)
                return;

            if (LabelStatusComboBox.SelectedItem is not ComboBoxItem item)
                return;

            var status = item.Content?.ToString();
            if (status is null || !LabelStatuses.Contains(status) || node.LabelStatus == status)
                return;
            GraphCanvas.BeginRegionEdit();
            node.LabelStatus = status;
            GraphCanvas.NotifyGraphChanged();
            SaveVisualEdit();
        }

        private void UpdateRoutesPanel()
        {
            var selectedRouteName = (RoutesListBox.SelectedItem as StoryRoute)?.Name;
            var routes = GraphCanvas.Routes
                .OrderBy(route => route.AutomaticNumber ?? int.MaxValue)
                .ThenBy(route => route.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            RoutesListBox.ItemsSource = routes;

            if (!string.IsNullOrWhiteSpace(selectedRouteName))
            {
                RoutesListBox.SelectedItem = routes.FirstOrDefault(route =>
                    string.Equals(route.Name, selectedRouteName, StringComparison.OrdinalIgnoreCase));
            }

            if (RoutesListBox.SelectedItem is null && routes.Count > 0)
            {
                RoutesListBox.SelectedIndex = 0;
            }

            OnRouteSelectionChanged();
        }

        private void OnRouteSelectionChanged()
        {
            var selectedRoute = RoutesListBox.SelectedItem as StoryRoute;
            GraphCanvas.ActiveRouteName = selectedRoute?.Name;
            var visible = GraphCanvas.Nodes.Where(GraphCanvas.IsStoryNodeShown).Select(node => node.Title)
                .ToHashSet(StringComparer.Ordinal);
            RouteNodesListBox.ItemsSource = selectedRoute?.NodeTitles.Where(visible.Contains).OrderBy(title => title).ToList()
                ?? Enumerable.Empty<string>();
        }

        private void OnRoutesListBoxDoubleTapped(object? sender, TappedEventArgs e)
        {
            if (RoutesListBox.SelectedItem is not StoryRoute route)
                return;

            GraphCanvas.ToggleRouteHighlight(route);
            e.Handled = true;
        }

        private void OnClearRouteHighlightClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            GraphCanvas.ClearRouteHighlight();
            e.Handled = true;
        }

        private async void OnRenameRouteMenuItemClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            if (sender is not MenuItem { CommandParameter: StoryRoute route })
                return;

            RoutesListBox.SelectedItem = route;
            await RenameRouteAsync(route);
            e.Handled = true;
        }

        private async Task RenameRouteAsync(StoryRoute route)
        {
            var dialogs = Locator.Current.GetService<IEditorDialogService>();
            if (dialogs is null)
                return;

            var newName = await dialogs.ShowTextInputDialogAsync(Owner, "Переименовать route", "Новое имя", route.Name);
            if (string.IsNullOrWhiteSpace(newName)
                || string.Equals(route.Name, newName.Trim(), StringComparison.Ordinal))
            {
                return;
            }

            if (!GraphCanvas.RenameRoute(route, newName))
            {
                await dialogs.ShowMessageAsync(Owner, "Переименовать route", "Не удалось переименовать route. Проверь, что имя не пустое и не повторяется.");
                return;
            }

            SaveVisualEdit();
            UpdateRoutesPanel();
            RoutesListBox.SelectedItem = GraphCanvas.Routes.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, newName.Trim(), StringComparison.OrdinalIgnoreCase));
            OnRouteSelectionChanged();
        }

        private bool SaveViewStateOnClose(bool recordHistory = false)
        {
            if (_subscribedViewModel is not { Snapshot: { } snapshot } vm || _transactions is null ||
                _closeAfterSave)
                return false;
            if (GraphCanvas.DeletedScriptNodes.Count > 0 || vm.IsPreviewingSource)
            {
                var saved = GraphViewStateStore.Load(vm.ProjectPath);
                GraphCanvas.StoreCamera(saved);
                return CommitGraph(vm, snapshot, snapshot, [], saved, new(StringComparer.OrdinalIgnoreCase), [],
                    recordHistory: recordHistory).Recorded;
            }
            var state = CaptureLayout(vm);
            if (HasPendingChanges())
            {
                var nodes = GraphCanvas.Nodes.ToDictionary(node => node.NodeId);
                state.Regions.RemoveAll(region => region.PendingCreate);
                state.NodePositions.RemoveAll(position => position.SourcePath is null && nodes[position.NodeId].IsGeneratedManually);
                foreach (var position in state.NodePositions.Where(position => position.ConnectorKey is null))
                {
                    var node = nodes[position.NodeId];
                    if (node.OriginalName is { } original)
                        position.NodeTitle = original;
                    if (node.TargetDocumentId != node.SourceDocumentId)
                        position.SectionId = null;
                }
                state.Routes = GraphViewStateStore.Load(vm.ProjectPath).Routes;
            }
            return CommitGraph(vm, snapshot, snapshot, [], state, new(StringComparer.OrdinalIgnoreCase), [],
                recordHistory: recordHistory).Recorded;
        }

        private void SaveVisualEdit()
        {
            if (_saving || HasPendingChanges() || _subscribedViewModel?.IsPreviewingSource == true)
                return;
            try
            {
                if (GraphCanvas.HasDraftUndo && SaveViewStateOnClose(recordHistory: true))
                    GraphCanvas.ClearRegionHistory();
                RefreshHistoryPanel();
                _subscribedViewModel?.ResumeSourceRefresh();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                StatsTextBlock.Text = error.Message;
            }
        }
    }
}
