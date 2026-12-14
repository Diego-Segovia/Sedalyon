using System.Text.Json;

namespace Sedalyon.Core.Changes;

/// <summary>
/// User settings in <c>%LOCALAPPDATA%\Sedalyon\settings.json</c> (the app is unpackaged, so no ApplicationData).
/// Set <c>SEDALYON_DATA</c> to keep settings and snapshots elsewhere.
/// </summary>
/// <example>
/// <code>
/// {
///   "solutionPath": "D:\\Repos\\PracticeWpfApp\\PracticeWpfApp.sln",
///   "autoApply": false
/// }
/// </code>
/// </example>
public sealed class SedalyonSettings
{
    /// <summary>The solution loaded at startup; /sln replaces it. Null loads nothing.</summary>
    public string? SolutionPath { get; set; }

    /// <summary>Apply a reply's edits right away when they stage with no failures and no new compile errors.</summary>
    public bool AutoApply { get; set; }

    public static string DataRoot =>
        Environment.GetEnvironmentVariable("SEDALYON_DATA") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sedalyon");

    public static string FilePath => Path.Combine(DataRoot, "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true, // files written before camelCase, or edited by hand
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>Why the file could not be read (defaults are used instead); null when it loaded or did not exist.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? LoadError { get; private set; }

    /// <summary>Loads the settings; a missing file gives defaults, an unreadable one sets <see cref="LoadError"/>.</summary>
    public static SedalyonSettings Load()
    {
        try
        {
            return File.Exists(FilePath)
                ? JsonSerializer.Deserialize<SedalyonSettings>(File.ReadAllText(FilePath), JsonOptions) ?? new()
                : new();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new() { LoadError = $"{FilePath} could not be read ({ex.Message}); using defaults until it is fixed." };
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(DataRoot);
        if (LoadError is not null && File.Exists(FilePath))
        {
            // Keep the hand-edited file that failed to parse rather than silently overwrite it.
            File.Copy(FilePath, FilePath + ".bak", overwrite: true);
            LoadError = null;
        }
        DiskText.WriteAtomic(FilePath, System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(this, JsonOptions)));
    }
}
