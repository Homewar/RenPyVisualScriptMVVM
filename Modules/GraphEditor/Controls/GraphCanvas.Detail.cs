using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;

public partial class GraphCanvas
{
    private enum CardDetail { Silhouette, NamesAndPorts, Simplified, Full }
    private static readonly GraphZoomThresholds DefaultZoomThresholds = new();
    private GraphZoomThresholds _zoomThresholds = DefaultZoomThresholds;
    public GraphZoomThresholds ZoomThresholds
    {
        get => _zoomThresholds;
        set
        {
            var thresholds = value is { IsValid: true } ? value : DefaultZoomThresholds;
            if (thresholds == _zoomThresholds)
                return;
            _zoomThresholds = thresholds;
            RenderFrame();
        }
    }

    private CardDetail Detail => _viewportScale >= ZoomThresholds.Full ? CardDetail.Full :
        _viewportScale >= ZoomThresholds.Simplified ? CardDetail.Simplified :
        _viewportScale >= ZoomThresholds.NamesAndPorts ? CardDetail.NamesAndPorts : CardDetail.Silhouette;
    private static readonly IBrush CompactScene = Brush.Parse("#56697F");
    private static readonly IBrush CompactMenu = Brush.Parse("#BB8A55");
    private static readonly IBrush CompactScreen = Brush.Parse("#5E97BE");
    private static readonly IBrush CompactPython = Brush.Parse("#817196");
    private static readonly IBrush CompactTechnical = Brush.Parse("#55565D");
    private static readonly IBrush CardDetailSurface = Brush.Parse("#CF252A32");

    private CompactCardLayer? _compactCardLayer;
    private CompactEdgeLayer? _compactEdgeLayer;
    private readonly ConditionalWeakTable<Point[], RouteExtent> _routeExtents = new();
    private sealed record RouteExtent(Rect Rect);

    private Rect EdgeBounds(Point[] points)
    {
        return _routeExtents.GetValue(points, route =>
        {
            var left = route[0].X;
            var right = left;
            var top = route[0].Y;
            var bottom = top;
            foreach (var point in route)
            {
                left = Math.Min(left, point.X);
                right = Math.Max(right, point.X);
                top = Math.Min(top, point.Y);
                bottom = Math.Max(bottom, point.Y);
            }
            return new RouteExtent(new Rect(left, top, right - left, bottom - top));
        }).Rect;
    }

    private bool IsRouteVisible(Point[] route, Rect viewport)
    {
        if (route.Length < 2 || !EdgeBounds(route).Inflate(1).Intersects(viewport))
            return false;
        // Routes are orthogonal. Segment bounds avoid culling a line whose two endpoints are off-screen.
        for (var index = 1; index < route.Length; index++)
            if (new Rect(route[index - 1], route[index]).Normalize().Inflate(1).Intersects(viewport))
                return true;
        return false;
    }

    private bool IsCardDimmed(Node node) => !_selectedNodes.Contains(node) &&
        (_analysisNodes is not null ? !IsAnalysisMatch(node) : IsRouteHighlightActive && !IsNodeInHighlightedRoute(node));

    private void DrawCompactCards()
    {
        _compactCardLayer ??= new CompactCardLayer(this) { IsHitTestVisible = false };
        _compactCardLayer.Width = Bounds.Width;
        _compactCardLayer.Height = Bounds.Height;
        _compactCardLayer.InvalidateVisual();
        Children.Add(_compactCardLayer);

        if (_selectedNode is not { } selected || !_shownNodes.Contains(selected) || !IsNodeVisible(selected))
            return;
        var center = ToScreen(selected.Position);
        var label = new TextBlock
        {
            Text = selected.Title, FontSize = 11, Foreground = Brushes.White,
            Background = CardDetailSurface, Padding = new Thickness(4, 1),
            TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 240, IsHitTestVisible = false
        };
        SetLeft(label, center.X - selected.Size.Width * _viewportScale / 2);
        SetTop(label, center.Y + selected.Size.Height * _viewportScale / 2 + 3);
        Children.Add(label);
    }

    private void DrawCompactEdges()
    {
        _compactEdgeLayer ??= new CompactEdgeLayer(this) { IsHitTestVisible = false };
        _compactEdgeLayer.Width = Bounds.Width;
        _compactEdgeLayer.Height = Bounds.Height;
        _compactEdgeLayer.InvalidateVisual();
        Children.Add(_compactEdgeLayer);
    }

