using System.Text.Json;

namespace Sedalyon.Core.Changes;

public sealed record SnapshotEntry(string FullPath, bool Existed, string? Backup, string WrittenHash);

public sealed record UndoResult(bool Success, IReadOnlyList<string> Restored, IReadOnlyList<string> Deleted, IReadOnlyList<string> Conflicts, string? Error)
{
    /// <summary>A null text means the file was deleted.</summary>
    public IReadOnlyList<(string FullPath, string? Text)> NewContents { get; init; } = [];
}

// Undo stack: Root/<id>/, newest last. Redo stack: Root/redo/<undo time>-<id>/, cleared by a new apply.
public sealed class SnapshotStore(string root, int keep = 30)
{
    private const string ManifestName = "manifest.json";

    public string Root { get; } = root;

    public sealed class Builder
    {
        private readonly string _dir;
        private readonly List<SnapshotEntry> _entries = [];

        internal Builder(string dir) => _dir = dir;

        public string Id => Path.GetFileName(_dir);

        public void Add(string fullPath, byte[] bytesToWrite)
        {
            string? backup = null;
            bool existed = File.Exists(fullPath);
            if (existed)
            {
                backup = $"{_entries.Count:D4}.bak";
                File.Copy(fullPath, Path.Combine(_dir, backup));
            }
            _entries.Add(new SnapshotEntry(fullPath, existed, backup, DiskText.Hash(bytesToWrite)));
        }

        public void Save() =>
            File.WriteAllText(Path.Combine(_dir, ManifestName), JsonSerializer.Serialize(_entries, JsonOptions));
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public Builder Begin()
    {
        string dir = Path.Combine(Root, Stamp());
        // Two applies in the same millisecond (tests, auto-apply) must not share a folder.
        for (int n = 1; Directory.Exists(dir); n++)
            dir = Path.Combine(Root, Stamp()) + $"_{n}";
        Directory.CreateDirectory(dir);
        ClearRedo();
        Prune();
        return new Builder(dir);
    }

    public void Discard(Builder builder) => TryDelete(Path.Combine(Root, builder.Id));

    public int Count => Snapshots().Count;

    private List<string> Snapshots() =>
        Directory.Exists(Root)
            ? [.. Directory.EnumerateDirectories(Root)
                .Where(d => File.Exists(Path.Combine(d, ManifestName)))
                .Order(StringComparer.Ordinal)]
            : [];

    private void Prune()
    {
        List<string> all = Snapshots();
        foreach (string old in all.Take(Math.Max(0, all.Count - keep)))
            TryDelete(old);
    }

    /// <summary>Restores nothing if a file was edited since the apply, unless <paramref name="force"/> is set.</summary>
    public UndoResult UndoLatest(bool force)
    {
        string? dir = Snapshots().LastOrDefault();
        if (dir is null)
            return new UndoResult(false, [], [], [], "Nothing to undo.");

        List<SnapshotEntry> entries = ReadJson<SnapshotEntry>(Path.Combine(dir, ManifestName));

        List<string> conflicts = [.. entries
            .Where(e => !File.Exists(e.FullPath) || DiskText.Hash(File.ReadAllBytes(e.FullPath)) != e.WrittenHash)
            .Select(e => e.FullPath)];
        if (conflicts.Count > 0 && !force)
        {
            return new UndoResult(false, [], [], conflicts,
                "These files changed after the apply; /undo force overwrites them.");
        }

        Restorer r = new();
        List<RedoEntry> redo = [];
        for (int i = 0; i < entries.Count; i++)
        {
            SnapshotEntry e = entries[i];

            string? saved = null;
            if (File.Exists(e.FullPath))
            {
                saved = $"{i:D4}.redo";
                File.Copy(e.FullPath, Path.Combine(dir, saved), overwrite: true);
            }

            byte[]? original = e.Existed && e.Backup is not null ? File.ReadAllBytes(Path.Combine(dir, e.Backup)) : null;
            r.Set(e.FullPath, original);
            redo.Add(new RedoEntry(e.FullPath, saved, original is null ? null : DiskText.Hash(original)));
        }

        File.WriteAllText(Path.Combine(dir, RedoManifestName), JsonSerializer.Serialize(redo, JsonOptions));
        Directory.CreateDirectory(RedoRoot);
        string target;
        while (Directory.Exists(target = Path.Combine(RedoRoot, $"{Stamp()}-{Path.GetFileName(dir)}")))
            Thread.Sleep(1); // the stamp orders the redo stack
        Directory.Move(dir, target);

        return r.Result(conflicts);
    }

