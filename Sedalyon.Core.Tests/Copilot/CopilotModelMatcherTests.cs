using Sedalyon.Core.Copilot;
using Xunit;

namespace Sedalyon.Core.Tests.Copilot;

public class CopilotModelMatcherTests
{
    // As Copilot's picker listed them in December 2026.
    private static readonly CopilotModel[] Models =
    [
        new("Magic", "Auto", "Decides how long to think", true),
        new("Chat", "Quick Response", "Answers right away", false),
        new("Reasoning", "Think Deeper", "Think longer for better answers", false),
    ];

    [Theory]
    [InlineData("auto", "Magic")]
    [InlineData("Quick Response", "Chat")]
    [InlineData("quick-response", "Chat")]
    [InlineData("quick", "Chat")]
    [InlineData("think", "Reasoning")]
    [InlineData("deeper", "Reasoning")]
    [InlineData("reasoning", "Reasoning")]
    [InlineData("chat", "Chat")]
    [InlineData("magic", "Magic")]
    [InlineData("2", "Chat")]
    [InlineData(" 3 ", "Reasoning")]
    public void Matches(string query, string expectedId)
    {
        CopilotModel? model = CopilotModelMatcher.Match(Models, query, out string? error);

        Assert.Null(error);
        Assert.Equal(expectedId, model?.Id);
    }

    [Theory]
    [InlineData("gpt-9", "No model matches")]
    [InlineData("4", "There is no model 4")]
    [InlineData("0", "There is no model 0")]
    [InlineData("--", "Name a model")]
    public void ReportsNoMatch(string query, string expectedError)
    {
        Assert.Null(CopilotModelMatcher.Match(Models, query, out string? error));
        Assert.Contains(expectedError, error);
    }

    [Fact]
    public void ReportsAmbiguity()
    {
        CopilotModel[] models = [new("A", "Think Fast", null, false), new("B", "Think Deeper", null, false)];

        Assert.Null(CopilotModelMatcher.Match(models, "think", out string? error));
        Assert.Contains("Think Fast, Think Deeper", error);
        Assert.Equal("B", CopilotModelMatcher.Match(models, "deep", out _)?.Id);
    }

    [Fact]
    public void ExactNameBeatsPrefixOfAnother()
    {
        CopilotModel[] models = [new("A", "Auto", null, false), new("B", "Automatic Plus", null, false)];

        Assert.Equal("A", CopilotModelMatcher.Match(models, "auto", out _)?.Id);
    }
}
