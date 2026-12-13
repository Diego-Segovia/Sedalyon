using System.Text;

namespace Sedalyon.Services.Copilot;

public sealed record CopilotFile(
    string Id,
    string FileName,
    string ContentType,
    byte[] Bytes)
{
    public bool IsText =>
        ContentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
        ContentType.Contains("json", StringComparison.OrdinalIgnoreCase) ||
        ContentType.Contains("xml", StringComparison.OrdinalIgnoreCase) ||
        IsKnownTextExtension(Path.GetExtension(FileName));

    public string GetTextContent() => Encoding.UTF8.GetString(Bytes);

    private static bool IsKnownTextExtension(string ext) =>
        ext.ToLowerInvariant() is
            ".cs" or ".csproj" or ".sln" or ".xaml" or ".xml" or ".json" or
            ".js" or ".ts" or ".html" or ".css" or ".md" or ".txt" or
            ".sql" or ".ps1" or ".sh" or ".yaml" or ".yml" or ".csv" or ".py";
}

public sealed record CopilotReply(string Markdown, IReadOnlyList<CopilotFile> Files);
