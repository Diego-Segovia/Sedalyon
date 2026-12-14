using Sedalyon.Core.Changes;

namespace Sedalyon.Core.Tests.Changes;

/// <summary>Uses SEDALYON_DATA to point the settings at a temp folder; serialized because it sets a process variable.</summary>
[Collection("SettingsFile")]
public sealed class SedalyonSettingsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sedalyon-settings-tests", Guid.NewGuid().ToString("N"));
    private readonly string? _previous = Environment.GetEnvironmentVariable("SEDALYON_DATA");

    public SedalyonSettingsTests() => Environment.SetEnvironmentVariable("SEDALYON_DATA", _root);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("SEDALYON_DATA", _previous);
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Missing_file_gives_defaults()
    {
        SedalyonSettings s = SedalyonSettings.Load();
        Assert.Null(s.SolutionPath);
        Assert.False(s.AutoApply);
        Assert.Null(s.LoadError);
    }

    [Fact]
    public void Round_trips_as_camel_case_json()
    {
        new SedalyonSettings { SolutionPath = @"D:\Repos\App\App.sln", AutoApply = true }.Save();

        string json = File.ReadAllText(SedalyonSettings.FilePath);
        Assert.Contains("\"solutionPath\": \"D:\\\\Repos\\\\App\\\\App.sln\"", json);
        Assert.Contains("\"autoApply\": true", json);
        Assert.DoesNotContain("loadError", json, StringComparison.OrdinalIgnoreCase);

        SedalyonSettings loaded = SedalyonSettings.Load();
        Assert.Equal(@"D:\Repos\App\App.sln", loaded.SolutionPath);
        Assert.True(loaded.AutoApply);
    }

    [Fact]
    public void Default_model_is_opt_in_and_round_trips()
    {
        SedalyonSettings fresh = SedalyonSettings.Load();
        Assert.False(fresh.AutoSetModel);
        Assert.Null(fresh.DefaultModel);

        new SedalyonSettings { AutoSetModel = true, DefaultModel = new SavedModel("Reasoning", "Think Deeper") }.Save();

        string json = File.ReadAllText(SedalyonSettings.FilePath);
        Assert.Contains("\"autoSetModel\": true", json);
        Assert.Contains("\"id\": \"Reasoning\"", json);

        SedalyonSettings loaded = SedalyonSettings.Load();
        Assert.True(loaded.AutoSetModel);
        Assert.Equal(new SavedModel("Reasoning", "Think Deeper"), loaded.DefaultModel);
    }

    [Fact]
    public void Older_pascal_case_and_hand_edited_files_load()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(SedalyonSettings.FilePath, "{\n  // my settings\n  \"AutoApply\": true,\n}");
        Assert.True(SedalyonSettings.Load().AutoApply);
    }

    [Fact]
    public void Broken_file_is_reported_and_backed_up_before_saving()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(SedalyonSettings.FilePath, "{ \"autoApply\": tru");

        SedalyonSettings s = SedalyonSettings.Load();
        Assert.NotNull(s.LoadError);

        s.SolutionPath = @"D:\X.sln";
        s.Save();
        Assert.Equal("{ \"autoApply\": tru", File.ReadAllText(SedalyonSettings.FilePath + ".bak"));
        Assert.Equal(@"D:\X.sln", SedalyonSettings.Load().SolutionPath);
    }
}
