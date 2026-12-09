using System.Text;
using RenPyVisualScriptMVVM.Modules.Editors.Models;
using RenPyVisualScriptMVVM.Modules.Editors.Services;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;
using Xunit;

namespace GraphSync.Tests;

public sealed class GraphExportTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "renpy-graph-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void CatalogIncludesEmptyAndSameNamedScriptsAndIndexesServiceScreens()
    {
        Write("game/a/story.rpy", "label start:\n    call screen choice\n    return\n");
        Write("game/b/story.rpy", "label chapter:\n    return\n");
        Write("game/c/story.rpy", "");
        Write("game/screens.rpy", "screen choice():\n    textbutton \"Go\" action Jump(\"chapter\")\n");
        Write("game/tl/fr/story.rpy", "label translation:\n    return\n");
        Write("outside.rpy", "label unrelated:\n    return\n");

        var snapshot = Read();
        Assert.Equal(3, snapshot.Documents.Count(document => document.IsStoryFile));
        Assert.Contains(snapshot.Documents, document => document.Path == "game/c/story.rpy" && document.Text == "");
        Assert.DoesNotContain(snapshot.Documents, document => document.Path.StartsWith("game/tl/"));
        Assert.Contains(snapshot.Links, link => link.ScreenName == "choice" && link.Target == "chapter");
    }

    [Fact]
    public void MovePreservesBodyAndUnrelatedTextAndIsIdempotent()
    {
        const string source = "game/a.rpy";
        const string target = "game/b.rpy";
        const string block = "label chapter(flag=(True)):\r\n    # keep this\r\n    menu:\r\n        \"Continue\" if flag:\r\n            call sub(1) from chapter_return\r\n    return\r\n";
        const string other = "# define documentation\r\ndefine e = Character(\"Eileen\")\r\nscreen demo():\r\n    pass\r\n";
        Write(source, block + "\r\n" + other, bom: true);
        Write(target, "label sub(value):\n    return\n");
        Write("game/c.rpy", "label start:\n    jump chapter\n");
        var baseline = Read();
        Assert.Empty(GraphRpyExporter.Plan(_root, baseline, Nodes(baseline), []));
        Assert.Equal(6, Assert.Single(baseline.Labels, label => label.Name == "chapter").EndLine);

        var nodes = Nodes(baseline).Select(node => node.Name == "chapter" ? node with { TargetPath = target } : node).ToArray();
        var plan = GraphRpyExporter.Plan(_root, baseline, nodes, []);
        Assert.Equal(2, plan.Count);
        GraphRpyExporter.Apply(_root, plan);

        var actualSource = File.ReadAllBytes(Path.Combine(_root, source));
        Assert.Equal(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("\r\n" + other)), actualSource);
        Assert.EndsWith(block, File.ReadAllText(Path.Combine(_root, target)));
        Assert.Equal("label start:\n    jump chapter\n", File.ReadAllText(Path.Combine(_root, "game/c.rpy")));
        var reread = Read();
        Assert.Single(reread.Labels, label => label.Name == "chapter");
        Assert.Empty(GraphRpyExporter.Plan(_root, reread, Nodes(reread), []));
    }

    [Fact]
    public void CopyPreservesBodyAndLeavesIncomingReferencesUnchanged()
    {
        const string source = "game/source.rpy";
        const string destination = "game/extra.rpy";
        const string block = "label scene(flag=True):\r\n    # keep this\r\n    if flag:\r\n        jump ending\r\n    return\r\n";
        Write(source, "label start:\r\n    pass\r\n\r\n" + block + "\r\nlabel ending:\r\n    return\r\n", bom: true);
        var baseline = Read();
        var originalBytes = File.ReadAllBytes(Path.Combine(_root, source));
        var document = Assert.Single(baseline.Documents);
        var scene = Assert.Single(baseline.Labels, label => label.Name == "scene");
        var copy = new GraphSceneCopy(source, scene.Line, scene.Name, document.Hash);
        var node = new GraphExportNode("scene_copy", null, null, 0, destination, Copy: copy);

        var plan = GraphRpyExporter.Plan(_root, baseline, [.. Nodes(baseline), node], [destination]);
        Assert.Equal(destination, Assert.Single(plan).Path);
        GraphRpyExporter.Apply(_root, plan, baseline);
        Assert.Equal(originalBytes, File.ReadAllBytes(Path.Combine(_root, source)));
        Assert.EndsWith(block.Replace("label scene(", "label scene_copy("), File.ReadAllText(Path.Combine(_root, destination)));
        Assert.Contains(Read().Links, link => link.Source == "scene_copy" && link.Target == "ending");

        var updated = Read();
        Write(source, "# updated\r\n" + document.Text);
        Assert.Throws<InvalidOperationException>(() => GraphRpyExporter.Plan(_root, Read(),
            [.. Nodes(updated), node with { Name = "scene_copy2" }], []));
    }

    [Theory]
    [InlineData("    call helper from unique_return\n    return\n")]
    [InlineData("    \"Falls through.\"\n")]
    public void CopyRejectsBlocksWithImplicitFlowOrNamedReturnSites(string body)
    {
        const string path = "game/script.rpy";
        Write(path, "label scene:\n" + body + "\nlabel helper:\n    return\n");
        var snapshot = Read();
        var copy = new GraphSceneCopy(path, 1, "scene", Assert.Single(snapshot.Documents).Hash);
        Assert.Throws<InvalidOperationException>(() => GraphRpyExporter.Plan(_root, snapshot,
            [.. Nodes(snapshot), new GraphExportNode("scene_copy", null, null, 0, path, Copy: copy)], []));
    }

    [Fact]
    public void MergeKeepsCommentsAndLabelOrderIncludingFallthroughInsideSource()
    {
        const string source = "game/source.rpy";
        const string target = "game/target.rpy";
        const string sourceText = "# source docs\nlabel chapter:\n    \"Opening\"\n\nlabel ending:\n    return\n";
        const string targetText = "# target docs\r\nlabel start:\r\n    jump chapter\r\n";
        Write(source, sourceText);
        Write(target, targetText, bom: true);
        var baseline = Read();
        Assert.Contains(baseline.Links, link => link.Source == "chapter" && link.Target == "ending");

        var plan = GraphRpyExporter.PlanMerge(_root, baseline, source, target);
        Assert.True(Assert.Single(plan, item => item.Path == source).Delete);
        GraphRpyExporter.Apply(_root, plan, baseline);

        Assert.False(File.Exists(Path.Combine(_root, source)));
        var merged = Assert.Single(Read().Documents);
        Assert.True(merged.HasBom);
        Assert.Equal(targetText + "\r\n\r\n" + sourceText, merged.Text);
        Assert.Contains(Read().Links, link => link.Source == "chapter" && link.Target == "ending");
    }

    [Theory]
    [InlineData("define points = 0\nlabel chapter:\n    return\n", false)]
    [InlineData("label chapter:\n    \"Falls through.\"\n", false)]
    [InlineData("label chapter:\n    return\n", true)]
    public void MergeRejectsUnsafeFilesBeforeTheyAreWritten(string content, bool compiled)
    {
        const string source = "game/source.rpy";
        const string target = "game/target.rpy";
        Write(source, content);
        Write(target, "label start:\n    return\n");
        if (compiled)
            Write("game/source.rpyc", "compiled");
        Assert.Throws<InvalidOperationException>(() => GraphRpyExporter.PlanMerge(_root, Read(), source, target));
        Assert.Equal(content, File.ReadAllText(Path.Combine(_root, source)));
    }

    [Fact]
    public void NewNodeRequiresExplicitAssignmentAndCreatesOnlySelectedFile()
    {
        Write("game/script.rpy", "label start:\n    return\n");
        var snapshot = Read();
        GraphExportNode newNode = new("chapter", null, null, 0, null);
        Assert.Throws<InvalidOperationException>(() => GraphRpyExporter.Plan(_root, snapshot, [.. Nodes(snapshot), newNode], []));
        const string target = "game/nested/chapter.rpy";
        var plan = GraphRpyExporter.Plan(_root, snapshot, [.. Nodes(snapshot), newNode with { TargetPath = target }], [target]);
        Assert.Equal(target, Assert.Single(plan).Path);
        GraphRpyExporter.Apply(_root, plan);
        Assert.Contains("    return", File.ReadAllText(Path.Combine(_root, target)));
        Assert.Equal("label start:\n    return\n", File.ReadAllText(Path.Combine(_root, "game/script.rpy")));
    }

    [Theory]
    [InlineData("game/342342423", "game/342342423.rpy")]
    [InlineData("342342423", "game/342342423.rpy")]
    [InlineData(@"game\chapter\scene.rpy", "game/chapter/scene.rpy")]
    public void CreatesRegionUsingTheEnteredFileName(string input, string expected)
    {
        Write("game/script.rpy", "label start:\n    return\n");
        var snapshot = Read();
        var path = ScriptDocument.GetNewRegionPath(input);
        Assert.Equal(expected, path);
        var plan = GraphRpyExporter.Plan(_root, snapshot, Nodes(snapshot), [path]);
        GraphRpyExporter.Apply(_root, plan);
        Assert.True(File.Exists(Path.Combine(_root, expected)));
    }

    [Theory]
    [InlineData("game/../outside.rpy")]
    [InlineData("game/CON.rpy")]
    [InlineData("game/saves/a.rpy")]
    [InlineData("game/invalid .rpy/")]
    [InlineData("game/a.rpy ")]
    public void RejectsUnsafePath(string path)
    {
        Directory.CreateDirectory(_root);
        Assert.Throws<InvalidOperationException>(() => ScriptDocument.ResolvePath(_root, path));
    }

    [Fact]
    public void RejectsFallthroughAcrossTopLevelDeclarations()
    {
        Write("game/a.rpy", "label start:\n    \"Before\"\ndefine x = 1\nlabel chapter:\n    return\n");
        Write("game/b.rpy", "");
        var snapshot = Read();
        var nodes = Nodes(snapshot).Select(node => node.Name == "chapter" ? node with { TargetPath = "game/b.rpy" } : node).ToArray();
        var error = Assert.Throws<InvalidOperationException>(() => GraphRpyExporter.Plan(_root, snapshot, nodes, []));
        Assert.Contains("implicit control flow", error.Message);
    }

    [Fact]
    public void StaleSecondFileBlocksAllWrites()
    {
        Write("game/a.rpy", "label start:\n    return\n");
        Write("game/b.rpy", "");
        var snapshot = Read();
        var plan = GraphRpyExporter.Plan(_root, snapshot,
            [Nodes(snapshot)[0] with { TargetPath = "game/b.rpy" }], []);
        Write("game/b.rpy", "# external edit\n");
        Assert.Throws<IOException>(() => GraphRpyExporter.Apply(_root, plan));
        Assert.Equal("label start:\n    return\n", File.ReadAllText(Path.Combine(_root, "game/a.rpy")));
        Assert.Equal("# external edit\n", File.ReadAllText(Path.Combine(_root, "game/b.rpy")));
    }

    [Fact]
    public void LabelsInsideMultilineStringsAreIgnoredAndReturnEndsFallthrough()
    {
        Write("game/script.rpy", "label start:\n    $ value = '''\nlabel false_label:\n'''\n    return\nlabel chapter:\n    return\n");
        var snapshot = Read();
        Assert.Equal(new[] { "start", "chapter" }, snapshot.Labels.Select(label => label.Name));
        Assert.DoesNotContain(snapshot.Links, link => link.Kind == "fallthrough");
    }

    [Fact]
    public void RenameUpdatesOnlyVerifiedCrossFileTokens()
    {
        Write("game/a.rpy", "label chapter(value=1):\n    return\n");
        Write("game/b.rpy", "label start:\n    call chapter(2) from resume_here\n    return\n");
        var snapshot = Read();
        var nodes = Nodes(snapshot).Select(node => node.Name == "chapter" ? node with { Name = "chapter_two" } : node).ToArray();
        GraphRpyExporter.Apply(_root, GraphRpyExporter.Plan(_root, snapshot, nodes, []), snapshot);
        Assert.Equal("label chapter_two(value=1):\n    return\n", File.ReadAllText(Path.Combine(_root, "game/a.rpy")));
        Assert.Equal("label start:\n    call chapter_two(2) from resume_here\n    return\n", File.ReadAllText(Path.Combine(_root, "game/b.rpy")));
    }

    [Fact]
    public void ExplicitDeleteRetainsOtherDeclarationsAndRejectsIncomingReferences()
    {
        const string path = "game/a.rpy";
        const string other = "define e = Character(\"Eileen\")\n";
        Write(path, "label chapter:\n    return\n" + other);
        Write("game/b.rpy", "label start:\n    jump chapter\n");
        var snapshot = Read();
        LabelDeletion intent = new(path, 1, "chapter");
        Assert.Throws<InvalidOperationException>(() => GraphRpyExporter.Plan(_root, snapshot,
            Nodes(snapshot).Where(node => node.Name != "chapter").ToArray(), [], [intent]));

        Write("game/b.rpy", "label start:\n    return\n");
        snapshot = Read();
        var kept = Nodes(snapshot).Where(node => node.Name != "chapter").ToArray();
        Assert.Empty(GraphRpyExporter.Plan(_root, snapshot, kept, []));
        GraphRpyExporter.Apply(_root, GraphRpyExporter.Plan(_root, snapshot, kept, [], [intent]), snapshot);
        Assert.Equal(other, File.ReadAllText(Path.Combine(_root, path)));
    }

    [Fact]
    public void FileRenamePreservesEncodingAndLeavesCompiledArtifactAlone()
    {
        const string before = "game/a.rpy";
        const string after = "game/chapters/b.rpy";
        Write(before, "label start:\r\n    return\r\n", bom: true);
        Write("game/a.rpyc", "compiled");
        var original = File.ReadAllBytes(Path.Combine(_root, before));
        var snapshot = Read();
        var plan = GraphRpyExporter.Plan(_root, snapshot, Nodes(snapshot), [], renames: [new(before, after)]);
        GraphRpyExporter.Apply(_root, plan, snapshot);
        Assert.False(File.Exists(Path.Combine(_root, before)));
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(_root, after)));
        Assert.Equal("compiled", File.ReadAllText(Path.Combine(_root, "game/a.rpyc")));
    }

    [Fact]
    public void GraphWriteRollsBackWhenSecondReplacementIsDeniedOnWindows()
    {
        if (!OperatingSystem.IsWindows())
            return;
        const string source = "game/a.rpy";
        const string target = "game/b.rpy";
        const string script = "label start:\n    return\n";
        Write(source, script);
        Write(target, "");
        var snapshot = Read();
        var plan = GraphRpyExporter.Plan(_root, snapshot, [Nodes(snapshot)[0] with { TargetPath = target }], []);
        using var blocked = new FileStream(Path.Combine(_root, target), FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.ThrowsAny<IOException>(() => GraphRpyExporter.Apply(_root, plan, snapshot));
        Assert.Equal(script, File.ReadAllText(Path.Combine(_root, source)));
        Assert.Empty(File.ReadAllBytes(Path.Combine(_root, target)));
        var journals = Path.Combine(_root, ".projectSettings", "graph-recovery");
        Assert.Empty(Directory.EnumerateFileSystemEntries(journals));
    }

    [Fact]
    public void StaleScriptTabKeepsItsBufferAndDoesNotRecreateMissingFile()
    {
        const string path = "game/a.rpy";
        const string original = "label start:\n    return\n";
        Write(path, original);
        var absolute = Path.Combine(_root, path);
        var tab = new TabItemModel("a.rpy", absolute, _ => { });
        tab.SetScriptTextFromFile(original, File.ReadAllBytes(absolute), new UTF8Encoding(false));
        tab.ScriptText = "label start:\n    pass\n";

        Write(path, "# external update");
        Assert.Throws<IOException>(() => tab.SaveToDisk(_root, tab.ScriptText));
        Assert.Equal("# external update", File.ReadAllText(absolute));
        File.Delete(absolute);
        Assert.Throws<IOException>(() => tab.SaveToDisk(_root, tab.ScriptText));
        Assert.True(tab.IsModified);
        Assert.False(File.Exists(absolute));
    }

    [Fact]
    public void SymbolIndexKeepsLabelCaseLocalScopeAndDynamicTargets()
    {
        Write("game/a.rpy", "label start:\n    jump .next\nlabel .next:\n    jump expression destination\n");
        Write("game/b.rpy", "label Start:\n    return\nlabel start:\n    return\n");
        var snapshot = Read();
        var index = Assert.IsType<ScriptSymbolIndex>(snapshot.Symbols);
        Assert.Equal(2, index.DuplicateLabels.Count());
        Assert.Single(index.Find(ScriptSymbolKind.Label, "Start"));
        Assert.Contains(index.References, reference => reference.Name == "start.next" && reference.Resolution == ReferenceResolution.Resolved);
        Assert.Contains(index.References, reference => reference.Resolution == ReferenceResolution.Dynamic);
    }

    [Fact]
    public void CancellingScriptWriteLeavesSourceUntouched()
    {
        const string relative = "game/a.rpy";
        Write(relative, "# before");
        var snapshot = Read();
        var document = Assert.Single(snapshot.Documents);
        Assert.Throws<OperationCanceledException>(() => ScriptFileWriter.Apply(_root,
            [new(relative, document.Hash, document.Encode("# after"), "# before", "# after")], new CancellationToken(true)));
        Assert.Equal("# before", File.ReadAllText(Path.Combine(_root, relative)));
    }

    private ProjectStructureSnapshot Read() => new RenPyStructureReader().Read(_root);

    private static GraphExportNode[] Nodes(ProjectStructureSnapshot snapshot) => snapshot.Labels
        .Select(label => new GraphExportNode(label.Name, label.Name, label.FilePath, label.Line, label.FilePath)).ToArray();

    private void Write(string relative, string text, bool bom = false)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(bom));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
