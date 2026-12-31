// Format references (MIT): GARbro-Mod ArcFormats/Macromedia/DirectorFile.cs & ImageBITD.cs (morkt).
using System.IO.Compression;

namespace GalForge.Engines.Classic;

internal enum DirectorDataType
{
    Null = 0,
    Bitmap = 1,
    FilmLoop = 2,
    Text = 3,
    Palette = 4,
    Picture = 5,
    Sound = 6,
    Button = 7,
    Shape = 8,
    Movie = 9,
    DigitalVideo = 10,
    Script = 11,
    Rte = 12,
}

internal sealed class DirectorChunk
{
    public int Id;
    public string FourCC = string.Empty;
    public long Offset;
    public uint Size;
    public uint UnpackedSize;
    public bool IsPacked;
}

internal sealed class DirectorKeyEntry
{
    public int Id;
    public int CastId;
    public string FourCC = string.Empty;
}

internal sealed class DirectorCastMember
{
    public int Id;
    public DirectorDataType Type;
    public string Name = string.Empty;
    public byte[] SpecificData = [];
}

internal sealed class DirectorCast
{
    public int[] Index = [];
    public string Name = string.Empty;
    public Dictionary<int, DirectorCastMember> Members { get; } = [];
}

internal sealed class DirectorBitmapHeader
{
    public byte DepthType;
    public byte Flags;
    public int Top;
    public int Left;
    public int Bottom;
    public int Right;
    public int BitDepth;
    public int Palette;

    public static DirectorBitmapHeader Parse(ReadOnlySpan<byte> data)
    {
        Require(data.Length >= 10, "Truncated Director bitmap header.");
        var h = new DirectorBitmapHeader
        {
            DepthType = data[0],
            Flags = data[1],
            Top = BinaryPrimitives.ReadInt16BigEndian(data.Slice(2, 2)),
            Left = BinaryPrimitives.ReadInt16BigEndian(data.Slice(4, 2)),
            Bottom = BinaryPrimitives.ReadInt16BigEndian(data.Slice(6, 2)),
            Right = BinaryPrimitives.ReadInt16BigEndian(data.Slice(8, 2)),
        };
        if (data.Length > 0x16 && data.Length >= 0x18)
        {
            h.BitDepth = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(0x16, 2)) & 0xFF;
            if (data.Length >= 0x1C)
                h.Palette = BinaryPrimitives.ReadInt16BigEndian(data.Slice(0x1A, 2));
        }
        return h;
    }
}

internal sealed class DirectorFile
{
    private readonly IBinarySource _source;
    private readonly ResourceLimits _limits;
    private readonly CancellationToken _ct;
    private readonly bool _littleEndian;
    private readonly Dictionary<int, byte[]> _ilsMap = [];
    private int _version;

    public string Codec { get; private set; } = string.Empty;
    public bool LittleEndian => _littleEndian;
    public bool IsAfterBurned { get; private set; }
    public List<DirectorChunk> Directory { get; } = [];
    public Dictionary<int, DirectorChunk> Index { get; } = [];
    public List<DirectorKeyEntry> KeyTable { get; } = [];
    public List<DirectorCast> Casts { get; } = [];

    private DirectorFile(IBinarySource source, ResourceLimits limits, CancellationToken ct, bool littleEndian)
    {
        _source = source;
        _limits = limits;
        _ct = ct;
        _littleEndian = littleEndian;
    }

    public static bool IsSupportedCodec(string codec) =>
        codec is "MV93" or "MC95" or "FGDC" or "FGDM";

    public static string ReadFourCCAt(IBinarySource s, long offset, bool littleEndian)
    {
        Span<byte> raw = stackalloc byte[4];
        s.ReadExactlyAt(offset, raw);
        uint sig = littleEndian
            ? BinaryPrimitives.ReadUInt32LittleEndian(raw)
            : BinaryPrimitives.ReadUInt32BigEndian(raw);
        Span<byte> be = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(be, sig);
        return Encoding.Latin1.GetString(be);
    }

