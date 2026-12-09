using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;

public partial class GraphCanvas
{
    internal event Action? OverviewChanged;
    internal Rect WorldViewport => new(ToWorld(new Point()), ToWorld(new Point(Bounds.Width, Bounds.Height)));
}

public sealed class GraphMinimap : Control
{
    public static readonly StyledProperty<GraphCanvas?> SourceProperty =
        AvaloniaProperty.Register<GraphMinimap, GraphCanvas?>(nameof(Source));
    private static readonly IBrush Surface = Brush.Parse("#D91D222A");
    private static readonly IBrush Card = Brush.Parse("#74869C");
    private static readonly IBrush Region = Brush.Parse("#334D7794");
    private static readonly Pen RegionBorder = new(Brush.Parse("#74658DA8"), 1);
    private static readonly IBrush ViewportFill = Brush.Parse("#2386C7FF");
    private static readonly Pen ViewportBorder = new(Brush.Parse("#86C7FF"), 1);
    private GraphCanvas? _observed;
    private Projection? _projection;
    private IPointer? _pointer;
    private Point _press;
    private Vector _grabOffset;
    private bool _cameraMoved;

    private sealed record Projection(Rect World, Point Origin, double Scale)
    {
        public Point ToWorld(Point point) => World.TopLeft + (point - Origin) / Scale;
        public Rect Project(Rect rect) => new(Origin.X + (rect.X - World.X) * Scale,
            Origin.Y + (rect.Y - World.Y) * Scale, Math.Max(1, rect.Width * Scale), Math.Max(1, rect.Height * Scale));
    }

    public GraphCanvas? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Observe(Source);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Observe(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SourceProperty && this.IsAttachedToVisualTree())
            Observe(Source);
        if (change.Property == IsVisibleProperty && !IsVisible)
            EndDrag();
    }

    private void Observe(GraphCanvas? canvas)
    {
        EndDrag();
        _projection = null;
        if (_observed != null)
            _observed.OverviewChanged -= InvalidateVisual;
        _observed = canvas;
        if (_observed != null)
            _observed.OverviewChanged += InvalidateVisual;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        context.DrawRectangle(Surface, null, bounds, 4, 4);
        if (Source is not { } canvas || Bounds.Width <= 12 || Bounds.Height <= 12)
            return;
        var cards = canvas.Nodes.Where(canvas.IsStoryNodeShown)
            .Select(node => node.Bounds).ToArray();
        var regions = canvas.VisibleRegionBounds().ToArray();
        if (cards.Length == 0 && regions.Length == 0)
        {
            _projection = null;
            return;
        }
        var viewport = canvas.WorldViewport;
        if (_pointer is null || _projection is null)
        {
            var world = cards.Concat(regions).Aggregate(viewport, (left, right) => left.Union(right));
            var scale = Math.Min((Bounds.Width - 12) / Math.Max(1, world.Width), (Bounds.Height - 12) / Math.Max(1, world.Height));
            _projection = new Projection(world, new Point((Bounds.Width - world.Width * scale) / 2,
                (Bounds.Height - world.Height * scale) / 2), scale);
        }
        using var clip = context.PushClip(bounds);
        foreach (var region in regions)
            context.DrawRectangle(Region, RegionBorder, _projection.Project(region));
        foreach (var card in cards)
            context.DrawRectangle(Card, null, _projection.Project(card));
        context.DrawRectangle(ViewportFill, ViewportBorder, _projection.Project(viewport));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_pointer is not null || _projection is not { } projection || Source is not { } canvas ||
            e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
            return;
        canvas.Focus();
        _press = e.GetPosition(this);
        _cameraMoved = false;
        var world = projection.ToWorld(_press);
        var inside = projection.Project(canvas.WorldViewport).Contains(_press);
        _grabOffset = inside ? world - canvas.WorldViewport.Center : default;
        _pointer = e.Pointer;
        _pointer.Capture(this);
        if (!inside)
            MoveCamera(_press);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_pointer != e.Pointer)
            return;
        var position = e.GetPosition(this);
        if (_cameraMoved || ((Vector)(position - _press)).Length >= 3)
            MoveCamera(position);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_pointer != e.Pointer || e.InitialPressMouseButton != MouseButton.Left)
            return;
        if (!_cameraMoved)
            _grabOffset = default;
        MoveCamera(e.GetPosition(this));
        EndDrag();
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_pointer == e.Pointer)
            EndDrag();
    }

    private void MoveCamera(Point point)
    {
        if (_projection is not { } projection || Source is not { } canvas)
            return;
        canvas.CenterCamera(projection.ToWorld(point) - _grabOffset, remember: !_cameraMoved);
        _cameraMoved = true;
    }

    private void EndDrag()
    {
        var pointer = _pointer;
        _pointer = null;
        if (pointer?.Captured == this)
            pointer.Capture(null);
        InvalidateVisual();
    }
}
