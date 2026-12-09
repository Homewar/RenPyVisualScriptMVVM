using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Headless.XUnit;
using RenPyVisualScriptMVVM.Modules.Editors.Services;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.ViewModels;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Views;
using Xunit;

namespace GraphSync.Tests;

public sealed class StoryGraphModelTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("renpy-semantic-").FullName;

    private string Write(string path, string content)
    {
        var full = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, new UTF8Encoding(true));
        return full;
    }

    private GraphEditorWindowViewModel Load()
    {
        var vm = new GraphEditorWindowViewModel { AutoLayoutNewGraphs = false };
        vm.LoadSnapshot(new RenPyStructureReader().Read(_root), projectPath: _root);
        return vm;
    }

    [AvaloniaFact]
    public void SceneProjectionKeepsPortsParallelChoicesLoopsAndUnresolvedTargets()
    {
        var path = Write("game/start.rpy", """
            label start:
                "Next scene"
            label choose:
                menu departure:
                    "Same":
                        jump ending
                    "Same":
                        jump ending
            """);
        Write("game/ending.rpy", """
            init python:
                def compute():
                    return "ending"
            label ending:
                if repeat:
                    jump ending
                python:
                    renpy.jump(compute())
                custom_statement user_defined_data
                jump start
            """);
        var vm = Load();
        var (cards, edges) = vm.BuildGraph();
        var graph = vm.Graph!;
        Assert.Equal(5, graph.Nodes.Count);
        Assert.Equal(2, graph.Nodes.Count(node => node.Kind == StoryNodeKind.Python));
        Assert.All(graph.Nodes, node =>
        {
            Assert.Contains(node.Section, graph.Sections);
            Assert.Same(node.Section.File, node.Source.File);
            Assert.NotEqual(node.Input.Id, node.Output.Id);
            Assert.Equal(PortDirection.Input, node.Input.Direction);
            Assert.Equal(PortDirection.Output, node.Output.Direction);
        });
        var menu = graph.Transitions.Where(edge => edge.Link.Kind == "menu").ToArray();
        Assert.Equal(2, menu.Length);
        Assert.Same(menu[0].Input, menu[1].Input);
        Assert.NotEqual(menu[0].Output.Id, menu[1].Output.Id);
        Assert.Equal(menu[0].Output.NodeId, menu[1].Output.NodeId);
        Assert.NotEqual(menu[0].Id, menu[1].Id);
        Assert.Equal(new[] { 6, 8 }, menu.Select(edge => edge.Source.FirstLine));
        Assert.Equal(menu, edges.Where(edge => edge.Start.IsMenuConnector).Select(edge => edge.Transition));
        var canvas = new GraphCanvas();
        canvas.Nodes.AddRange(cards);
        canvas.Edges.AddRange(edges);
        var alternatives = edges.Where(edge => edge.Start.IsMenuConnector).ToArray();
        Assert.True(canvas.SetTransitionComment(alternatives[0], "first choice"));
        Assert.True(canvas.SetTransitionComment(alternatives[1], "second choice"));
        Assert.Equal("first choice", canvas.TransitionComment(alternatives[0]));
        Assert.Contains(graph.Transitions, edge => edge.Link.Kind == "fallthrough" && edge.Link.Target == "choose");
        Assert.Contains(graph.Transitions, edge => edge.Output.NodeId == edge.Input?.NodeId);
        Assert.Contains(graph.Transitions, edge => edge.Link.Source == "ending" && edge.Link.Target == "start");
        var unknown = Assert.Single(graph.Transitions, edge => edge.Input == null);
        var python = Assert.Single(graph.Nodes, node => node.Id == unknown.Output.NodeId);
        Assert.Equal(StoryNodeKind.Python, python.Kind);
        Assert.Equal("ending", python.EnclosingLabel!.Label!.Name);
        Assert.Equal((7, 8), (python.Source.FirstLine, python.Source.LastLine));

        File.WriteAllText(path, "# comment before labels\n" + File.ReadAllText(path));
        var reopened = Load();
        reopened.BuildGraph();
        Assert.Equal(graph.Nodes.Select(node => node.Id), reopened.Graph!.Nodes.Select(node => node.Id));
        Assert.Equal(graph.Transitions.Select(edge => edge.Id), reopened.Graph.Transitions.Select(edge => edge.Id));
    }

    [AvaloniaFact]
    public void OldFrameAndSecondSectionReopenIndependentlyWithoutWritingScripts()
    {
        var path = Write("game/script.rpy", "label start:\r\n    jump end\r\nlabel end:\r\n    $ total += 1\r\n    custom_command x\r\n    return\r\n");
        var original = File.ReadAllBytes(path);
        var timestamp = File.GetLastWriteTimeUtc(path);
        var file = Guid.NewGuid();
        var second = Guid.NewGuid();
        var labelId = Guid.NewGuid();
        var metadata = Write(".projectSettings/graph-view-state.json", $$"""
            {"Version":3,"Regions":[{"DocumentId":"{{file}}","Path":"game/script.rpy","X":10}],
             "NodePositions":[{"NodeId":"{{labelId}}","SourcePath":"game/script.rpy","NodeTitle":"end","X":700,"Y":250,"IsPositionLocked":true}]}
            """);
        for (var pass = 0; pass < 3; pass++)
        {
            var vm = Load();
            var window = new GraphEditorWindow { DataContext = vm };
            window.Show();
            try
            {
                var view = window.FindControl<GraphEditorView>("GraphEditorHost")!;
                var canvas = view.FindControl<GraphCanvas>("GraphCanvas")!;
                var end = Assert.Single(canvas.Nodes, node => node.Title == "end");
                var start = Assert.Single(canvas.Nodes, node => node.Title == "start");
                var expectedSection = pass == 0 ? file : second;
                Assert.Equal(expectedSection, end.SectionId);
                Assert.Equal(file, start.SectionId);
                Assert.Equal(file, end.TargetDocumentId);
                Assert.Equal(labelId, end.NodeId);
                Assert.Equal(labelId, end.SemanticNode!.Id);
                Assert.Equal(expectedSection, end.SemanticNode.Section.Id);
                Assert.Equal(700, end.X);
                Assert.Equal(250, end.Y);
                Assert.Contains("Узлы: 3 (Label: 2, Python: 1)", view.FindControl<TextBlock>("StatsTextBlock")!.Text);
                if (pass == 0)
                {
                    canvas.Regions.Add(new GraphFileRegion { DocumentId = file, SectionId = second, Path = "game/script.rpy", X = 600 });
                    end.SectionId = second;
                }
                else
                {
                    Assert.Equal(2, vm.Graph!.Sections.Count);
                    Assert.Same(vm.Graph.Sections[0].File, vm.Graph.Sections[1].File);
                    Assert.Equal(expectedSection, Assert.Single(vm.Graph.Nodes, node => node.Kind == StoryNodeKind.Python).Section.Id);
                    canvas.ArrangeStory(remember: true, byFile: true);
                    Assert.True(canvas.UndoRegionEdit(false));
                    Assert.Equal(second, end.SectionId);
                }
            }
            finally { window.Close(); }
            Assert.Equal(original, File.ReadAllBytes(path));
            Assert.Equal(timestamp, File.GetLastWriteTimeUtc(path));
            using var json = JsonDocument.Parse(File.ReadAllText(metadata));
            Assert.Equal(4, json.RootElement.GetProperty("Version").GetInt32());
        }
    }

    [AvaloniaFact]
    public void PythonOnlyFileAndLegacyManualColumnSurviveLoadingTogether()
    {
        Write("game/init.rpy", "init -1 python:\n    values = {}\n");
        Write("game/story.rpy", "label a:\n    pass\nlabel b:\n    pass\nlabel c:\n    return\n");
        Write(".projectSettings/graph-view-state.json", """
            {"NodePositions":[{"NodeTitle":"a","X":-300,"Y":75},{"NodeTitle":"b","X":-300,"Y":235},
                              {"NodeTitle":"c","X":-300,"Y":500}]}
            """);
        var vm = Load();
        vm.AutoLayoutNewGraphs = true;
        var window = new GraphEditorWindow { DataContext = vm };
        window.Show();
        try
        {
            var canvas = window.FindControl<GraphEditorView>("GraphEditorHost")!.FindControl<GraphCanvas>("GraphCanvas")!;
            var graph = vm.Graph!;
            Assert.Equal(2, graph.Files.Count);
            Assert.Equal("game/init.rpy", Assert.Single(graph.Nodes, node => node.Kind == StoryNodeKind.Python).Section.File.Path);
            Assert.All(canvas.Nodes, node => Assert.Equal(-300, node.X));
            Assert.Equal(new double[] { 75, 235, 500 }, canvas.Nodes.Select(node => node.Y));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void DragBetweenSectionsChangesOnlySectionAndUndoRestoresIt()
    {
        var first = new GraphFileRegion { Path = "game/story.rpy" };
        var second = new GraphFileRegion { Path = first.Path, DocumentId = first.DocumentId, X = 420 };
        var card = new Node { Title = "start", X = 150, Y = 110, TargetDocumentId = first.DocumentId, SectionId = first.SectionId };
        var canvas = new GraphCanvas { ShowTechnicalItems = true };
        canvas.Regions.AddRange([first, second]);
        canvas.Nodes.Add(card);
        var window = new Window { Content = canvas, Width = 800, Height = 400 };
        window.Show();
        try
        {
            canvas.ApplyViewport(0, 0, 1);
            window.CaptureRenderedFrame()?.Dispose();
            var drop = new Point(690, 90);
            window.MouseDown(card.Position, MouseButton.Left);
            window.MouseMove(drop);
            window.MouseUp(drop, MouseButton.Left);
            Assert.NotEqual(first.SectionId, second.SectionId);
            Assert.Equal(second.SectionId, card.SectionId);
            Assert.Equal(first.DocumentId, card.TargetDocumentId);
            Assert.True(canvas.UndoRegionEdit(false));
            Assert.Equal(first.SectionId, card.SectionId);
        }
        finally { window.Close(); }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
