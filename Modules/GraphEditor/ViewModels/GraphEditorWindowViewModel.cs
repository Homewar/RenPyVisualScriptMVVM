using Avalonia;
using Avalonia.Media;
using RenPyVisualScriptMVVM.Modules.Editors.Services;
using RenPyVisualScriptMVVM.Modules.Editors.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;
using RenPyVisualScriptMVVM.Modules.Shell.ViewModels;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.ViewModels;

public sealed partial class GraphEditorWindowViewModel : BaseViewModel
{
    private static readonly Regex ImageDefinitionRegex = new(
        @"^\s*image\s+(?<name>[A-Za-z_][A-Za-z0-9_]*(?:\s+[A-Za-z_][A-Za-z0-9_]*)*)\s*=\s*(?:""(?<path_dq>[^""]+)""|'(?<path_sq>[^']+)')",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ShowSceneImageRegex = new(
        @"^\s*scene\s+(?<name>[A-Za-z_][A-Za-z0-9_]*(?:\s+[A-Za-z_][A-Za-z0-9_]*)*)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ShowSceneQuotedPathRegex = new(
        @"^\s*scene\s+(?:""(?<path_dq>[^""]+)""|'(?<path_sq>[^']+)')",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly HashSet<string> ImageCommandStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "as",
        "at",
        "behind",
        "onlayer",
        "with",
        "zorder"
    };

    private ProjectStructureSnapshot? _snapshot;
    private StoryGraphModel? _previousGraph;
    private string? _projectName;
    private Lazy<Task<Dictionary<string, string>>>? _imageIndex;

    public bool AutoLayoutNewGraphs { get; set; } = true;
    public string Title { get; private set; } = "Graph Editor";
    public string? ProjectPath { get; private set; }
    public ProjectStructureSnapshot? Snapshot => _snapshot;
    public StoryGraphModel? Graph { get; private set; }
    public event Action<IReadOnlyCollection<string>>? GraphSaved;
    public event Action<IReadOnlyCollection<string>>? ExternalDocumentsChanged;
    public event Action? SnapshotRefreshed;
    public Func<string, bool>? IsDocumentDirty { get; set; }
    internal Func<string, long>? GetBufferRevision { get; set; }
    public Func<bool>? HasPendingGraphChanges { get; set; }
    public Action? Closed { get; set; }
    public Action? CloseRequested { get; set; }
    public Action<string, string>? DocumentRenamed { get; set; }
    public Func<string, string, Task<bool>>? OpenStorySceneAsync { get; set; }
    public ProjectStructureSnapshot? PreviousSnapshot { get; private set; }
    public void LoadSnapshot(ProjectStructureSnapshot snapshot, string? projectName = null, string? projectPath = null)
    {
        _refresh?.Cancel();
        _detached = false;
        _changedPaths.Clear();
        _editorPaths.Clear();
        _observedRenames.Clear();
        _rescan = _deferred = _discardDraft = false;
        IsPreviewingSource = false;
        _sourceState = GraphSourceSynchronizer.FromSnapshot(snapshot);
        _publishedDisk = _sourceState.Disk;
        _publishedGoodDisk = _sourceState.GoodDisk;
        _readFailed = false;
        ExternalRenames = [];
        RemovedDiskDocuments = [];
        PreviousSnapshot = null;
        Graph = null;
        SetSyncStatus(_sourceState.Outdated.Count > 0
            ? $"Граф неактуален для файлов: {string.Join(", ", _sourceState.Outdated.Keys)}." : null, notify: false);
        ApplySnapshot(_sourceState.Effective, projectName, projectPath);
    }

    private void ApplySnapshot(ProjectStructureSnapshot snapshot, string? projectName, string? projectPath)
    {
        _snapshot = snapshot;
        _previousGraph = Graph;
        Graph = null;
        _projectName = projectName;
        ProjectPath = projectPath;
        _imageIndex = null;
        Title = string.IsNullOrWhiteSpace(projectName)
            ? "Graph Editor"
            : $"Graph Editor — {projectName}";

        OnPropertyChanged(nameof(Title));
    }

    public void Detach()
    {
        _detached = true;
        _refresh?.Cancel();
        CaptureSourceBuffers = null;
        CloseRequested = null;
        HasPendingGraphChanges = null;
    }

    public void ReloadSnapshot(ProjectStructureSnapshot snapshot)
    {
        LoadSnapshot(snapshot, _projectName, ProjectPath);
    }

    public void NotifyExternalDocumentsChanged(IReadOnlyCollection<string> paths) => ExternalDocumentsChanged?.Invoke(paths);

    public void NotifyGraphSaved(IReadOnlyCollection<string> updatedFiles)
    {
        GraphSaved?.Invoke(updatedFiles);
    }

    public (List<Node> nodes, List<Edge> edges) BuildGraph()
        => BuildGraph(GraphViewStateStore.Load(ProjectPath), out _);

    internal (List<Node> nodes, List<Edge> edges) BuildGraph(GraphViewState layout,
        out Dictionary<Guid, GraphNodePosition> restoredPositions)
    {
        var nodes = new List<Node>();
        var edges = new List<Edge>();
        restoredPositions = new();

        if (_snapshot is null)
            return (nodes, edges);

        Graph = StoryGraphModel.Create(_snapshot, layout, restoredPositions, _previousGraph);
        var root = ProjectPath;
        var documents = _snapshot.Documents;
        var pythonPaths = Graph.Nodes.Where(node => node.Kind == StoryNodeKind.Python)
            .Select(node => node.Source.File).DistinctBy(file => file.Path)
            .ToDictionary(file => file.Path, file => Regex.Split(file.Document?.Text ?? "", "\\r\\n|\\r|\\n"), StringComparer.Ordinal);
        var savedPython = layout.NodePositions.Where(position => position.ConnectorKey?.StartsWith("python:", StringComparison.Ordinal) == true)
            .GroupBy(position => position.NodeId).ToDictionary(group => group.Key, group => group.First());
        foreach (var semanticNode in Graph.Nodes)
        {
            var label = semanticNode.Label;
            var source = semanticNode.Source;
            var path = source.File.Path;
            var sourceFilePath = string.IsNullOrWhiteSpace(root) || Path.IsPathRooted(path)
                ? path : Path.GetFullPath(Path.Combine(root, path));

            var node = new Node
            {
                SemanticNode      = semanticNode,
                NodeId            = semanticNode.Id,
                SourceDocumentId  = semanticNode.Section.File.Id,
                TargetDocumentId  = semanticNode.Section.File.Id,
                SectionId         = semanticNode.Section.Id,
                Title             = label?.Name ?? "Python",
                OriginalName      = label?.Name,
                ConnectorKey      = label is null ? $"python:{semanticNode.Id:N}" : null,
                Background        = GetNodeBrush(path),
                ResolvePreviewPath = label is null ? null : async () =>
                    FindFirstLabelImagePath(label, await GetImageIndex(root, _snapshot?.Documents ?? documents).ConfigureAwait(false)),
                IsGeneratedManually = false,
                SourceFilePath    = sourceFilePath,
                SourceStartLine   = source.FirstLine,
                SourceEndLine     = source.LastLine,
                BodyLines         = label?.BodyLines.ToList() ??
                    pythonPaths[path].Skip(source.FirstLine - 1).Take(source.LastLine - source.FirstLine + 1).ToList()
            };
            nodes.Add(node);
            if (node.IsPython && savedPython.TryGetValue(node.NodeId, out var saved))
                restoredPositions[node.NodeId] = saved;
        }

        var visualCards = nodes.ToDictionary(node => node.NodeId);
        // Keep scene traversal on label cards while drawing Python transitions at their source fragment.
        var cards = nodes.ToDictionary(node => node.NodeId,
            node => node.SemanticNode?.EnclosingLabel is { } owner ? visualCards[owner.Id] : node);

        var transitions = Graph.Transitions.Where(edge => cards.ContainsKey(edge.Output.NodeId)).ToArray();
        var savedConnectors = layout.NodePositions.Where(position => position.ConnectorKey is not null)
            .ToLookup(position => position.ConnectorKey, StringComparer.Ordinal);
        var labelsByName = nodes.Where(node => node.IsLabel).ToLookup(node => node.Title, StringComparer.Ordinal);
        var menus = new Dictionary<string, Node>(StringComparer.Ordinal);
        foreach (var group in transitions.Where(edge => edge.Link.MenuName != null)
                     .GroupBy(edge => (Owner: cards[edge.Output.NodeId], Name: edge.Link.MenuName!)))
        {
            var owner = group.Key.Owner;
            var canonical = $"menu:{owner.NodeId:N}:{group.Key.Name}";
            var legacy = savedConnectors[$"menu:{owner.Title}:{group.Key.Name}"];
            var saved = savedConnectors[canonical].FirstOrDefault() ??
                (labelsByName[owner.Title].Count() == 1 && legacy.Count() == 1 ? legacy.First() : null);
            var key = saved?.ConnectorKey ?? canonical;
            var menu = new Node
            {
                NodeId = saved is { NodeId: var id } && id != Guid.Empty ? id : StoryGraphModel.StableId(owner.NodeId, key),
                Title = group.Key.Name, MenuName = group.Key.Name, ConnectorKey = key, IsMenuConnector = true,
                Background = Brush.Parse("#5B3A29"), ImageBackground = null, Size = Node.ScreenConnectorSize
            };
            nodes.Add(menu);
            menus[group.Key.Name] = menu;
            edges.Add(new Edge(owner, menu) { VisualLink = group.MinBy(transition => transition.Link.GroupLine)!.Link });
            foreach (var transition in group)
                if (transition.Input is { } input)
                    edges.Add(new Edge(menu, cards[input.NodeId]) { Transition = transition, SourceLink = transition.Link });
                else
                    menu.UnconnectedOutputs.Add(transition);
        }

        foreach (var group in transitions.Where(edge => edge.Link.ScreenName != null && edge.Input != null)
                     .GroupBy(edge => edge.Link.ScreenName!, StringComparer.OrdinalIgnoreCase))
        {
            var key = $"screen:{group.Key}";
            var screen = new Node
            {
                NodeId = StoryGraphModel.StableId(Guid.Empty, key),
                Title = group.Key, ScreenName = group.Key, ConnectorKey = key, IsScreenConnector = true,
                Background = Brush.Parse("#2C3E50"), ImageBackground = null, Size = Node.ScreenConnectorSize
            };
            nodes.Add(screen);
            foreach (var caller in group.GroupBy(edge => cards[edge.Output.NodeId]))
            {
                var call = caller.MinBy(edge => edge.Link.Line)!;
                edges.Add(new Edge(caller.Key, screen) { VisualSource = visualCards[call.Output.NodeId], VisualLink = call.Link });
            }
            foreach (var target in group.GroupBy(edge => cards[edge.Input!.NodeId]))
                edges.Add(new Edge(screen, target.Key) { VisualLink = target.MinBy(edge => edge.Link.Line)!.Link });
        }

        foreach (var transition in transitions.Where(edge => edge.Link.MenuName == null && edge.Link.ScreenName == null))
        {
            var target = transition.Input is { } input ? cards[input.NodeId] : menus.GetValueOrDefault(transition.Link.Target);
            var source = visualCards[transition.Output.NodeId];
            if (target != null)
                edges.Add(new Edge(cards[transition.Output.NodeId], target)
                    { Transition = transition, SourceLink = transition.Link, VisualSource = source });
            else
                source.UnconnectedOutputs.Add(transition);
        }
        foreach (var transition in transitions.Where(edge => edge.Link.ScreenName != null && edge.Input is null))
            visualCards[transition.Output.NodeId].UnconnectedOutputs.Add(transition);
        StoryPortLayout.Measure(nodes, edges);
        return (nodes, edges);
    }

    private static string? FindFirstLabelImagePath(
        LabelOutlineItem label,
        IReadOnlyDictionary<string, string> imageIndex)
    {
        foreach (var line in label.BodyLines)
        {
            var directPathMatch = ShowSceneQuotedPathRegex.Match(line);
            if (directPathMatch.Success)
            {
                var directPath = ExtractPath(directPathMatch);
                if (imageIndex.TryGetValue(NormalizeImageName(directPath), out var resolvedDirectPath))
                    return resolvedDirectPath;
            }

            var match = ShowSceneImageRegex.Match(line);
            if (!match.Success)
                continue;

            var imageName = TrimImageCommandName(match.Groups["name"].Value);
            while (!string.IsNullOrWhiteSpace(imageName))
            {
                if (imageIndex.TryGetValue(NormalizeImageName(imageName), out var imagePath))
                    return imagePath;

                var lastSpace = imageName.LastIndexOf(' ');
                imageName = lastSpace < 0 ? string.Empty : imageName[..lastSpace];
            }
        }

        return null;
    }

    internal void InvalidateImageIndex() => _imageIndex = null;

    private Task<Dictionary<string, string>> GetImageIndex(string? projectPath, IReadOnlyList<ScriptDocument> documents)
        => (_imageIndex ??= new Lazy<Task<Dictionary<string, string>>>(
            () => Task.Run(() => BuildProjectImageIndex(projectPath, documents)))).Value;

    private static Dictionary<string, string> BuildProjectImageIndex(string? projectPath, IReadOnlyList<ScriptDocument> documents)
    {
        var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(projectPath) || !Directory.Exists(projectPath))
            return index;

        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in Directory.EnumerateFiles(projectPath, "*", options).OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            if (IsImageFile(file))
                AddImageFileAliases(index, projectPath, file);
        }

