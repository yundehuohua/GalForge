using System.Text.Json.Nodes;

namespace GalForge.Engines.Classic;

/// <summary>Reads PSB metadata without materializing resource blobs. Resource nodes retain their table indices.</summary>
public sealed class PsbBinaryReader
{
    public sealed record Resource(int Index, bool Extra);
    private readonly IBinarySource _source;
    private readonly ResourceLimits _limits;
    private readonly Dictionary<int, string> _names = [];
    private readonly Dictionary<int, string> _strings = [];
    private Table _bases, _parents, _leaves, _stringOffsets;
    private readonly Dictionary<bool, (Table Offsets, Table Sizes, long Base)> _resources = [];
    private int _version;
    private long _stringBase;
    private int _nodes;
    private long _budget;

    private PsbBinaryReader(IBinarySource s, ResourceLimits limits)
    {
        _source = s;
        _limits = limits;
        _budget = limits.MaxMetadataBytes;
    }

    public static JsonNode? Read(IBinarySource source, ResourceLimits limits)
    {
        if (!Magic(source, "mdf\0"u8)) return new PsbBinaryReader(source, limits).Root();
        var packed = Bytes(source, 8, source.Length - 8, limits.MaxMetadataBytes);
        using var psb = new MemoryBinarySource(Inflate(packed, source.ReadUInt32LE(4), limits.MaxMetadataBytes));
        return new PsbBinaryReader(psb, limits).Root();
    }

    private JsonNode? Root()
    {
        Require(Magic(_source, "PSB\0"u8));
        int version = _version = _source.ReadUInt16LE(4);
        if (version is < 2 or > 4) throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "Unsupported PSB version.");
        if (_source.ReadUInt16LE(6) != 0)
            throw new FormatFailure(DiagnosticCode.ProtectedResource, "Protected PSB header or tree.",
                new("metadata.psb.pimg", "PSB", "Requires an unprotected PSB document.", []));
        int header = version switch { 2 => 40, 3 => 44, _ => 56 };
        Bounds(0, header, _source.Length);
        long names = _source.ReadUInt32LE(12), strings = _source.ReadUInt32LE(16), root = _source.ReadUInt32LE(36);
        Require(names >= header && strings >= header && root >= header);
        _bases = ArrayAt(ref names);
        _parents = ArrayAt(ref names);
        _leaves = ArrayAt(ref names);
        _stringOffsets = ArrayAt(ref strings);
        _stringBase = _source.ReadUInt32LE(20);
        Bounds(_stringBase, 0, _source.Length);
        return Node(root, 0);
    }

    private readonly record struct Table(long Start, int Width, int Count);

    private int Number(ref long pos, int width)
    {
        Require(width is >= 1 and <= 4);
        Span<byte> buffer = stackalloc byte[4];
        buffer.Clear();
        _source.ReadExactlyAt(pos, buffer[..width]);
        pos = checked(pos + width);
        return checked((int)U32(buffer, 0));
    }

    private Table ArrayAt(ref long pos)
    {
        int width = _source.ReadUInt8(pos++) - 12;
        int count = Number(ref pos, width);
        int item = _source.ReadUInt8(pos++) - 12;
        Require(item is >= 1 and <= 4);
        long size = count * (long)item;
        Bounds(pos, size, _source.Length);
        Charge(size + 2 + width);
        var result = new Table(pos, item, count);
        pos += size;
        return result;
    }

    private void Charge(long length)
    {
        Size(length, _budget);
        _budget -= length;
    }

    private int Get(Table table, int index)
    {
        Require(index >= 0 && index < table.Count);
        long pos = table.Start + (long)index * table.Width;
        return Number(ref pos, table.Width);
    }

    private string Key(int index)
    {
        if (_names.TryGetValue(index, out var key)) return key;
        var bytes = new List<byte>();
        int current = Get(_parents, Get(_leaves, index));
        while (current != 0)
        {
            Charge(1);
            Require(bytes.Count < 4096, "Invalid PSB name trie.");
            int parent = Get(_parents, current);
            bytes.Add(checked((byte)(current - Get(_bases, parent))));
            current = parent;
        }
        bytes.Reverse();
        return _names[index] = Utf8.GetString(bytes.ToArray());
    }

    private string Text(int index)
    {
        if (_strings.TryGetValue(index, out var text)) return text;
        long pos = _stringBase + Get(_stringOffsets, index);
        var bytes = new List<byte>();
        while (true)
        {
            Charge(1);
            byte b = _source.ReadUInt8(pos++);
            if (b == 0) break;
            bytes.Add(b);
        }
        return _strings[index] = Utf8.GetString(bytes.ToArray());
    }

    private JsonNode? Node(long pos, int depth)
    {
        Size(depth, 64);
        Size(++_nodes, _limits.MaxEntryCount);
        Charge(1);
        int tag = _source.ReadUInt8(pos++);
        switch (tag)
        {
            case 1: return null;
            case 2: case 3: return JsonValue.Create(tag == 3);
            case 4: return JsonValue.Create(0);
            case >= 5 and <= 12:
                int width = tag - 4;
                long n = 0;
                for (int i = 0; i < width; i++) n |= (long)_source.ReadUInt8(pos + i) << (8 * i);
                int shift = 64 - width * 8;
                return JsonValue.Create((n << shift) >> shift);
            case >= 13 and <= 16:
                pos--;
                var integers = ArrayAt(ref pos);
                Size(integers.Count, _limits.MaxEntryCount - _nodes);
                _nodes += integers.Count;
                var values = new JsonArray();
                for (int i = 0; i < integers.Count; i++) values.Add(Get(integers, i));
                return values;
            case >= 21 and <= 24: return JsonValue.Create(Text(Number(ref pos, tag - 20)));
            case >= 25 and <= 28: case >= 34 and <= 37:
                bool extra = tag >= 34;
                int index = Number(ref pos, tag - (extra ? 33 : 24));
                Require(!extra || _version == 4);
                if (!_resources.TryGetValue(extra, out var table))
                {
                    long offsets = _source.ReadUInt32LE(extra ? 44 : 24);
                    long lengths = _source.ReadUInt32LE(extra ? 48 : 28);
                    long data = _source.ReadUInt32LE(extra ? 52 : 32);
                    table = (ArrayAt(ref offsets), ArrayAt(ref lengths), data);
                    Require(table.Offsets.Count == table.Sizes.Count);
                    _resources.Add(extra, table);
                }
                Bounds(table.Base + Get(table.Offsets, index), Get(table.Sizes, index), _source.Length);
                return JsonValue.Create(new Resource(index, extra));
            case 29: return JsonValue.Create(0f);
            case 30: return JsonValue.Create(BitConverter.Int32BitsToSingle(_source.ReadInt32LE(pos)));
            case 31: return JsonValue.Create(BitConverter.Int64BitsToDouble(_source.ReadInt64LE(pos)));
            case 32:
                var items = ArrayAt(ref pos);
                var array = new JsonArray();
                for (int i = 0; i < items.Count; i++) array.Add(Node(pos + Get(items, i), depth + 1));
                return array;
            case 33:
                var keys = ArrayAt(ref pos);
                var children = ArrayAt(ref pos);
                Require(keys.Count == children.Count);
                var map = new JsonObject();
                for (int i = 0; i < keys.Count; i++)
                    map.Add(Key(Get(keys, i)), Node(pos + Get(children, i), depth + 1));
                return map;
            default: throw new InvalidDataException("Invalid PSB value tag.");
        }
    }
}
