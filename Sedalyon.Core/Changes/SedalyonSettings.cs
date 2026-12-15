using System.Text.Json;

namespace Sedalyon.Core.Changes;

// The app is unpackaged, so settings live under %LOCALAPPDATA% rather than ApplicationData; SEDALYON_DATA overrides it.
public sealed class SedalyonSettings
{
    public string? SolutionPath { get; set; }

    public bool AutoApply { get; set; }

    /// <summary>Saves each /model choice as <see cref="DefaultModel"/> and selects it at startup.</summary>
    public bool AutoSetModel { get; set; }

    public SavedModel? DefaultModel { get; set; }

    /// <summary>Character limit for a prompt with its /context files.</summary>
    public int ContextBudget { get; set; } = Context.ContextPrompt.DefaultBudget;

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

    [System.Text.Json.Serialization.JsonIgnore]
    public string? LoadError { get; private set; }

    /// <summary>Never throws: an unreadable file gives defaults and sets <see cref="LoadError"/>.</summary>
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

/// <summary>Id is matched first; Name is the fallback if Microsoft changes the ids.</summary>
public sealed record SavedModel(string Id, string Name);
