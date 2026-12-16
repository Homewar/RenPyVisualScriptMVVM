using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;

public partial class GraphCanvas
{
    private HashSet<Guid> _warningSections = [];
    internal int VisibleCardCount => _shownNodes.Count(node => !node.IsLinkConnector);
    internal int VisibleSectionCount => Regions.Count(IsStoryRegionShown);
    internal int PhysicalFileCount => Regions.Where(IsPhysicalRegion).Select(region => region.DocumentId).Distinct().Count();
    internal int VisibleFileCount => Regions.Where(region => IsPhysicalRegion(region) && IsStoryRegionShown(region))
        .Select(region => region.DocumentId).Distinct().Count();

    private static bool IsPhysicalRegion(GraphFileRegion region) => !region.PendingCreate && !region.Missing;

    internal Node? PreviewCardAt(Point screen) =>
        !IsGeometryGesture && _gesturePointer is null && HitTestNode(ToWorld(screen), out var node) && node is { IsLabel: true }
            ? node : null;

    internal void RevealNodeSection(Node node)
    {
        if (Regions.Find(region => region.SectionId == node.AssignedSection) is { } section && IsFolded(section))
            ToggleSection(section);
    }

    internal void SetDiagnosticSections(IEnumerable<Node> warnings)
    {
        var sections = warnings.Select(node => node.AssignedSection).OfType<Guid>().ToHashSet();
        if (_warningSections.SetEquals(sections))
            return;
        _warningSections = sections;
        RebuildChildren();
    }
}
