using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sedalyon.Core.CSharp;

/// <summary>
/// Applies Copilot's C# <c>merge</c> and <c>remove</c> blocks to a file at member level.
/// </summary>
/// <remarks>
/// Works on text, not on a reformatted tree: each matched member's span is replaced with the snippet's
/// member re-indented to the file's style, and new members are spliced in at line boundaries. Every byte
/// outside the edited spans stays identical, and no workspace is needed.
/// </remarks>
public static class CSharpMemberMerger
{
    internal static readonly CSharpParseOptions ParseOptions =
        CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);

    private const string WrapperTypeName = "__SedalyonSnippet";

    /// <summary>
    /// Merges a snippet (namespace + type declarations holding only new or changed members) into <paramref name="targetText"/>.
    /// </summary>
    public static CSharpEditResult Merge(string targetText, string snippetText)
    {
        Session s = new(targetText);

        if (!TryParseSnippet(snippetText, out CompilationUnitSyntax? snippet, out bool wrapped, out List<string> parseErrors))
            return s.Fail(parseErrors);

        s.MergeUsings(snippet);

        foreach (MemberDeclarationSyntax type in TopLevelTypes(snippet))
        {
            if (wrapped)
                s.MergeIntoSoleType((TypeDeclarationSyntax)type);
            else
                s.MergeTopLevelType(type);
        }

        return s.Finish();
    }

    /// <summary>
    /// Removes members listed one per line, e.g. <c>MainPage.OnOldHandler(object, RoutedEventArgs)</c>,
    /// <c>OnOldHandler</c> or <c>MainPage.Title</c>.
    /// </summary>
    public static CSharpEditResult Remove(string targetText, string signatures)
    {
        Session s = new(targetText);
        foreach (string raw in signatures.Replace("\r\n", "\n").Split('\n'))
        {
            string line = raw.Trim().TrimEnd(';').Trim();
            if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal))
                continue;
            s.RemoveSignature(line);
        }
        return s.Finish();
    }

    /// <summary>
    /// Type names a merge snippet declares at top level, or for a remove block, the type qualifiers
    /// of its signatures. Used to find the target file when the tag has no <c>file=</c>.
    /// </summary>
    public static IReadOnlyList<(string Name, int Arity)> ReferencedTypes(string body, bool isRemove)
    {
        if (isRemove)
        {
            return [.. body.Replace("\r\n", "\n").Split('\n')
                .Select(l => SplitSignature(l.Trim().TrimEnd(';')).Qualifier)
                .OfType<string>()
                .Select(q => (StripGeneric(q, out int arity), arity))
                .Distinct()];
        }

        if (!TryParseSnippet(body, out CompilationUnitSyntax? snippet, out bool wrapped, out _) || wrapped)
            return [];

        return [.. TopLevelTypes(snippet).Select(t => (TypeName(t), TypeArity(t))).Distinct()];
    }

    /// <summary>
    /// How many of the snippet's members already exist in <paramref name="targetText"/>. Picks between
    /// partial declarations of the same type in different files.
    /// </summary>
    public static int CountMatchingMembers(string targetText, string snippetText)
    {
        if (!TryParseSnippet(snippetText, out CompilationUnitSyntax? snippet, out _, out _))
            return 0;

        CompilationUnitSyntax target = (CompilationUnitSyntax)CSharpSyntaxTree.ParseText(targetText, ParseOptions).GetRoot();
        HashSet<string> targetKeys = [.. target.DescendantNodes().OfType<MemberDeclarationSyntax>().SelectMany(MemberKey.For)];
        return TopLevelTypes(snippet)
            .OfType<TypeDeclarationSyntax>()
            .SelectMany(t => t.Members)
            .Count(m => MemberKey.For(m).Any(targetKeys.Contains));
    }

    // ---------------------------------------------------------------- snippet parsing

    private static bool TryParseSnippet(
        string text,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CompilationUnitSyntax? root,
        out bool wrapped,
        out List<string> errors)
    {
        wrapped = false;
        errors = [];
        root = (CompilationUnitSyntax)CSharpSyntaxTree.ParseText(text, ParseOptions).GetRoot();

        if (TopLevelTypes(root).Any())
        {
            errors = SyntaxErrors(root);
            return errors.Count == 0;
        }

        // No type declaration: Copilot sent bare members. Wrap them in a class so they parse as members,
        // keeping any usings outside it.
        int usingsEnd = root.Usings.Count > 0 ? root.Usings[^1].FullSpan.End : 0;
        string wrappedText = text[..usingsEnd] + $"class {WrapperTypeName}\n{{\n" + text[usingsEnd..] + "\n}\n";
        CompilationUnitSyntax wrappedRoot = (CompilationUnitSyntax)CSharpSyntaxTree.ParseText(wrappedText, ParseOptions).GetRoot();
        List<string> wrappedErrors = SyntaxErrors(wrappedRoot);

        if (wrappedErrors.Count == 0 && wrappedRoot.Members.Count == 1 &&
            wrappedRoot.Members[0] is TypeDeclarationSyntax { Members.Count: > 0 })
        {
            root = wrappedRoot;
            wrapped = true;
            return true;
        }

        errors = SyntaxErrors(root);
        if (errors.Count == 0)
            errors.Add("The merge block contains no type or member declarations.");
        return false;
    }

    private static List<string> SyntaxErrors(SyntaxNode root) =>
        [.. root.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Take(5)
            .Select(d => $"line {d.Location.GetLineSpan().StartLinePosition.Line + 1}: {d.GetMessage()}")];

    /// <summary>Types (and delegates) declared directly in the compilation unit or a namespace.</summary>
    private static IEnumerable<MemberDeclarationSyntax> TopLevelTypes(SyntaxNode root) =>
        root.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
            .OfType<MemberDeclarationSyntax>()
            .Where(m => m is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax);

    private static string TypeName(MemberDeclarationSyntax t) => t switch
    {
        BaseTypeDeclarationSyntax b => b.Identifier.ValueText,
        DelegateDeclarationSyntax d => d.Identifier.ValueText,
        _ => "",
    };

    private static int TypeArity(MemberDeclarationSyntax t) => t switch
    {
        BaseTypeDeclarationSyntax b => MemberKey.Arity(b),
        DelegateDeclarationSyntax d => d.Arity,
        _ => 0,
    };

    private static string NamespaceOf(SyntaxNode node) =>
        string.Join(".", node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(n => n.Name.ToString()));

    private static string ContainingTypePath(SyntaxNode node) =>
        string.Join(".", node.Ancestors().OfType<BaseTypeDeclarationSyntax>().Reverse().Select(t => t.Identifier.ValueText));

    /// <summary>Splits <c>A.B&lt;T&gt;.Foo(int, string)</c> into qualifier <c>B&lt;T&gt;</c>, name <c>Foo</c> and parameter text.</summary>
    private static (string? Qualifier, string Name, string? Params) SplitSignature(string line)
    {
        string? parameters = null;
        string head = line;

        int paren = IndexAtDepth0(line, '(');
        int bracket = IndexAtDepth0(line, '[');
        if (paren >= 0 && line.EndsWith(')'))
        {
            parameters = line[(paren + 1)..^1];
            head = line[..paren];
        }
        else if (bracket >= 0 && line.EndsWith(']'))
        {
            // Indexer: this[int]
            parameters = line[(bracket + 1)..^1];
            head = line[..bracket];
        }

        List<string> segments = SplitAtDepth0(head.Trim(), '.');
        string name = segments.Count > 0 ? segments[^1] : head;
        string? qualifier = segments.Count > 1 ? segments[^2] : null;
        return (qualifier, name, parameters);
    }

    private static int IndexAtDepth0(string s, char c)
    {
        int depth = 0;
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '<') depth++;
            else if (s[i] == '>') depth--;
            else if (s[i] == c && depth == 0) return i;
        }
        return -1;
    }

    private static List<string> SplitAtDepth0(string s, char separator)
    {
        List<string> parts = [];
        int depth = 0, start = 0;
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '<') depth++;
            else if (s[i] == '>') depth--;
            else if (s[i] == separator && depth == 0)
            {
                parts.Add(s[start..i].Trim());
                start = i + 1;
            }
        }
        parts.Add(s[start..].Trim());
        return parts;
    }

    private static string StripGeneric(string name, out int arity)
    {
        int lt = name.IndexOf('<');
        if (lt < 0)
        {
            arity = 0;
            return name;
        }
        arity = SplitAtDepth0(name[(lt + 1)..name.LastIndexOf('>')], ',').Count;
        return name[..lt];
    }

    /// <summary>Start of the comments directly above a member (no blank line or directive in between), or null.</summary>
    private static int? AttachedCommentStart(SyntaxNode node)
    {
        int? start = null;
        int newlines = 0;
        SyntaxTriviaList trivia = node.GetLeadingTrivia();

        for (int i = trivia.Count - 1; i >= 0; i--)
        {
            SyntaxTrivia t = trivia[i];
            switch (t.Kind())
            {
                case SyntaxKind.WhitespaceTrivia:
                    continue;
                case SyntaxKind.EndOfLineTrivia:
                    if (++newlines >= 2)
                        return start;
                    continue;
                case SyntaxKind.SingleLineCommentTrivia:
                case SyntaxKind.MultiLineCommentTrivia:
                case SyntaxKind.SingleLineDocumentationCommentTrivia:
                case SyntaxKind.MultiLineDocumentationCommentTrivia:
                    // FullSpan: a doc comment's Span starts after its leading '///'.
                    start = t.FullSpan.Start;
                    newlines = 0;
                    continue;
                default:
                    return start;
            }
        }
        return start;
    }

    private static int MemberGroup(MemberDeclarationSyntax m) => m switch
    {
        FieldDeclarationSyntax => 0,
        ConstructorDeclarationSyntax or DestructorDeclarationSyntax => 1,
        PropertyDeclarationSyntax or IndexerDeclarationSyntax => 2,
        EventDeclarationSyntax or EventFieldDeclarationSyntax => 3,
        MethodDeclarationSyntax or OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax => 4,
        _ => 5,
    };

    // ---------------------------------------------------------------- session

    private enum AnchorMode
    {
        /// <summary>At the start of the line after an existing member: a blank line, then the member.</summary>
        AfterMember,
        /// <summary>At the start of an existing member's first line: the member, then a blank line.</summary>
        BeforeMember,
        /// <summary>At the start of the line holding a type's closing brace, in a type with no members.</summary>
        EmptyBody,
        /// <summary>At a closing brace that shares its line with other code.</summary>
        InlineBrace,
        /// <summary>At the end of the file.</summary>
        EndOfFile,
        /// <summary>Using directives inserted before or after an existing using.</summary>
        UsingLine,
        /// <summary>Using directives at the top of a file that has none: the usings, then a blank line.</summary>
        UsingBlock,
    }

    private sealed record Anchor(int Position, AnchorMode Mode, string ClosingIndent = "");

    private sealed record RawEdit(int Start, int End, string Text, int Seq);

    private sealed class Session
    {
        private readonly string _original;
        private readonly TextLayout _layout;
        private readonly CompilationUnitSyntax _target;
        private readonly List<RawEdit> _edits = [];
        private readonly Dictionary<Anchor, List<string>> _inserts = [];
        private readonly List<Anchor> _anchorOrder = [];
        private readonly HashSet<SyntaxNode> _replaced = [];
        private readonly List<MemberChange> _changes = [];
        private readonly List<string> _errors = [];
        private readonly List<string> _warnings = [];
        private int _seq;

        public Session(string targetText)
        {
            _original = targetText;
            _layout = new TextLayout(targetText);
            _target = (CompilationUnitSyntax)CSharpSyntaxTree.ParseText(targetText, ParseOptions).GetRoot();
        }

        public CSharpEditResult Fail(IEnumerable<string> errors)
        {
            _errors.AddRange(errors);
            return new CSharpEditResult(false, _original, [], _errors, _warnings);
        }

        // ------------------------------------------------------------ usings

        public void MergeUsings(CompilationUnitSyntax snippet)
        {
            static string Norm(UsingDirectiveSyntax u) => u.WithoutTrivia().NormalizeWhitespace().ToFullString();

            HashSet<string> existing = [.. _target.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
                .OfType<UsingDirectiveSyntax>().Select(Norm)];

            List<UsingDirectiveSyntax> missing = [.. snippet.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
                .OfType<UsingDirectiveSyntax>()
                .Where(u => existing.Add(Norm(u)))
                .OrderBy(UsingSortKey, StringComparer.Ordinal)];
            if (missing.Count == 0)
                return;

            SyntaxList<UsingDirectiveSyntax> list = _target.Usings.Count > 0
                ? _target.Usings
                : _target.Members.OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault()?.Usings ?? default;

            if (list.Count == 0)
            {
                int pos = _target.Members.Count > 0 ? FirstLineOf(_target.Members[0]) : _target.FullSpan.End;
                if (_target.Externs.Count > 0)
                    pos = _layout.NextLineStart(_target.Externs[^1].Span.End);
                foreach (UsingDirectiveSyntax u in missing)
                    AddInsert(new Anchor(pos, AnchorMode.UsingBlock), Norm(u), MemberChangeKind.UsingAdded, "", UsingName(u));
                return;
            }

            string indent = _layout.IndentAt(list[0].SpanStart);
            bool sorted = list.Select(UsingSortKey).SequenceEqual(list.Select(UsingSortKey).Order(StringComparer.Ordinal));

            foreach (UsingDirectiveSyntax u in missing)
            {
                string text = indent + Norm(u);
                UsingDirectiveSyntax? before = sorted
                    ? list.FirstOrDefault(e => string.CompareOrdinal(UsingSortKey(e), UsingSortKey(u)) > 0)
                    : null;

                Anchor anchor = before is not null
                    ? new Anchor(_layout.LineStart(before.SpanStart), AnchorMode.UsingLine)
                    : new Anchor(_layout.NextLineStart(list[^1].Span.End), AnchorMode.UsingLine);
                AddInsert(anchor, text, MemberChangeKind.UsingAdded, "", UsingName(u));
            }
        }

        private static string UsingName(UsingDirectiveSyntax u) =>
            u.WithoutTrivia().NormalizeWhitespace().ToFullString()["using ".Length..].TrimEnd(';');

        /// <summary>Visual Studio's default order: plain usings with System first, then aliases, then static.</summary>
        private static string UsingSortKey(UsingDirectiveSyntax u)
        {
            string name = u.NamespaceOrType.ToString();
            string group = u.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword) ? "0" :
                u.StaticKeyword.IsKind(SyntaxKind.StaticKeyword) ? "3" :
                u.Alias is not null ? "2" : "1";
            string system = name == "System" || name.StartsWith("System.", StringComparison.Ordinal) ? "0" : "1";
            if (u.Alias is not null)
                name = u.Alias.Name.Identifier.ValueText;
            return $"{group}{system}{name.ToLowerInvariant()}";
        }

        // ------------------------------------------------------------ type resolution

        public void MergeTopLevelType(MemberDeclarationSyntax snippetType)
        {
            string ns = NamespaceOf(snippetType);
            string name = TypeName(snippetType);
            int arity = TypeArity(snippetType);

            List<MemberDeclarationSyntax> all = [.. _target.DescendantNodes()
                .OfType<MemberDeclarationSyntax>()
                .Where(t => (t is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax) && TypeName(t) == name && TypeArity(t) == arity)];

            List<MemberDeclarationSyntax> topLevel = [.. all.Where(t => ContainingTypePath(t).Length == 0)];
            MemberDeclarationSyntax? match =
                topLevel.FirstOrDefault(t => NamespaceOf(t) == ns) ??
                (topLevel.Count == 1 ? topLevel[0] : null) ??
                (topLevel.Count == 0 && all.Count == 1 ? all[0] : null);

            if (match is null && (topLevel.Count > 1 || all.Count > 1))
            {
                _errors.Add($"Type {name} is declared more than once in the file and none is in namespace '{ns}'.");
                return;
            }

            if (match is null)
            {
                AddTopLevelType(snippetType, ns);
                return;
            }

            if (ns.Length > 0 && NamespaceOf(match) != ns)
                _warnings.Add($"{name}: snippet namespace '{ns}' differs from the file's '{NamespaceOf(match)}'; merged by type name.");

            MergeType(snippetType, match);
        }

        /// <summary>Bare members (no type in the snippet) go into the file's only top-level type.</summary>
        public void MergeIntoSoleType(TypeDeclarationSyntax wrapper)
        {
            List<TypeDeclarationSyntax> candidates = [.. TopLevelTypes(_target).OfType<TypeDeclarationSyntax>()];
            if (candidates.Count != 1)
            {
                _errors.Add(candidates.Count == 0
                    ? "The block has bare members, but the file declares no type to put them in."
                    : $"The block has bare members, but the file declares {candidates.Count} types; wrap the members in their type declaration.");
                return;
            }
            MergeType(wrapper, candidates[0]);
        }

        private void AddTopLevelType(MemberDeclarationSyntax snippetType, string ns)
        {
            string name = TypeName(snippetType);
            List<BaseNamespaceDeclarationSyntax> namespaces = [.. _target.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>()];
            BaseNamespaceDeclarationSyntax? targetNs =
                namespaces.FirstOrDefault(n => FullName(n) == ns) ??
                (ns.Length == 0 && namespaces.Count == 1 ? namespaces[0] : null);

            if (targetNs is null && ns.Length > 0)
            {
                _errors.Add($"Type {name} is new, and the file has no namespace '{ns}' to add it to. Use op=create for new files.");
                return;
            }

            if (targetNs is NamespaceDeclarationSyntax block)
            {
                InsertIntoBody(block.Members, block.OpenBraceToken, block.CloseBraceToken, snippetType, MemberGroup(snippetType), ns);
                return;
            }

            // File-scoped namespace or no namespace: types sit at column 0 and run to the end of the file.
            SyntaxList<MemberDeclarationSyntax> siblings = targetNs?.Members ?? _target.Members;
            string text = Reindent(snippetType, includeComments: true, "");
            Anchor anchor = siblings.Count > 0
                ? new Anchor(_layout.NextLineStart(siblings[^1].Span.End), AnchorMode.AfterMember)
                : new Anchor(_original.Length, AnchorMode.EndOfFile);
            AddInsert(anchor, text, MemberChangeKind.Added, ns, MemberKey.Describe(snippetType));
        }

        private static string FullName(BaseNamespaceDeclarationSyntax n) =>
            string.Join(".", n.AncestorsAndSelf().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(x => x.Name.ToString()));

        // ------------------------------------------------------------ type merge

        private void MergeType(MemberDeclarationSyntax snippetType, MemberDeclarationSyntax targetType)
        {
            string outer = ContainingTypePath(targetType);
            string typeName = outer.Length > 0 ? $"{outer}.{TypeName(targetType)}" : TypeName(targetType);

            // Enums and delegates are replaced whole: enum members need comma handling, delegates have no members.
            if (snippetType is EnumDeclarationSyntax or DelegateDeclarationSyntax || targetType is EnumDeclarationSyntax or DelegateDeclarationSyntax)
            {
                ReplaceMember(snippetType, targetType, typeName);
                return;
            }

            if (snippetType is not TypeDeclarationSyntax snippetDecl || targetType is not TypeDeclarationSyntax targetDecl)
            {
                _errors.Add($"{typeName}: cannot merge a {snippetType.Kind()} into a {targetType.Kind()}.");
                return;
            }

            MergeBaseList(snippetDecl, targetDecl, typeName);

            Dictionary<string, List<MemberDeclarationSyntax>> byKey = [];
            foreach (MemberDeclarationSyntax m in targetDecl.Members)
            {
                foreach (string key in MemberKey.For(m))
                {
                    if (!byKey.TryGetValue(key, out List<MemberDeclarationSyntax>? list))
                        byKey[key] = list = [];
                    if (!list.Contains(m))
                        list.Add(m);
                }
            }

            HashSet<string> seen = [];
            foreach (MemberDeclarationSyntax m in snippetDecl.Members)
            {
                IReadOnlyList<string> keys = MemberKey.For(m);
                if (keys.Count == 0)
                {
                    _errors.Add($"{typeName}: unsupported member '{Shorten(m.ToString())}'.");
                    continue;
                }
                if (!keys.All(seen.Add))
                {
                    _errors.Add($"{typeName}.{MemberKey.Describe(m)} appears twice in the block.");
                    continue;
                }

                List<MemberDeclarationSyntax> matches = [.. keys.SelectMany(k => byKey.GetValueOrDefault(k) ?? []).Distinct()];
                switch (matches.Count)
                {
                    case 0:
                        if (targetDecl.OpenBraceToken.IsMissing || targetDecl.OpenBraceToken.Span.IsEmpty)
                            _errors.Add($"{typeName} has no body ({{ }}) to add {MemberKey.Describe(m)} to.");
                        else
                            InsertIntoBody(targetDecl.Members, targetDecl.OpenBraceToken, targetDecl.CloseBraceToken, m, MemberGroup(m), typeName);
                        break;

                    case 1 when m is BaseTypeDeclarationSyntax and not EnumDeclarationSyntax && matches[0] is TypeDeclarationSyntax:
                        MergeType(m, matches[0]); // nested type: merge its members rather than replace it
                        break;

                    case 1 when m is BaseFieldDeclarationSyntax && !MemberKey.For(matches[0]).ToHashSet().SetEquals(keys):
                        _errors.Add($"{typeName}: field declaration '{MemberKey.Describe(m)}' only partly matches '{MemberKey.Describe(matches[0])}'; declare the same variables.");
                        break;

                    case 1:
                        ReplaceMember(m, matches[0], typeName);
                        break;

                    default:
                        _errors.Add($"{typeName}.{MemberKey.Describe(m)} matches {matches.Count} members in the file.");
                        break;
                }
            }
        }

        private void MergeBaseList(TypeDeclarationSyntax snippet, TypeDeclarationSyntax target, string typeName)
        {
            if (snippet.BaseList is null)
                return;

            HashSet<string> existing = [.. target.BaseList?.Types.Select(t => MemberKey.Type(t.Type)) ?? []];
            List<string> missing = [.. snippet.BaseList.Types.Where(t => !existing.Contains(MemberKey.Type(t.Type))).Select(t => t.ToString())];
            if (missing.Count == 0)
                return;

            int position;
            string text;
            if (target.BaseList is not null)
            {
                position = target.BaseList.Span.End;
                text = ", " + string.Join(", ", missing);
            }
            else
            {
                position = ((SyntaxNode?)target.ParameterList ?? target.TypeParameterList)?.Span.End ?? target.Identifier.Span.End;
                text = " : " + string.Join(", ", missing);
            }

            _edits.Add(new RawEdit(position, position, text, _seq++));
            foreach (string m in missing)
                _changes.Add(new MemberChange(MemberChangeKind.BaseTypeAdded, typeName, m));
        }

        private void ReplaceMember(MemberDeclarationSyntax snippet, MemberDeclarationSyntax target, string typeName)
        {
            string member = MemberKey.Describe(snippet);
            if (snippet.IsEquivalentTo(target, topLevel: false))
            {
                _changes.Add(new MemberChange(MemberChangeKind.Unchanged, typeName, member));
                return;
            }
            if (!_replaced.Add(target))
            {
                _errors.Add($"{typeName}.{member} is changed twice in the block.");
                return;
            }

            // Keep the file's doc comment unless the snippet brings its own.
            bool snippetHasComments = AttachedCommentStart(snippet) is not null;
            int start = snippetHasComments ? AttachedCommentStart(target) ?? target.SpanStart : target.SpanStart;
            bool ownLine = _layout.StartsLine(start);
            string indent = _layout.IndentAt(start);

            string text = Reindent(snippet, snippetHasComments, indent);
            if (ownLine)
                start = _layout.LineStart(start);
            else
                text = text.TrimStart(' ', '\t');

            _edits.Add(new RawEdit(start, target.Span.End, text, _seq++));
            _changes.Add(new MemberChange(MemberChangeKind.Replaced, typeName, member));
        }

        private void InsertIntoBody(
            SyntaxList<MemberDeclarationSyntax> members,
            SyntaxToken openBrace,
            SyntaxToken closeBrace,
            MemberDeclarationSyntax snippet,
            int group,
            string typeName)
        {
            string indent = members.Count > 0
                ? _layout.IndentAt(members[0].SpanStart)
                : _layout.IndentAt(openBrace.SpanStart) + _layout.IndentUnit;

            MemberDeclarationSyntax? lastSameGroup = members.LastOrDefault(m => MemberGroup(m) == group);
            MemberDeclarationSyntax? lastField = members.LastOrDefault(m => MemberGroup(m) == 0);

            Anchor anchor;
            if (lastSameGroup is not null)
                anchor = After(lastSameGroup);
            else if (group == 1 && lastField is not null)
                anchor = After(lastField);
            else if (group is 0 or 1 && members.Count > 0)
                anchor = new Anchor(FirstLineOf(members[0]), AnchorMode.BeforeMember);
            else if (members.Count > 0)
                anchor = After(members[^1]);
            else if (_layout.StartsLine(closeBrace.SpanStart))
                anchor = new Anchor(_layout.LineStart(closeBrace.SpanStart), AnchorMode.EmptyBody);
            else
                anchor = new Anchor(closeBrace.SpanStart, AnchorMode.InlineBrace, _layout.IndentAt(closeBrace.SpanStart));

            AddInsert(anchor, Reindent(snippet, includeComments: true, indent), MemberChangeKind.Added, typeName, MemberKey.Describe(snippet));
        }

        private Anchor After(MemberDeclarationSyntax m) => new(_layout.NextLineStart(m.Span.End), AnchorMode.AfterMember);

        private int FirstLineOf(MemberDeclarationSyntax m)
        {
            int start = AttachedCommentStart(m) ?? m.SpanStart;
            return _layout.StartsLine(start) ? _layout.LineStart(start) : start;
        }

        private string Reindent(MemberDeclarationSyntax snippet, bool includeComments, string indent)
        {
            string snippetText = snippet.SyntaxTree.GetText().ToString();
            int start = includeComments ? AttachedCommentStart(snippet) ?? snippet.SpanStart : snippet.SpanStart;

            int lineStart = start;
            while (lineStart > 0 && snippetText[lineStart - 1] is ' ' or '\t')
                lineStart--;
            if (lineStart == 0 || snippetText[lineStart - 1] == '\n')
                start = lineStart;

            return _layout.Reindent(snippet.SyntaxTree.GetRoot(), start, snippet.Span.End, indent);
        }

        private void AddInsert(Anchor anchor, string text, MemberChangeKind kind, string typeName, string member)
        {
            if (!_inserts.TryGetValue(anchor, out List<string>? list))
            {
                _inserts[anchor] = list = [];
                _anchorOrder.Add(anchor);
            }
            list.Add(text);
            _changes.Add(new MemberChange(kind, typeName, member));
        }

        // ------------------------------------------------------------ remove

        public void RemoveSignature(string line)
        {
            (string? qualifier, string rawName, string? parameters) = SplitSignature(line);
            string name = StripGeneric(rawName, out int arity);
            bool hasTypeArgs = rawName.Contains('<');
            string? qualifierName = qualifier is null ? null : StripGeneric(qualifier, out _);
            string? normalizedParams = parameters is null ? null : MemberKey.Params(
                name == "this"
                    ? SyntaxFactory.ParseBracketedParameterList("[" + parameters + "]")
                    : SyntaxFactory.ParseParameterList("(" + parameters + ")"));

            // A method named without parentheses matches when it is not overloaded (ambiguity is reported below).
            List<(MemberDeclarationSyntax Member, string Type)> candidates = [];
            foreach (TypeDeclarationSyntax type in _target.DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                if (qualifierName is not null && type.Identifier.ValueText != qualifierName)
                    continue;
                string typeName = type.Identifier.ValueText;

                foreach (MemberDeclarationSyntax m in type.Members)
                {
                    if (Matches(m, typeName))
                        candidates.Add((m, typeName));
                }
            }

            switch (candidates.Count)
            {
                case 0:
                    _errors.Add($"remove: '{line}' not found.");
                    return;
                case > 1:
                    _errors.Add($"remove: '{line}' matches {candidates.Count} members; add the type and parameter types.");
                    return;
            }

            (MemberDeclarationSyntax target, string owner) = candidates[0];
            if (target is BaseFieldDeclarationSyntax f && f.Declaration.Variables.Count > 1)
            {
                _errors.Add($"remove: '{line}' is declared together with other fields ({MemberKey.Describe(target)}); remove is not supported for it.");
                return;
            }
            if (!_replaced.Add(target))
            {
                _errors.Add($"remove: '{line}' is listed twice.");
                return;
            }

            _edits.Add(RemovalEdit(target));
            _changes.Add(new MemberChange(MemberChangeKind.Removed, owner, MemberKey.Describe(target)));

            bool Matches(MemberDeclarationSyntax m, string typeName)
            {
                if (normalizedParams is string normalized)
                {
                    return m switch
                    {
                        MethodDeclarationSyntax md => md.Identifier.ValueText == name &&
                            (!hasTypeArgs || md.Arity == arity) &&
                            MemberKey.Params(md.ParameterList) == normalized,
                        ConstructorDeclarationSyntax cd => (name == typeName || name == ".ctor") &&
                            MemberKey.Params(cd.ParameterList) == normalized,
                        IndexerDeclarationSyntax id => name == "this" && MemberKey.Params(id.ParameterList) == normalized,
                        _ => false,
                    };
                }

                return m switch
                {
                    PropertyDeclarationSyntax p => p.Identifier.ValueText == name,
                    EventDeclarationSyntax e => e.Identifier.ValueText == name,
                    BaseFieldDeclarationSyntax bf => bf.Declaration.Variables.Any(v => v.Identifier.ValueText == name),
                    BaseTypeDeclarationSyntax t => t.Identifier.ValueText == name && (!hasTypeArgs || MemberKey.Arity(t) == arity),
                    DelegateDeclarationSyntax d => d.Identifier.ValueText == name,
                    DestructorDeclarationSyntax => name == "~" + typeName,
                    MethodDeclarationSyntax md => md.Identifier.ValueText == name && (!hasTypeArgs || md.Arity == arity),
                    _ => false,
                };
            }
        }

        /// <summary>Removes the member with its attached comments and whole lines, collapsing a leftover double blank line.</summary>
        private RawEdit RemovalEdit(MemberDeclarationSyntax target)
        {
            int start = AttachedCommentStart(target) ?? target.SpanStart;
            int end = target.Span.End;

            if (!_layout.StartsLine(start) || !_layout.EndsLine(end))
                return new RawEdit(start, end, "", _seq++);

            start = _layout.LineStart(start);
            end = _layout.NextLineStart(end);

            bool blankBefore = start > 0 && _layout.IsBlankLine(_layout.LineStart(start - 1));
            bool blankAfter = end < _original.Length && _layout.IsBlankLine(end);
            bool closeBraceAfter = end < _original.Length && _original[end..].TrimStart(' ', '\t').StartsWith('}');

            if (blankBefore && blankAfter)
                end = _layout.NextLineStart(end);
            else if (blankBefore && closeBraceAfter)
                start = _layout.LineStart(start - 1);

            return new RawEdit(start, end, "", _seq++);
        }

        // ------------------------------------------------------------ finish

        public CSharpEditResult Finish()
        {
            if (_errors.Count > 0)
                return new CSharpEditResult(false, _original, [], _errors, _warnings);

            string nl = _layout.NewLine;
            foreach (Anchor anchor in _anchorOrder)
            {
                List<string> texts = _inserts[anchor];
                string text = anchor.Mode switch
                {
                    AnchorMode.AfterMember => string.Concat(texts.Select(t => nl + t + nl)),
                    AnchorMode.BeforeMember => string.Concat(texts.Select(t => t + nl + nl)),
                    AnchorMode.EmptyBody => string.Join(nl + nl, texts) + nl,
                    AnchorMode.InlineBrace => nl + string.Join(nl + nl, texts) + nl + anchor.ClosingIndent,
                    AnchorMode.EndOfFile => (_original.Length == 0 || _original.EndsWith('\n') ? "" : nl) +
                        (_original.Trim().Length == 0 ? "" : nl) + string.Join(nl + nl, texts) + nl,
                    AnchorMode.UsingLine => string.Concat(texts.Select(t => t + nl)),
                    AnchorMode.UsingBlock => string.Concat(texts.Select(t => t + nl)) + (_target.Members.Count > 0 ? nl : ""),
                    _ => throw new InvalidOperationException(anchor.Mode.ToString()),
                };
                // After a member on the file's last line, which has no newline to start the next line from.
                if (anchor.Mode == AnchorMode.AfterMember && anchor.Position == _original.Length && !_original.EndsWith('\n'))
                    text = nl + text;
                // Inserts sort after a replacement or removal that ends at the same position.
                _edits.Add(new RawEdit(anchor.Position, anchor.Position, text, int.MaxValue / 2 + _edits.Count));
            }

            // At one offset, zero-width inserts go first: a member added after X lands before the
            // replacement of the member that follows X.
            List<RawEdit> ordered = [.. _edits.OrderBy(e => e.Start).ThenBy(e => e.End > e.Start ? 1 : 0).ThenBy(e => e.Seq)];
            StringBuilder sb = new(_original.Length + 256);
            int cursor = 0;
            foreach (RawEdit e in ordered)
            {
                if (e.Start < cursor && e.Text.Length == 0)
                {
                    // Adjacent removals can both claim the blank line between them.
                    cursor = Math.Max(cursor, e.End);
                    continue;
                }
                if (e.Start < cursor)
                    return Fail([$"Internal error: overlapping edits at offset {e.Start}."]);
                sb.Append(_original, cursor, e.Start - cursor).Append(e.Text);
                cursor = e.End;
            }
            sb.Append(_original, cursor, _original.Length - cursor);
            string result = sb.ToString();

            // The snippet parsed cleanly, so new syntax errors mean the splice went wrong; never stage that.
            HashSet<string> before = [.. SyntaxErrors(_target).Select(StripLine)];
            List<string> introduced = [.. SyntaxErrors(CSharpSyntaxTree.ParseText(result, ParseOptions).GetRoot())
                .Where(e => !before.Contains(StripLine(e)))];
            if (introduced.Count > 0)
                return Fail(introduced.Select(e => "Merged file has a syntax error at " + e));

            return new CSharpEditResult(true, result, _changes, [], _warnings);
        }

        private static string StripLine(string error) => error[(error.IndexOf(':') + 1)..];

        private static string Shorten(string s)
        {
            s = s.ReplaceLineEndings(" ").Trim();
            return s.Length > 60 ? s[..57] + "..." : s;
        }
    }
}
