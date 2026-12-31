// Format references (MIT): GARbro-Mod ArcFormats/Actgs/ArcCG.cs, ArcDAT.cs & ImagePB6.cs (morkt).
namespace GalForge.Engines.Classic;

internal static class ActgsShared
{
    internal static List<byte[]> LoadKnownKeys(string schemeTag)
    {
        var keys = new List<byte[]>();
        foreach (JsonElement el in Wave6Schemes.GetObjectValues(schemeTag, "KnownKeys"))
        {
            byte[]? key = Wave6Schemes.DecodeBase64(el);
            if (key is { Length: > 0 })
                keys.Add(key);
        }
        return keys;
    }

    internal static byte[]? FindKeyByPattern(List<byte[]> keys, int keyStart, ReadOnlySpan<byte> pattern)
    {
        foreach (byte[] key in keys)
        {
            bool match = true;
            for (int i = 0; i < pattern.Length; i++)
            {
                if (key[(keyStart + i) % key.Length] != pattern[i])
                {
                    match = false;
                    break;
                }
            }
            if (match) return key;
        }
        return null;
    }

    internal static void XorInPlace(byte[] data, int index, int length, byte[] key)
    {
        for (int i = 0; i < length; i++)
            data[index + i] ^= key[i % key.Length];
    }

    internal static byte[] OpenDatOrCgEntry(IBinarySource s, string entryName, long offset, long size, byte[]? key, OperationContext ctx)
    {
        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
        if (key is null)
            return Bytes(s, offset, size, max, ctx.CancellationToken);

        if (entryName.EndsWith(".scr", StringComparison.OrdinalIgnoreCase) && size > 0 && s.ReadUInt8(offset) == (byte)'X')
        {
            byte[] scr = Bytes(s, offset, size, max, ctx.CancellationToken);
            XorInPlace(scr, 1, scr.Length - 1, key);
            scr[0] = (byte)'N';
            return scr;
        }
        if (size >= 12 && Magic(s, "PAK "u8, offset))
        {
            uint packedSize = s.ReadUInt32LE(offset + 4);
            Require(12L + packedSize <= size, "Invalid ACTGS PAK entry size.");
            byte[] packed = Bytes(s, offset + 12, packedSize, max, ctx.CancellationToken);
            return Wave7Batch1Helper.UnpackLzssToEnd(packed, max, ctx.CancellationToken);
        }
        if (entryName.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) && size >= 4 && Magic(s, "RIFF"u8, offset))
            return Bytes(s, offset, size, max, ctx.CancellationToken);

        byte[] data = Bytes(s, offset, size, max, ctx.CancellationToken);
        XorInPlace(data, 0, Math.Min(data.Length, 0x20), key);
        return data;
    }

    internal static bool TryParseExplicitKey(string raw, out byte[] bytes)
    {
        if (Wave6Batch4Helper.TryParseHexBytes(raw, out bytes))
            return true;
        if (!string.IsNullOrEmpty(raw))
        {
            bytes = Sjis.GetBytes(raw);
            return bytes.Length > 0;
        }
        bytes = [];
        return false;
    }
}

