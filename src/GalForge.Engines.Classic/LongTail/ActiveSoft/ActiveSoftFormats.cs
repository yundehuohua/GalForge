// Format references (MIT): GARbro-Mod ArcFormats/ActiveSoft/ArcADPACK.cs & ImageEDT.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class ActiveSoftAdpackArchive()
    : ClassicArchive("archive.activesoft.adpack", "A98SYS ADPACK", "ActiveSoft", ".pak")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 0x22) || Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l))
            return false;
        // Mutually exclusive with ActiveSoftAdpack32ArchiveFormat ("ADPACK32").
        if (Magic(s, "ADPACK32"u8)) return false;
        return TryReadIndex(s, l, CancellationToken.None, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadIndex(s, c.Limits, c.CancellationToken, out var items),
            "Invalid A98SYS ADPACK archive.");
        return items;
    }

    private static bool TryReadIndex(IBinarySource s, ResourceLimits limits, CancellationToken ct, out List<Item> items)
    {
        items = [];
        int rawCount = s.ReadInt16LE(0);
        if (rawCount <= 1) return false;
        if (rawCount == 0x4000)
            return TryReadVoiceIndex(s, limits, ct, out items);

        long indexSize = (long)rawCount * 0x10L;
        if (indexSize > limits.MaxIndexBytes || 2L + indexSize > s.Length)
            return false;
        int count = rawCount - 1;
        if (count > limits.MaxEntryCount) return false;

        byte[] table = Bytes(s, 2, indexSize, limits.MaxIndexBytes, ct);
        var list = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            int p = i * 0x10;
            if (!TryReadShortName(table.AsSpan(p, 12), out string entryName)) return false;
            long off = U32(table, p + 12);
            long nextOff = U32(table, p + 0x10 + 12);
            if (off < indexSize || nextOff < off || nextOff > s.Length) return false;
            list.Add(new Item(entryName, off, nextOff - off, nextOff - off));
        }
        if (list.Count == 0) return false;
        items = list;
        return true;
    }

    private static bool TryReadVoiceIndex(IBinarySource s, ResourceLimits limits, CancellationToken ct, out List<Item> items)
    {
        items = [];
        int count = s.ReadInt16LE(2);
        if (count <= 0 || count > limits.MaxEntryCount) return false;
        long offsetTableBytes = (long)count * 8L;
        if (offsetTableBytes > limits.MaxIndexBytes || 4L + offsetTableBytes > s.Length) return false;

        byte[] offTable = Bytes(s, 4, offsetTableBytes, limits.MaxIndexBytes, ct);
        var offsets = new List<long>(count);
        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            long off = U32(offTable, i * 8 + 4);
            if (off == s.Length && i + 1 == count) break;
            if (off > s.Length) return false;
            offsets.Add(off);
        }
        if (offsets.Count == 0) return false;

        long nameTableStart = 4L + offsetTableBytes;
        long nameTableBytes = (long)offsets.Count * 0x10L;
        if (offsetTableBytes + nameTableBytes > limits.MaxIndexBytes || nameTableStart + nameTableBytes > s.Length)
            return false;

        byte[] nameTable = Bytes(s, nameTableStart, nameTableBytes, limits.MaxIndexBytes, ct);
        var list = new List<Item>(offsets.Count);
        for (int i = 0; i < offsets.Count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            int p = i * 0x10;
            if (!TryReadShortName(nameTable.AsSpan(p, 12), out string entryName)) return false;
            long size = U32(nameTable, p + 12);
            long off = offsets[i];
            if (off < nameTableStart + nameTableBytes || off + size > s.Length) return false;
            list.Add(new Item(entryName, off, size, size));
        }
        items = list;
        return list.Count > 0;
    }

    private static bool TryReadShortName(ReadOnlySpan<byte> field12, out string result)
    {
        result = string.Empty;
        ReadOnlySpan<byte> stemSpan = field12[..8];
        int stemEnd = stemSpan.IndexOf((byte)0);
        if (stemEnd >= 0) stemSpan = stemSpan[..stemEnd];
        if (stemSpan.IsEmpty) return false;
        ReadOnlySpan<byte> extSpan = field12.Slice(8, 4);
        int extEnd = extSpan.IndexOf((byte)0);
        if (extEnd >= 0) extSpan = extSpan[..extEnd];

        string stem;
        string ext;
        try
        {
            stem = Sjis.GetString(stemSpan).TrimEnd();
            ext = extSpan.IsEmpty ? string.Empty : Sjis.GetString(extSpan).TrimEnd();
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
        if (stem.Length == 0) return false;
        string raw = ext.Length == 0 ? stem : $"{stem}.{ext}";
        return Wave6Batch4Helper.TryNormalizeRelativePath(raw, out result);
    }
}

