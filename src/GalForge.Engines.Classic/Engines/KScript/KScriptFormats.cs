// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// KScript KPC archive (MAGIC: 'SCRPACK1')
public sealed class KScriptKpcArchiveFormat()
    : ClassicArchive("archive.kscript.kpc", "KScript KPC", "KScript", ".kpc")
{
    private const int EntrySize = 0x20;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("SCRPACK1"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x10 || !Magic(s, "SCRPACK1"u8)) return false;
        int count = s.ReadInt32LE(8);
        uint indexSize = s.ReadUInt32LE(0xC);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        if (indexSize < (long)count * EntrySize || indexSize > l.MaxIndexBytes) return false;
        return 0x20L + indexSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        int indexSize = Size(s.ReadUInt32LE(0xC), c.Limits.MaxIndexBytes);
        Require(indexSize >= checked((long)count * EntrySize), "Invalid KPC index size.");
        byte[] index = Bytes(s, 0x20, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0; i < index.Length; i++) index[i] ^= 0x45;

        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int pos = i * EntrySize;
            string entryName = Wave7Batch1Helper.DecodeSjisOrLenient(index.AsSpan(pos, 0x18));
            Require(Wave7Batch1Helper.IsCleanName(entryName), "Invalid KPC entry name.");
            uint offset = U32(index, pos + 0x18);
            uint size = U32(index, pos + 0x1C);
            Bounds(offset, size, s.Length);
            items.Add(new Item(entryName, offset, size));
        }
        return items;
    }
}

// KScript KGP image (MAGIC: 'GRPH')
public sealed class KScriptKgpImageDecoder()
    : ClassicImage("image.kscript.kgp", "KScript KGP", "KScript", ".kgp")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("GRPH"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x1C + 24 || l.MaxProbeBytes < 0x1C || !Magic(s, "GRPH"u8)) return false;
        byte[] h = s.ReadBytesAt(0, 0x1C);
        byte key = (byte)(h[4] ^ h[5]);
        long dataOffset = 0x14;
        if (h[0xC] != 0)
        {
            int blk = I32(h, 0x10) / 0x10;
            if (blk < 0) return false;
            dataOffset += (long)blk * 0x18;
        }
        if (dataOffset < 0 || dataOffset + 24 > s.Length) return false;
        byte[] pngHead = s.ReadBytesAt(dataOffset, 24);
        for (int i = 0; i < pngHead.Length; i++) pngHead[i] ^= key;
        return Wave7Batch1Helper.IsValidPngHeader(pngHead, l);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, 0x1C, c.Limits.MaxMetadataBytes, c.CancellationToken);
        byte key = (byte)(h[4] ^ h[5]);
        long dataOffset = 0x14;
        int ox = 0, oy = 0;
        if (h[0xC] != 0)
        {
            int blk = I32(h, 0x10) / 0x10;
            Require(blk >= 0, "Invalid KGP offset table.");
            dataOffset += checked((long)blk * 0x18);
            ox = I32(h, 0x14);
            oy = I32(h, 0x18);
        }
        Bounds(dataOffset, 24, s.Length);
        byte[] data = Bytes(s, dataOffset, s.Length - dataOffset, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        for (int i = 0; i < data.Length; i++) data[i] ^= key;
        var (w, ht, rgba) = SkiaImageRgba.Decode(data, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, ht, rgba) { OffsetX = ox, OffsetY = oy }]));
    }
}

// KScript KSL grayscale image (MAGIC: 'KSLM')
public sealed class KScriptKslImageDecoder()
    : ClassicImage("image.kscript.ksl", "KScript KSL", "KScript", ".ksl")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("KSLM"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x14 || l.MaxProbeBytes < 0x14 || !Magic(s, "KSLM"u8)) return false;
        int dataLen = s.ReadInt32LE(8);
        uint w = s.ReadUInt32LE(0xC);
        uint h = s.ReadUInt32LE(0x10);
        if (w == 0 || h == 0 || w > (uint)l.MaxImageDimension || h > (uint)l.MaxImageDimension) return false;
        long pixels = (long)w * h;
        if (pixels * 4 > l.MaxDecodedImageBytes) return false;
        return dataLen >= pixels && 0x14L + dataLen <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, 0x14, c.Limits.MaxMetadataBytes, c.CancellationToken);
        byte key = (byte)(h[4] ^ h[5]);
        int dataLen = Size(I32(h, 8), c.Limits.MaxMemoryCacheBytes);
        int w = Size(U32(h, 0xC), c.Limits.MaxImageDimension);
        int ht = Size(U32(h, 0x10), c.Limits.MaxImageDimension);
        Pixels(w, ht, c.Limits);
        Require(dataLen >= checked((long)w * ht), "KSL payload smaller than image dimensions.");
        byte[] pixels = Bytes(s, 0x14, dataLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        for (int i = 0; i < pixels.Length; i++) pixels[i] ^= key;
        byte[] rgba = ClassicWave4Helper.Gray8ToRgba(pixels, w, ht, w);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, ht, rgba)]));
    }
}
