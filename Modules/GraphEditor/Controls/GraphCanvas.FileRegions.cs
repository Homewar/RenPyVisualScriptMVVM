using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Controls.Shapes;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;

public partial class GraphCanvas
{
    public List<GraphFileRegion> Regions { get; } = new();
    internal event Action<bool, Rect?, Node[]>? FileRegionRequested;
    public event Action<GraphFileRegion>? OpenRegionRequested;
    public event Action<GraphFileRegion>? EditRegionColorRequested;
    public event Action<GraphFileRegion>? RenameRegionRequested;
    public event Action<GraphFileRegion, GraphFileRegion>? MergeRegionsRequested;
    public event Action<GraphFileRegion>? RestoreMissingRegionRequested;
    public event Action<GraphFileRegion>? AcceptMissingRegionRequested;
    internal event Action<GraphFileRegion>? DeleteFileRequested;
    internal event Action<GraphFileRegion>? ChangeSectionFileRequested;
    internal event Action<GraphFileRegion>? RevealFileRequested;
    internal event Action<GraphFileRegion>? ResizeRegionRequested;
    internal event Action<Node[], GraphFileRegion>? MoveSectionNodesRequested;
    public List<Node> DeletedScriptNodes { get; } = new();

    public bool ShowFileFrames { get; set; } = true;

    public bool StoryFlowLayout { get; set; }

    public void ArrangeStory(bool remember, bool byFile = false)
    {
        if (!TryArrangeStory(remember, byFile, out var message) && message is not null)
            GeometryRejected?.Invoke(message);
    }

    internal bool TryArrangeStory(bool remember, bool byFile, out string? message)
    {
        message = null;
        if (Nodes.Count == 0 || IsGeometryGesture)
            return false;
        if (!StoryGlobalLayout.TryPlan(Nodes, Edges, Regions, GetManualRoute, byFile, out var planned, out message))
            return false;
        var plan = planned!;
        if (remember)
            BeginRegionEdit();
        StopGeometryAnimation();
        StoryFlowLayout = !byFile;
        Regions.AddRange(plan.NewSections);
        foreach (var (node, position) in plan.Positions)
        {
            (node.X, node.Y) = (position.X, position.Y);
            node.SectionId = plan.Sections[node];
        }
        foreach (var (region, bounds) in plan.Frames)
            SetRegionBounds(region, bounds);
        InvalidateGeometryRoutes();
        RebuildChildren();
        if (remember)
            NotifyGraphChanged();
        if (plan.RouteConflicts > 0)
            message = $"Зафиксированных маршрутов с препятствиями: {plan.RouteConflicts}. Ручные точки сохранены.";
        return true;
    }

    public bool ArrangeSubset(bool byFile)
    {
        var document = _isolatedDocument ?? _selectedNode?.TargetDocumentId ?? _selectedNode?.SourceDocumentId;
        var nodes = byFile
            ? Nodes.Where(node => document.HasValue && (node.TargetDocumentId ?? node.SourceDocumentId) == document).ToArray()
            : _selectedNodes.ToArray();
        if (nodes.Length < 2)
            return false;

        var members = nodes.ToHashSet();
        var locked = nodes.Where(IsFixedForArrangement).ToDictionary(node => node, node => node.Position);
        if (locked.Count == nodes.Length)
            return false;
        BeginRegionEdit();
        var anchor = new Point(nodes.Min(node => node.X), nodes.Min(node => node.Y));
        StoryGraphLayout.ArrangeFlow(nodes, Edges.Where(edge => members.Contains(edge.Start) && members.Contains(edge.End)).ToArray());
        var offset = anchor - new Point(nodes.Min(node => node.X), nodes.Min(node => node.Y));
        foreach (var node in nodes)
            (node.X, node.Y) = (node.X + offset.X, node.Y + offset.Y);
        KeepFixedCardsClear(nodes, locked);
        FitFileFrames(reset: false);
        RebuildChildren();
        NotifyGraphChanged();
        return true;
    }

    private void KeepFixedCardsClear(Node[] arranged, Dictionary<Node, Point> locked)
    {
        foreach (var (node, position) in locked)
            (node.X, node.Y) = (position.X, position.Y);
        var members = arranged.ToHashSet();
        var fixedCards = Nodes.Where(node => locked.ContainsKey(node) || !members.Contains(node)).ToArray();
        if (fixedCards.Length == 0)
            return;

        var placement = new StoryNodePlacement(fixedCards);
        var moved = new List<Node>();
        foreach (var node in arranged.Where(node => !locked.ContainsKey(node)))
        {
            if (!placement.IsClear(node))
                moved.Add(node);
            else
                placement.Add(node);
        }
        foreach (var node in moved)
        {
            var position = placement.Place(node, node.Position);
            (node.X, node.Y) = (position.X, position.Y);
            placement.Add(node);
        }
    }

