using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace WindowsAppClassifier;

internal readonly record struct SteamMetadata(string? Type, ImmutableArray<uint> Genres, ImmutableArray<uint> Tags);

internal static class SteamAppInfoCache
{
    private const uint ShardVersion = 0x0756442A;

    internal static string ShardName(uint appId)
    {
        unchecked
        {
            var hash = (appId ^ (appId >> 16)) * 0x85EBCA6B;
            hash = (hash ^ (hash >> 13)) * 0xC2B2AE35;
            return $"appinfo_{(byte)(hash ^ (hash >> 16)):x2}.vdf";
        }
    }

    internal static Dictionary<uint, SteamMetadata> Read(
        ReadOnlySpan<byte> bytes, HashSet<uint> wanted, CancellationToken cancellationToken)
    {
        var header = new Reader(bytes);
        var magic = header.UInt32();
        if (header.UInt32() != 1)
        {
            throw new InvalidDataException("Unsupported Steam appinfo universe.");
        }

        return magic switch
        {
            0x07564427 or 0x07564428 or 0x07564429 => ReadFlat(magic, header, bytes, wanted, cancellationToken),
            ShardVersion => ReadShard(header, wanted, cancellationToken),
            _ => throw new InvalidDataException("Unsupported Steam appinfo version.")
        };
    }

    private static Dictionary<uint, SteamMetadata> ReadFlat(
        uint magic, Reader records, ReadOnlySpan<byte> bytes, HashSet<uint> wanted, CancellationToken cancellationToken)
    {
        var headerLength = magic == 0x07564427 ? 40 : 60;
        string[]? keys = null;
        if (magic == 0x07564429)
        {
            var offset = records.UInt32();
            if (records.UInt32() != 0 || offset < 16 || offset >= bytes.Length)
            {
                throw new InvalidDataException("Invalid Steam appinfo key table offset.");
            }

            var table = new Reader(bytes[(int)offset..]);
            keys = ReadKeys(ref table, table.UInt32());
            records = new Reader(bytes[16..(int)offset]);
        }

        var result = new Dictionary<uint, SteamMetadata>();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = records.UInt32();
            if (id == 0)
            {
                return result;
            }

            var size = records.UInt32();
            var entry = records.Take(size);
            if (wanted.Contains(id) && entry.Length >= headerLength)
            {
                AddEntry(result, id, entry[headerLength..], keys);
            }
        }
    }

    private static Dictionary<uint, SteamMetadata> ReadShard(
        Reader shard, HashSet<uint> wanted, CancellationToken cancellationToken)
    {
        var shardIndex = shard.UInt32();
        if (shard.UInt32() != 256 || shardIndex >= 256)
        {
            throw new InvalidDataException("Invalid Steam appinfo shard index.");
        }

        var entryCount = shard.UInt32();
        var indexSize = shard.UInt32();
        var stringCount = shard.UInt32();
        var tableSize = shard.UInt32();
        var dataSize = shard.UInt32();
        shard.Take(8); // Index and header checksums are not a trust boundary for local metadata.
        var index = new Reader(shard.Take(indexSize));
        var table = new Reader(shard.Take(tableSize));
        var data = shard.Take(dataSize);
        var keys = ReadKeys(ref table, stringCount);

        if (entryCount > indexSize / 16)
        {
            throw new InvalidDataException("Invalid Steam appinfo shard entry count.");
        }

        var result = new Dictionary<uint, SteamMetadata>();
        for (var i = 0u; i < entryCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = index.UInt32();
            var offset = index.UInt32();
            var size = index.UInt32();
            index.Take(index.UInt32()); // Skip the index summary. The complete fields are in KeyValues.
            if (wanted.Contains(id) && offset <= data.Length && size >= 20 && size <= data.Length - offset)
            {
                AddEntry(result, id, data.Slice((int)offset + 20, (int)size - 20), keys);
            }
        }
        return result;
    }

    private static void AddEntry(Dictionary<uint, SteamMetadata> result, uint id, ReadOnlySpan<byte> entry, string[]? keys)
    {
        try
        {
            var reader = new Reader(entry);
            var root = ReadObject(ref reader, keys, depth: 0);
            if (root.Section("appinfo")?.Section("common") is { } common)
            {
                result[id] = new SteamMetadata(common.Text("type"),
                    ReadIds(common.Section("genres")), ReadIds(common.Section("store_tags")));
            }
        }
        catch (InvalidDataException)
        {
            // One incompatible record can be skipped because each record has its own boundary.
        }
    }

    private static ImmutableArray<uint> ReadIds(SteamKeyValues? section)
    {
        if (section is null)
        {
            return [];
        }

        var result = ImmutableArray.CreateBuilder<uint>();
        var seen = new HashSet<uint>();
        foreach (var value in section.Values)
        {
            var id = value is uint number ? number
                : SteamKeyValues.TryId(value as string, out var textId) ? textId : 0;
            if (id != 0 && seen.Add(id))
            {
                result.Add(id);
            }
        }
        return result.ToImmutable();
    }

    private static string[] ReadKeys(ref Reader reader, uint count)
    {
        if (count > reader.Remaining || count > 1_000_000)
        {
            throw new InvalidDataException("Invalid Steam appinfo key count.");
        }

        var keys = new string[count];
        for (var i = 0; i < keys.Length; i++)
        {
            keys[i] = reader.String();
        }
        return keys;
    }

    private static SteamKeyValues ReadObject(ref Reader reader, string[]? keys, int depth)
    {
        if (depth > 32)
        {
            throw new InvalidDataException("Steam binary KeyValues nesting is too deep.");
        }

        var result = new SteamKeyValues();
        while (true)
        {
            var type = reader.Byte();
            if (type is 8 or 11)
            {
                return result;
            }

            string key;
            if (keys is null)
            {
                key = reader.String();
            }
            else
            {
                var index = reader.UInt32();
                key = index < keys.Length ? keys[index] : throw new InvalidDataException("Invalid Steam key index.");
            }

            switch (type)
            {
                case 0:
                    result[key] = ReadObject(ref reader, keys, depth + 1);
                    break;
                case 1:
                    result[key] = reader.String();
                    break;
                case 2:
                    result[key] = reader.UInt32();
                    break;
                case 3 or 4 or 6:
                    reader.Take(4);
                    break;
                case 7 or 10:
                    reader.Take(8);
                    break;
                default:
                    throw new InvalidDataException("Unsupported Steam KeyValues item type.");
            }
        }
    }

    private ref struct Reader(ReadOnlySpan<byte> bytes)
    {
        private ReadOnlySpan<byte> _remaining = bytes;
        internal readonly int Remaining => _remaining.Length;

        internal ReadOnlySpan<byte> Take(uint size)
        {
            if (size > _remaining.Length)
            {
                throw new InvalidDataException("Truncated Steam appinfo cache.");
            }

            var value = _remaining[..(int)size];
            _remaining = _remaining[(int)size..];
            return value;
        }

        internal byte Byte() => Take(1)[0];
        internal uint UInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));

        internal string String()
        {
            var end = _remaining.IndexOf((byte)0);
            if (end < 0)
            {
                throw new InvalidDataException("Unterminated Steam appinfo string.");
            }

            var value = Encoding.UTF8.GetString(Take((uint)end));
            Take(1);
            return value;
        }
    }
}
