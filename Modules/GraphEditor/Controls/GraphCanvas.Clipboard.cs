using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;

public partial class GraphCanvas
{
    internal sealed record SceneClipboardItem(
        string Title, Point Position, Size Size, Guid? Section, GraphSceneCopy? Copy,
        string[] Body, string[] Tags, ClipboardTransition[] Transitions);

    internal sealed record ClipboardTransition(Guid Target, Editors.Models.StructureLinkItem? Source);

    internal Node[] SelectedScenes() => _selectedNodes.Where(node => !IsDerivedNode(node)).ToArray();

    internal SceneClipboardItem[] CaptureScenes(Func<Node, GraphSceneCopy?> describeCopy)
    {
        var outgoing = Edges.ToLookup(edge => edge.Start);
        return _selectedNodes.Where(node => !IsDerivedNode(node)).OrderBy(node => node.Y).ThenBy(node => node.X)
            .Select(node => new SceneClipboardItem(node.Title, node.Position, node.Size, node.AssignedSection,
                node.CopySource ?? describeCopy(node), node.BodyLines.ToArray(), node.Tags.ToArray(),
                outgoing[node].Where(edge => !IsDerivedNode(edge.End))
                    .Select(edge => new ClipboardTransition(edge.End.NodeId, edge.SourceLink)).ToArray()))
            .ToArray();
    }

    internal int PasteScenes(IReadOnlyList<SceneClipboardItem> items, bool duplicate)
    {
        if (items.Count == 0)
        {
            GeometryRejected?.Invoke("Скопируйте сцены в буфер графа.");
            return 0;
        }

        var available = Regions.Where(region => !region.Hidden && !region.Missing).ToDictionary(region => region.SectionId);
        var destination = duplicate ? null : _selectedNode?.AssignedSection ??
            available.Values.FirstOrDefault(region => region.DocumentId == _isolatedDocument)?.SectionId;
        if (items.Any(item => (destination ?? item.Section) is not { } target || !available.ContainsKey(target)))
        {
            GeometryRejected?.Invoke("Выберите доступный файл для вставки.");
            return 0;
        }

        var names = Nodes.SelectMany(node => new[] { node.Title, node.OriginalName }).ToHashSet(StringComparer.Ordinal);
        var bounds = items.Select(item => new Rect(item.Position.X - item.Size.Width / 2,
            item.Position.Y - item.Size.Height / 2, item.Size.Width, item.Size.Height)).Aggregate((left, right) => left.Union(right));
        var origin = duplicate ? bounds.TopLeft + new Vector(0, bounds.Height + 28) : WorldViewport.Center;
        var offset = origin - bounds.TopLeft;

        var created = items.Select(item =>
        {
            var stem = item.Title.TrimStart('_');
            var prefix = (stem.Length > 0 ? stem : "scene") + "_copy";
            var title = prefix;
            for (var index = 2; !names.Add(title); index++)
                title = prefix + index;
            return new Node
            {
                Title = title,
                X = item.Position.X + offset.X,
                Y = item.Position.Y + offset.Y,
                Size = item.Size,
                CopySource = item.Copy,
                BodyLines = item.Body.ToList(),
                Tags = item.Tags.ToArray(),
                IsGeneratedManually = true,
                TargetDocumentId = available[(destination ?? item.Section)!.Value].DocumentId,
                SectionId = destination ?? item.Section
            };
        }).ToArray();

        var plan = PlanPlacement(created.ToDictionary(node => node, node => node.Bounds),
            StoryGeometry.Axis.From(new Vector(0, 1)), push: false, out var error);
        if (plan is null)
        {
            CommitGeometry(null, error);
            return 0;
        }

        BeginRegionEdit();
        var originalNodes = Nodes.ToLookup(node => node.NodeId);
        for (var index = 0; index < created.Length; index++)
        {
            var node = created[index];
            Nodes.Add(node);
            foreach (var transition in items[index].Transitions)
            {
                var target = originalNodes[transition.Target].Take(2).ToArray();
                if (target.Length == 1)
                    Edges.Add(new Edge(node, target[0]) { SourceLink = transition.Source });
            }
        }

        AddToCurrentChapter(created);
        _isolatedNodes?.UnionWith(created.Select(node => node.NodeId));
        _selectedNodes.Clear();
        _selectedNodes.UnionWith(created);
        _selectedNode = created[0];
        _selectedEdge = null;
        _selectedNote = null;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        CommitGeometry(plan, null);
        FocusWorldPoint(created[0].Position);
        return created.Length;
    }
}
