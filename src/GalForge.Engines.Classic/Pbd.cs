using System.Text.Json.Nodes;

namespace GalForge.Engines.Classic;

// TJS binary dictionaries use little-endian lengths and UTF-16 code units.
internal sealed class Pbd(byte[] data, int limit)
{
    private int _p = 8, _count;
    public static JsonNode? Read(IBinarySource source, ResourceLimits limits)
    {
        var parser = new Pbd(Bytes(source, 0, source.Length, limits.MaxMetadataBytes), limits.MaxEntryCount);
        var tree = parser.Value(0);
        Require(parser._p == source.Length);
        return tree;
    }

    private ReadOnlySpan<byte> Take(int n)
    {
        var result = data.AsSpan(_p, n);
        _p += n;
        return result;
    }

    private int Length(int bytes) => bytes switch
    {
        1 => Take(1)[0], 2 => U16(Take(2), 0), _ => checked((int)U32(Take(4), 0))
    };

    private JsonNode? Value(int depth)
    {
        Size(depth, 64);
        Size(++_count, limit);
        int t = Take(1)[0];
        if (t < 128 || t >= 224) return JsonValue.Create((int)(sbyte)t);
        if (t is >= 160 and <= 191 or >= 196 and <= 198)
        {
            int n = t < 192 ? t - 160 : Length(1 << (t - 196));
            return JsonValue.Create(Wide.GetString(Take(checked(n * 2))));
        }
        if (t is >= 128 and <= 159 or >= 220 and <= 223)
        {
            int count = t < 160 ? t & 15 : Length((t & 1) == 0 ? 2 : 4);
            Size(count, limit - _count);
            if (t < 144 || t >= 222)
            {
                var map = new JsonObject();
                for (int i = 0; i < count; i++)
                {
                    if (Value(depth + 1) is not JsonValue key || !key.TryGetValue<string>(out var s))
                        throw new InvalidDataException("Non-string dictionary key.");
                    map.Add(s, Value(depth + 1));
                }
                return map;
            }
            var array = new JsonArray();
            for (int i = 0; i < count; i++) array.Add(Value(depth + 1));
            return array;
        }
        if (t is >= 212 and <= 219)
        {
            Take(t < 218 ? t - 212 : Length(t == 218 ? 2 : 4));
            return null;
        }
        return t switch
        {
            192 or 193 => null,
            194 or 195 => JsonValue.Create(t == 194),
            202 => JsonValue.Create(BinaryPrimitives.ReadSingleLittleEndian(Take(4))),
            203 => JsonValue.Create(BinaryPrimitives.ReadDoubleLittleEndian(Take(8))),
            204 => JsonValue.Create(Take(1)[0]),
            205 => JsonValue.Create(U16(Take(2), 0)),
            206 => JsonValue.Create(U32(Take(4), 0)),
            207 => JsonValue.Create(BinaryPrimitives.ReadUInt64LittleEndian(Take(8))),
            208 => JsonValue.Create((sbyte)Take(1)[0]),
            209 => JsonValue.Create(BinaryPrimitives.ReadInt16LittleEndian(Take(2))),
            210 => JsonValue.Create(I32(Take(4), 0)),
            211 => JsonValue.Create(BinaryPrimitives.ReadInt64LittleEndian(Take(8))),
            _ => throw new InvalidDataException("Invalid TJS binary tag.")
        };
    }
}
