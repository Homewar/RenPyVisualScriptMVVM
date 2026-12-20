using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using RenPyVisualScriptMVVM.Modules.Editors.Services.Interfaces;
using RenPyVisualScriptMVVM.Modules.Editors.ViewModels;
using RenPyVisualScriptMVVM.Modules.Editors.Views;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using Splat;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Controls
{
    public partial class GraphCanvas : Canvas
    {
        public List<Node> Nodes { get; } = new();
        public List<Edge> Edges { get; } = new();
        public List<StoryRoute> Routes { get; } = new();
        public List<GraphNote> Notes { get; } = new();
        public event EventHandler? GraphChanged;
        public event EventHandler? SelectionChanged;

        private Node? _draggingNode;
        private Point _dragOffset;
        private GraphNote? _draggingNote;
        private Point _noteDragOffset;
        private Point _noteStart;
        private bool _isPanning;
        private Point _panStartPoint;
        private Point _panStartOffset;
        private Node? _lineStartNode => _wirePort?.Node;
        private Path? _tempLine;
        private Node? _selectedNode;
        private GraphNote? _selectedNote;
        private Node? _renamingNode;
        private TextBox? _renameTextBox;
        private TextBlock? _renameValidationTextBlock;
        private string _renameText = string.Empty;
        private string _renameValidationMessage = string.Empty;
        private GraphNote? _editingNote;
        private TextBox? _noteTextBox;
        private string _noteEditText = string.Empty;
        private Edge? _selectedEdge;
        private readonly HashSet<Node> _selectedNodes = new();
        private readonly HashSet<Node> _loopNodesWithEndBranch = new();
        private ContextMenu? _activeContextMenu;
        private Point _viewportOffset = new(0, 0);
        private const double MinimumZoom = .05;
        private double _viewportScale = 1.0;
        private Bitmap? _tipsBitmap;
        private GridBackdrop? _gridBackdrop;
        private Rect _viewportScreenRect;
        private Node? _primaryRootNode;
        private HashSet<Node> _reachableNodes = new();
        private HashSet<Node> _nodesWithSelfLoop = new();
        private HashSet<Node> _nodesWithOutgoingEdges = new();
        private bool _isViewportNavigating;
        private readonly DispatcherTimer _viewportNavigationTimer;
        private readonly DispatcherTimer _viewportRenderTimer;
        private bool _viewportRebuildPending;
        private string? _highlightedRouteName;
        private HashSet<string> _highlightedRouteNodeTitles = new(StringComparer.Ordinal);

        private readonly Dictionary<Edge, (ConnectorPosition start, ConnectorPosition end)> _edgeConnectorMap = new();
        private static readonly Regex ValidLabelRegex = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);
        public string? ActiveRouteName { get; set; }

        public Node? SelectedNode
        {
            get => _selectedNode;
            set
            {
                _selectedNode = value;
                _selectedNodes.Clear();
                if (value != null)
                {
                    _selectedNodes.Add(value);
                }
                if (value != null)
                {
                    _selectedNote = null;
                    _selectedEdge = null;
                }
                SelectionChanged?.Invoke(this, EventArgs.Empty);
                RebuildChildren();
            }
        }

        public Edge? SelectedEdge
        {
            get => _selectedEdge;
            set
            {
                _selectedEdge = value;
                _selectedRouteEdges.Clear();
                if (value != null)
                {
                    _selectedRouteEdges.Add(value);
                    _selectedNode = null;
                    _selectedNodes.Clear();
                    _selectedNote = null;
                }
                SelectionChanged?.Invoke(this, EventArgs.Empty);
                RebuildChildren();
            }
        }

        public GraphCanvas()
        {
            SizeChanged += (_, _) =>
            {
                ApplyPendingWorldCenter();
                RebuildChildren();
            };
            AddHandler(PointerPressedEvent, OnPanPressed, RoutingStrategies.Tunnel);
            PointerPressed += OnPointerPressed;
            ContextRequested += OnGraphContextRequested;
            PointerMoved += OnPointerMoved;
            PointerExited += (_, _) =>
            {
                _clipboardPointer = null;
                if (_dragRegion is null)
                    ClearRegionCursor();
            };
            PointerReleased += OnPointerReleased;
            PointerCaptureLost += (_, e) =>
            {
                if (e.Source == this && e.Pointer == _gesturePointer)
                    CancelPointerInteraction();
            };
            DetachedFromVisualTree += (_, _) =>
            {
                _viewportNavigationTimer?.Stop();
                _viewportRenderTimer?.Stop();
                StopGeometryAnimation();
                CancelPointerInteraction();
                CloseContextMenu();
                _spaceHeld = false;
                _isViewportNavigating = false;
            };
            PointerWheelChanged += OnPointerWheelChanged;
            Focusable = true;
            KeyDown += OnKeyDown;
            KeyUp += (_, e) =>
            {
                if (e.Key != Key.Space || !_spaceHeld)
                    return;
                _spaceHeld = false;
                e.Handled = true;
            };
            LostFocus += (_, _) => _spaceHeld = false;
            _autoPanTimer.Tick += (_, _) => AutoPan();
            _geometryTimer.Tick += (_, _) =>
            {
                if (System.Diagnostics.Stopwatch.GetElapsedTime(_geometryStarted).TotalMilliseconds >= GeometryAnimationMs)
                    StopGeometryAnimation();
                RenderFrame();
            };

            _viewportNavigationTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(120)
            };
            _viewportNavigationTimer.Tick += (_, _) =>
            {
                _viewportNavigationTimer.Stop();
                _isViewportNavigating = false;
                _viewportRebuildPending = false;
                RenderFrame();
            };

            _viewportRenderTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(16)
            };
            _viewportRenderTimer.Tick += (_, _) =>
            {
                if (!_viewportRebuildPending)
                {
                    if (!_isViewportNavigating)
                    {
                        _viewportRenderTimer.Stop();
                    }

                    return;
                }

                _viewportRebuildPending = false;
                RenderFrame();
            };
        }


        private void EnsureEdgeConnectorMappings()
        {
            foreach (var edge in Edges)
            {
                if (!_edgeConnectorMap.ContainsKey(edge))
                {
                    _edgeConnectorMap[edge] = (ConnectorPosition.Right, ConnectorPosition.Left);
                }
            }
        }

        public void RebuildChildren()
        {
            EnsureEdgeConnectorMappings();
            _portLayout = StoryPortLayout.Build(Nodes, Edges);
            RefreshStoryVisibility();
            RefreshRenderState();
            PrepareConnectionDisplay();
            RenderFrame();
        }

        private void RenderFrame()
        {
            _viewportScreenRect = new Rect(0, 0, Bounds.Width > 0 ? Bounds.Width : 1280,
                Bounds.Height > 0 ? Bounds.Height : 720);
            if (_renameTextBox is { } previousRename)
                previousRename.LostFocus -= OnRenameTextBoxLostFocus;
            if (_noteTextBox is { } editor && Children.Contains(editor))
            {
                // Keep the focused editor attached across canvas redraws, including its selection and IME.
                for (var i = Children.Count - 1; i >= 0; i--)
                    if (Children[i] != editor)
                        Children.RemoveAt(i);
            }
            else
                Children.Clear();
            if (ShowGrid)
            {
                _gridBackdrop ??= new GridBackdrop(this) { IsHitTestVisible = false };
                _gridBackdrop.Width = Bounds.Width;
                _gridBackdrop.Height = Bounds.Height;
                _gridBackdrop.InvalidateVisual();
                Children.Add(_gridBackdrop);
            }

            if (_shownNodes.Count == 0)
                DrawBackgroundImage();
            DrawRegions();
            DrawPlanningGroups();
            DrawUnresolvedRoutes();
            DrawEdges();
            DrawManualRoutePreview();
            DrawSectionPorts();
            DrawTempLine();
            DrawNotes();
            DrawNodes();
            DrawGeometryPreview();
            DrawSmartGuides();
            DrawManualRouteControls();
            DrawMarquee();
            OverviewChanged?.Invoke();
        }

        public void FocusWorldPoint(Point worldPoint)
        {
            RememberCamera();
            var viewportWidth = Bounds.Width > 0 ? Bounds.Width : 1280;
            var viewportHeight = Bounds.Height > 0 ? Bounds.Height : 720;

            _viewportOffset = new Point(
                viewportWidth / 2 - worldPoint.X * _viewportScale,
                viewportHeight / 2 - worldPoint.Y * _viewportScale);

            RebuildChildren();
        }

        public void ApplyViewport(double offsetX, double offsetY, double scale)
        {
            _pendingWorldCenter = null;
            _viewportOffset = new Point(double.IsFinite(offsetX) ? offsetX : 0, double.IsFinite(offsetY) ? offsetY : 0);
            SetAndRaise(ViewportZoomProperty, ref _viewportScale, ClampZoom(scale));
            RebuildChildren();
        }

        private static double ClampZoom(double scale) => double.IsFinite(scale) ? Math.Clamp(scale, MinimumZoom, 3) : 1;

        public static readonly DirectProperty<GraphCanvas, double> ViewportZoomProperty =
            AvaloniaProperty.RegisterDirect<GraphCanvas, double>(nameof(ViewportZoom), canvas => canvas.ViewportZoom);

        public double ViewportZoom => _viewportScale;
        private const double GridSpacing = 24;
        public bool ShowGrid { get; set; } = true;
        public bool SnapToGrid { get; set; }
        private sealed class GridBackdrop(GraphCanvas canvas) : Control
        {
            private static readonly IBrush Fallback = new SolidColorBrush(Color.Parse("#343841"));

            public override void Render(DrawingContext context)
            {
                var spacing = GridSpacing * canvas._viewportScale;
                while (spacing < 15)
                    spacing *= 2;
                var brush = canvas.TryFindResource("WorkbenchGrid", out var resource) && resource is IBrush themed
                    ? themed : Fallback;
                var offset = canvas._viewportOffset;
                var firstX = (offset.X % spacing + spacing) % spacing;
                var firstY = (offset.Y % spacing + spacing) % spacing;
                for (var y = firstY; y < Bounds.Height; y += spacing)
                    for (var x = firstX; x < Bounds.Width; x += spacing)
                        context.DrawEllipse(brush, null, new Point(x, y), 0.8, 0.8);
            }
        }

        public void SetCenteredZoom(double zoom)
        {
            var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
            var world = ToWorld(center);
            zoom = ClampZoom(zoom);
            if (zoom == _viewportScale)
                return;
            RememberCamera();
            ApplyViewport(center.X - world.X * zoom, center.Y - world.Y * zoom, zoom);
        }

        public void FitNodes()
        {
            RefreshStoryVisibility();
            FitBounds(_shownNodes.Select(GetNodeRect), remember: false);
        }

        public void FitStory()
        {
            FitNodes();
            if (ViewportZoom >= .55 || GetPrimaryRootNode() is not { } start)
                return;
            const double readingScale = .72;
            ApplyViewport(Math.Min(210, Bounds.Width * .23) - start.X * readingScale,
                Math.Min(170, Bounds.Height * .28) - start.Y * readingScale, readingScale);
        }

        public void FocusEntryPoint()
        {
            if (GetPrimaryRootNode() is { } root)
            {
                SelectedNode = root;
                FocusWorldPoint(root.Position);
            }
        }

        private void DrawBackgroundImage()
        {
            try
            {
                _tipsBitmap ??= new Bitmap(AssetLoader.Open(new Uri($"avares://{typeof(App).Assembly.GetName().Name}/Assets/tips.png")));
                var origin = ToScreen(new Point(0, 0));

                var image = new Image
                {
                    Source = _tipsBitmap,
                    Width = _tipsBitmap.Size.Width * _viewportScale / 2,
                    Height = _tipsBitmap.Size.Height * _viewportScale / 2,
                    Opacity = 1,
                    IsHitTestVisible = false
                };

                Children.Add(image);
                SetLeft(image, origin.X - 600 * _viewportScale);
                SetTop(image, origin.Y);
            }
            catch
            {
                // Ignore missing or unreadable background hint image.
            }
        }

        private void DrawNotes()
        {
            foreach (var note in Notes)
            {
                if (!IsPlanningNoteShown(note) || (_editingNote != note && !IsNoteVisible(note)))
                {
                    continue;
                }

                if (note.Kind != "group")
                    DrawNote(note);
            }
        }

        private void DrawEdges()
        {
            if (Detail == CardDetail.Silhouette)
            {
                DrawCompactEdges();
                return;
            }

            var focus = _selectedNodes.Count > 0 || _selectedEdge is not null || IsRouteHighlightActive;
            var margin = ExpandRect(_viewportScreenRect, 12);
            var view = new Rect(ToWorld(margin.TopLeft), ToWorld(margin.BottomRight));
            var visible = _drawnEdges.Where(pair => pair.Key != _routeDrag?.Edge && IsRouteVisible(pair.Value, view));
            foreach (var (edge, route) in visible.OrderBy(pair => IsRouteSelected(pair.Key) ? 2 :
                         _walkTrail.Contains(pair.Key) || IsEdgeIncidentToSelection(pair.Key) ? 1 : 0))
            {
                var points = route.Select(ToScreen).ToList();

                var selected = IsRouteSelected(edge);
                var touchesSelection = IsEdgeIncidentToSelection(edge);
                var onRoute = IsRouteHighlightActive && IsNodeInHighlightedRoute(edge.Start) && IsNodeInHighlightedRoute(edge.End);
                var dimmed = !selected && (_dimEdgesOutsideAnalysis ? IsEdgeOutsideAnalysis(edge) :
                    focus && !touchesSelection && !onRoute);
                var walked = _walkTrail.Contains(edge);
                var brush = selected || walked ? SelectedEdgeBrush : _routeCache.HasConflict(edge) ? RouteWarning :
                    dimmed ? DimmedEdgeBrush : GetEdgeBrush(edge);
                var thickness = selected || walked || touchesSelection ? 2.8 : dimmed ? 1.2 : 1.8;
                Vector approach = points[^1] - points[^2];
                if (approach.Length > 0)
                    points[^1] -= approach / approach.Length * Math.Min(approach.Length / 3, 6 * _viewportScale);
                AddEdgePath(points, edge, brush, thickness);
                DrawArrow(edge, points[^1], points[^2], brush, thickness);
            }
        }

        internal static string GetTransitionCaption(Edge edge)
        {
            if (edge.SourceLink is { Kind: "jump" } link && edge.End.Title != link.Target)
                return $"jump → {edge.End.Title}";
            return edge.SourceLink?.Description ?? $"{edge.Start.Title} → {edge.End.Title}";
        }

        private void AddEdgePath(List<Point> points, Edge edge, IBrush edgeBrush, double thickness)
        {
            var radius = Math.Min(10, StoryEdgeRouter.ObstaclePadding * _viewportScale);
            if (!_isViewportNavigating)
            {
                var hitPath = CreateRoundedPath(points, radius, Brushes.Transparent, Math.Max(14, thickness * 3));
                hitPath.DataContext = edge;
                hitPath.PointerPressed += OnEdgePointerPressed;
                var caption = GetTransitionCaption(edge);
                if (!HasSectionPort(edge) && GetManualRoute(edge) is { } manual)
                    caption += manual.IsLocked ? "\nМаршрут зафиксирован." : "\nРучной маршрут.";
                if (_routeCache.HasConflict(edge))
                    caption += "\nМаршрут задевает препятствие.";
                ToolTip.SetTip(hitPath, caption);
                Children.Add(hitPath);
            }

            var path = CreateRoundedPath(points, radius, edgeBrush, thickness);
            path.IsHitTestVisible = false;
            path.DataContext = edge;
            if (_routeCache.HasConflict(edge))
            {
                var warning = CreateRoundedPath(points, radius, RouteWarning, thickness + 3);
                warning.IsHitTestVisible = false;
                warning.StrokeDashArray = FallthroughDash;
                Children.Add(warning);
            }
            if (edge.DisplayLink?.TransferKind == "call" || edge.DisplayLink?.ScreenName is not null)
                path.StrokeDashArray = CallDash;
            else if (edge.DisplayLink?.Kind == "fallthrough")
                path.StrokeDashArray = FallthroughDash;
            Children.Add(path);
        }

        private void DrawTempLine()
        {
            if (_tempLine != null)
                Children.Add(_tempLine);
        }

        private void DrawNodes()
        {
            if (Detail == CardDetail.Silhouette && _renamingNode is null)
            {
                DrawCompactCards();
                return;
            }

            var visible = _shownNodes.Where(node => IsNodeVisible(node,
                Detail == CardDetail.Full && (ShouldShowStartNode(node) || ShouldShowEndNode(node))
                    ? 100 * _viewportScale + 12 : 12)).ToArray();
            foreach (var node in visible)
            {
                var first = Children.Count;
                DrawNode(node);
                TranslateGeometryChildren(node, first);
            }
            foreach (var node in visible)
            {
                var first = Children.Count;
                DrawNodeConnectors(node);
                DrawConnectionBadges(node);
                TranslateGeometryChildren(node, first);
            }
        }

        private IBrush GraphBrush(string key, IBrush fallback) =>
            this.TryFindResource(key, out var value) && value is IBrush brush ? brush : fallback;

        private void DrawNote(GraphNote note)
        {
            var screenCenter = ToScreen(GetNoteCenter(note));
            var editing = _editingNote == note;
            var scale = editing ? Math.Max(1, _viewportScale) : _viewportScale;
            var noteWidth = note.Width * scale;
            var noteHeight = DisplayNoteHeight(note) * scale;
            var noteLeft = screenCenter.X - noteWidth / 2;
            var noteTop = screenCenter.Y - noteHeight / 2;
            if (editing)
            {
                noteWidth = Math.Min(noteWidth, Math.Max(100, Bounds.Width - 16));
                noteHeight = Math.Min(noteHeight, Math.Max(90, Bounds.Height - 96));
                noteLeft = Math.Clamp(noteLeft, 8, Math.Max(8, Bounds.Width - noteWidth - 8));
                noteTop = Math.Clamp(noteTop, 44, Math.Max(44, Bounds.Height - noteHeight - 48));
            }
            if (NoteAnchor(note) is { } anchor)
                Children.Add(new Line { StartPoint = ToScreen(anchor), EndPoint = screenCenter,
                    Stroke = PlanningOutline, StrokeThickness = 1, IsHitTestVisible = false });

            var accent = Color.TryParse(note.Color ?? "", out var color) ? new SolidColorBrush(color)
                : GraphBrush("WorkbenchWarning", Brushes.Goldenrod);
            var selected = note == _selectedNote || editing;
            var noteBody = new Border
            {
                Width = noteWidth,
                Height = noteHeight,
                Background = GraphBrush("WorkbenchPanel", NodeSurface),
                BorderBrush = selected ? accent : GraphBrush("WorkbenchBorder", NodeOutline),
                BorderThickness = new Thickness(selected ? 1.5 : 1),
                CornerRadius = new CornerRadius(6 * scale),
                ZIndex = editing ? 10 : 0,
                IsHitTestVisible = false
            };

            Children.Add(noteBody);
            SetLeft(noteBody, noteLeft);
            SetTop(noteBody, noteTop);

            var heading = note.Kind switch
            {
                "draft" => "Черновик сцены",
                "comment" => NoteHeading(note).TrimEnd(),
                _ => "Заметка"
            };
            Place(new Ellipse { Width = 7 * scale, Height = 7 * scale, Fill = accent,
                IsHitTestVisible = false, ZIndex = noteBody.ZIndex }, noteLeft + 12 * scale, noteTop + 12 * scale);
            Place(new TextBlock
            {
                Text = note.Collapsed ? note.Text.Split('\n', 2)[0] : heading,
                Foreground = accent, FontWeight = FontWeight.SemiBold, FontSize = 12 * scale,
                Width = Math.Max(1, noteWidth - 36 * scale), TextTrimming = TextTrimming.CharacterEllipsis,
                IsHitTestVisible = false, ZIndex = noteBody.ZIndex
            }, noteLeft + 25 * scale, noteTop + 7 * scale);
            if (note.Collapsed)
                return;
            var bodyTop = noteTop + 30 * scale;
            if (editing)
            {
                ShowNoteEditor(note, noteLeft + 10 * scale, bodyTop, noteWidth - 20 * scale, noteHeight - 38 * scale, scale);
                return;
            }

            var textBlock = new TextBlock
            {
                Text = note.Text,
                MaxHeight = Math.Max(1, noteHeight - 38 * scale),
                ClipToBounds = true,
                Width = Math.Max(1, noteWidth - 24 * scale),
                FontSize = 13 * _viewportScale,
                FontWeight = note.Emphasized ? FontWeight.Bold : FontWeight.Normal,
                TextWrapping = TextWrapping.Wrap,
                Foreground = GraphBrush("WorkbenchText", Brushes.WhiteSmoke),
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsHitTestVisible = false
            };

            Children.Add(textBlock);
            SetLeft(textBlock, noteLeft + 12 * scale);
            SetTop(textBlock, bodyTop);
        }

        private static readonly IBrush NodeSurface = Brush.Parse("#282D35");
        private static readonly IBrush NodeHeader = Brush.Parse("#30353E");
        private static readonly IBrush NodeOutline = Brush.Parse("#45484E");
        private static readonly IBrush NodeSelected = Brush.Parse("#70B9F4");

        private void DrawNode(Node node)
        {
            if (node.IsLinkConnector)
            {
                DrawConnectorNode(node);
                return;
            }

            var bounds = node.Bounds;
            var origin = ToScreen(bounds.TopLeft);
            var width = bounds.Width * _viewportScale;
            var selected = _selectedNodes.Contains(node);
            var warning = GetWarningMessage(node);
            var body = new Border
            {
                Width = width,
                Height = bounds.Height * _viewportScale,
                Background = NodeSurface,
                BorderBrush = selected ? NodeSelected : NodeOutline,
                BorderThickness = new Thickness(selected ? 2 : 1),
                CornerRadius = new CornerRadius(8 * _viewportScale),
                DataContext = node,
                Opacity = IsCardDimmed(node) ? .35 : 1,
                ClipToBounds = true
            };

            var content = new Grid
            {
                IsHitTestVisible = false,
                RowDefinitions =
                {
                    new RowDefinition(29 * _viewportScale, GridUnitType.Pixel),
                    new RowDefinition(1, GridUnitType.Star)
                }
            };
            body.Child = content;
            var header = new Border { Background = NodeHeader };
            content.Children.Add(header);
            if (_renamingNode != node)
            {
                var title = new TextBlock
                {
                    Text = $"{(IsFixedForArrangement(node) ? "🔒 " : "")}{(node.IsPython ? "Python" : $"Метка · {node.Title}")}",
                    Margin = new Thickness(12 * _viewportScale, 0, (warning is null ? 16 : 33) * _viewportScale, 0),
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    FontSize = Math.Max(9, 14 * _viewportScale), FontWeight = FontWeight.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis, Foreground = node.IsPython ? PythonNodeTitle : Brushes.White
                };
                header.Child = title;
            }

            if (Detail >= CardDetail.Simplified)
            {
                var image = GetNodePreview(node);
                var preview = new Border
                {
                    Background = image ?? CardPreviewPlaceholder,
                    Child = image is null ? CreateCardPlaceholder(node) : null
                };
                Grid.SetRow(preview, 1);
                content.Children.Add(preview);
            }
            Place(body, origin.X, origin.Y);
            if (_renamingNode == node)
            {
                var rename = CreateRenameTextBox(node, width, origin.Y, origin.X);
                Children.Add(rename);
                _renameTextBox = rename;
                var validation = CreateRenameValidationTextBlock(width, origin.Y, origin.X);
                Children.Add(validation);
                _renameValidationTextBlock = validation;
                UpdateRenameValidationState(rename, node);
            }

            if (warning is not null && Detail >= CardDetail.Simplified)
                DrawWarningIndicator(node, warning, origin.X, origin.Y, width);
            if (Detail == CardDetail.Full && ShouldShowEndNode(node))
                DrawEndNode(node);
            if (Detail == CardDetail.Full && ShouldShowStartNode(node))
                DrawStartNode(node);
        }

        private static readonly IBrush CardPreviewPlaceholder = Brush.Parse("#252A32");
        private static readonly IBrush PlaceholderInk = Brush.Parse("#919EAF");
        private static readonly Geometry EmptySceneIcon = Geometry.Parse(
            "M2 3 H22 V21 H2 Z M2 17 L9 10 L15 16 L18 13 L22 17 M18 8 A2 2 0 1 1 14 8 A2 2 0 1 1 18 8");
        private static readonly Geometry CodeSceneIcon = Geometry.Parse("M7 6 L1 12 L7 18 M17 6 L23 12 L17 18 M15 2 L9 22");

        private Control CreateCardPlaceholder(Node node)
        {
            var scale = _viewportScale;
            var placeholder = new StackPanel
            {
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                Spacing = 5 * scale
            };
            placeholder.Children.Add(new Path
            {
                Data = node.IsPython ? CodeSceneIcon : EmptySceneIcon,
                Width = 23 * scale, Height = 20 * scale, Stretch = Stretch.Uniform,
                Stroke = PlaceholderInk, StrokeThickness = 1.4 * scale, StrokeJoin = PenLineJoin.Round,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
            });
            if (Detail == CardDetail.Full && !node.IsPython)
                placeholder.Children.Add(new TextBlock
                {
                    Text = "Нет превью", Foreground = PlaceholderInk, FontSize = 11 * scale
                });
            return placeholder;
        }
        private static readonly IBrush PythonNodeTitle = Brush.Parse("#CCBCE8");
        private static readonly IBrush FreePortBrush = Brush.Parse("#A1AAB5");
        private static readonly IBrush UnresolvedPortBrush = Brush.Parse("#D6B77B");

        private void DrawNodeConnectors(Node node)
        {
            foreach (var port in _portLayout[node])
            {
                var scale = _viewportScale;
                var center = ToScreen(port.Center);
                var diameter = (port.IsFree ? 6 : 8) * scale;
                var brush = port.Edge is { } edge ? GetEdgeBrush(edge)
                    : port.IsFree ? FreePortBrush : UnresolvedPortBrush;
                var dot = new Ellipse
                {
                    Width = diameter, Height = diameter, StrokeThickness = 1.4 * scale,
                    Stroke = brush, Fill = port.Edge is not null && !port.Incoming ? brush : NodeSurface,
                    DataContext = port.Edge, IsHitTestVisible = false
                };
                Place(dot, center.X - diameter / 2, center.Y - diameter / 2);

                if (Detail >= CardDetail.Simplified && port.MenuCaption is { Length: > 0 } caption)
                {
                    var available = (node.Size.Width - (node.IsLinkConnector ? 28 : 120)) * scale;
                    var label = new TextBlock
                    {
                        Text = caption, Width = Math.Max(1, available), FontSize = 11 * scale,
                        Foreground = brush, TextTrimming = TextTrimming.CharacterEllipsis,
                        TextAlignment = port.Right ? TextAlignment.Right : TextAlignment.Left, IsHitTestVisible = false
                    };
                    var x = port.Right ? center.X - available - 9 * scale : center.X + 9 * scale;
                    if (node.IsLinkConnector)
                        Place(label, x, center.Y - 7 * scale);
                    else
                    {
                        label.Width = double.NaN;
                        label.MaxWidth = Math.Max(1, available);
                        var captionBox = new Border
                        {
                            Background = CardDetailSurface, CornerRadius = new CornerRadius(3 * scale),
                            Padding = new Thickness(4 * scale, scale), Child = label, IsHitTestVisible = false
                        };
                        captionBox.Measure(Size.Infinity);
                        Place(captionBox, port.Right ? center.X - 6 * scale - captionBox.DesiredSize.Width : center.X + 6 * scale,
                            center.Y - captionBox.DesiredSize.Height / 2);
                    }
                }

                if (_isViewportNavigating)
                    continue;
                var hitBounds = port.HitBounds;
                var hit = new Rectangle
                {
                    Width = hitBounds.Width * scale, Height = hitBounds.Height * scale, Fill = Brushes.Transparent,
                    DataContext = port
                };
                if (!node.IsPython)
                    hit.PointerPressed += OnConnectorPressed;
                var tooltip = port.Edge is { } wired
                    ? (port.Incoming ? "Вход · " : "Выход · ") + GetTransitionCaption(wired)
                    : port.Link is { } link ? link.Description
                    : port.Incoming ? "Свободный вход" : "Свободный выход";
                ToolTip.SetTip(hit, tooltip);
                var hitOrigin = ToScreen(hitBounds.TopLeft);
                Place(hit, hitOrigin.X, hitOrigin.Y);
            }
        }

        private void Place(Control control, double x, double y)
        {
            SetLeft(control, x);
            SetTop(control, y);
            Children.Add(control);
        }

        private void DrawConnectorNode(Node node)
        {
            var screenCenter = ToScreen(node.Position);
            var nodeWidth = node.Size.Width * _viewportScale;
            var nodeHeight = node.Size.Height * _viewportScale;
            var nodeLeft = screenCenter.X - nodeWidth / 2;
            var nodeTop = screenCenter.Y - nodeHeight / 2;
            var isMenuConnector = node.IsMenuConnector;
            var borderBrush = isMenuConnector
                ? new SolidColorBrush(Color.Parse("#F2B36D"))
                : new SolidColorBrush(Color.Parse("#8EC5FF"));
            var readOnlyMessage = isMenuConnector
                ? "Сложная логика menu. Этот коннектор вычислен автоматически и не редактируется."
                : "Сложная логика screen. Этот коннектор вычислен автоматически и не редактируется.";

            var rect = new Rectangle
            {
                Width = nodeWidth,
                Height = nodeHeight,
                Fill = node.Background ?? NodeSurface,
                RadiusX = 16 * _viewportScale,
                RadiusY = 16 * _viewportScale,
                Stroke = _selectedNodes.Contains(node) ? Brushes.White : borderBrush,
                StrokeThickness = _selectedNodes.Contains(node) ? 2 : 1.5
            };

            var textBlock = new TextBlock
            {
                Text = isMenuConnector
                    ? node.MenuName ?? node.Title
                    : node.ScreenName ?? node.Title,
                Width = Math.Max(40, nodeWidth - 12 * _viewportScale),
                FontSize = Math.Max(8, 11 * _viewportScale),
                FontWeight = FontWeight.SemiBold,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = Brushes.White,
                IsHitTestVisible = false
            };

            var badge = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(220, 20, 20, 20)),
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8 * _viewportScale),
                Padding = new Thickness(6 * _viewportScale, 2 * _viewportScale),
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = "Только чтение",
                    FontSize = 8 * _viewportScale,
                    FontWeight = FontWeight.Bold,
                    Foreground = borderBrush,
                    IsHitTestVisible = false
                }
            };

            Children.Add(rect);
            Children.Add(textBlock);
            if (!HasConnectionBadges(node))
                Children.Add(badge);

            rect.DataContext = node;
            textBlock.DataContext = node;
            badge.DataContext = node;
            ToolTip.SetTip(rect, readOnlyMessage);

            SetLeft(rect, nodeLeft);
            SetTop(rect, nodeTop);
            SetLeft(textBlock, nodeLeft + 6 * _viewportScale);
            SetTop(textBlock, nodeTop + 7 * _viewportScale);
            badge.Measure(Size.Infinity);
            SetLeft(badge, nodeLeft + (nodeWidth - badge.DesiredSize.Width) / 2);
            SetTop(badge, nodeTop + nodeHeight - 16 * _viewportScale);
        }

        private string? GetWarningMessage(Node node)
        {
            if (!node.IsLabel)
                return null;

            var hasSelfLoop = _nodesWithSelfLoop.Contains(node);
            var hasChildren = HasOutgoingBranch(node);

            if (hasSelfLoop && !hasChildren)
            {
                return "Узел зациклен и не имеет выхода";
            }

            if (!IsConnectedToPrimaryRoot(node))
            {
                return "Узел не соединен с главной веткой";
            }

            return null;
        }

        private bool ShouldShowEndNode(Node node)
        {
            if (!node.IsLabel)
            {
                return false;
            }

            if (_loopNodesWithEndBranch.Contains(node))
            {
                return true;
            }

            if (_nodesWithSelfLoop.Contains(node))
            {
                return false;
            }

            return !HasOutgoingBranch(node) && node.UnconnectedOutputs.Count == 0;
        }

        private bool ShouldShowStartNode(Node node)
        {
            if (!node.IsLabel)
            {
                return false;
            }

            return GetPrimaryRootNode() == node;
        }

        private Node? GetPrimaryRootNode()
        {
            return _primaryRootNode;
        }

        private bool IsConnectedToPrimaryRoot(Node node)
        {
            var root = _primaryRootNode;
            if (root == null)
            {
                return true;
            }

            if (node == root)
            {
                return true;
            }

            return _reachableNodes.Contains(node);
        }

        private bool HasOutgoingBranch(Node node)
        {
            return _nodesWithOutgoingEdges.Contains(node) || _loopNodesWithEndBranch.Contains(node);
        }

        private static readonly IBrush SelectedEdgeBrush = Brush.Parse("#FFD166");
        private static readonly IBrush DimmedEdgeBrush = new SolidColorBrush(Color.FromArgb(70, 143, 158, 177));
        private static readonly IBrush JumpEdgeBrush = Brush.Parse("#82A9CA");
        private static readonly IBrush BranchEdgeBrush = Brush.Parse("#D6B77B");
        private static readonly IBrush CallEdgeBrush = Brush.Parse("#B2A1D7");
        private static readonly IBrush NextEdgeBrush = Brush.Parse("#8ABBA8");
        private static readonly Avalonia.Collections.AvaloniaList<double> CallDash = new() { 8, 3, 2, 3 };
        private static readonly Avalonia.Collections.AvaloniaList<double> FallthroughDash = new() { 2, 3 };

        private static IBrush GetEdgeBrush(Edge edge) => edge.DisplayLink?.Kind switch
        {
            "menu" or "branch" => BranchEdgeBrush,
            "call" => CallEdgeBrush,
            "fallthrough" => NextEdgeBrush,
            _ when edge.Start.IsMenuConnector || edge.End.IsMenuConnector => BranchEdgeBrush,
            _ when edge.Start.IsScreenConnector || edge.End.IsScreenConnector => CallEdgeBrush,
            _ => JumpEdgeBrush
        };

        private void DrawWarningIndicator(Node node, string message, double nodeLeft, double nodeTop, double nodeWidth)
        {
            const double foldScale = 1.5;
            var foldSize = 16 * _viewportScale * foldScale;
            var foldMain = new Polygon
            {
                Points = new Points
                {
                    new Point(0, 0),
                    new Point(foldSize, 0),
                    new Point(foldSize, foldSize),
                },
                Fill = new SolidColorBrush(Color.FromArgb(235, 255, 196, 87)),
                Stroke = new SolidColorBrush(Color.FromArgb(255, 70, 45, 0)),
                StrokeThickness = 1,
                IsHitTestVisible = true
            };

            var icon = new TextBlock
            {
                Text = "!",
                Width = foldSize * 0.55,
                FontSize = 9 * _viewportScale * foldScale,
                FontWeight = FontWeight.Bold,
                Foreground = Brushes.Black,
                TextAlignment = TextAlignment.Center,
                IsHitTestVisible = false
            };

            ToolTip.SetTip(foldMain, message);

            Children.Add(foldMain);
            Children.Add(icon);

            var foldLeft = nodeLeft + nodeWidth - foldSize - 4 * _viewportScale;
            var foldTop = nodeTop + 4 * _viewportScale;

            SetLeft(foldMain, foldLeft);
            SetTop(foldMain, foldTop);
            SetLeft(icon, foldLeft + foldSize * 0.34);
            SetTop(icon, foldTop + 0.35 * _viewportScale);
        }

        private void DrawEndNode(Node node)
        {
            var gap = 36 * _viewportScale;
            var width = 64 * _viewportScale;
            var height = 28 * _viewportScale;
            var verticalOffset = 42 * _viewportScale;

            var start = ToScreen(_portLayout[node].Last(port => !port.Incoming && port.IsFree).Center);
            var hasRegularOutgoingEdges = Edges.Any(edge => edge.Start == node && edge.End != node);
            var endCenterY = !hasRegularOutgoingEdges
                ? start.Y
                : HasOutgoingEdgeAtOrBelow(node) ? start.Y - verticalOffset : start.Y + verticalOffset;
            var endCenter = new Point(start.X + gap + width / 2, endCenterY);
            var endRect = new Rectangle
            {
                Width = width,
                Height = height,
                RadiusX = 14 * _viewportScale,
                RadiusY = 14 * _viewportScale,
                Fill = Brushes.Transparent,
                Stroke = Brushes.LightGray,
                StrokeThickness = 1.5,
                IsHitTestVisible = false
            };

            var endLabel = new TextBlock
            {
                Text = "End",
                FontSize = 12 * _viewportScale,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brushes.LightGray,
                IsHitTestVisible = false
            };

            var connectorPath = CreateRoundedPath(
                new List<Point>
                {
                    start,
                    new Point(start.X + gap / 2, start.Y),
                    new Point(start.X + gap / 2, endCenter.Y),
                    new Point(endCenter.X - width / 2, endCenter.Y),
                },
                8 * _viewportScale,
                Brushes.LightGray,
                1.5);
            connectorPath.IsHitTestVisible = false;

            Children.Add(connectorPath);
            Children.Add(endRect);
            Children.Add(endLabel);

            SetLeft(endRect, endCenter.X - width / 2);
            SetTop(endRect, endCenter.Y - height / 2);
            SetLeft(endLabel, endCenter.X - 14 * _viewportScale);
            SetTop(endLabel, endCenter.Y - 9 * _viewportScale);
        }

        private bool HasOutgoingEdgeAtOrBelow(Node node)
        {
            return Edges.Any(edge => edge.Start == node && edge.End != node && edge.End.Y >= node.Y);
        }

        private void DrawStartNode(Node node)
        {
            var gap = 36 * _viewportScale;
            var width = 64 * _viewportScale;
            var height = 28 * _viewportScale;

            var input = _portLayout[node].First(port => port.Incoming);
            var end = ToScreen(input.Center);
            var side = input.Right ? 1 : -1;
            var startCenter = new Point(end.X + side * (gap + width / 2), end.Y);
            var startRect = new Rectangle
            {
                Width = width,
                Height = height,
                RadiusX = 14 * _viewportScale,
                RadiusY = 14 * _viewportScale,
                Fill = Brushes.Transparent,
                Stroke = Brushes.LightGray,
                StrokeThickness = 1.5,
                IsHitTestVisible = false
            };

            var startLabel = new TextBlock
            {
                Text = "Start",
                FontSize = 12 * _viewportScale,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brushes.LightGray,
                IsHitTestVisible = false
            };

            var connectorPath = CreateRoundedPath(
                new List<Point>
                {
                    new Point(startCenter.X - side * width / 2, startCenter.Y),
                    end,
                },
                8 * _viewportScale,
                Brushes.LightGray,
                1.5);
            connectorPath.IsHitTestVisible = false;

            Children.Add(connectorPath);
            Children.Add(startRect);
            Children.Add(startLabel);

            SetLeft(startRect, startCenter.X - width / 2);
            SetTop(startRect, startCenter.Y - height / 2);
            SetLeft(startLabel, startCenter.X - 18 * _viewportScale);
            SetTop(startLabel, startCenter.Y - 9 * _viewportScale);
        }


        private void OnEdgePointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (sender is not Path path || path.DataContext is not Edge edge)
            {
                return;
            }

            var currentPoint = e.GetCurrentPoint(this);
            if (currentPoint.Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed ||
                e.KeyModifiers.HasFlag(KeyModifiers.Shift))
                return;
            Focus();
            if (HitTestEdge(ToWorld(currentPoint.Position), out var closest))
                edge = closest!;
            if (e.ClickCount == 2 && e.KeyModifiers == KeyModifiers.None)
                OpenTransitionProperties(edge);
            else
                SelectRouteEdge(edge, toggle: e.KeyModifiers.HasFlag(KeyModifiers.Control));

            e.Handled = true;
        }

        private static bool IsDerivedNode(Node? node)
        {
            return node is { IsLabel: false };
        }

        private void RemoveEdge(Edge edge)
        {
            if (edge.SourceLink is not null || !edge.Start.IsGeneratedManually)
            {
                if (CanEditEdgeSource(edge))
                    DetachRequested?.Invoke(edge);
                return;
            }

            BeginRegionEdit();
            _manualEdgeRoutes.Remove(TransitionKey(edge));
            Edges.Remove(edge);
            _edgeConnectorMap.Remove(edge);
            if (_selectedEdge == edge)
            {
                _selectedEdge = null;
            }
            NotifyGraphChanged();
            RebuildChildren();
        }

        private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (_noteTextBox is { } editor && editor.Bounds.Contains(e.GetPosition(this)))
                return;
            if (_gesturePointer is not null)
                return;
            var screen = e.GetPosition(this);
            var point = ToWorld(screen);
            var kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
            if (_geometryOffsets.Count > 0)
            {
                StopGeometryAnimation();
                RenderFrame();
            }
            if (kind != PointerUpdateKind.LeftButtonPressed)
                return;

            Focus();
            if (_wirePort is not null)
            {
                CompleteWire(point);
                e.Handled = true;
                return;
            }
            if (SectionTool)
            {
                _sectionDrawStart = point;
                TrackPointer(e.Pointer, MouseButton.Left, screen);
                e.Handled = true;
                return;
            }
            var mode = GetSelectionMode(e.KeyModifiers);
            var hasNode = HitTestNode(point, out var node);
            var hasNote = HitTestNote(point, out var note);
            if (mode == SelectionMode.Replace && e.ClickCount == 2 && !hasNode && !hasNote &&
                RegionAt(point) is { } section && point.Y <= section.Y + 25 && ResizeCornerAt(section, point) is null)
            {
                ToggleSection(section);
                e.Handled = true;
                return;
            }
            if (mode == SelectionMode.Replace && BeginRegionDrag(point))
            {
                TrackPointer(e.Pointer, MouseButton.Left, screen);
                e.Handled = true;
                return;
            }
            var empty = !hasNode && !hasNote && _lineStartNode is null && !HitTestEdge(point, out _);
            if (mode == SelectionMode.Replace && e.ClickCount >= 2)
            {
                if (node is not null)
                {
                    NavigateToNodeDeclaration(node);
                    e.Handled = true;
                    return;
                }
                if (note is not null)
                {
                    BeginNoteEdit(note);
                    e.Handled = true;
                    return;
                }
                if (HitTestEdge(point, out var edge) && edge is not null)
                {
                    OpenTransitionProperties(edge);
                    e.Handled = true;
                    return;
                }
                if (empty)
                {
                    AddNewNote(point);
                    e.Handled = true;
                    return;
                }
            }

            EndInlineRename(commitChanges: true);
            EndNoteEdit(commitChanges: true);
            if (empty)
            {
                _marqueeStart = _marqueeEnd = point;
                _marqueeMode = mode;
                TrackPointer(e.Pointer, MouseButton.Left, screen);
            }
            else
            {
                if (node is not null && mode != SelectionMode.Add && _lineStartNode is null)
                {
                    if (mode == SelectionMode.Replace && !_selectedNodes.Contains(node))
                        SetNodeSelection([node], mode);
                    BeginNodeDrag(node, point, e.KeyModifiers);
                    TrackPointer(e.Pointer, MouseButton.Left, screen);
                }
                else
                {
                    HandleLeftClick(point, mode);
                    if (mode == SelectionMode.Replace && node is null && note is not null && _lineStartNode is null)
                    {
                        _draggingNote = note;
                        _noteStart = new Point(note.X, note.Y);
                        _noteDragOffset = point - _noteStart;
                        TrackPointer(e.Pointer, MouseButton.Left, screen);
                    }
                }
            }
            e.Handled = true;
        }

        public void NavigateToSelectedDeclaration()
        {
            if (_selectedNode is { } node)
                NavigateToNodeDeclaration(node);
        }

        private void NavigateToNodeDeclaration(Node node)
        {
            if (node.IsScreenConnector || node.IsMenuConnector)
                return;

            if (string.IsNullOrWhiteSpace(node.SourceFilePath) || node.SourceStartLine <= 0)
                return;

            var editorNavigation = Locator.Current.GetService<IEditorNavigationService>();
            editorNavigation?.NavigateTo(node.SourceFilePath, node.SourceStartLine);
            ActivateScriptEditorWindow();
        }

        public void ActivateScriptEditor() => ActivateScriptEditorWindow();

        private static void ActivateScriptEditorWindow()
        {
            if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
                return;

            var editorWindow = desktop.Windows
                .OfType<ScriptEditor>()
                .FirstOrDefault(window => window.IsVisible);

            editorWindow?.Activate();
        }

        private static void RunNodeFromHere(Node node)
        {
            if (!node.IsLabel || string.IsNullOrWhiteSpace(node.Title))
                return;

            if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
                return;

            var editorWindow = desktop.Windows
                .OfType<ScriptEditor>()
                .FirstOrDefault(window => window.IsVisible);

            if (editorWindow?.DataContext is ScriptEditorViewModel scriptEditorViewModel)
                scriptEditorViewModel.RunProjectFromLabel(node.Title);
        }

        private void HandleRightClick(Point point)
        {
            CloseContextMenu();

            if (_lineStartNode != null)
            {
                CancelLineDrawing();
                return;
            }

            if (HitTestNode(point, out var hitNode) && hitNode != null)
            {
                EnsureNodeSelectionForContextMenu(hitNode);
                ShowNodeContextMenu(hitNode);
                return;
            }

            if (HitTestNote(point, out var hitNote) && hitNote != null)
            {
                _selectedNote = hitNote;
                ShowNoteContextMenu(hitNote);
                RebuildChildren();
                return;
            }

            if (RegionAt(point) is { } section && point.Y <= section.Y + 32 && !HitTestNode(point, out _))
            {
                ShowFileContextMenu(point);
                return;
            }

            if (HitTestEdge(point, out var hitEdge) && hitEdge != null)
            {
                SelectRouteEdge(hitEdge, toggle: false, context: true);
                ShowEdgeContextMenu(hitEdge, point);
                return;
            }

            if (!HitTestNode(point, out _))
            {
                if (RegionAt(point) is null)
                    SelectedNode = null;
                SelectedEdge = null;
                ShowFileContextMenu(point);
            }
        }

        private void OnGraphContextRequested(object? sender, ContextRequestedEventArgs e)
        {
            if (_gesturePointer is not null || _renamingNode is not null || _editingNote is not null ||
                IsGraphMenuSource(e.Source))
                return;
            if (e.TryGetPosition(this, out var point))
                HandleRightClick(ToWorld(point));
            else if (_selectedEdge is { } edge && _drawnEdges.TryGetValue(edge, out var path))
                ShowEdgeContextMenu(edge, path[path.Length / 2]);
            else if (_selectedNode is { } node)
                ShowNodeContextMenu(node);
            else
                return;
            e.Handled = true;
        }

        private void CancelLineDrawing()
        {
            _wirePort = null;
            _tempLine = null;
            RebuildChildren();
        }

        private void ShowNodeContextMenu(Node node)
        {
            if (IsDerivedNode(node))
            {
                var options = new List<MenuItem> { BuildTransitionsMenu(node) };
                if (node.IsPython)
                    options.Add(BuildDeleteNodesItem([node], bypass: false));
                OpenGraphContextMenu(new ContextMenu { ItemsSource = options });
                return;
            }

            var targetNodes = GetContextMenuTargetNodes(node);
            var comment = new MenuItem { Header = "Добавить комментарий к метке" };
            comment.Click += (_, _) =>
            {
                CloseContextMenu();
                AddNewNote(new Point(node.Size.Width / 2 + 135, 0), "comment", node);
            };

            var renameMenuItem = new MenuItem
            {
                Header = "Переименовать label"
            };
            renameMenuItem.Click += (_, _) =>
            {
                CloseContextMenu();
                BeginInlineRename(node);
            };

            var runFromHereMenuItem = new MenuItem
            {
                Header = "Run from here"
            };
            runFromHereMenuItem.Click += (_, _) =>
            {
                CloseContextMenu();
                RunNodeFromHere(node);
            };

            var endBranchMenuItem = new MenuItem
            {
                Header = _loopNodesWithEndBranch.Contains(node)
                    ? "Убрать ветвление в End"
                    : "Сделать ветвление в End"
            };
            endBranchMenuItem.Click += (_, _) =>
            {
                if (_loopNodesWithEndBranch.Contains(node))
                {
                    _loopNodesWithEndBranch.Remove(node);
                }
                else
                {
                    _loopNodesWithEndBranch.Add(node);
                }

                CloseContextMenu();
                RebuildChildren();
            };

            var assignRouteMenuItem = new MenuItem
            {
                Header = string.IsNullOrWhiteSpace(ActiveRouteName)
                    ? "Добавить в route"
                    : $"Добавить в route '{ActiveRouteName}'",
                IsEnabled = !string.IsNullOrWhiteSpace(ActiveRouteName)
            };
            assignRouteMenuItem.Click += (_, _) =>
            {
                BeginRegionEdit();
                foreach (var targetNode in targetNodes)
                {
                    targetNode.RouteName = ActiveRouteName;
                }

                CloseContextMenu();
                RebuildRoutes();
                NotifyGraphChanged();
                RebuildChildren();
            };

            var removeFromRouteMenuItem = new MenuItem
            {
                Header = "Убрать из route",
                IsEnabled = targetNodes.Any(target => !string.IsNullOrWhiteSpace(target.RouteName))
            };
            removeFromRouteMenuItem.Click += (_, _) =>
            {
                BeginRegionEdit();
                foreach (var targetNode in targetNodes)
                {
                    targetNode.RouteName = null;
                }

                CloseContextMenu();
                RebuildRoutes();
                NotifyGraphChanged();
                RebuildChildren();
            };

            OpenGraphContextMenu(new ContextMenu
            {
                ItemsSource = new Control[] { BuildTransitionsMenu(node), runFromHereMenuItem, BuildVisibilityMenu(node),
                    new Separator(), BuildMoveMenu(targetNodes),
                    BuildSectionCreationMenu(targetNodes),
                    BuildChapterMembershipMenu(targetNodes),
                    new Separator(), comment, renameMenuItem, endBranchMenuItem,
                    new Separator(), assignRouteMenuItem, removeFromRouteMenuItem, new Separator(),
                    BuildDeleteNodesItem(targetNodes.ToArray(), bypass: false), BuildDeleteNodesItem(targetNodes.ToArray(), bypass: true) },
                Placement = PlacementMode.Pointer
            });
        }

        private void ShowEdgeContextMenu(Edge edge, Point point)
        {
            var items = new List<Control> { BuildManualRouteMenu(edge, point) };
            if (CanAnnotateTransition(edge))
                items.Add(AnnotationAction("Добавить комментарий", () => AddAttachedNote(null, TransitionKey(edge), point)));
            var properties = new MenuItem { Header = "Свойства перехода" };
            properties.Click += (_, _) => { CloseContextMenu(); OpenTransitionProperties(edge); };
            items.Insert(0, properties);
            var menuItem = new MenuItem
            {
                Header = "Удалить связь"
            };
            menuItem.Click += (_, _) =>
            {
                CloseContextMenu();
                RemoveEdge(edge);
            };

            if (CanEditEdgeSource(edge) || edge.Start.IsGeneratedManually)
                items.AddRange([new Separator(), menuItem]);
            if (CanEditEdgeSource(edge))
            {
                var insert = new MenuItem { Header = "Вставить метку в переход" };
                insert.Click += (_, _) =>
                {
                    CloseContextMenu();
                    InsertRequested?.Invoke(edge);
                };
                insert.IsEnabled = edge.SourceLink is { Kind: "jump", IsComputedTarget: false };
                var redirect = new MenuItem { Header = "Перенаправить к метке…" };
                redirect.Click += (_, _) =>
                {
                    CloseContextMenu();
                    EdgeRetargetRequested?.Invoke(edge);
                };
                items.InsertRange(0, new[] { redirect, insert });
            }
            OpenGraphContextMenu(new ContextMenu
            {
                ItemsSource = items,
                Placement = PlacementMode.Pointer
            });
        }

        public event Action<Edge>? EdgeRetargetRequested;

        private void ShowNoteContextMenu(GraphNote note)
        {
            var editMenuItem = new MenuItem
            {
                Header = "Редактировать заметку"
            };
            editMenuItem.Click += (_, _) =>
            {
                CloseContextMenu();
                BeginNoteEdit(note);
            };

            var deleteMenuItem = new MenuItem
            {
                Header = "Удалить заметку"
            };
            deleteMenuItem.Click += (_, _) =>
            {
                CloseContextMenu();
                BeginRegionEdit();
                RemovePlanningNote(note);
                if (_selectedNote == note)
                    _selectedNote = null;
                NotifyGraphChanged();
                RebuildChildren();
            };

            var openGroup = new MenuItem { Header = "Открыть группу" };
            openGroup.Click += (_, _) => EnterChapter(note.GroupId);
            var items = new List<Control> { editMenuItem, new Separator(), BuildNoteColorMenu(note), BuildNoteSizeMenu(note),
                AnnotationAction(note.Emphasized ? "Обычный текст" : "Полужирный текст",
                    () => ChangeAnnotation(() => note.Emphasized = !note.Emphasized)),
                AnnotationAction(note.Collapsed ? "Развернуть" : "Свернуть",
                    () => ChangeAnnotation(() => note.Collapsed = !note.Collapsed)),
                AnnotationAction("Дублировать", () => ChangeAnnotation(() =>
                {
                    var copy = note.Copy();
                    copy.GroupId = Guid.NewGuid();
                    copy.X += 28;
                    copy.Y += 28;
                    Notes.Add(copy);
                })), new Separator(), deleteMenuItem };
            if (note.Kind == "group")
            {
                items.Insert(0, openGroup);
                items.Insert(1, AnnotationAction("Редактировать описание", () => BeginNoteEdit(note, description: true)));
                items.Add(BuildDeleteNodesItem(FindChapterCards(note), bypass: false));
            }
            OpenGraphContextMenu(new ContextMenu
            {
                ItemsSource = items,
                Placement = PlacementMode.Pointer
            });
        }

        private bool IsGraphMenuSource(object? source) =>
            source is ILogical logical && _activeContextMenu is { } menu &&
            logical.GetSelfAndLogicalAncestors().Contains(menu);

        private void OpenGraphContextMenu(ContextMenu menu)
        {
            CloseContextMenu();
            if (TopLevel.GetTopLevel(this) is not { } root)
                return;
            _activeContextMenu = menu;
            root.AddHandler(PointerPressedEvent, DismissOutside, RoutingStrategies.Tunnel, handledEventsToo: true);
            menu.AddHandler(KeyDownEvent, DismissOnEscape, RoutingStrategies.Tunnel);
            menu.Closed += (_, _) =>
            {
                root.RemoveHandler(PointerPressedEvent, DismissOutside);
                menu.RemoveHandler(KeyDownEvent, DismissOnEscape);
                if (_activeContextMenu == menu)
                    _activeContextMenu = null;
            };
            menu.Open(this);

            void DismissOutside(object? sender, PointerPressedEventArgs args)
            {
                if (!IsGraphMenuSource(args.Source))
                    menu.Close();
            }

            void DismissOnEscape(object? sender, KeyEventArgs args)
            {
                if (args.Key != Key.Escape)
                    return;
                menu.Close();
                args.Handled = true;
            }
        }

        private void CloseContextMenu()
        {
            _activeContextMenu?.Close();
        }

        public void ResetGraphInteraction() => ResetGraphInteraction(preserveRoutingCache: false);

        internal void ResetGraphInteraction(bool preserveRoutingCache)
        {
            CancelPointerInteraction();
            CancelInlineRename();
            CancelNoteEdit();
            CloseContextMenu();
            CancelLineDrawing();
            if (!preserveRoutingCache)
                _routeCache.Clear();
            _edgeConnectorMap.Clear();
            _loopNodesWithEndBranch.Clear();
            _selectedNodes.Clear();
            _selectedNode = null;
            _selectedNote = null;
            _selectedEdge = null;
        }

        private void BeginNodeDrag(Node node, Point worldPoint, KeyModifiers modifiers)
        {
            _draggingNode = node;
            _draggedCards = _selectedNodes.Contains(node) ? Nodes.Where(_selectedNodes.Contains).ToArray() : [node];
            _geometryModifiers = modifiers;
            _dragOffset = worldPoint - node.Position;
        }

        private void HandleLeftClick(Point point, SelectionMode mode)
        {
            if (HitTestNode(point, out var node) && node is not null)
            {
                SetNodeSelection([node], mode);
                return;
            }

            if (mode == SelectionMode.Toggle && HitTestEdge(point, out var selected) && selected is not null)
            {
                SelectRouteEdge(selected, toggle: true);
                return;
            }
            if (mode != SelectionMode.Replace)
                return;
            if (HitTestNote(point, out var note) && note is not null)
            {
                _selectedNote = note;
                _selectedNode = null;
                _selectedNodes.Clear();
                _selectedEdge = null;
                SelectionChanged?.Invoke(this, EventArgs.Empty);
                RebuildChildren();
                return;
            }

            if (HitTestEdge(point, out var edge))
                SelectedEdge = edge;
            else
                SetNodeSelection([], SelectionMode.Replace);
        }

        private static Rect GetNodeRect(Node node) => node.Bounds;

        private Rect GetNoteRect(GraphNote note)
        {
            var center = GetNoteCenter(note);
            var height = DisplayNoteHeight(note);
            return new Rect(
                center.X - note.Width / 2,
                center.Y - height / 2,
                note.Width,
                height);
        }


        private void OnPointerMoved(object? sender, PointerEventArgs e)
        {
            var screen = e.GetPosition(this);
            _clipboardPointer = screen;
            if (_gesturePointer is not null)
            {
                if (e.Pointer != _gesturePointer)
                    return;
                _pointerScreen = screen;
                if (_isPanning)
                    PanViewport(screen);
                else if (_gestureMoved || Distance(screen, _gestureOrigin) >= DragThreshold)
                {
                    _gestureMoved = true;
                    ApplyPointerDrag(screen);
                    if (!_autoPanTimer.IsEnabled && GetAutoPanDelta() != default)
                        _autoPanTimer.Start();
                }
                e.Handled = true;
                return;
            }

            UpdateRegionCursor(ToWorld(screen));
            UpdateTempLine(screen);
        }

        private void DragNote(Point point)
        {
            _draggingNote!.X = point.X - _noteDragOffset.X;
            _draggingNote.Y = point.Y - _noteDragOffset.Y;
            RebuildChildren();
        }

        private void PanViewport(Point screenPoint)
        {
            BeginViewportNavigation();
            _viewportOffset = new Point(
                _panStartOffset.X + screenPoint.X - _panStartPoint.X,
                _panStartOffset.Y + screenPoint.Y - _panStartPoint.Y);
            RequestViewportRebuild();
        }

        private void UpdateTempLine(Point screenPoint)
        {
            if (_wirePort is not { } port || _tempLine is null)
                return;
            var tempPoints = GetManhattanPointsToPoint(ToScreen(port.Center), screenPoint);
            _tempLine.Data = CreateRoundedPathGeometry(tempPoints, 10);
        }

        private void OnKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Source != this || _renamingNode != null || _editingNote != null)
            {
                return;
            }

            if (e.KeyModifiers == KeyModifiers.None)
            {
                switch (e.Key)
                {
                    case Key.Space:
                        _spaceHeld = true;
                        e.Handled = true;
                        return;
                    case Key.F:
                        e.Handled = FocusSelection();
                        return;
                    case Key.Home:
                        FitGraph();
                        e.Handled = true;
                        return;
                    case Key.Escape:
                        CloseContextMenu();
                        CancelPointerInteraction();
                        if (SectionTool)
                            FinishSectionDrawing(accept: false);
                        if (_lineStartNode is not null)
                            CancelLineDrawing();
                        SetNodeSelection([], SelectionMode.Replace);
                        ClearRouteHighlight();
                        e.Handled = true;
                        return;
                }
            }
            if (e.KeyModifiers == KeyModifiers.Control)
            {
                switch (e.Key)
                {
                    case Key.D0:
                    case Key.NumPad0:
                        SetCenteredZoom(1);
                        e.Handled = true;
                        return;
                    case Key.A:
                        SetNodeSelection(_shownNodes, SelectionMode.Replace);
                        e.Handled = true;
                        return;
                }
            }

            if (e.Key == Key.F2 || e.Key == Key.R && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                if (TryBeginRenameSelectedNode())
                    e.Handled = true;

                return;
            }

            if (e.Key != Key.Delete)
            {
                return;
            }

            if (SelectedEdge != null)
            {
                RemoveEdge(SelectedEdge);
                e.Handled = true;
                return;
            }

            if (SelectedNode != null)
            {
                RequestNodeDeletion(e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                e.Handled = true;
                return;
            }

            if (_selectedNote != null)
            {
                BeginRegionEdit();
                RemovePlanningNote(_selectedNote);
                _selectedNote = null;
                NotifyGraphChanged();
                RebuildChildren();
                e.Handled = true;
            }
        }

        private void SelectSingleNode(Node node)
        {
            _selectedNode = node;
            _selectedNodes.Clear();
            _selectedNodes.Add(node);
            _selectedEdge = null;
            SelectionChanged?.Invoke(this, EventArgs.Empty);
            RebuildChildren();
        }

        private void ClearNodeSelection()
        {
            _selectedNode = null;
            _selectedNodes.Clear();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
            RebuildChildren();
        }

        private void EnsureNodeSelectionForContextMenu(Node node)
        {
            if (_selectedNodes.Contains(node))
            {
                _selectedNode = node;
                _selectedEdge = null;
                SelectionChanged?.Invoke(this, EventArgs.Empty);
                RebuildChildren();
                return;
            }

            SelectSingleNode(node);
        }

        private List<Node> GetContextMenuTargetNodes(Node node)
        {
            if (_selectedNodes.Contains(node) && _selectedNodes.Count > 1)
            {
                return _selectedNodes.ToList();
            }

            return new List<Node> { node };
        }

        public void SetNodeImage(Node node, string imagePath)
        {
            if (node == null)
                return;
            node.ImageBackground = null;
            node.PreviewRequest = null;
            node.ResolvePreviewPath = string.IsNullOrWhiteSpace(imagePath) ? null : () => System.Threading.Tasks.Task.FromResult<string?>(imagePath);
            RebuildChildren();
        }
        private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            if (_gesturePointer != e.Pointer || _gestureButton != e.InitialPressMouseButton)
                return;
            _pointerScreen = e.GetPosition(this);
            e.Handled = true;
            if (_sectionDrawStart is not null)
            {
                UpdateSectionDrawing(ToWorld(_pointerScreen));
                FinishSectionDrawing(accept: true);
                StopTrackingPointer();
                RebuildChildren();
                return;
            }
            if (_isPanning)
            {
                PanViewport(_pointerScreen);
                _isPanning = false;
                StopTrackingPointer();
                ScheduleViewportNavigationEnd();
                return;
            }
            _gestureMoved |= Distance(_pointerScreen, _gestureOrigin) >= DragThreshold;
            if (_wirePort is not null)
            {
                if (_gestureMoved)
                    CompleteWire(ToWorld(_pointerScreen));
                else
                    StopTrackingPointer();
                return;
            }
            if (_marqueeStart is { } start)
            {
                _marqueeStart = null;
                StopTrackingPointer();
                FinishMarquee(start, ToWorld(_pointerScreen), _marqueeMode);
                return;
            }
            if (_gestureMoved)
                ApplyPointerDrag(_pointerScreen);
            if (_routeDrag is not null)
            {
                FinishManualRouteDrag();
                StopTrackingPointer();
                return;
            }
            if (_dragGroup is not null)
            {
                FinishPlanningGroup();
                StopTrackingPointer();
                return;
            }
            if (_gestureMoved && _dropSection is { } destination)
            {
                var selection = _draggedCards;
                var plan = _geometryPreview;
                var error = _geometryError;
                _draggingNode = null;
                ClearGeometryPreview();
                StopTrackingPointer();
                RebuildChildren();
                if (plan is not null && MoveSectionNodesRequested is { } move)
                    move(selection, destination, plan);
                else if (plan is not null)
                    ApplySectionPlacement(destination, WithSectionChildren(selection), plan: plan);
                else if (error is not null)
                    GeometryRejected?.Invoke(error);
                return;
            }
            if (IsGeometryGesture)
            {
                if (_gestureMoved)
                    CommitGeometry(_geometryPreview, _geometryError);
                else if (_draggingNode is { } clicked)
                    SetNodeSelection([clicked], GetSelectionMode(_geometryModifiers));
                ClearGeometryPreview();
            }
            if (_preDrag is not null && _draggingNote is { } movedNote && new Point(movedNote.X, movedNote.Y) != _noteStart)
            {
                _beforeEdit = _preDrag;
                NotifyGraphChanged();
            }
            _preDrag = null;

            _draggingNode = null;
            _dragRegion = null;
            _resizeCorner = null;
            _draggingNote = null;
            StopTrackingPointer();
            RebuildChildren();
            UpdateRegionCursor(ToWorld(e.GetPosition(this)));
            if (_isViewportNavigating)
                ScheduleViewportNavigationEnd();
        }

        private void OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
        {
            if (_noteTextBox is { } editor && editor.Bounds.Contains(e.GetPosition(this)))
                return;
            if (e.Delta.Y == 0)
                return;
            e.Handled = true;
            if (_gesturePointer is not null)
                return;
            var mouseScreen = e.GetPosition(this);
            var worldBeforeZoom = ToWorld(mouseScreen);
            var zoomFactor = Math.Pow(1.1, Math.Clamp(e.Delta.Y, -10, 10));
            var newScale = ClampZoom(_viewportScale * zoomFactor);

            if (Math.Abs(newScale - _viewportScale) < 0.0001)
            {
                return;
            }

            if (!_isViewportNavigating)
                RememberCamera();
            BeginViewportNavigation();
            SetAndRaise(ViewportZoomProperty, ref _viewportScale, newScale);
            _viewportOffset = new Point(
                mouseScreen.X - worldBeforeZoom.X * _viewportScale,
                mouseScreen.Y - worldBeforeZoom.Y * _viewportScale);

            RequestViewportRebuild();
            ScheduleViewportNavigationEnd();
        }
        private bool HitTestNode(Point p, out Node? hitNode)
        {
            foreach (var node in _shownNodes)
            {
                if (GetNodeRect(node).Contains(p))
                {
                    hitNode = node;
                    return true;
                }
            }
            hitNode = null;
            return false;
        }

        private bool HitTestEdge(Point worldPoint, out Edge? hitEdge)
        {
            var leastDistance = 8 / _viewportScale;
            hitEdge = null;
            foreach (var (edge, route) in _drawnEdges.Reverse().OrderByDescending(pair => IsRouteSelected(pair.Key)))
            {
                if (route.Length < 2 || !EdgeBounds(route).Inflate(leastDistance).Contains(worldPoint))
                    continue;
                for (var i = 1; i < route.Length; i++)
                {
                    var distance = DistanceToSegment(worldPoint, route[i - 1], route[i]);
                    if (distance >= leastDistance)
                        continue;
                    leastDistance = distance;
                    hitEdge = edge;
                }
            }
            return hitEdge is not null;
        }

        private double DistanceToSegment(Point point, Point segmentStart, Point segmentEnd)
        {
            var segment = segmentEnd - segmentStart;
            var lengthSquared = segment.X * segment.X + segment.Y * segment.Y;

            if (lengthSquared <= double.Epsilon)
            {
                return Distance(point, segmentStart);
            }

            var projection = ((point.X - segmentStart.X) * segment.X + (point.Y - segmentStart.Y) * segment.Y) / lengthSquared;
            projection = Math.Clamp(projection, 0, 1);

            var closestPoint = new Point(
                segmentStart.X + projection * segment.X,
                segmentStart.Y + projection * segment.Y);

            return Distance(point, closestPoint);
        }

        private Point ToScreen(Point worldPoint)
        {
            return new Point(
                worldPoint.X * _viewportScale + _viewportOffset.X,
                worldPoint.Y * _viewportScale + _viewportOffset.Y);
        }

        private Point ToWorld(Point screenPoint)
        {
            return new Point(
                (screenPoint.X - _viewportOffset.X) / _viewportScale,
                (screenPoint.Y - _viewportOffset.Y) / _viewportScale);
        }

        private void RefreshRenderState()
        {
            _nodesWithSelfLoop = Edges
                .Where(edge => edge.Start == edge.End)
                .Select(edge => edge.Start)
                .ToHashSet();

            _nodesWithOutgoingEdges = Edges
                .Where(edge => edge.Start != edge.End)
                .Select(edge => edge.Start)
                .ToHashSet();

            _primaryRootNode = FindPrimaryRootNode(_shownNodes, _shownEdges);
            _reachableNodes = BuildReachableNodes(_primaryRootNode);
        }

        private static Node? FindPrimaryRootNode(IReadOnlyCollection<Node> nodes, IReadOnlyList<Edge> edges)
        {
            if (nodes.Count == 0)
            {
                return null;
            }

            var entryPoints = nodes.Where(node => !IsDerivedNode(node) && node.Title == "start").Take(2).ToArray();
            if (entryPoints.Length == 1)
                return entryPoints[0];

            var nodesWithIncomingEdges = edges
                .Where(edge => edge.Start != edge.End)
                .Select(edge => edge.End)
                .ToHashSet();

            var rootCandidates = nodes
                .Where(node => !nodesWithIncomingEdges.Contains(node))
                .OrderBy(node => node.X)
                .ThenBy(node => node.Y)
                .ToList();

            if (rootCandidates.Count > 0)
            {
                return rootCandidates[0];
            }

            return nodes
                .OrderBy(node => node.X)
                .ThenBy(node => node.Y)
                .FirstOrDefault();
        }

        private HashSet<Node> BuildReachableNodes(Node? root)
        {
            if (root == null)
            {
                return new HashSet<Node>();
            }

            var visited = new HashSet<Node> { root };
            var queue = new Queue<Node>();
            var outgoing = Edges.ToLookup(edge => edge.Start, edge => edge.End);
            queue.Enqueue(root);

            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                foreach (var child in outgoing[current])
                {
                    if (visited.Add(child))
                    {
                        queue.Enqueue(child);
                    }
                }
            }

            return visited;
        }

        private bool IsNodeVisible(Node node, double margin = 12)
        {
            var bounds = node.Bounds;
            var nodeRect = new Rect(ToScreen(bounds.TopLeft), ToScreen(bounds.BottomRight));
            return ExpandRect(_viewportScreenRect, margin).Intersects(nodeRect);
        }

        private bool IsNoteVisible(GraphNote note, double margin = 12)
        {
            var screenCenter = ToScreen(GetNoteCenter(note));
            var noteWidth = note.Width * _viewportScale;
            var noteHeight = note.Height * _viewportScale;
            var noteRect = new Rect(
                screenCenter.X - noteWidth / 2,
                screenCenter.Y - noteHeight / 2,
                noteWidth,
                noteHeight);

            return ExpandRect(_viewportScreenRect, margin).Intersects(noteRect);
        }

        private static Rect ExpandRect(Rect rect, double margin)
        {
            return new Rect(
                rect.X - margin,
                rect.Y - margin,
                rect.Width + margin * 2,
                rect.Height + margin * 2);
        }

        private void BeginViewportNavigation()
        {
            _isViewportNavigating = true;
            _viewportNavigationTimer.Stop();
        }

        private void ScheduleViewportNavigationEnd()
        {
            _viewportNavigationTimer.Stop();
            _viewportNavigationTimer.Start();
        }

        private void RequestViewportRebuild()
        {
            _viewportRebuildPending = true;

            if (!_viewportRenderTimer.IsEnabled)
            {
                _viewportRenderTimer.Start();
            }
        }

        public void AddEdge(Node start, Node end)
        {
            EndInlineRename(commitChanges: true);
            BeginRegionEdit();
            var edge = new Edge(start, end);
            Edges.Add(edge);
            _edgeConnectorMap[edge] = (ConnectorPosition.Right, ConnectorPosition.Left);
            NotifyGraphChanged();
            RebuildChildren();
        }

        private TextBox CreateRenameTextBox(Node node, double nodeWidth, double nodeTop, double nodeLeft)
        {
            var textBox = new TextBox
            {
                Text = _renameText,
                Width = Math.Max(60, nodeWidth - 16 * _viewportScale),
                Height = 22 * _viewportScale,
                FontSize = 13 * _viewportScale,
                HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center
            };

            UpdateRenameValidationState(textBox, node);

            textBox.TextChanged += (_, _) =>
            {
                _renameText = textBox.Text ?? string.Empty;
                UpdateRenameValidationState(textBox, node);
            };
            textBox.KeyDown += OnRenameTextBoxKeyDown;
            textBox.LostFocus += OnRenameTextBoxLostFocus;

            SetLeft(textBox, nodeLeft + 8 * _viewportScale);
            SetTop(textBox, nodeTop + 1 * _viewportScale);

            Dispatcher.UIThread.Post(() =>
            {
                if (_renameTextBox == textBox)
                {
                    textBox.Focus();
                    textBox.SelectAll();
                }
            }, DispatcherPriority.Input);

            return textBox;
        }

        private TextBlock CreateRenameValidationTextBlock(double nodeWidth, double nodeTop, double nodeLeft)
        {
            var textBlock = new TextBlock
            {
                Text = _renameValidationMessage,
                Width = Math.Max(80, nodeWidth - 16 * _viewportScale),
                FontSize = Math.Max(10, 11 * _viewportScale),
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                Foreground = new SolidColorBrush(Color.Parse("#ff6b6b")),
                Background = new SolidColorBrush(Color.FromArgb(210, 45, 20, 20)),
                Padding = new Thickness(4, 2),
                IsVisible = !string.IsNullOrWhiteSpace(_renameValidationMessage),
                IsHitTestVisible = false
            };

            SetLeft(textBlock, nodeLeft + 8 * _viewportScale);
            SetTop(textBlock, nodeTop + 26 * _viewportScale);
            return textBlock;
        }

        private void UpdateRenameValidationState(TextBox textBox, Node node)
        {
            _renameValidationMessage = GetRenameValidationMessage(node, _renameText);
            var isValid = string.IsNullOrWhiteSpace(_renameValidationMessage);
            textBox.BorderBrush = isValid
                ? new SolidColorBrush(Color.Parse("#777777"))
                : new SolidColorBrush(Color.Parse("#ff6b6b"));
            textBox.BorderThickness = new Thickness(isValid ? 1 : 2);
            ToolTip.SetTip(textBox, isValid ? null : _renameValidationMessage);

            if (_renameValidationTextBlock is not null)
            {
                _renameValidationTextBlock.Text = _renameValidationMessage;
                _renameValidationTextBlock.IsVisible = !isValid;
            }
        }

        private void BeginInlineRename(Node node)
        {
            StopGeometryAnimation();
            _renamingNode = node;
            _renameText = node.Title;
            _renameValidationMessage = string.Empty;
            SelectedNode = node;
        }

        public bool TryBeginRenameSelectedNode()
        {
            var node = SelectedNode;
            if (node is null || IsDerivedNode(node))
                return false;

            BeginInlineRename(node);
            return true;
        }

        private void OnRenameTextBoxKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                if (_renamingNode is not null && !CanRenameNode(_renamingNode, (_renameText ?? string.Empty).Trim()))
                {
                    if (sender is TextBox textBox)
                        UpdateRenameValidationState(textBox, _renamingNode);

                    e.Handled = true;
                    return;
                }

                EndInlineRename(commitChanges: true);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Escape)
            {
                CancelInlineRename();
                e.Handled = true;
            }
        }

        private void OnRenameTextBoxLostFocus(object? sender, RoutedEventArgs e)
        {
            if (_renamingNode != null)
            {
                EndInlineRename(commitChanges: true);
            }
        }

        private void EndInlineRename(bool commitChanges)
        {
            if (_renamingNode == null)
            {
                return;
            }

            var node = _renamingNode;
            var newTitle = (_renameText ?? string.Empty).Trim();
            var shouldCommit = commitChanges && CanRenameNode(node, newTitle);

            _renamingNode = null;
            _renameTextBox = null;
            _renameValidationTextBlock = null;
            _renameText = string.Empty;
            _renameValidationMessage = string.Empty;

            if (shouldCommit && !string.Equals(node.Title, newTitle, StringComparison.Ordinal))
            {
                BeginRegionEdit();
                node.Title = newTitle;
                RebuildRoutes();
                NotifyGraphChanged();
            }

            RebuildChildren();
        }

        public void LoadRoutes(IEnumerable<StoryRoute> routes)
        {
            Routes.Clear();
            foreach (var route in routes)
            {
                Routes.Add(new StoryRoute
                {
                    Name = route.Name,
                    NodeTitles = route.NodeTitles.ToList()
                });
            }

            foreach (var node in Nodes)
            {
                node.RouteName = Routes
                    .FirstOrDefault(route => route.NodeTitles.Any(title =>
                        string.Equals(title, node.Title, StringComparison.Ordinal)))
                    ?.Name;
            }

            SyncRouteNodes();
        }

        public void LoadNotes(IEnumerable<GraphNote> notes)
        {
            Notes.Clear();
            foreach (var note in notes)
            {
                Notes.Add(note.Copy());
            }
            if (_activeGroupId.HasValue && ActiveChapter is null)
                ClearChapterScope();
        }

        public GraphViewState BuildViewState()
        {
            var state = new GraphViewState
            {
                StoryFlowLayout = StoryFlowLayout,
                Bookmarks = Bookmarks.ToList(),
                WalkScenarios = WalkScenarios.ToList(),
                ChapterNavigation = CaptureChapterNavigation(),
                TransitionComments = _transitionComments.ToList(),
                ManualEdgeRoutes = _manualEdgeRoutes.Values.ToList(),
                Regions = Regions.Select(region => region.Copy()).ToList(),
                Routes = Routes
                    .Select(route => new StoryRoute
                    {
                        Name = route.Name,
                        NodeTitles = route.NodeTitles.ToList()
                    })
                    .ToList(),
                NodePositions = Nodes
                    .Select(node => new GraphNodePosition
                    {
                        NodeId = node.NodeId,
                        SourcePath = node.SourceFilePath,
                        SourceLine = node.SourceStartLine,
                        SourceRevision = node.IsPython ? node.SemanticNode?.Source.File.Document?.Hash : null,
                        SourceFingerprint = node.IsPython ? StoryGraphModel.FragmentFingerprint(string.Join("\n", node.BodyLines)) : null,
                        SectionId = node.SectionId,
                        NodeTitle = node.Title,
                        ConnectorKey = node.ConnectorKey,
                        HiddenFromStoryGraph = node.HiddenFromStoryGraph,
                        IsPositionLocked = node.IsPositionLocked,
                        X = node.X,
                        Y = node.Y,
                        LabelStatus = node.LabelStatus,
                        Tags = node.Tags.ToArray()
                    })
                    .ToList(),
                Notes = Notes.Select(CaptureNote).ToList()
            };
            StoreCamera(state);
            return state;
        }

        public void SyncRouteNodes()
        {
            RebuildRoutes();
        }

        public void ToggleRouteHighlight(StoryRoute route)
        {
            if (string.Equals(_highlightedRouteName, route.Name, StringComparison.OrdinalIgnoreCase))
            {
                ClearRouteHighlight();
                return;
            }
            else
            {
                _highlightedRouteName = route.Name;
                _highlightedRouteNodeTitles = route.NodeTitles.ToHashSet(StringComparer.Ordinal);
            }

            RebuildChildren();
        }

        public void ClearRouteHighlight()
        {
            if (!IsRouteHighlightActive && string.IsNullOrWhiteSpace(_highlightedRouteName))
                return;

            _highlightedRouteName = null;
            _highlightedRouteNodeTitles.Clear();
            RebuildChildren();
        }

        private bool IsRouteHighlightActive => _highlightedRouteNodeTitles.Count > 0;

        private bool IsNodeInHighlightedRoute(Node node)
        {
            if (!node.IsLabel)
                return true;

            return _highlightedRouteNodeTitles.Contains(node.Title);
        }

        private void AddNewNote(Point point, string kind = "note", Node? owner = null)
        {
            EndInlineRename(commitChanges: true);
            EndNoteEdit(commitChanges: true);

            var note = new GraphNote
            {
                X = point.X,
                Y = point.Y,
                Kind = kind,
                ParentGroupId = _activeGroupId,
                Members = owner is null ? [] : [owner.NodeId],
                FallbackX = owner?.X ?? 0,
                FallbackY = owner?.Y ?? 0,
                Text = kind == "draft" ? "Черновик сцены" : "Заметка"
            };

            BeginRegionEdit();
            Notes.Add(note);
            _selectedNote = note;
            NotifyGraphChanged();
            BeginNoteEdit(note);
        }

        private bool HitTestNote(Point point, out GraphNote? hitNote)
        {
            for (var i = Notes.Count - 1; i >= 0; i--)
            {
                if (Notes[i].Kind != "group" && IsPlanningNoteShown(Notes[i]) && GetNoteRect(Notes[i]).Contains(point))
                {
                    hitNote = Notes[i];
                    return true;
                }
            }

            hitNote = null;
            return false;
        }

        private void BeginNoteEdit(GraphNote note, bool description = false)
        {
            if (note.Collapsed)
                ChangeAnnotation(() => note.Collapsed = false);
            _editingDescription = description;
            _editingNote = note;
            _noteEditText = description ? note.Description : note.Text;
            _selectedNote = note;
            RebuildChildren();
        }

        private void ShowNoteEditor(GraphNote note, double x, double y, double width, double height, double scale)
        {
            var textBox = _noteTextBox ?? new TextBox
            {
                Classes = { "note-editor" },
                Text = _noteEditText,
                ZIndex = 11,
                FontWeight = note.Emphasized ? FontWeight.Bold : FontWeight.Normal,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Background = GraphBrush("WorkbenchPanel", NodeSurface),
                Foreground = GraphBrush("WorkbenchText", Brushes.WhiteSmoke),
                CaretBrush = GraphBrush("WorkbenchText", Brushes.WhiteSmoke),
                SelectionBrush = GraphBrush("WorkbenchSelection", Brushes.SteelBlue),
                SelectionForegroundBrush = Brushes.White,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(2, 0)
            };
            textBox.Width = Math.Max(80, width);
            textBox.Height = Math.Max(40, height);
            textBox.FontSize = 13 * scale;
            SetLeft(textBox, Math.Clamp(x, 0, Math.Max(0, Bounds.Width - textBox.Width)));
            SetTop(textBox, Math.Clamp(y, 0, Math.Max(0, Bounds.Height - textBox.Height)));
            if (_noteTextBox != null)
                return;
            _noteTextBox = textBox;
            ScrollViewer.SetVerticalScrollBarVisibility(textBox, ScrollBarVisibility.Auto);
            Children.Add(textBox);
            textBox.KeyDown += OnNoteTextBoxKeyDown;
            textBox.LostFocus += OnNoteTextBoxLostFocus;

            Dispatcher.UIThread.Post(() =>
            {
                if (_noteTextBox == textBox)
                {
                    textBox.Focus();
                    if (note.Text is "Заметка" or "Черновик сцены" && !_editingDescription)
                        textBox.SelectAll();
                    else
                        textBox.CaretIndex = textBox.Text?.Length ?? 0;
                }
            }, DispatcherPriority.Input);

        }

        private void OnNoteTextBoxKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.Control)
            {
                e.Handled = true;
                EndNoteEdit(commitChanges: true);
                Focus();
                return;
            }
            if (e.Key == Key.Escape)
            {
                CancelNoteEdit();
                e.Handled = true;
            }
        }

        private void OnNoteTextBoxLostFocus(object? sender, RoutedEventArgs e)
        {
            if (_editingNote != null)
            {
                EndNoteEdit(commitChanges: true);
            }
        }

        private void EndNoteEdit(bool commitChanges)
        {
            if (_editingNote == null)
                return;

            var note = _editingNote;
            _noteEditText = _noteTextBox?.Text ?? _noteEditText;
            _editingNote = null;
            _noteTextBox = null;

            if (commitChanges)
            {
                var text = string.IsNullOrWhiteSpace(_noteEditText) && !_editingDescription ? "Заметка" : _noteEditText.Trim();
                if ((_editingDescription ? note.Description : note.Text) != text)
                {
                    BeginRegionEdit();
                    if (_editingDescription)
                        note.Description = text;
                    else
                        note.Text = text;
                }
                NotifyGraphChanged();
            }

            _noteEditText = string.Empty;
            RebuildChildren();
        }

        private void CancelNoteEdit()
        {
            EndNoteEdit(commitChanges: false);
        }

        private void RebuildRoutes()
        {
            var previousRouteNames = Routes
                .GroupBy(GetRouteSignature, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First().Name, StringComparer.OrdinalIgnoreCase);
            var generatedRoutes = BuildAutomaticStoryRoutes();
            var usedRouteNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var nextAutomaticRouteNumber = 1;

            foreach (var route in generatedRoutes)
            {
                var signature = GetRouteSignature(route);
                if (previousRouteNames.TryGetValue(signature, out var previousName)
                    && !string.IsNullOrWhiteSpace(previousName)
                    && !IsAutomaticRouteName(previousName))
                {
                    route.Name = MakeUniqueRouteName(previousName, usedRouteNames);
                }
                else
                {
                    route.Name = MakeNextAutomaticRouteName(usedRouteNames, ref nextAutomaticRouteNumber);
                }
            }

            Routes.Clear();

            foreach (var route in generatedRoutes)
            {
                Routes.Add(route);
            }
        }

        private List<StoryRoute> BuildAutomaticStoryRoutes()
        {
            var root = FindPrimaryRootNode(Nodes, Edges);
            if (root is null)
                return new List<StoryRoute>();

            var routeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var routes = new List<StoryRoute>();
            var cycleGroups = BuildRouteCycleGroups();
            BuildRouteTree(root, new List<Node>(), "main", routes, routeNames, new HashSet<Node>(), cycleGroups);

            return routes;
        }

        public bool RenameRoute(StoryRoute route, string? newName)
        {
            var normalizedName = (newName ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(normalizedName))
                return false;

            var targetRoute = Routes.FirstOrDefault(candidate =>
                ReferenceEquals(candidate, route)
                || string.Equals(candidate.Name, route.Name, StringComparison.OrdinalIgnoreCase)
                && RouteNodeTitlesEqual(candidate, route));

            if (targetRoute is null)
                return false;

            if (Routes.Any(candidate =>
                    !ReferenceEquals(candidate, targetRoute)
                    && string.Equals(candidate.Name, normalizedName, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            BeginRegionEdit();
            var oldName = targetRoute.Name;
            targetRoute.Name = normalizedName;

            foreach (var node in Nodes.Where(node => string.Equals(node.RouteName, oldName, StringComparison.OrdinalIgnoreCase)))
                node.RouteName = normalizedName;

            if (string.Equals(ActiveRouteName, oldName, StringComparison.OrdinalIgnoreCase))
                ActiveRouteName = normalizedName;

            if (string.Equals(_highlightedRouteName, oldName, StringComparison.OrdinalIgnoreCase))
                _highlightedRouteName = normalizedName;

            NotifyGraphChanged();
            return true;
        }

        private void BuildRouteTree(
            Node start,
            IReadOnlyList<Node> inheritedPath,
            string routeName,
            List<StoryRoute> routes,
            HashSet<string> routeNames,
            HashSet<Node> visitedPath,
            IReadOnlyDictionary<Node, RouteCycleGroup> cycleGroups)
        {
            var path = inheritedPath.ToList();
            var current = start;

            while (true)
            {
                if (cycleGroups.TryGetValue(current, out var cycleGroup))
                {
                    if (cycleGroup.Nodes.Any(visitedPath.Contains))
                        return;

                    foreach (var node in cycleGroup.Nodes)
                    {
                        visitedPath.Add(node);
                        path.Add(node);
                    }

                    var cycleChildren = cycleGroup.Exits;
                    if (cycleGroup.HasEnd)
                        AddRoute(routes, routeNames, routeName, path);

                    if (cycleChildren.Count == 0)
                        return;

                    current = cycleChildren[0];
                    if (cycleChildren.Count > 1)
                    {
                        for (var i = 1; i < cycleChildren.Count; i++)
                        {
                            var child = cycleChildren[i];
                            var childRouteName = MakeUniqueRouteName($"{routeName}_{i}_{SanitizeRoutePart(child.Title)}", routeNames);
                            BuildRouteTree(child, path, childRouteName, routes, routeNames, new HashSet<Node>(visitedPath), cycleGroups);
                        }
                    }

                    continue;
                }

                if (!visitedPath.Add(current))
                    return;

                if (IsRouteLabelNode(current))
                    path.Add(current);

                var children = GetRouteChildren(current);
                if (IsRouteEndNode(current, children))
                    AddRoute(routes, routeNames, routeName, path);

                if (children.Count == 0)
                    return;

                current = children[0];
                if (children.Count > 1)
                {
                    for (var i = 1; i < children.Count; i++)
                    {
                        var child = children[i];
                        var childRouteName = MakeUniqueRouteName($"{routeName}_{i}_{SanitizeRoutePart(child.Title)}", routeNames);
                        BuildRouteTree(child, path, childRouteName, routes, routeNames, new HashSet<Node>(visitedPath), cycleGroups);
                    }
                }
            }
        }

        private Dictionary<Node, RouteCycleGroup> BuildRouteCycleGroups()
        {
            var index = 0;
            var stack = new Stack<Node>();
            var indexes = new Dictionary<Node, int>();
            var lowLinks = new Dictionary<Node, int>();
            var onStack = new HashSet<Node>();
            var groups = new Dictionary<Node, RouteCycleGroup>();

            foreach (var node in Nodes.Where(IsRouteLabelNode))
            {
                if (!indexes.ContainsKey(node))
                    StrongConnect(node);
            }

            return groups;

            void StrongConnect(Node node)
            {
                indexes[node] = index;
                lowLinks[node] = index;
                index++;
                stack.Push(node);
                onStack.Add(node);

                foreach (var child in GetRouteChildren(node).Where(IsRouteLabelNode))
                {
                    if (!indexes.ContainsKey(child))
                    {
                        StrongConnect(child);
                        lowLinks[node] = Math.Min(lowLinks[node], lowLinks[child]);
                    }
                    else if (onStack.Contains(child))
                    {
                        lowLinks[node] = Math.Min(lowLinks[node], indexes[child]);
                    }
                }

                if (lowLinks[node] != indexes[node])
                    return;

                var component = new List<Node>();
                Node current;
                do
                {
                    current = stack.Pop();
                    onStack.Remove(current);
                    component.Add(current);
                }
                while (current != node);

                if (!IsCyclicRouteComponent(component))
                    return;

                var componentSet = component.ToHashSet();
                var orderedNodes = component
                    .OrderBy(item => item.SourceStartLine <= 0 ? int.MaxValue : item.SourceStartLine)
                    .ThenBy(item => item.Y)
                    .ThenBy(item => item.X)
                    .ThenBy(item => item.Title, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var exits = component
                    .SelectMany(GetRouteChildren)
                    .Where(child => !componentSet.Contains(child))
                    .Distinct()
                    .OrderBy(child => child.Y)
                    .ThenBy(child => child.X)
                    .ThenBy(child => child.Title, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var hasExplicitEnd = component.Any(item => _loopNodesWithEndBranch.Contains(item));
                var group = new RouteCycleGroup(orderedNodes, exits, hasExplicitEnd);
                foreach (var item in component)
                    groups[item] = group;
            }
        }

        private bool IsCyclicRouteComponent(IReadOnlyCollection<Node> component)
        {
            return component.Count > 1
                   || component.Any(node => Edges.Any(edge => edge.Start == node && edge.End == node));
        }

        private sealed record RouteCycleGroup(
            IReadOnlyList<Node> Nodes,
            IReadOnlyList<Node> Exits,
            bool HasEnd);

        private List<Node> GetRouteChildren(Node node)
        {
            var children = new List<Node>();
            var visitedConnectors = new HashSet<Node> { node };

            foreach (var child in GetOrderedOutgoingNodes(node))
                AddRouteChildThroughConnectors(child, children, visitedConnectors);

            return children
                .Distinct()
                .OrderBy(child => child.Y)
                .ThenBy(child => child.X)
                .ThenBy(child => child.Title, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private void AddRouteChildThroughConnectors(
            Node candidate,
            List<Node> children,
            HashSet<Node> visitedConnectors)
        {
            if (candidate.IsScreenConnector || candidate.IsMenuConnector)
            {
                if (!visitedConnectors.Add(candidate))
                    return;

                foreach (var child in GetOrderedOutgoingNodes(candidate))
                    AddRouteChildThroughConnectors(child, children, visitedConnectors);

                return;
            }

            children.Add(candidate);
        }

        private List<Node> GetOrderedOutgoingNodes(Node node)
        {
            return Edges
                .Where(edge => edge.Start == node && edge.End != node)
                .Select(edge => edge.End)
                .Distinct()
                .OrderBy(child => child.Y)
                .ThenBy(child => child.X)
                .ThenBy(child => child.Title, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static bool IsRouteLabelNode(Node node)
        {
            return node.IsLabel;
        }

        private bool IsRouteEndNode(Node node, IReadOnlyCollection<Node> routeChildren)
        {
            if (!IsRouteLabelNode(node))
                return false;

            if (_loopNodesWithEndBranch.Contains(node))
                return true;

            var hasSelfLoop = Edges.Any(edge => edge.Start == node && edge.End == node);
            return !hasSelfLoop && routeChildren.Count == 0;
        }

        private static void AddRoute(
            List<StoryRoute> routes,
            HashSet<string> routeNames,
            string name,
            IReadOnlyList<Node> nodes)
        {
            if (nodes.Count == 0)
                return;

            var routeName = MakeUniqueRouteName(name, routeNames);
            routes.Add(new StoryRoute
            {
                Name = routeName,
                NodeTitles = nodes
                    .Select(node => node.Title)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList()
            });
        }

        private static string MakeUniqueRouteName(string name, HashSet<string> routeNames)
        {
            var normalized = string.IsNullOrWhiteSpace(name) ? "route" : name;
            if (routeNames.Add(normalized))
                return normalized;

            var suffix = 2;
            while (!routeNames.Add($"{normalized}_{suffix}"))
                suffix++;

            return $"{normalized}_{suffix}";
        }

        private static string MakeNextAutomaticRouteName(HashSet<string> routeNames, ref int nextRouteNumber)
        {
            while (true)
            {
                var candidate = $"route {nextRouteNumber}";
                nextRouteNumber++;

                if (routeNames.Add(candidate))
                    return candidate;
            }
        }

        private static bool IsAutomaticRouteName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return true;

            var normalized = name.Trim();
            return normalized.Equals("main", StringComparison.OrdinalIgnoreCase)
                   || Regex.IsMatch(normalized, @"^route \d+$", RegexOptions.IgnoreCase)
                   || Regex.IsMatch(normalized, @"^main(?:_\d+(?:_.+)?)?$", RegexOptions.IgnoreCase);
        }

        private static string GetRouteSignature(StoryRoute route)
        {
            return string.Join(
                "\n",
                route.NodeTitles
                    .Where(title => !string.IsNullOrWhiteSpace(title))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(title => title, StringComparer.OrdinalIgnoreCase));
        }

        private static bool RouteNodeTitlesEqual(StoryRoute left, StoryRoute right)
        {
            return string.Equals(GetRouteSignature(left), GetRouteSignature(right), StringComparison.OrdinalIgnoreCase);
        }

        private static string SanitizeRoutePart(string value)
        {
            var sanitized = Regex.Replace(value, @"[^A-Za-z0-9_]+", "_").Trim('_');
            return string.IsNullOrWhiteSpace(sanitized) ? "branch" : sanitized;
        }

        private void CancelInlineRename()
        {
            EndInlineRename(commitChanges: false);
        }

        private bool CanRenameNode(Node node, string candidate)
        {
            return string.IsNullOrWhiteSpace(GetRenameValidationMessage(node, candidate));
        }

        private string GetRenameValidationMessage(Node node, string candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return "Label name cannot be empty.";
            }

            if (!ValidLabelRegex.IsMatch(candidate))
            {
                return "Use letters, digits and '_'. First character must be a letter or '_'.";
            }

            var alreadyExists = Nodes
                .Where(existingNode => existingNode != node)
                .Any(existingNode => string.Equals(existingNode.Title, candidate, StringComparison.Ordinal));

            return alreadyExists
                ? "A label with this name already exists."
                : string.Empty;
        }

        public void NotifyGraphChanged()
        {
            RebuildRoutes();
            EndRegionEdit();
            GraphChanged?.Invoke(this, EventArgs.Empty);
        }
        private StoryPortLayout _portLayout = new();
        private readonly StoryEdgeRouteCache _routeCache = new();

        private bool IsEdgeIncidentToSelection(Edge edge) =>
            _selectedNodes.Contains(edge.Start) || _selectedNodes.Contains(edge.DisplayStart) || _selectedNodes.Contains(edge.End);

        private void EnsureEdgeRoutes()
        {
            var connections = _shownEdges.Select(edge =>
                new StoryEdgeRouter.Connection(edge, DisplayOutput(edge), DisplayInput(edge))).ToArray();
            _routeCache.Update(_shownNodes.Concat(_sectionProxies.Values).ToArray(), connections,
                edge => HasSectionPort(edge) ? null : GetManualRoute(edge));
        }

        private static double Distance(Point a, Point b) => new Vector(a.X - b.X, a.Y - b.Y).Length;

        private static List<Point> GetManhattanPointsToPoint(Point origin, Point end)
        {
            var bend = new Point(end.X, origin.Y);
            return bend == origin || bend == end ? new List<Point> { origin, end } : new List<Point> { origin, bend, end };
        }

        private void DrawArrow(Edge edge, Point end, Point beforeEnd, IBrush? stroke, double thickness)
        {
            Vector dir = end - beforeEnd;
            if (dir.Length == 0) return;
            var length = dir.Length;
            var unit = dir / length;
            dir = unit * Math.Min(length * .6, 9 * _viewportScale);
            double angle = Math.PI / 6; // угол стрелки 30°
            var p1 = end - RotateVector(dir, angle);
            var p2 = end - RotateVector(dir, -angle);
            var arrow = new Polyline
            {
                DataContext = edge, Points = new Points { end, p1, end, p2 },
                Stroke = stroke,
                StrokeThickness = thickness,
                IsHitTestVisible = false
            };
            Children.Add(arrow);
        }

        private Path CreateRoundedPath(List<Point> points, double cornerRadius, IBrush stroke, double thickness)
        {
            return new Path
            {
                Data = CreateRoundedPathGeometry(points, cornerRadius),
                Stroke = stroke,
                StrokeThickness = thickness,
                // IsHitTestVisible оставляем значение по умолчанию; для ребер включаем в RebuildChildren
            };
        }
        private Geometry CreateRoundedPathGeometry(List<Point> points, double cornerRadius)
        {
            if (points == null || points.Count == 0)
                return new PathGeometry();
            if (points.Count == 1)
                return new LineGeometry(points[0], points[0]);
            var pathGeometry = new PathGeometry();
            using (var context = pathGeometry.Open())
            {
                context.BeginFigure(points[0], false);
                for (int i = 1; i < points.Count - 1; i++)
                {
                    Point prev = points[i - 1];
                    Point current = points[i];
                    Point next = points[i + 1];
                    Vector inVec = current - prev;
                    Vector outVec = next - current;
                    double inLength = inVec.Length;
                    double outLength = outVec.Length;
                    if (IsStraightLine(inVec, outVec))
                    {
                        context.LineTo(current);
                        continue;
                    }
                    double radius = Math.Min(cornerRadius, Math.Min(inLength / 2, outLength / 2));
                    if (radius > 0 && inLength > 0 && outLength > 0)
                    {
                        Vector inDir = inVec / inLength;
                        Vector outDir = outVec / outLength;
                        Point arcStart = current - inDir * radius;
                        Point arcEnd = current + outDir * radius;
                        context.LineTo(arcStart);
                        SweepDirection sweepDirection = GetCornerSweepDirection(inDir, outDir);
                        context.ArcTo(arcEnd, new Size(radius, radius), 0, false, sweepDirection);
                    }
                    else
                    {
                        context.LineTo(current);
                    }
                }
                context.LineTo(points[points.Count - 1]);
            }
            return pathGeometry;
        }
        private bool IsStraightLine(Vector inVec, Vector outVec)
        {
            return (Math.Abs(inVec.X + outVec.X) < 0.001 && Math.Abs(inVec.Y + outVec.Y) < 0.001) ||
                   (Math.Abs(inVec.X - outVec.X) < 0.001 && Math.Abs(inVec.Y - outVec.Y) < 0.001);
        }
        private SweepDirection GetCornerSweepDirection(Vector inDir, Vector outDir)
        {
            double angle = Math.Atan2(outDir.Y, outDir.X) - Math.Atan2(inDir.Y, inDir.X);
            if (angle > Math.PI) angle -= 2 * Math.PI;
            if (angle < -Math.PI) angle += 2 * Math.PI;
            return angle > 0 ? SweepDirection.Clockwise : SweepDirection.CounterClockwise;
        }
        private Vector RotateVector(Vector v, double angle)
        {
            double cos = Math.Cos(angle);
            double sin = Math.Sin(angle);
            return new Vector(v.X * cos - v.Y * sin, v.X * sin + v.Y * cos);
        }
        // Возвращает координату указанного коннектора узла
        private enum ConnectorPosition
        {
            Right,
            Left
        }
    }
}
