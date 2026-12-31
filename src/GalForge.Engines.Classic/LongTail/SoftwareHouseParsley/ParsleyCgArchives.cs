// Format references (MIT): GARbro-Mod ArcFormats/SoftwareHouseParsley/ArcCG.cs, ArcCG2.cs, ArcCG3.cs, ArcUCG.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class ParsleyYanepackArchive()
    : ClassicArchive("archive.parsley.yanepack", "YaneSDK yanepack", "SoftwareHouseParsley", "", ".dat")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x34 || l.MaxProbeBytes < 0x30) return false;
        if (Magic(s, "yane"u8))
        {
            if (!Magic(s, "yanepack"u8)) return false;
        }
        else if (!Extension(name) || !LongTailProbe.Possible(s, l, 0x34) ||
                 Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l))
        {
            return false;
        }
        int count = s.ReadInt32LE(8);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * 0x28L;
        if (indexBytes > l.MaxIndexBytes || 12L + indexBytes > s.Length) return false;
        if (s.ReadInt32LE(0x2C) != 12 + indexBytes) return false;
        return TryReadEntries(s, count, l, CancellationToken.None, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        Require(TryReadEntries(s, count, c.Limits, c.CancellationToken, out var items),
            "Invalid YaneSDK yanepack archive.");
        return items;
    }

    private static bool TryReadEntries(IBinarySource s, int count, ResourceLimits limits, CancellationToken ct, out List<Item> items)
    {
        items = [];
        long indexBytes = (long)count * 0x28L;
        if (indexBytes > limits.MaxIndexBytes || 12L + indexBytes > s.Length) return false;
        byte[] table = Bytes(s, 12, indexBytes, limits.MaxIndexBytes, ct);
        var list = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            int p = i * 0x28;
            string rawName = Wave7Batch4Helper.ReadCString(table.AsSpan(p, 0x20));
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName))
                return false;
            long off = U32(table, p + 0x20);
            long size = U32(table, p + 0x24);
            if (off < 12L + indexBytes || off + size > s.Length) return false;
            list.Add(new Item(safeName, off, size, size));
        }
        items = list;
        return list.Count > 0;
    }
}

