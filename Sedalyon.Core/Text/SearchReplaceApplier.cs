using System.Text;

namespace Sedalyon.Core.Text;

public sealed record SearchReplaceHunk(string Search, string Replace, int Number);

public sealed record SearchReplaceResult(
    bool Success,
    string NewText,
    IReadOnlyList<string> Details,
    IReadOnlyList<string> Errors);

/// <summary>
/// Applies <c>&lt;&lt;&lt;&lt;&lt;&lt;&lt; SEARCH / ======= / &gt;&gt;&gt;&gt;&gt;&gt;&gt; REPLACE</c> hunks to a text file.
/// </summary>
/// <remarks>
/// Each hunk is tried as an exact match, then as a line match ignoring leading/trailing whitespace (the
/// replacement is re-indented to the file). A match must be unique. Hunks apply in order to one buffer,
/// and if any hunk fails nothing is applied.
/// </remarks>
public static class SearchReplaceApplier
{
    public static (List<SearchReplaceHunk> Hunks, List<string> Errors) ParseHunks(string body)
    {
        List<SearchReplaceHunk> hunks = [];
        List<string> errors = [];
        string[] lines = body.Replace("\r\n", "\n").Split('\n');

        int state = 0; // 0 outside, 1 in SEARCH, 2 in REPLACE
        List<string> search = [], replace = [];
        int startLine = 0;

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (IsMarker(line, '<', "SEARCH"))
            {
                if (state != 0)
                    errors.Add($"line {i + 1}: SEARCH starts before the previous hunk ended with REPLACE.");
                state = 1;
                search = [];
                replace = [];
                startLine = i + 1;
            }
            else if (state == 1 && IsDivider(line))
            {
                state = 2;
            }
            else if (IsMarker(line, '>', "REPLACE"))
            {
                if (state != 2)
                {
                    errors.Add($"line {i + 1}: REPLACE without a matching SEARCH and =======.");
                }
                else
                {
                    hunks.Add(new SearchReplaceHunk(string.Join('\n', search), string.Join('\n', replace), hunks.Count + 1));
                }
                state = 0;
            }
            else if (state == 1)
            {
                search.Add(line);
            }
            else if (state == 2)
            {
                replace.Add(line);
            }
            else if (line.Trim().Length > 0)
            {
                errors.Add($"line {i + 1}: text outside a SEARCH/REPLACE hunk: {Shorten(line.Trim())}");
            }
        }

