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
    internal event Action<Node[], GraphFileRegion, GeometryPlan?>? MoveSectionNodesRequested;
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
        if (!StoryGlobalLayout.TryPlan(Nodes, Edges, Regions, GetManualRoute, byFile, out var planned, out message,
                remember ? region => !IsFolded(region) && !Notes.Any(note => note.RegionId == region.SectionId) : null))
            return false;
        var plan = planned!;
        if (remember)
        {
            BeginRegionEdit(byFile ? "Разложить граф по файлам" : "Разложить граф по ходу сюжета");
            // Waypoints are absolute. Keep a rigidly translated route, but rebuild
            // unlocked bends when the relative positions of its endpoints change.
            foreach (var edge in Edges.DistinctBy(TransitionKey))
            {
                if (GetManualRoute(edge) is not { IsLocked: false } route)
                    continue;
                var from = plan.Positions[edge.DisplayStart] - edge.DisplayStart.Position;
                var to = plan.Positions[edge.End] - edge.End.Position;
                if (from != to)
                    _manualEdgeRoutes.Remove(route.Key);
                else if (from != default)
                    _manualEdgeRoutes[route.Key] = route with { Waypoints = route.Waypoints
                        .Select(p => new GraphRoutePoint(p.X + from.X, p.Y + from.Y)).ToArray() };
            }
        }
        StopGeometryAnimation();
        StoryFlowLayout = !byFile;
        Regions.RemoveAll(region => !plan.Frames.ContainsKey(region));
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
        BeginRegionEdit(byFile ? "Разложить текущий файл" : "Разложить выделение");
        var anchor = new Point(nodes.Min(node => node.X), nodes.Min(node => node.Y));
        StoryGraphLayout.ArrangeFlow(nodes, Edges.Where(edge => members.Contains(edge.Start) && members.Contains(edge.End)).ToArray(),
            _portLayout, locked.ContainsKey);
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
        var changed = _selectedNodes.Where(node => node.IsPositionLocked != locked).ToArray();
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
        if (SelectedCardCount < (distribute ? 3 : 2))
            return false;
        AlignSelection(distribute ? Alignment.Horizontal : Alignment.Middle);
        return true;
    }

    private GraphFileRegion? _dragRegion;
    private Rect _regionStart;
    private Point _regionPointer;
    private const double ResizeGripSize = 18;
    private Cursor? _downRightResizeCursor;
    private Cursor? _downLeftResizeCursor;
    private StoryGeometry.ResizeCorner? _resizeCorner;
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

    private StoryGeometry.ResizeCorner? ResizeCornerAt(GraphFileRegion region, Point point)
    {
        var bounds = RegionBounds(region);
        if (region.IsPositionLocked || IsFolded(region) || !bounds.Contains(point))
            return null;
        var size = Math.Min(ResizeGripSize / _viewportScale, Math.Min(bounds.Width, bounds.Height) / 2);
        var left = point.X <= bounds.Center.X;
        var top = point.Y <= bounds.Center.Y;
        if (Math.Abs(point.X - (left ? bounds.Left : bounds.Right)) > size ||
            Math.Abs(point.Y - (top ? bounds.Top : bounds.Bottom)) > size)
            return null;
        return new StoryGeometry.ResizeCorner(left, top);
    }

    private void UpdateRegionCursor(Point point)
    {
        var corner = _dragRegion is not null
            ? _resizeCorner
            : _draggingNode is null && _draggingNote is null && !_isPanning &&
              RegionAt(point) is { } region && !HitTestNode(point, out _) && !HitTestNote(point, out _)
                ? ResizeCornerAt(region, point) : null;
        if (corner is { } grip)
            Cursor = grip.Left == grip.Top
                ? _downRightResizeCursor ??= new Cursor(StandardCursorType.BottomRightCorner)
                : _downLeftResizeCursor ??= new Cursor(StandardCursorType.BottomLeftCorner);
        else
            ClearRegionCursor();
    }

    private void ClearRegionCursor()
    {
        if (Cursor is { } cursor && (cursor == _downRightResizeCursor || cursor == _downLeftResizeCursor))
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
            if (!region.IsPositionLocked && !IsFolded(region))
                DrawResizeGrips(origin, width, height);
            var file = System.IO.Path.GetFileName(region.Path);
            var status = region.Missing ? " · отсутствует" : region.PendingCreate ? " · новый" : "";
            if (IsFolded(region))
                status += " · свёрнута";
            if (region.PendingRenameTo is { } renamed)
                status += $" → {renamed}";
            if (assigned[region.SectionId].Any(node => node.SourceDocumentId != region.DocumentId))
                status += " · изменён";
            var warning = region.Diagnostic is not null || _warningSections.Contains(region.SectionId) ||
                assigned[region.SectionId].Any(node => node.UnconnectedOutputs.Count > 0);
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

    private void DrawResizeGrips(Point origin, double width, double height)
    {
        var length = Math.Min(ResizeGripSize, Math.Min(width, height) / 2) - 4;
        if (length < 2)
            return;
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            DrawCorner(2, 2, 1, 1);
            DrawCorner(width - 2, 2, -1, 1);
            DrawCorner(2, height - 2, 1, -1);
            DrawCorner(width - 2, height - 2, -1, -1);

            void DrawCorner(double x, double y, int horizontal, int vertical)
            {
                context.BeginFigure(new Point(x + horizontal * length, y), false);
                context.LineTo(new Point(x, y));
                context.LineTo(new Point(x, y + vertical * length));
                context.EndFigure(false);
            }
        }
        Place(new Path { Data = geometry, Stroke = Brushes.White, StrokeThickness = 2, IsHitTestVisible = false },
            origin.X, origin.Y);
    }

    private bool BeginRegionDrag(Point point)
    {
        if (HitTestNode(point, out _) || HitTestNote(point, out _))
            return false;
        var region = RegionAt(point);
        if (region is null)
            return false;
        _resizeCorner = ResizeCornerAt(region, point);
        if (_resizeCorner is null && point.Y > region.Y + 32)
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
        if (_resizeCorner is { } corner)
        {
            minimum = corner.RequestedSize(_regionStart, delta);
            bounds = StoryGeometry.Resize(_regionStart, minimum.Value,
                Nodes.Where(node => node.AssignedSection == region.SectionId).Select(GetNodeRect), corner);
        }
        else
        {
            bounds = StoryGeometry.Move(_regionStart, delta);
            MoveChildren(region, delta, cards);
        }

        var direction = _resizeCorner is not null ? Growth(_regionStart, bounds) : delta;
        var plan = PlanSections(cards, new() { [region] = bounds }, StoryGeometry.Axis.From(direction), out var error);
        SetGeometryPreview(plan is null ? null : plan with { ManualMinimum = minimum }, error);
    }

    public void CancelFileDrag()
    {
        _dragRegion = null;
        _resizeCorner = null;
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
            item.Click += (_, _) => MoveSectionNodesRequested?.Invoke(nodes.ToArray(), region, null);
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
            menu.Items.Add(new Separator());
            Add("Изменить цвет", () => EditRegionColorRequested?.Invoke(region));
            Add("Добавить комментарий", () => AddAttachedNote(region.SectionId, null, DisplayRegionBounds(region).TopRight));
            Add("Подогнать под содержимое", () => FitRegionToContent(region));
            Add("Задать размер…", () => ResizeRegionRequested?.Invoke(region));
            Add(region.IsPositionLocked ? "Открепить область" : "Закрепить область", () =>
            {
                BeginRegionEdit();
                region.IsPositionLocked = !region.IsPositionLocked;
                NotifyGraphChanged();
                RebuildChildren();
            });
            menu.Items.Add(new Separator());
            Add("Выделить узлы области", () =>
            {
                if (IsFolded(region))
                    ToggleSection(region);
                SetNodeSelection(Nodes.Where(node => node.AssignedSection == region.SectionId && _shownNodes.Contains(node)),
                    SelectionMode.Replace);
            });
            if (!region.Missing)
            {
                Add("Отделить выделенные узлы", () => SplitVisualSection(region));
                Add("Копировать область", () => SectionClipboardRequested?.Invoke(ClipboardCommand.Copy, region));
                Add("Вырезать область…", () => SectionClipboardRequested?.Invoke(ClipboardCommand.Cut, region));
                Add("Дублировать область", () => SectionClipboardRequested?.Invoke(ClipboardCommand.Duplicate, region));
            }
            menu.Items.Add(new Separator());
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
        var targetRegion = RegionAt(point);
        if (menu.Items.Count > 0) menu.Items.Add(new Separator());
        Add("Добавить заметку", () => AddNewNote(point));
        Add("Создать Label…", () => NodeCreationRequested?.Invoke(point, targetRegion, false));
        Add("Создать Python…", () => NodeCreationRequested?.Invoke(point, targetRegion, true));
        var suggested = new Rect(point, new Size(360, 200));
        menu.Items.Add(new Separator());
        Add("Создать файловую область", () => FileRegionRequested?.Invoke(true, suggested, []));
        Add("Добавить существующий файл", () => FileRegionRequested?.Invoke(false, suggested, []));
        OpenGraphContextMenu(menu);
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