internal sealed class ParsleyCgV1Archive()
    : ClassicArchive("archive.parsley.cg1", "Software House Parsley CG v1", "SoftwareHouseParsley", "")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!string.IsNullOrEmpty(Path.GetExtension(name))) return false;
        if (!LongTailProbe.Possible(s, l, 12) || Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l))
            return false;
        if (ParsleyUcgArchive.IsValidUcg(s, l)) return false;
        return TryReadIndex(name, s, l, CancellationToken.None, out _, out _, out _, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadIndex(name, s, c.Limits, c.CancellationToken, out var raw, out bool isCg, out bool isUcg, out byte[]? defaultPal),
            "Invalid Parsley CG v1 archive.");
        var items = new List<Item>(raw.Count);
        foreach (var (entryName, off, size) in raw)
        {
            if (isCg && size >= 9 && s.ReadUInt8(off + 8) <= 1 &&
                s.ReadUInt32LE(off) is > 0 and <= 0x4000 &&
                s.ReadUInt32LE(off + 4) is > 0 and <= 0x4000)
            {
                bool hasPal = s.ReadUInt8(off + 8) == 1;
                string outName = Path.ChangeExtension(entryName, ".png");
                items.Add(new Item(outName, off, size, Decode: ctx =>
                {
                    int w = Size(s.ReadUInt32LE(off), ctx.Limits.MaxImageDimension);
                    int h = Size(s.ReadUInt32LE(off + 4), ctx.Limits.MaxImageDimension);
                    int rgbaLen = Pixels(w, h, ctx.Limits);
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    if (isUcg)
                    {
                        Require(size > 0x10, "Truncated UCG frame.");
                        int w2 = checked(w * 2);
                        int rawLen = Size(checked((long)w2 * h), max);
                        byte[] packed = Bytes(s, off + 0x10, size - 0x10, max, ctx.CancellationToken);
                        byte[] bgr565 = Wave2.Lzss(packed, rawLen, 0, 0xFEE, ctx.CancellationToken);
                        byte[] rgba16 = new byte[rgbaLen];
                        for (int y = 0; y < h; y++)
                        {
                            int sr = y * w2;
                            int dr = y * w * 4;
                            for (int x = 0; x < w; x++)
                            {
                                ushort v = (ushort)U16(bgr565, sr + x * 2);
                                int dp = dr + x * 4;
                                rgba16[dp] = (byte)(((v >> 11) & 0x1F) * 255 / 31);
                                rgba16[dp + 1] = (byte)(((v >> 5) & 0x3F) * 255 / 63);
                                rgba16[dp + 2] = (byte)((v & 0x1F) * 255 / 31);
                                rgba16[dp + 3] = 255;
                            }
                        }
                        return Wave6Batch4Helper.EncodeRgbaPng(rgba16, w, h, ctx.CancellationToken);
                    }
                    else
                    {
                        byte[]? pal = defaultPal;
                        long pixOff = off + 9;
                        if (hasPal)
                        {
                            Bounds(off + 9, 0x300, s.Length);
                            pal = Bytes(s, off + 9, 0x300, 0x300);
                            pixOff = off + 0x20909;
                        }
                        int count = Size(checked((long)w * h), max);
                        byte[] pixels = Bytes(s, pixOff, count, max, ctx.CancellationToken);
                        byte[] rgba8 = new byte[rgbaLen];
                        for (int i = 0; i < count; i++)
                        {
                            int dp = i * 4;
                            if (pal is not null)
                            {
                                int pp = pixels[i] * 3;
                                rgba8[dp] = pal[pp];
                                rgba8[dp + 1] = pal[pp + 1];
                                rgba8[dp + 2] = pal[pp + 2];
                            }
                            else
                            {
                                byte g = pixels[i];
                                rgba8[dp] = g;
                                rgba8[dp + 1] = g;
                                rgba8[dp + 2] = g;
                            }
                            rgba8[dp + 3] = 255;
                        }
                        return Wave6Batch4Helper.EncodeRgbaPng(rgba8, w, h, ctx.CancellationToken);
                    }
                }));
            }
            else
            {
                items.Add(new Item(entryName, off, size, size));
            }
        }
        return items;
    }

    private static bool TryReadIndex(
        string name, IBinarySource s, ResourceLimits limits, CancellationToken ct,
        out List<(string Name, long Offset, long Size)> entries,
        out bool isCg, out bool isUcg, out byte[]? defaultPal)
    {
        entries = [];
        defaultPal = null;
        string arcName = Wave7Batch1Helper.BaseFileName(name);
        isUcg = arcName.StartsWith("UCG", StringComparison.OrdinalIgnoreCase);
        isCg = isUcg || arcName.Equals("CG", StringComparison.Ordinal);

        int count = s.ReadInt32LE(0);
        if (count <= 0 || count > limits.MaxEntryCount) return false;
        long pos = 4;
        var raw = new List<(string Name, long Offset)>(count);
        byte[] nameBuf = new byte[0x101];
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            if (pos >= limits.MaxIndexBytes || pos >= s.Length) return false;
            int len = 0;
            while (true)
            {
                if (len >= nameBuf.Length || pos >= s.Length) return false;
                byte b = s.ReadUInt8(pos++);
                if (b == 0) break;
                nameBuf[len++] = b;
            }
            if (len == 0 || pos + 4 > s.Length) return false;
            string decoded;
            try { decoded = Sjis.GetString(nameBuf, 0, len); }
            catch (DecoderFallbackException) { return false; }
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(decoded, out string safeName))
                return false;
            long off = s.ReadUInt32LE(pos);
            pos += 4;
            if (off >= s.Length) return false;
            raw.Add((safeName, off));
        }

        long indexEnd = pos;
        for (int i = 0; i < raw.Count; i++)
        {
            long off = raw[i].Offset;
            long next = i + 1 < raw.Count ? raw[i + 1].Offset : s.Length;
            if (off < indexEnd || next < off || next > s.Length) return false;
            entries.Add((raw[i].Name, off, next - off));
        }

        if (isCg && !isUcg)
        {
            var palEntry = entries.FirstOrDefault(e => e.Name.Equals("Palette", StringComparison.OrdinalIgnoreCase));
            if (palEntry.Size >= 9 + 0x300 && s.ReadUInt8(palEntry.Offset + 8) == 1)
                defaultPal = s.ReadBytesAt(palEntry.Offset + 9, 0x300);
        }
        return entries.Count > 0;
    }
}