        if (state != 0)
            errors.Add($"line {startLine}: hunk is not closed with >>>>>>> REPLACE.");
        if (hunks.Count == 0 && errors.Count == 0)
            errors.Add("The block has no SEARCH/REPLACE hunks.");
        return (hunks, errors);
    }

    // Copilot sometimes writes 6 or 8 markers instead of 7; accept 5-9.
    private static bool IsMarker(string line, char c, string word)
    {
        string t = line.Trim();
        int n = 0;
        while (n < t.Length && t[n] == c)
            n++;
        return n is >= 5 and <= 9 && t[n..].Trim().Equals(word, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDivider(string line)
    {
        string t = line.Trim();
        return t.Length is >= 5 and <= 9 && t.All(c => c == '=');
    }

    public static SearchReplaceResult Apply(string text, string body)
    {
        (List<SearchReplaceHunk> hunks, List<string> parseErrors) = ParseHunks(body);
        if (parseErrors.Count > 0)
            return new SearchReplaceResult(false, text, [], parseErrors);

        string nl = DetectNewLine(text);
        string buffer = text;
        List<string> details = [];
        List<string> errors = [];

        foreach (SearchReplaceHunk hunk in hunks)
        {
            string? result = ApplyHunk(buffer, hunk, nl, details, errors);
            if (result is null)
                return new SearchReplaceResult(false, text, [], errors);
            buffer = result;
        }

        return new SearchReplaceResult(true, buffer, details, []);
    }

    private static string? ApplyHunk(string buffer, SearchReplaceHunk hunk, string nl, List<string> details, List<string> errors)
    {
        string search = hunk.Search.Replace("\n", nl);
        string replace = hunk.Replace.Replace("\n", nl);

        if (hunk.Search.Trim().Length == 0)
        {
            // An empty SEARCH only makes sense for an empty file: the replacement becomes its content.
            if (buffer.Trim().Length == 0)
            {
                details.Add($"hunk {hunk.Number}: filled the empty file");
                return replace + nl;
            }
            errors.Add($"hunk {hunk.Number}: SEARCH is empty; copy the lines to change from the current file.");
            return null;
        }

        // 1. Exact match.
        List<int> exact = AllIndexes(buffer, search);
        if (exact.Count == 1)
        {
            int start = exact[0], end = start + search.Length;
            // Deleting whole lines: take the line break too, so no empty line is left behind.
            if (replace.Length == 0 && IsLineStart(buffer, start) && buffer.AsSpan(end).StartsWith(nl))
                end += nl.Length;

            // SEARCH left out the line's indentation: indent the replacement's later lines by it too.
            int lineStart = start;
            while (lineStart > 0 && buffer[lineStart - 1] is ' ' or '\t')
                lineStart--;
            if (lineStart < start && IsLineStart(buffer, lineStart))
            {
                string prefix = buffer[lineStart..start];
                replace = string.Join(nl, replace.Split(nl).Select((l, k) => k == 0 || l.Trim().Length == 0 ? l : prefix + l));
            }
            details.Add($"hunk {hunk.Number}: {Verb(hunk)} {LineRange(buffer, start, search)}");
            return buffer[..start] + replace + buffer[end..];
        }
        if (exact.Count > 1)
        {
            errors.Add($"hunk {hunk.Number}: SEARCH matches {exact.Count} places (lines {string.Join(", ", exact.Select(i => LineOf(buffer, i)))}); include more surrounding lines so it is unique.");
            return null;
        }

        // 2. Whole lines, ignoring leading/trailing whitespace.
        string[] fileLines = buffer.Split('\n');
        string[] searchLines = TrimBlankEdges(hunk.Search.Split('\n'));
        string[] fileTrim = [.. fileLines.Select(l => l.Trim())];
        string[] searchTrim = [.. searchLines.Select(l => l.Trim())];

        List<int> windows = [];
        for (int i = 0; i + searchTrim.Length <= fileTrim.Length; i++)
        {
            bool all = true;
            for (int j = 0; j < searchTrim.Length && all; j++)
                all = fileTrim[i + j] == searchTrim[j];
            if (all)
                windows.Add(i);
        }

        if (windows.Count == 1)
        {
            int first = windows[0];
            string toIndent = LeadingWhitespace(fileLines[first]);
            string fromIndent = LeadingWhitespace(searchLines.First(l => l.Trim().Length > 0));
            List<string> replacement = [.. TrimBlankEdges(hunk.Replace.Split('\n'))
                .Select(l => Reindent(l, fromIndent, toIndent))];

            bool crlf = nl == "\r\n";
            // The file's last line has no line break, so a match ending there gets no '\r' on its last line.
            bool endsAtLastLine = first + searchTrim.Length == fileLines.Length;
            List<string> result = [.. fileLines[..first]];
            result.AddRange(replacement.Select((l, k) =>
                crlf && !(endsAtLastLine && k == replacement.Count - 1) ? l + "\r" : l));
            result.AddRange(fileLines[(first + searchTrim.Length)..]);

            details.Add($"hunk {hunk.Number}: {Verb(hunk)} lines {first + 1}-{first + searchTrim.Length} (indentation differed)");
            return string.Join('\n', result);
        }
        if (windows.Count > 1)
        {
            errors.Add($"hunk {hunk.Number}: SEARCH matches {windows.Count} places (lines {string.Join(", ", windows.Select(w => w + 1))}) when ignoring indentation; include more surrounding lines.");
            return null;
        }

        // 3. No match: point at the closest region so the mistake is easy to see.
        errors.Add($"hunk {hunk.Number}: SEARCH text not found in the file. {NearestMatch(fileTrim, searchTrim)}");
        return null;
    }

    private static string Verb(SearchReplaceHunk h) =>
        h.Replace.Trim().Length == 0 ? "deleted" : "replaced";

    private static string Reindent(string line, string fromIndent, string toIndent)
    {
        if (line.Trim().Length == 0)
            return "";
        if (line.StartsWith(fromIndent, StringComparison.Ordinal))
            return toIndent + line[fromIndent.Length..];
        return toIndent + line.TrimStart(' ', '\t');
    }

    private static string NearestMatch(string[] fileTrim, string[] searchTrim)
    {
        if (fileTrim.Length == 0 || searchTrim.Length == 0)
            return "";

        double best = -1;
        int bestAt = 0;
        for (int i = 0; i <= Math.Max(0, fileTrim.Length - searchTrim.Length); i++)
        {
            double score = 0;
            for (int j = 0; j < searchTrim.Length && i + j < fileTrim.Length; j++)
                score += Similarity(fileTrim[i + j], searchTrim[j]);
            score /= searchTrim.Length;
            if (score > best)
            {
                best = score;
                bestAt = i;
            }
        }

        if (best < 0.3)
            return "Nothing similar was found; Copilot may be working from an outdated copy of the file.";

        StringBuilder sb = new($"Closest match at line {bestAt + 1} ({best:P0} similar)");
        for (int j = 0; j < searchTrim.Length && bestAt + j < fileTrim.Length; j++)
        {
            if (fileTrim[bestAt + j] != searchTrim[j])
            {
                sb.Append($"; first difference at line {bestAt + j + 1}: file has '{Shorten(fileTrim[bestAt + j])}', SEARCH has '{Shorten(searchTrim[j])}'");
                break;
            }
        }
        return sb.Append('.').ToString();
    }

    /// <summary>1 - normalized Levenshtein distance, on lines capped at 200 chars.</summary>
    private static double Similarity(string a, string b)
    {
        if (a == b)
            return 1;
        a = a.Length > 200 ? a[..200] : a;
        b = b.Length > 200 ? b[..200] : b;
        if (a.Length == 0 || b.Length == 0)
            return 0;

        int[] prev = new int[b.Length + 1], cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++)
            prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= b.Length; j++)
                cur[j] = Math.Min(Math.Min(prev[j] + 1, cur[j - 1] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (prev, cur) = (cur, prev);
        }
        return 1 - (double)prev[b.Length] / Math.Max(a.Length, b.Length);
    }

    private static string[] TrimBlankEdges(string[] lines)
    {
        int s = 0, e = lines.Length;
        while (s < e && lines[s].Trim().Length == 0) s++;
        while (e > s && lines[e - 1].Trim().Length == 0) e--;
        return lines[s..e];
    }

    private static List<int> AllIndexes(string text, string value)
    {
        List<int> result = [];
        for (int i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + 1, StringComparison.Ordinal))
            result.Add(i);
        return result;
    }

    private static bool IsLineStart(string text, int i) => i == 0 || text[i - 1] == '\n';

    private static int LineOf(string text, int index)
    {
        int line = 1;
        for (int i = 0; i < index; i++)
        {
            if (text[i] == '\n')
                line++;
        }
        return line;
    }

    private static string LineRange(string text, int start, string match)
    {
        int first = LineOf(text, start);
        int last = first + match.Count(c => c == '\n');
        return first == last ? $"line {first}" : $"lines {first}-{last}";
    }

    private static string LeadingWhitespace(string line) =>
        line[..(line.Length - line.TrimStart(' ', '\t').Length)];

    private static string DetectNewLine(string text)
    {
        int lf = text.IndexOf('\n');
        return lf > 0 && text[lf - 1] == '\r' ? "\r\n" : "\n";
    }

    private static string Shorten(string s) => s.Length > 70 ? s[..67] + "..." : s;
}