    private bool IsFixedForArrangement(Node node) => node.IsPositionLocked ||
        Regions.Any(region => region.IsPositionLocked && region.SectionId == node.AssignedSection);

    public bool SetSelectionPositionLocked(bool locked)
    {
        var changed = _selectedNodes.Where(node => !IsDerivedNode(node) && node.IsPositionLocked != locked).ToArray();
        if (changed.Length == 0)
            return false;
        BeginRegionEdit();
        foreach (var node in changed)
            node.IsPositionLocked = locked;
        RebuildChildren();
        NotifyGraphChanged();
        return true;
    }

    public bool OrganizeSelection(bool distribute)
    {
        var nodes = _selectedNodes.OrderBy(node => node.X).ThenBy(node => node.Y).ToArray();
        if (nodes.Length < (distribute ? 3 : 2))
            return false;

        BeginRegionEdit();
        if (distribute)
        {
            var step = (nodes[^1].X - nodes[0].X) / (nodes.Length - 1);
            for (var index = 1; index < nodes.Length - 1; index++)
                if (!IsFixedForArrangement(nodes[index]))
                    nodes[index].X = nodes[0].X + index * step;
        }
        else
        {
            var y = _selectedNode?.Y ?? nodes[0].Y;
            foreach (var node in nodes.Where(node => !IsFixedForArrangement(node)))
                node.Y = y;
        }
        FitFileFrames(reset: false);
        NotifyGraphChanged();
        RebuildChildren();
        return true;
    }

    private GraphFileRegion? _dragRegion;
    private Rect _regionStart;
    private Point _regionPointer;
    private const double ResizeGripSize = 18;
    private Cursor? _regionResizeCursor;
    private bool _resizeRegion;
    private RegionState? _preDrag;

    internal static Rect RegionBounds(GraphFileRegion region) => new(region.X, region.Y, region.Width, region.Height);

    private GraphFileRegion? RegionAt(Point point) =>
        Regions.Where(region => ShowFileFrames && IsStoryRegionShown(region) && DisplayRegionBounds(region).Contains(point))
            .MinBy(region => region.Width * region.Height);

    public void FitFileFrames(bool reset)
    {
        var members = Nodes.ToLookup(node => node.AssignedSection);
        foreach (var region in Regions)
        {
            if (region.IsPositionLocked || region.Hidden)
                continue;
            SetRegionBounds(region, FitRegionContent(region, members[region.SectionId], keepExisting: !reset));
        }
    }

    internal static void SetRegionBounds(GraphFileRegion region, Rect bounds) =>
        (region.X, region.Y, region.Width, region.Height) = (bounds.X, bounds.Y, bounds.Width, bounds.Height);

    private bool IsResizeGrip(GraphFileRegion region, Point point)
    {
        var bounds = RegionBounds(region);
        var size = ResizeGripSize / _viewportScale;
        return !IsFolded(region) && bounds.Contains(point) && point.X >= bounds.Right - size && point.Y >= bounds.Bottom - size;
    }

    private void UpdateRegionCursor(Point point)
    {
        var resizing = _dragRegion is not null
            ? _resizeRegion
            : _draggingNode is null && _draggingNote is null && !_isPanning &&
              RegionAt(point) is { } region && IsResizeGrip(region, point) &&
              !HitTestNode(point, out _) && !HitTestNote(point, out _);
        if (resizing)
            Cursor = _regionResizeCursor ??= new Cursor(StandardCursorType.BottomRightCorner);
        else
            ClearRegionCursor();
    }

    private void ClearRegionCursor()
    {
        if (_regionResizeCursor is not null && Cursor == _regionResizeCursor)
            ClearValue(CursorProperty);
    }