file sealed class ActiveSoftBitReader(ReadOnlyMemory<byte> data)
{
    private readonly ReadOnlyMemory<byte> _data = data;
    private int _pos;
    private int _bits = 1;

    internal int ReadBytes(Span<byte> dst)
    {
        int avail = Math.Min(dst.Length, _data.Length - _pos);
        if (avail <= 0) return 0;
        _data.Span.Slice(_pos, avail).CopyTo(dst);
        _pos += avail;
        return avail;
    }

    internal int NextBit()
    {
        if (_bits == 1)
        {
            Require(_pos < _data.Length, "Unexpected end of ActiveSoft bitstream.");
            _bits = _data.Span[_pos++] | 0x100;
        }
        int bit = _bits & 1;
        _bits >>= 1;
        return bit;
    }

    internal int ReadBits(int initial, int count)
    {
        int value = initial;
        for (int i = 0; i < count; i++)
            value = (value << 1) | NextBit();
        return value;
    }

    internal int CountBits()
    {
        int bit = 1;
        int count = 0;
        while (count < 0x20 && bit == 1)
        {
            count++;
            bit = NextBit();
        }
        count--;
        return count != 0 ? ReadBits(1, count) : 1;
    }
}

internal sealed class ActiveSoftEdtImage()
    : ClassicImage("image.activesoft.edt", "ActiveSoft EDT Image", "ActiveSoft", ".edt")
{
    private static ReadOnlySpan<byte> EdtMagic => [0x2E, 0x54, 0x52, 0x55, 0x45, 0x8D, 0x5D, 0x8C, 0xCB, 0x00]; // ".TRUE圧縮\0"

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(EdtMagic);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x25 || l.MaxProbeBytes < 0x22 || !Magic(s, EdtMagic)) return false;
        int w = s.ReadUInt16LE(0x0E);
        int h = s.ReadUInt16LE(0x10);
        long compSize = s.ReadUInt32LE(0x1A);
        long extraSize = s.ReadUInt32LE(0x1E);
        if (w <= 0 || h <= 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        if ((long)w * h * 4 > l.MaxDecodedImageBytes) return false;
        if (extraSize == 0 || extraSize % 3 != 0) return false;
        return 0x22L + compSize + extraSize <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = s.ReadUInt16LE(0x0E);
        int h = s.ReadUInt16LE(0x10);
        long compSize = s.ReadUInt32LE(0x1A);
        long extraSize = s.ReadUInt32LE(0x1E);
        Pixels(w, h, c.Limits);
        Require(extraSize > 0 && extraSize % 3 == 0, "Invalid EDT extra stream size.");
        Bounds(0x22, checked(compSize + extraSize), s.Length);

        byte[] packedBuf = Bytes(s, 0x22, compSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] extraBuf = Bytes(s, 0x22 + compSize, extraSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var packed = new ActiveSoftBitReader(packedBuf);
        var extra = new ActiveSoftBitReader(extraBuf);

        int stride = checked(w * 3);
        int[] shiftTable = new int[32];
        int tableIdx = 0;
        for (int rowOff = stride * -4; rowOff != 0; rowOff += stride)
        {
            int shift = rowOff - 9;
            for (int j = 0; j < 7; j++)
            {
                shiftTable[tableIdx++] = shift;
                shift += 3;
            }
        }
        for (int off = -12; off != 0; off += 3)
            shiftTable[tableIdx++] = off;

        byte[] bgr = new byte[Size(checked((long)stride * h), c.Limits.MaxMemoryCacheBytes)];
        Require(extra.ReadBytes(bgr.AsSpan(0, 3)) == 3, "Truncated EDT initial pixel.");
        int dst = 3;
        while (dst < bgr.Length)
        {
            if ((dst & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            if (packed.NextBit() == 1)
            {
                if (packed.NextBit() == 0)
                {
                    int offset = shiftTable[packed.ReadBits(0, 5)];
                    if (dst < -offset) break;
                    int count = Math.Min(packed.CountBits() * 3, bgr.Length - dst);
                    Wave7Batch1Helper.CopyOverlapped(bgr, dst + offset, dst, count);
                    dst += count;
                }
                else
                {
                    int offset = -3;
                    if (packed.NextBit() == 1)
                    {
                        int sel = (0x11191718 >> (packed.ReadBits(0, 2) << 3)) & 0xFF;
                        offset = shiftTable[sel];
                        if (dst < -offset) break;
                    }
                    for (int i = 0; i < 3 && dst < bgr.Length; i++)
                    {
                        int b = bgr[dst + offset];
                        if (b < 2) b = 2;
                        else if (b > 0xFD) b = 0xFD;
                        if (packed.NextBit() == 1)
                        {
                            int delta = 1 + packed.NextBit();
                            b = packed.NextBit() == 0 ? b - delta : b + delta;
                        }
                        bgr[dst++] = (byte)b;
                    }
                }
            }
            else
            {
                int need = Math.Min(3, bgr.Length - dst);
                Require(extra.ReadBytes(bgr.AsSpan(dst, need)) == need, "Truncated EDT literal pixel.");
                dst += need;
            }
        }
        byte[] rgba = Wave6Batch4Helper.Bgr24ToRgba(bgr, w, h);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

internal sealed class ActiveSoftEd8Image()
    : ClassicImage("image.activesoft.ed8", "ActiveSoft ED8 Image", "ActiveSoft", ".ed8", ".sal")
{
    private static ReadOnlySpan<byte> Ed8Magic => [0x2E, 0x38, 0x42, 0x69, 0x74, 0x8D, 0x5D, 0x8C, 0xCB, 0x00]; // ".8Bit圧縮\0"

    private static readonly sbyte[] ShiftTable =
    [
        -0x10, 0x01, -0x20, -0x0F, 0x11, 0x02, -0x1F, 0x21,
        -0x1E, -0x0E, 0x12, 0x22, 0x03, -0x0D
    ];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(Ed8Magic);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x1D || l.MaxProbeBytes < 0x1A || !Magic(s, Ed8Magic)) return false;
        int w = s.ReadUInt16LE(0x0E);
        int h = s.ReadUInt16LE(0x10);
        int palSize = s.ReadInt32LE(0x12);
        if (w <= 0 || h <= 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        if ((long)w * h * 4 > l.MaxDecodedImageBytes) return false;
        return palSize is > 0 and <= 0x100 && 0x1AL + palSize * 3L < s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = s.ReadUInt16LE(0x0E);
        int h = s.ReadUInt16LE(0x10);
        int palSize = s.ReadInt32LE(0x12);
        Require(palSize is > 0 and <= 0x100, "Invalid ED8 palette size.");
        int rgbaLen = Pixels(w, h, c.Limits);

        byte[] pal = Bytes(s, 0x1A, checked(palSize * 3L), 256 * 3);
        long streamOff = 0x1AL + palSize * 3L;
        byte[] streamData = Bytes(s, streamOff, s.Length - streamOff, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var bits = new ActiveSoftBitReader(streamData);

        byte[] indices = new byte[Size(checked((long)w * h), c.Limits.MaxMemoryCacheBytes)];
        int dst = 0;
        while (dst < indices.Length)
        {
            if ((dst & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            indices[dst++] = (byte)bits.ReadBits(0, 8);
            if (dst == indices.Length) break;
            if (bits.NextBit() == 1) continue;
            int prevCode = -1;
            while (dst < indices.Length)
            {
                int code = 0;
                if (bits.NextBit() == 1)
                {
                    if (bits.NextBit() == 1)
                        code = bits.NextBit() + 1;
                    code = (code << 1) + bits.NextBit() + 1;
                }
                code = (code << 1) + bits.NextBit();
                if (code == prevCode) break;
                prevCode = code;
                int count = bits.CountBits();
                if (prevCode >= 2) count++;
                Require(prevCode < ShiftTable.Length && dst + count <= indices.Length, "Invalid ED8 match.");
                int shift = ShiftTable[prevCode];
                int offset = (shift >> 4) - (shift & 0xF) * w;
                Wave7Batch1Helper.CopyOverlapped(indices, dst + offset, dst, count);
                dst += count;
            }
        }

        byte[] rgba = new byte[rgbaLen];
        for (int i = 0; i < indices.Length; i++)
        {
            int p = indices[i] * 3;
            Require(p + 2 < pal.Length, "ED8 palette index out of range.");
            int d = i * 4;
            rgba[d] = pal[p + 2];
            rgba[d + 1] = pal[p + 1];
            rgba[d + 2] = pal[p];
            rgba[d + 3] = 255;
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
