using Sedalyon.Core.Protocol;

namespace Sedalyon.Core.Tests.Protocol;

/// <summary>Primary carrier: the tag in the fence info string.</summary>
public class EditBlockParserTests
{
    [Fact]
    public void Info_string_tag_is_parsed()
    {
        const string md = """
            Here is the change:
            ```csharp sedalyon v=3;op=merge;file=Services/Foo.cs
            namespace A;
            class Foo { void Bar() { } }
            ```
            """;

        EditBlockParseResult r = EditBlockParser.Parse(md);

        EditBlock b = Assert.Single(r.Blocks);
        Assert.Equal(EditOp.Merge, b.Op);
        Assert.Equal("Services/Foo.cs", b.FilePath);
        Assert.Equal("csharp", b.Language);
        Assert.Equal(3, b.Version);
        Assert.Equal("namespace A;\nclass Foo { void Bar() { } }", b.Body);
        Assert.Equal(2, b.Line);
        Assert.Empty(r.Problems);
        Assert.False(r.HasVisibleTags);
        Assert.False(r.HasContractDrift);
    }

    [Fact]
    public void Untagged_fences_are_counted_but_not_returned()
    {
        const string md = """
            ```csharp
            var x = 1;
            ```

            ```csharp sedalyon v=3;op=create;file=New.cs
            class New { }
            ```

            ```bash
            dotnet build
            ```
            """;

        EditBlockParseResult r = EditBlockParser.Parse(md);

        Assert.Equal("New.cs", Assert.Single(r.Blocks).FilePath);
        Assert.Equal(2, r.UntaggedFenceCount);
    }

    [Fact]
    public void Multiple_tagged_blocks_all_bind()
    {
        const string md = """
            ```csharp sedalyon v=3;op=merge;file=A.cs
            class A { }
            ```
            Then the view:
            ```xml sedalyon v=3;op=replace;file=Views/Main.xaml
            <<<<<<< SEARCH
            <Grid />
            =======
            <StackPanel />
            >>>>>>> REPLACE
            ```
            """;

        EditBlockParseResult r = EditBlockParser.Parse(md);

        Assert.Collection(r.Blocks,
            b => Assert.Equal(("A.cs", EditOp.Merge, "csharp"), (b.FilePath, b.Op, b.Language)),
            b => Assert.Equal(("Views/Main.xaml", EditOp.Replace, "xml"), (b.FilePath, b.Op, b.Language)));
        Assert.Empty(r.Problems);
    }

    [Theory]
    [InlineData("```csharp sedalyon v=3;op=create;file=X.cs", "csharp")]
    [InlineData("```csharp  sedalyon:  v=3; op=Create; file=./X.cs", "csharp")]
    [InlineData("```csharp sedalyon \"v=3;op=create;file=X.cs\"", "csharp")]
    [InlineData("```csharp sedalyon {v=3;op=create;file=X.cs}", "csharp")]
    [InlineData("```csharp sedalyon v=3;op=create;file=.\\X.cs", "csharp")]
    [InlineData("```sedalyon v=3;op=create;file=X.cs", "")]
    [InlineData("~~~xml sedalyon v=3;op=create;file=X.cs", "xml")]
    public void Accepts_info_string_variants_and_normalizes(string fenceLine, string language)
    {
        string closing = fenceLine.StartsWith('~') ? "~~~" : "```";
        EditBlock b = Assert.Single(EditBlockParser.Parse($"{fenceLine}\nx\n{closing}").Blocks);

        Assert.Equal("X.cs", b.FilePath);
        Assert.Equal(language, b.Language);
    }

    [Fact]
    public void Path_with_spaces_survives_because_attributes_split_on_semicolons()
    {
        EditBlock b = Assert.Single(EditBlockParser.Parse("```xml sedalyon v=3;op=create;file=My Views/Main Page.xaml\nx\n```").Blocks);
        Assert.Equal("My Views/Main Page.xaml", b.FilePath);
    }

    [Fact]
    public void Ordinary_info_strings_are_not_tags()
    {
        EditBlockParseResult r = EditBlockParser.Parse("```csharp title=\"Program.cs\"\nx\n```");

        Assert.Empty(r.Blocks);
        Assert.Equal(1, r.UntaggedFenceCount);
        Assert.Empty(r.Problems);
    }

    [Fact]
    public void Longer_outer_fence_contains_inner_tagged_fences()
    {
        const string md = """
            ````markdown sedalyon v=3;op=create;file=README.md
            ```csharp sedalyon v=3;op=merge;file=Inner.cs
            class Inner { }
            ```
            ````
            """;

        EditBlock b = Assert.Single(EditBlockParser.Parse(md).Blocks);
        Assert.Equal("README.md", b.FilePath);
        Assert.Contains("```csharp sedalyon", b.Body);
    }

