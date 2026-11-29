using System.Collections.Immutable;

namespace WindowsAppClassifier;

/// <summary>Metadata for a local Steam installation matched to a running executable.</summary>
/// <param name="AppId">The Steam application ID.</param>
/// <param name="Name">The display name from the installation manifest.</param>
/// <param name="Type">The application type, if available in the local cache.</param>
/// <param name="GenreIds">Genre identifiers available in the local cache.</param>
/// <param name="TagIds">Tag identifiers available in the local cache.</param>
public sealed record SteamAppInfo(
    uint AppId, string Name, string? Type, ImmutableArray<uint> GenreIds, ImmutableArray<uint> TagIds)
{
    /// <inheritdoc />
    public bool Equals(SteamAppInfo? other) =>
        ReferenceEquals(this, other)
        || other is not null && AppId == other.AppId && Name == other.Name && Type == other.Type
        && GenreIds.AsSpan().SequenceEqual(other.GenreIds.AsSpan())
        && TagIds.AsSpan().SequenceEqual(other.TagIds.AsSpan());

    /// <inheritdoc />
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