    public static bool TryReadMMapEntries(
        IBinarySource source,
        long pos,
        bool littleEndian,
        ResourceLimits limits,
        CancellationToken ct,
        out List<DirectorChunk> entries,
        out long offsetBase)
    {
        entries = [];
        offsetBase = 0;
        if (pos < 0 || pos + 16 > source.Length) return false;
        var reader = new SourceReader(source, pos, littleEndian, ct);
        if (reader.ReadFourCC() != "imap") return false;
        reader.Skip(8);
        uint mmapPos = reader.ReadU32();
        long absMmap;
        long riffBase = pos - 12;
        if (riffBase > 0 && riffBase + mmapPos + 12 <= source.Length &&
            ReadFourCCAt(source, riffBase + mmapPos, littleEndian) == "mmap")
        {
            absMmap = riffBase + mmapPos;
            offsetBase = riffBase;
        }
        else if (pos > 0 && pos + mmapPos + 12 <= source.Length && ReadFourCCAt(source, pos + mmapPos, littleEndian) == "mmap")
        {
            absMmap = pos + mmapPos;
            offsetBase = pos;
        }
        else if (mmapPos + 12L <= source.Length && ReadFourCCAt(source, mmapPos, littleEndian) == "mmap")
        {
            absMmap = mmapPos;
            offsetBase = 0;
        }
        else
        {
            return false;
        }

        reader.Position = absMmap + 8;
        if (reader.Position + 24 > source.Length) return false;
        ushort headerLen = reader.ReadU16();
        ushort entryLen = reader.ReadU16();
        if (headerLen < 0x18 || entryLen < 0x14) return false;
        reader.ReadI32(); // chunkCountMax
        int chunkCountUsed = reader.ReadI32();
        if (chunkCountUsed <= 0 || chunkCountUsed > limits.MaxEntryCount) return false;
        long entryPos = absMmap + 8 + headerLen;
        if ((long)chunkCountUsed * entryLen > limits.MaxIndexBytes) return false;
        if (entryPos + (long)chunkCountUsed * entryLen > source.Length) return false;

        entries = new List<DirectorChunk>(chunkCountUsed);
        for (int i = 0; i < chunkCountUsed; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            reader.Position = entryPos;
            string fourCC = reader.ReadFourCC();
            uint size = reader.ReadU32();
            long rawOff = reader.ReadU32();
            long off = offsetBase + rawOff + 8;
            entries.Add(new DirectorChunk
            {
                Id = i,
                FourCC = fourCC,
                Size = size,
                UnpackedSize = size,
                Offset = off,
                IsPacked = false,
            });
            entryPos += entryLen;
        }
        return true;
    }

    public static DirectorFile? Parse(IBinarySource source, long baseOffset, ResourceLimits limits, CancellationToken ct)
    {
        if (baseOffset < 0 || baseOffset + 12 > source.Length) return null;
        Span<byte> sig = stackalloc byte[4];
        source.ReadExactlyAt(baseOffset, sig);
        bool le;
        if (sig.SequenceEqual("XFIR"u8)) le = true;
        else if (sig.SequenceEqual("RIFX"u8)) le = false;
        else return null;

        string codec = ReadFourCCAt(source, baseOffset + 8, le);
        if (!IsSupportedCodec(codec)) return null;

        var dir = new DirectorFile(source, limits, ct, le) { Codec = codec };
        if (codec is "MV93" or "MC95")
        {
            if (!TryReadMMapEntries(source, baseOffset + 12, le, limits, ct, out var entries, out _))
                return null;
            foreach (var e in entries)
            {
                dir.Directory.Add(e);
                dir.Index[e.Id] = e;
            }
        }
        else
        {
            dir.IsAfterBurned = true;
            if (!dir.ReadAfterBurner(baseOffset + 12))
                return null;
        }

        if (!dir.ReadKeyTable() || !dir.ReadConfig() || !dir.ReadCasts())
            return null;
        return dir;
    }

