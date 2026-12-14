using Sedalyon.Core.CSharp;

namespace Sedalyon.Core.Tests.CSharp;

public class CSharpMemberMergerTests
{
    /// <summary>Raw literals take this file's line endings; tests pin them to '\n'.</summary>
    private static string N(string s) => s.ReplaceLineEndings("\n");

    private static string MergeOk(string target, string snippet)
    {
        CSharpEditResult r = CSharpMemberMerger.Merge(N(target), N(snippet));
        Assert.True(r.Success, string.Join("\n", r.Errors));
        return r.NewText;
    }

    private const string Page = """
        using System;
        using Microsoft.UI.Xaml;

        namespace Demo.Views;

        /// <summary>Main page.</summary>
        public sealed partial class MainPage
        {
            private int _count;

            public MainPage()
            {
                InitializeComponent();
            }

            public string Title { get; set; } = "";

            /// <summary>Saves.</summary>
            private void OnSaveClicked(object sender, RoutedEventArgs e)
            {
                _count++;
            }

            private void Log(string message) => Console.WriteLine(message);

            private void Log(int code) => Console.WriteLine(code);
        }
        """;

    [Fact]
    public void Changed_method_replaces_body_and_keeps_doc_comment()
    {
        string result = MergeOk(Page, """
            namespace Demo.Views;
            public sealed partial class MainPage
            {
                private void OnSaveClicked(object sender, RoutedEventArgs e)
                {
                    _count += 2;
                    Title = "Saved";
                }
            }
            """);

        Assert.Equal(N(Page).Replace(
            "        _count++;\n",
            "        _count += 2;\n        Title = \"Saved\";\n"), result);
    }

    [Fact]
    public void Overload_is_matched_by_parameter_types()
    {
        string result = MergeOk(Page, """
            namespace Demo.Views;
            public sealed partial class MainPage
            {
                private void Log(System.Int32 code) => Console.Error.WriteLine(code);
            }
            """);

        Assert.Contains("private void Log(string message) => Console.WriteLine(message);", result);
        Assert.Contains("private void Log(System.Int32 code) => Console.Error.WriteLine(code);", result);
        Assert.DoesNotContain("private void Log(int code)", result);
    }

    [Fact]
    public void New_method_is_added_after_last_method_with_blank_line()
    {
        CSharpEditResult r = CSharpMemberMerger.Merge(N(Page), N("""
            namespace Demo.Views;
            public sealed partial class MainPage
            {
                // Resets the counter.
                private void Reset()
                {
                    _count = 0;
                }
            }
            """));

        Assert.True(r.Success);
        Assert.Equal(N(Page).Replace(
            "    private void Log(int code) => Console.WriteLine(code);\n}",
            "    private void Log(int code) => Console.WriteLine(code);\n\n    // Resets the counter.\n    private void Reset()\n    {\n        _count = 0;\n    }\n}"),
            r.NewText);
        MemberChange c = Assert.Single(r.Changes);
        Assert.Equal(MemberChangeKind.Added, c.Kind);
        Assert.Equal("Reset()", c.Member);
    }

    [Fact]
    public void New_field_goes_after_last_field_and_property_after_last_property()
    {
        string result = MergeOk(Page, """
            namespace Demo.Views;
            public sealed partial class MainPage
            {
                private bool _dirty;
                public bool IsDirty => _dirty;
            }
            """);

        Assert.Contains("    private int _count;\n\n    private bool _dirty;\n\n    public MainPage()", result);
        Assert.Contains("    public string Title { get; set; } = \"\";\n\n    public bool IsDirty => _dirty;\n\n    /// <summary>Saves.</summary>", result);
    }

    [Fact]
    public void Usings_are_merged_in_sorted_position()
    {
        string result = MergeOk(Page, """
            using System.Linq;
            using System;
            using Windows.Storage;
            namespace Demo.Views;
            public sealed partial class MainPage
            {
                private void Log(int code) => Console.WriteLine(code);
            }
            """);

        Assert.StartsWith("using System;\nusing System.Linq;\nusing Microsoft.UI.Xaml;\nusing Windows.Storage;\n\nnamespace Demo.Views;", result);
    }

