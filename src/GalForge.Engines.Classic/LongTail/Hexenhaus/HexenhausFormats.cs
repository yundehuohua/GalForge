// Format references (MIT): GARbro-Mod ArcFormats/Hexenhaus/ArcARCC.cs, ArcODIO.cs & ArcWAG.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class HexenhausArccArchive()
    : LongTailArchive("Hexenhaus", "ARCC", ".arc")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("ARCC"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x3C || l.MaxProbeBytes < 0x3C || !Magic(s, "ARCC"u8)) return false;
        int count = s.ReadInt32LE(0x14);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        return Magic(s, "NAME"u8, 0x2A) && Magic(s, "NIDX"u8, 0x38);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0x14), c.Limits.MaxEntryCount);
        long pos = 0x2A;
        Bounds(pos, 0x12, s.Length);
        Require(Magic(s, "NAME"u8, pos), "Missing Hexenhaus NAME marker.");
        long addrOffset = Wave2.I64At(s, pos + 4);
        pos += 0x0E;
        Require(Magic(s, "NIDX"u8, pos), "Missing Hexenhaus NIDX marker.");
        pos += 4 + Size((long)count * 8L, c.Limits.MaxIndexBytes);
        Bounds(pos, 4, s.Length);
        Require(Magic(s, "EIDX"u8, pos), "Missing Hexenhaus EIDX marker.");
        pos += 4 + Size((long)count * 8L, c.Limits.MaxIndexBytes);
        Bounds(pos, 4, s.Length);
        Require(Magic(s, "CINF"u8, pos), "Missing Hexenhaus CINF marker.");
        pos += 4;

        var names = new string[count];
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(pos, 12, s.Length);
            pos += 6;
            int nameLen = s.ReadUInt16LE(pos);
            Bounds(pos + 4, nameLen, s.Length);
            byte[] buf = Bytes(s, pos + 4, nameLen, 4096);
            for (int j = 0; j < buf.Length; j++) buf[j] ^= 0x69;
            names[i] = Sjis.GetString(buf);
            Require(!string.IsNullOrWhiteSpace(names[i]) && !names[i].Any(char.IsControl), "Invalid Hexenhaus ARCC entry name.");
            pos += 6 + nameLen;
        }

        Bounds(addrOffset, 4L + Size((long)count * 12L, c.Limits.MaxIndexBytes), s.Length);
        Require(Magic(s, "ADDR"u8, addrOffset), "Missing Hexenhaus ADDR marker.");
        long addrPos = addrOffset + 4;
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            long entryOff = Wave2.I64At(s, addrPos + 2);
            addrPos += 12;
            if (entryOff >= 0 && entryOff + 0x22 <= s.Length && Magic(s, "FILE"u8, entryOff))
            {
                uint size = s.ReadUInt32LE(entryOff + 0x18);
                if (size == 0) continue;
                long dataOff = entryOff + 0x22;
                Bounds(dataOff, size, s.Length);
                items.Add(new Item(names[i], dataOff, size));
            }
        }
        Require(items.Count > 0, "Empty Hexenhaus ARCC archive.");
        return items;
    }
}

internal sealed class HexenhausOdioArchive()
    : LongTailArchive("Hexenhaus", "ODIO", ".bin")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("ODIO"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x18 || l.MaxProbeBytes < 0x16 || !Magic(s, "ODIO"u8)) return false;
        if (s.ReadUInt32LE(4) != 0 || s.ReadUInt32LE(0x0A) != 0xCCAE01FFu) return false;
        uint firstOff = s.ReadUInt32LE(0x12);
        if (firstOff < 0x18 || firstOff > s.Length || (firstOff - 0x12) % 6 != 0) return false;
        int count = (int)((firstOff - 0x12) / 6);
        return count > 0 && count <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint firstOff = s.ReadUInt32LE(0x12);
        Require(firstOff >= 0x18 && (firstOff - 0x12) % 6 == 0, "Invalid Hexenhaus ODIO index.");
        int count = Size((firstOff - 0x12) / 6, c.Limits.MaxEntryCount);
        string stem = Path.GetFileNameWithoutExtension(Wave7Batch1Helper.BaseFileName(name));
        var items = new List<Item>(count);

        long nextOffset = firstOff;
        long idxPos = 0x12;
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            long entryOff = nextOffset;
            idxPos += 6;
            nextOffset = i + 1 == count ? s.Length : s.ReadUInt32LE(idxPos);
            Require(nextOffset >= entryOff, "Invalid Hexenhaus ODIO entry size.");
            long size = nextOffset - entryOff;
            Bounds(entryOff, size, s.Length);
            string entryName = $"{stem}#{i:D4}.ogg";
            if (size >= 0x2C && Magic(s, "ONCE"u8, entryOff))
            {
                long capOff = entryOff + 0x2C;
                long capSize = size - 0x2C;
                items.Add(new Item(entryName, capOff, capSize, capSize, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] data = Bytes(s, capOff, capSize, max, ctx.CancellationToken);
                    for (int j = 0; j < data.Length; j++)
                    {
                        if ((j & 0xFFFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                        data[j] = Wave2.RotR8(data[j], 4);
                    }
                    return data;
                }));
            }
            else
            {
                items.Add(new Item(entryName, entryOff, size));
            }
        }
        return items;
    }
}

