using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;

public partial class GraphCanvas
{
    private static readonly IBrush PlanningOutline = Brush.Parse("#B2A1D7");
    private static readonly IBrush PlanningFill = Brush.Parse("#21B2A1D7");

    private Node? NoteOwner(GraphNote note) => note.Kind == "comment" && note.Members.Length > 0
        ? Nodes.FirstOrDefault(node => node.NodeId == note.Members[0]) : null;

    private bool IsPlanningNoteShown(GraphNote note) => note.Kind == "comment"
        ? NoteOwner(note) is { } owner && _shownNodes.Contains(owner)
        : !_activeGroupId.HasValue || note.ParentGroupId == _activeGroupId;

    private Point GetNoteCenter(GraphNote note) => (NoteOwner(note)?.Position ?? default) + new Vector(note.X, note.Y);

    private string NoteHeading(GraphNote note) => NoteOwner(note) is { } owner ? $"{owner.Title}\n" : "";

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
        BeginRegionEdit();
        var group = new GraphNote { Kind = "group", Text = name.Trim(), Members = ids, ParentGroupId = _activeGroupId };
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
        BeginRegionEdit();
        chapter.Text = name.Trim();
        RebuildChildren();
        NotifyGraphChanged();
        return true;
    }

    public bool DeletePlanningChapter(Guid id)
    {
        if (FindChapter(id) is not { } chapter || chapter.ParentGroupId != _activeGroupId)
            return false;
        BeginRegionEdit();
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
        if (!Notes.Any(note => note.Kind == "group"))
            return;
        var index = _shownNodes.ToLookup(node => node.NodeId);
        foreach (var group in CurrentChapters)
        {
            var members = ChapterMembers(group).SelectMany(id => index[id]).Select(GetNodeRect).ToArray();
            if (members.Length == 0)
                continue;
            var bounds = members.Aggregate((a, b) => a.Union(b)).Inflate(12);
            if (!bounds.Inflate(20 / _viewportScale).Intersects(WorldViewport))
                continue;
            var position = ToScreen(bounds.TopLeft);
            var frame = new Rectangle
            {
                Width = bounds.Width * _viewportScale,
                Height = bounds.Height * _viewportScale + 19,
                Fill = PlanningFill, Stroke = PlanningOutline, StrokeThickness = 1,
                IsHitTestVisible = false
            };
            SetLeft(frame, position.X);
            SetTop(frame, position.Y - 19);
            Children.Add(frame);
            var title = new TextBlock { Text = group.Text, Foreground = PlanningOutline, IsHitTestVisible = true };
            ToolTip.SetTip(title, "Двойной щелчок открывает главу");
            title.PointerPressed += (_, e) =>
            {
                var buttons = e.GetCurrentPoint(title).Properties;
                if (buttons.IsRightButtonPressed)
                {
                    CloseContextMenu();
                    ShowNoteContextMenu(group);
                }
                else if (buttons.IsLeftButtonPressed)
                {
                    if (e.ClickCount >= 2)
                        EnterChapter(group.GroupId);
                }
                else
                {
                    return;
                }
                e.Handled = true;
            };
            SetLeft(title, position.X + 6);
            SetTop(title, position.Y - 19);
            Children.Add(title);
            if (_editingNote == group)
            {
                var editor = CreateNoteTextBox(group, position.X, position.Y - 19, 255, 75);
                _noteTextBox = editor;
                Children.Add(editor);
            }
        }
    }
}
