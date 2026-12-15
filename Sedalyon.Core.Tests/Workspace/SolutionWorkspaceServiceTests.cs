using Microsoft.CodeAnalysis.Text;
using Sedalyon.Core.Context;
using Sedalyon.Core.CSharp;
using Sedalyon.Core.Protocol;
using Sedalyon.Core.Workspace;
using Xunit.Abstractions;

namespace Sedalyon.Core.Tests.Workspace;

// Slow: loads this repository's own solution through MSBuildWorkspace.
[Trait("Category", "Integration")]
public class SolutionWorkspaceServiceTests(ITestOutputHelper output)
{
    private static string RepoRoot()
    {
        for (DirectoryInfo? d = new(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            if (File.Exists(Path.Combine(d.FullName, "Sedalyon.slnx")))
                return d.FullName;
        }
        throw new InvalidOperationException("Sedalyon.slnx not found above " + AppContext.BaseDirectory);
    }

    [Fact]
    public void Folder_resolves_to_its_solution()
    {
        string? path = SolutionWorkspaceService.ResolveSolutionPath(Path.Combine(RepoRoot(), "Sedalyon.Core"), out string? error);
        Assert.Null(error);
        Assert.Equal("Sedalyon.slnx", Path.GetFileName(path));
    }

    [Fact]
    public async Task Loads_repo_solution_and_resolves_targets()
    {
        using SolutionWorkspaceService service = new();
        SolutionLoadResult load = await service.OpenAsync(RepoRoot());

        output.WriteLine($"{load.Elapsed.TotalSeconds:F1}s, {load.DocumentCount} documents, projects: {string.Join(", ", load.Projects)}");
        foreach (string d in load.Diagnostics)
            output.WriteLine(d);

        Assert.True(load.Success, load.Error + "\n" + string.Join("\n", load.Diagnostics));
        Assert.Contains("Sedalyon.Core", load.Projects);
        Assert.NotNull(service.FindDocument("Sedalyon.Core/CSharp/MemberKey.cs"));

        // No file=: located by the type the snippet declares.
        EditBlock merge = new(null, EditOp.Merge, "csharp",
            "namespace Sedalyon.Core.Protocol;\npublic static partial class EditBlockParser\n{\n    public static int Answer() => 42;\n}", 2, 1);
        (EditTarget? target, CSharpEditResult? result, string? error) = await service.PreviewCSharpAsync(merge);

        Assert.Null(error);
        Assert.Equal("Sedalyon.Core/Protocol/EditBlockParser.cs", target!.RelativePath);
        Assert.True(result!.Success, string.Join("\n", result.Errors));
        Assert.Contains("public static int Answer() => 42;", result.NewText);

        // file= pointing at a file that is not in any project is read from disk.
        (EditTarget? xaml, string? xamlError) = await service.ResolveTargetAsync(
            new EditBlock("MainWindow.xaml", EditOp.Replace, "xml", "", 2, 1));
        Assert.Null(xamlError);
        Assert.True(xaml!.Exists);
        Assert.Contains("<Window", xaml.Text);

        // Compile check: only errors the change adds, including ones in other files and projects.
        string parserPath = service.ToFullPath("Sedalyon.Core/Protocol/EditBlockParser.cs");
        string parserText = File.ReadAllText(parserPath);
        string broken = Sedalyon.Core.CSharp.CSharpMemberMerger.Merge(parserText,
            "namespace Sedalyon.Core.Protocol;\npublic static partial class EditBlockParser\n{\n    public static int Bad() => \"text\";\n}").NewText;
        string removed = Sedalyon.Core.CSharp.CSharpMemberMerger.Remove(broken, "EditBlockParser.Parse(string)").NewText;

        IReadOnlyDictionary<string, List<string>> errors = await service.FindNewErrorsAsync([(parserPath, parserText, removed)]);
        foreach ((string file, List<string> list) in errors)
            output.WriteLine($"{file}: {string.Join(" | ", list)}");

        Assert.Contains(errors[parserPath], e => e.Contains("CS0029"));
        Assert.Contains(errors.Keys, k => k.EndsWith("WebMessageRouter.cs", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(errors.Keys, k => k.EndsWith("EditBlockParserTests.cs", StringComparison.OrdinalIgnoreCase));

        // XAML cross-check: a handler is missing until a staged code-behind adds it.
        string withHandler = xaml.Text.Replace("</Window>", "<Button Click=\"OnSedalyonTest\" />\n</Window>");
        Assert.NotEqual(xaml.Text, withHandler);
        Assert.Contains(service.CheckXaml(withHandler, new Dictionary<string, string>()), w => w.Contains("OnSedalyonTest"));

        string codeBehindPath = service.ToFullPath("MainWindow.xaml.cs");
        string codeBehind = Sedalyon.Core.CSharp.CSharpMemberMerger.Merge(File.ReadAllText(codeBehindPath),
            "namespace Sedalyon;\npublic sealed partial class MainWindow\n{\n    private void OnSedalyonTest(object s, Microsoft.UI.Xaml.RoutedEventArgs e) { }\n}").NewText;
        Assert.Empty(service.CheckXaml(withHandler, new Dictionary<string, string> { [codeBehindPath] = codeBehind }));

        Assert.Contains(service.CheckXaml(withHandler.Replace("x:Class=\"Sedalyon.MainWindow\"", "x:Class=\"Sedalyon.Nope\""),
            new Dictionary<string, string>()), w => w.Contains("matches no class"));

        await AssertContextLookups(service);
    }

    private static async Task AssertContextLookups(SolutionWorkspaceService service)
    {
        ContextLookup type = await service.FindContextAsync("SnapshotStore");
        Assert.Null(type.Error);
        ContextFile typeFile = Assert.Single(type.Files);
        Assert.Equal("Sedalyon.Core/Changes/SnapshotStore.cs", typeFile.RelativePath);
        Assert.Empty(typeFile.Keep);

        ContextLookup member = await service.FindContextAsync("SnapshotStore.RedoLatest");
        Assert.Null(member.Error);
        TextSpan kept = Assert.Single(Assert.Single(member.Files).Keep);
        Assert.Contains("public UndoResult RedoLatest(bool force)", member.Files[0].Text.Substring(kept.Start, kept.Length));

        ContextLookup qualified = await service.FindContextAsync("Sedalyon.Core.Changes.SnapshotStore.Builder");
        Assert.Null(qualified.Error);

        ContextLookup xaml = await service.FindContextAsync("MainWindow.xaml");
        Assert.Null(xaml.Error);
        Assert.Equal("MainWindow.xaml", Assert.Single(xaml.Files).RelativePath);

        ContextLookup css = await service.FindContextAsync("Css/layout.css");
        Assert.Equal("wwwroot/Css/layout.css", Assert.Single(css.Files).RelativePath);

        Assert.Contains("has no member named Nope", (await service.FindContextAsync("SnapshotStore.Nope")).Error);
        Assert.Contains("No file, type or member", (await service.FindContextAsync("NoSuchThing")).Error);
        Assert.Contains("No file in the solution folder", (await service.FindContextAsync("Nope/Missing.cs")).Error);
    }
}
