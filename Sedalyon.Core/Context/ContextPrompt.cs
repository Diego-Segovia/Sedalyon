using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Sedalyon.Core.Context;

/// <param name="Keep">Spans whose method bodies are never left out, such as the member the user asked for.</param>
public sealed record ContextFile(string RelativePath, string Text, IReadOnlyList<TextSpan> Keep)
{
    public bool IsCSharp => RelativePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
}

public sealed record ContextPromptResult(string? Prompt, string? Error, IReadOnlyList<string> Stripped, IReadOnlyList<string> Warnings);

public static class ContextPrompt
{
    public const int DefaultBudget = 12_000;

    private const string BodyPlaceholder = "{ ... }";
    private const string ExpressionPlaceholder = "=> ...";

    /// <summary>
    /// When the files do not fit in <paramref name="budget"/> (the whole prompt), method bodies are left out of the
    /// largest C# files first; if that is not enough, the result has an error and no prompt.
    /// </summary>
    public static ContextPromptResult Build(string request, IReadOnlyList<ContextFile> files, int budget = DefaultBudget)
    {
        List<ContextFile> merged = Merge(files);
        string[] texts = [.. merged.Select(f => Normalize(f.Text))];
        List<string> stripped = [];

        string prompt = Compose(request, merged, texts, stripped: false);
        foreach (int i in Enumerable.Range(0, merged.Count).Where(i => merged[i].IsCSharp).OrderByDescending(i => texts[i].Length))
        {
            if (prompt.Length <= budget)
                break;
            // Keep spans are offsets into the original text, so strip before normalizing.
            string shorter = Normalize(StripBodies(merged[i].Text, merged[i].Keep));
            if (shorter.Length >= texts[i].Length)
                continue;
            texts[i] = shorter;
            stripped.Add(merged[i].RelativePath);
            prompt = Compose(request, merged, texts, stripped: true);
        }

        List<string> warnings = [.. merged
            .Where(f => f.Text.Split('\n').Any(l => l.TrimStart().StartsWith("```", StringComparison.Ordinal)))
            .Select(f => $"{f.RelativePath} has lines starting with ```, which Copilot's editor may turn into a code block.")];

        if (prompt.Length > budget)
        {
            return new ContextPromptResult(null,
                $"The prompt with its context is {prompt.Length:N0} characters, over the {budget:N0} limit even with method bodies left out. " +
                "Remove something with /context remove, or raise the limit with /settings contextbudget.",
                stripped, warnings);
        }

        return new ContextPromptResult(prompt, null, stripped, warnings);
    }

    /// <summary>Replaces method, accessor and expression bodies outside <paramref name="keep"/> with placeholders.</summary>
    public static string StripBodies(string text, IReadOnlyList<TextSpan> keep)
    {
        SyntaxNode root = CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(LanguageVersion.Preview)).GetRoot();
        List<(TextSpan Span, string Text)> edits = [];

        foreach (SyntaxNode node in root.DescendantNodes())
        {
            (SyntaxNode? body, string placeholder) = BodyOf(node);
            if (body is null || body.Span.Length <= placeholder.Length)
                continue;
            if (keep.Any(k => k.OverlapsWith(node.Span) || k.Contains(node.Span)))
                continue;
            if (edits.Any(e => e.Span.Contains(body.Span)))
                continue;
            edits.Add((body.Span, placeholder));
        }

        StringBuilder sb = new(text);
        foreach ((TextSpan span, string replacement) in edits.OrderByDescending(e => e.Span.Start))
            sb.Remove(span.Start, span.Length).Insert(span.Start, replacement);
        return sb.ToString();
    }

    private static (SyntaxNode? Body, string Placeholder) BodyOf(SyntaxNode node) => node switch
    {
        BaseMethodDeclarationSyntax { Body: { } b } => (b, BodyPlaceholder),
        BaseMethodDeclarationSyntax { ExpressionBody: { } e } => (e, ExpressionPlaceholder),
        AccessorDeclarationSyntax { Body: { } b } => (b, BodyPlaceholder),
        AccessorDeclarationSyntax { ExpressionBody: { } e } => (e, ExpressionPlaceholder),
        PropertyDeclarationSyntax { ExpressionBody: { } e } => (e, ExpressionPlaceholder),
        IndexerDeclarationSyntax { ExpressionBody: { } e } => (e, ExpressionPlaceholder),
        _ => (null, ""),
    };

    private static string Normalize(string text) => text.ReplaceLineEndings("\n").TrimEnd('\n');

    // A file asked for twice (a type and one of its members) is sent once, keeping every protected span.
    private static List<ContextFile> Merge(IReadOnlyList<ContextFile> files) =>
        [.. files
            .GroupBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First() with { Keep = [.. g.SelectMany(f => f.Keep).Distinct()] })];

    private static string Compose(string request, List<ContextFile> files, string[] texts, bool stripped)
    {
        StringBuilder sb = new();
        sb.Append("Current code from my solution, each file between marker lines (the markers are not part of the file).");
        if (stripped)
            sb.Append($" \"{BodyPlaceholder}\" and \"{ExpressionPlaceholder}\" mark method bodies left out to save space: never put those lines in a SEARCH block.");
        sb.Append("\n\n");
        for (int i = 0; i < files.Count; i++)
        {
            sb.Append($"=== BEGIN {files[i].RelativePath} ===\n");
            sb.Append(texts[i]).Append('\n');
            sb.Append($"=== END {files[i].RelativePath} ===\n\n");
        }
        sb.Append("My request:\n").Append(request.Trim());
        return sb.ToString();
    }
}
