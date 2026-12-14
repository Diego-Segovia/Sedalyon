using System.Text;
using Sedalyon.Core.Changes;
using Sedalyon.Core.Protocol;
using Sedalyon.Core.Workspace;

namespace Sedalyon.Core.Tests.Changes;

public sealed class ChangeSetServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sedalyon-tests", Guid.NewGuid().ToString("N"));
    private readonly string _src;
    private readonly SnapshotStore _store;

    public ChangeSetServiceTests()
    {
        _src = Path.Combine(_root, "src");
        Directory.CreateDirectory(_src);
        _store = new SnapshotStore(Path.Combine(_root, "snapshots"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    /// <summary>Resolves file= against the temp folder, the way the workspace service does for disk files.</summary>
    private sealed class DiskResolver(string root) : IEditTargetResolver
    {
        public Task<(EditTarget? Target, string? Error)> ResolveTargetAsync(EditBlock block, CancellationToken ct = default)
        {
            string full = Path.Combine(root, block.FilePath!);
            if (!File.Exists(full))
                return Task.FromResult<(EditTarget?, string?)>((new EditTarget(block.FilePath!, full, "", false), null));
            (string text, Encoding enc) = DiskText.Read(full);
            return Task.FromResult<(EditTarget?, string?)>((new EditTarget(block.FilePath!, full, text, true, Encoding: enc), null));
        }
    }

    private sealed class FakeChecker(Dictionary<string, List<string>> errors) : ICompileChecker
    {
        public List<(string, string?)> Updated { get; } = [];

        public Task<IReadOnlyDictionary<string, List<string>>> FindNewErrorsAsync(
            IReadOnlyList<(string FullPath, string? OldText, string NewText)> changes, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, List<string>>>(errors);

        public void UpdateDocuments(IEnumerable<(string FullPath, string? Text)> files) => Updated.AddRange(files);
    }

    private static EditBlock Block(EditOp op, string file, string body) => new(file, op, "csharp", body, 2, 1);

    private string WriteFile(string name, string text, bool bom)
    {
        string path = Path.Combine(_src, name);
        File.WriteAllBytes(path, DiskText.Encode(text, new UTF8Encoding(bom)));
        return path;
    }

    private const string Foo = "namespace A;\r\n\r\npublic class Foo\r\n{\r\n    public int X => 1;\r\n}\r\n";

    [Fact]
    public async Task Stage_apply_undo_round_trip_is_byte_exact()
    {
        string fooPath = WriteFile("Foo.cs", Foo, bom: true);
        byte[] originalBytes = File.ReadAllBytes(fooPath);
        FakeChecker checker = new([]);
        ChangeSetService service = new(new DiskResolver(_src), checker, _store);

        ChangeSet set = await service.StageAsync([
            Block(EditOp.Merge, "Foo.cs", "namespace A;\npublic class Foo\n{\n    public int Y => 2;\n}"),
            Block(EditOp.Create, "Bar.cs", "namespace A;\n\npublic class Bar { }"),
        ]);

        Assert.True(set.IsClean);
        Assert.Equal(2, set.Files.Count);
        Assert.All(set.Files, f => Assert.True(f.Approved));

        ApplyResult applied = service.Apply(set);
        Assert.Equal(["Foo.cs", "Bar.cs"], applied.Written);
        Assert.NotNull(applied.SnapshotId);

        byte[] written = File.ReadAllBytes(fooPath);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, written[..3]); // BOM kept
        string fooText = DiskText.Read(fooPath).Text;
        Assert.Contains("    public int X => 1;\r\n\r\n    public int Y => 2;\r\n}", fooText); // CRLF kept
        string barText = File.ReadAllText(Path.Combine(_src, "Bar.cs"));
        Assert.Equal("namespace A;\r\n\r\npublic class Bar { }\r\n", barText); // newline style of the folder
        Assert.Equal(2, checker.Updated.Count);

        UndoResult undo = service.Undo(force: false);
        Assert.True(undo.Success, undo.Error);
        Assert.Equal(originalBytes, File.ReadAllBytes(fooPath));
        Assert.False(File.Exists(Path.Combine(_src, "Bar.cs")));
        Assert.Equal(0, _store.Count);
    }

    [Fact]
    public async Task Blocks_for_the_same_file_build_on_each_other()
    {
        WriteFile("Foo.cs", Foo, bom: false);
        ChangeSetService service = new(new DiskResolver(_src), null, _store);

        ChangeSet set = await service.StageAsync([
            Block(EditOp.Merge, "Foo.cs", "public class Foo { public int Y => 2; }"),
            Block(EditOp.Remove, "Foo.cs", "Foo.X"),
        ]);

        FileChange f = Assert.Single(set.Files);
        Assert.DoesNotContain("X => 1", f.NewText);
        Assert.Contains("Y => 2", f.NewText);
        Assert.Equal(["+ Foo.Y", "- Foo.X"], f.Details);
    }

    [Fact]
    public async Task Failed_block_leaves_other_blocks_staged()
    {
        WriteFile("Foo.cs", Foo, bom: false);
        ChangeSetService service = new(new DiskResolver(_src), null, _store);

        ChangeSet set = await service.StageAsync([
            Block(EditOp.Merge, "Foo.cs", "public class Foo { public int Y => ...; }"),
            Block(EditOp.Merge, "Missing.cs", "public class M { }"),
            new EditBlock("View.xaml", EditOp.Replace, "xml", "<<<<<<< SEARCH", 2, 1),
            Block(EditOp.Create, "New.cs", "class N { }"),
        ]);

        Assert.False(set.IsClean);
        Assert.Equal([false, false, false, true], set.Blocks.Select(b => b.Success));
        Assert.Equal("New.cs", Assert.Single(set.Files).RelativePath);
    }

    [Fact]
    public async Task Replace_block_is_staged_and_broken_xml_is_refused()
    {
        WriteFile("View.xaml", "<Grid>\r\n    <Button Content=\"A\" />\r\n</Grid>\r\n", bom: true);
        ChangeSetService service = new(new DiskResolver(_src), null, _store);

        ChangeSet set = await service.StageAsync([
            new EditBlock("View.xaml", EditOp.Replace, "xml",
                "<<<<<<< SEARCH\n    <Button Content=\"A\" />\n=======\n    <Button Content=\"B\" />\n>>>>>>> REPLACE", 2, 1),
            new EditBlock("View.xaml", EditOp.Replace, "xml",
                "<<<<<<< SEARCH\n</Grid>\n=======\n</Grd>\n>>>>>>> REPLACE", 2, 2),
        ]);

        Assert.True(set.Blocks[0].Success);
        Assert.False(set.Blocks[1].Success);
        Assert.Contains("not well-formed XML", set.Blocks[1].Details[^1]);

        FileChange f = Assert.Single(set.Files);
        Assert.Equal("<Grid>\r\n    <Button Content=\"B\" />\r\n</Grid>\r\n", f.NewText);
        Assert.Equal(3, f.Encoding.GetPreamble().Length); // BOM kept for the write
    }

    [Fact]
    public async Task Compile_errors_hold_the_file_back()
    {
        string fooPath = WriteFile("Foo.cs", Foo, bom: false);
        ChangeSetService service = new(new DiskResolver(_src), new FakeChecker(new()
        {
            [fooPath] = ["line 5: CS0029 Cannot convert"],
            [Path.Combine(_src, "Other.cs")] = ["line 9: CS0103 'Y' does not exist"],
        }), _store);

        ChangeSet set = await service.StageAsync([Block(EditOp.Merge, "Foo.cs", "public class Foo { public int Y => 2; }")]);

        Assert.False(set.IsClean);
        FileChange f = Assert.Single(set.Files);
        Assert.False(f.Approved);
        Assert.Single(f.CompileErrors);
        Assert.Equal(["Other.cs line 9: CS0103 'Y' does not exist"], set.OtherCompileErrors);
        Assert.Empty(service.Apply(set).Written); // nothing approved
    }

    [Fact]
    public async Task Apply_skips_file_edited_after_staging()
    {
        string fooPath = WriteFile("Foo.cs", Foo, bom: false);
        ChangeSetService service = new(new DiskResolver(_src), null, _store);
        ChangeSet set = await service.StageAsync([Block(EditOp.Merge, "Foo.cs", "public class Foo { public int Y => 2; }")]);

        File.AppendAllText(fooPath, "// edited in VS\r\n");
        ApplyResult r = service.Apply(set);

        Assert.Empty(r.Written);
        Assert.Contains("changed on disk", Assert.Single(r.Skipped));
        Assert.Null(r.SnapshotId);
        Assert.Equal(0, _store.Count);
    }

    [Fact]
    public async Task Undo_refuses_to_overwrite_later_edits_unless_forced()
    {
        string fooPath = WriteFile("Foo.cs", Foo, bom: false);
        ChangeSetService service = new(new DiskResolver(_src), null, _store);
        ChangeSet set = await service.StageAsync([Block(EditOp.Merge, "Foo.cs", "public class Foo { public int Y => 2; }")]);
        service.Apply(set);
        File.AppendAllText(fooPath, "// later edit\r\n");

        UndoResult refused = service.Undo(force: false);
        Assert.False(refused.Success);
        Assert.Equal([fooPath], refused.Conflicts);
        Assert.Contains("later edit", File.ReadAllText(fooPath));

        UndoResult forced = service.Undo(force: true);
        Assert.True(forced.Success);
        Assert.Equal(Foo, File.ReadAllText(fooPath));
    }

    [Fact]
    public async Task Undo_steps_back_through_snapshots()
    {
        string fooPath = WriteFile("Foo.cs", Foo, bom: false);
        ChangeSetService service = new(new DiskResolver(_src), null, _store);

        service.Apply(await service.StageAsync([Block(EditOp.Merge, "Foo.cs", "public class Foo { public int Y => 2; }")]));
        string afterFirst = File.ReadAllText(fooPath);
        await Task.Delay(5); // snapshot folders are named by millisecond
        service.Apply(await service.StageAsync([Block(EditOp.Merge, "Foo.cs", "public class Foo { public int Z => 3; }")]));

        Assert.True(service.Undo(false).Success);
        Assert.Equal(afterFirst, File.ReadAllText(fooPath));
        Assert.True(service.Undo(false).Success);
        Assert.Equal(Foo, File.ReadAllText(fooPath));
        Assert.False(service.Undo(false).Success);
    }

    [Fact]
    public async Task Redo_reapplies_what_undo_removed_byte_exact()
    {
        string fooPath = WriteFile("Foo.cs", Foo, bom: true);
        ChangeSetService service = new(new DiskResolver(_src), null, _store);
        service.Apply(await service.StageAsync([
            Block(EditOp.Merge, "Foo.cs", "public class Foo { public int Y => 2; }"),
            Block(EditOp.Create, "Bar.cs", "class Bar { }"),
        ]));
        byte[] applied = File.ReadAllBytes(fooPath);
        byte[] original = DiskText.Encode(Foo, new UTF8Encoding(true));

        Assert.True(service.Undo(false).Success);
        Assert.Equal(original, File.ReadAllBytes(fooPath));
        Assert.Equal(1, _store.RedoCount);

        UndoResult redo = service.Redo(false);
        Assert.True(redo.Success, redo.Error);
        Assert.Equal(applied, File.ReadAllBytes(fooPath));
        Assert.True(File.Exists(Path.Combine(_src, "Bar.cs"))); // the new file comes back too
        Assert.Equal(0, _store.RedoCount);

        // The snapshot is back on the undo stack: undo and redo alternate.
        Assert.True(service.Undo(false).Success);
        Assert.False(File.Exists(Path.Combine(_src, "Bar.cs")));
        Assert.True(service.Redo(false).Success);
        Assert.Equal(applied, File.ReadAllBytes(fooPath));
        Assert.False(service.Redo(false).Success);
    }

    [Fact]
    public async Task Redo_refuses_after_edits_and_a_new_apply_clears_it()
    {
        string fooPath = WriteFile("Foo.cs", Foo, bom: false);
        ChangeSetService service = new(new DiskResolver(_src), null, _store);
        service.Apply(await service.StageAsync([Block(EditOp.Merge, "Foo.cs", "public class Foo { public int Y => 2; }")]));
        service.Undo(false);

        File.AppendAllText(fooPath, "// edited after undo\r\n");
        UndoResult refused = service.Redo(false);
        Assert.False(refused.Success);
        Assert.Equal([fooPath], refused.Conflicts);
        Assert.Contains("edited after undo", File.ReadAllText(fooPath));

        // A fresh apply starts a new history.
        service.Apply(await service.StageAsync([Block(EditOp.Merge, "Foo.cs", "public class Foo { public int Z => 3; }")]));
        Assert.Equal(0, _store.RedoCount);
        Assert.Equal("Nothing to redo.", service.Redo(false).Error);
    }

    [Fact]
    public async Task Merge_on_xaml_fails_and_retry_prompt_carries_the_file()
    {
        WriteFile("AlienView.xaml", "<StackPanel>\r\n    <TextBlock Text=\"Planet Id\" />\r\n</StackPanel>\r\n", bom: false);
        WriteFile("Foo.cs", Foo, bom: false);
        ChangeSetService service = new(new DiskResolver(_src), null, _store);

        // Copilot's actual reply: a XAML fragment tagged op=merge, placement described in prose.
        ChangeSet set = await service.StageAsync([
            Block(EditOp.Merge, "Foo.cs", "public class Foo { public int Y => 2; }"),
            new EditBlock("AlienView.xaml", EditOp.Merge, "xml", "<StackPanel Orientation=\"Horizontal\" />", 2, 5),
        ]);
        Assert.Contains("op=replace", set.Blocks[1].Details[0]);

        string prompt = RetryPrompt.Build(set, f => File.ReadAllText(Path.Combine(_src, f)))!;
        Assert.Contains("1. AlienView.xaml (op=merge): op=merge only works on .cs files", prompt);
        Assert.Contains("=== BEGIN AlienView.xaml ===\n<StackPanel>\n    <TextBlock Text=\"Planet Id\" />\n</StackPanel>\n=== END AlienView.xaml ===", prompt);
        Assert.DoesNotContain("Foo.cs", prompt); // only failed blocks
        Assert.DoesNotContain("```", prompt);    // Copilot's editor would turn a fence into a code block

        // The retry reply is staged onto the same set: the C# change survives, the failure is gone.
        ChangeSet retried = await service.StageAsync([
            new EditBlock("AlienView.xaml", EditOp.Replace, "xml",
                "<<<<<<< SEARCH\n    <TextBlock Text=\"Planet Id\" />\n=======\n    <TextBlock Text=\"Planet Id\" />\n    <TextBlock Text=\"Has Telepathy\" />\n>>>>>>> REPLACE", 2, 1),
        ], onto: set);

        Assert.Same(set, retried);
        Assert.True(retried.IsClean);
        Assert.Equal(["Foo.cs", "AlienView.xaml"], retried.Files.Select(f => f.RelativePath));
        Assert.Null(RetryPrompt.Build(retried, _ => null));
    }

    [Fact]
    public void Retry_prompt_leaves_out_files_over_budget()
    {
        ChangeSet set = new();
        set.Blocks.Add(new BlockOutcome(Block(EditOp.Replace, "Big.xaml", ""), "Big.xaml", false, ["hunk 1: SEARCH text not found."]));

        string prompt = RetryPrompt.Build(set, _ => new string('x', 50_000))!;

        Assert.Contains("too long to include", prompt);
        Assert.True(prompt.Length < 2_000);
    }

    [Fact]
    public void Unified_diff_has_hunks_with_context()
    {
        string a = string.Join("\n", Enumerable.Range(1, 20).Select(i => $"line {i}")) + "\n";
        string b = a.Replace("line 5\n", "line five\n").Replace("line 18\n", "line 18\nextra\n");

        UnifiedDiff.Result d = UnifiedDiff.Create(a, b, "f.txt");

        Assert.Equal(2, d.Added);
        Assert.Equal(1, d.Removed);
        Assert.StartsWith("--- a/f.txt\n+++ b/f.txt\n@@ -2,7 +2,7 @@\n line 2\n line 3\n line 4\n-line 5\n+line five\n line 6\n", d.Text);
        Assert.Contains("@@ -16,5 +16,6 @@\n line 16\n line 17\n line 18\n+extra\n line 19\n line 20\n", d.Text);
    }

    [Fact]
    public void Unified_diff_of_new_file_is_all_additions()
    {
        UnifiedDiff.Result d = UnifiedDiff.Create(null, "a\nb\n", "n.cs");
        Assert.Equal("--- /dev/null\n+++ b/n.cs\n@@ -0,0 +1,2 @@\n+a\n+b\n", d.Text);
    }
}