    public DirectorChunk? Find(string fourCC) =>
        Directory.Find(e => e.FourCC == fourCC);

    public DirectorKeyEntry? FindKeyByCast(int castId, string fourCC) =>
        KeyTable.Find(e => e.CastId == castId && e.FourCC == fourCC);

    public byte[] ReadChunkBytes(DirectorChunk chunk)
    {
        if (chunk.Offset == -1)
        {
            Require(_ilsMap.TryGetValue(chunk.Id, out byte[]? packed), $"Missing ILS chunk {chunk.Id} ({chunk.FourCC}).");
            if (!chunk.IsPacked)
                return packed!;
            return Wave7Batch4Helper.UnpackZlibBounded(packed!, Math.Min(_limits.MaxMemoryCacheBytes, _limits.MaxExtractionBytes), _ct);
        }
        long max = Math.Min(_limits.MaxMemoryCacheBytes, _limits.MaxExtractionBytes);
        byte[] raw = Bytes(_source, chunk.Offset, chunk.Size, max, _ct);
        if (!chunk.IsPacked)
            return raw;
        return Wave7Batch4Helper.UnpackZlibBounded(raw, max, _ct);
    }

    private bool ReadAfterBurner(long startPos)
    {
        var reader = new SourceReader(_source, startPos, _littleEndian, _ct);
        if (reader.ReadFourCC() != "Fver") return false;
        int len = reader.ReadVarInt();
        Require(len >= 0 && reader.Position + len <= _source.Length, "Invalid Fver length.");
        long nextPos = reader.Position + len;
        int version = reader.ReadVarInt();
        if (version > 0x400)
        {
            reader.ReadVarInt();
            reader.ReadVarInt();
        }
        if (version > 0x500)
        {
            int strLen = reader.ReadU8();
            reader.Skip(strLen);
        }

        reader.Position = nextPos;
        if (reader.ReadFourCC() != "Fcdr") return false;
        len = reader.ReadVarInt();
        Require(len >= 0 && reader.Position + len <= _source.Length, "Invalid Fcdr length.");
        reader.Position += len;

        if (reader.ReadFourCC() != "ABMP") return false;
        len = reader.ReadVarInt();
        Require(len >= 0 && reader.Position + len <= _source.Length, "Invalid ABMP length.");
        nextPos = reader.Position + len;
        reader.ReadVarInt(); // compType
        int unpackedSize = reader.ReadVarInt();
        Require(unpackedSize > 0, "Invalid ABMP unpacked size.");
        long abmpDataLen = nextPos - reader.Position;
        Require(abmpDataLen > 0, "Empty ABMP stream.");
        byte[] abmpPacked = Bytes(_source, reader.Position, abmpDataLen, _limits.MaxIndexBytes, _ct);
        byte[] abmpBytes = Wave7Batch4Helper.UnpackZlibBounded(abmpPacked, _limits.MaxIndexBytes, _ct);
        if (!ReadAbMap(abmpBytes)) return false;

        reader.Position = nextPos;
        if (reader.ReadFourCC() != "FGEI") return false;
        reader.ReadVarInt();
        long fgeiBase = reader.Position;
        foreach (var entry in Directory)
        {
            Index[entry.Id] = entry;
            if (entry.Offset >= 0)
                entry.Offset = checked(entry.Offset + fgeiBase);
        }

        if (!Index.TryGetValue(2, out var ilsChunk)) return false;
        long ilsLimit = Math.Min(_limits.MaxMemoryCacheBytes, _limits.MaxExtractionBytes);
        byte[] ilsData;
        if (ilsChunk.Offset >= 0)
        {
            byte[] ilsPacked = Bytes(_source, ilsChunk.Offset, ilsChunk.Size, ilsLimit, _ct);
            ilsData = ilsChunk.IsPacked
                ? Wave7Batch4Helper.UnpackZlibBounded(ilsPacked, ilsLimit, _ct)
                : ilsPacked;
        }
        else
        {
            return false;
        }

        int pos = 0;
        int ilsEnd = (int)Math.Min(ilsData.Length, ilsChunk.UnpackedSize);
        while (pos < ilsEnd)
        {
            _ct.ThrowIfCancellationRequested();
            int id = ReadVarInt(ilsData, ref pos);
            Require(Index.TryGetValue(id, out var chunk), $"Unknown ILS chunk id {id}.");
            int size = Size(chunk!.Size, ilsEnd - pos);
            byte[] chunkData = new byte[size];
            Buffer.BlockCopy(ilsData, pos, chunkData, 0, size);
            pos += size;
            _ilsMap[id] = chunkData;
        }
        return true;
    }

