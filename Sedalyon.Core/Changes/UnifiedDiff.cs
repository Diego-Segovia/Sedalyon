using System.Text;
using DiffPlex;
using DiffPlex.Model;

namespace Sedalyon.Core.Changes;

/// <summary>Line diff in unified format (<c>@@ -a,n +b,m @@</c> hunks with context lines).</summary>
public static class UnifiedDiff
{
    public sealed record Result(string Text, int Added, int Removed);

    /// <param name="maxLines">Output is cut after this many hunk lines, so a huge new file cannot flood the UI.</param>
    public static Result Create(string? oldText, string newText, string path, int context = 3, int maxLines = 2000)
    {
        DiffResult diff = Differ.Instance.CreateLineDiffs(oldText ?? "", newText, ignoreWhitespace: false);
        string[] a = oldText is null or "" ? [] : [.. diff.PiecesOld];
        string[] b = newText.Length == 0 ? [] : [.. diff.PiecesNew];
        List<DiffBlock> blocks = [.. diff.DiffBlocks];

        StringBuilder sb = new();
        sb.Append(oldText is null ? "--- /dev/null" : $"--- a/{path}").Append('\n');
        sb.Append($"+++ b/{path}").Append('\n');

        // A final newline makes DiffPlex report an empty last piece; it is not a line.
        int aLen = a.Length - (oldText?.EndsWith('\n') == true ? 1 : 0);
        int bLen = b.Length - (newText.EndsWith('\n') ? 1 : 0);

        int added = 0, removed = 0, lines = 0;
        bool truncated = false;
        List<string> hunk = [];
        int oldCount = 0, newCount = 0;

        for (int i = 0; i < blocks.Count;)
        {
            // Blocks closer than two contexts apart share a hunk.
            int j = i;
            while (j + 1 < blocks.Count &&
                   blocks[j + 1].DeleteStartA - (blocks[j].DeleteStartA + blocks[j].DeleteCountA) <= 2 * context)
                j++;

            int aStart = Math.Max(0, blocks[i].DeleteStartA - context);
            int aEnd = Math.Min(aLen, blocks[j].DeleteStartA + blocks[j].DeleteCountA + context);
            int bStart = blocks[i].InsertStartB - (blocks[i].DeleteStartA - aStart);
            oldCount = 0;
            newCount = 0;
            hunk.Clear();

            int pos = aStart;
            for (int k = i; k <= j; k++)
            {
                DiffBlock block = blocks[k];
                for (; pos < block.DeleteStartA && pos < aLen; pos++)
                    Context(a[pos]);
                for (int d = block.DeleteStartA; d < block.DeleteStartA + block.DeleteCountA && d < aLen; d++)
                {
                    hunk.Add("-" + a[d]);
                    oldCount++;
                    removed++;
                }
                for (int n = block.InsertStartB; n < block.InsertStartB + block.InsertCountB && n < bLen; n++)
                {
                    hunk.Add("+" + b[n]);
                    newCount++;
                    added++;
                }
                pos = block.DeleteStartA + block.DeleteCountA;
            }
            for (; pos < aEnd; pos++)
                Context(a[pos]);

            if (hunk.Count > 0)
            {
                // Unified diff numbers an empty range by the line before it.
                int aFirst = oldCount == 0 ? aStart : aStart + 1;
                int bFirst = newCount == 0 ? bStart : bStart + 1;
                sb.Append($"@@ -{aFirst},{oldCount} +{bFirst},{newCount} @@\n");
                foreach (string l in hunk)
                    Line(l);
            }

            i = j + 1;
        }

        if (truncated)
            sb.Append($"… diff cut at {maxLines} lines\n");

        return new Result(sb.ToString(), added, removed);

        void Context(string text)
        {
            hunk.Add(" " + text);
            oldCount++;
            newCount++;
        }

        void Line(string text)
        {
            if (++lines > maxLines)
            {
                truncated = true;
                return;
            }
            sb.Append(text).Append('\n');
        }
    }
}