    [Fact]
    public void Indented_fence_in_list_item_has_indent_stripped()
    {
        const string md = "1. Update the file:\n\n   ```csharp sedalyon v=3;op=create;file=X.cs\n   class X\n   {\n   }\n   ```";

        Assert.Equal("class X\n{\n}", Assert.Single(EditBlockParser.Parse(md).Blocks).Body);
    }

    [Fact]
    public void Handles_crlf_line_endings()
    {
        const string md = "```cs sedalyon v=3;op=create;file=X.cs\r\na\r\nb\r\n```\r\n";
        Assert.Equal("a\nb", Assert.Single(EditBlockParser.Parse(md).Blocks).Body);
    }

    [Theory]
    [InlineData("v=3;op=create;file=../outside.cs")]
    [InlineData("v=3;op=create;file=C:/Windows/evil.cs")]
    [InlineData("v=3;op=create;file=/etc/passwd")]
    [InlineData("v=3;op=create")]
    [InlineData("v=3;op=explode;file=X.cs")]
    [InlineData("v=3;file=X.cs")]
    public void Rejects_invalid_tags(string attrs)
    {
        EditBlockParseResult r = EditBlockParser.Parse($"```csharp sedalyon {attrs}\nx\n```");

        Assert.Empty(r.Blocks);
        Assert.NotEmpty(r.Problems);
    }

    [Fact]
    public void Merge_without_file_is_allowed_for_roslyn_lookup()
    {
        EditBlock b = Assert.Single(EditBlockParser.Parse("```cs sedalyon v=3;op=merge\nclass A {}\n```").Blocks);
        Assert.Null(b.FilePath);
    }

    [Fact]
    public void Tag_on_first_line_inside_the_code_is_reported_as_visible()
    {
        EditBlockParseResult r = EditBlockParser.Parse("```csharp\nsedalyon v=3;op=merge;file=X.cs\nclass X {}\n```");

        Assert.True(r.HasVisibleTags);
        Assert.Contains(r.Problems, p => p.Contains("inside the code block"));
        Assert.Empty(r.Blocks);
    }

    [Fact]
    public void Tag_in_prose_is_reported_as_visible()
    {
        EditBlockParseResult r = EditBlockParser.Parse("Use `csharp sedalyon v=3;op=merge;file=X.cs` for this:\n\n```csharp\nclass X {}\n```");

        Assert.True(r.HasVisibleTags);
        Assert.Contains(r.Problems, p => p.Contains("instead of on the opening fence line"));
    }

    [Fact]
    public void Handshake_echo_text_is_not_mistaken_for_a_tag()
    {
        EditBlockParseResult r = EditBlockParser.Parse("Sedalyon contract v3 saved\n\n```csharp sedalyon v=3;op=merge;file=Demo/Sample.cs\nclass Sample {}\n```");

        Assert.False(r.HasVisibleTags);
        Assert.Single(r.Blocks);
    }

    [Fact]
    public void Drift_when_code_has_no_tags()
    {
        Assert.True(EditBlockParser.Parse("```csharp\nclass A {}\n```").HasContractDrift);
    }

    [Fact]
    public void Drift_when_version_mismatches()
    {
        Assert.True(EditBlockParser.Parse("```csharp sedalyon v=1;op=create;file=X.cs\nx\n```").HasContractDrift);
    }

    [Fact]
    public void No_drift_for_prose_only_reply()
    {
        Assert.False(EditBlockParser.Parse("Sure, here's an explanation without code.").HasContractDrift);
    }

    [Fact]
    public void Unterminated_fence_runs_to_end_of_reply()
    {
        EditBlock b = Assert.Single(EditBlockParser.Parse("```cs sedalyon v=3;op=create;file=X.cs\na\nb").Blocks);
        Assert.Equal("a\nb", b.Body);
    }
}

/// <summary>
/// Legacy v1 carrier: CommonMark reference-link comments. Copilot strips their label, so they are
/// still parsed (to diagnose replies driven by an old stored contract) but no longer taught.
/// </summary>
public class LegacyReferenceLinkTagTests
{
    [Fact]
    public void Well_formed_reference_link_tag_still_binds()
    {
        EditBlockParseResult r = EditBlockParser.Parse("Intro.\n\n[sedalyon]: <> \"v=1;op=create;file=X.cs\"\n```\nx\n```");

        Assert.Equal("X.cs", Assert.Single(r.Blocks).FilePath);
        Assert.False(r.HasVisibleTags);
        Assert.True(r.HasContractDrift); // v1 is outdated
    }

