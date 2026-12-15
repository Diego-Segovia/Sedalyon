using Microsoft.CodeAnalysis.Text;
using Sedalyon.Core.Context;

namespace Sedalyon.Core.Tests.Context;

public class ContextPromptTests
{
    private const string Service = """
        namespace App;

        public class Service
        {
            public int Count { get => _count; set { _count = value; Changed(); } }

            public string Name => "service-name-that-is-long";

            private int _count;

            public void Save()
            {
                Console.WriteLine("saving everything to disk now");
                Console.WriteLine("this body is long enough that leaving it out saves more than the note costs");
                Console.WriteLine("this body is long enough that leaving it out saves more than the note costs");
            }

            public void Load()
            {
                Console.WriteLine("loading everything from disk now");
                Console.WriteLine("this body is long enough that leaving it out saves more than the note costs");
                Console.WriteLine("this body is long enough that leaving it out saves more than the note costs");
            }
        }
        """;

    private static TextSpan SpanOf(string text, string start, string end)
    {
        int s = text.IndexOf(start, StringComparison.Ordinal);
        int e = text.IndexOf(end, s, StringComparison.Ordinal) + end.Length;
        return TextSpan.FromBounds(s, e);
    }

    [Fact]
    public void Fitting_context_is_sent_whole_between_markers_before_the_request()
    {
        ContextPromptResult r = ContextPrompt.Build("Add a Delete method.", [new ContextFile("App/Service.cs", Service, [])]);

        Assert.Null(r.Error);
        Assert.Empty(r.Stripped);
        Assert.Contains("=== BEGIN App/Service.cs ===\nnamespace App;", r.Prompt);
        Assert.Contains("    }\n}\n=== END App/Service.cs ===", r.Prompt);
        Assert.Contains("loading everything from disk now", r.Prompt);
        Assert.Contains("saving everything to disk now", r.Prompt);
        Assert.DoesNotContain("{ ... }", r.Prompt);
        Assert.EndsWith("My request:\nAdd a Delete method.", r.Prompt);
    }

    [Fact]
    public void Strip_bodies_leaves_signatures_and_kept_members()
    {
        string stripped = ContextPrompt.StripBodies(Service, [SpanOf(Service, "public void Load()", "costs\");\n    }")]);

        Assert.Contains("public void Save()\n    { ... }", stripped);
        Assert.Contains("loading everything from disk now", stripped);
        Assert.Contains("public string Name => ...;", stripped);
        Assert.Contains("get => ...; set { ... }", stripped);
        Assert.Contains("private int _count;", stripped);
    }

    [Fact]
    public void Over_budget_strips_the_largest_csharp_file_first_and_says_so()
    {
        string small = "namespace App;\npublic class Tiny\n{\n    public void Run() { Go(); }\n}\n";
        ContextFile[] files =
        [
            new("App/Service.cs", Service, [SpanOf(Service, "public void Save()", "costs\");\n    }")]),
            new("App/Tiny.cs", small, []),
        ];
        int full = ContextPrompt.Build("x", files, int.MaxValue).Prompt!.Length;

        ContextPromptResult r = ContextPrompt.Build("x", files, full - 20);

        Assert.Null(r.Error);
        Assert.Equal(["App/Service.cs"], r.Stripped);
        Assert.Contains("saving everything to disk now", r.Prompt);
        Assert.DoesNotContain("loading everything from disk now", r.Prompt);
        Assert.Contains("public void Run() { Go(); }", r.Prompt);
        Assert.Contains("never put those lines in a SEARCH block", r.Prompt);
    }

    [Fact]
    public void Too_large_even_when_stripped_is_an_error()
    {
        ContextPromptResult r = ContextPrompt.Build("x", [new ContextFile("App/Service.cs", Service, [])], 100);

        Assert.Null(r.Prompt);
        Assert.Contains("over the 100 limit", r.Error);
    }

    [Fact]
    public void Non_csharp_files_are_never_stripped()
    {
        string xaml = "<Grid>\n    <Button Click=\"OnSave\" />\n</Grid>\n";
        ContextPromptResult r = ContextPrompt.Build("x", [new ContextFile("Views/Main.xaml", xaml, [])], 50);

        Assert.Null(r.Prompt);
        Assert.Empty(r.Stripped);
    }

    [Fact]
    public void A_file_asked_for_twice_is_sent_once_with_both_kept_spans()
    {
        TextSpan save = SpanOf(Service, "public void Save()", "costs\");\n    }");
        ContextFile[] files = [new("App/Service.cs", Service, []), new("app/service.cs", Service, [save])];
        int once = ContextPrompt.Build("x", [files[0]], int.MaxValue).Prompt!.Length;

        ContextPromptResult r = ContextPrompt.Build("x", files, once - 20);

        Assert.Single(r.Prompt!.Split("=== BEGIN ").Skip(1));
        Assert.Contains("saving everything to disk now", r.Prompt);
    }

    [Fact]
    public void Crlf_files_keep_the_right_member()
    {
        string crlf = Service.ReplaceLineEndings("\r\n");
        TextSpan load = SpanOf(crlf, "public void Load()", "costs\");\r\n    }");
        int full = ContextPrompt.Build("x", [new ContextFile("A.cs", crlf, [load])], int.MaxValue).Prompt!.Length;

        ContextPromptResult r = ContextPrompt.Build("x", [new ContextFile("A.cs", crlf, [load])], full - 20);

        Assert.Contains("loading everything from disk now", r.Prompt);
        Assert.DoesNotContain("saving everything", r.Prompt);
        Assert.DoesNotContain("\r", r.Prompt);
    }

    [Fact]
    public void Warns_about_lines_copilot_would_turn_into_code_blocks()
    {
        ContextPromptResult r = ContextPrompt.Build("x", [new ContextFile("README.md", "# App\n```bash\nrun\n```\n", [])]);

        Assert.Contains(r.Warnings, w => w.Contains("README.md"));
    }
}
