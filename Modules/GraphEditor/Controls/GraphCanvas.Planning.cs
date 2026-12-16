using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia.Input;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;

public partial class GraphCanvas
{
    private static readonly IBrush PlanningOutline = Brush.Parse("#B2A1D7");
    private static readonly IBrush PlanningFill = Brush.Parse("#21B2A1D7");

    private Node? NoteOwner(GraphNote note) => note.Kind == "comment" && note.Members.Length > 0
        ? Nodes.FirstOrDefault(node => node.NodeId == note.Members[0]) : null;

    internal bool ShowAnnotations { get; set; } = true;
    internal void SetAnnotationVisibility(bool visible)
    {
        if (!visible)
        {
            EndNoteEdit(commitChanges: true);
            _selectedNote = null;
        }
        ShowAnnotations = visible;
        RebuildChildren();
    }
    private GraphNote? _dragGroup;
    private Point _groupDragStart;
    private Node[] _groupDragMembers = [];
    private Vector _groupDragOffset;
    private bool _editingDescription;
    private static double DisplayNoteHeight(GraphNote note) => note.Collapsed ? Math.Min(note.Height, 48) : note.Height;

    private MenuItem AnnotationAction(string title, Action action)
    {
        var item = new MenuItem { Header = title };
        item.Click += (_, _) => { CloseContextMenu(); action(); };
        return item;
    }

    private void ChangeAnnotation(Action change)
    {
        BeginRegionEdit();
        change();
        NotifyGraphChanged();
        RebuildChildren();
    }

