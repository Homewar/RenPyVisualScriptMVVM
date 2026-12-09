using RenPyVisualScriptMVVM.Core.Models;
using System;
using System.Collections.Generic;
using RenPyVisualScriptMVVM.Modules.Editors.Services;

namespace RenPyVisualScriptMVVM.Modules.Editors.Models;

public sealed class ProjectStructureSnapshot
{
    public ScriptSymbolIndex? Symbols { get; init; }
    public IReadOnlyList<ScriptDocument> Documents { get; init; } = Array.Empty<ScriptDocument>();
    public IReadOnlyList<Character> Characters { get; }
    public IReadOnlyList<LabelOutlineItem> Labels { get; }
    public IReadOnlyList<StructureLinkItem> Links { get; }

    public ProjectStructureSnapshot(
        IReadOnlyList<Character> characters,
        IReadOnlyList<LabelOutlineItem> labels,
        IReadOnlyList<StructureLinkItem> links)
    {
        Characters = characters;
        Labels = labels;
        Links = links;
    }
}
