using System.Collections.Immutable;

namespace WindowsAppClassifier;

public sealed record SteamAppInfo(
    uint AppId, string Name, string? Type, ImmutableArray<uint> GenreIds, ImmutableArray<uint> TagIds)
{
    public bool Equals(SteamAppInfo? other) =>
        ReferenceEquals(this, other)
        || other is not null && AppId == other.AppId && Name == other.Name && Type == other.Type
        && GenreIds.AsSpan().SequenceEqual(other.GenreIds.AsSpan())
        && TagIds.AsSpan().SequenceEqual(other.TagIds.AsSpan());

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(AppId);
        hash.Add(Name);
        hash.Add(Type);
        hash.AddBytes(System.Runtime.InteropServices.MemoryMarshal.AsBytes(GenreIds.AsSpan()));
        hash.AddBytes(System.Runtime.InteropServices.MemoryMarshal.AsBytes(TagIds.AsSpan()));
        return hash.ToHashCode();
    }
}
