using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using RenPyVisualScriptMVVM.Modules.Editors.Models;
using RenPyVisualScriptMVVM.Modules.Editors.Services;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Models;

public sealed record StoryFile(Guid Id, string Path, ScriptDocument? Document);
public sealed record FileSection(Guid Id, StoryFile File);
public sealed record SourceFragment(StoryFile File, int FirstLine, int LastLine);
public enum StoryNodeKind { Label, Python }
public enum PortDirection { Input, Output }
public sealed record StoryPort(Guid Id, Guid NodeId, PortDirection Direction);

public sealed class StoryGraphNode
{
    public Guid Id { get; }
    public StoryNodeKind Kind { get; }
    public FileSection Section { get; }
    public SourceFragment Source { get; }
    public LabelOutlineItem? Label { get; }
    public StoryGraphNode? EnclosingLabel { get; }
    private readonly List<StoryPort> _ports = new();
    public IReadOnlyList<StoryPort> Ports { get; }
    public StoryPort Input { get; }
    public StoryPort Output { get; }

    internal StoryGraphNode(Guid id, StoryNodeKind kind, FileSection section, SourceFragment source,
        LabelOutlineItem? label, StoryGraphNode? enclosingLabel)
    {
        (Id, Kind, Section, Source, Label, EnclosingLabel) = (id, kind, section, source, label, enclosingLabel);
        Ports = _ports.AsReadOnly();
        Input = AddPort(StoryGraphModel.StableId(id, "input"), PortDirection.Input);
        Output = AddPort(StoryGraphModel.StableId(id, "output"), PortDirection.Output);
    }

    internal StoryPort AddPort(Guid id, PortDirection direction)
    {
        var port = new StoryPort(id, Id, direction);
        _ports.Add(port);
        return port;
    }

    internal StoryPort ReplaceChoicePort(StoryPort port, Guid id)
    {
        var replacement = port with { Id = id };
        _ports[_ports.FindIndex(item => ReferenceEquals(item, port))] = replacement;
        return replacement;
    }
}

public sealed record StoryTransition(Guid Id, StoryPort Output, StoryPort? Input, SourceFragment Source,
    StructureLinkItem Link);

// Immutable projection of one parsed revision. Layout supplies identities and section membership only.
public sealed class StoryGraphModel
{
    public IReadOnlyList<StoryFile> Files { get; }
    public IReadOnlyList<FileSection> Sections { get; }
    public IReadOnlyList<StoryGraphNode> Nodes { get; }
    public IReadOnlyList<StoryTransition> Transitions { get; }

    private StoryGraphModel(List<FileSection> sections, List<StoryGraphNode> nodes, List<StoryTransition> transitions)
    {
        Sections = sections.AsReadOnly();
        Files = sections.Select(section => section.File).DistinctBy(file => file.Id).ToArray();
        Nodes = nodes.AsReadOnly();
        Transitions = transitions.AsReadOnly();
    }

