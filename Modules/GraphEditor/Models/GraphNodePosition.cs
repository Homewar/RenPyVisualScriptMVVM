namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Models
{
    public sealed class GraphNodePosition
    {
        public System.Guid NodeId { get; set; }
        public string? SourcePath { get; set; }
        public int SourceLine { get; set; }
        public string? SourceRevision { get; set; }
        public string? SourceFingerprint { get; set; }
        public System.Guid? SectionId { get; set; }
        public string NodeTitle { get; set; } = string.Empty;
        public string? ConnectorKey { get; set; }
        public bool IsPositionLocked { get; set; }
        public bool HiddenFromStoryGraph { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public string[] Tags { get; set; } = [];
        public string LabelStatus { get; set; } = string.Empty;
    }
}
