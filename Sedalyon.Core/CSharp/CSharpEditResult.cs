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

/// <summary>On failure <see cref="NewText"/> is the original text: a block applies completely or not at all.</summary>
public sealed record CSharpEditResult(
    bool Success,
    string NewText,
    IReadOnlyList<MemberChange> Changes,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings)
{
    public bool HasChanges => Changes.Any(c => c.Kind != MemberChangeKind.Unchanged);
}
