using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sedalyon.Core.CSharp;

/// <summary>Line, indentation and newline helpers for splicing snippet text into a file.</summary>
internal sealed class TextLayout
{
    private const int TabWidth = 4;

    public string Text { get; }
    public string NewLine { get; }
    /// <summary>One indentation level: a tab, or a run of spaces.</summary>
    public string IndentUnit { get; }

    public TextLayout(string text)
    {
        Text = text;
        NewLine = DetectNewLine(text);
        IndentUnit = DetectIndentUnit(text);
    }

    public int LineStart(int position)
    {
        int i = Math.Min(position, Text.Length);
        while (i > 0 && Text[i - 1] != '\n')
            i--;
        return i;
    }

    /// <summary>Position just past the newline that ends the line containing <paramref name="position"/>.</summary>
    public int NextLineStart(int position)
    {
        int i = position;
        while (i < Text.Length && Text[i] != '\n')
            i++;
        return i < Text.Length ? i + 1 : i;
    }

    /// <summary>True when only spaces or tabs precede <paramref name="position"/> on its line.</summary>
    public bool StartsLine(int position)
    {
        for (int i = LineStart(position); i < position; i++)
        {
            if (Text[i] is not (' ' or '\t'))
                return false;
        }
        return true;
    }

    /// <summary>True when only whitespace follows <paramref name="position"/> on its line.</summary>
    public bool EndsLine(int position)
    {
        for (int i = position; i < Text.Length && Text[i] != '\n'; i++)
        {
            if (Text[i] is not (' ' or '\t' or '\r'))
                return false;
        }
        return true;
    }

    public string IndentAt(int position)
    {
        int start = LineStart(position);
        int end = start;
        while (end < Text.Length && Text[end] is ' ' or '\t')
            end++;
        return Text[start..end];
    }

    public bool IsBlankLine(int lineStart)
    {
        for (int i = lineStart; i < Text.Length && Text[i] != '\n'; i++)
        {
            if (!char.IsWhiteSpace(Text[i]))
                return false;
        }
        return true;
    }

    private static string DetectNewLine(string text)
    {
        int crlf = 0, lf = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '\n')
                continue;
            if (i > 0 && text[i - 1] == '\r')
                crlf++;
            else
                lf++;
        }
        return crlf >= lf && crlf > 0 ? "\r\n" : lf > 0 ? "\n" : Environment.NewLine;
    }

    /// <summary>Picks tab vs spaces by majority, and the space width by the most common indentation step.</summary>
    private static string DetectIndentUnit(string text)
    {
        int tabLines = 0, spaceLines = 0;
        Dictionary<int, int> steps = [];
        int previous = 0;

        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.Trim().Length == 0)
                continue;

            if (line[0] == '\t')
                tabLines++;
            else if (line[0] == ' ')
                spaceLines++;

            int width = line.Length - line.TrimStart(' ').Length;
            if (line[0] == ' ' && width > previous)
                steps[width - previous] = steps.GetValueOrDefault(width - previous) + 1;
            previous = line[0] == '\t' ? previous : width;
        }

        if (tabLines > spaceLines)
            return "\t";

        int step = steps.Where(kv => kv.Key is >= 2 and <= 8)
            .OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key)
            .Select(kv => kv.Key).FirstOrDefault(4);
        return new string(' ', step);
    }

    /// <summary>
    /// Re-indents <paramref name="snippet"/>[start..end) so its first line sits at <paramref name="targetIndent"/>,
    /// rescaling deeper levels to this file's indentation unit and converting newlines.
    /// Lines that begin inside a multi-line string literal are left untouched.
    /// </summary>
    /// <param name="start">Must be the start of a line in the snippet, or the first non-blank character of one.</param>
    public string Reindent(SyntaxNode snippetRoot, int start, int end, string targetIndent)
    {
        string source = snippetRoot.SyntaxTree.GetText().ToString();
        HashSet<int> protectedLineStarts = ProtectedLineStarts(snippetRoot, start, end);

        List<(int Pos, string Line)> lines = [];
        int pos = start;
        while (pos < end)
        {
            int nl = source.IndexOf('\n', pos, end - pos);
            int lineEnd = nl < 0 ? end : nl;
            lines.Add((pos, source[pos..lineEnd].TrimEnd('\r')));
            pos = nl < 0 ? end : nl + 1;
        }

        // Trailing blank lines carry no content.
        while (lines.Count > 0 && lines[^1].Line.Trim().Length == 0)
            lines.RemoveAt(lines.Count - 1);
        if (lines.Count == 0)
            return string.Empty;

        int baseColumns = Columns(LeadingWhitespace(lines[0].Line));
        int snippetUnit = DetectSnippetUnit(lines.Where(l => !protectedLineStarts.Contains(l.Pos)).Select(l => l.Line), baseColumns);
        int targetUnit = IndentUnit == "\t" ? TabWidth : IndentUnit.Length;

        StringBuilder sb = new();
        for (int i = 0; i < lines.Count; i++)
        {
            (int linePos, string line) = lines[i];
            if (i > 0)
                sb.Append(NewLine);

            if (protectedLineStarts.Contains(linePos))
            {
                sb.Append(line);
                continue;
            }

            string content = line.TrimStart(' ', '\t');
            if (content.Length == 0)
                continue;

            int relative = Math.Max(0, Columns(LeadingWhitespace(line)) - baseColumns);
            int levels = relative / snippetUnit;
            int remainder = relative % snippetUnit;

            sb.Append(targetIndent);
            for (int l = 0; l < levels; l++)
                sb.Append(IndentUnit);
            sb.Append(' ', remainder * targetUnit / snippetUnit);
            sb.Append(content);
        }
        return sb.ToString();
    }

    private static string LeadingWhitespace(string line) => line[..(line.Length - line.TrimStart(' ', '\t').Length)];

    private static int Columns(string whitespace)
    {
        int col = 0;
        foreach (char c in whitespace)
            col = c == '\t' ? (col / TabWidth + 1) * TabWidth : col + 1;
        return col;
    }

    private static int DetectSnippetUnit(IEnumerable<string> lines, int baseColumns)
    {
        int unit = int.MaxValue;
        foreach (string line in lines)
        {
            if (line.Trim().Length == 0)
                continue;
            int relative = Columns(LeadingWhitespace(line)) - baseColumns;
            if (relative >= 2)
                unit = Math.Min(unit, relative);
        }
        return unit is int.MaxValue or > 8 ? TabWidth : unit;
    }

    /// <summary>Line starts that fall inside a multi-line string, where whitespace is content.</summary>
    private static HashSet<int> ProtectedLineStarts(SyntaxNode root, int start, int end)
    {
        HashSet<int> result = [];
        string source = root.SyntaxTree.GetText().ToString();

        foreach (SyntaxNode node in root.DescendantNodes(new Microsoft.CodeAnalysis.Text.TextSpan(start, end - start)))
        {
            bool isString = node is InterpolatedStringExpressionSyntax ||
                (node is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.StringLiteralExpression)) ||
                (node is LiteralExpressionSyntax u8 && u8.IsKind(SyntaxKind.Utf8StringLiteralExpression));
            if (!isString)
                continue;

            for (int i = node.SpanStart; i < node.Span.End; i++)
            {
                if (source[i] == '\n' && i + 1 < node.Span.End)
                    result.Add(i + 1);
            }
        }
        return result;
    }
}