internal sealed class ActgsCgArchive()
    : LongTailArchive("Actgs", "CG", ".cg", ".arc")
{
    private static readonly Wave6Schemes.SchemeCache<List<byte[]>> KnownKeys =
        Wave6Schemes.CreateCache(() => ActgsShared.LoadKnownKeys("CG/ACTGS"));

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!LongTailProbe.Possible(s, l, 0x30) || l.MaxProbeBytes < 0x30) return false;
        byte[] pattern = s.ReadBytesAt(4, 8);
        byte[]? key = ActgsShared.FindKeyByPattern(KnownKeys.Value, 4, pattern);
        if (key is null) return false;

        int count = unchecked((int)(s.ReadUInt32LE(0) ^ U32(key, 0)));
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * 32L;
        if (indexBytes > l.MaxIndexBytes || 0x10L + indexBytes > s.Length) return false;

        byte[] first = s.ReadBytesAt(0x10, 32);
        ActgsShared.XorInPlace(first, 0, first.Length, key);
        uint off = U32(first, 0);
        uint sz = U32(first, 4);
        string entryName = NameLenient(first.AsSpan(8, 24));
        return !string.IsNullOrWhiteSpace(entryName) && !entryName.Any(char.IsControl) &&
               off >= 0x10L + indexBytes && (long)off + sz <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        byte[] key;
        string? rawKey = Key(c, "actgs_key");
        if (rawKey is not null)
        {
            if (!ActgsShared.TryParseExplicitKey(rawKey, out key!))
                throw Protected(false, "actgs_key");
        }
        else
        {
            key = ActgsShared.FindKeyByPattern(KnownKeys.Value, 4, s.ReadBytesAt(4, 8))
                  ?? throw Protected(true, "actgs_key");
        }

        int count = Size(unchecked((int)(s.ReadUInt32LE(0) ^ U32(key, 0))), c.Limits.MaxEntryCount);
        long dataFloor = Table(s, c.Limits, 0x10, count, 32);
        byte[] index = Bytes(s, 0x10, (long)count * 32L, c.Limits.MaxIndexBytes, c.CancellationToken);
        ActgsShared.XorInPlace(index, 0, index.Length, key);

        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * 32;
            uint offset = U32(index, p);
            uint size = U32(index, p + 4);
            string entryName = Name(index.AsSpan(p + 8, 24));
            Require(!string.IsNullOrWhiteSpace(entryName) && !entryName.Any(char.IsControl), "Invalid ACTGS CG entry name.");
            Require(offset >= dataFloor, "ACTGS CG entry overlaps index.");
            Bounds(offset, size, s.Length);
            items.Add(new Item(entryName, offset, size, size, ctx =>
                ActgsShared.OpenDatOrCgEntry(s, entryName, offset, size, key, ctx)));
        }
        return items;
    }
}

internal sealed class ActgsCg2Archive()
    : LongTailArchive("Actgs", "CG2", ".cg", ".arc")
{
    private static readonly Wave6Schemes.SchemeCache<List<byte[]>> KnownKeys =
        Wave6Schemes.CreateCache(() => ActgsShared.LoadKnownKeys("CG/ACTGS/2"));

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!LongTailProbe.Possible(s, l, 0x1021) || l.MaxProbeBytes < 0x1020) return false;
        int count = s.ReadInt32LE(0);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        byte[] pattern = s.ReadBytesAt(0x1018, 8);
        byte[]? key = ActgsShared.FindKeyByPattern(KnownKeys.Value, 0x18, pattern);
        if (key is null) return false;

        byte[] hdr = s.ReadBytesAt(0x1000, 0x20);
        ActgsShared.XorInPlace(hdr, 0, hdr.Length, key);
        uint size = U32(hdr, 0);
        string entryName = NameLenient(hdr.AsSpan(4, 28));
        return !string.IsNullOrWhiteSpace(entryName) && !entryName.Any(char.IsControl) &&
               0x1020L + size <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        byte[] key;
        string? rawKey = Key(c, "actgs_key");
        if (rawKey is not null)
        {
            if (!ActgsShared.TryParseExplicitKey(rawKey, out key!))
                throw Protected(false, "actgs_key");
        }
        else
        {
            key = ActgsShared.FindKeyByPattern(KnownKeys.Value, 0x18, s.ReadBytesAt(0x1018, 8))
                  ?? throw Protected(true, "actgs_key");
        }

        int count = Size(s.ReadInt32LE(0), c.Limits.MaxEntryCount);
        Require(count > 0, "Empty ACTGS CG2 archive.");
        var items = new List<Item>(count);
        byte[] hdr = new byte[0x20];
        long pos = 0x1000;
        while (pos + 0x20 <= s.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            s.ReadExactlyAt(pos, hdr);
            ActgsShared.XorInPlace(hdr, 0, 0x20, key);
            uint size = U32(hdr, 0);
            string entryName = Name(hdr.AsSpan(4, 28));
            Require(!string.IsNullOrWhiteSpace(entryName) && !entryName.Any(char.IsControl), "Invalid ACTGS CG2 entry name.");
            long entryOffset = pos + 0x20;
            Bounds(entryOffset, size, s.Length);
            Size(items.Count + 1L, c.Limits.MaxEntryCount);

            items.Add(new Item(entryName, entryOffset, size, Decode: ctx =>
            {
                long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                byte[] data = Bytes(s, entryOffset, size, max, ctx.CancellationToken);
                ActgsShared.XorInPlace(data, 0, Math.Min(data.Length, 0x20), key);
                if (data.Length >= 2 && data[0] == (byte)'B' && data[1] == (byte)'M')
                    return data;
                if (data.Length >= 4 && data.AsSpan(0, 4).SequenceEqual("8BPS"u8))
                    return data;
                Require(data.Length > 4, "Truncated ACTGS CG2 LZSS stream.");
                return Wave7Batch1Helper.UnpackLzssToEnd(data.AsSpan(4), max, ctx.CancellationToken);
            }));
            pos = entryOffset + ((size + 0xFL) & ~0xFL);
        }
        Require(items.Count > 0, "Empty ACTGS CG2 archive.");
        return items;
    }
}

