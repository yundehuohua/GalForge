// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// GsPack/ImageGS.cs, ArcGsPack.cs (DatOpener, GswSysOpener)
using System.Globalization;

namespace GalForge.Engines.Classic;

// GsWin / GsPack DataPack5 / GsPack4/5 (ref ArcFormats/GsPack/ArcGsPack.cs)
public sealed class GsWinDataPack5ArchiveFormat()
    : ClassicArchive("archive.gswin.datapack5", "GsPack DataPack5", "GsWin / GsPack", ".pak", ".dat", ".pa_")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [U32("Data"u8, 0), U32("GsPa"u8, 0)]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        s.Length >= 0x48 &&
        (Magic(s, "DataPack5"u8) || Magic(s, "GsPack5"u8) || Magic(s, "GsPack4"u8)) &&
        s.ReadUInt32LE(0x34) <= 0xFFFFFF &&
        s.ReadUInt32LE(0x3C) is > 0 and var count && count <= limits.MaxEntryCount &&
        checked(s.ReadUInt32LE(0x44) + s.ReadUInt32LE(0x34)) <= s.Length;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int verMajor = s.ReadUInt16LE(0x32);
        long indexSize = s.ReadUInt32LE(0x34);
        uint enc = s.ReadUInt32LE(0x38);
        int count = Size(s.ReadUInt32LE(0x3C), c.Limits.MaxEntryCount);
        long dataOff = s.ReadUInt32LE(0x40);
        long indexOff = s.ReadUInt32LE(0x44);
        int stride = verMajor < 5 ? 0x48 : 0x68;
        int unpackedSize = Size((long)count * stride, c.Limits.MaxIndexBytes);
        byte[] index;
        if (indexSize != 0)
        {
            byte[] packed = Bytes(s, indexOff, indexSize, c.Limits.MaxIndexBytes);
            if ((enc & 1) != 0)
                for (int i = 0; i < packed.Length; i++) packed[i] ^= (byte)i;
            index = Wave2.Lzss(packed, unpackedSize);
        }
        else
        {
            index = Bytes(s, indexOff, unpackedSize, c.Limits.MaxIndexBytes);
        }
        bool encData = (enc & 2) != 0;
        for (int i = 0, p = 0; i < count; i++, p += stride)
        {
            string entryName = Name(index.AsSpan(p, 0x40));
            if (entryName.Length == 0) continue;
            long off = checked(dataOff + U32(index, p + 0x40));
            long size = U32(index, p + 0x44);
            Bounds(off, size, s.Length);
            if (!encData && !entryName.Contains('.') && size >= 4)
                entryName += Wave2.DetectExt(s.ReadBytesAt(off, (int)Math.Min(12, size)));
            yield return encData
                ? new(entryName, off, size, size, ctx =>
                {
                    byte[] data = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes);
                    uint key = 0;
                    foreach (char ch in entryName)
                        key = unchecked(key * 37u + (uint)(ch | 0x20));
                    for (int j = 0; j + 4 <= data.Length; j += 4)
                        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(j), U32(data, j) ^ key);
                    return data;
                })
                : new(entryName, off, size);
        }
    }
}

