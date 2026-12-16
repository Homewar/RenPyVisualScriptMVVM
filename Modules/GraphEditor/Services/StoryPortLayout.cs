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
        public bool Right => Center.X > Node.X;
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

    internal bool TryGetPorts(Edge edge, out Port output, out Port input)
    {
        var hasOutput = _outputs.TryGetValue(edge, out output);
        return _inputs.TryGetValue(edge, out input) && hasOutput;
    }

    private static double FirstSlot(Node node) => node.IsLinkConnector ? 30 : 43;
    internal static double SlotY(Port port) => SlotY(port.Node, port.Slot);
    private static double SlotY(Node node, int slot) => FirstSlot(node) + slot * Pitch;
    private static bool AddFreeOutput(Node node, int outputCount) => node.IsLabel || node.IsPython && outputCount == 0;

    public static void Measure(IReadOnlyCollection<Node> nodes, IReadOnlyCollection<Edge> edges)
    {
        var outgoing = edges.ToLookup(edge => edge.DisplayStart);
        var incoming = edges.ToLookup(edge => edge.End);
        foreach (var node in nodes)
            Measure(node, incoming[node].Count(), outgoing[node].Count() + node.UnconnectedOutputs.Count);
        ReserveReturnRows(edges);
    }

    private static void ReserveReturnRows(IEnumerable<Edge> edges)
    {
        // A menu can send several choices back to one scene. Give the receiving
        // sockets the full vertical range of the choices, even with gaps between them.
        foreach (var group in edges.Where(e => e.DisplayStart.IsLinkConnector && e.End.IsLabel)
                     .GroupBy(e => (Menu: e.DisplayStart, Target: e.End)))
            if (group.Count() >= 3)
                group.Key.Target.PortHeight = Math.Max(group.Key.Target.PortHeight, group.Key.Menu.Size.Height);
    }

    private static void Measure(Node node, int inputs, int outputs)
    {
        // Both directions may need the same side after a move. Reserve room before layout.
        var count = Math.Max(inputs, node.IsLinkConnector ? 0 : 1) + outputs + (AddFreeOutput(node, outputs) ? 1 : 0);
        var footer = node.IsLinkConnector ? 32 : 14;
        node.PortHeight = count == 0 ? 0 : FirstSlot(node) + (count - 1) * Pitch + footer;
    }

    public static StoryPortLayout Build(IReadOnlyCollection<Node> nodes, IReadOnlyCollection<Edge> edges, bool measure = true)
    {
        var layout = new StoryPortLayout();
        var outgoing = edges.ToLookup(edge => edge.DisplayStart);
        var incoming = edges.ToLookup(edge => edge.End);
        if (measure)
        {
            foreach (var node in nodes)
                Measure(node, incoming[node].Count(), outgoing[node].Count() + node.UnconnectedOutputs.Count);
            ReserveReturnRows(edges);
        }
        foreach (var node in nodes)
        {
            var inputs = incoming[node].ToArray();
            var outputs = outgoing[node].Select(edge => (Edge: (Edge?)edge, Link: edge.DisplayLink))
                .Concat(node.UnconnectedOutputs.Select(transition => (Edge: (Edge?)null, Link: (StructureLinkItem?)transition.Link)))
                .OrderBy(item => item.Link?.Line ?? int.MaxValue)
                .ThenBy(item => item.Link?.TransferLine ?? int.MaxValue).ToArray();
            var ports = new List<Port>();
            // Put menu inputs above the choices so a return doesn't cross the entire list.
            var firstOutput = node.IsLinkConnector ? inputs.Length : 0;
            for (var index = 0; index < outputs.Length; index++)
            {
                var (edge, link) = outputs[index];
                var port = Add(false, edge is null || !FacesLeft(edge), firstOutput + index, edge, link);
                if (edge is not null)
                    layout._outputs.Add(edge, port);
            }
            var freeOutput = AddFreeOutput(node, outputs.Length);

            var occupied = ports.Select(port => (port.Right, port.Slot)).ToHashSet();
            var left = 0;
            var right = 0;
            foreach (var edge in inputs)
                layout._inputs.Add(edge, AddInput(FacesLeft(edge), edge));
            if (inputs.Length == 0 && !node.IsLinkConnector)
                AddInput(false, null);
            if (freeOutput)
                Add(false, true, Math.Max(right, outputs.Length), null, null);
            layout._ports.Add(node, ports.ToArray());

            Port AddInput(bool onRight, Edge? edge)
            {
                ref var slot = ref (onRight ? ref right : ref left);
                while (occupied.Contains((onRight, slot)))
                    slot++;
                return Add(true, onRight, slot++, edge, edge?.DisplayLink);
            }

            Port Add(bool incoming, bool onRight, int index, Edge? edge, StructureLinkItem? link)
            {
                var center = new Point(onRight ? node.RightPoint.X : node.LeftPoint.X,
                    node.UpPoint.Y + SlotY(node, index));
                var port = new Port(node, incoming, center, index, edge, link);
                ports.Add(port);
                return port;
            }
        }
        layout.AlignFacingPorts(incoming: true);
        layout.AlignFacingPorts(incoming: false);
        return layout;
    }

    private void AlignFacingPorts(bool incoming)
    {
        var opposite = incoming ? _outputs : _inputs;
        foreach (var (node, ports) in _ports)
        {
            if (!incoming && node.IsLinkConnector)
                continue;
            foreach (var side in Enumerable.Range(0, ports.Length).GroupBy(i => ports[i].Right))
            {
                var indices = side.OrderBy(i => ports[i].Slot).ToArray();
                if (incoming)
                {
                    // Incoming sockets have no caption. Match their order to the actual
                    // source heights so merging branches don't cross at the destination.
                    var sockets = indices.Where(i => ports[i].Incoming && ports[i].Edge is not null).ToArray();
                    if (sockets.Length > 1)
                    {
                        var ordered = sockets.Select(i => ports[i].Edge!)
                            .OrderBy(edge => _outputs[edge].Center.Y).ToArray();
                        for (var i = 0; i < sockets.Length; i++)
                        {
                            ref var input = ref ports[sockets[i]];
                            var edge = ordered[i];
                            input = input with { Edge = edge, Link = edge.DisplayLink };
                            _inputs[edge] = input;
                        }
                    }
                }
                var targets = new double[indices.Length];
                var limit = node.DownPoint.Y - (node.IsLinkConnector ? 32 : 14);
                // Reserve space below each port before moving it. Captions and the
                // opposite direction stay fixed, while a spare socket can slide.
                for (var i = indices.Length - 1; i >= 0; i--)
                {
                    var port = ports[indices[i]];
                    if (port.Incoming == incoming && port.Edge is { } edge &&
                        port.MenuCaption is null && opposite.TryGetValue(edge, out var other) &&
                        other.Right != port.Right && (port.Right ? other.Center.X > port.Center.X : other.Center.X < port.Center.X))
                        targets[i] = Math.Min(limit, other.Center.Y);
                    else if (port.IsFree)
                        targets[i] = Math.Min(limit, port.Center.Y);
                    else
                    {
                        targets[i] = double.NaN;
                        limit = port.Center.Y;
                    }
                    limit -= Pitch;
                }

                var next = node.UpPoint.Y + FirstSlot(node);
                for (var i = 0; i < indices.Length; i++)
                {
                    ref var port = ref ports[indices[i]];
                    var y = double.IsNaN(targets[i]) ? port.Center.Y : Math.Max(next, targets[i]);
                    if (y != port.Center.Y)
                    {
                        port = port with { Center = new Point(port.Center.X, y) };
                        if (port.Edge is { } edge)
                            (port.Incoming ? _inputs : _outputs)[edge] = port;
                    }
                    next = y + Pitch;
                }
            }
        }
    }

    private static bool FacesLeft(Edge edge) => edge.End.RightPoint.X < edge.DisplayStart.LeftPoint.X;
}
