using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using RenPyVisualScriptMVVM.Modules.Editors.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

internal sealed class StoryPortLayout
{
    internal readonly record struct Port(Node Node, bool Incoming, Point Center, int Slot, Edge? Edge, StructureLinkItem? Link)
    {
        public bool IsFree => Edge is null && Link is null;
        public string? MenuCaption => !Incoming && Link is { } link && Edge?.End.IsMenuConnector != true &&
            (link.Kind == "menu" || link.MenuName is not null ||
             link.Kind == "dynamic" && link.GroupLine != link.Line && link.TransferLine != link.Line)
            ? link.Description : null;
        public Rect HitBounds => new(Center.X - HitSize / 2, Center.Y - HitSize / 2, HitSize, HitSize);
        public double Stub => 20 + Slot % 6 * 6;
    }

    private const double Pitch = 18;
    private const double HitSize = 14;
    private readonly Dictionary<Node, Port[]> _ports = new();
    private readonly Dictionary<Edge, Port> _outputs = new();
    private readonly Dictionary<Edge, Port> _inputs = new();

    public IReadOnlyList<Port> this[Node node] => _ports.GetValueOrDefault(node) ?? [];
    public Port Output(Edge edge) => _outputs[edge];
    public Port Input(Edge edge) => _inputs[edge];

    private static double FirstSlot(Node node) => node.IsLinkConnector ? 30 : 43;
    private static bool AddFreeOutput(Node node, int outputCount) => node.IsLabel || node.IsPython && outputCount == 0;

    public static void Measure(IReadOnlyCollection<Node> nodes, IReadOnlyCollection<Edge> edges)
    {
        var outgoing = edges.ToLookup(edge => edge.DisplayStart);
        var incoming = edges.ToLookup(edge => edge.End);
        foreach (var node in nodes)
            Measure(node, incoming[node].Count(), outgoing[node].Count() + node.UnconnectedOutputs.Count);
    }

    private static void Measure(Node node, int inputs, int outputs)
    {
        var count = Math.Max(inputs, outputs + (AddFreeOutput(node, outputs) ? 1 : 0));
        node.PortHeight = count == 0 ? 0 : FirstSlot(node) + (count - 1) * Pitch + 32;
    }

    public static StoryPortLayout Build(IReadOnlyCollection<Node> nodes, IReadOnlyCollection<Edge> edges)
    {
        var layout = new StoryPortLayout();
        var outgoing = edges.ToLookup(edge => edge.DisplayStart);
        var incoming = edges.ToLookup(edge => edge.End);
        foreach (var node in nodes)
        {
            var inputs = incoming[node].ToArray();
            var outputs = outgoing[node].Select(edge => (Edge: (Edge?)edge, Link: edge.DisplayLink))
                .Concat(node.UnconnectedOutputs.Select(transition => (Edge: (Edge?)null, Link: (StructureLinkItem?)transition.Link)))
                .OrderBy(item => item.Link?.Line ?? int.MaxValue)
                .ThenBy(item => item.Link?.TransferLine ?? int.MaxValue).ToArray();
            Measure(node, inputs.Length, outputs.Length);
            var ports = new List<Port>();
            for (var index = 0; index < inputs.Length; index++)
            {
                var edge = inputs[index];
                layout._inputs.Add(edge, Add(incoming: true, index, edge, edge.DisplayLink));
            }
            if (inputs.Length == 0 && !node.IsLinkConnector)
                Add(incoming: true, 0, null, null);
            for (var index = 0; index < outputs.Length; index++)
            {
                var (edge, link) = outputs[index];
                var port = Add(incoming: false, index, edge, link);
                if (edge is not null)
                    layout._outputs.Add(edge, port);
            }
            if (AddFreeOutput(node, outputs.Length))
                Add(incoming: false, outputs.Length, null, null);
            layout._ports.Add(node, ports.ToArray());

            Port Add(bool incoming, int index, Edge? edge, StructureLinkItem? link)
            {
                var center = new Point(incoming ? node.LeftPoint.X : node.RightPoint.X,
                    node.UpPoint.Y + FirstSlot(node) + index * Pitch);
                var port = new Port(node, incoming, center, index, edge, link);
                ports.Add(port);
                return port;
            }
        }
        return layout;
    }
}
