using System.Text;
using Sedalyon.Core.Protocol;

namespace Sedalyon.Core.Changes;

/// <summary>
/// Builds the prompt for <c>/retry</c>: tells Copilot which blocks failed and why, and includes the current
/// text of their files so SEARCH lines can be copied exactly instead of guessed.
/// </summary>
/// <remarks>
/// File text goes between plain BEGIN/END marker lines, not a code fence: Copilot's editor turns a line that
/// starts with three backticks into a code block while the prompt is inserted.
/// </remarks>
public static class RetryPrompt
{
    /// <summary>M365 Copilot rejects very long prompts; files past this budget are left out with a note.</summary>
    public const int DefaultBudget = 12_000;

    /// <param name="readFile">Returns a solution-relative file's current text, or null if it does not exist.</param>
    /// <returns>Null when no block failed.</returns>
    public static string? Build(ChangeSet set, Func<string, string?> readFile, int budget = DefaultBudget)
    {
        List<BlockOutcome> failed = [.. set.Blocks.Where(b => !b.Success)];
        if (failed.Count == 0)
            return null;

        StringBuilder sb = new();
        sb.Append("Sedalyon could not apply these code blocks from your last reply:\n");
        for (int i = 0; i < failed.Count; i++)
        {
            BlockOutcome b = failed[i];
            string reason = string.Join(" ", b.Details.Where(d => !d.StartsWith("warning ", StringComparison.Ordinal)));
            sb.Append($"{i + 1}. {b.File ?? b.Block.FilePath ?? "(no file)"} (op={b.Block.Op.ToString().ToLowerInvariant()}): {reason}\n");
        }

        sb.Append($"""
            Resend only these changes, following my Sedalyon contract v{SedalyonContract.Version}:
            - .cs files: op=merge, with the namespace and containing type holding only the new or changed members.
            - XAML and every other non-C# file: op=replace with SEARCH/REPLACE hunks, never op=merge. Copy each SEARCH line exactly from the current file below, including indentation, with enough lines to be unique. Do not describe where code goes in prose; the hunks must say it.
            - New files: op=create with the full content.

            """);

        HashSet<string> included = new(StringComparer.OrdinalIgnoreCase);
        int used = sb.Length;
        foreach (string file in failed.Select(b => b.File ?? b.Block.FilePath).OfType<string>())
        {
            if (!included.Add(file) || readFile(file) is not string text)
                continue;

            if (used + text.Length > budget)
            {
                sb.Append($"(The current {file} is too long to include here; ask me for the part you need.)\n");
                continue;
            }

            sb.Append($"Current content of {file}, between the marker lines (the markers are not part of the file):\n");
            sb.Append($"=== BEGIN {file} ===\n");
            sb.Append(text.ReplaceLineEndings("\n").TrimEnd('\n')).Append('\n');
            sb.Append($"=== END {file} ===\n\n");
            used = sb.Length;
        }

        return sb.ToString().TrimEnd();
    }
}