internal sealed class ActgsDatArchive()
    : LongTailArchive("Actgs", "DAT", ".dat")
{
    private static readonly Wave6Schemes.SchemeCache<List<byte[]>> KnownKeys =
        Wave6Schemes.CreateCache(() => ActgsShared.LoadKnownKeys("DAT/ACTGS"));

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 0x30) || l.MaxProbeBytes < 0x30) return false;
        int count = s.ReadInt32LE(0);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        if ((s.ReadUInt32LE(4) | s.ReadUInt32LE(8) | s.ReadUInt32LE(12)) != 0) return false;
        long indexLen = (long)count * 0x20L;
        if (indexLen > l.MaxIndexBytes || 0x10L + indexLen > s.Length) return false;

        uint firstOffset = (uint)(0x10L + indexLen);
        uint actualOffset = s.ReadUInt32LE(0x10);
        byte[]? key = null;
        if (actualOffset != firstOffset)
        {
            uint target = firstOffset ^ actualOffset;
            key = KnownKeys.Value.FirstOrDefault(k => k.Length >= 4 && U32(k, 0) == target);
            if (key is null) return false;
        }

        byte[] first = s.ReadBytesAt(0x10, 0x20);
        if (key is not null) ActgsShared.XorInPlace(first, 0, first.Length, key);
        uint off = U32(first, 0);
        uint sz = U32(first, 4);
        string entryName = NameLenient(first.AsSpan(8, 24));
        return !string.IsNullOrWhiteSpace(entryName) && !entryName.Any(char.IsControl) &&
               off == firstOffset && (long)off + sz <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0), c.Limits.MaxEntryCount);
        Require((s.ReadUInt32LE(4) | s.ReadUInt32LE(8) | s.ReadUInt32LE(12)) == 0, "Invalid ACTGS DAT header.");
        long dataFloor = Table(s, c.Limits, 0x10, count, 0x20);
        uint firstOffset = (uint)dataFloor;
        uint actualOffset = s.ReadUInt32LE(0x10);

        byte[]? key = null;
        if (actualOffset != firstOffset)
        {
            string? rawKey = Key(c, "actgs_key");
            if (rawKey is not null)
            {
                if (!ActgsShared.TryParseExplicitKey(rawKey, out byte[] explicitBytes) ||
                    explicitBytes.Length < 4 || U32(explicitBytes, 0) != (firstOffset ^ actualOffset))
                    throw Protected(false, "actgs_key");
                key = explicitBytes;
            }
            else
            {
                uint target = firstOffset ^ actualOffset;
                key = KnownKeys.Value.FirstOrDefault(k => k.Length >= 4 && U32(k, 0) == target)
                      ?? throw Protected(true, "actgs_key");
            }
        }

        byte[] index = Bytes(s, 0x10, (long)count * 0x20L, c.Limits.MaxIndexBytes, c.CancellationToken);
        if (key is not null) ActgsShared.XorInPlace(index, 0, index.Length, key);

        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * 0x20;
            uint offset = U32(index, p);
            uint size = U32(index, p + 4);
            string entryName = Name(index.AsSpan(p + 8, 24));
            Require(!string.IsNullOrWhiteSpace(entryName) && !entryName.Any(char.IsControl), "Invalid ACTGS DAT entry name.");
            Require(offset >= dataFloor, "ACTGS DAT entry overlaps index.");
            Bounds(offset, size, s.Length);
            items.Add(new Item(entryName, offset, size, size, ctx =>
                ActgsShared.OpenDatOrCgEntry(s, entryName, offset, size, key, ctx)));
        }
        return items;
    }
}

