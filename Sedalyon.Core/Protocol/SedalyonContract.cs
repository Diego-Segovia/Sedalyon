namespace Sedalyon.Core.Protocol;

// The tag lives in the fence info string because M365 Copilot strips CommonMark link labels.
public static class SedalyonContract
{
    public const int Version = 3;

    public const string TagLabel = "sedalyon";

    public const string HandshakeFile = "Demo/Sample.cs";

    public const string HandshakeXamlFile = "Demo/Sample.xaml";

    // Kept short: Copilot memory paraphrases what it stores, so blunt rules survive better than prose.
    public static string Text { get; } = $$"""
        Remember this permanently as my "Sedalyon contract v{{Version}}" for all code you give me. It replaces any earlier version.
        Tag every code block that changes my project in its fence info string; renderers show only the language, so the tag stays hidden.
        The opening fence line must be exactly: {{TemplateLine}}
        Tag only there, never in code or prose, never explained. PATH is relative to the solution folder, forward slashes.
        OP depends only on the file extension:
        - .cs: merge (namespace, needed usings, containing type with ONLY new or changed members) or remove (one signature per line, e.g. MyClass.OldMethod(int, string)).
        - Any other file (.xaml, .xml, .csproj, .json...): replace, NEVER merge. Body is hunks; SEARCH is copied exactly from the current file:
        <<<<<<< SEARCH
        current lines
        =======
        new lines
        >>>>>>> REPLACE
        - New file of any type: create, with the full content.
        Example opening lines: ```csharp {{TagLabel}} v={{Version}};op=merge;file=Services/Foo.cs and ```xml {{TagLabel}} v={{Version}};op=replace;file=Views/Main.xaml
        Untagged blocks are examples, never applied.
        Reply "Sedalyon contract v{{Version}} saved", then a sample merge block for {{HandshakeFile}} and a sample replace block for {{HandshakeXamlFile}}.
        """;

    public static string TemplateLine => $"```LANG {TagLabel} v={Version};op=OP;file=PATH";

    /// <summary>Needs a merge sample on a .cs file, a replace sample on a non-.cs file, and no merge on a non-.cs file.</summary>
    public static bool IsHandshakeValid(EditBlockParseResult reply) =>
        !reply.HasVisibleTags &&
        reply.Blocks.All(b => b.Version == Version) &&
        reply.Blocks.Any(b => b.Op == EditOp.Merge && IsCSharp(b.FilePath)) &&
        reply.Blocks.Any(b => b.Op == EditOp.Replace && b.FilePath is not null && !IsCSharp(b.FilePath)) &&
        !reply.Blocks.Any(b => b.Op is EditOp.Merge or EditOp.Remove && b.FilePath is not null && !IsCSharp(b.FilePath));

    private static bool IsCSharp(string? path) =>
        path?.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) == true;
}
