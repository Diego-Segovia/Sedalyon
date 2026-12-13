using System.Text.RegularExpressions;

namespace Sedalyon.Core.Protocol;

public sealed record EditBlockParseResult(
    IReadOnlyList<EditBlock> Blocks,
    int UntaggedFenceCount,
    IReadOnlyList<string> Problems,
    int VisibleTagCount = 0)
{
    /// <summary>Tags Copilot wrote in a form that markdown renders as visible text or code.</summary>
    public bool HasVisibleTags => VisibleTagCount > 0;

    /// <summary>
    /// True when the reply looks like Copilot forgot or paraphrased the contract:
    /// it contains code but no usable tags, or tags with the wrong version.
    /// </summary>
    public bool HasContractDrift =>
        (UntaggedFenceCount > 0 && Blocks.Count == 0) ||
        Blocks.Any(b => b.Version != SedalyonContract.Version);
}

/// <summary>
/// Extracts Sedalyon-tagged fenced code blocks from Copilot markdown.
/// </summary>
/// <remarks>
/// The tag lives in the fence info string: <c>```csharp sedalyon v=1;op=merge;file=Foo.cs</c>.
/// Renderers use only the first word as the language and ignore the rest, so it stays invisible.
/// Legacy reference-link tags (<c>[sedalyon]: &lt;&gt; "..."</c> or <c># "..."</c>) are still parsed and
/// diagnosed: M365 Copilot strips the <c>[sedalyon]:</c> label (likely as a citation), leaving the
/// metadata visible, which is why the contract moved to the info string.
/// </remarks>
public static partial class EditBlockParser
{
    // [sedalyon]: <> "title" | 'title' | (title), the three CommonMark title forms. "#" accepted as legacy.
    [GeneratedRegex("""^\s*\[sedalyon\]:\s*(?:<>|#)\s*(?:"(?<t>[^"]*)"|'(?<t>[^']*)'|\((?<t>[^)]*)\))\s*$""", RegexOptions.IgnoreCase)]
    private static partial Regex TagRegex();

    // Opening fence: indent, 3+ backticks or tildes, optional info string.
    [GeneratedRegex(@"^(?<indent>[ \t]*)(?<fence>`{3,}|~{3,})(?<info>.*)$")]
    private static partial Regex FenceOpenRegex();

    // Anything that looks like an attempted tag: catches escaped, backticked, bolded or inline variants.
    [GeneratedRegex(@"sedalyon\\?\]\s*:\s*(?:<>|&lt;&gt;|#)", RegexOptions.IgnoreCase)]
    private static partial Regex NearMissTagRegex();

