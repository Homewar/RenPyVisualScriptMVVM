using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using RenPyVisualScriptMVVM.Modules.Editors.Services;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Views;
using RenPyVisualScriptMVVM.Modules.GraphEditor.ViewModels;
using Xunit;
using Xunit.Abstractions;

namespace GraphSync.Tests;

public sealed class GraphAuditTests(ITestOutputHelper output)
{
    [AvaloniaFact]
    public void FixtureRoundTrip()
    {
        var root = Directory.CreateTempSubdirectory("ge16-fixture-");
        try
        {
            var game = root.CreateSubdirectory("game");
            foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures", "GE16", "game"), "*.rpy"))
                File.Copy(file, Path.Combine(game.FullName, Path.GetFileName(file)));
            var originals = Directory.GetFiles(game.FullName).ToDictionary(path => path, File.ReadAllBytes);
            var snapshot = new RenPyStructureReader().Read(root.FullName);
            var vm = new GraphEditorWindowViewModel();
            vm.LoadSnapshot(snapshot, "GE-16", root.FullName);
            var view = new GraphEditorView { DataContext = vm };
            var window = new Window { Content = view, Width = 1460, Height = 820 };
            window.Show();
            try
            {
                var canvas = view.FindControl<GraphCanvas>("GraphCanvas")!;
                Assert.Equal(3, canvas.Nodes.Count(n => n.IsLabel));
                var start = canvas.Nodes.Single(n => n.Title == "start");
                var crossing = canvas.Nodes.Single(n => n.Title == "crossing");
                Assert.Contains(StoryGraphAnalysis.Analyze(canvas.Nodes, canvas.Edges, start).Cycles,
                    cycle => cycle.Contains(start) && cycle.Contains(crossing));
                canvas.CreateDraftNote();
                Assert.Single(canvas.Notes);
                var historyTab = view.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Tag, "history"));
                historyTab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(view.FindControl<Button>("HistoryUndo")!.IsEnabled);
                view.FindControl<Button>("HistoryUndo")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Empty(canvas.Notes);
                view.FindControl<Button>("HistoryRedo")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Single(canvas.Notes);
                canvas.LoadFoldedSections([crossing.AssignedSection!.Value]);
                canvas.RebuildChildren();
                Assert.False(canvas.IsStoryNodeShown(crossing));
                canvas.RevealNodeSection(crossing);
                Assert.True(canvas.IsStoryNodeShown(crossing));
                var tree = view.FindControl<TreeView>("RightLabelTree")!;
                Assert.Equal(2, tree.ItemCount);
                var routeKey = GraphCanvas.TransitionKey(canvas.Edges.First(e => e.End == crossing));
                canvas.LoadManualEdgeRoutes([new GraphManualEdgeRoute(routeKey,
                    [new GraphRoutePoint(crossing.LeftPoint.X - 30, crossing.Y - 36)], true)]);
                var info = view.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Tag, "info"));
                info.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Contains("Физические файлы", view.FindControl<TextBlock>("RightInfo")!.Text);
                canvas.FitStory();
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                if (Environment.GetEnvironmentVariable("GE16_SCREENSHOT") is { } path)
                    frame.Save(path);

                var source = snapshot.Labels.Single(label => label.Name == "finish");
                var copy = GraphRpyExporter.DescribeCopy(snapshot, source.FilePath, source.Line, source.Name);
                var nodes = snapshot.Labels.Select(label => new GraphExportNode(label.Name, label.Name, label.FilePath, label.Line, label.FilePath));
                const string target = "game/copy.rpy";
                Assert.Throws<InvalidOperationException>(() => GraphRpyExporter.Plan(root.FullName, snapshot,
                    [.. nodes, new GraphExportNode("finish_copy", null, null, 0, null, Copy: copy)], []));
                var patches = GraphRpyExporter.Plan(root.FullName, snapshot,
                    [.. nodes, new GraphExportNode("finish_copy", null, null, 0, target, Copy: copy)], [target]);
                var history = new GraphTransactionHistory(root.FullName, null);
                var layout = canvas.BuildViewState();
                var copied = GraphTransactionHistory.ProjectScripts(snapshot, patches);
                history.Commit(snapshot, copied, patches, layout, [], [], () => {});
                var created = Path.Combine(root.FullName, target);
                var expected = File.ReadAllBytes(created);
                File.AppendAllText(created, "# external");
                Assert.Throws<IOException>(() => history.ReplayTo(0, _ => {}, () => {}, _ => {}));
                Assert.Equal(1, history.Position);
                File.WriteAllBytes(created, expected);
                history.ReplayTo(0, _ => {}, () => {}, _ => {});
                Assert.False(File.Exists(created));
                history.ReplayTo(1, _ => {}, () => {}, _ => {});
                Assert.Equal(expected, File.ReadAllBytes(created));
                Assert.Throws<InvalidOperationException>(() => GraphRpyExporter.PlanDeleteFile(copied, target));
                const string moved = "game/moved.rpy";
                ScriptRename[] renames = [new(target, moved)];
                var move = GraphRpyExporter.Plan(root.FullName, copied, copied.Labels.Select(label =>
                    new GraphExportNode(label.Name, label.Name, label.FilePath, label.Line, label.FilePath)).ToArray(), [], renames: renames);
                layout.Notes.Single().Text = "Перенос файла";
                if (OperatingSystem.IsWindows())
                {
                    using var locked = new FileStream(created, FileMode.Open, FileAccess.Read, FileShare.Read);
                    Assert.ThrowsAny<IOException>(() => history.Commit(copied, GraphTransactionHistory.ProjectScripts(copied, move),
                        move, layout, [], renames, () => {}));
                    Assert.Equal(1, history.Position);
                    Assert.False(File.Exists(Path.Combine(root.FullName, moved)));
                }
                history.Commit(copied, GraphTransactionHistory.ProjectScripts(copied, move), move, layout, [], renames, () => {});
                Assert.False(File.Exists(created));
                var movedFile = Path.Combine(root.FullName, moved);
                Assert.Equal(expected, File.ReadAllBytes(movedFile));
                history.ReplayTo(0, _ => {}, () => {}, _ => {});
                Assert.False(File.Exists(movedFile));
                Assert.False(File.Exists(created));
                history.ReplayTo(2, _ => {}, () => {}, _ => {});
                Assert.Equal(expected, File.ReadAllBytes(movedFile));
                foreach (var (original, bytes) in originals)
                    Assert.Equal(bytes, File.ReadAllBytes(original));
            }
            finally { window.Close(); }
            Assert.True(File.Exists(Path.Combine(root.FullName, ".projectSettings", "graph-view-state.json.bak")));
            File.WriteAllText(Path.Combine(root.FullName, ".projectSettings", "graph-view-state.json"), "{");
            var reopenedVm = new GraphEditorWindowViewModel();
            reopenedVm.LoadSnapshot(new RenPyStructureReader().Read(root.FullName), "GE-16", root.FullName);
            var reopened = new GraphEditorWindow { DataContext = reopenedVm };
            reopened.Show();
            try
            {
                var restored = reopened.FindControl<GraphEditorView>("GraphEditorHost")!.FindControl<GraphCanvas>("GraphCanvas")!;
                Assert.Single(restored.Notes);
                Assert.True(Assert.Single(restored.BuildViewState().ManualEdgeRoutes).IsLocked);
            }
            finally { reopened.Close(); }
        }
        finally { root.Delete(true); }
    }

    [AvaloniaTheory]
    [InlineData(50)]
    [InlineData(200)]
    [InlineData(1000)]
    public void SyntheticGraph(int count)
    {
        var root = Directory.CreateTempSubdirectory("ge16-");
        try
        {
            var game = root.CreateSubdirectory("game");
            for (int first = 0; first < count; first += 25)
            {
                var lines = Enumerable.Range(first, Math.Min(25, count-first)).Select(i =>
                    $"label scene_{i}:\n    \"Dialogue\"\n    " + (i+1 == count ? "return" : $"jump scene_{i+1}"));
                File.WriteAllText(Path.Combine(game.FullName, $"{first}.rpy"), string.Join("\n", lines));
            }
            var timer = Stopwatch.StartNew();
            var snapshot = new RenPyStructureReader().Read(root.FullName);
            var vm = new GraphEditorWindowViewModel();
            vm.LoadSnapshot(snapshot, "audit", root.FullName);
            var (nodes, edges) = vm.BuildGraph();
            var load = timer.Elapsed.TotalMilliseconds;
            Assert.Equal(count, nodes.Count);
            timer.Restart();
            StoryGraphLayout.ArrangeFlow(nodes, edges);
            var layout = timer.Elapsed.TotalMilliseconds;
            timer.Restart();
            var ports = StoryPortLayout.Build(nodes, edges);
            var routes = StoryEdgeRouter.Route(nodes, edges.Select(e => new StoryEdgeRouter.Connection(e, ports.Output(e), ports.Input(e))).ToArray(), true);
            var routing = timer.Elapsed.TotalMilliseconds;
            Assert.Equal(count-1, routes.Count);
            var state = GraphSourceSynchronizer.FromSnapshot(snapshot);
            File.AppendAllText(Path.Combine(game.FullName, "0.rpy"), "\n# edit\n");
            timer.Restart();
            var next = new GraphSourceSynchronizer().Read(root.FullName, state, new HashSet<string>{"game/0.rpy"}, new Dictionary<string,string>(), false, GraphSourceBuffers.Empty, default);
            var sync = timer.Elapsed.TotalMilliseconds;
            Assert.NotEqual(state.Disk["game/0.rpy"].Hash, next.Disk["game/0.rpy"].Hash);
            var canvas = new GraphCanvas();
            canvas.Nodes.AddRange(nodes);
            canvas.Edges.AddRange(edges);
            var window = new Window { Content = canvas, Width = 900, Height = 600 };
            try
            {
                window.Show();
                canvas.ApplyViewport(0,0,.4);
                window.CaptureRenderedFrame()?.Dispose();
                timer.Restart();
                canvas.FocusWorldPoint(nodes[count/2].Position);
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                output.WriteLine($"GE16 {count} load={load:F2} layout={layout:F2} route={routing:F2} sync={sync:F2} navigate={timer.Elapsed.TotalMilliseconds:F2} ms");
            }
            finally { window.Close(); }
        }
        finally { root.Delete(true); }
    }
}
