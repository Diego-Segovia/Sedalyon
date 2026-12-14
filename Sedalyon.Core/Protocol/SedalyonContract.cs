namespace Sedalyon.Core.Protocol;

/// <summary>
/// The one-time instruction set Copilot stores in memory so its code blocks carry an invisible
/// tag in the fence info string: <c>```csharp sedalyon v=3;op=merge;file=Foo.cs</c>.
/// </summary>
/// <remarks>
/// v1 used CommonMark reference-link comments (<c>[sedalyon]: # "..."</c>), but M365 Copilot strips
/// the <c>[sedalyon]:</c> label, leaving the metadata visible. v2 moved the tag onto the fence line.
/// v3 ties the op to the file extension, because under v2 Copilot sent XAML fragments as op=merge.
/// </remarks>
public static class SedalyonContract
{
    /// <summary>v3: the op is chosen by file extension, after Copilot used merge on XAML under v2.</summary>
    public const int Version = 3;

    /// <summary>Keyword that marks a tag in the fence info string.</summary>
    public const string TagLabel = "sedalyon";

    /// <summary>File path Copilot is asked to use for its handshake merge sample.</summary>
    public const string HandshakeFile = "Demo/Sample.cs";

    /// <summary>File path Copilot is asked to use for its handshake replace sample.</summary>
    public const string HandshakeXamlFile = "Demo/Sample.xaml";

    /// <summary>
    /// Sent once via <c>/contract</c>. Kept short: Copilot memory paraphrases what it stores,
    /// so a few blunt rules survive better than long prose.
    /// </summary>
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

    /// <summary>The tag template with OP and PATH placeholders, as quoted in <see cref="Text"/>.</summary>
    public static string TemplateLine => $"```LANG {TagLabel} v={Version};op=OP;file=PATH";

    /// <summary>True when a reply to <see cref="Text"/> shows Copilot understood the contract.</summary>
    /// <remarks>
    /// Needs both samples at the current version: a merge on a .cs file and a replace on a non-.cs file,
    /// and no merge on a non-.cs file (the v2 failure this version exists to prevent).
    /// </remarks>
    public static bool IsHandshakeValid(EditBlockParseResult reply) =>
        !reply.HasVisibleTags &&
        reply.Blocks.All(b => b.Version == Version) &&
        reply.Blocks.Any(b => b.Op == EditOp.Merge && IsCSharp(b.FilePath)) &&
        reply.Blocks.Any(b => b.Op == EditOp.Replace && b.FilePath is not null && !IsCSharp(b.FilePath)) &&
        !reply.Blocks.Any(b => b.Op is EditOp.Merge or EditOp.Remove && b.FilePath is not null && !IsCSharp(b.FilePath));

    private static bool IsCSharp(string? path) =>
        path?.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) == true;
}