// GsPack / GsWin archives
public sealed class GsWinSymbolDatArchiveFormat()
    : ClassicArchive("archive.gswin.gsdata", "GsPack GsSYMBOL5", "GsWin / GsPack", ".dat")
{
    private const int HeaderMinSize = 0xD0;
    private const int EntryStride = 0x18;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("GsSYMBOL5BINDATA"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < HeaderMinSize || s.Length < HeaderMinSize) return false;
        if (!Magic(s, "GsSYMBOL5BINDATA"u8)) return false;
        uint headerSize = s.ReadUInt32LE(0xA4);
        if (headerSize < HeaderMinSize) return false;
        int count = s.ReadInt32LE(0xA8);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexOffset = s.ReadUInt32LE(0xB8);
        long indexSize = s.ReadUInt32LE(0xBC);
        long unpackedIndexSize = s.ReadUInt32LE(0xC4);
        long dataOffset = s.ReadUInt32LE(0xC8);
        if (checked((long)count * EntryStride) != unpackedIndexSize) return false;
        if (indexSize <= 0 || indexSize > l.MaxIndexBytes || unpackedIndexSize > l.MaxIndexBytes) return false;
        return indexOffset >= HeaderMinSize && checked(indexOffset + indexSize) <= s.Length && dataOffset <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0xA8), c.Limits.MaxEntryCount);
        long indexOffset = s.ReadUInt32LE(0xB8);
        long indexSize = s.ReadUInt32LE(0xBC);
        uint cryptKey = s.ReadUInt32LE(0xC0);
        int unpackedIndexSize = Size(s.ReadUInt32LE(0xC4), c.Limits.MaxIndexBytes);
        long dataOffset = s.ReadUInt32LE(0xC8);
        Require(checked((long)count * EntryStride) == unpackedIndexSize, "Invalid GsSYMBOL5 index size.");

        byte[] packedIndex = Bytes(s, indexOffset, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        if (cryptKey != 0)
        {
            for (int i = 0; i < packedIndex.Length; i++)
                packedIndex[i] ^= (byte)(i & cryptKey);
        }

        byte[] index = Wave2.Lzss(packedIndex, unpackedIndexSize, cancellationToken: c.CancellationToken);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * EntryStride;
            long off = checked(dataOffset + U32(index, p));
            long size = U32(index, p + 4);
            long unpacked = U32(index, p + 8);
            Bounds(off, size, s.Length);

            string entryName = i.ToString("D5", CultureInfo.InvariantCulture);
            if (size == 0)
            {
                yield return new Item(entryName, off, 0, 0, static _ => []);
            }
            else
            {
                long capOffset = off;
                long capSize = size;
                long capUnpacked = unpacked;
                yield return new Item(entryName, capOffset, capSize, capUnpacked, ctx =>
                {
                    int outLen = Size(capUnpacked, ctx.Limits.MaxExtractionBytes);
                    Size(checked(capSize + outLen), ctx.Limits.MaxMemoryCacheBytes);
                    byte[] raw = Bytes(s, capOffset, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return Wave2.Lzss(raw, outLen, cancellationToken: ctx.CancellationToken);
                });
            }
        }
    }
}

public sealed class GswSysArchiveFormat()
    : ClassicArchive("archive.gswin.gswsys", "GswSys PACK 2.0", "GsWin / GsPack", ".pak")
{
    private const int HeaderSize = 0x1C;
    private const int EntryStride = 0x28;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("GswSys PACK 2.0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < HeaderSize || s.Length < HeaderSize) return false;
        if (!Magic(s, "GswSys PACK 2.0"u8)) return false;
        int indexSize = s.ReadInt32LE(0x10);
        int count = s.ReadInt32LE(0x14);
        long dataOffset = s.ReadUInt32LE(0x18);
        if (count <= 0 || count > l.MaxEntryCount || indexSize <= 0 || indexSize > l.MaxIndexBytes) return false;
        if (checked((long)count * EntryStride) > l.MaxIndexBytes) return false;
        return checked((long)HeaderSize + indexSize) <= s.Length && dataOffset <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int indexSize = Size(s.ReadInt32LE(0x10), c.Limits.MaxIndexBytes);
        int count = Size(s.ReadInt32LE(0x14), c.Limits.MaxEntryCount);
        long dataOffset = s.ReadUInt32LE(0x18);
        int unpackedIndexSize = Size(checked((long)count * EntryStride), c.Limits.MaxIndexBytes);

        byte[] packedIndex = Bytes(s, HeaderSize, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0; i < packedIndex.Length; i++)
            packedIndex[i] ^= (byte)i;

        byte[] index = Wave2.Lzss(packedIndex, unpackedIndexSize, cancellationToken: c.CancellationToken);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * EntryStride;
            string entryName = NameLenient(index.AsSpan(p, 0x20));
            Require(Wave2.IsCleanName(entryName), "Invalid GswSys entry name.");
            long off = checked(dataOffset + U32(index, p + 0x20));
            long size = U32(index, p + 0x24);
            Bounds(off, size, s.Length);
            yield return new Item(entryName, off, size);
        }
    }
}

