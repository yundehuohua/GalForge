using System.Text.Json;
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
    private static readonly Lazy<uint[]> BundledKeys = new(LoadBundledKeys);
    private int _version;
    private long _stringBase;
    private JsonNode? _root;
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
        using var document = Open(source, limits);
        return document.Root;
    }

    /// <summary>Parses a PSB or mdf document while keeping its resource table readable.</summary>
    public static PsbDocument Open(IBinarySource source, ResourceLimits limits)
    {
        if (!Magic(source, "mdf\0"u8))
        {
            var reader = Create(source, limits);
            return new PsbDocument(reader._root, reader, null);
        }
        var packed = Bytes(source, 8, source.Length - 8, limits.MaxMetadataBytes);
        var psb = new MemoryBinarySource(Inflate(packed, source.ReadUInt32LE(4), limits.MaxMetadataBytes));
        try
        {
            var reader = Create(psb, limits);
            return new PsbDocument(reader._root, reader, psb);
        }
        catch
        {
            psb.Dispose();
            throw;
        }
    }

    private static PsbBinaryReader Create(IBinarySource source, ResourceLimits limits)
    {
        Require(source.Length >= 8 && Magic(source, "PSB\0"u8), "Invalid PSB header.");
        int version = source.ReadUInt16LE(4);
        if (version is < 2 or > 4) throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "Unsupported PSB version.");
        int flags = source.ReadUInt16LE(6);
        if (flags == 0)
        {
            var plain = new PsbBinaryReader(source, limits);
            plain.ParseRoot(version);
            return plain;
        }

        // Several E-mote releases set flag bits without encrypting the metadata (observed in
        // 春音Alice＊Gram / ましろ色シンフォニー PIMG files). Prefer the plaintext view first.
        var asPlain = new PsbBinaryReader(source, limits);
        if (asPlain.TryParsePlain(version))
            return asPlain;

        foreach (uint key in BundledKeys.Value)
        {
            IBinarySource? decrypted = TryDecryptWithKey(source, key, limits);
            if (decrypted is null) continue;
            var reader = new PsbBinaryReader(decrypted, limits);
            if (reader.TryParsePlain(version)) return reader;
            decrypted.Dispose();
        }

        throw new FormatFailure(DiagnosticCode.ProtectedResource, "Protected PSB header or tree.",
            new("metadata.psb.pimg", "PSB", "Requires a matching PSB key or an unprotected document.", []));
    }

    private bool TryParsePlain(int version)
    {
        try
        {
            ParseRoot(version);
            return true;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return false;
        }
    }

    private void ParseRoot(int version)
    {
        _version = version;
        int header = version switch { 2 => 40, 3 => 44, _ => 56 };
        Bounds(0, header, _source.Length);
        long names = _source.ReadUInt32LE(12), strings = _source.ReadUInt32LE(16), root = _source.ReadUInt32LE(36);
        Require(names >= header && strings >= header && root >= header &&
                names < _source.Length && strings < _source.Length && root < _source.Length);
        _bases = ArrayAt(ref names);
        _parents = ArrayAt(ref names);
        _leaves = ArrayAt(ref names);
        _stringOffsets = ArrayAt(ref strings);
        _stringBase = _source.ReadUInt32LE(20);
        Bounds(_stringBase, 0, _source.Length);
        _root = Node(root, 0);
    }

    private static IBinarySource? TryDecryptWithKey(IBinarySource source, uint key, ResourceLimits limits)
    {
        if (source.Length < 40) return null;
        int version = source.ReadUInt16LE(4);
        if (version is < 2 or > 4) return null;
        int flags = source.ReadUInt16LE(6);
        if (version < 3) flags = 2;
        int headerSize = version switch { 2 => 40, 3 => 44, _ => 56 };
        if (source.Length < headerSize) return null;

        byte[] header = new byte[headerSize];
        source.ReadExactlyAt(0, header);
        var cipher = new PsbCipher(key);
        if ((flags & 1) != 0)
        {
            int decryptEnd = version > 3 ? 56 : 40;
            cipher.Decrypt(header, 8, decryptEnd - 8);
        }

        long names = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12, 4));
        long strings = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16, 4));
        long stringBase = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(20, 4));
        long chunkOffsets = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(24, 4));
        long chunkData = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(32, 4));
        long root = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(36, 4));
        if (names < headerSize || strings < headerSize || chunkOffsets <= names ||
            chunkOffsets > source.Length || chunkData > source.Length || chunkData < chunkOffsets ||
            root < headerSize || root >= source.Length || stringBase > source.Length)
            return null;
        if (version > 3)
        {
            long extraOffsets = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(44, 4));
            long extraLengths = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(48, 4));
            long extraData = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(52, 4));
            if (extraOffsets < headerSize || extraLengths < headerSize || extraData > source.Length)
                return null;
        }
        if (chunkOffsets > limits.MaxMetadataBytes || chunkOffsets > Array.MaxLength) return null;

        byte[] prefix = source.ReadBytesAt(0, (int)chunkOffsets);
        header.CopyTo(prefix, 0);
        if ((flags & 2) != 0)
            cipher.Decrypt(prefix, (int)names, (int)(chunkOffsets - names));
        byte rootTag = root < prefix.Length ? prefix[(int)root] : source.ReadUInt8(root);
        if (rootTag != 0x21) return null;
        return new PrefixOverlayBinarySource(source, prefix);
    }

    private static uint[] LoadBundledKeys()
    {
        try
        {
            using Stream? stream = typeof(PsbBinaryReader).Assembly.GetManifestResourceStream("GalForge.Wave3Schemes.json");
            if (stream is null) return [];
            using JsonDocument doc = JsonDocument.Parse(stream);
            if (!doc.RootElement.TryGetProperty("PSB", out JsonElement psb) ||
                !psb.TryGetProperty("KnownKeys", out JsonElement keys) || keys.ValueKind != JsonValueKind.Array)
                return [];
            var list = new List<uint>();
            foreach (JsonElement item in keys.EnumerateArray())
            {
                if (item.TryGetUInt32(out uint value) && value != 0) list.Add(value);
            }
            return [.. list];
        }
        catch
        {
            return [];
        }
    }

    private sealed class PsbCipher
    {
        private readonly uint[] _key = new uint[6];

        public PsbCipher(uint key)
        {
            _key[0] = 0x075BCD15;
            _key[1] = 0x159A55E5;
            _key[2] = 0x1F123BB5;
            _key[3] = key;
        }

        public void Decrypt(byte[] data, int offset, int length)
        {
            for (int i = 0; i < length; i++)
            {
                if (_key[4] == 0)
                {
                    uint previous = _key[3];
                    uint mixed = _key[0] ^ (_key[0] << 11);
                    _key[0] = _key[1];
                    _key[1] = _key[2];
                    uint next = mixed ^ previous ^ ((mixed ^ (previous >> 11)) >> 8);
                    _key[2] = previous;
                    _key[3] = next;
                    _key[4] = next;
                }
                data[offset + i] ^= (byte)_key[4];
                _key[4] >>= 8;
            }
        }
    }

    private readonly record struct Table(long Start, int Width, int Count);

    private (Table Offsets, Table Sizes, long Base) ResourceTable(bool extra)
    {
        if (_resources.TryGetValue(extra, out var table)) return table;
        Require(!extra || _version == 4);
        long offsets = _source.ReadUInt32LE(extra ? 44 : 24);
        long lengths = _source.ReadUInt32LE(extra ? 48 : 28);
        long data = _source.ReadUInt32LE(extra ? 52 : 32);
        table = (ArrayAt(ref offsets), ArrayAt(ref lengths), data);
        Require(table.Offsets.Count == table.Sizes.Count);
        _resources.Add(extra, table);
        return table;
    }

    internal byte[] ResourceBytes(bool extra, int index, long maxBytes)
    {
        var table = ResourceTable(extra);
        Require(index >= 0 && index < table.Offsets.Count && index < table.Sizes.Count);
        long offset = checked(table.Base + Get(table.Offsets, index));
        long size = Get(table.Sizes, index);
        Bounds(offset, size, _source.Length);
        return _source.ReadBytesAt(offset, Size(size, maxBytes));
    }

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
                var table = ResourceTable(extra);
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

public sealed class PsbDocument(JsonNode? root, PsbBinaryReader reader, IBinarySource? ownedSource) : IDisposable
{
    public JsonNode? Root { get; } = root;

    public byte[] ReadResource(PsbBinaryReader.Resource resource, long maxBytes) =>
        reader.ResourceBytes(resource.Extra, resource.Index, maxBytes);

    public void Dispose() => ownedSource?.Dispose();
}
