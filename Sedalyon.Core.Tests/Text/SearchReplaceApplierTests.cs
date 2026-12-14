using Sedalyon.Core.Text;

namespace Sedalyon.Core.Tests.Text;

public class SearchReplaceApplierTests
{
    private static string N(string s) => s.ReplaceLineEndings("\n");

    private const string Xaml = """
        <Window x:Class="Demo.MainWindow"
                xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
            <StackPanel>
                <TextBlock Text="Hello" />
                <Button Content="Save" />
            </StackPanel>
        </Window>
        """;

    private static string Hunk(string search, string replace) =>
        $"<<<<<<< SEARCH\n{search}\n=======\n{replace}\n>>>>>>> REPLACE";

    [Fact]
    public void Exact_match_is_replaced()
    {
        SearchReplaceResult r = SearchReplaceApplier.Apply(N(Xaml), Hunk(
            "        <Button Content=\"Save\" />",
            "        <Button Content=\"Save\" Click=\"OnSave\" />"));

        Assert.True(r.Success, string.Join("\n", r.Errors));
        Assert.Equal(N(Xaml).Replace("<Button Content=\"Save\" />", "<Button Content=\"Save\" Click=\"OnSave\" />"), r.NewText);
        Assert.Equal("hunk 1: replaced line 6", Assert.Single(r.Details));
    }

    [Fact]
    public void Indentation_differences_are_tolerated_and_replacement_is_reindented()
    {
        SearchReplaceResult r = SearchReplaceApplier.Apply(N(Xaml), Hunk(
            "<TextBlock Text=\"Hello\" />\n<Button Content=\"Save\" />",
            "<TextBlock Text=\"Hello\" />\n<StackPanel Orientation=\"Horizontal\">\n    <Button Content=\"Save\" />\n</StackPanel>"));

        Assert.True(r.Success, string.Join("\n", r.Errors));
        Assert.Contains(
            "        <TextBlock Text=\"Hello\" />\n        <StackPanel Orientation=\"Horizontal\">\n            <Button Content=\"Save\" />\n        </StackPanel>\n    </StackPanel>",
            r.NewText);
        Assert.Contains("indentation differed", r.Details[0]);
    }

    [Fact]
    public void Crlf_file_stays_crlf()
    {
        string crlf = Xaml.ReplaceLineEndings("\r\n");
        SearchReplaceResult r = SearchReplaceApplier.Apply(crlf, Hunk(
            "<TextBlock Text=\"Hello\" />",
            "<TextBlock Text=\"Hi\" />\n<TextBlock Text=\"There\" />"));

        Assert.True(r.Success, string.Join("\n", r.Errors));
        Assert.Contains("<TextBlock Text=\"Hi\" />\r\n        <TextBlock Text=\"There\" />\r\n", r.NewText);
        Assert.DoesNotContain("\r\r", r.NewText);
        Assert.Equal(r.NewText.Count(c => c == '\n'), r.NewText.Split("\r\n").Length - 1);
    }

    [Fact]
    public void Several_hunks_apply_in_order()
    {
        SearchReplaceResult r = SearchReplaceApplier.Apply(N(Xaml),
            Hunk("<TextBlock Text=\"Hello\" />", "<TextBlock Text=\"Bye\" />") + "\n\n" +
            Hunk("<TextBlock Text=\"Bye\" />", "<TextBlock Text=\"Bye!\" />"));

        Assert.True(r.Success);
        Assert.Contains("Text=\"Bye!\"", r.NewText);
        Assert.Equal(2, r.Details.Count);
    }

    [Fact]
    public void Deleting_whole_lines_leaves_no_blank_line()
    {
        SearchReplaceResult r = SearchReplaceApplier.Apply(N(Xaml), "<<<<<<< SEARCH\n        <TextBlock Text=\"Hello\" />\n=======\n>>>>>>> REPLACE");

        Assert.True(r.Success, string.Join("\n", r.Errors));
        Assert.Contains("    <StackPanel>\n        <Button", r.NewText);
        Assert.StartsWith("hunk 1: deleted", r.Details[0]);
    }

    [Fact]
    public void Ambiguous_match_is_rejected()
    {
        string text = "<A />\n<B />\n<A />\n";
        SearchReplaceResult r = SearchReplaceApplier.Apply(text, Hunk("<A />", "<C />"));

        Assert.False(r.Success);
        Assert.Equal(text, r.NewText);
        Assert.Contains("matches 2 places (lines 1, 3)", r.Errors[0]);
    }

    [Fact]
    public void Missing_text_reports_the_closest_match()
    {
        SearchReplaceResult r = SearchReplaceApplier.Apply(N(Xaml), Hunk(
            "<TextBlock Text=\"Hello\" />\n<Button Content=\"Submit\" />",
            "<Button />"));

        Assert.False(r.Success);
        Assert.Contains("Closest match at line 5", r.Errors[0]);
        Assert.Contains("first difference at line 6", r.Errors[0]);
    }

    [Fact]
    public void Failing_second_hunk_applies_nothing()
    {
        SearchReplaceResult r = SearchReplaceApplier.Apply(N(Xaml),
            Hunk("<TextBlock Text=\"Hello\" />", "<TextBlock Text=\"Bye\" />") + "\n" +
            Hunk("<NotThere />", "<X />"));

        Assert.False(r.Success);
        Assert.Equal(N(Xaml), r.NewText);
        Assert.StartsWith("hunk 2:", r.Errors[0]);
    }

    [Theory]
    [InlineData("<<<<<<< SEARCH\na\n=======\nb\n", "not closed")]
    [InlineData("just some text", "outside a SEARCH/REPLACE hunk")]
    [InlineData("", "no SEARCH/REPLACE hunks")]
    public void Malformed_blocks_are_rejected(string body, string expected)
    {
        SearchReplaceResult r = SearchReplaceApplier.Apply("a\n", body);
        Assert.False(r.Success);
        Assert.Contains(r.Errors, e => e.Contains(expected));
    }

    [Fact]
    public void Marker_length_and_case_are_tolerated()
    {
        SearchReplaceResult r = SearchReplaceApplier.Apply("a\nb\n", "<<<<<< search\na\n========\nz\n>>>>>>>> Replace");
        Assert.True(r.Success, string.Join("\n", r.Errors));
        Assert.Equal("z\nb\n", r.NewText);
    }

    [Theory]
    [InlineData("A.xaml", "<Grid><Button></Grid>", true)]
    [InlineData("A.xaml", "<Grid><Button /></Grid>", false)]
    [InlineData("App.csproj", "<Project><PropertyGroup></Project>", true)]
    [InlineData("appsettings.json", "{ \"a\": 1, // note\n }", false)]
    [InlineData("appsettings.json", "{ \"a\": }", true)]
    [InlineData("readme.md", "<<< anything", false)]
    public void Format_validator(string path, string text, bool invalid)
    {
        Assert.Equal(invalid, FormatValidator.Validate(path, text) is not null);
    }
}