    private bool ReadAbMap(byte[] abmpBytes)
    {
        int pos = 0;
        ReadVarInt(abmpBytes, ref pos);
        ReadVarInt(abmpBytes, ref pos);
        int count = ReadVarInt(abmpBytes, ref pos);
        if (count <= 0 || count > _limits.MaxEntryCount) return false;
        Span<byte> be = stackalloc byte[4];
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) _ct.ThrowIfCancellationRequested();
            int id = ReadVarInt(abmpBytes, ref pos);
            int offset = ReadVarInt(abmpBytes, ref pos);
            uint size = unchecked((uint)ReadVarInt(abmpBytes, ref pos));
            uint unpacked = unchecked((uint)ReadVarInt(abmpBytes, ref pos));
            ReadVarInt(abmpBytes, ref pos); // compMethod
            Require(pos + 4 <= abmpBytes.Length, "Truncated ABMP fourCC.");
            uint sig = _littleEndian
                ? BinaryPrimitives.ReadUInt32LittleEndian(abmpBytes.AsSpan(pos, 4))
                : BinaryPrimitives.ReadUInt32BigEndian(abmpBytes.AsSpan(pos, 4));
            pos += 4;
            BinaryPrimitives.WriteUInt32BigEndian(be, sig);
            string fourCC = Encoding.Latin1.GetString(be);
            Directory.Add(new DirectorChunk
            {
                Id = id,
                Offset = offset,
                Size = size,
                UnpackedSize = unpacked,
                FourCC = fourCC,
                IsPacked = size != unpacked,
            });
        }
        return true;
    }

    private byte[] GetChunkPayload(DirectorChunk chunk)
    {
        if (chunk.Offset == -1)
        {
            Require(_ilsMap.TryGetValue(chunk.Id, out byte[]? data), $"Missing chunk {chunk.FourCC} in ILS.");
            return data!;
        }
        return ReadChunkBytes(chunk);
    }

    private bool ReadKeyTable()
    {
        var keyChunk = Find("KEY*");
        if (keyChunk is null) return false;
        byte[] data = GetChunkPayload(keyChunk);
        if (data.Length < 12) return false;
        var r = new ByteReader(data, _littleEndian);
        r.ReadU16(); // entrySize
        r.Skip(2);
        int totalCount = r.ReadI32();
        r.ReadI32(); // usedCount
        if (totalCount < 0 || totalCount > _limits.MaxEntryCount) return false;
        if (12L + (long)totalCount * 12L > data.Length) return false;
        KeyTable.Capacity = totalCount;
        for (int i = 0; i < totalCount; i++)
        {
            if ((i & 255) == 0) _ct.ThrowIfCancellationRequested();
            KeyTable.Add(new DirectorKeyEntry
            {
                Id = r.ReadI32(),
                CastId = r.ReadI32(),
                FourCC = r.ReadFourCC(),
            });
        }
        return true;
    }

    private bool ReadConfig()
    {
        var cfg = Find("VWCF") ?? Find("DRCF");
        if (cfg is null) return false;
        byte[] data = GetChunkPayload(cfg);
        if (data.Length < 0x26) return false;
        _version = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(0x24, 2));
        return true;
    }

    private bool ReadCasts()
    {
        if (_version > 1200)
        {
            var mcsl = Find("MCsL");
            if (mcsl is not null)
            {
                byte[] mcslData = GetChunkPayload(mcsl);
                if (mcslData.Length < 12) return false;
                var r = new ByteReader(mcslData, false); // big-endian
                uint dataOff = r.ReadU32();
                r.Skip(2);
                int castCount = r.ReadU16();
                int itemsPerCast = r.ReadU16();
                if (dataOff >= mcslData.Length || castCount < 0 || itemsPerCast < 0) return false;
                r.Position = (int)dataOff;
                if (r.Position + 2 > mcslData.Length) return false;
                int offsetCount = r.ReadU16();
                if (offsetCount < 0 || r.Position + offsetCount * 4L + 4 > mcslData.Length) return false;
                int[] offsets = new int[offsetCount];
                for (int i = 0; i < offsetCount; i++) offsets[i] = r.ReadI32();
                int itemsLen = r.ReadI32();
                int itemsBase = r.Position;
                var items = new List<byte[]>(offsetCount);
                for (int i = 0; i < offsetCount; i++)
                {
                    int off = offsets[i];
                    int next = i + 1 < offsetCount ? offsets[i + 1] : itemsLen;
                    if (off < 0 || next < off || itemsBase + next > mcslData.Length) return false;
                    items.Add(mcslData.AsSpan(itemsBase + off, next - off).ToArray());
                }
                int itemIdx = 0;
                for (int i = 0; i < castCount; i++)
                {
                    _ct.ThrowIfCancellationRequested();
                    string castName = itemsPerCast >= 1 && itemIdx + 1 < items.Count ? ReadPascalSjis(items[itemIdx + 1]) : string.Empty;
                    int castId = 0;
                    if (itemsPerCast >= 4 && itemIdx + 4 < items.Count && items[itemIdx + 4].Length >= 8)
                        castId = BinaryPrimitives.ReadInt32BigEndian(items[itemIdx + 4].AsSpan(4, 4));
                    var keyEntry = FindKeyByCast(castId, "CAS*");
                    if (keyEntry is not null && Index.TryGetValue(keyEntry.Id, out var casChunk))
                    {
                        var cast = ReadCast(casChunk, castName);
                        if (cast is not null) Casts.Add(cast);
                    }
                    itemIdx += itemsPerCast;
                }
                return true;
            }
        }

        var defaultCas = Find("CAS*");
        if (defaultCas is null) return false;
        var internalCast = ReadCast(defaultCas, "internal");
        if (internalCast is null) return false;
        Casts.Add(internalCast);
        return true;
    }

    private DirectorCast? ReadCast(DirectorChunk casChunk, string castName)
    {
        byte[] data = GetChunkPayload(casChunk);
        int count = data.Length / 4;
        if (count < 0 || count > _limits.MaxEntryCount) return null;
        var cast = new DirectorCast { Name = castName, Index = new int[count] };
        var r = new ByteReader(data, false);
        for (int i = 0; i < count; i++) cast.Index[i] = r.ReadI32();
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) _ct.ThrowIfCancellationRequested();
            int chunkId = cast.Index[i];
            if (chunkId <= 0 || !Index.TryGetValue(chunkId, out var memberChunk)) continue;
            byte[] mData = GetChunkPayload(memberChunk);
            var member = ParseCastMember(chunkId, mData);
            if (member is not null) cast.Members[member.Id] = member;
        }
        return cast;
    }

    private DirectorCastMember? ParseCastMember(int id, byte[] data)
    {
        var r = new ByteReader(data, false);
        var member = new DirectorCastMember { Id = id };
        if (_version > 1200)
        {
            if (data.Length < 12) return null;
            member.Type = (DirectorDataType)r.ReadI32();
            int infoLen = r.ReadI32();
            int dataLen = r.ReadI32();
            if (infoLen < 0 || dataLen < 0 || 12L + infoLen + dataLen > data.Length) return null;
            if (infoLen > 0)
                member.Name = ParseCastInfoName(data.AsSpan(12, infoLen));
            member.SpecificData = dataLen > 0 ? data.AsSpan(12 + infoLen, dataLen).ToArray() : [];
        }
        else
        {
            if (data.Length < 7) return null;
            int dataLen = r.ReadU16();
            int infoLen = r.ReadI32();
            member.Type = (DirectorDataType)r.ReadU8();
            dataLen--;
            if (dataLen > 0)
            {
                r.ReadU8(); // flags
                dataLen--;
            }
            if (dataLen < 0 || infoLen < 0 || r.Position + dataLen > data.Length) return null;
            member.SpecificData = dataLen > 0 ? r.ReadBytes(dataLen) : [];
            if (infoLen > 0 && r.Position + infoLen <= data.Length)
                member.Name = ParseCastInfoName(data.AsSpan(r.Position, infoLen));
        }
        return member;
    }

    private static string ParseCastInfoName(ReadOnlySpan<byte> span)
    {
        if (span.Length < 22) return string.Empty;
        uint dataOff = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(0, 4));
        if (dataOff >= span.Length - 2) return string.Empty;
        int pos = (int)dataOff;
        int tableLen = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(pos, 2));
        pos += 2;
        if (tableLen < 2 || pos + tableLen * 4L + 4 > span.Length) return string.Empty;
        int off1 = BinaryPrimitives.ReadInt32BigEndian(span.Slice(pos + 4, 4));
        int next = tableLen > 2 ? BinaryPrimitives.ReadInt32BigEndian(span.Slice(pos + 8, 4)) : -1;
        int dataLen = BinaryPrimitives.ReadInt32BigEndian(span.Slice(pos + tableLen * 4, 4));
        if (next < 0) next = dataLen;
        int listOff = pos + tableLen * 4 + 4;
        if (off1 < 0 || next < off1 || listOff + next > span.Length) return string.Empty;
        return ReadPascalSjis(span.Slice(listOff + off1, next - off1));
    }

    private static string ReadPascalSjis(ReadOnlySpan<byte> src)
    {
        if (src.Length <= 1 || src[0] == 0) return string.Empty;
        int len = Math.Min(src[0], src.Length - 1);
        return NameLenient(src.Slice(1, len));
    }

    private static int ReadVarInt(ReadOnlySpan<byte> data, ref int pos)
    {
        int n = 0;
        for (int i = 0; i < 5; i++)
        {
            Require(pos < data.Length, "Truncated Director varint.");
            byte b = data[pos++];
            n = (n << 7) | (b & 0x7F);
            if ((b & 0x80) == 0) return n;
        }
        throw new InvalidDataException("Invalid Director varint.");
    }

    private sealed class ByteReader(byte[] data, bool littleEndian)
    {
        public int Position { get; set; }
        public void Skip(int n) => Position += n;
        public byte ReadU8() { Require(Position < data.Length); return data[Position++]; }
        public ushort ReadU16()
        {
            Require(Position + 2 <= data.Length);
            ushort v = littleEndian
                ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(Position, 2))
                : BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(Position, 2));
            Position += 2;
            return v;
        }
        public uint ReadU32()
        {
            Require(Position + 4 <= data.Length);
            uint v = littleEndian
                ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(Position, 4))
                : BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(Position, 4));
            Position += 4;
            return v;
        }
        public int ReadI32() => unchecked((int)ReadU32());
        public byte[] ReadBytes(int count)
        {
            Require(count >= 0 && Position + count <= data.Length);
            byte[] buf = new byte[count];
            Buffer.BlockCopy(data, Position, buf, 0, count);
            Position += count;
            return buf;
        }
        public string ReadFourCC()
        {
            uint sig = ReadU32();
            Span<byte> be = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(be, sig);
            return Encoding.Latin1.GetString(be);
        }
    }

    private sealed class SourceReader(IBinarySource s, long position, bool littleEndian, CancellationToken ct)
    {
        private readonly byte[] _buf = new byte[4];
        public long Position { get; set; } = position;
        public void Skip(int n) => Position += n;
        public byte ReadU8()
        {
            ct.ThrowIfCancellationRequested();
            Bounds(Position, 1, s.Length);
            return s.ReadUInt8(Position++);
        }
        public ushort ReadU16()
        {
            ct.ThrowIfCancellationRequested();
            Bounds(Position, 2, s.Length);
            s.ReadExactlyAt(Position, _buf.AsSpan(0, 2));
            Position += 2;
            return littleEndian
                ? BinaryPrimitives.ReadUInt16LittleEndian(_buf.AsSpan(0, 2))
                : BinaryPrimitives.ReadUInt16BigEndian(_buf.AsSpan(0, 2));
        }
        public uint ReadU32()
        {
            ct.ThrowIfCancellationRequested();
            Bounds(Position, 4, s.Length);
            s.ReadExactlyAt(Position, _buf);
            Position += 4;
            return littleEndian
                ? BinaryPrimitives.ReadUInt32LittleEndian(_buf)
                : BinaryPrimitives.ReadUInt32BigEndian(_buf);
        }
        public int ReadI32() => unchecked((int)ReadU32());
        public string ReadFourCC()
        {
            uint sig = ReadU32();
            Span<byte> be = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(be, sig);
            return Encoding.Latin1.GetString(be);
        }
        public int ReadVarInt()
        {
            int n = 0;
            for (int i = 0; i < 5; i++)
            {
                byte b = ReadU8();
                n = (n << 7) | (b & 0x7F);
                if ((b & 0x80) == 0) return n;
            }
            throw new InvalidDataException("Invalid Director varint.");
        }
    }
}