internal sealed class ParsleyCgV2Archive()
    : ClassicArchive("archive.parsley.cg2", "Software House Parsley CG v2", "SoftwareHouseParsley", "")
{
    private const int DefaultDataOffset = 0x6000;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Wave7Batch1Helper.BaseFileName(name).Equals("CG", StringComparison.OrdinalIgnoreCase))
            return false;
        if (s.Length <= DefaultDataOffset || l.MaxProbeBytes < 0x30 ||
            Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l))
            return false;
        return TryReadIndex(s, l, CancellationToken.None, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadIndex(s, c.Limits, c.CancellationToken, out var items), "Invalid Parsley CG v2 archive.");
        return items;
    }

    private static bool TryReadIndex(IBinarySource s, ResourceLimits limits, CancellationToken ct, out List<Item> items)
    {
        items = [];
        int maxScan = (int)Math.Min(DefaultDataOffset, s.Length);
        byte[] index = Bytes(s, 0, maxScan, Math.Min(DefaultDataOffset, limits.MaxIndexBytes), ct);
        var list = new List<Item>();
        for (int pos = 0; pos + 0x30 <= index.Length; pos += 0x30)
        {
            ct.ThrowIfCancellationRequested();
            if (index[pos] == 0) break;
            string rawName = Wave7Batch4Helper.ReadCString(index.AsSpan(pos, 0x20));
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName))
                return false;
            long off = DefaultDataOffset + (long)U32(index, pos + 0x20);
            uint w = U32(index, pos + 0x24);
            uint h = U32(index, pos + 0x28);
            long size = U32(index, pos + 0x2C);
            if (w == 0 || h == 0 || w > (uint)limits.MaxImageDimension || h > (uint)limits.MaxImageDimension)
                return false;
            if ((long)w * h * 4 > limits.MaxDecodedImageBytes || off + size > s.Length)
                return false;
            if (list.Count >= limits.MaxEntryCount) return false;

            int iw = (int)w;
            int ih = (int)h;
            string outName = Path.ChangeExtension(safeName, ".png");
            list.Add(new Item(outName, off, size, Decode: ctx =>
            {
                long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                int stride = (iw + 3) & ~3;
                int unpackedLen = Size(0x400L + (long)stride * ih, max);
                byte[] packed = Bytes(s, off, size, max, ctx.CancellationToken);
                byte[] data = Wave2.Lzss(packed, unpackedLen, 0, 0xFEE, ctx.CancellationToken);
                byte[] rgba = new byte[Pixels(iw, ih, ctx.Limits)];
                for (int y = 0; y < ih; y++)
                {
                    int sr = 0x400 + (ih - 1 - y) * stride;
                    int dr = y * iw * 4;
                    for (int x = 0; x < iw; x++)
                    {
                        int p = data[sr + x] * 4;
                        int dp = dr + x * 4;
                        rgba[dp] = data[p + 2];
                        rgba[dp + 1] = data[p + 1];
                        rgba[dp + 2] = data[p];
                        rgba[dp + 3] = 255;
                    }
                }
                return Wave6Batch4Helper.EncodeRgbaPng(rgba, iw, ih, ctx.CancellationToken);
            }));
        }
        if (list.Count == 0) return false;
        items = list;
        return true;
    }
}

