using System.Text;
using Sedalyon.Core.Protocol;

namespace Sedalyon.Core.Changes;

/// <summary>One file's pending change: the text on disk when staged and the text to write.</summary>
public sealed class FileChange
{
    public required string RelativePath { get; init; }
    public required string FullPath { get; init; }
    /// <summary>Disk text when staged; null when the file is new.</summary>
    public required string? OriginalText { get; init; }
    public required Encoding Encoding { get; init; }
    public required string NewText { get; set; }

    /// <summary>Member-level changes from every block that touched the file.</summary>
    public List<string> Details { get; } = [];
    public List<string> Warnings { get; } = [];
    /// <summary>Compile errors this change adds (not ones the project already had).</summary>
    public List<string> CompileErrors { get; } = [];

    public bool Approved { get; set; }
    public bool Applied { get; set; }

    public bool IsNew => OriginalText is null;
    public bool HasChanges => OriginalText != NewText;
}

/// <summary>What happened to one tagged block while staging.</summary>
public sealed record BlockOutcome(EditBlock Block, string? File, bool Success, IReadOnlyList<string> Details);

/// <summary>The edits from one Copilot reply, staged in memory until applied.</summary>
public sealed class ChangeSet
{
    public DateTimeOffset Created { get; } = DateTimeOffset.Now;
    public List<FileChange> Files { get; } = [];
    public List<BlockOutcome> Blocks { get; } = [];
    /// <summary>New compile errors in files the change set does not touch (e.g. callers of a removed method).</summary>
    public List<string> OtherCompileErrors { get; } = [];
    public bool CompileChecked { get; set; }

    /// <summary>Every block staged and no new compile errors: safe to auto-apply.</summary>
    public bool IsClean =>
        Blocks.All(b => b.Success) &&
        Files.All(f => f.CompileErrors.Count == 0) &&
        OtherCompileErrors.Count == 0;

    public IEnumerable<FileChange> Pending => Files.Where(f => !f.Applied);

    public FileChange? Find(string path)
    {
        string p = path.Trim().Replace('\\', '/');
        return Files.FirstOrDefault(f =>
            f.RelativePath.Equals(p, StringComparison.OrdinalIgnoreCase) ||
            f.FullPath.Equals(path.Trim(), StringComparison.OrdinalIgnoreCase));
    }
}