public sealed class GsPackImageDecoder() : ClassicImage("image.gspack.gs", "GsPack Image", "GsWin", ".gsp", ".pic", ".gs")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x20 || s.Length < 0x28) return false;
        if (s.ReadUInt32LE(0) == 0x00040000u)
        {
            uint packed = s.ReadUInt32LE(4), hdr = s.ReadUInt32LE(12);
            int w = (int)s.ReadUInt32LE(20), h = (int)s.ReadUInt32LE(24), bpp = s.ReadInt32LE(28);
            return hdr >= 0x20 && hdr < s.Length && (long)packed + hdr <= s.Length && w > 0 && h > 0 && bpp is 8 or 16 or 24 or 32;
        }
        // GsWin 2.0 headerless format: require matching extension.
        if (!Extension(name)) return false;
        uint p = s.ReadUInt32LE(0), gw = s.ReadUInt32LE(0x10), gh = s.ReadUInt32LE(0x14);
        int gbpp = s.ReadInt32LE(0x18);
        if (gw is 0 or > 0x4000 || gh is 0 or > 0x4000 || gbpp is not (8 or 24 or 32)) return false;
        long rawLen = (long)gw * gh * (gbpp / 8) + (gbpp == 8 ? 0x400 : 0);
        long rem = s.Length - 0x28;
        return p == 0 ? rem == rawLen : p <= rem;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        if (s.ReadUInt32LE(0) == 0x00040000u)
        {
            uint packedLen = s.ReadUInt32LE(4), hdrSize = s.ReadUInt32LE(12);
            int w = (int)s.ReadUInt32LE(20), h = (int)s.ReadUInt32LE(24), bpp = s.ReadInt32LE(28);
            int extra = hdrSize >= 0x2C ? s.ReadInt32LE(32) : 0;
            int ox = hdrSize >= 0x2C ? s.ReadInt32LE(36) : 0;
            int oy = hdrSize >= 0x2C ? s.ReadInt32LE(40) : 0;
            Pixels(w, h, c.Limits);
            int expected = checked(w * h * ((bpp + 7) / 8) + (bpp == 8 ? 0x400 : 0));
            byte[] packed = Bytes(s, hdrSize, Size(packedLen, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            byte[] raw = ClassicWave4Helper.UnpackLzss(packed, expected, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
            byte[] rgba = DecodeRaw(raw, w, h, bpp, bpp == 32 && extra != 0);
            return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba) { OffsetX = ox, OffsetY = oy }]));
        }

        uint p = s.ReadUInt32LE(0);
        int gw = (int)s.ReadUInt32LE(0x10), gh = (int)s.ReadUInt32LE(0x14), gbpp = s.ReadInt32LE(0x18);
        Pixels(gw, gh, c.Limits);
        int gExp = checked(gw * gh * (gbpp / 8) + (gbpp == 8 ? 0x400 : 0));
        byte[] gRaw = p == 0
            ? Bytes(s, 0x28, gExp, c.Limits.MaxDecodedImageBytes, c.CancellationToken)
            : ClassicWave4Helper.UnpackLzss(Bytes(s, 0x28, Size(p, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken), gExp, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(gw, gh, DecodeRaw(gRaw, gw, gh, gbpp, checkAlpha: true))]));
    }

    private static byte[] DecodeRaw(byte[] raw, int w, int h, int bpp, bool checkAlpha)
    {
        if (bpp == 8)
            return ClassicWave4Helper.Indexed8ToRgba(raw.AsSpan(0x400), raw.AsSpan(0, 0x400), w, h, w);
        if (bpp == 16)
        {
            byte[] rgba = new byte[checked(w * h * 4)];
            for (int i = 0; i < w * h; i++)
            {
                ushort v = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(i * 2, 2));
                rgba[i * 4] = (byte)(((v >> 11) & 0x1F) * 255 / 31);
                rgba[i * 4 + 1] = (byte)(((v >> 5) & 0x3F) * 255 / 63);
                rgba[i * 4 + 2] = (byte)((v & 0x1F) * 255 / 31);
                rgba[i * 4 + 3] = 255;
            }
            return rgba;
        }
        if (bpp == 24)
            return ClassicWave4Helper.Bgr24ToRgba(raw, w, h, w * 3);
        bool hasAlpha = false;
        if (checkAlpha)
            for (int i = 3; i < raw.Length; i += 4) if (raw[i] != 0) { hasAlpha = true; break; }
        return ClassicWave4Helper.BgraToRgba(raw, w, h, w * 4, opaque: !hasAlpha);
    }
}
