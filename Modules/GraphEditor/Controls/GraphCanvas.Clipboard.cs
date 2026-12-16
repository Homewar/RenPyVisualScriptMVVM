using System;
using System.Linq;
using Avalonia;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;

public partial class GraphCanvas
{
    internal enum ClipboardCommand { Copy, Cut, Duplicate }
    internal event Action<ClipboardCommand, GraphFileRegion>? SectionClipboardRequested;
    private Point? _clipboardPointer;

    internal Point ClipboardPoint => _clipboardPointer is { } point ? ToWorld(point) : WorldViewport.Center;
    internal GraphFileRegion? ClipboardRegionAt(Point point) => RegionAt(point);
    internal Node[] SelectedScenes() => _selectedNodes.Where(node => node.IsLabel).ToArray();

    internal Node[] GetClipboardCards(GraphFileRegion? region) =>
        (region is null ? Nodes.Where(_selectedNodes.Contains) : Nodes.Where(node => node.AssignedSection == region.SectionId))
        .Where(node => !node.IsLinkConnector).ToArray();

    internal GeometryPlan? PlanClipboardPlacement(GraphFileRegion target, Node[] cards, bool wholeSection, out string? error)
    {
        if (!wholeSection)
            return PlanSectionDrop(target, cards, default, out error);
        var frame = RegionBounds(target);
        var footprint = StoryGeometry.ContentBounds(frame, RegionMinimum(target), cards.Select(node => node.Bounds), keepExisting: true);
        var obstacles = Regions.Where(region => !region.Hidden).Select(RegionBounds).Concat(Nodes.Select(node => node.Bounds)).ToArray();
        var offset = StoryGeometry.NearestOffset([footprint], obstacles, StoryGeometry.NodeGap);
        error = null;
        return new GeometryPlan(cards.ToDictionary(node => node, node => StoryGeometry.Move(node.Bounds, offset)),
            new() { [target] = StoryGeometry.Move(footprint, offset) });
    }

    internal void SelectPastedCards(Guid[] ids, GraphFileRegion target)
    {
        if (Regions.Find(region => region.SectionId == target.SectionId) is { } restored && IsFolded(restored))
            ToggleSection(restored);
        var selected = Nodes.Where(node => ids.Contains(node.NodeId)).ToArray();
        _isolatedNodes?.UnionWith(ids);
        SetNodeSelection(selected, SelectionMode.Replace);
        if (selected.FirstOrDefault() is { } node && !WorldViewport.Contains(node.Bounds))
            FocusWorldPoint(node.Position);
        else if (ids.Length == 0 && !WorldViewport.Contains(RegionBounds(target)))
            FocusWorldPoint(RegionBounds(target).Center);
        Focus();
    }
}