    internal static Guid StableId(Guid owner, string key) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"{owner:N}\0{key}")).AsSpan(0, 16));

    internal static string FragmentFingerprint(string text) => ScriptDocument.ComputeHash(Encoding.UTF8.GetBytes(text));

    private static bool CanUsePythonSource(StructureLinkItem link) =>
        link.TransferKind is "jump" or "call" && link.Kind != "fallthrough" && link.ScreenName is null;

    internal static StoryGraphModel Create(ProjectStructureSnapshot snapshot, GraphViewState layout,
        Dictionary<Guid, GraphNodePosition> restoredPositions, StoryGraphModel? previous = null)
    {
        var sections = new List<FileSection>();
        var nodes = new List<StoryGraphNode>();
        var transitions = new List<StoryTransition>();
        var documents = snapshot.Documents.Where(document => document.IsStoryFile).ToDictionary(document => document.Path);
        var explicitPythonIds = documents.Values.Where(document => document.Text.Contains(ScriptDocument.GraphPythonMarker, StringComparison.Ordinal))
            .SelectMany(document => document.Statements.Select(document.GetGraphPythonId))
            .OfType<Guid>().ToLookup(id => id);
        var labelsByPath = snapshot.Labels.ToLookup(label => label.FilePath);
        var labelNames = snapshot.Labels.ToLookup(label => label.Name);
        var regions = layout.Regions.ToLookup(region => region.Path);
        var positions = layout.NodePositions.Where(position => position.ConnectorKey is null)
            .ToLookup(position => (position.SourcePath, position.NodeTitle));
        var transferLinesByFile = snapshot.Links.Where(CanUsePythonSource)
            .ToLookup(link => link.FileName, link => link.TransferLine, StringComparer.Ordinal);
        var pythonPositions = layout.NodePositions.Where(position =>
                position.ConnectorKey?.StartsWith("python:", StringComparison.Ordinal) == true)
            .ToLookup(position => position.NodeId);
        var savedFragments = pythonPositions.SelectMany(group => group).Where(position => position.SourceFingerprint is not null)
            .ToLookup(position => (position.SourcePath, position.SourceFingerprint));
        var occurrences = new Dictionary<(Guid, string), int>();
        Guid NextId(Guid owner, string key)
        {
            var ordinal = occurrences.GetValueOrDefault((owner, key));
            occurrences[(owner, key)] = ordinal + 1;
            return StableId(owner, $"{key}\0{ordinal}");
        }

        var pythonAt = new Dictionary<(string Path, int Line), StoryGraphNode>();
        var statementEnds = new Dictionary<(string Path, int Line), int>();
        var sourceLines = new Dictionary<ScriptDocument, string[]>();
        string Text(SourceFragment fragment)
        {
            if (fragment.File.Document is not { } document)
                return "";
            if (!sourceLines.TryGetValue(document, out var lines))
                sourceLines[document] = lines = Regex.Split(document.Text, "\r\n|\r|\n");
            return string.Join("\n", lines.Skip(fragment.FirstLine - 1).Take(fragment.LastLine - fragment.FirstLine + 1));
        }
        var previousFiles = previous?.Files.ToLookup(file => file.Id);
        var previousPython = previous?.Nodes.Where(node => node.Kind == StoryNodeKind.Python)
            .ToLookup(node => (node.Source.File.Id, Owner: node.EnclosingLabel?.Id, Text(node.Source)));
        foreach (var path in documents.Keys.Union(labelsByPath.Select(group => group.Key)).Order(StringComparer.Ordinal))
        {
            var saved = regions[path].ToArray();
            var fileId = saved.FirstOrDefault()?.DocumentId ?? StableId(Guid.Empty, "file:" + path);
            var file = new StoryFile(fileId, path, documents.GetValueOrDefault(path));
            var fileSections = saved.Select(region => new FileSection(region.SectionId, file)).ToList();
            if (fileSections.Count == 0)
                fileSections.Add(new FileSection(StableId(fileId, "section"), file));
            sections.AddRange(fileSections);
            var bySection = fileSections.ToDictionary(section => section.Id);
            var labelsAt = new Dictionary<int, StoryGraphNode>();
            var localNames = labelsByPath[path].ToLookup(label => label.Name);
            foreach (var label in labelsByPath[path].OrderBy(label => label.Line))
            {
                var candidates = positions[(path, label.Name)].ToArray();
                if (candidates.Length == 0 && labelNames[label.Name].Count() == 1)
                    candidates = positions[(null, label.Name)].ToArray();
                var position = candidates.Length == 1 && localNames[label.Name].Count() == 1
                    ? candidates[0] : candidates.FirstOrDefault(item => item.SourceLine == label.Line);
                var id = NextId(fileId, "label:" + label.Name);
                id = layout.NewLabelIdentities.GetValueOrDefault((path, label.Line), id);
                if (position is { NodeId: var savedId } && savedId != Guid.Empty)
                    id = savedId;
                if (position != null)
                    restoredPositions.Add(id, position);
                var section = bySection.GetValueOrDefault(position?.SectionId ?? Guid.Empty) ?? fileSections[0];
                var node = new StoryGraphNode(id, StoryNodeKind.Label, section,
                    new SourceFragment(file, label.Line, label.EndLine), label, null);
                labelsAt.Add(label.Line, node);
                nodes.Add(node);
            }

            var statements = file.Document?.Statements ?? [];
            foreach (var statement in statements)
                statementEnds[(path, statement.Line)] = statement.EndLine;
            var transferLines = transferLinesByFile[path].ToHashSet();
            if (transferLines.Count == 0 && file.Document?.Text.Contains(ScriptDocument.GraphPythonMarker, StringComparison.Ordinal) != true)
                continue;

            StoryGraphNode? owner = null;
            var fragments = new List<(Guid Id, StoryGraphNode? Owner, SourceFragment Source, int[] Transfers, string Text, bool Explicit)>();
            for (int i = 0; i < statements.Count; i++)
            {
                var statement = statements[i];
                if (labelsAt.TryGetValue(statement.Line, out var label))
                    owner = label;
                if (owner is not null && statement.Line > owner.Source.LastLine)
                    owner = null;
                var explicitId = file.Document?.GetGraphPythonId(statement);
                var isExplicit = explicitId is { } marked && explicitPythonIds[marked].Count() == 1;
                if (owner is null && !isExplicit)
                    continue;
                var block = ScriptDocument.IsPythonBlock(statement);
                if (!block && !statement.Code.StartsWith('$'))
                    continue;
                var end = i;
                while (block && end + 1 < statements.Count && statements[end + 1].Indent > statement.Indent)
                    end++;
                var id = isExplicit ? explicitId!.Value : NextId(owner!.Id, block ? "python:block" : "python:line");
                var transfers = statements.Skip(i).Take(end - i + 1).Where(item =>
                    transferLines.Contains(item.Line) && RenPyStructureReader.IsPythonTransfer(item)).Select(item => item.Line).ToArray();
                if (transfers.Length > 0 || isExplicit)
                {
                    var fragment = new SourceFragment(file, statement.Line, statements[end].EndLine);
                    fragments.Add((id, owner, fragment, transfers, Text(fragment), isExplicit));
                }
                i = end;
            }
            var signatures = fragments.ToLookup(fragment => (fragment.Owner?.Id, fragment.Text));
            var bodies = fragments.ToLookup(fragment => fragment.Text, StringComparer.Ordinal);
            var oldFile = previousFiles?[fileId].FirstOrDefault();
            foreach (var fragment in fragments)
            {
                var id = fragment.Id;
                var signature = (fragment.Owner?.Id, fragment.Text);
                var matches = previousPython?[(fileId, signature.Item1, signature.Text)].Take(2).ToArray();
                var fingerprint = FragmentFingerprint(fragment.Text);
                var candidates = savedFragments[(path, fingerprint)].ToArray();
                var exact = candidates.FirstOrDefault(position => position.SourceRevision == file.Document?.Hash &&
                    position.SourceLine == fragment.Source.FirstLine);
                if (fragment.Explicit)
                    id = fragment.Id;
                else if (exact is { NodeId: var savedId } && savedId != Guid.Empty)
                    id = savedId;
                else if (matches is { Length: 1 } && signatures[signature].Count() == 1)
                    id = matches[0].Id;
                else if (oldFile is not null && oldFile.Document?.Hash != file.Document?.Hash)
                    id = StableId(id, $"python-revision:{file.Document?.Hash}");
                else if (oldFile is not null && previousPython is not null)
                    id = previousPython[(fileId, signature.Item1, signature.Text)].FirstOrDefault(node =>
                        node.Source.FirstLine == fragment.Source.FirstLine)?.Id ?? id;
                else if (previous is null)
                {
                    var savedFragment = candidates.Length == 1 && bodies[fragment.Text].Count() == 1 ? candidates[0] : null;
                    if (savedFragment is not null && savedFragment.NodeId != Guid.Empty)
                        id = savedFragment.NodeId;
                    else if (pythonPositions[id].Any(position => position.SourceFingerprint is not null))
                        id = StableId(id, $"python-revision:{file.Document?.Hash}");
                }
                var position = pythonPositions[id].FirstOrDefault();
                var section = bySection.GetValueOrDefault(position?.SectionId ?? Guid.Empty) ?? fragment.Owner?.Section ?? fileSections[0];
                var python = new StoryGraphNode(id, StoryNodeKind.Python, section, fragment.Source, null, fragment.Owner);
                nodes.Add(python);
                foreach (var line in fragment.Transfers)
                    pythonAt[(path, line)] = python;
            }
        }

        var byName = nodes.Where(node => node.Label != null).ToLookup(node => node.Label!.Name);
        var choices = new Dictionary<(Guid Node, int ChoiceLine), StoryPort>();
        foreach (var link in snapshot.Links)
        {
            var source = byName[link.Source].FirstOrDefault(node => node.Source.File.Path == link.FileName &&
                node.Source.FirstLine <= link.Line && node.Source.LastLine >= link.Line);
            if (source is null)
                continue;
            if (CanUsePythonSource(link))
                source = pythonAt.GetValueOrDefault((link.FileName, link.TransferLine)) ?? source;
            var targets = byName[link.Target].Take(2).ToArray();
            var variant = link.Kind == "menu" || link.MenuName != null ? link.Description : link.ScreenName;
            var id = NextId(source.Id, $"edge:{link.Kind}\0{link.TransferKind}\0{link.MenuName}\0{variant}");
            var output = source.Output;
            if (link.Kind == "menu" || link.TransferLine != link.Line)
            {
                var choice = (source.Id, link.Line);
                if (!choices.TryGetValue(choice, out output))
                    choices[choice] = output = source.AddPort(NextId(source.Id, $"choice:{link.MenuName}\0{link.Description}"), PortDirection.Output);
            }
            transitions.Add(new StoryTransition(id, output, targets.Length == 1 ? targets[0].Input : null,
                new SourceFragment(source.Source.File, link.TransferLine,
                    statementEnds.GetValueOrDefault((link.FileName, link.TransferLine), link.TransferLine)), link));
        }
        if (previous is not null)
            ReconcileTransitions(nodes, transitions, previous);
        return new StoryGraphModel(sections, nodes, transitions);
    }

    private static void ReconcileTransitions(List<StoryGraphNode> nodes, List<StoryTransition> transitions, StoryGraphModel previous)
    {
        static (Guid Source, Guid? Target, string? Unresolved, string Kind, string? Transfer, string? Menu, string? Variant)
            Key(StoryTransition transition)
        {
            var link = transition.Link;
            var variant = link.MenuName is not null || link.Kind == "menu" || link.TransferLine != link.Line
                ? link.Description : link.Kind == "branch" ? link.Description.Split('→', 2)[0].Trim() : link.ScreenName;
            return (transition.Output.NodeId, transition.Input?.NodeId, transition.Input is null ? link.Target : null,
                link.Kind, link.TransferKind, link.MenuName, variant);
        }

        var owners = nodes.ToDictionary(node => node.Id);
        var old = previous.Transitions.ToLookup(Key);
        var current = transitions.ToLookup(Key);
        var matches = new Dictionary<Guid, StoryTransition>();
        foreach (var transition in transitions)
        {
            var key = Key(transition);
            var before = old[key].ToArray();
            if (before.Length == 1 && current[key].Count() == 1)
                matches.Add(transition.Id, before[0]);
            else
            {
                var exact = before.Where(item => item.Source.File.Document?.Hash == transition.Source.File.Document?.Hash &&
                    item.Source.FirstLine == transition.Source.FirstLine && item.Link.Line == transition.Link.Line).Take(2).ToArray();
                if (exact.Length == 1 && !matches.Values.Any(item => item.Id == exact[0].Id))
                    matches.Add(transition.Id, exact[0]);
            }
        }

        var choices = transitions.Where(transition => transition.Output != owners[transition.Output.NodeId].Output)
            .GroupBy(transition => transition.Output).ToArray();
        var claims = choices.Select(group => (group.Key, Ids: group.Where(transition => matches.ContainsKey(transition.Id))
            .Select(transition => matches[transition.Id].Output.Id).Distinct().Take(2).ToArray()))
            .Where(item => item.Ids.Length == 1).ToLookup(item => item.Ids[0], item => item.Key);
        var claimed = claims.Where(group => group.Count() == 1).ToDictionary(group => group.First(), group => group.Key);
        var reservedPorts = claimed.Values.ToHashSet();
        var ports = new Dictionary<StoryPort, StoryPort>();
        foreach (var choice in choices)
        {
            var port = choice.Key;
            var id = claimed.TryGetValue(port, out var retained) ? retained :
                reservedPorts.Contains(port.Id) || choice.All(transition => !matches.ContainsKey(transition.Id)) &&
                choice.Any(transition => old[Key(transition)].Any())
                    ? StableId(port.Id, "choice-revision:" + choice.First().Source.File.Document?.Hash) : port.Id;
            if (id != port.Id)
                ports.Add(port, owners[port.NodeId].ReplaceChoicePort(port, id));
        }
        var reservedEdges = matches.Values.Select(transition => transition.Id).ToHashSet();
        for (var index = 0; index < transitions.Count; index++)
        {
            var transition = transitions[index];
            var id = matches.TryGetValue(transition.Id, out var before) ? before.Id :
                reservedEdges.Contains(transition.Id) || old[Key(transition)].Any()
                    ? StableId(transition.Id, "edge-revision:" + transition.Source.File.Document?.Hash) : transition.Id;
            transitions[index] = transition with { Id = id, Output = ports.GetValueOrDefault(transition.Output, transition.Output) };
        }
    }
}
