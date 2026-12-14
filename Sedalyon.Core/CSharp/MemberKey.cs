using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sedalyon.Core.CSharp;

/// <summary>
/// Builds the identity used to match a member in a Copilot snippet with a member in the target file.
/// </summary>
/// <remarks>
/// Overloadable members include normalized parameter types, so <c>Foo(System.String)</c> and
/// <c>Foo(string)</c> match while <c>Foo(int)</c> does not. Types are compared by their rightmost
/// name, without namespaces, because snippets often qualify types differently than the file does.
/// </remarks>
internal static class MemberKey
{
    /// <summary>Returns one key per declared name; fields and event fields can declare several.</summary>
    public static IReadOnlyList<string> For(MemberDeclarationSyntax member) => member switch
    {
        MethodDeclarationSyntax m => [$"M:{Explicit(m.ExplicitInterfaceSpecifier)}{m.Identifier.ValueText}`{m.Arity}({Params(m.ParameterList)})"],
        ConstructorDeclarationSyntax c => [$"C:{(c.Modifiers.Any(SyntaxKind.StaticKeyword) ? "static" : "")}({Params(c.ParameterList)})"],
        DestructorDeclarationSyntax => ["D:"],
        OperatorDeclarationSyntax o => [$"O:{Explicit(o.ExplicitInterfaceSpecifier)}{o.OperatorToken.ValueText}{(o.CheckedKeyword.IsKind(SyntaxKind.CheckedKeyword) ? " checked" : "")}({Params(o.ParameterList)})"],
        ConversionOperatorDeclarationSyntax x => [$"X:{x.ImplicitOrExplicitKeyword.ValueText} {Type(x.Type)}({Params(x.ParameterList)})"],
        IndexerDeclarationSyntax i => [$"I:{Explicit(i.ExplicitInterfaceSpecifier)}[{Params(i.ParameterList)}]"],
        PropertyDeclarationSyntax p => [$"P:{Explicit(p.ExplicitInterfaceSpecifier)}{p.Identifier.ValueText}"],
        EventDeclarationSyntax e => [$"E:{Explicit(e.ExplicitInterfaceSpecifier)}{e.Identifier.ValueText}"],
        EventFieldDeclarationSyntax ef => [.. ef.Declaration.Variables.Select(v => $"E:{v.Identifier.ValueText}")],
        FieldDeclarationSyntax f => [.. f.Declaration.Variables.Select(v => $"F:{v.Identifier.ValueText}")],
        BaseTypeDeclarationSyntax t => [ForType(t.Identifier.ValueText, Arity(t))],
        DelegateDeclarationSyntax d => [ForType(d.Identifier.ValueText, d.Arity)],
        _ => [],
    };

    public static string ForType(string name, int arity) => $"T:{name}`{arity}";

    public static int Arity(BaseTypeDeclarationSyntax type) =>
        type is TypeDeclarationSyntax t ? t.Arity : 0;

    /// <summary>Signature text for messages, e.g. <c>OnSaveClicked(object, RoutedEventArgs)</c>.</summary>
    public static string Describe(MemberDeclarationSyntax member) => member switch
    {
        MethodDeclarationSyntax m => $"{m.Identifier.ValueText}{m.TypeParameterList}({ParamsForDisplay(m.ParameterList)})",
        ConstructorDeclarationSyntax c => $"{c.Identifier.ValueText}({ParamsForDisplay(c.ParameterList)})",
        DestructorDeclarationSyntax d => $"~{d.Identifier.ValueText}()",
        OperatorDeclarationSyntax o => $"operator {o.OperatorToken.ValueText}({ParamsForDisplay(o.ParameterList)})",
        ConversionOperatorDeclarationSyntax x => $"{x.ImplicitOrExplicitKeyword.ValueText} operator {x.Type}({ParamsForDisplay(x.ParameterList)})",
        IndexerDeclarationSyntax i => $"this[{ParamsForDisplay(i.ParameterList)}]",
        PropertyDeclarationSyntax p => p.Identifier.ValueText,
        EventDeclarationSyntax e => e.Identifier.ValueText,
        BaseFieldDeclarationSyntax f => string.Join(", ", f.Declaration.Variables.Select(v => v.Identifier.ValueText)),
        BaseTypeDeclarationSyntax t => $"{t.Identifier.ValueText}{(t as TypeDeclarationSyntax)?.TypeParameterList}",
        DelegateDeclarationSyntax d => $"{d.Identifier.ValueText}{d.TypeParameterList}",
        _ => member.Kind().ToString(),
    };

