using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Models
{
    public sealed record GraphBookmark(string Name, double X, double Y, double Scale)
    {
        public override string ToString() => Name;
    }

    public sealed record GraphWalkPoint(System.Guid NodeId, string? ConnectorKey);
    public sealed record GraphWalkStep(GraphWalkPoint Target, string? Kind, string? Description,
        Dictionary<string, string>? Inputs = null, string? TransferKind = null);
    public sealed record GraphWalkScenario(string Name, GraphWalkPoint Start, GraphWalkStep[] Steps,
        Dictionary<string, string>? InitialInputs = null)
    {
        public override string ToString() => Name;
    }

    public sealed record ChapterViewFrame(System.Guid? Chapter, System.Guid? Document, System.Guid[]? Isolated,
        System.Guid[] Selected, System.Guid? Primary, double OffsetX, double OffsetY, double Scale);
    public sealed record ChapterNavigationState(System.Guid Active, ChapterViewFrame[] Ancestors,
        System.Guid[] Selected, System.Guid? Primary);

    public sealed record GraphTransitionKey(GraphWalkPoint Source, GraphWalkPoint Target, string? Kind, string? Transfer,
        string? Variant, System.Guid? TransitionId = null);
    public sealed record GraphTransitionComment(GraphTransitionKey Key, string Text);
    public sealed record GraphRoutePoint(double X, double Y);
    public sealed record GraphManualEdgeRoute(GraphTransitionKey Key, GraphRoutePoint[] Waypoints, bool IsLocked = false);

    public sealed record GraphZoomThresholds(double Full = .9, double Simplified = .65, double NamesAndPorts = .38)
    {
        internal bool IsValid => double.IsFinite(Full) && Full <= 3 &&
            Full > Simplified && Simplified > NamesAndPorts && NamesAndPorts >= .05;
    }

    public sealed class GraphViewState
    {
        internal Dictionary<(string Path, int Line), System.Guid> NewLabelIdentities { get; } = new();
        public const int CurrentVersion = 4;
        public bool? StoryFlowLayout { get; set; }
        public int Version { get; set; } = CurrentVersion;
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? AdditionalProperties { get; set; }
        public List<GraphFileRegion> Regions { get; set; } = new();
        public List<StoryRoute> Routes { get; set; } = new();
        public List<GraphNodePosition> NodePositions { get; set; } = new();
        public List<GraphWalkScenario> WalkScenarios { get; set; } = new();
        public List<GraphBookmark> Bookmarks { get; set; } = new();
        public List<GraphTransitionComment> TransitionComments { get; set; } = new();
        public List<GraphManualEdgeRoute> ManualEdgeRoutes { get; set; } = new();
        public List<GraphNote> Notes { get; set; } = new();
        public ChapterNavigationState? ChapterNavigation { get; set; }
        public double ViewportOffsetX { get; set; }
        public double ViewportOffsetY { get; set; }
        public double ViewportScale { get; set; } = 1.0;
        public bool HasViewport { get; set; }
        public double? ViewportCenterX { get; set; }
        public double? ViewportCenterY { get; set; }
        public bool? ShowGrid { get; set; }
        public bool? SnapToGrid { get; set; }
        public bool? SnapToItems { get; set; }
        public bool? ShowSmartGuides { get; set; }
        public bool? ShowAnnotations { get; set; }
        public bool? ShowMinimap { get; set; }
        public GraphZoomThresholds? ZoomThresholds { get; set; }
    }
}