    /// <summary>Restores nothing if a file was edited since the undo, unless <paramref name="force"/> is set.</summary>
    public UndoResult RedoLatest(bool force)
    {
        string? dir = RedoSnapshots().LastOrDefault();
        if (dir is null)
            return new UndoResult(false, [], [], [], "Nothing to redo.");

        List<RedoEntry> entries = ReadJson<RedoEntry>(Path.Combine(dir, RedoManifestName));

        List<string> conflicts = [.. entries.Where(e => e.AfterUndoHash is null
                ? File.Exists(e.FullPath)
                : !File.Exists(e.FullPath) || DiskText.Hash(File.ReadAllBytes(e.FullPath)) != e.AfterUndoHash)
            .Select(e => e.FullPath)];
        if (conflicts.Count > 0 && !force)
        {
            return new UndoResult(false, [], [], conflicts,
                "These files changed after the undo; /redo force overwrites them.");
        }

        Restorer r = new();
        foreach (RedoEntry e in entries)
            r.Set(e.FullPath, e.Saved is null ? null : File.ReadAllBytes(Path.Combine(dir, e.Saved)));

        foreach (string file in Directory.EnumerateFiles(dir, "*.redo"))
            File.Delete(file);
        File.Delete(Path.Combine(dir, RedoManifestName));

        string id = Path.GetFileName(dir)[(StampLength + 1)..];
        Directory.Move(dir, Path.Combine(Root, id));

        return r.Result(conflicts);
    }

    public int RedoCount => RedoSnapshots().Count;

    private void ClearRedo()
    {
        if (Directory.Exists(RedoRoot))
            TryDelete(RedoRoot);
    }

    /// <param name="Saved">Null if the file did not exist before the undo.</param>
    /// <param name="AfterUndoHash">Null if the undo deleted the file.</param>
    private sealed record RedoEntry(string FullPath, string? Saved, string? AfterUndoHash);

    private sealed class Restorer
    {
        private readonly List<string> _restored = [], _deleted = [];
        private readonly List<(string, string?)> _contents = [];

        public void Set(string path, byte[]? bytes)
        {
            if (bytes is not null)
            {
                DiskText.WriteAtomic(path, bytes);
                _restored.Add(path);
                _contents.Add((path, DiskText.Read(path).Text));
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
                _deleted.Add(path);
                _contents.Add((path, null));
            }
        }

        public UndoResult Result(List<string> conflicts) =>
            new(true, _restored, _deleted, conflicts, null) { NewContents = _contents };
    }

    private const string RedoManifestName = "redo.json";
    private const int StampLength = 19; // yyyyMMdd-HHmmss-fff

    private string RedoRoot => Path.Combine(Root, "redo");

    private static string Stamp() => DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");

    private List<string> RedoSnapshots() =>
        Directory.Exists(RedoRoot)
            ? [.. Directory.EnumerateDirectories(RedoRoot)
                .Where(d => File.Exists(Path.Combine(d, RedoManifestName)))
                .Order(StringComparer.Ordinal)]
            : [];

    private static List<T> ReadJson<T>(string path) =>
        JsonSerializer.Deserialize<List<T>>(File.ReadAllText(path)) ?? [];

    private static void TryDelete(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