    [Fact]
    public void Unchanged_member_is_reported_and_file_is_identical()
    {
        CSharpEditResult r = CSharpMemberMerger.Merge(N(Page), N("""
            namespace Demo.Views;
            public sealed partial class MainPage
            {
                private void Log(string   message)   =>   Console.WriteLine(message);
            }
            """));

        Assert.True(r.Success);
        Assert.Equal(N(Page), r.NewText);
        Assert.False(r.HasChanges);
        Assert.Equal(MemberChangeKind.Unchanged, Assert.Single(r.Changes).Kind);
    }

    [Fact]
    public void Constructor_is_replaced_and_type_without_namespace_still_matches()
    {
        string result = MergeOk(Page, """
            public sealed partial class MainPage
            {
                public MainPage()
                {
                    InitializeComponent();
                    Title = "Home";
                }
            }
            """);

        Assert.Contains("        InitializeComponent();\n        Title = \"Home\";\n    }", result);
    }

    [Fact]
    public void Bare_members_without_a_type_go_into_the_only_type()
    {
        string result = MergeOk(Page, """
            using System.IO;

            private void Export(string path)
            {
                File.WriteAllText(path, Title);
            }
            """);

        Assert.Contains("using System.IO;\n", result);
        Assert.Contains("\n    private void Export(string path)\n    {\n        File.WriteAllText(path, Title);\n    }\n}", result);
    }

    [Fact]
    public void Base_type_is_appended()
    {
        string result = MergeOk(Page, """
            namespace Demo.Views;
            public sealed partial class MainPage : System.ComponentModel.INotifyPropertyChanged
            {
                public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
            }
            """);

        Assert.Contains("public sealed partial class MainPage : System.ComponentModel.INotifyPropertyChanged\n{", result);
        Assert.Contains("public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;", result);
    }

    [Fact]
    public void Nested_types_are_merged_recursively()
    {
        const string target = """
            namespace A
            {
                public class Outer
                {
                    public class Inner
                    {
                        public int X => 1;
                        public int Y => 2;
                    }
                }
            }
            """;

        string result = MergeOk(target, """
            namespace A
            {
                public class Outer
                {
                    public class Inner
                    {
                        public int Y => 3;
                    }
                }
            }
            """);

        Assert.Equal(N(target).Replace("Y => 2", "Y => 3"), result);
    }

    [Fact]
    public void Tabs_and_crlf_in_target_are_preserved_in_inserted_text()
    {
        string target = "namespace A;\r\n\r\nclass C\r\n{\r\n\tvoid M()\r\n\t{\r\n\t}\r\n}\r\n";

        CSharpEditResult r = CSharpMemberMerger.Merge(target, "namespace A;\nclass C\n{\n    void N()\n    {\n        var x = 1;\n    }\n}\n");

        Assert.True(r.Success, string.Join("\n", r.Errors));
        Assert.Equal("namespace A;\r\n\r\nclass C\r\n{\r\n\tvoid M()\r\n\t{\r\n\t}\r\n\r\n\tvoid N()\r\n\t{\r\n\t\tvar x = 1;\r\n\t}\r\n}\r\n", r.NewText);
    }

    [Fact]
    public void Verbatim_string_lines_are_not_reindented()
    {
        string result = MergeOk("""
            class C
            {
                void M() { }
            }
            """, """
            class C
            {
                    string Sql = @"SELECT *
              FROM T";
            }
            """);

        Assert.Contains("    string Sql = @\"SELECT *\n  FROM T\";", result);
    }

    [Fact]
    public void Empty_type_body_gets_the_member()
    {
        string result = MergeOk("""
            namespace A;

            public class Empty
            {
            }
            """, """
            namespace A;
            public class Empty
            {
                public int X { get; set; }
            }
            """);

        Assert.Equal(N("""
            namespace A;

            public class Empty
            {
                public int X { get; set; }
            }
            """), result);
    }

    [Fact]
    public void New_type_is_added_to_the_namespace()
    {
        string result = MergeOk(Page, """
            namespace Demo.Views;
            internal sealed class Helper
            {
                public static int Twice(int x) => x * 2;
            }
            """);

        Assert.EndsWith("}\n\ninternal sealed class Helper\n{\n    public static int Twice(int x) => x * 2;\n}\n", result);
    }

