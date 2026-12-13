namespace Sedalyon.Core.Protocol;

public enum EditOp
{
    /// <summary>C# only: namespace + type(s) containing only new/changed members.</summary>
    Merge,
    /// <summary>Full content of a new file.</summary>
    Create,
    /// <summary>SEARCH/REPLACE hunks for XAML and other non-C# text files.</summary>
    Replace,
    /// <summary>C# only: one member signature per line to delete.</summary>
    Remove,
    /// <summary>Context sent *to* Copilot; never applied.</summary>
    Context
}

/// <summary>A tagged code block extracted from a Copilot reply.</summary>
/// <param name="FilePath">Solution-relative path with forward slashes, or null if the tag omitted it.</param>
/// <param name="Language">The fence info string's first word (e.g. "csharp", "xml"); empty if none.</param>
/// <param name="Body">Fence content with the block's indentation removed, lines joined with '\n'.</param>
/// <param name="Line">1-based line of the tag in the reply markdown.</param>
public sealed record EditBlock(
    string? FilePath,
    EditOp Op,
    string Language,
    string Body,
    int Version,
    int Line);