internal sealed class ParsleyDesertCgArchive()
    : ClassicFormat("archive.parsley.desertcg", "Software House Parsley Desert CG", "SoftwareHouseParsley", ""), IArchiveFormat
{
    private const uint DTimeTableVa = 0x49E348u;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Wave7Batch1Helper.BaseFileName(name).Equals("CG", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!LongTailProbe.Possible(s, l, 0x410) || Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l))
            return false;
        int count = s.ReadInt32LE(0);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * 4L;
        if (indexBytes > l.MaxIndexBytes || 4L + indexBytes >= s.Length) return false;
        long firstOff = s.ReadUInt32LE(4);
        if (firstOff <= 4L + indexBytes || firstOff + 0x408L > s.Length) return false;
        if (firstOff + 8L <= l.MaxProbeBytes)
        {
            uint w = s.ReadUInt32LE(firstOff);
            uint h = s.ReadUInt32LE(firstOff + 4);
            if (w == 0 || h == 0 || w > (uint)l.MaxImageDimension || h > (uint)l.MaxImageDimension)
                return false;
            long stride = (w + 3L) & ~3L;
            if ((long)w * h * 4 > l.MaxDecodedImageBytes || firstOff + 0x408L + stride * h > s.Length)
                return false;
        }
        return true;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid Desert Time CG archive.");
            int count = Size(source.ReadInt32LE(0), context.Limits.MaxEntryCount);
            byte[] table = Bytes(source, 4, checked((long)count * 4L), context.Limits.MaxIndexBytes, context.CancellationToken);

            var offsets = new List<long>(count);
            long last = 4L + count * 4L;
            for (int i = 0; i < count; i++)
            {
                long off = U32(table, i * 4);
                if (off == 0) break;
                Require(off > last && off < source.Length, "Invalid Desert Time CG offset order.");
                offsets.Add(off);
                last = off;
            }
            Require(offsets.Count > 0, "Empty Desert Time CG archive.");

            List<string>? names = context.CompanionResolver is not null
                ? await TryLoadNamesFromDTimeExeAsync(context.CompanionResolver, offsets.Count, context).ConfigureAwait(false)
                : null;

            var entries = new List<Wave6Batch4Helper.SessionEntry>(offsets.Count);
            for (int i = 0; i < offsets.Count; i++)
            {
                long off = offsets[i];
                long end = i + 1 < offsets.Count ? offsets[i + 1] : source.Length;
                long size = end - off;
                Require(size >= 0x408, "Truncated Desert Time CG frame.");
                string rawName = names is not null && i < names.Count &&
                                 Wave6Batch4Helper.TryNormalizeRelativePath(names[i], out string safe)
                    ? safe
                    : $"CG#{i:D4}";
                string entryName = Path.ChangeExtension(rawName, ".png");

                entries.Add(new Wave6Batch4Helper.SessionEntry(entryName, off, size, size, ctx =>
                {
                    int w = Size(source.ReadUInt32LE(off), ctx.Limits.MaxImageDimension);
                    int h = Size(source.ReadUInt32LE(off + 4), ctx.Limits.MaxImageDimension);
                    int rgbaLen = Pixels(w, h, ctx.Limits);
                    int stride = (w + 3) & ~3;
                    byte[] pal = Bytes(source, off + 8, 0x400, 0x400);
                    byte[] pixels = Bytes(source, off + 0x408, checked((long)stride * h),
                        ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    byte[] rgba = new byte[rgbaLen];
                    for (int y = 0; y < h; y++)
                    {
                        if ((y & 63) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                        int sr = y * stride;
                        int dr = y * w * 4;
                        for (int x = 0; x < w; x++)
                        {
                            int p = pixels[sr + x] * 4;
                            int dp = dr + x * 4;
                            rgba[dp] = pal[p];
                            rgba[dp + 1] = pal[p + 1];
                            rgba[dp + 2] = pal[p + 2];
                            rgba[dp + 3] = 255;
                        }
                    }
                    return Wave6Batch4Helper.EncodeRgbaPng(rgba, w, h, ctx.CancellationToken);
                }));
            }
            return Result<IArchiveSession>.Ok(
                new Wave6Batch4Helper.Batch4Session(this, virtualName, source, entries));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(ex, virtualName);
        }
    }

    private static async ValueTask<List<string>?> TryLoadNamesFromDTimeExeAsync(
        ICompanionResolver resolver, int count, OperationContext context)
    {
        foreach (string candidate in new[] { "../DTime.exe", "DTime.exe" })
        {
            try
            {
                var opened = await resolver.TryOpenCompanionAsync(candidate, context).ConfigureAwait(false);
                if (!opened.IsSuccess) continue;
                await using var exe = opened.Value;
                long rawOff = TryGetPeVaOffset(exe, DTimeTableVa);
                long tableBytes = (long)count * 0x104L;
                if (rawOff < 0 || rawOff + tableBytes > exe.Length || tableBytes > context.Limits.MaxMetadataBytes)
                    continue;
                byte[] buf = Bytes(exe, rawOff, tableBytes, context.Limits.MaxMetadataBytes, context.CancellationToken);
                var names = new List<string>(count);
                for (int i = 0; i < count; i++)
                    names.Add(Wave7Batch4Helper.ReadCString(buf.AsSpan(i * 0x104, 0x104)));
                return names;
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }
        return null;
    }

    private static long TryGetPeVaOffset(IBinarySource exe, uint va)
    {
        if (exe.Length < 0x40 || exe.ReadUInt16LE(0) != 0x5A4D) return -1;
        uint peOff = exe.ReadUInt32LE(0x3C);
        if (peOff < 0x40 || peOff + 24L + 0x40 > exe.Length || exe.ReadUInt32LE(peOff) != 0x00004550u)
            return -1;
        int numSections = exe.ReadUInt16LE(peOff + 6);
        int optSize = exe.ReadUInt16LE(peOff + 20);
        long optOff = peOff + 24L;
        if (numSections <= 0 || numSections > 96 || optSize < 0x40 || exe.ReadUInt16LE(optOff) != 0x10B)
            return -1;
        uint imageBase = exe.ReadUInt32LE(optOff + 28);
        if (va < imageBase) return -1;
        uint rva = va - imageBase;
        long secTable = optOff + optSize;
        if (secTable + numSections * 40L > exe.Length) return -1;
        for (int i = 0; i < numSections; i++)
        {
            long sp = secTable + i * 40L;
            uint vSize = exe.ReadUInt32LE(sp + 8);
            uint vAddr = exe.ReadUInt32LE(sp + 12);
            uint rSize = exe.ReadUInt32LE(sp + 16);
            uint rPtr = exe.ReadUInt32LE(sp + 20);
            uint span = Math.Max(vSize, rSize);
            if (rva >= vAddr && rva - vAddr < span)
            {
                long off = (long)rPtr + (rva - vAddr);
                return off >= 0 && off < exe.Length ? off : -1;
            }
        }
        return -1;
    }
}

