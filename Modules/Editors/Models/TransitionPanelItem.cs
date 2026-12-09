using System.Collections.Generic;
using System.Linq;

namespace RenPyVisualScriptMVVM.Modules.Editors.Models;

public sealed class TransitionPanelItem
{
    public string Kind { get; }
    public string Icon => Kind == "call" ? "call" : IsMenuGroup || IsBranchGroup ? "branch" : "jump";
    public string MissingTargets { get; private set; } = "";
    public bool HasMissingTargets => MissingTargets.Length > 0;

    public void UpdateMissingTargets(ISet<string> knownLabels)
    {
        var targets = ShowTarget ? new[] { Target } : Choices.Select(choice => choice.Target);
        MissingTargets = string.Join(", ", targets.Where(target => target.Length > 0 &&
            target != "(inline branch)" && !knownLabels.Contains(target)).Distinct());
    }
    public string Source { get; }
    public string FileName { get; }
    public int Line { get; }
    public string Description { get; }
    public string Target { get; }
    public IReadOnlyList<StructureLinkItem> Choices { get; }
    public bool IsMenuGroup => Choices.Count > 0 && string.Equals(Kind, "menu", System.StringComparison.OrdinalIgnoreCase);
    public bool IsBranchGroup => Choices.Count > 0 && string.Equals(Kind, "branch", System.StringComparison.OrdinalIgnoreCase);
    public bool ShowTarget => Choices.Count == 0;

    public TransitionPanelItem(StructureLinkItem link)
    {
        Kind = link.Kind;
        Source = link.Source;
        FileName = link.FileName;
        Line = link.Line;
        Description = link.Description;
        Target = link.Target;
        Choices = [];
    }

    public TransitionPanelItem(string source, string fileName, int line, IReadOnlyList<StructureLinkItem> choices)
    {
        Kind = choices.FirstOrDefault()?.Kind ?? "menu";
        Source = source;
        FileName = fileName;
        Line = line;
        Description = string.Equals(Kind, "branch", System.StringComparison.OrdinalIgnoreCase)
            ? $"{choices.Count} branches"
            : $"{choices.Count} choices";
        Target = string.Empty;
        Choices = choices.OrderBy(choice => choice.Line).ToList();
    }
}