    // Tag inside a fence info string: "sedalyon v=1;op=..." (optionally "sedalyon:"), after or instead of the language.
    [GeneratedRegex(@"(?:^|\s)sedalyon:?\s+(?<attrs>[""'{]?\s*v=.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex InfoTagRegex();

    // The same tag text appearing in prose or code instead of on the fence line.
    [GeneratedRegex(@"\bsedalyon:?\s+[""'{]?\s*v=\d+\s*;", RegexOptions.IgnoreCase)]
    private static partial Regex BareInfoTagRegex();

    // "[sedalyon]:" alone on a line: the destination/title wrapped onto the next line.
    [GeneratedRegex(@"^\s*\[sedalyon\]:\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex DanglingLabelRegex();

    // '<> "v=1;op=..."' or '# "v=1;op=..."': the label was split off or dropped, leaving visible text
    // ('#' becomes a heading).
    [GeneratedRegex("""^\s*(?<dest><>|#{1,6})\s*(?:"(?<t>[^"]*)"|'(?<t>[^']*)'|\((?<t>[^)]*)\))\s*$""")]
    private static partial Regex OrphanTitleRegex();

    private sealed record PendingTag(int Line, Dictionary<string, string> Attributes);

    /// <summary>
    /// Recognizes a tag whose <c>[sedalyon]:</c> label was split off or dropped, leaving its metadata visible.
    /// Returns the title, how many lines it used, and whether it rendered as a heading.
    /// </summary>
    private static bool TryMatchOrphanTitle(string[] lines, int i, out string title, out int consumed, out bool isHeading)
    {
        title = string.Empty;
        consumed = 0;
        isHeading = false;

        int titleLine = i;
        if (DanglingLabelRegex().IsMatch(lines[i]))
        {
            if (i + 1 >= lines.Length)
                return false;
            titleLine = i + 1;
        }

        Match m = OrphanTitleRegex().Match(lines[titleLine]);
        if (!m.Success || !m.Groups["t"].Value.Contains("op=", StringComparison.OrdinalIgnoreCase))
            return false;

        title = m.Groups["t"].Value;
        consumed = titleLine - i + 1;
        isHeading = m.Groups["dest"].Value.StartsWith('#');
        return true;
    }

    public static EditBlockParseResult Parse(string markdown)
    {
        string[] lines = markdown.Replace("\r\n", "\n").Split('\n');
        List<EditBlock> blocks = [];
        List<string> problems = [];
        int untagged = 0;
        int visible = 0;
        PendingTag? pending = null;

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];

            Match tag = TagRegex().Match(line);
            if (tag.Success)
            {
                if (pending is not null)
                    problems.Add($"Line {pending.Line}: tag is not followed by a code block.");

                // A definition cannot interrupt a paragraph: without a blank line above, it renders as text.
                if (i > 0 && !string.IsNullOrWhiteSpace(lines[i - 1]) && !IsFenceOnlyLine(lines[i - 1]) && !TagRegex().IsMatch(lines[i - 1]))
                {
                    visible++;
                    problems.Add($"Line {i + 1}: tag needs a blank line above it, otherwise it renders as paragraph text.");
                }

                pending = new PendingTag(i + 1, ParseAttributes(tag.Groups["t"].Value));
                continue;
            }

            if (TryMatchOrphanTitle(lines, i, out string orphanTitle, out int consumed, out bool isHeading))
            {
                if (pending is not null)
                    problems.Add($"Line {pending.Line}: tag is not followed by a code block.");

                visible++;
                problems.Add(isHeading
                    ? $"Line {i + 1}: the [sedalyon]: label was dropped, so '#' renders the metadata as a large heading. Expected: {SedalyonContract.TemplateLine}"
                    : $"Line {i + 1}: the [sedalyon]: label was dropped or split off, so the metadata renders as text. Expected: {SedalyonContract.TemplateLine}");

                // Still bind it so the edit is usable; the warning makes the handshake fail.
                pending = new PendingTag(i + 1, ParseAttributes(orphanTitle));
                i += consumed - 1;
                continue;
            }

            Match open = FenceOpenRegex().Match(line);
            if (open.Success && IsValidOpeningFence(open))
            {
                int indent = open.Groups["indent"].Value.Length;
                string fence = open.Groups["fence"].Value;
                (string language, string? infoTag) = SplitInfoString(open.Groups["info"].Value);

                int close = FindClosingFence(lines, i + 1, fence, indent);
                string body = string.Join('\n', lines[(i + 1)..close].Select(l => StripIndent(l, indent)));

                // Primary carrier: the tag in the fence info string, which renderers ignore after the language.
                if (infoTag is not null)
                {
                    if (pending is not null)
                        problems.Add($"Line {pending.Line}: separate tag ignored; the fence line already carries one.");
                    pending = new PendingTag(i + 1, ParseAttributes(infoTag));
                }

                if (pending is null && i + 1 < close &&
                    (NearMissTagRegex().IsMatch(lines[i + 1]) || BareInfoTagRegex().IsMatch(lines[i + 1])))
                {
                    visible++;
                    problems.Add($"Line {i + 2}: tag was placed inside the code block, so it renders as code. It must be on the opening fence line: {SedalyonContract.TemplateLine}");
                }

                if (pending is null)
                {
                    untagged++;
                }
                else if (TryCreateBlock(pending, language, body, problems, out EditBlock? block))
                {
                    blocks.Add(block);
                }

                pending = null;
                i = close; // skip past the closing fence (or to EOF if unterminated)
                continue;
            }

            if (NearMissTagRegex().IsMatch(line))
            {
                visible++;
                problems.Add($"Line {i + 1}: malformed tag (escaped, in backticks, formatted or not on its own line) renders visibly: {line.Trim()}");
            }
            else if (BareInfoTagRegex().IsMatch(line))
            {
                visible++;
                problems.Add($"Line {i + 1}: tag was written in the text instead of on the opening fence line, so it renders visibly: {line.Trim()}");
            }

            // Blank lines may sit between a tag and its fence; anything else orphans the tag.
            if (pending is not null && !string.IsNullOrWhiteSpace(line))
            {
                problems.Add($"Line {pending.Line}: tag is not followed by a code block.");
                pending = null;
            }
        }

        if (pending is not null)
            problems.Add($"Line {pending.Line}: tag is not followed by a code block.");

        return new EditBlockParseResult(blocks, untagged, problems, visible);
    }

    /// <summary>
    /// Splits a fence info string such as <c>csharp sedalyon v=1;op=merge;file=A.cs</c> into the
    /// language and the tag attributes. Returns a null tag when the info string carries none.
    /// </summary>
    private static (string Language, string? Tag) SplitInfoString(string info)
    {
        info = info.Trim();
        Match m = InfoTagRegex().Match(info);
        if (!m.Success)
            return (info.Split(' ', 2)[0], null);

        string language = info[..m.Index].Trim().Split(' ', 2)[0];
        string tag = m.Groups["attrs"].Value.Trim().Trim('"', '\'', '{', '}');
        return (language, tag);
    }

    private static bool IsValidOpeningFence(Match open)
    {
        // CommonMark: a backtick fence's info string may not contain backticks.
        return !(open.Groups["fence"].Value[0] == '`' && open.Groups["info"].Value.Contains('`'));
    }

    /// <summary>Returns the index of the closing fence line, or <c>lines.Length</c> if unterminated.</summary>
    private static int FindClosingFence(string[] lines, int start, string openFence, int openIndent)
    {
        char fenceChar = openFence[0];
        for (int j = start; j < lines.Length; j++)
        {
            string trimmed = lines[j].TrimStart(' ', '\t');
            int indent = lines[j].Length - trimmed.Length;
            if (indent > openIndent + 3)
                continue;

            string body = trimmed.TrimEnd();
            if (body.Length >= openFence.Length && body.All(c => c == fenceChar))
                return j;
        }
        return lines.Length;
    }

    private static bool IsFenceOnlyLine(string line)
    {
        string t = line.Trim();
        return t.Length >= 3 && (t.All(c => c == '`') || t.All(c => c == '~'));
    }

    /// <summary>Removes up to <paramref name="count"/> leading whitespace chars (fences nested in list items).</summary>
    private static string StripIndent(string line, int count)
    {
        int n = 0;
        while (n < count && n < line.Length && (line[n] == ' ' || line[n] == '\t'))
            n++;
        return line[n..];
    }

    private static Dictionary<string, string> ParseAttributes(string title)
    {
        Dictionary<string, string> attrs = new(StringComparer.OrdinalIgnoreCase);
        foreach (string part in title.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = part.IndexOf('=');
            if (eq > 0)
                attrs[part[..eq].Trim()] = part[(eq + 1)..].Trim();
        }
        return attrs;
    }

    private static bool TryCreateBlock(
        PendingTag tag,
        string language,
        string body,
        List<string> problems,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out EditBlock? block)
    {
        block = null;
        Dictionary<string, string> a = tag.Attributes;

        if (!a.TryGetValue("op", out string? opText) || !Enum.TryParse(opText, ignoreCase: true, out EditOp op) || !Enum.IsDefined(op))
        {
            problems.Add($"Line {tag.Line}: unknown or missing op '{opText}'.");
            return false;
        }

        int version = 0;
        if (!a.TryGetValue("v", out string? vText) || !int.TryParse(vText, out version))
            problems.Add($"Line {tag.Line}: missing or invalid v=.");

        string? file = a.TryGetValue("file", out string? f) ? NormalizePath(f) : null;
        if (file is not null && !IsSafeRelativePath(file))
        {
            problems.Add($"Line {tag.Line}: file '{file}' must be relative to the solution folder without '..'.");
            return false;
        }

        if (file is null && op is not EditOp.Merge and not EditOp.Remove)
        {
            // merge/remove can locate the file through Roslyn; create/replace cannot.
            problems.Add($"Line {tag.Line}: op={op.ToString().ToLowerInvariant()} requires file=.");
            return false;
        }

        block = new EditBlock(file, op, language, body, version, tag.Line);
        return true;
    }

    private static bool IsSafeRelativePath(string path) =>
        !Path.IsPathRooted(path) &&
        !path.Contains(':') &&
        !path.Split('/').Any(segment => segment == "..");

    private static string? NormalizePath(string path)
    {
        string p = path.Trim().Trim('"', '\'', '`').Replace('\\', '/');
        while (p.StartsWith("./", StringComparison.Ordinal))
            p = p[2..];
        return p.Length == 0 ? null : p;
    }
}