    private Edge? NoteEdge(GraphNote note)
    {
        if (note.Transition is not { } key)
            return null;
        var matches = Edges.Where(edge => TransitionKey(edge) == key).Take(2).ToArray();
        if (matches.Length == 0)
            matches = Edges.Where(edge => (TransitionKey(edge) with { TransitionId = null }) ==
                (key with { TransitionId = null })).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private Point? NoteAnchor(GraphNote note)
    {
        if (NoteOwner(note) is { } node)
            return node.Position;
        if (note.RegionId is { } regionId && Regions.Find(region => region.SectionId == regionId && !region.Hidden) is { } region)
            return DisplayRegionBounds(region).TopRight;
        if (NoteEdge(note) is { } edge)
            return _drawnEdges.TryGetValue(edge, out var route) ? route[route.Length / 2] :
                new Point((edge.Start.X + edge.End.X) / 2, (edge.Start.Y + edge.End.Y) / 2);
        return null;
    }

    private bool IsPlanningNoteShown(GraphNote note) => ShowAnnotations &&
        (!_activeGroupId.HasValue || note.ParentGroupId == _activeGroupId) &&
        (NoteOwner(note) is not { } owner || _shownNodes.Contains(owner));

    private Point GetNoteCenter(GraphNote note) => (NoteAnchor(note) ??
        (note.Kind == "comment" ? new Point(note.FallbackX, note.FallbackY) : default)) + new Vector(note.X, note.Y);

    private string NoteHeading(GraphNote note) => note.Kind != "comment" ? "" :
        NoteOwner(note) is { } owner ? $"{owner.Title}\n" :
        NoteAnchor(note) is null ? "Цель отсутствует\n" : "Комментарий\n";

    private GraphNote CaptureNote(GraphNote note)
    {
        var copy = note.Copy();
        if (NoteAnchor(note) is { } anchor)
            (copy.FallbackX, copy.FallbackY) = (anchor.X, anchor.Y);
        return copy;
    }

    internal void PreserveTransitionComments(GraphViewState layout, Func<GraphTransitionKey, bool> remove)
    {
        foreach (var comment in layout.TransitionComments.Where(comment => remove(comment.Key)).ToArray())
        {
            var note = new GraphNote { Kind = "comment", Text = comment.Text, Transition = comment.Key, X = 145 };
            var anchor = NoteAnchor(note) ?? WorldViewport.Center;
            (note.FallbackX, note.FallbackY) = (anchor.X, anchor.Y);
            layout.Notes.Add(note);
            layout.TransitionComments.Remove(comment);
        }
    }

    private void AddAttachedNote(Guid? region, GraphTransitionKey? edge, Point fallback)
    {
        BeginRegionEdit("Добавить комментарий");
        var note = new GraphNote { Kind = "comment", RegionId = region, Transition = edge,
            FallbackX = fallback.X, FallbackY = fallback.Y, X = 145, Text = "", ParentGroupId = _activeGroupId };
        Notes.Add(note);
        NotifyGraphChanged();
        BeginNoteEdit(note);
    }

    private void DragPlanningGroup(Point point)
    {
        _groupDragOffset = point - _groupDragStart;
        if (_groupDragMembers.Any(IsFixedForArrangement))
        {
            SetGeometryPreview(null, "В группе есть закреплённые узлы.");
            return;
        }
        var cards = _groupDragMembers.ToDictionary(node => node, node => StoryGeometry.Move(node.Bounds, _groupDragOffset));
        var plan = PlanExactCardPlacement(cards, out var error);
        SetGeometryPreview(plan, error);
    }

    private void FinishPlanningGroup()
    {
        var group = _dragGroup!;
        _dragGroup = null;
        if (_geometryPreview is { } plan)
        {
            BeginRegionEdit("Переместить логическую группу");
            var groupIds = ChapterContents(group).Select(item => item.GroupId).ToHashSet();
            foreach (var note in Notes.Where(note => groupIds.Contains(note.GroupId) ||
                note.Kind != "comment" && note.ParentGroupId is { } parent && groupIds.Contains(parent)))
                (note.X, note.Y) = (note.X + _groupDragOffset.X, note.Y + _groupDragOffset.Y);
            CommitGeometry(plan, null);
        }
        else if (_geometryError is { } error)
            GeometryRejected?.Invoke(error);
        ClearGeometryPreview();
        RebuildChildren();
    }

    private MenuItem BuildNoteColorMenu(GraphNote note)
    {
        var menu = new MenuItem { Header = "Цвет заметки" };
        foreach (var (name, color) in new[] { ("Жёлтый", "#F3D36B"), ("Голубой", "#A9D6EC"), ("Розовый", "#EEC0CF"), ("Зелёный", "#BCE4AF") })
        {
            var option = new MenuItem { Header = name };
            option.Click += (_, _) =>
            {
                CloseContextMenu();
                BeginRegionEdit();
                note.Color = color;
                RebuildChildren();
                NotifyGraphChanged();
            };
            menu.Items.Add(option);
        }
        return menu;
    }

    private MenuItem BuildNoteSizeMenu(GraphNote note)
    {
        var menu = new MenuItem { Header = "Размер заметки" };
        foreach (var (name, width, height) in new[] { ("Малый", 180, 90), ("Обычный", 240, 120), ("Большой", 360, 240) })
        {
            var option = new MenuItem { Header = name };
            option.Click += (_, _) =>
            {
                CloseContextMenu();
                BeginRegionEdit();
                (note.Width, note.Height) = (width, height);
                RebuildChildren();
                NotifyGraphChanged();
            };
            menu.Items.Add(option);
        }
        return menu;
    }

    public void CreateDraftNote() => AddNewNote(WorldViewport.Center, "draft");

    public bool GroupSelectedNodes() => CreatePlanningChapter("Сюжетная группа") is not null;

    public GraphNote? CreatePlanningChapter(string name, bool allowEmpty = false)
    {
        var ids = _selectedNodes.Where(node => !IsDerivedNode(node)).Select(node => node.NodeId).ToArray();
        if (string.IsNullOrWhiteSpace(name) || !allowEmpty && ids.Length < 2)
            return null;
        BeginRegionEdit("Создать логическую группу");
        var topLeft = WorldViewport.Center;
        var group = new GraphNote { Kind = "group", Text = name.Trim(), Members = ids, ParentGroupId = _activeGroupId,
            X = topLeft.X, Y = topLeft.Y };
        Notes.Add(group);
        NotifyGraphChanged();
        RebuildChildren();
        return group;
    }

    private HashSet<Guid> ChapterMembers(GraphNote root) =>
        ChapterContents(root).SelectMany(group => group.Members).ToHashSet();

    private IEnumerable<GraphNote> ChapterContents(GraphNote root)
    {
        var groups = Notes.Where(note => note.Kind == "group").ToLookup(note => note.ParentGroupId);
        var visited = new HashSet<Guid>();
        var pending = new Stack<GraphNote>();
        pending.Push(root);
        while (pending.TryPop(out var group))
        {
            if (!visited.Add(group.GroupId))
                continue;
            yield return group;
            foreach (var child in groups[group.GroupId])
                pending.Push(child);
        }
    }

    private void AddToCurrentChapter(IEnumerable<Node> nodes)
    {
        if (ActiveChapter is { } chapter)
            chapter.Members = chapter.Members.Union(nodes.Select(node => node.NodeId)).ToArray();
    }

    private bool AddSelectionToChapter(Guid chapterId, IEnumerable<Node> selection)
    {
        if (FindChapter(chapterId) is not { } group)
            return false;
        var added = group.Members.Union(selection.Where(node => !IsDerivedNode(node)).Select(node => node.NodeId)).ToArray();
        if (added.Length == group.Members.Length)
            return false;
        BeginRegionEdit();
        group.Members = added;
        NotifyGraphChanged();
        RebuildChildren();
        return true;
    }

    public bool RemoveSelectionFromChapter()
    {
        if (ActiveChapter is not { } group)
            return false;
        var ids = _selectedNodes.Select(node => node.NodeId).ToHashSet();
        var affected = ChapterContents(group).Where(chapter => chapter.Members.Any(ids.Contains)).ToArray();
        if (affected.Length == 0)
            return false;
        BeginRegionEdit();
        foreach (var chapter in affected)
            chapter.Members = chapter.Members.Where(id => !ids.Contains(id)).ToArray();
        ApplyIsolation();
        NotifyGraphChanged();
        return true;
    }

    private MenuItem BuildChapterMembershipMenu(IReadOnlyCollection<Node> nodes)
    {
        var menu = new MenuItem { Header = "Добавить в главу" };
        foreach (var chapter in Notes.Where(note => note.Kind == "group").OrderBy(note => note.Text, StringComparer.OrdinalIgnoreCase))
        {
            var item = new MenuItem { Header = chapter.Text, IsEnabled = nodes.Any(node => !chapter.Members.Contains(node.NodeId)) };
            item.Click += (_, _) =>
            {
                CloseContextMenu();
                AddSelectionToChapter(chapter.GroupId, nodes);
            };
            menu.Items.Add(item);
        }
        menu.IsEnabled = menu.Items.Count > 0;
        return menu;
    }

    public bool RenamePlanningChapter(Guid id, string name)
    {
        if (FindChapter(id) is not { } chapter || string.IsNullOrWhiteSpace(name) || chapter.Text == name.Trim())
            return false;
        BeginRegionEdit("Переименовать логическую группу");
        chapter.Text = name.Trim();
        RebuildChildren();
        NotifyGraphChanged();
        return true;
    }

    public bool DeletePlanningChapter(Guid id)
    {
        if (FindChapter(id) is not { } chapter || chapter.ParentGroupId != _activeGroupId)
            return false;
        BeginRegionEdit("Удалить логическую группу");
        RemovePlanningNote(chapter);
        RebuildChildren();
        NotifyGraphChanged();
        return true;
    }

    private void RemovePlanningNote(GraphNote note)
    {
        if (note.Kind == "group")
            foreach (var child in Notes.Where(item => item.ParentGroupId == note.GroupId))
                child.ParentGroupId = note.ParentGroupId;
        Notes.Remove(note);
    }

    private void DrawPlanningGroups()
    {
        if (!ShowAnnotations || !Notes.Any(note => note.Kind == "group"))
            return;
        var index = _shownNodes.ToLookup(node => node.NodeId);
        var titleRows = new Dictionary<Point, int>();
        foreach (var group in CurrentChapters)
        {
            var members = ChapterMembers(group).SelectMany(id => index[id]).Select(GetNodeRect).ToArray();
            var contents = members.Length == 0 ? new Rect(group.X, group.Y, group.Width, group.Height) :
                members.Aggregate((a, b) => a.Union(b)).Inflate(12);
            var bounds = new Rect(contents.Position, new Size(Math.Max(contents.Width, group.Width),
                group.Collapsed ? 0 : Math.Max(contents.Height, group.Height)));
            if (!bounds.Inflate(20 / _viewportScale).Intersects(WorldViewport))
                continue;
            var position = ToScreen(bounds.TopLeft);
            var titleRow = titleRows.GetValueOrDefault(position) + 1;
            titleRows[position] = titleRow;
            var titleTop = position.Y - 19 * titleRow;
            var frame = new Rectangle
            {
                Width = bounds.Width * _viewportScale,
                Height = bounds.Height * _viewportScale + 19,
                Fill = Color.TryParse(group.Color ?? "", out var color) ? new SolidColorBrush(color, .14) : PlanningFill,
                Stroke = Color.TryParse(group.Color ?? "", out color) ? new SolidColorBrush(color) : PlanningOutline, StrokeThickness = 1,
                IsHitTestVisible = false
            };
            SetLeft(frame, position.X);
            SetTop(frame, position.Y - 19);
            Children.Add(frame);
            var title = new TextBlock { Text = group.Collapsed ? $"{group.Text} · {members.Length}" : group.Text,
                Foreground = PlanningOutline, IsHitTestVisible = true,
                FontWeight = group.Emphasized ? FontWeight.Bold : FontWeight.Normal };
            ToolTip.SetTip(title, string.IsNullOrWhiteSpace(group.Description) ? "Перетащите заголовок, чтобы переместить группу" : group.Description);
            title.ContextRequested += (_, e) =>
            {
                ShowNoteContextMenu(group);
                e.Handled = true;
            };
            title.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(title).Properties.IsLeftButtonPressed)
                    return;
                if (e.ClickCount >= 2)
                    ChangeAnnotation(() => group.Collapsed = !group.Collapsed);
                else if (_gesturePointer is null)
                {
                    Focus();
                    _selectedNote = group;
                    _dragGroup = group;
                    _groupDragStart = ToWorld(e.GetPosition(this));
                    _groupDragMembers = WithSectionChildren(FindChapterCards(group));
                    TrackPointer(e.Pointer, MouseButton.Left, e.GetPosition(this));
                }
                e.Handled = true;
            };
            SetLeft(title, position.X + 6);
            SetTop(title, titleTop);
            Children.Add(title);
            if (_editingNote == group)
            {
                ShowNoteEditor(group, position.X, titleTop, bounds.Width * _viewportScale,
                    _editingDescription ? 120 : 40, Math.Max(1, _viewportScale));
            }
        }
    }
}