internal sealed class ActgsPb6Image()
    : ClassicImage("image.actgs.pb6", "ACTGS PB6", "Actgs", ".pb6", ".bmp")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("PB6"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 54 || l.MaxProbeBytes < 30 || !Magic(s, "PB6"u8)) return false;
        int w = s.ReadUInt16LE(18);
        int h = s.ReadUInt16LE(22);
        int bpp = s.ReadUInt16LE(28);
        if (w <= 0 || h <= 0 || w > Math.Min(16384, l.MaxImageDimension) || h > Math.Min(16384, l.MaxImageDimension))
            return false;
        if (bpp is not (8 or 24 or 32) || (long)w * h * 4 > l.MaxDecodedImageBytes) return false;
        int dataOffset = bpp == 8 ? 54 + 0x400 : 54;
        return dataOffset <= s.Length && (bpp != 8 || dataOffset + (long)w * h <= s.Length);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int width = Size(s.ReadUInt16LE(18), c.Limits.MaxImageDimension);
        int height = Size(s.ReadUInt16LE(22), c.Limits.MaxImageDimension);
        int bpp = s.ReadUInt16LE(28);
        Require(bpp is 8 or 24 or 32, "Unsupported PB6 bit depth.");
        int rgbaLen = Pixels(width, height, c.Limits);
        int pixelSize = bpp / 8;
        int decodedSize = checked(width * height * pixelSize);
        int dataOffset = bpp == 8 ? 54 + 0x400 : 54;

        byte[] palette = [];
        byte[] pixels;
        if (bpp == 8)
        {
            palette = Bytes(s, 54, 0x400, 0x400);
            pixels = Bytes(s, dataOffset, decodedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        }
        else
        {
            byte[] packed = Bytes(s, dataOffset, s.Length - dataOffset, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            pixels = DecodeRle(packed, decodedSize, pixelSize, c.CancellationToken);
        }

        byte[] rgba = new byte[rgbaLen];
        for (int srcY = 0; srcY < height; srcY++)
        {
            if ((srcY & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int dstY = height - 1 - srcY;
            int srcRow = srcY * width * pixelSize;
            int dstRow = dstY * width * 4;
            for (int x = 0; x < width; x++)
            {
                int sp = srcRow + x * pixelSize;
                int dp = dstRow + x * 4;
                if (bpp == 8)
                {
                    int pi = pixels[sp] * 4;
                    byte b = palette[pi], g = palette[pi + 1], r = palette[pi + 2];
                    rgba[dp] = r;
                    rgba[dp + 1] = g;
                    rgba[dp + 2] = b;
                    rgba[dp + 3] = (r | g | b) == 0 ? (byte)0 : (byte)0xFF;
                }
                else if (bpp == 24)
                {
                    rgba[dp] = pixels[sp];
                    rgba[dp + 1] = pixels[sp + 1];
                    rgba[dp + 2] = pixels[sp + 2];
                    rgba[dp + 3] = 0xFF;
                }
                else
                {
                    rgba[dp] = pixels[sp + 1];
                    rgba[dp + 1] = pixels[sp + 2];
                    rgba[dp + 2] = pixels[sp + 3];
                    rgba[dp + 3] = pixels[sp];
                }
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
    }

    private static byte[] DecodeRle(byte[] input, int decodedSize, int pixelSize, CancellationToken ct)
    {
        byte[] output = new byte[decodedSize];
        int src = 0, dst = 0;
        while (dst < output.Length && src < input.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int control = input[src++];
            int count = control & 0x7F;
            Require(count > 0, "Invalid PB6 RLE count 0.");
            int take = Math.Min(count, (output.Length - dst) / pixelSize);
            if ((control & 0x80) != 0)
            {
                if (src + pixelSize > input.Length) break;
                for (int i = 0; i < take; i++)
                {
                    Buffer.BlockCopy(input, src, output, dst, pixelSize);
                    dst += pixelSize;
                }
                src += pixelSize;
            }
            else
            {
                int bytes = Math.Min(take * pixelSize, input.Length - src);
                Buffer.BlockCopy(input, src, output, dst, bytes);
                src += bytes;
                dst += bytes;
                if (bytes < take * pixelSize) break;
            }
        }
        return output;
    }
}