    [Fact]
    public void Enum_is_replaced_whole()
    {
        string result = MergeOk("""
            namespace A;
            public enum Mode { Read, Write }
            """, """
            namespace A;
            public enum Mode { Read, Write, Append }
            """);

        Assert.Equal(N("""
            namespace A;
            public enum Mode { Read, Write, Append }
            """), result);
    }

    [Fact]
    public void Snippet_with_syntax_errors_is_rejected()
    {
        CSharpEditResult r = CSharpMemberMerger.Merge(N(Page), N("""
            namespace Demo.Views;
            public sealed partial class MainPage
            {
                private void OnSaveClicked(object sender, RoutedEventArgs e) { ... }
            }
            """));

        Assert.False(r.Success);
        Assert.Equal(N(Page), r.NewText);
        Assert.NotEmpty(r.Errors);
    }

    [Fact]
    public void Failure_in_one_member_applies_nothing()
    {
        CSharpEditResult r = CSharpMemberMerger.Merge(N(Page), N("""
            namespace Demo.Views;
            public sealed partial class MainPage
            {
                private void Reset() { }
                private void Reset() { }
            }
            """));

        Assert.False(r.Success);
        Assert.Equal(N(Page), r.NewText);
        Assert.Contains(r.Errors, e => e.Contains("appears twice"));
    }

    [Fact]
    public void Ambiguous_type_in_file_is_rejected()
    {
        CSharpEditResult r = CSharpMemberMerger.Merge(N("""
            namespace A { class C { } }
            namespace B { class C { } }
            """), N("""
            class C { void M() { } }
            """));

        Assert.False(r.Success);
    }

    [Fact]
    public void Remove_by_signature_deletes_member_comment_and_blank_line()
    {
        CSharpEditResult r = CSharpMemberMerger.Remove(N(Page), "MainPage.OnSaveClicked(object, RoutedEventArgs)");

        Assert.True(r.Success, string.Join("\n", r.Errors));
        Assert.Equal(N(Page).Replace(
            "    /// <summary>Saves.</summary>\n    private void OnSaveClicked(object sender, RoutedEventArgs e)\n    {\n        _count++;\n    }\n\n",
            ""), r.NewText);
        Assert.Equal(MemberChangeKind.Removed, Assert.Single(r.Changes).Kind);
    }

    [Fact]
    public void Remove_last_member_takes_preceding_blank_line()
    {
        CSharpEditResult r = CSharpMemberMerger.Remove(N(Page), "Log(int)");

        Assert.True(r.Success, string.Join("\n", r.Errors));
        Assert.EndsWith("    private void Log(string message) => Console.WriteLine(message);\n}", r.NewText);
    }

    [Fact]
    public void Remove_overloaded_name_without_parameters_is_ambiguous()
    {
        CSharpEditResult r = CSharpMemberMerger.Remove(N(Page), "Log");

        Assert.False(r.Success);
        Assert.Contains(r.Errors, e => e.Contains("matches 2"));
    }

    [Fact]
    public void Remove_property_field_and_constructor()
    {
        CSharpEditResult r = CSharpMemberMerger.Remove(N(Page), "Title\n_count;\nMainPage.MainPage()");

        Assert.True(r.Success, string.Join("\n", r.Errors));
        Assert.DoesNotContain("Title {", r.NewText);
        Assert.DoesNotContain("_count;", r.NewText);
        Assert.DoesNotContain("public MainPage()", r.NewText);
        Assert.Equal(3, r.Changes.Count);
    }

    [Fact]
    public void Referenced_types_come_from_snippet_or_signatures()
    {
        Assert.Equal([("MainPage", 0)], CSharpMemberMerger.ReferencedTypes("namespace X; partial class MainPage { void A() { } }", isRemove: false));
        Assert.Equal([("Repo", 1)], CSharpMemberMerger.ReferencedTypes("Repo<T>.Get(int)\n", isRemove: true));
    }

    [Fact]
    public void Count_matching_members_picks_the_right_partial()
    {
        const string snippet = "partial class P { void A() { } void B() { } }";
        Assert.Equal(1, CSharpMemberMerger.CountMatchingMembers("partial class P { void A() { } }", snippet));
        Assert.Equal(0, CSharpMemberMerger.CountMatchingMembers("partial class P { void C() { } }", snippet));
    }
}