    [Theory]
    [InlineData("[sedalyon]: # \"v=1;op=create;file=X.cs\"")]
    [InlineData("[sedalyon]: <> 'v=1;op=create;file=X.cs'")]
    [InlineData("[sedalyon]: <> (v=1;op=create;file=X.cs)")]
    public void Accepts_legacy_destinations_and_title_forms(string tag)
    {
        Assert.Equal("X.cs", Assert.Single(EditBlockParser.Parse($"{tag}\n```\nx\n```").Blocks).FilePath);
    }

    [Fact]
    public void Info_string_wins_over_a_preceding_reference_link_tag()
    {
        EditBlockParseResult r = EditBlockParser.Parse("[sedalyon]: <> \"v=1;op=create;file=Old.cs\"\n```cs sedalyon v=3;op=create;file=New.cs\nx\n```");

        Assert.Equal("New.cs", Assert.Single(r.Blocks).FilePath);
        Assert.Contains(r.Problems, p => p.Contains("separate tag ignored"));
    }

    [Fact]
    public void Copilot_reply_with_dropped_label_and_hash_is_diagnosed()
    {
        // Verbatim Copilot handshake reply under the v1 '#' contract.
        const string md = """
            Sedalyon contract v1 saved

            # "v=1;op=merge;file=Demo/Sample.cs"

            ```csharp
            using System;

            namespace Demo;

            public class Sample
            {
                public void NewMethod()
                {
                    Console.WriteLine("Hello");
                }
            }
            ```
            """;

        EditBlockParseResult r = EditBlockParser.Parse(md);

        Assert.Contains(r.Problems, p => p.Contains("label was dropped") && p.Contains("large heading"));
        Assert.Equal("Demo/Sample.cs", Assert.Single(r.Blocks).FilePath);
        Assert.False(SedalyonContract.IsHandshakeValid(r));
    }

    [Fact]
    public void Copilot_reply_with_dropped_label_and_angle_destination_is_diagnosed()
    {
        // Verbatim Copilot handshake reply under the v1 '<>' contract.
        const string md = """
            Sedalyon contract v1 saved


            <> "v=1;op=merge;file=Demo/Sample.cs"

            ```csharp
            using System;

            namespace Demo;

            public partial class Sample
            {
                public string GetMessage()
                {
                    return "Hello from Sample";
                }
            }
            ```
            """;

        EditBlockParseResult r = EditBlockParser.Parse(md);

        Assert.True(r.HasVisibleTags);
        Assert.Contains(r.Problems, p => p.Contains("renders as text"));
        Assert.Equal("Demo/Sample.cs", Assert.Single(r.Blocks).FilePath);
        Assert.False(SedalyonContract.IsHandshakeValid(r));
    }

    [Theory]
    [InlineData("[sedalyon]:\n# \"v=1;op=merge;file=Demo/Sample.cs\"")]
    [InlineData("[sedalyon]:\n<> \"v=1;op=merge;file=Demo/Sample.cs\"")]
    public void Label_split_onto_its_own_line_is_reported_as_visible(string tag)
    {
        EditBlockParseResult r = EditBlockParser.Parse($"Intro.\n\n{tag}\n```csharp\nclass Sample {{}}\n```");

        Assert.True(r.HasVisibleTags);
        Assert.Single(r.Blocks);
    }

    [Theory]
    [InlineData("\\[sedalyon\\]: <> \"v=1;op=create;file=X.cs\"")]
    [InlineData("`[sedalyon]: <> \"v=1;op=create;file=X.cs\"`")]
    [InlineData("**[sedalyon]: <> \"v=1;op=create;file=X.cs\"**")]
    [InlineData("- [sedalyon]: <> \"v=1;op=create;file=X.cs\"")]
    [InlineData("> [sedalyon]: # \"v=1;op=create;file=X.cs\"")]
    public void Malformed_reference_link_tags_are_reported_as_visible(string tagLine)
    {
        EditBlockParseResult r = EditBlockParser.Parse($"Intro.\n\n{tagLine}\n```\nx\n```");

        Assert.True(r.HasVisibleTags);
        Assert.Empty(r.Blocks);
    }

    [Fact]
    public void Reference_link_tag_directly_after_paragraph_text_is_reported_as_visible()
    {
        EditBlockParseResult r = EditBlockParser.Parse("Here is the change:\n[sedalyon]: <> \"v=1;op=create;file=X.cs\"\n```\nx\n```");

        Assert.True(r.HasVisibleTags);
        Assert.Single(r.Blocks);
    }

