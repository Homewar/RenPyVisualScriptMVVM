using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia.Input;
using Avalonia.Threading;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;

public partial class GraphCanvas
{
    private Point? _marqueeStart;
    private Point _marqueeEnd;
    private enum SelectionMode { Replace, Add, Toggle }
    private SelectionMode _marqueeMode;
    private IPointer? _gesturePointer;
    internal event Action? PointerInteractionEnded;
    private MouseButton _gestureButton;
    private Point _gestureOrigin;
    private Point _pointerScreen;
    private bool _spaceHeld;
    private bool _autoPanRemembered;
    private bool _gestureMoved;
    private Point? _pendingWorldCenter;
    private const double DragThreshold = 4;
    private const double AutoPanMargin = 48;
    private const double AutoPanSpeed = 720;
    private readonly DispatcherTimer _autoPanTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private static readonly IBrush MarqueeFill = Brush.Parse("#3378ADEC");
    private static readonly IBrush MarqueeOutline = Brush.Parse("#78ADEC");
    private readonly Stack<(Point Offset, double Scale)> _cameraHistory = new();

    public List<GraphWalkScenario> WalkScenarios { get; } = new();
    public List<GraphBookmark> Bookmarks { get; } = new();
    public bool ShowMinimap { get; set; } = true;

    private static SelectionMode GetSelectionMode(KeyModifiers keys) =>
        keys.HasFlag(KeyModifiers.Control) ? SelectionMode.Toggle :
        keys.HasFlag(KeyModifiers.Shift) ? SelectionMode.Add : SelectionMode.Replace;

    private void TrackPointer(IPointer pointer, MouseButton button, Point screen)
    {
        _gesturePointer = pointer;
        _gestureButton = button;
        _gestureOrigin = _pointerScreen = screen;
        _autoPanRemembered = false;
        _gestureMoved = false;
        pointer.Capture(this);
    }

    private void StopTrackingPointer()
    {
        var pointer = _gesturePointer;
        _gesturePointer = null;
        _autoPanTimer.Stop();
        if (pointer?.Captured == this)
            pointer.Capture(null);
        if (pointer is not null)
            PointerInteractionEnded?.Invoke();
    }

