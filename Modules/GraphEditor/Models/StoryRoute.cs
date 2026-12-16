using System.Collections.Generic;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Models
{
    public sealed class StoryRoute
    {
        public string Name { get; set; } = string.Empty;
        [System.Text.Json.Serialization.JsonIgnore]
        public int? AutomaticNumber => Name.StartsWith("route ", System.StringComparison.Ordinal)
            && int.TryParse(Name[6..], out var number) && Name == $"route {number}" ? number : null;
        [System.Text.Json.Serialization.JsonIgnore]
        public string DisplayName => AutomaticNumber is { } number ? $"Маршрут {number}" : Name;
        public List<string> NodeTitles { get; set; } = new();
    }
}
