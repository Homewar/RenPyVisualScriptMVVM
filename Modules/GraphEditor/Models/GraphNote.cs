using System;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Models
{
    public sealed class GraphNote
    {
        public string Kind { get; set; } = "note";
        public Guid GroupId { get; set; } = Guid.NewGuid();
        public Guid? ParentGroupId { get; set; }
        public Guid[] Members { get; set; } = [];
        public double X { get; set; }
        public double Y { get; set; }
        public double Width { get; set; } = 240;
        public double Height { get; set; } = 120;
        public string Text { get; set; } = "New note";
        public string? Color { get; set; }
        public string Description { get; set; } = "";
        public Guid? RegionId { get; set; }
        public GraphTransitionKey? Transition { get; set; }
        public double FallbackX { get; set; }
        public double FallbackY { get; set; }
        public bool Collapsed { get; set; }
        public bool Emphasized { get; set; }

        internal GraphNote Copy()
        {
            var copy = (GraphNote)MemberwiseClone();
            copy.Members = (Guid[]?)Members?.Clone() ?? [];
            return copy;
        }
    }
}