internal static class DirectorBitdDecoder
{
    public static byte[] Unpack8bpp(byte[] input, int width, int height, CancellationToken ct)
    {
        int stride = (width + 1) & ~1;
        byte[] output = new byte[checked(stride * height)];
        if (output.Length == input.Length)
        {
            Buffer.BlockCopy(input, 0, output, 0, output.Length);
            return output;
        }
        int src = 0;
        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            UnpackScanLine(input, ref src, output, y * stride, stride);
        }
        return output;
    }

    public static byte[] DecodeToRgba(
        byte[] input, int width, int height, int bpp, byte[]? paletteRgb, byte[]? alpha8bpp,
        ResourceLimits limits, CancellationToken ct)
    {
        int rgbaLen = Pixels(width, height, limits);
        int stride = ((width * bpp + 7) / 8 + 1) & ~1;
        byte[] output = new byte[checked(stride * height)];

        if (bpp > 8)
        {
            int channels = bpp / 8;
            Require(channels is 2 or 3 or 4, $"Unsupported BITD bit depth {bpp}.");
            byte[] scanLine = new byte[stride];
            int src = 0;
            for (int y = 0; y < height; y++)
            {
                if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
                Array.Clear(scanLine);
                UnpackScanLine(input, ref src, scanLine, 0, stride);
                int dst = y * stride;
                for (int i = 0; i < width; i++)
                {
                    for (int ch = width * (channels - 1); ch >= 0; ch -= width)
                        output[dst++] = scanLine[i + ch];
                }
            }
        }
        else if (output.Length == input.Length)
        {
            Buffer.BlockCopy(input, 0, output, 0, output.Length);
        }
        else
        {
            int src = 0;
            for (int y = 0; y < height; y++)
            {
                if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
                UnpackScanLine(input, ref src, output, y * stride, stride);
            }
        }

        byte[] rgba = new byte[rgbaLen];
        byte[] pal = paletteRgb ?? DirectorPalettes.SystemWindows;
        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            int row = y * stride;
            int dr = y * width * 4;
            switch (bpp)
            {
                case 1:
                    for (int x = 0; x < width; x++)
                    {
                        int bit = (output[row + (x >> 3)] >> (7 - (x & 7))) & 1;
                        byte v = bit == 0 ? (byte)255 : (byte)0;
                        rgba[dr] = v; rgba[dr + 1] = v; rgba[dr + 2] = v; rgba[dr + 3] = 255;
                        dr += 4;
                    }
                    break;
                case 2:
                    for (int x = 0; x < width; x++)
                    {
                        int idx = (output[row + (x >> 2)] >> (6 - ((x & 3) << 1))) & 3;
                        WritePal(pal, idx, rgba, dr);
                        dr += 4;
                    }
                    break;
                case 4:
                    for (int x = 0; x < width; x++)
                    {
                        int idx = (output[row + (x >> 1)] >> ((x & 1) == 0 ? 4 : 0)) & 0x0F;
                        WritePal(pal, idx, rgba, dr);
                        dr += 4;
                    }
                    break;
                case 8:
                    for (int x = 0; x < width; x++)
                    {
                        WritePal(pal, output[row + x], rgba, dr);
                        dr += 4;
                    }
                    break;
                case 16:
                    for (int x = 0; x < width; x++)
                    {
                        ushort v = BinaryPrimitives.ReadUInt16LittleEndian(output.AsSpan(row + x * 2, 2));
                        int r = (v >> 10) & 0x1F, g = (v >> 5) & 0x1F, b = v & 0x1F;
                        rgba[dr] = (byte)((r << 3) | (r >> 2));
                        rgba[dr + 1] = (byte)((g << 3) | (g >> 2));
                        rgba[dr + 2] = (byte)((b << 3) | (b >> 2));
                        rgba[dr + 3] = 255;
                        dr += 4;
                    }
                    break;
                case 24:
                    for (int x = 0; x < width; x++)
                    {
                        int sp = row + x * 3;
                        rgba[dr] = output[sp + 2];
                        rgba[dr + 1] = output[sp + 1];
                        rgba[dr + 2] = output[sp];
                        rgba[dr + 3] = 255;
                        dr += 4;
                    }
                    break;
                case 32:
                    for (int x = 0; x < width; x++)
                    {
                        int sp = row + x * 4;
                        rgba[dr] = output[sp + 2];
                        rgba[dr + 1] = output[sp + 1];
                        rgba[dr + 2] = output[sp];
                        rgba[dr + 3] = output[sp + 3];
                        dr += 4;
                    }
                    break;
                default:
                    throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported BITD bit depth {bpp}.");
            }
        }

        if (alpha8bpp is not null)
            ApplyAlpha(rgba, width, height, alpha8bpp);
        return rgba;
    }

    public static void ApplyAlpha(byte[] rgba, int width, int height, byte[] alpha8bpp)
    {
        int alphaStride = (width + 1) & ~1;
        for (int y = 0; y < height; y++)
        {
            int sr = y * alphaStride;
            int dr = y * width * 4 + 3;
            for (int x = 0; x < width; x++)
            {
                int idx = sr + x;
                if (idx < alpha8bpp.Length)
                    rgba[dr] = alpha8bpp[idx];
                dr += 4;
            }
        }
    }

    private static void WritePal(byte[] pal, int idx, byte[] rgba, int dst)
    {
        int p = idx * 3;
        if (p + 2 < pal.Length)
        {
            rgba[dst] = pal[p];
            rgba[dst + 1] = pal[p + 1];
            rgba[dst + 2] = pal[p + 2];
        }
        rgba[dst + 3] = 255;
    }

    private static void UnpackScanLine(byte[] input, ref int src, byte[] line, int dstPos, int stride)
    {
        int x = 0;
        while (x < stride)
        {
            if (src >= input.Length) break;
            int b = input[src++];
            int count = b > 0x7F ? (byte)-(sbyte)b : b;
            count++;
            Require(x + count <= stride, "BITD scanline RLE overflow.");
            if (b > 0x7F)
            {
                Require(src < input.Length, "Truncated BITD RLE stream.");
                byte val = input[src++];
                line.AsSpan(dstPos + x, count).Fill(val);
                x += count;
            }
            else
            {
                Require(src + count <= input.Length, "Truncated BITD literal run.");
                Buffer.BlockCopy(input, src, line, dstPos + x, count);
                src += count;
                x += count;
            }
        }
    }
}
