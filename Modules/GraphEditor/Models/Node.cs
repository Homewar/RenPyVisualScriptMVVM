using Avalonia.Media;
using System;
using Avalonia.Media.Imaging;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Platform;
using System.Threading.Tasks;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Models
{
    public class Node
    {
        public static readonly Size DefaultSize = new(210, 112);
        public static readonly Size ScreenConnectorSize = new(110, 44);
        private static readonly Lazy<Bitmap> PlaceholderBitmap = new(() => new Bitmap(AssetLoader.Open(new Uri($"avares://{typeof(App).Assembly.GetName().Name}/Assets/GraphEditor/placeholder.jpg"))));
        private static readonly Lazy<ImageBrush> PlaceholderImageBrush = new(() => new ImageBrush
        {
            Source = PlaceholderBitmap.Value,
            Stretch = Stretch.UniformToFill,
            AlignmentX = AlignmentX.Center,
            AlignmentY = AlignmentY.Center
        });

        public Guid NodeId { get; set; } = Guid.NewGuid();
        public Guid? SourceDocumentId { get; set; }
        public Guid? TargetDocumentId { get; set; }
        private StoryGraphNode? _semanticNode;
        public StoryGraphNode? SemanticNode { get => _semanticNode; init => _semanticNode = value; }
        public Guid? SectionId { get; set; }
        internal Guid? AssignedSection => IsLinkConnector ? SectionId : TargetDocumentId.HasValue ? SectionId ?? TargetDocumentId : null;
        public string? OriginalName { get; set; }
        public bool IsPositionLocked { get; set; }
        public bool HiddenFromStoryGraph { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public string Title { get; set; } = "";
        private Size _size = DefaultSize;
        public Size Size
        {
            get => new(_size.Width, Math.Max(_size.Height, PortHeight));
            set => _size = value;
        }
        internal double PortHeight { get; set; }
        internal Rect Bounds => new(LeftPoint.X, UpPoint.Y, Size.Width, Size.Height);
        public IBrush? Background  { get; set; } = Brushes.LightBlue;

        public static ImageBrush CreatePlaceholderImageBrush()
        {
            return PlaceholderImageBrush.Value;
        }

        public ImageBrush? ImageBackground { get; set; }
        internal Func<Task<string?>>? ResolvePreviewPath { get; set; }
        internal Task<ImageBrush?>? PreviewRequest { get; set; }
        public bool IsPython => SemanticNode?.Kind == StoryNodeKind.Python;
        internal bool IsLinkConnector => IsScreenConnector || IsMenuConnector;
        internal bool IsLabel => !IsLinkConnector && !IsPython;
        internal List<StoryTransition> UnconnectedOutputs { get; } = new();

        internal Services.GraphSceneCopy? CopySource { get; set; }
        public bool IsGeneratedManually { get; set; }
        public bool IsScreenConnector { get; set; }
        public string? ScreenName { get; set; }
        public bool IsMenuConnector { get; set; }
        public string? MenuName { get; set; }
        internal string? ConnectorKey { get; set; }
        public string? RouteName { get; set; }
        public string[] Tags { get; set; } = [];
        public string LabelStatus { get; set; } = "В разработке";
        public string? SourceFilePath { get; set; }
        public int SourceStartLine { get; set; }
        public int SourceEndLine { get; set; }
        public List<string> BodyLines { get; set; } = new();

        public Avalonia.Point Position => new Point(X, Y);

        public Point UpPoint => new Point(X, Y - Size.Height / 2);
        public Point DownPoint => new Point(X, Y + Size.Height / 2);
        public Point LeftPoint => new Point(X - Size.Width / 2, Y);
        public Point RightPoint => new Point(X + Size.Width / 2, Y);

        internal void RefreshSource(Node source, bool refreshPreviews)
        {
            if (refreshPreviews || SourceFilePath != source.SourceFilePath ||
                !System.Linq.Enumerable.SequenceEqual(BodyLines, source.BodyLines))
            {
                PreviewRequest = null;
                ImageBackground = source.ImageBackground;
            }
            _semanticNode = source.SemanticNode;
            (Title, OriginalName, Background, ResolvePreviewPath) =
                (source.Title, source.OriginalName, source.Background, source.ResolvePreviewPath);
            (SourceFilePath, SourceStartLine, SourceEndLine, BodyLines) =
                (source.SourceFilePath, source.SourceStartLine, source.SourceEndLine, source.BodyLines);
            (SourceDocumentId, TargetDocumentId, SectionId, ConnectorKey) =
                (source.SourceDocumentId, source.TargetDocumentId, source.SectionId, source.ConnectorKey);
            UnconnectedOutputs.Clear();
            UnconnectedOutputs.AddRange(source.UnconnectedOutputs);
            PortHeight = source.PortHeight;
        }
    }

    public class Edge
    {
        private StoryTransition? _transition;
        private Editors.Models.StructureLinkItem? _sourceLink;
        private Node? _visualSource;
        private Editors.Models.StructureLinkItem? _visualLink;
        public StoryTransition? Transition { get => _transition; init => _transition = value; }
        public Editors.Models.StructureLinkItem? SourceLink { get => _sourceLink; init => _sourceLink = value; }
        public Node Start { get; set; }
        public Node End { get; set; }
        internal Node? VisualSource { get => _visualSource; init => _visualSource = value; }
        internal Node DisplayStart => VisualSource ?? Start;
        internal Editors.Models.StructureLinkItem? VisualLink { get => _visualLink; init => _visualLink = value; }
        internal Editors.Models.StructureLinkItem? DisplayLink => SourceLink ?? VisualLink;

        public Edge(Node start, Node end) 
        {
            Start = start;
            End = end;
        }   

        internal void RefreshSource(Edge source, Node start, Node end, Node? visualSource)
        {
            (Start, End, _visualSource) = (start, end, visualSource);
            (_transition, _sourceLink, _visualLink) = (source.Transition, source.SourceLink, source.VisualLink);
        }
    }
}