    private void OnPanPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_gesturePointer is not null || _renamingNode is not null || _editingNote is not null)
            return;
        var kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
        if (kind != PointerUpdateKind.MiddleButtonPressed &&
            (kind != PointerUpdateKind.LeftButtonPressed || !_spaceHeld))
            return;
        Focus();
        RememberCamera();
        _isPanning = true;
        _panStartPoint = e.GetPosition(this);
        _panStartOffset = _viewportOffset;
        TrackPointer(e.Pointer, kind == PointerUpdateKind.MiddleButtonPressed ? MouseButton.Middle : MouseButton.Left, _panStartPoint);
        e.Handled = true;
    }

    private bool ApplyPointerDrag(Point screen)
    {
        var world = ToWorld(screen);
        if (_wirePort is not null)
            UpdateTempLine(screen);
        else if (_sectionDrawStart is not null)
            UpdateSectionDrawing(world);
        else if (_marqueeStart is not null)
        {
            _marqueeEnd = world;
            RenderFrame();
        }
        else if (_routeDrag is not null)
            UpdateManualRouteDrag(world);
        else if (_dragGroup is not null)
            DragPlanningGroup(world);
        else if (_dragRegion is not null)
            UpdateRegionDrag(world);
        else if (_draggingNode is not null)
            PreviewNodeDrag(world);
        else if (_draggingNote is not null)
        {
            _preDrag ??= CaptureRegionState();
            DragNote(world);
        }
        else
            return false;
        return true;
    }

    private Vector GetAutoPanDelta()
    {
        static double Axis(double coordinate, double length)
        {
            var margin = Math.Min(AutoPanMargin, length / 3);
            if (margin <= 0)
                return 0;
            if (coordinate < margin)
                return Math.Min(1, (margin - coordinate) / margin);
            return -Math.Clamp((coordinate - (length - margin)) / margin, 0, 1);
        }
        return new Vector(Axis(_pointerScreen.X, Bounds.Width), Axis(_pointerScreen.Y, Bounds.Height)) *
            (AutoPanSpeed * _autoPanTimer.Interval.TotalSeconds);
    }

    private void AutoPan()
    {
        var delta = GetAutoPanDelta();
        if (_gesturePointer is null || _isPanning || delta == default)
        {
            _autoPanTimer.Stop();
            return;
        }
        if (!_autoPanRemembered)
        {
            RememberCamera();
            _autoPanRemembered = true;
        }
        _viewportOffset += delta;
        ApplyPointerDrag(_pointerScreen);
    }

    private void CancelPointerInteraction()
    {
        if (_gesturePointer is null)
            return;
        if (_wirePort is not null)
            CancelLineDrawing();
        if (_sectionDrawStart is not null)
            FinishSectionDrawing(accept: false);
        _marqueeStart = null;
        _routeDrag = null;
        _dragGroup = null;
        if (_draggingNote is { } note)
            (note.X, note.Y) = (_noteStart.X, _noteStart.Y);
        _draggingNote = null;
        _isPanning = false;
        StopTrackingPointer();
        CancelFileDrag();
        if (_isViewportNavigating)
            ScheduleViewportNavigationEnd();
    }

    public GraphBookmark CaptureBookmark(string name)
    {
        var world = ToWorld(new Point(Bounds.Width / 2, Bounds.Height / 2));
        return new GraphBookmark(name, world.X, world.Y, _viewportScale);
    }

    public void FocusBookmark(GraphBookmark bookmark)
    {
        RememberCamera();
        ApplyViewport(Bounds.Width / 2 - bookmark.X * bookmark.Scale,
            Bounds.Height / 2 - bookmark.Y * bookmark.Scale, bookmark.Scale);
    }

    internal void CenterCamera(Point world, bool remember)
    {
        if (remember)
            RememberCamera();
        _viewportOffset = new Point(Bounds.Width / 2 - world.X * _viewportScale,
            Bounds.Height / 2 - world.Y * _viewportScale);
        BeginViewportNavigation();
        RequestViewportRebuild();
        ScheduleViewportNavigationEnd();
    }

    internal void StoreCamera(GraphViewState state)
    {
        var world = _pendingWorldCenter ?? WorldViewport.Center;
        (state.ViewportCenterX, state.ViewportCenterY) = (world.X, world.Y);
        (state.ViewportOffsetX, state.ViewportOffsetY, state.ViewportScale) = (_viewportOffset.X, _viewportOffset.Y, _viewportScale);
        state.HasViewport = true;
        state.ShowGrid = ShowGrid;
        state.SnapToGrid = SnapToGrid;
        state.SnapToItems = SnapToItems;
        state.ShowSmartGuides = ShowSmartGuides;
        state.ShowAnnotations = ShowAnnotations;
        state.ShowMinimap = ShowMinimap;
        state.ZoomThresholds = ZoomThresholds;
    }

    internal void RestoreCamera(GraphViewState state)
    {
        if (state.ViewportCenterX is { } x && state.ViewportCenterY is { } y && double.IsFinite(x) && double.IsFinite(y))
        {
            if (Bounds.Width > 0 && Bounds.Height > 0)
            {
                var scale = ClampZoom(state.ViewportScale);
                ApplyViewport(Bounds.Width / 2 - x * scale, Bounds.Height / 2 - y * scale, scale);
                return;
            }
            ApplyViewport(state.ViewportOffsetX, state.ViewportOffsetY, state.ViewportScale);
            _pendingWorldCenter = new Point(x, y);
            return;
        }
        ApplyViewport(state.ViewportOffsetX, state.ViewportOffsetY, state.ViewportScale);
    }

    private void ApplyPendingWorldCenter()
    {
        if (_pendingWorldCenter is not { } center || Bounds.Width <= 0 || Bounds.Height <= 0)
            return;
        _pendingWorldCenter = null;
        _viewportOffset = new Point(Bounds.Width / 2 - center.X * _viewportScale,
            Bounds.Height / 2 - center.Y * _viewportScale);
    }

    public void FitGraph()
    {
        RefreshStoryVisibility();
        var boxes = _shownNodes.Select(GetNodeRect).Concat(VisibleRegionBounds())
            .Concat(Notes.Where(note => note.Kind != "group" && IsPlanningNoteShown(note)).Select(GetNoteRect))
            .Concat(_drawnEdges.Values.Where(path => path.Length >= 2).Select(EdgeBounds));
        FitBounds(boxes, remember: true);
    }

    private bool FocusSelection()
    {
        IEnumerable<Rect> bounds = _selectedNodes.Where(_shownNodes.Contains).Select(GetNodeRect);
        if (_selectedNote is { } note && IsPlanningNoteShown(note))
            bounds = bounds.Append(GetNoteRect(note));
        if (_selectedEdge is { } edge && _drawnEdges.TryGetValue(edge, out var route) && route.Length >= 2)
            bounds = bounds.Append(EdgeBounds(route));
        return FitBounds(bounds, remember: true);
    }

    internal IEnumerable<Rect> VisibleRegionBounds() =>
        ShowFileFrames ? Regions.Where(IsStoryRegionShown).Select(DisplayRegionBounds) : [];

    private bool FitBounds(IEnumerable<Rect> boxes, bool remember)
    {
        using var items = boxes.GetEnumerator();
        if (!items.MoveNext())
            return false;
        var bounds = items.Current;
        while (items.MoveNext())
            bounds = bounds.Union(items.Current);
        if (remember)
            RememberCamera();
        var scale = Math.Clamp(Math.Min(Bounds.Width / (bounds.Width + 200),
            Bounds.Height / (bounds.Height + 150)), MinimumZoom, 1);
        ApplyViewport(Bounds.Width / 2 - bounds.Center.X * scale, Bounds.Height / 2 - bounds.Center.Y * scale, scale);
        return true;
    }

    public void ClearCameraHistory() => _cameraHistory.Clear();

    private void RememberCamera()
    {
        var current = (_viewportOffset, _viewportScale);
        if (!_cameraHistory.TryPeek(out var previous) || previous != current)
            _cameraHistory.Push(current);
    }

    public bool CameraBack()
    {
        if (!_cameraHistory.TryPop(out var previous))
            return false;
        ApplyViewport(previous.Offset.X, previous.Offset.Y, previous.Scale);
        return true;
    }

    private void DrawMarquee()
    {
        if (_marqueeStart is not { } start)
            return;
        var bounds = new Rect(ToScreen(start), ToScreen(_marqueeEnd)).Normalize();
        var outline = new Rectangle
        {
            Width = bounds.Width, Height = bounds.Height, Fill = MarqueeFill,
            Stroke = MarqueeOutline, StrokeThickness = 1, IsHitTestVisible = false
        };
        SetLeft(outline, bounds.X);
        SetTop(outline, bounds.Y);
        Children.Add(outline);
    }

    public void CancelMarquee()
    {
        if (_marqueeStart is null)
            return;
        CancelPointerInteraction();
    }

    private void FinishMarquee(Point start, Point end, SelectionMode mode)
    {
        var bounds = new Rect(start, end).Normalize();
        var nodes = _gestureMoved ? _shownNodes.Where(node => GetNodeRect(node).Intersects(bounds)) : [];
        SetNodeSelection(nodes, mode);
    }

    private void SetNodeSelection(IEnumerable<Node> nodes, SelectionMode mode)
    {
        if (mode == SelectionMode.Replace)
            _selectedNodes.Clear();
        foreach (var node in nodes)
            if (!_selectedNodes.Add(node) && mode == SelectionMode.Toggle)
                _selectedNodes.Remove(node);
        _selectedNode = _selectedNodes.LastOrDefault();
        _selectedNote = null;
        _selectedEdge = null;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        RebuildChildren();
    }
}
