using System;
using System.Text.Json.Serialization;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Models;

public sealed class GraphFileRegion : IJsonOnDeserializing
{
    public Guid DocumentId { get; set; }
    private Guid? _sectionId = Guid.NewGuid();
    public GraphFileRegion() => DocumentId = SectionId;
    // Older layouts used DocumentId for their single frame.
    public Guid SectionId { get => _sectionId ?? DocumentId; set => _sectionId = value; }
    void IJsonOnDeserializing.OnDeserializing() => _sectionId = null;
    public string Path { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; } = 360;
    public double Height { get; set; } = 200;
    public double MinimumWidth { get; set; } = 250;
    public double MinimumHeight { get; set; } = 150;
    public bool IsPositionLocked { get; set; }
    public string Color { get; set; } = "#78ADEC";
    public bool Hidden { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? PendingRenameTo { get; set; }
    public bool PendingCreate { get; set; }
    public bool Missing { get; set; }
    [JsonIgnore]
    internal bool IsTechnicalOnly { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Diagnostic { get; set; }

    internal GraphFileRegion Copy() => (GraphFileRegion)MemberwiseClone();
}
