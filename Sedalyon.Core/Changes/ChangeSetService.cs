using Sedalyon.Core.CSharp;
using Sedalyon.Core.Protocol;
using Sedalyon.Core.Text;
using Sedalyon.Core.Workspace;

namespace Sedalyon.Core.Changes;

/// <summary>Finds the file a block applies to. Implemented by <see cref="SolutionWorkspaceService"/>.</summary>
public interface IEditTargetResolver
{
    Task<(EditTarget? Target, string? Error)> ResolveTargetAsync(EditBlock block, CancellationToken ct = default);
}

/// <summary>Reports compile errors a set of file changes would add. Implemented by <see cref="SolutionWorkspaceService"/>.</summary>
public interface ICompileChecker
{
    /// <returns>New errors keyed by full path; errors in files outside the change are keyed by their own path.</returns>
    Task<IReadOnlyDictionary<string, List<string>>> FindNewErrorsAsync(
        IReadOnlyList<(string FullPath, string? OldText, string NewText)> changes, CancellationToken ct = default);

    /// <summary>Points the loaded solution at the texts now on disk (null = file deleted).</summary>
    void UpdateDocuments(IEnumerable<(string FullPath, string? Text)> files);
}

/// <summary>Cross-checks XAML against the C# it binds to. Implemented by <see cref="SolutionWorkspaceService"/>.</summary>
public interface IXamlChecker
{
    /// <param name="stagedTexts">Texts of the change set's files by full path; they win over the solution's copies.</param>
    /// <returns>Warnings (missing x:Class type, event handlers with no method).</returns>
    IReadOnlyList<string> CheckXaml(string xamlText, IReadOnlyDictionary<string, string> stagedTexts);
}

public sealed record ApplyResult(
    IReadOnlyList<string> Written,
    IReadOnlyList<string> Skipped,
    string? SnapshotId);

/// <summary>
/// Stages a reply's blocks into a <see cref="ChangeSet"/>, compile-checks it, and writes approved files
/// with a snapshot for undo.
/// </summary>
public sealed class ChangeSetService(IEditTargetResolver resolver, ICompileChecker? checker, SnapshotStore snapshots)
{
    public SnapshotStore Snapshots { get; } = snapshots;

    private const string XamlWarningPrefix = "XAML: ";

    /// <param name="onto">
    /// A set to add to (for <c>/retry</c>): its failed block outcomes are dropped, new blocks build on its staged
    /// texts, and files it already holds keep their approval. Ignored once any of its files was applied.
    /// </param>
    public async Task<ChangeSet> StageAsync(IEnumerable<EditBlock> blocks, ChangeSet? onto = null, CancellationToken ct = default)
    {
        ChangeSet set = onto is not null && !onto.Files.Any(f => f.Applied) ? onto : new();
        set.Blocks.RemoveAll(b => !b.Success);
        HashSet<FileChange> earlier = [.. set.Files];

        foreach (EditBlock block in blocks)
        {
            if (block.Op == EditOp.Context)
                continue;

            (EditTarget? target, string? error) = await resolver.ResolveTargetAsync(block, ct);
            if (target is null)
            {
                set.Blocks.Add(new BlockOutcome(block, block.FilePath, false, [error ?? "File not found."]));
                continue;
            }

            set.Blocks.Add(StageBlock(set, block, target));
        }

        // A block can cancel out another (or match the file already): nothing left to write.
        set.Files.RemoveAll(f => !f.HasChanges);
        foreach (FileChange f in set.Files.Where(f => !earlier.Contains(f)))
            f.Approved = true;

        // After all blocks: a XAML handler may be added by a C# merge later in the same reply.
        if (checker is IXamlChecker xaml)
        {
            Dictionary<string, string> staged = set.Files.ToDictionary(f => f.FullPath, f => f.NewText, StringComparer.OrdinalIgnoreCase);
            foreach (FileChange f in set.Files.Where(f => f.FullPath.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase)))
            {
                f.Warnings.RemoveAll(w => w.StartsWith(XamlWarningPrefix, StringComparison.Ordinal));
                f.Warnings.AddRange(xaml.CheckXaml(f.NewText, staged).Select(w => XamlWarningPrefix + w));
            }
        }

        if (checker is not null && set.Files.Count > 0)
        {
            foreach (FileChange f in set.Files)
                f.CompileErrors.Clear();
            set.OtherCompileErrors.Clear();

            IReadOnlyDictionary<string, List<string>> errors = await checker.FindNewErrorsAsync(
                [.. set.Files.Select(f => (f.FullPath, f.OriginalText, f.NewText))], ct);

            foreach ((string path, List<string> list) in errors)
            {
                FileChange? owner = set.Files.FirstOrDefault(f => f.FullPath.Equals(path, StringComparison.OrdinalIgnoreCase));
                if (owner is not null)
                {
                    owner.CompileErrors.AddRange(list);
                    owner.Approved = false; // still approvable by hand
                }
                else
                {
                    set.OtherCompileErrors.AddRange(list.Select(e => $"{Path.GetFileName(path)} {e}"));
                }
            }
            set.CompileChecked = true;
        }

