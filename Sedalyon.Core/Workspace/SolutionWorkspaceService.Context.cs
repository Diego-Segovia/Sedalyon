using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Sedalyon.Core.Changes;
using Sedalyon.Core.Context;

namespace Sedalyon.Core.Workspace;

public sealed record ContextLookup(string Label, IReadOnlyList<ContextFile> Files, string? Error)
{
    public int Chars => Files.Sum(f => f.Text.Length);
}

public sealed partial class SolutionWorkspaceService
{
    // "AlienViewModel.Save" has an extension too, so only these make a query a file name.
    private static readonly HashSet<string> ContextFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".xaml", ".axaml", ".json", ".csproj", ".props", ".targets", ".xml", ".config", ".resx",
        ".razor", ".cshtml", ".js", ".ts", ".css", ".html", ".md", ".txt", ".sln", ".slnx", ".yml", ".yaml",
        ".manifest", ".appxmanifest",
    };

    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", ".git", ".vs", "node_modules", "packages", "TestResults",
    };

    private const int MaxContextFileChars = 200_000;

    /// <summary>
    /// <paramref name="query"/> is a file path or name (<c>Views/MainPage.xaml</c>), a type (<c>MainViewModel</c>,
    /// every partial file) or a member (<c>MainViewModel.Save</c>, all overloads, protected from body stripping).
    /// Text is read from disk, which is what an apply would overwrite.
    /// </summary>
    public async Task<ContextLookup> FindContextAsync(string query, CancellationToken ct = default)
    {
        query = query.Trim().Trim('"');
        if (Solution is null || RootDirectory is null)
            return new ContextLookup(query, [], "No solution loaded. Run /sln first.");
        if (query.Length == 0)
            return new ContextLookup(query, [], "Name a file, type or member.");

        bool fileLike = query.Contains('/') || query.Contains('\\') || ContextFileExtensions.Contains(Path.GetExtension(query));
        return fileLike ? FindContextFile(query) : await FindContextSymbolAsync(query, ct);
    }

    private ContextLookup FindContextFile(string query)
    {
        string wanted = query.Replace('\\', '/');
        while (wanted.StartsWith("./", StringComparison.Ordinal))
            wanted = wanted[2..];

        List<string> matches = [.. SolutionFiles(RootDirectory!)
            .Select(ToRelativePath)
            .Where(rel => rel.Equals(wanted, StringComparison.OrdinalIgnoreCase) || rel.EndsWith("/" + wanted, StringComparison.OrdinalIgnoreCase))];

        if (matches.Count == 0)
            return new ContextLookup(query, [], $"No file in the solution folder matches {query}.");
        if (matches.Count > 1)
            return new ContextLookup(query, [], $"{query} matches {matches.Count} files: {string.Join(", ", matches.Take(8))}. Use a longer path.");

        string full = ToFullPath(matches[0]);
        if (new FileInfo(full).Length > MaxContextFileChars)
            return new ContextLookup(query, [], $"{matches[0]} is too large to send to Copilot; name a type or member in it instead.");

        return new ContextLookup(matches[0], [new ContextFile(matches[0], DiskText.Read(full).Text, [])], null);
    }

    private async Task<ContextLookup> FindContextSymbolAsync(string query, CancellationToken ct)
    {
        string[] parts = query.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        List<(Document Doc, string FullName)> types = await FindTypesAsync(parts, ct);
        if (types.Count > 0)
            return ReadTypeFiles(query, types, member: null);

        if (parts.Length >= 2)
        {
            types = await FindTypesAsync(parts[..^1], ct);
            if (types.Count > 0)
                return ReadTypeFiles(query, types, member: parts[^1]);
        }

        return new ContextLookup(query, [], $"No file, type or member named {query} in the solution.");
    }

    private ContextLookup ReadTypeFiles(string query, List<(Document Doc, string FullName)> types, string? member)
    {
        List<string> names = [.. types.Select(t => t.FullName).Distinct()];
        if (names.Count > 1)
            return new ContextLookup(query, [], $"{query} matches {names.Count} types: {string.Join(", ", names.Take(8))}. Qualify it with its namespace.");

        List<ContextFile> files = [];
        int memberCount = 0;
        foreach (Document doc in types.Select(t => t.Doc).DistinctBy(d => d.FilePath, StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(doc.FilePath))
                continue;
            string text = DiskText.Read(doc.FilePath!).Text;
            List<TextSpan> keep = [];
            if (member is not null)
            {
                // The workspace may be stale, so the spans come from the disk text.
                SyntaxNode root = CSharpSyntaxTree.ParseText(text, CSharp.CSharpMemberMerger.ParseOptions).GetRoot();
                keep = [.. root.DescendantNodes()
                    .OfType<TypeDeclarationSyntax>()
                    .Where(t => FullTypeName(t) == names[0])
                    .SelectMany(t => t.Members)
                    .Where(m => MemberNames(m).Contains(member, StringComparer.Ordinal))
                    .Select(m => m.FullSpan)];
                if (keep.Count == 0)
                    continue;
                memberCount += keep.Count;
            }
            files.Add(new ContextFile(ToRelativePath(doc.FilePath!), text, keep));
        }

        if (files.Count == 0)
        {
            return new ContextLookup(query, [], member is null
                ? $"{names[0]} is in the solution but its file is not on disk; reload with /sln."
                : $"{names[0]} has no member named {member}.");
        }

        string label = member is not null && memberCount > 1 ? $"{query} ({memberCount} overloads)" : query;
        return new ContextLookup(label, files, null);
    }

    /// <summary>Types whose namespace-qualified name ends with <paramref name="parts"/>.</summary>
    private async Task<List<(Document Doc, string FullName)>> FindTypesAsync(string[] parts, CancellationToken ct)
    {
        string wanted = string.Join(".", parts);
        List<(Document, string)> hits = [];
        foreach (Document doc in SourceDocuments(Solution!))
        {
            if (await doc.GetSyntaxRootAsync(ct) is not SyntaxNode root)
                continue;
            foreach (BaseTypeDeclarationSyntax t in root.DescendantNodes(n => n is not BlockSyntax).OfType<BaseTypeDeclarationSyntax>())
            {
                if (t.Identifier.ValueText != parts[^1])
                    continue;
                string full = FullTypeName(t);
                if (full == wanted || full.EndsWith("." + wanted, StringComparison.Ordinal))
                    hits.Add((doc, full));
            }
        }
        return hits;
    }

    private static string FullTypeName(BaseTypeDeclarationSyntax type) =>
        string.Join(".", type.AncestorsAndSelf().Reverse().Select(n => n switch
        {
            BaseNamespaceDeclarationSyntax ns => ns.Name.ToString(),
            BaseTypeDeclarationSyntax t => t.Identifier.ValueText,
            _ => null,
        }).OfType<string>());

    private static IEnumerable<string> MemberNames(MemberDeclarationSyntax member) => member switch
    {
        MethodDeclarationSyntax m => [m.Identifier.ValueText],
        ConstructorDeclarationSyntax c => [c.Identifier.ValueText],
        DestructorDeclarationSyntax d => ["~" + d.Identifier.ValueText],
        PropertyDeclarationSyntax p => [p.Identifier.ValueText],
        IndexerDeclarationSyntax => ["this"],
        EventDeclarationSyntax e => [e.Identifier.ValueText],
        BaseFieldDeclarationSyntax f => f.Declaration.Variables.Select(v => v.Identifier.ValueText),
        BaseTypeDeclarationSyntax t => [t.Identifier.ValueText],
        DelegateDeclarationSyntax d => [d.Identifier.ValueText],
        _ => [],
    };

    private static IEnumerable<string> SolutionFiles(string root)
    {
        Stack<string> dirs = new([root]);
        while (dirs.Count > 0)
        {
            string dir = dirs.Pop();
            string[] files, subdirs;
            try
            {
                files = Directory.GetFiles(dir);
                subdirs = Directory.GetDirectories(dir);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                continue;
            }
            foreach (string f in files)
                yield return f;
            foreach (string d in subdirs.Where(d => !SkippedFolders.Contains(Path.GetFileName(d))))
                dirs.Push(d);
        }
    }
}
