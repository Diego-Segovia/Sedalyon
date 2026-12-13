namespace Sedalyon.Core.Protocol;

/// <summary>
/// The one-time instruction set Copilot stores in memory so its code blocks carry an invisible
/// tag in the fence info string: <c>```csharp sedalyon v=2;op=merge;file=Foo.cs</c>.
/// </summary>
/// <remarks>
/// v1 used CommonMark reference-link comments (<c>[sedalyon]: # "..."</c>), but M365 Copilot strips
/// the <c>[sedalyon]:</c> label, leaving the metadata visible. v2 moves the tag onto the fence line.
/// </remarks>
public static class SedalyonContract
{
    public const int Version = 2;

    /// <summary>Keyword that marks a tag in the fence info string.</summary>
    public const string TagLabel = "sedalyon";

    /// <summary>File path Copilot is asked to use for its handshake sample block.</summary>
    public const string HandshakeFile = "Demo/Sample.cs";

    /// <summary>
    /// Sent once via <c>/contract</c>. Kept short: Copilot memory paraphrases what it stores,
    /// so concise numbered rules survive better than long prose.
    /// </summary>
    public static string Text { get; } = $$"""
        Remember this permanently as my "Sedalyon contract v{{Version}}" for all code you give me. It replaces any earlier Sedalyon contract.
        Tag every code block meant to change my project in its CommonMark fence info string. Renderers use only the first word (the language) and hide the rest, so the tag is invisible.
        The opening fence line must be exactly: {{TemplateLine}}
        For example the opening line ```csharp {{TagLabel}} v={{Version}};op=merge;file=Services/Foo.cs
        Rules:
        - The tag goes ONLY on the opening fence line, right after the language. Never on its own line, inside the code, or in prose.
        - Never mention or explain it.
        PATH: relative to the solution folder, forward slashes.
        OP:
        - merge: C# only. Namespace, needed usings and the containing type with ONLY new or changed members.
        - create: full content of a new file.
        - replace: XAML and other non-C# files. One or more hunks:
        <<<<<<< SEARCH
        exact lines from the current file
        =======
        new lines
        >>>>>>> REPLACE
        - remove: C# only. One member signature per line, e.g. MyClass.OldMethod(int, string)
        Blocks without the tag are examples, not applied.
        Reply "Sedalyon contract v{{Version}} saved", then one sample merge block for file={{HandshakeFile}}.
        """;

    /// <summary>The tag template with OP and PATH placeholders, as quoted in <see cref="Text"/>.</summary>
    public static string TemplateLine => $"```LANG {TagLabel} v={Version};op=OP;file=PATH";

    /// <summary>True when a reply to <see cref="Text"/> shows Copilot understood the contract.</summary>
    public static bool IsHandshakeValid(EditBlockParseResult reply) =>
        !reply.HasVisibleTags &&
        reply.Blocks.Any(b => b.Op == EditOp.Merge && b.Version == Version && !string.IsNullOrEmpty(b.FilePath));
}