internal sealed class HexenhausWagArchive()
    : LongTailArchive("Hexenhaus", "WAG", ".wag")
{
    private static uint ReadRotU32(IBinarySource s, long pos)
    {
        Span<byte> buf = stackalloc byte[4];
        s.ReadExactlyAt(pos, buf);
        for (int i = 0; i < 4; i++) buf[i] = Wave2.RotR8(buf[i], 4);
        return BinaryPrimitives.ReadUInt32LittleEndian(buf);
    }

    private static int ReadRotI32(IBinarySource s, long pos) => unchecked((int)ReadRotU32(s, pos));

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("IAF_"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x4E || l.MaxProbeBytes < 10 || !Magic(s, "IAF_"u8)) return false;
        int count = s.ReadInt32LE(6);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long tableBytes = (long)count * 4L;
        return tableBytes <= l.MaxIndexBytes && 0x4AL + tableBytes <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(6), c.Limits.MaxEntryCount);
        Bounds(0x4A, Size((long)count * 4L, c.Limits.MaxIndexBytes), s.Length);
        uint[] offsets = new uint[count];
        for (int i = 0; i < count; i++)
            offsets[i] = ReadRotU32(s, 0x4AL + i * 4L);

        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            long pos = offsets[i];
            if (pos + 10 > s.Length) continue;
            if (ReadRotU32(s, pos) != 0x41544144u) continue; // "DATA"
            int sectionCount = ReadRotI32(s, pos + 4);
            Require(sectionCount is >= 0 and <= 1024, "Invalid Hexenhaus WAG section count.");
            pos += 10;

            long entryOffset = 0;
            long entrySize = 0;
            string? entryName = null;
            for (int sec = 0; sec < sectionCount; sec++)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                Bounds(pos, 8, s.Length);
                uint sig = ReadRotU32(s, pos);
                if (sig == 0x44474D49u) // "IMGD"
                {
                    entryOffset = pos;
                    uint imgdSize = ReadRotU32(s, pos + 4);
                    entrySize = checked((long)imgdSize + 0x10L);
                    Bounds(entryOffset, entrySize, s.Length);
                    pos = checked(pos + 8L + imgdSize + 2L);
                }
                else if (sig == 0x454E4E46u) // "FNNE"
                {
                    int nameLen = ReadRotI32(s, pos + 4) - 2;
                    Require(nameLen is > 0 and <= 4096, "Invalid Hexenhaus WAG name length.");
                    pos += 10;
                    Bounds(pos, nameLen + 2L, s.Length);
                    byte[] nameBytes = Bytes(s, pos, nameLen, 4096);
                    for (int j = 0; j < nameBytes.Length; j++) nameBytes[j] = Wave2.RotR8(nameBytes[j], 4);
                    entryName = Sjis.GetString(nameBytes);
                    pos += nameLen + 2;
                }
                else
                {
                    uint secSize = ReadRotU32(s, pos + 4);
                    pos = checked(pos + 8L + secSize + 2L);
                }
            }

            if (entrySize > 0 && !string.IsNullOrWhiteSpace(entryName) && !entryName.Any(char.IsControl))
            {
                Bounds(entryOffset, entrySize, s.Length);
                items.Add(new Item(entryName, entryOffset, entrySize, entrySize, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] data = Bytes(s, entryOffset, entrySize, max, ctx.CancellationToken);
                    for (int j = 0; j < data.Length; j++)
                    {
                        if ((j & 0xFFFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                        data[j] = Wave2.RotR8(data[j], 4);
                    }
                    return data;
                }));
            }
        }
        Require(items.Count > 0, "Empty Hexenhaus WAG archive.");
        return items;
    }
}

internal sealed class HexenhausImgdImage()
    : ClassicImage("image.hexenhaus.imgd", "Hexenhaus IMGD", "Hexenhaus", ".imgd", ".png")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("IMGD"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x28 || l.MaxProbeBytes < 0x28 || !Magic(s, "IMGD"u8)) return false;
        return Wave7Batch1Helper.IsValidPngHeader(s.ReadBytesAt(0x10, 24), l);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] png = Bytes(s, 0x10, s.Length - 0x10, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var (width, height, rgba) = SkiaImageRgba.Decode(png, c.Limits, c.CancellationToken);
        int ox = 0, oy = 0;
        if (s.Length >= 0x1E && Magic(s, "CNTR"u8, s.Length - 14))
        {
            ox = s.ReadInt32LE(s.Length - 10);
            oy = s.ReadInt32LE(s.Length - 6);
        }
        return ValueTask.FromResult(new DecodedImageSet(
            [new DecodedImage(width, height, rgba) { OffsetX = ox, OffsetY = oy }]));
    }
}