    private static string ParamsForDisplay(BaseParameterListSyntax list) =>
        string.Join(", ", list.Parameters.Select(p => p.Type?.ToString() ?? "?"));

    /// <summary>Normalized parameter list: modifiers that change the signature, then the type.</summary>
    public static string Params(BaseParameterListSyntax list) =>
        string.Join(",", list.Parameters.Select(Param));

    private static string Param(ParameterSyntax p)
    {
        StringBuilder sb = new();
        foreach (SyntaxToken m in p.Modifiers)
        {
            // 'this' and 'scoped' do not distinguish overloads; ref-kind and params do.
            if (m.Kind() is SyntaxKind.RefKeyword or SyntaxKind.OutKeyword or SyntaxKind.InKeyword or SyntaxKind.ParamsKeyword)
                sb.Append(m.ValueText).Append(' ');
        }
        sb.Append(p.Type is null ? "?" : Type(p.Type));
        return sb.ToString();
    }

    private static string Explicit(ExplicitInterfaceSpecifierSyntax? spec) =>
        spec is null ? "" : Type(spec.Name) + ".";

    /// <summary>Normalizes a type so equivalent spellings compare equal.</summary>
    public static string Type(TypeSyntax type) => type switch
    {
        PredefinedTypeSyntax p => PredefinedName(p.Keyword.Kind()) ?? p.Keyword.ValueText,
        QualifiedNameSyntax q => Type(q.Right),
        AliasQualifiedNameSyntax a => Type(a.Name),
        GenericNameSyntax g => $"{g.Identifier.ValueText}<{string.Join(",", g.TypeArgumentList.Arguments.Select(Type))}>",
        IdentifierNameSyntax i => i.Identifier.ValueText,
        ArrayTypeSyntax a => Type(a.ElementType) + string.Concat(a.RankSpecifiers.Select(r => "[" + new string(',', r.Rank - 1) + "]")),
        // T? on a value type is Nullable<T>, a different type; on a reference type it is only an annotation.
        // Only predefined value types are known to be structs here, so other '?' annotations are dropped.
        NullableTypeSyntax n => IsPredefinedValueType(n.ElementType) ? Type(n.ElementType) + "?" : Type(n.ElementType),
        PointerTypeSyntax ptr => Type(ptr.ElementType) + "*",
        TupleTypeSyntax t => $"({string.Join(",", t.Elements.Select(e => Type(e.Type)))})",
        RefTypeSyntax r => "ref " + Type(r.Type),
        _ => type.ToString().Replace(" ", "", StringComparison.Ordinal),
    };

    private static bool IsPredefinedValueType(TypeSyntax t) =>
        t is PredefinedTypeSyntax p && p.Keyword.Kind() is not (SyntaxKind.StringKeyword or SyntaxKind.ObjectKeyword);

    private static string? PredefinedName(SyntaxKind kind) => kind switch
    {
        SyntaxKind.BoolKeyword => "Boolean",
        SyntaxKind.ByteKeyword => "Byte",
        SyntaxKind.SByteKeyword => "SByte",
        SyntaxKind.ShortKeyword => "Int16",
        SyntaxKind.UShortKeyword => "UInt16",
        SyntaxKind.IntKeyword => "Int32",
        SyntaxKind.UIntKeyword => "UInt32",
        SyntaxKind.LongKeyword => "Int64",
        SyntaxKind.ULongKeyword => "UInt64",
        SyntaxKind.FloatKeyword => "Single",
        SyntaxKind.DoubleKeyword => "Double",
        SyntaxKind.DecimalKeyword => "Decimal",
        SyntaxKind.CharKeyword => "Char",
        SyntaxKind.StringKeyword => "String",
        SyntaxKind.ObjectKeyword => "Object",
        SyntaxKind.VoidKeyword => "Void",
        _ => null,
    };
}