        return set;
    }

    private static BlockOutcome StageBlock(ChangeSet set, EditBlock block, EditTarget target)
    {
        FileChange? existing = set.Files.FirstOrDefault(f => f.FullPath.Equals(target.FullPath, StringComparison.OrdinalIgnoreCase));

        // Earlier blocks in the reply already changed this file: build on their result.
        string? current = existing?.NewText ?? (target.Exists ? target.Text : null);
        List<string> warnings = [];
        if (target.Note is not null)
            warnings.Add(target.Note);

        string newText;
        List<string> details = [];
        switch (block.Op)
        {
            case EditOp.Create:
                if (current is not null)
                    warnings.Add($"{target.RelativePath} already exists; create replaces its whole content.");
                string nl = current is not null ? DetectNewLine(current) : DiskText.NewLineNear(target.FullPath);
                newText = block.Body.ReplaceLineEndings(nl);
                if (!newText.EndsWith(nl, StringComparison.Ordinal))
                    newText += nl;
                details.Add(current is null ? "new file" : "whole file replaced");
                break;

            case EditOp.Merge or EditOp.Remove:
                if (!target.FullPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                    return new BlockOutcome(block, target.RelativePath, false,
                        [$"op={Op(block)} only works on .cs files; for this file Copilot must use op=replace with SEARCH/REPLACE hunks."]);
                if (current is null)
                    return new BlockOutcome(block, target.RelativePath, false,
                        [$"{target.RelativePath} does not exist; Copilot should use op=create for new files."]);

                CSharpEditResult result = block.Op == EditOp.Merge
                    ? CSharpMemberMerger.Merge(current, block.Body)
                    : CSharpMemberMerger.Remove(current, block.Body);
                if (!result.Success)
                    return new BlockOutcome(block, target.RelativePath, false, [.. warnings, .. result.Errors]);

                newText = result.NewText;
                warnings.AddRange(result.Warnings);
                details.AddRange(result.Changes.Where(c => c.Kind != MemberChangeKind.Unchanged).Select(c => c.ToString()));
                if (!result.HasChanges)
                    details.Add("no changes: every member already matches the file");
                break;

            case EditOp.Replace:
                if (current is null)
                    return new BlockOutcome(block, target.RelativePath, false,
                        [$"{target.RelativePath} does not exist; Copilot should use op=create for new files."]);

                SearchReplaceResult replaced = SearchReplaceApplier.Apply(current, block.Body);
                if (!replaced.Success)
                    return new BlockOutcome(block, target.RelativePath, false, [.. warnings, .. replaced.Errors]);

                newText = replaced.NewText;
                details.AddRange(replaced.Details);
                break;

            default:
                return new BlockOutcome(block, target.RelativePath, false, [$"op={Op(block)} cannot be applied."]);
        }

        // XAML, csproj, JSON...: never stage a file that no longer parses, unless it was already broken.
        if (FormatValidator.Validate(target.FullPath, newText) is string formatError)
        {
            string? before = current is null ? null : FormatValidator.Validate(target.FullPath, current);
            if (current is null || before is null)
                return new BlockOutcome(block, target.RelativePath, false, [.. warnings, $"Result is {formatError}"]);
            warnings.Add($"the file was already invalid before this edit ({before})");
        }

        if (existing is null)
        {
            existing = new FileChange
            {
                RelativePath = target.RelativePath,
                FullPath = target.FullPath,
                OriginalText = target.Exists ? target.Text : null,
                Encoding = target.Exists ? target.Encoding ?? DiskText.DefaultEncoding : DiskText.DefaultEncoding,
                NewText = newText,
            };
            set.Files.Add(existing);
        }
        existing.NewText = newText;
        existing.Details.AddRange(details);
        existing.Warnings.AddRange(warnings);

        return new BlockOutcome(block, target.RelativePath, true, [.. details, .. warnings.Select(w => "warning " + w)]);
    }

    private static string Op(EditBlock b) => b.Op.ToString().ToLowerInvariant();

    private static string DetectNewLine(string text)
    {
        int lf = text.IndexOf('\n');
        return lf > 0 && text[lf - 1] == '\r' ? "\r\n" : "\n";
    }

    /// <summary>
    /// Writes the approved, not-yet-applied files. A file that changed on disk since staging is skipped,
    /// so edits made meanwhile (e.g. in Visual Studio) are never overwritten.
    /// </summary>
    public ApplyResult Apply(ChangeSet set)
    {
        List<FileChange> files = [.. set.Pending.Where(f => f.Approved)];
        List<string> written = [], skipped = [];
        if (files.Count == 0)
            return new ApplyResult(written, skipped, null);

        SnapshotStore.Builder snapshot = Snapshots.Begin();
        List<(string, string?)> updated = [];

        foreach (FileChange f in files)
        {
            string? conflict = CheckUnchangedOnDisk(f);
            if (conflict is not null)
            {
                skipped.Add($"{f.RelativePath}: {conflict}");
                continue;
            }

            byte[] bytes = DiskText.Encode(f.NewText, f.Encoding);
            snapshot.Add(f.FullPath, bytes);
            DiskText.WriteAtomic(f.FullPath, bytes);
            f.Applied = true;
            written.Add(f.RelativePath);
            updated.Add((f.FullPath, f.NewText));
        }

        if (written.Count == 0)
        {
            Snapshots.Discard(snapshot);
            return new ApplyResult(written, skipped, null);
        }

        snapshot.Save();
        checker?.UpdateDocuments(updated);
        return new ApplyResult(written, skipped, snapshot.Id);
    }

    private static string? CheckUnchangedOnDisk(FileChange f)
    {
        bool exists = File.Exists(f.FullPath);
        if (f.OriginalText is null)
            return exists ? "the file was created after staging; stage again" : null;
        if (!exists)
            return "the file was deleted after staging";
        return DiskText.Read(f.FullPath).Text == f.OriginalText ? null : "the file changed on disk after staging; stage again";
    }

    public UndoResult Undo(bool force) => Refresh(Snapshots.UndoLatest(force));

    /// <summary>Puts back what the last undo replaced.</summary>
    public UndoResult Redo(bool force) => Refresh(Snapshots.RedoLatest(force));

    private UndoResult Refresh(UndoResult result)
    {
        if (result.Success)
            checker?.UpdateDocuments(result.NewContents);
        return result;
    }
}
