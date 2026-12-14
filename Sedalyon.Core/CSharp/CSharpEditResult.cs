namespace Sedalyon.Core.CSharp;

public enum MemberChangeKind
{
    Added,
    Replaced,
    Removed,
    Unchanged,
    UsingAdded,
    BaseTypeAdded,
}

/// <param name="Type">The containing type, e.g. <c>MainPage</c>; empty for usings.</param>
/// <param name="Member">Signature for display, e.g. <c>OnSaveClicked(object, RoutedEventArgs)</c>.</param>
public sealed record MemberChange(MemberChangeKind Kind, string Type, string Member)
{
    public override string ToString() => Kind switch
    {
        MemberChangeKind.UsingAdded => $"+ using {Member}",
        MemberChangeKind.BaseTypeAdded => $"+ {Type} : {Member}",
        MemberChangeKind.Added => $"+ {Type}.{Member}",
        MemberChangeKind.Replaced => $"~ {Type}.{Member}",
        MemberChangeKind.Removed => $"- {Type}.{Member}",
        _ => $"= {Type}.{Member}",
    };
}

/// <summary>
/// Outcome of a C# merge or remove. On failure <see cref="NewText"/> is the original text unchanged:
/// a block applies completely or not at all.
/// </summary>
public sealed record CSharpEditResult(
    bool Success,
    string NewText,
    IReadOnlyList<MemberChange> Changes,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings)
{
    public bool HasChanges => Changes.Any(c => c.Kind != MemberChangeKind.Unchanged);
}
