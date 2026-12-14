using System.Diagnostics;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;
using Sedalyon.Core.Changes;
using Sedalyon.Core.CSharp;
using Sedalyon.Core.Protocol;

namespace Sedalyon.Core.Workspace;

public sealed record SolutionLoadResult(
    bool Success,
    string? SolutionPath,
    IReadOnlyList<string> Projects,
    int DocumentCount,
    IReadOnlyList<string> Diagnostics,
    TimeSpan Elapsed,
    string? Error = null);

/// <summary>A file an edit block applies to, as currently on disk or in the loaded solution.</summary>
/// <param name="RelativePath">Solution-relative, forward slashes.</param>
/// <param name="Exists">False when the file is new (only valid for op=create, or a merge into a new file).</param>
/// <param name="Encoding">The file's encoding on disk, kept when it is written back.</param>
public sealed record EditTarget(string RelativePath, string FullPath, string Text, bool Exists, string? Note = null, Encoding? Encoding = null);

/// <summary>
/// Loads a solution with MSBuildWorkspace and resolves edit blocks to the files they change.
/// </summary>
/// <remarks>
/// Roslyn 5 evaluates projects in an out-of-process BuildHost (shipped in the package's BuildHost-* folders),
/// so MSBuild never loads into the app and Microsoft.Build.Locator is not needed. The machine needs a .NET SDK.
/// </remarks>
public sealed class SolutionWorkspaceService : IDisposable, IEditTargetResolver, ICompileChecker, IXamlChecker
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private MSBuildWorkspace? _workspace;

    public Solution? Solution { get; private set; }
    public string? SolutionPath { get; private set; }
    public string? RootDirectory => SolutionPath is null ? null : Path.GetDirectoryName(SolutionPath);
    public bool IsLoaded => Solution is not null;

    /// <summary>
    /// Accepts a .sln, .slnx or .csproj path, or a folder holding exactly one solution (searched upward too).
    /// </summary>
    public static string? ResolveSolutionPath(string input, out string? error)
    {
        error = null;
        string path = Environment.ExpandEnvironmentVariables(input.Trim().Trim('"'));

        if (File.Exists(path))
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is ".sln" or ".slnx" or ".csproj")
                return Path.GetFullPath(path);
            error = $"'{path}' is not a .sln, .slnx or .csproj file.";
            return null;
        }

        if (!Directory.Exists(path))
        {
            error = $"'{path}' does not exist.";
            return null;
        }

        for (DirectoryInfo? dir = new(Path.GetFullPath(path)); dir is not null; dir = dir.Parent)
        {
            List<string> solutions = [.. dir.EnumerateFiles("*.sln").Concat(dir.EnumerateFiles("*.slnx")).Select(f => f.FullName)];
            if (solutions.Count == 1)
                return solutions[0];
            if (solutions.Count > 1)
            {
                error = $"{dir.FullName} has several solutions; pick one: {string.Join(", ", solutions.Select(Path.GetFileName))}";
                return null;
            }
        }

        error = $"No .sln or .slnx found in '{path}' or its parent folders.";
        return null;
    }

    public async Task<SolutionLoadResult> OpenAsync(string input, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        string? path = ResolveSolutionPath(input, out string? resolveError);
        if (path is null)
            return new SolutionLoadResult(false, null, [], 0, [], TimeSpan.Zero, resolveError);

        await _gate.WaitAsync(ct);
        try
        {
            Stopwatch sw = Stopwatch.StartNew();
            MSBuildWorkspace workspace = MSBuildWorkspace.Create();
            Progress<ProjectLoadProgress>? loadProgress = progress is null ? null : new(p =>
                progress.Report($"{p.Operation} {Path.GetFileNameWithoutExtension(p.FilePath)}{(p.TargetFramework is null ? "" : $" ({p.TargetFramework})")}"));

            Solution solution;
            try
            {
                solution = Path.GetExtension(path).Equals(".csproj", StringComparison.OrdinalIgnoreCase)
                    ? (await workspace.OpenProjectAsync(path, loadProgress, ct)).Solution
                    : await workspace.OpenSolutionAsync(path, loadProgress, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                workspace.Dispose();
                return new SolutionLoadResult(false, path, [], 0, [], sw.Elapsed, ex.Message);
            }

            _workspace?.Dispose();
            _workspace = workspace;
            Solution = solution;
            SolutionPath = path;

            List<string> diagnostics = [.. workspace.Diagnostics
                .OrderBy(d => d.Kind == WorkspaceDiagnosticKind.Failure ? 0 : 1)
                .Select(d => $"{(d.Kind == WorkspaceDiagnosticKind.Failure ? "error" : "warning")}: {d.Message}")];

            List<string> projects = [.. solution.Projects
                .Select(p => p.Name)
                .Distinct()
                .Order(StringComparer.OrdinalIgnoreCase)];

            return new SolutionLoadResult(true, path, projects, SourceDocuments(solution).Count(), diagnostics, sw.Elapsed);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Hand-written C# documents: excludes bin/obj and generated (*.g.cs, *.g.i.cs) files.</summary>
    private static IEnumerable<Document> SourceDocuments(Solution solution) =>
        solution.Projects
            .SelectMany(p => p.Documents)
            .Where(d => d.FilePath is not null && !IsGenerated(d.FilePath))
            .DistinctBy(d => d.FilePath, StringComparer.OrdinalIgnoreCase);

    private static bool IsGenerated(string path)
    {
        string p = path.Replace('\\', '/');
        return p.Contains("/obj/", StringComparison.OrdinalIgnoreCase) ||
            p.Contains("/bin/", StringComparison.OrdinalIgnoreCase) ||
            p.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) ||
            p.EndsWith(".g.i.cs", StringComparison.OrdinalIgnoreCase);
    }

    public string ToRelativePath(string fullPath) =>
        Path.GetRelativePath(RootDirectory ?? throw new InvalidOperationException("No solution loaded."), fullPath).Replace('\\', '/');

    public string ToFullPath(string relativePath) =>
        Path.GetFullPath(Path.Combine(RootDirectory ?? throw new InvalidOperationException("No solution loaded."), relativePath));

    public Document? FindDocument(string relativePath)
    {
        if (Solution is null)
            return null;
        string full = ToFullPath(relativePath);
        return Solution.Projects
            .SelectMany(p => p.Documents)
            .FirstOrDefault(d => string.Equals(d.FilePath, full, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Finds the file a block applies to: the <c>file=</c> path, or, for a C# merge/remove without one,
    /// the file declaring the block's type (the partial that already has the most of its members).
    /// </summary>
    public async Task<(EditTarget? Target, string? Error)> ResolveTargetAsync(EditBlock block, CancellationToken ct = default)
    {
        if (Solution is null || RootDirectory is null)
            return (null, "No solution loaded. Run /sln <path> first.");

        if (block.FilePath is not null)
        {
            string full = ToFullPath(block.FilePath);
            if (!full.StartsWith(Path.TrimEndingDirectorySeparator(RootDirectory) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return (null, $"{block.FilePath} is outside the solution folder.");

            // Disk, not the workspace: it is what apply overwrites, and the workspace can be stale.
            if (File.Exists(full))
            {
                (string text, Encoding encoding) = DiskText.Read(full);
                return (new EditTarget(block.FilePath, full, text, true, Encoding: encoding), null);
            }

            return (new EditTarget(block.FilePath, full, "", false), null);
        }

        if (block.Op is not (EditOp.Merge or EditOp.Remove))
            return (null, $"op={block.Op.ToString().ToLowerInvariant()} needs file=.");

        IReadOnlyList<(string Name, int Arity)> types = CSharpMemberMerger.ReferencedTypes(block.Body, block.Op == EditOp.Remove);
        if (types.Count == 0)
            return (null, "The block names no type, so its file cannot be found; add file= to the tag.");
        if (types.Count > 1)
            return (null, $"The block spans several types ({string.Join(", ", types.Select(t => t.Name))}); add file= to the tag.");

        (string name, int arity) = types[0];
        List<(Document Doc, string Text)> candidates = [];
        foreach (Document doc in SourceDocuments(Solution))
        {
            if (await doc.GetSyntaxRootAsync(ct) is not CompilationUnitSyntax root)
                continue;
            bool declares = root.DescendantNodes(n => n is not BlockSyntax and not ExpressionSyntax)
                .OfType<BaseTypeDeclarationSyntax>()
                .Any(t => t.Identifier.ValueText == name && MemberKey.Arity(t) == arity);
            if (declares)
                candidates.Add((doc, (await doc.GetTextAsync(ct)).ToString()));
        }

        if (candidates.Count == 0)
            return (null, $"No file in the solution declares {name}; add file= to the tag.");

        (Document Doc, string Text) best = candidates
            .OrderByDescending(c => block.Op == EditOp.Merge ? CSharpMemberMerger.CountMatchingMembers(c.Text, block.Body) : 0)
            .ThenBy(c => c.Doc.FilePath!.Length)
            .First();

        string relative = ToRelativePath(best.Doc.FilePath!);
        string? note = candidates.Count > 1
            ? $"{name} is partial across {candidates.Count} files; chose {relative}."
            : null;
        if (!File.Exists(best.Doc.FilePath))
            return (null, $"{relative} is in the solution but not on disk; reload with /sln.");
        (string diskText, Encoding diskEncoding) = DiskText.Read(best.Doc.FilePath!);
        return (new EditTarget(relative, best.Doc.FilePath!, diskText, true, note, diskEncoding), null);
    }

    /// <summary>
    /// Compiles the affected projects (and those depending on them) before and after the changes, and
    /// returns only the errors the changes add. Comparing against "before" filters out errors the project
    /// already had, such as WinUI generated-code noise.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, List<string>>> FindNewErrorsAsync(
        IReadOnlyList<(string FullPath, string? OldText, string NewText)> changes, CancellationToken ct = default)
    {
        Dictionary<string, List<string>> result = new(StringComparer.OrdinalIgnoreCase);
        Solution? solution = Solution;
        if (solution is null)
            return result;

        Solution before = solution, after = solution;
        HashSet<ProjectId> affected = [];

        foreach ((string path, string? oldText, string newText) in changes)
        {
            if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                continue;

            var ids = solution.GetDocumentIdsWithFilePath(path);
            if (ids.Length > 0)
            {
                foreach (DocumentId id in ids)
                {
                    if (oldText is not null)
                        before = before.WithDocumentText(id, SourceText.From(oldText));
                    after = after.WithDocumentText(id, SourceText.From(newText));
                    affected.Add(id.ProjectId);
                }
            }
            else if (OwningProject(solution, path) is Project project)
            {
                after = after.AddDocument(DocumentId.CreateNewId(project.Id), Path.GetFileName(path), SourceText.From(newText), filePath: path);
                affected.Add(project.Id);
            }
        }

        ProjectDependencyGraph graph = solution.GetProjectDependencyGraph();
        foreach (ProjectId id in affected.ToList())
            affected.UnionWith(graph.GetProjectsThatTransitivelyDependOnThisProject(id));

        foreach (ProjectId id in affected)
        {
            Compilation? beforeComp = await before.GetProject(id)!.GetCompilationAsync(ct);
            Compilation? afterComp = await after.GetProject(id)!.GetCompilationAsync(ct);
            if (beforeComp is null || afterComp is null)
                continue;

            // Match by id + message, not location: unchanged errors move when lines are inserted above them.
            Dictionary<string, int> existing = [];
            foreach (Diagnostic d in Errors(beforeComp))
                existing[ErrorKey(d)] = existing.GetValueOrDefault(ErrorKey(d)) + 1;

            foreach (Diagnostic d in Errors(afterComp))
            {
                string key = ErrorKey(d);
                if (existing.GetValueOrDefault(key) > 0)
                {
                    existing[key]--;
                    continue;
                }

                FileLinePositionSpan span = d.Location.GetLineSpan();
                string file = span.Path is { Length: > 0 } p ? p : "";
                if (!result.TryGetValue(file, out List<string>? list))
                    result[file] = list = [];
                string text = $"line {span.StartLinePosition.Line + 1}: {d.Id} {d.GetMessage()}";
                if (!list.Contains(text))
                    list.Add(text);
            }
        }

        foreach (List<string> list in result.Values)
            list.Sort((x, y) => LineOf(x).CompareTo(LineOf(y)));
        return result;

        static int LineOf(string error) =>
            int.TryParse(error.AsSpan(5, error.IndexOf(':') - 5), out int line) ? line : 0;

        static IEnumerable<Diagnostic> Errors(Compilation c) =>
            c.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error);

        static string ErrorKey(Diagnostic d) => $"{d.Id}|{d.GetMessage()}";
    }

    private static readonly System.Xml.Linq.XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    // Common WinUI/WPF events; attributes ending in the suffixes below are treated as events too.
    private static readonly HashSet<string> XamlEvents = new(StringComparer.Ordinal)
    {
        "Loaded", "Unloaded", "Loading", "Checked", "Unchecked", "Indeterminate", "Tapped", "DoubleTapped",
        "RightTapped", "Holding", "KeyDown", "KeyUp", "GotFocus", "LostFocus", "Toggled", "Opened", "Closed",
        "Opening", "Closing", "Activated", "Drop", "DragOver", "DragEnter", "DragLeave", "DragStarting",
        "ItemClick", "Navigated", "Navigating", "NavigationFailed", "QuerySubmitted", "SuggestionChosen",
        "ManipulationDelta", "ManipulationStarted", "ManipulationCompleted", "ContextRequested",
    };

    private static readonly string[] XamlEventSuffixes =
        ["Click", "Changed", "Changing", "Pressed", "Released", "Entered", "Exited", "Invoked", "Requested", "Completed"];

    private static bool IsXamlEvent(string name) =>
        XamlEvents.Contains(name) || XamlEventSuffixes.Any(s => name.EndsWith(s, StringComparison.Ordinal));

    /// <summary>
    /// Warns when x:Class names no type in the solution, or an event attribute (<c>Click="OnSave"</c>)
    /// names no method in that type. Staged C# texts count, so a handler added in the same reply passes.
    /// </summary>
    public IReadOnlyList<string> CheckXaml(string xamlText, IReadOnlyDictionary<string, string> stagedTexts)
    {
        System.Xml.Linq.XDocument doc;
        try
        {
            doc = System.Xml.Linq.XDocument.Parse(xamlText);
        }
        catch (System.Xml.XmlException)
        {
            return [];
        }

        string? xClass = doc.Root?.Attribute(XamlNs + "Class")?.Value;
        if (xClass is null || Solution is null)
            return []; // resource dictionaries and the like have no code-behind

        int dot = xClass.LastIndexOf('.');
        string ns = dot < 0 ? "" : xClass[..dot];
        string name = xClass[(dot + 1)..];

        // Every hand-written C# text, with staged versions replacing (or adding to) the solution's.
        Dictionary<string, string> texts = new(StringComparer.OrdinalIgnoreCase);
        foreach (Document d in SourceDocuments(Solution))
        {
            if (d.TryGetText(out SourceText? t))
                texts[d.FilePath!] = t.ToString();
            else if (File.Exists(d.FilePath))
                texts[d.FilePath!] = File.ReadAllText(d.FilePath!);
        }
        foreach ((string path, string text) in stagedTexts)
        {
            if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                texts[path] = text;
        }

        HashSet<string> methods = new(StringComparer.Ordinal);
        bool found = false;
        foreach (string text in texts.Values)
        {
            // Cheap filter before parsing.
            if (!text.Contains(name, StringComparison.Ordinal))
                continue;
            SyntaxNode root = CSharpSyntaxTree.ParseText(text, CSharpMemberMerger.ParseOptions).GetRoot();
            foreach (ClassDeclarationSyntax cls in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                string clsNs = string.Join(".", cls.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(n => n.Name.ToString()));
                if (cls.Identifier.ValueText != name || clsNs != ns)
                    continue;
                found = true;
                methods.UnionWith(cls.Members.OfType<MethodDeclarationSyntax>().Select(m => m.Identifier.ValueText));
            }
        }

        if (!found)
            return [$"x:Class=\"{xClass}\" matches no class in the solution."];

        List<string> warnings = [];
        foreach (System.Xml.Linq.XElement element in doc.Root!.DescendantsAndSelf())
        {
            foreach (System.Xml.Linq.XAttribute attr in element.Attributes())
            {
                if (attr.IsNamespaceDeclaration || attr.Name.Namespace != System.Xml.Linq.XNamespace.None)
                    continue;
                string value = attr.Value.Trim();
                if (!IsXamlEvent(attr.Name.LocalName) || !SyntaxFacts.IsValidIdentifier(value))
                    continue;
                if (!methods.Contains(value))
                    warnings.Add($"{element.Name.LocalName} {attr.Name.LocalName}=\"{value}\": {name} has no method {value}.");
            }
        }
        return warnings;
    }

    /// <summary>The project whose folder most closely contains <paramref name="path"/>.</summary>
    private static Project? OwningProject(Solution solution, string path) =>
        solution.Projects
            .Where(p => p.FilePath is not null &&
                path.StartsWith(Path.GetDirectoryName(p.FilePath)! + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => p.FilePath!.Length)
            .FirstOrDefault();

    /// <summary>
    /// Keeps the loaded solution in step with files Sedalyon wrote or restored, without a full reload.
    /// New .cs files join their owning project; deleted ones leave it.
    /// </summary>
    public void UpdateDocuments(IEnumerable<(string FullPath, string? Text)> files)
    {
        Solution? solution = Solution;
        if (solution is null)
            return;

        foreach ((string path, string? text) in files)
        {
            var ids = solution.GetDocumentIdsWithFilePath(path);
            if (text is null)
            {
                foreach (DocumentId id in ids)
                    solution = solution.RemoveDocument(id);
            }
            else if (ids.Length > 0)
            {
                foreach (DocumentId id in ids)
                    solution = solution.WithDocumentText(id, SourceText.From(text));
            }
            else if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && OwningProject(solution, path) is Project project)
            {
                solution = solution.AddDocument(DocumentId.CreateNewId(project.Id), Path.GetFileName(path), SourceText.From(text), filePath: path);
            }
        }
        Solution = solution;
    }

    /// <summary>Runs a C# merge or remove block against its target without writing anything.</summary>
    public async Task<(EditTarget? Target, CSharpEditResult? Result, string? Error)> PreviewCSharpAsync(EditBlock block, CancellationToken ct = default)
    {
        (EditTarget? target, string? error) = await ResolveTargetAsync(block, ct);
        if (target is null)
            return (null, null, error);

        if (!target.Exists)
            return (target, null, block.Op == EditOp.Merge
                ? $"{target.RelativePath} does not exist; use op=create for new files."
                : $"{target.RelativePath} does not exist.");

        CSharpEditResult result = block.Op == EditOp.Remove
            ? CSharpMemberMerger.Remove(target.Text, block.Body)
            : CSharpMemberMerger.Merge(target.Text, block.Body);
        return (target, result, null);
    }

    public void Dispose()
    {
        _workspace?.Dispose();
        _gate.Dispose();
    }
}