    [Fact]
    public void Text_between_reference_link_tag_and_fence_orphans_the_tag()
    {
        EditBlockParseResult r = EditBlockParser.Parse("[sedalyon]: <> \"v=1;op=create;file=X.cs\"\nsome prose\n```\nx\n```");

        Assert.Empty(r.Blocks);
        Assert.Equal(1, r.UntaggedFenceCount);
        Assert.Contains(r.Problems, p => p.Contains("not followed by a code block"));
    }

    [Fact]
    public void Ordinary_markdown_headings_are_not_tags()
    {
        EditBlockParseResult r = EditBlockParser.Parse("# \"Quoted title\"\n\n```\nx\n```");

        Assert.False(r.HasVisibleTags);
        Assert.Equal(1, r.UntaggedFenceCount);
    }
}

public class SedalyonContractTests
{
    [Fact]
    public void Contract_text_is_compact_enough_for_memory()
    {
        Assert.True(SedalyonContract.Text.Length <= 1200, $"Contract is {SedalyonContract.Text.Length} chars");
    }

    [Fact]
    public void Contract_teaches_the_fence_info_string()
    {
        Assert.Equal("```LANG sedalyon v=3;op=OP;file=PATH", SedalyonContract.TemplateLine);
        Assert.Contains("fence info string", SedalyonContract.Text);
        Assert.Contains(SedalyonContract.TemplateLine, SedalyonContract.Text);
        Assert.DoesNotContain("[sedalyon]:", SedalyonContract.Text);
    }

    [Fact]
    public void Contract_never_starts_a_line_with_a_fence()
    {
        // Copilot's Lexical editor turns a line starting with ``` into a code block while the prompt is inserted.
        Assert.DoesNotContain(SedalyonContract.Text.Split('\n'), l => l.TrimStart().StartsWith("```"));
    }

    private static string Sample(string lang, string op, string path, string body) =>
        SedalyonContract.TemplateLine.Replace("LANG", lang).Replace("OP", op).Replace("PATH", path) + $"\n{body}\n```\n";

    private static readonly string MergeSample = Sample("csharp", "merge", SedalyonContract.HandshakeFile, "class Sample {}");
    private static readonly string ReplaceSample = Sample("xml", "replace", SedalyonContract.HandshakeXamlFile,
        "<<<<<<< SEARCH\n<Grid />\n=======\n<Grid><Button /></Grid>\n>>>>>>> REPLACE");

    [Fact]
    public void Contract_ties_the_op_to_the_file_extension()
    {
        Assert.Contains("OP depends only on the file extension", SedalyonContract.Text);
        Assert.Contains("NEVER merge", SedalyonContract.Text);
        Assert.Contains($"op=replace;file=Views/Main.xaml", SedalyonContract.Text);
        Assert.Contains(SedalyonContract.HandshakeXamlFile, SedalyonContract.Text);
    }

    [Fact]
    public void Handshake_needs_a_merge_and_a_replace_sample()
    {
        Assert.True(SedalyonContract.IsHandshakeValid(EditBlockParser.Parse($"Sedalyon contract v3 saved\n\n{MergeSample}\n{ReplaceSample}")));
        Assert.False(SedalyonContract.IsHandshakeValid(EditBlockParser.Parse(MergeSample)));
        Assert.False(SedalyonContract.IsHandshakeValid(EditBlockParser.Parse(ReplaceSample)));
    }

    [Fact]
    public void Handshake_fails_when_xaml_is_merged()
    {
        // The v2 failure: a XAML fragment tagged op=merge.
        string xamlMerge = Sample("xml", "merge", "Views/AlienView.xaml", "<StackPanel />");
        Assert.False(SedalyonContract.IsHandshakeValid(EditBlockParser.Parse(MergeSample + ReplaceSample + xamlMerge)));
    }

    [Fact]
    public void Handshake_fails_without_tagged_blocks()
    {
        Assert.False(SedalyonContract.IsHandshakeValid(EditBlockParser.Parse("Sedalyon contract v3 saved\n```csharp\nclass Sample {}\n```")));
    }

    [Fact]
    public void Handshake_fails_on_outdated_version()
    {
        string v2 = (MergeSample + ReplaceSample).Replace("v=3;", "v=2;");
        Assert.False(SedalyonContract.IsHandshakeValid(EditBlockParser.Parse(v2)));
        Assert.True(EditBlockParser.Parse(v2).HasContractDrift);
    }
}
