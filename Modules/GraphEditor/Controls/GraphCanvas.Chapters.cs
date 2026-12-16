using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;

public partial class GraphCanvas
{
    private sealed record ChapterFrame(Guid? Chapter, Guid? Document, HashSet<Guid>? Isolated,
        Guid[] Selected, Guid? Primary, Point Offset, double Scale);

    private readonly Stack<ChapterFrame> _chapterFrames = new();
    private Guid? _activeGroupId;

    public event EventHandler? ChapterScopeChanged;

    public GraphNote? ActiveChapter => _activeGroupId.HasValue ? FindChapter(_activeGroupId.Value) : null;

    public IEnumerable<GraphNote> CurrentChapters => Notes.Where(note => note.Kind == "group" && note.ParentGroupId == _activeGroupId);

    public IEnumerable<GraphNote> ChapterPath => _chapterFrames.Reverse().Select(frame => frame.Chapter)
        .Append(_activeGroupId).OfType<Guid>().Select(FindChapter).OfType<GraphNote>();

    private GraphNote? FindChapter(Guid id) => Notes.FirstOrDefault(note => note.Kind == "group" && note.GroupId == id);

    public bool EnterChapter(Guid id)
    {
        if (FindChapter(id) is not { } group || group.ParentGroupId != _activeGroupId)
            return false;
        _chapterFrames.Push(new ChapterFrame(_activeGroupId, _isolatedDocument, _isolatedNodes?.ToHashSet(),
            _selectedNodes.Select(node => node.NodeId).ToArray(), _selectedNode?.NodeId, _viewportOffset, _viewportScale));
        _activeGroupId = group.GroupId;
        _isolatedDocument = null;
        _isolatedNodes = null;
        ApplyIsolation();
        FitNodes();
        ChapterScopeChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void FocusChapterOverview()
    {
        if (ActiveChapter is null)
            return;
        ClearNodeSelection();
        FitNodes();
    }

    public bool LeaveChapter() => _chapterFrames.TryPeek(out var frame) && ReturnToChapter(frame.Chapter);

    public bool ReturnToChapter(Guid? id)
    {
        if (_activeGroupId == id || !_chapterFrames.Any(frame => frame.Chapter == id))
            return false;
        ChapterFrame previous;
        do
        {
            previous = _chapterFrames.Pop();
        } while (previous.Chapter != id);

        CloseContextMenu();
        _activeGroupId = previous.Chapter;
        _isolatedDocument = previous.Document;
        _isolatedNodes = previous.Isolated;
        RefreshStoryVisibility();
        RestoreChapterSelection(previous.Selected, previous.Primary);
        ApplyViewport(previous.Offset.X, previous.Offset.Y, previous.Scale);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        ChapterScopeChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    internal ChapterNavigationState? CaptureChapterNavigation() => _activeGroupId is { } active
        ? new ChapterNavigationState(active, _chapterFrames.Reverse().Select(frame =>
            new ChapterViewFrame(frame.Chapter, frame.Document, frame.Isolated?.ToArray(), frame.Selected,
                frame.Primary, frame.Offset.X, frame.Offset.Y, frame.Scale)).ToArray(),
            _selectedNodes.Select(node => node.NodeId).ToArray(), _selectedNode?.NodeId)
        : null;

    public bool LoadChapterNavigation(ChapterNavigationState? state)
    {
        if (state?.Ancestors is not { Length: > 0 } saved || FindChapter(state.Active) is not { } target ||
            saved[0]?.Chapter is not null || saved.Any(frame => frame is null || !double.IsFinite(frame.OffsetX) ||
                !double.IsFinite(frame.OffsetY) || frame.Scale is < MinimumZoom or > 3 || !double.IsFinite(frame.Scale)))
            return false;

        Guid? parent = null;
        var seen = new HashSet<Guid>();
        foreach (var frame in saved.Skip(1))
        {
            if (frame.Chapter is not { } id || FindChapter(id) is not { } chapter ||
                chapter.ParentGroupId != parent || !seen.Add(id))
                return false;
            parent = id;
        }
        if (target.ParentGroupId != parent || !seen.Add(state.Active))
            return false;

        _chapterFrames.Clear();
        foreach (var frame in saved)
            _chapterFrames.Push(new ChapterFrame(frame.Chapter, frame.Document, frame.Isolated?.ToHashSet(),
                frame.Selected ?? [], frame.Primary, new Point(frame.OffsetX, frame.OffsetY), frame.Scale));
        _activeGroupId = state.Active;
        _isolatedDocument = null;
        _isolatedNodes = null;
        RefreshStoryVisibility();
        RestoreChapterSelection(state.Selected ?? [], state.Primary);
        RebuildChildren();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        ChapterScopeChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private void RestoreChapterSelection(IEnumerable<Guid> ids, Guid? primary)
    {
        var selected = ids.ToHashSet();
        _selectedNodes.Clear();
        _selectedNodes.UnionWith(_shownNodes.Where(node => selected.Contains(node.NodeId)));
        _selectedNode = _selectedNodes.FirstOrDefault(node => node.NodeId == primary) ?? _selectedNodes.FirstOrDefault();
        _selectedEdge = null;
        _selectedNote = null;
    }

    private void ClearChapterScope()
    {
        _chapterFrames.Clear();
        _activeGroupId = null;
    }
}