    private sealed class CompactEdgeLayer(GraphCanvas canvas) : Control
    {
        private readonly Dictionary<(IBrush Brush, bool Dashed), Pen> _pens = new();
        private static readonly Pen Highlight = new(SelectedEdgeBrush, 1.8);
        private static readonly Pen Subtle = new(DimmedEdgeBrush, .75);

        public override void Render(DrawingContext context)
        {
            var viewport = canvas.WorldViewport.Inflate(4 / canvas._viewportScale);
            var focus = canvas._selectedNodes.Count > 0 || canvas._selectedEdge is not null || canvas.IsRouteHighlightActive;
            foreach (var (edge, path) in canvas._drawnEdges.OrderBy(pair => canvas.IsRouteSelected(pair.Key) ? 2 :
                         canvas._walkTrail.Contains(pair.Key) ? 1 : 0))
            {
                if (edge == canvas._routeDrag?.Edge || !canvas.IsRouteVisible(path, viewport))
                    continue;

                var onRoute = canvas.IsRouteHighlightActive && canvas.IsNodeInHighlightedRoute(edge.Start) &&
                    canvas.IsNodeInHighlightedRoute(edge.End);
                var highlighted = canvas.IsRouteSelected(edge) || canvas._walkTrail.Contains(edge);
                var dimmed = canvas._dimEdgesOutsideAnalysis ? canvas.IsEdgeOutsideAnalysis(edge) :
                    focus && !onRoute && !canvas.IsEdgeIncidentToSelection(edge);
                var conflict = canvas._routeCache.HasConflict(edge);
                var pen = highlighted ? Highlight : conflict ? Warning : dimmed ? Subtle : EdgePen(edge);
                var previous = canvas.ToScreen(path[0]);
                for (var index = 1; index < path.Length; index++)
                {
                    var current = canvas.ToScreen(path[index]);
                    if (highlighted && conflict)
                        context.DrawLine(WarningHalo, previous, current);
                    context.DrawLine(pen, previous, current);
                    previous = current;
                }

                if (highlighted || canvas._viewportScale >= .28)
                {
                    var before = canvas.ToScreen(path[^2]);
                    var delta = (Vector)(previous - before);
                    if (delta.Length > 0)
                    {
                        var direction = delta / delta.Length;
                        var side = new Vector(-direction.Y, direction.X) * 2;
                        context.DrawLine(pen, previous, previous - direction * 4 + side);
                        context.DrawLine(pen, previous, previous - direction * 4 - side);
                    }
                }
            }
        }

        private Pen EdgePen(Edge edge)
        {
            var key = (Brush: GetEdgeBrush(edge), Dashed: edge.DisplayLink?.TransferKind == "call" ||
                edge.DisplayLink?.ScreenName is not null || edge.DisplayLink?.Kind == "fallthrough");
            if (!_pens.TryGetValue(key, out var pen))
                _pens[key] = pen = new Pen(key.Brush, 1, key.Dashed ? DashStyle.Dash : null);
            return pen;
        }

        private static readonly Pen Warning = new(RouteWarning, 1.6, DashStyle.Dash);
        private static readonly Pen WarningHalo = new(RouteWarning, 3.8, DashStyle.Dash);
    }

    private sealed class CompactCardLayer(GraphCanvas canvas) : Control
    {
        private static readonly Pen Selection = new(NodeSelected, 1.5);

        public override void Render(DrawingContext context)
        {
            var viewport = new Rect(Bounds.Size).Inflate(4);
            foreach (var node in canvas._shownNodes)
            {
                var center = canvas.ToScreen(node.Position) + canvas.GeometryVisualOffset(node);
                var width = node.Size.Width * canvas._viewportScale;
                var height = node.Size.Height * canvas._viewportScale;
                var rect = new Rect(center.X - width / 2, center.Y - height / 2, width, height);
                if (!viewport.Intersects(rect))
                    continue;

                var fill = node.IsMenuConnector ? CompactMenu : node.IsScreenConnector ? CompactScreen
                    : node.IsPython ? CompactPython : IsTechnicalLabel(node) ? CompactTechnical : CompactScene;
                using var opacity = context.PushOpacity(canvas.IsCardDimmed(node) ? .28 : 1);
                var radius = Math.Min(3, height / 4);
                context.DrawRectangle(fill, canvas._selectedNodes.Contains(node) ? Selection : null, rect, radius, radius);
            }
        }
    }

}