    private void DrawRegions()
    {
        var duplicates = Regions.Select(region => region.Path).Distinct(StringComparer.Ordinal)
            .GroupBy(System.IO.Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var assigned = Nodes.Where(node => !node.IsLinkConnector).ToLookup(node => node.AssignedSection);
        if (!ShowFileFrames)
            return;
        foreach (var region in Regions.Where(IsStoryRegionShown).OrderByDescending(region => region.Width * region.Height))
            DrawBox(region, DisplayRegionBounds(region), assigned[region.SectionId].Count());

        void DrawBox(GraphFileRegion region, Rect bounds, int count)
        {
            var first = Children.Count;
            var origin = ToScreen(bounds.Position);
            var width = bounds.Width * _viewportScale;
            var height = bounds.Height * _viewportScale;
            if (!new Rect(origin + GeometryVisualOffset(region), new Size(width, height)).Intersects(new Rect(Bounds.Size)))
                return;
            var color = Color.TryParse(region.Color, out var parsed) ? parsed : Colors.LightBlue;
            var highlight = _geometryPreview?.Sections.ContainsKey(region) == true;
            var box = new Rectangle
            {
                Width = width, Height = height,
                Fill = new SolidColorBrush(color, highlight ? .22 : .07),
                Stroke = new SolidColorBrush(color, highlight ? 1 : .65),
                StrokeThickness = highlight ? 2 : 1,
                IsHitTestVisible = false
            };
            Place(box, origin.X, origin.Y);
            var band = new Rectangle
            {
                Width = width, Height = Math.Min(height, Math.Clamp(25 * _viewportScale, 17, 26)),
                Fill = new SolidColorBrush(color, highlight ? .34 : .22), IsHitTestVisible = false
            };
            Place(band, origin.X, origin.Y);
            var grip = new Polyline
            {
                Points = new[] { new Point(2, ResizeGripSize - 2), new Point(ResizeGripSize - 2, ResizeGripSize - 2),
                    new Point(ResizeGripSize - 2, 2) },
                Stroke = Brushes.White,
                StrokeThickness = 2,
                IsHitTestVisible = false
            };
            if (!IsFolded(region))
                Place(grip, origin.X + width - ResizeGripSize, origin.Y + height - ResizeGripSize);
            var file = System.IO.Path.GetFileName(region.Path);
            var status = region.Missing ? " · отсутствует" : region.PendingCreate ? " · новый" : "";
            if (IsFolded(region))
                status += " · свёрнута";
            if (region.PendingRenameTo is { } renamed)
                status += $" → {renamed}";
            if (assigned[region.SectionId].Any(node => node.SourceDocumentId != region.DocumentId))
                status += " · изменён";
            var warning = region.Diagnostic is not null || assigned[region.SectionId].Any(node => node.UnconnectedOutputs.Count > 0);
            var summary = new TextBlock
            {
                Text = warning ? $"{count}  ⚠" : count.ToString(),
                FontSize = 12, FontWeight = FontWeight.SemiBold,
                Foreground = warning ? Brushes.Gold : Brushes.White
            };
            var badgeWidth = 12 + summary.Text!.Length * 8;
            var header = new TextBlock
            {
                Text = $"{(region.IsPositionLocked ? "🔒 " : "")}{(duplicates.Contains(file) ? region.Path : file)}{status}",
                MaxWidth = Math.Max(1, width - 23 - badgeWidth), TextTrimming = TextTrimming.CharacterEllipsis,
                FontSize = 12, FontWeight = FontWeight.SemiBold,
                Foreground = Brushes.White
            };
            ToolTip.SetTip(header, region.Diagnostic is null ? region.Path : region.Path + Environment.NewLine + region.Diagnostic);
            if (width > badgeWidth + 32)
            {
                ToolTip.SetTip(summary, region.Diagnostic ?? (warning ? "В области есть неразрешённые переходы." : "Число узлов"));
                Place(summary, origin.X + width - badgeWidth, origin.Y + 3);
            }
            if (this.TryFindResource("WorkbenchCodeIcon", out var icon) && icon is Geometry geometry)
            {
                var marker = new PathIcon
                {
                    Data = geometry, Width = 12, Height = 12, Foreground = new SolidColorBrush(color), IsHitTestVisible = false
                };
                SetLeft(marker, origin.X + 7);
                SetTop(marker, origin.Y + 5);
                Children.Add(marker);
            }
            SetLeft(header, origin.X + 23);
            SetTop(header, origin.Y + 3);
            Children.Add(header);
            TranslateGeometryChildren(region, first);
        }
    }

    private bool BeginRegionDrag(Point point)
    {
        if (HitTestNode(point, out _) || HitTestNote(point, out _))
            return false;
        var region = RegionAt(point);
        if (region is null)
            return false;
        _resizeRegion = IsResizeGrip(region, point);
        if (!_resizeRegion && point.Y > region.Y + 32)
            return false;
        _dragRegion = region;
        _regionStart = RegionBounds(region);
        _regionPointer = point;
        UpdateRegionCursor(point);
        return true;
    }

    private void UpdateRegionDrag(Point point)
    {
        var region = _dragRegion!;
        var delta = point - _regionPointer;
        var cards = new Dictionary<Node, Rect>();
        Size? minimum = null;
        Rect bounds;
        if (_resizeRegion)
        {
            minimum = new Size(Math.Max(StoryGeometry.MinimumWidth, _regionStart.Width + delta.X),
                Math.Max(StoryGeometry.MinimumHeight, _regionStart.Height + delta.Y));
            bounds = StoryGeometry.Resize(_regionStart, minimum.Value,
                Nodes.Where(node => node.AssignedSection == region.SectionId).Select(GetNodeRect));
        }
        else
        {
            bounds = StoryGeometry.Move(_regionStart, delta);
            MoveChildren(region, delta, cards);
        }

        var direction = _resizeRegion ? Growth(_regionStart, bounds) : delta;
        var plan = PlanSections(cards, new() { [region] = bounds }, StoryGeometry.Axis.From(direction), out var error);
        SetGeometryPreview(plan is null ? null : plan with { ManualMinimum = minimum }, error);
    }

    public void CancelFileDrag()
    {
        _dragRegion = null;
        _draggingNode = null;
        _preDrag = null;
        ClearGeometryPreview();
        ClearRegionCursor();
        RebuildChildren();
    }

    private void FitRegionToContent(GraphFileRegion region)
    {
        var bounds = FitRegionContent(region, Nodes.Where(node => node.AssignedSection == region.SectionId), keepExisting: false);
        var original = RegionBounds(region);
        var growth = Growth(original, bounds);
        var plan = PlanSections(new(), new() { [region] = bounds }, StoryGeometry.Axis.From(growth), out var error);
        CommitGeometry(plan, error);
    }

    internal void ResizeFileRegion(GraphFileRegion region, Size minimum)
    {
        var original = RegionBounds(region);
        var bounds = StoryGeometry.Resize(original, minimum,
            Nodes.Where(node => node.AssignedSection == region.SectionId).Select(GetNodeRect));
        var plan = PlanSections(new(), new() { [region] = bounds }, StoryGeometry.Axis.From(Growth(original, bounds)), out var error);
        CommitGeometry(plan is null ? null : plan with { ManualMinimum = minimum }, error, region);
    }

    private MenuItem BuildMoveMenu(List<Node> nodes)
    {
        var menu = new MenuItem { Header = "Переместить в область" };
        foreach (var region in Regions.Where(item => !item.Hidden && !item.Missing))
        {
            var item = new MenuItem { Header = SectionCaption(region) };
            item.Click += (_, _) => MoveSectionNodesRequested?.Invoke(nodes.ToArray(), region);
            menu.Items.Add(item);
        }
        return menu;
    }

    internal string SectionCaption(GraphFileRegion region)
    {
        var fragments = Regions.Where(item => item.DocumentId == region.DocumentId && !item.Hidden).ToArray();
        return fragments.Length > 1 ? $"{region.Path} · область {Array.IndexOf(fragments, region) + 1}" : region.Path;
    }

    private MenuItem BuildSectionCreationMenu(IEnumerable<Node> selection)
    {
        var nodes = selection.ToArray();
        var menu = new MenuItem { Header = "Создать область из выделения", IsEnabled = nodes.Length > 0 };
        foreach (var create in new[] { false, true })
        {
            var item = new MenuItem { Header = create ? "Новый файл…" : "Существующий файл…" };
            item.Click += (_, _) => FileRegionRequested?.Invoke(create, null, nodes);
            menu.Items.Add(item);
        }
        return menu;
    }

    private void ShowFileContextMenu(Point point)
    {
        var menu = new ContextMenu();
        void Add(string title, Action action)
        {
            var item = new MenuItem { Header = title };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }

        if (RegionAt(point) is { } region)
        {
            if (region.Missing)
            {
                Add("Восстановить файл…", () => RestoreMissingRegionRequested?.Invoke(region));
                Add("Принять удаление файла…", () => AcceptMissingRegionRequested?.Invoke(region));
                menu.Items.Add(BuildMoveMenu(Nodes.Where(node => node.AssignedSection == region.SectionId).ToList()));
            }
            else
            {
                if (!region.PendingCreate)
                {
                    Add("Открыть файл", () => OpenRegionRequested?.Invoke(region));
                    Add("Показать в Проводнике", () => RevealFileRequested?.Invoke(region));
                }
                Add("Сменить файл области…", () => ChangeSectionFileRequested?.Invoke(region));
            }
            Add(IsFolded(region) ? "Развернуть область" : "Свернуть область", () => ToggleSection(region));
            if (!region.PendingCreate && !region.Missing)
                Add("Переименовать или переместить файл…", () => RenameRegionRequested?.Invoke(region));
            if (!region.Missing)
            {
                var active = Regions.Where(item => item != region && !item.Hidden && !item.Missing).ToArray();
                AddMerge("Объединить области одного файла", active.Where(item => item.DocumentId == region.DocumentId));
                if (!region.PendingCreate)
                    AddMerge("Объединить физические файлы…", active.Where(item =>
                        !item.PendingCreate && item.DocumentId != region.DocumentId)
                        .OrderBy(item => item.Path, StringComparer.OrdinalIgnoreCase).DistinctBy(item => item.DocumentId));

                void AddMerge(string title, IEnumerable<GraphFileRegion> targets)
                {
                    var merge = new MenuItem { Header = title };
                    foreach (var target in targets)
                    {
                        var option = new MenuItem { Header = SectionCaption(target) };
                        option.Click += (_, _) => MergeRegionsRequested?.Invoke(region, target);
                        merge.Items.Add(option);
                    }
                    if (merge.Items.Count > 0)
                        menu.Items.Add(merge);
                }
            }
            Add("Изменить цвет", () => EditRegionColorRequested?.Invoke(region));
            Add("Подогнать под содержимое", () => FitRegionToContent(region));
            Add("Задать размер…", () => ResizeRegionRequested?.Invoke(region));
            Add(region.IsPositionLocked ? "Открепить область" : "Закрепить область", () =>
            {
                BeginRegionEdit();
                region.IsPositionLocked = !region.IsPositionLocked;
                NotifyGraphChanged();
                RebuildChildren();
            });
            Add("Выделить узлы области", () =>
            {
                if (IsFolded(region))
                    ToggleSection(region);
                SetNodeSelection(Nodes.Where(node => node.AssignedSection == region.SectionId && _shownNodes.Contains(node)),
                    SelectionMode.Replace);
            });
            if (!region.Missing)
                Add("Отделить выделенные узлы", () => SplitVisualSection(region));
            if (!region.PendingCreate && !region.Missing)
                Add("Удалить физический файл…", () => DeleteFileRequested?.Invoke(region));
            Add("Удалить визуальную область", () =>
            {
                var sibling = Regions.FirstOrDefault(item => item != region && item.DocumentId == region.DocumentId && !item.Hidden);
                var members = Nodes.Where(node => node.AssignedSection == region.SectionId).ToArray();
                if (sibling is not null)
                {
                    ApplySectionPlacement(sibling, members, region);
                    return;
                }
                BeginRegionEdit();
                if (region.PendingCreate && members.Length == 0)
                    Regions.Remove(region);
                else
                    region.Hidden = true;
                NotifyGraphChanged();
                RebuildChildren();
            });
        }
        Add("Создать узел", () => AddNewNode(point));
        var suggested = new Rect(point, new Size(360, 200));
        Add("Создать файловую область", () => FileRegionRequested?.Invoke(true, suggested, []));
        Add("Добавить существующий файл", () => FileRegionRequested?.Invoke(false, suggested, []));
        _activeContextMenu = menu;
        menu.Closed += (_, _) => { if (_activeContextMenu == menu) _activeContextMenu = null; };
        menu.Open(this);
    }

    private void SplitVisualSection(GraphFileRegion source)
    {
        var members = WithSectionChildren(_selectedNodes.Where(node => node.AssignedSection == source.SectionId && !node.IsLinkConnector));
        if (members.Length == 0)
        {
            GeometryRejected?.Invoke("Выделите узлы этой области, чтобы отделить их.");
            return;
        }
        var bounds = RegionBounds(source);
        var split = new GraphFileRegion
        {
            Path = source.Path, DocumentId = source.DocumentId, Color = source.Color,
            PendingCreate = source.PendingCreate, X = bounds.Right + 24, Y = bounds.Top
        };
        ApplySectionPlacement(split, members);
    }
}
