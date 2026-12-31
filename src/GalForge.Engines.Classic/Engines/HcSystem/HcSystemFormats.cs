// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// HCSystem

// HCSystem/ArcPAK.cs::PakOpener (PAK/HCSYSTEM, MAGIC)
public sealed class HcSystemPakArchiveFormat()
    : ClassicArchive("archive.hcsystem.pak", "hcsystem PACK Archive", "HCSystem", ".pak")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x4B434150u]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0xC + 0x2C || l.MaxProbeBytes < 0xC) return false;
        if (s.ReadUInt32LE(0) != 0x4B434150u) return false; // "PACK"
        int count = s.ReadInt32LE(4);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        if (s.ReadUInt8(8) != 0) return false;
        return CheckFirstOffset(s, count, 0x2C, l) || CheckFirstOffset(s, count, 0x4C, l);
    }

    private static bool CheckFirstOffset(IBinarySource s, int count, uint entrySize, ResourceLimits l)
    {
        long indexBytes = (long)entrySize * count;
        if (indexBytes > l.MaxIndexBytes) return false;
        long dataOffset = 0xCL + indexBytes;
        if (dataOffset > s.Length) return false;
        uint firstOffset = s.ReadUInt32LE(0xCL + entrySize - 4);
        return firstOffset == (uint)dataOffset;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        Require(s.ReadUInt8(8) == 0);
        bool isUnicode = false;
        uint entrySize = 0x2C;
        if (!CheckFirstOffset(s, count, entrySize, c.Limits))
        {
            entrySize = 0x4C;
            Require(CheckFirstOffset(s, count, entrySize, c.Limits), "Invalid hcsystem PACK index.");
            isUnicode = true;
        }
        byte[] table = Bytes(s, 0xC, Size((long)entrySize * count, c.Limits.MaxIndexBytes), c.Limits.MaxIndexBytes, c.CancellationToken);

        int nameLen = isUnicode ? 0x40 : 0x20;
        var items = new List<Item>(count);
        int pos = 0;
        for (int i = 0; i < count; i++, pos += (int)entrySize)
        {
            ReadOnlySpan<byte> nameSpan = table.AsSpan(pos, nameLen);
            string entryName = isUnicode
                ? Wave7Batch4Helper.ReadUtf16CString(nameSpan)
                : Wave7Batch4Helper.ReadCString(nameSpan);
            Require(Wave7Batch4Helper.IsCleanName(entryName), "Invalid hcsystem PACK entry name.");
            uint unpacked = U32(table, pos + nameLen);
            uint packed = U32(table, pos + nameLen + 4);
            long offset = U32(table, pos + nameLen + 8);
            bool isPacked = packed != 0;
            uint size = isPacked ? packed : unpacked;
            Bounds(offset, size, s.Length);
            Func<OperationContext, byte[]>? decode = isPacked
                ? ctx =>
                {
                    int outLen = Size(unpacked, ctx.Limits.MaxMemoryCacheBytes);
                    byte[] raw = Bytes(s, offset, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return Wave2.Lzss(raw, outLen, 0, 0xFEE, ctx.CancellationToken);
                }
                : null;
            items.Add(new Item(entryName, offset, size, unpacked, decode));
        }
        return items;
    }
}

// HCSystem/ImageOPF.cs::OpfFormat (OPF, IMAGE)
public sealed class HcSystemOpfImageDecoder()
    : ClassicImage("image.hcsystem.opf", "hcsystem OPF Image", "HCSystem", ".opf")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x2046504Fu]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x20) return false;
        if (s.ReadUInt32LE(0) != 0x2046504Fu) return false; // "OPF "
        uint w = s.ReadUInt32LE(4);
        uint h = s.ReadUInt32LE(8);
        int bpp = s.ReadInt32LE(0xC);
        int stride = s.ReadInt32LE(0x10);
        int dataOff = s.ReadInt32LE(0x14);
        int dataLen = s.ReadInt32LE(0x18);
        if (w == 0 || h == 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        if (bpp is not (24 or 32) || dataOff < 0x20 || dataLen < 0) return false;
        if (stride < (long)w * (bpp / 8) || dataLen < (long)stride * h) return false;
        return (long)w * h * 4 <= l.MaxDecodedImageBytes && (long)dataOff + dataLen <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = Size(s.ReadUInt32LE(4), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(8), c.Limits.MaxImageDimension);
        int bpp = s.ReadInt32LE(0xC);
        int stride = s.ReadInt32LE(0x10);
        int dataOff = s.ReadInt32LE(0x14);
        int dataLen = s.ReadInt32LE(0x18);
        Pixels(w, h, c.Limits);
        Require(bpp is 24 or 32 && dataOff >= 0x20 && stride >= w * (bpp / 8) && dataLen >= (long)stride * h,
            "Invalid OPF image parameters.");
        byte[] raw = Bytes(s, dataOff, dataLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba = Wave7Batch4Helper.PixelsToRgba(raw, w, h, bpp, stride, hasAlpha: bpp == 32, flipped: false);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