        foreach (var document in documents)
        {
            foreach (var statement in document.Statements)
            {
                var match = ImageDefinitionRegex.Match(document.Text[statement.Start..statement.End]);
                if (!match.Success)
                    continue;

                var imagePath = ResolveImagePath(projectPath, ExtractPath(match));
                if (imagePath is null)
                    continue;

                AddImageAlias(index, match.Groups["name"].Value, imagePath);
            }
        }

        return index;
    }

    private static void AddImageFileAliases(Dictionary<string, string> index, string projectPath, string file)
    {
        var fileName = Path.GetFileNameWithoutExtension(file);
        AddImageAlias(index, fileName, file);
        AddImageAlias(index, fileName.Replace('_', ' ').Replace('-', ' '), file);

        var relativePath = Path.GetRelativePath(projectPath, file).Replace('\\', '/');
        var relativeWithoutExtension = Path.ChangeExtension(relativePath, null)?.Replace('\\', '/');
        AddImageAlias(index, relativeWithoutExtension, file);

        foreach (var prefix in new[] { "game/images/", "images/", "game/" })
        {
            if (relativeWithoutExtension?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true)
                AddImageAlias(index, relativeWithoutExtension[prefix.Length..], file);
        }
    }

    private static void AddImageAlias(Dictionary<string, string> index, string? imageName, string imagePath)
    {
        var normalized = NormalizeImageName(imageName);
        if (!string.IsNullOrWhiteSpace(normalized) && !index.ContainsKey(normalized))
            index[normalized] = imagePath;
    }

    private static string? ResolveImagePath(string projectPath, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !IsImageFile(path))
            return null;

        var candidates = Path.IsPathRooted(path)
            ? new[] { path }
            : new[]
            {
                Path.Combine(projectPath, path),
                Path.Combine(projectPath, "game", path)
            };

        foreach (var candidate in candidates)
        {
            try
            {
                var fullPath = Path.GetFullPath(candidate);
                if (File.Exists(fullPath))
                    return fullPath;
            }
            catch
            {
            }
        }

        return null;
    }

    private static string ExtractPath(Match match)
    {
        if (match.Groups["path_dq"].Success)
            return match.Groups["path_dq"].Value;

        if (match.Groups["path_sq"].Success)
            return match.Groups["path_sq"].Value;

        return string.Empty;
    }

    private static string TrimImageCommandName(string value)
    {
        var tokens = value
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .TakeWhile(token => !ImageCommandStopWords.Contains(token))
            .ToArray();

        return string.Join(' ', tokens);
    }

    private static string NormalizeImageName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var withoutExtension = IsImageFile(value) ? Path.ChangeExtension(value, null) ?? value : value;
        return withoutExtension
            .Replace('\\', '/')
            .Replace('/', ' ')
            .Replace('_', ' ')
            .Replace('-', ' ')
            .Trim()
            .ToLowerInvariant();
    }

    internal static bool IsImageFile(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".webp", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".bmp", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".gif", StringComparison.OrdinalIgnoreCase);
    }


    private static IBrush GetNodeBrush(string seed)
    {
        var palette = new[]
        {
            "#4C78A8",
            "#F58518",
            "#54A24B",
            "#E45756",
            "#72B7B2",
            "#B279A2",
            "#FF9DA6",
            "#9D755D"
        };

        var index = Math.Abs(seed.GetHashCode()) % palette.Length;
        return Brush.Parse(palette[index]);
    }
}