internal sealed class ParsleyUcgArchive()
    : ClassicArchive("archive.parsley.ucg", "Software House Parsley UCG", "SoftwareHouseParsley", "")
{
    internal static bool IsValidUcg(IBinarySource s, ResourceLimits l)
    {
        if (!LongTailProbe.Possible(s, l, 0x20) || s.ReadUInt32LE(0) != 0x64)
            return false;
        int count = s.ReadInt32LE(4);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * 0x18L;
        long firstOff = 8L + indexBytes;
        if (indexBytes > l.MaxIndexBytes || firstOff > s.Length) return false;
        if (firstOff <= l.MaxProbeBytes)
        {
            byte[] table = s.ReadBytesAt(8, (int)indexBytes);
            long prev = firstOff;
            for (int i = 0; i < count; i++)
            {
                int p = i * 0x18;
                string entryName = Wave7Batch4Helper.ReadCString(table.AsSpan(p, 0x14));
                if (!Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out _)) return false;
                long off = U32(table, p + 0x14);
                if (off < prev || off > s.Length) return false;
                prev = off;
            }
        }
        return true;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        string.IsNullOrEmpty(Path.GetExtension(name)) && IsValidUcg(s, l);

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        long indexBytes = Size((long)count * 0x18L, c.Limits.MaxIndexBytes);
        long firstOff = checked(8L + indexBytes);
        byte[] table = Bytes(s, 8, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        bool isCg = Wave7Batch1Helper.BaseFileName(name).Contains("CG", StringComparison.OrdinalIgnoreCase);

        var raw = new List<(string Name, long Offset)>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * 0x18;
            string entryName = Wave7Batch4Helper.ReadCString(table.AsSpan(p, 0x14));
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName),
                "Invalid Parsley UCG entry name.");
            long off = U32(table, p + 0x14);
            Require(off >= firstOff && off <= s.Length, "Invalid Parsley UCG entry offset.");
            raw.Add((safeName, off));
        }

        var items = new List<Item>(raw.Count);
        for (int i = 0; i < raw.Count; i++)
        {
            long off = raw[i].Offset;
            long next = i + 1 < raw.Count ? raw[i + 1].Offset : s.Length;
            Require(next >= off && next <= s.Length, "Invalid Parsley UCG entry range.");
            long size = next - off;
            string entryName = raw[i].Name;

            if (isCg && size >= 0x1C && (long)s.ReadUInt32LE(off) + 0x1CL == size)
            {
                string outName = Path.ChangeExtension(entryName, ".png");
                items.Add(new Item(outName, off, size, Decode: ctx =>
                {
                    int w = Size(s.ReadUInt32LE(off + 8), ctx.Limits.MaxImageDimension);
                    int h = Size(s.ReadUInt32LE(off + 12), ctx.Limits.MaxImageDimension);
                    int rgbaLen = Pixels(w, h, ctx.Limits);
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] packed = Bytes(s, off + 0x1C, size - 0x1C, max, ctx.CancellationToken);
                    byte[] bgra = Wave2.Lzss(packed, rgbaLen, 0, 0xFEE, ctx.CancellationToken);
                    int stride = checked(w * 4);
                    byte[] rgba = new byte[rgbaLen];
                    for (int y = 0; y < h; y++)
                    {
                        if ((y & 63) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                        int sr = (h - 1 - y) * stride;
                        int dr = y * stride;
                        for (int x = 0; x < w; x++)
                        {
                            int sp = sr + x * 4;
                            int dp = dr + x * 4;
                            rgba[dp] = bgra[sp + 2];
                            rgba[dp + 1] = bgra[sp + 1];
                            rgba[dp + 2] = bgra[sp];
                            rgba[dp + 3] = bgra[sp + 3];
                        }
                    }
                    return Wave6Batch4Helper.EncodeRgbaPng(rgba, w, h, ctx.CancellationToken);
                }));
            }
            else
            {
                items.Add(new Item(entryName, off, size, size));
            }
        }
        return items;
    }
}
