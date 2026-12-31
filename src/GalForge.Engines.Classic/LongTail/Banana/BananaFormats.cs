// Format references (MIT): GARbro-Mod ArcFormats/Banana/ArcPK.cs & ImageMAG.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class BananaPkArchive()
    : ClassicArchive("archive.banana.pk", "BANANA Shu-Shu PK", "Banana", ".pk", ".dat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l)) return false;
        if (s.Length < 14 || l.MaxProbeBytes < 14) return false;
        int count = s.ReadInt32LE(0);
        if (count <= 0 || count > l.MaxEntryCount || (long)count * 10L >= s.Length) return false;
        return TryReadIndex(s, l, count, CancellationToken.None, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0), c.Limits.MaxEntryCount);
        Require(TryReadIndex(s, c.Limits, count, c.CancellationToken, out var items),
            "Invalid BANANA Shu-Shu PK index.");
        return items;
    }

    private static bool TryReadIndex(
        IBinarySource s, ResourceLimits l, int count, CancellationToken ct, out List<Item> items)
    {
        items = [];
        long pos = 4;
        long indexBytes = 0;
        byte[] nameBuf = new byte[0x100];
        var list = new List<Item>(count);

        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            if (pos + 1 > s.Length) return false;
            byte nameLen = s.ReadUInt8(pos++);
            if (nameLen == 0 || pos + nameLen + 8 > s.Length) return false;
            indexBytes += 1 + nameLen + 8;
            if (indexBytes > l.MaxIndexBytes) return false;

            s.ReadExactlyAt(pos, nameBuf.AsSpan(0, nameLen));
            pos += nameLen;
            byte key = unchecked((byte)(nameLen + 1));
            for (int j = 0; j < nameLen; j++)
            {
                byte b = unchecked((byte)(nameBuf[j] - key--));
                if (b < 0x20 || b >= 0xFD) return false;
                nameBuf[j] = b;
            }
            string entryName;
            try { entryName = Sjis.GetString(nameBuf, 0, nameLen); }
            catch (DecoderFallbackException) { return false; }
            if (!Wave7Batch1Helper.IsStrictFileName(entryName)) return false;

            long offset = Wave7Batch4Helper.ReadUInt32BE(s, pos);
            long size = Wave7Batch4Helper.ReadUInt32BE(s, pos + 4);
            pos += 8;
            if (offset < pos || offset + size > s.Length) return false;

            bool packed = Path.GetExtension(entryName).Equals(".scr", StringComparison.OrdinalIgnoreCase);
            long capOff = offset;
            long capSize = size;
            Func<OperationContext, byte[]>? decode = packed
                ? ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] raw = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return Wave7Batch1Helper.UnpackLzssToEnd(raw, max, ctx.CancellationToken, frameFill: 0, initPos: 0xFEE);
                }
                : null;
            list.Add(new Item(entryName, capOff, capSize, packed ? null : capSize, decode));
        }

        // Second pass guarantees offset >= full index end even if an early record pointed inside later records.
        foreach (var item in list)
        {
            if (item.Offset < pos) return false;
        }
        items = list;
        return list.Count > 0;
    }
}

internal sealed class BananaMagImage()
    : ClassicImage("image.banana.mag", "BANANA Shu-Shu MAG", "Banana", ".mag")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length <= 0x24 || l.MaxProbeBytes < 0x24) return false;
        if (Magic(s, "MAKI02"u8) || Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l)) return false;
        if (s.ReadInt32LE(0x10) != 0 || s.ReadInt32LE(0x14) != 0) return false;
        int left = s.ReadInt32LE(0);
        int top = s.ReadInt32LE(4);
        int right = s.ReadInt32LE(8);
        int bottom = s.ReadInt32LE(0x0C);
        int backW = s.ReadInt32LE(0x18);
        int backH = s.ReadInt32LE(0x1C);
        uint alphaOff = s.ReadUInt32LE(0x20);
        int w = right - left;
        int h = bottom - top;
        if (backW is <= 0 or > 0x2000 || backH is <= 0 or > 0x2000) return false;
        if (left < 0 || top < 0 || left >= backW || top >= backH) return false;
        if (w <= 0 || h <= 0 || (long)left + w > backW || (long)top + h > backH) return false;
        if (alphaOff != 0 && 0x24L + alphaOff >= s.Length) return false;
        return w <= l.MaxImageDimension && h <= l.MaxImageDimension &&
               (long)w * h * 4 <= l.MaxDecodedImageBytes;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 0, 0x24, 0x24);
        int left = I32(hdr, 0);
        int top = I32(hdr, 4);
        int right = I32(hdr, 8);
        int bottom = I32(hdr, 0x0C);
        int backW = I32(hdr, 0x18);
        int backH = I32(hdr, 0x1C);
        uint alphaOff = U32(hdr, 0x20);
        int w = checked(right - left);
        int h = checked(bottom - top);
        int rgbaLen = Pixels(w, h, c.Limits);
        int stride = checked(w * 3);
        int pixelLen = Size(checked((long)stride * h), c.Limits.MaxMemoryCacheBytes);

        long rgbPackedLen = alphaOff == 0 ? s.Length - 0x24 : Math.Min(s.Length - 0x24, alphaOff);
        byte[] rgbPacked = Bytes(s, 0x24, rgbPackedLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] bgr = ClassicWave4Helper.UnpackLzss(rgbPacked, pixelLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);

        int src = 0;
        for (int i = 3; i < stride; i++)
            bgr[i] = unchecked((byte)(bgr[i] + bgr[src++]));
        src = 0;
        for (int i = stride; i < bgr.Length; i++)
        {
            if ((i & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            bgr[i] = unchecked((byte)(bgr[i] + bgr[src++]));
        }

        if (alphaOff == 0)
        {
            byte[] opaque = ClassicWave4Helper.Bgr24ToRgba(bgr, w, h, stride, flipVertical: true);
            return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, opaque) { OffsetX = left, OffsetY = top }]));
        }

        long alphaStart = checked(0x24L + alphaOff);
        Bounds(alphaStart, 1, s.Length);
        int alphaLen = Size(checked((long)backW * backH), c.Limits.MaxMemoryCacheBytes);
        byte[] alphaPacked = Bytes(s, alphaStart, s.Length - alphaStart, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] alpha = ClassicWave4Helper.UnpackLzss(alphaPacked, alphaLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);

        byte[] rgba = new byte[rgbaLen];
        int alphaY = backH - (top + h);
        Require(alphaY >= 0 && left >= 0 && left + w <= backW && alphaY + h <= backH,
            "BANANA MAG alpha bounds exceed canvas.");
        int dst = 0;
        for (int y = h - 1; y >= 0; y--)
        {
            if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int sRgb = stride * y;
            int sAlpha = backW * (alphaY + y) + left;
            for (int x = 0; x < w; x++)
            {
                rgba[dst++] = bgr[sRgb + 2];
                rgba[dst++] = bgr[sRgb + 1];
                rgba[dst++] = bgr[sRgb];
                rgba[dst++] = alpha[sAlpha + x];
                sRgb += 3;
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba) { OffsetX = left, OffsetY = top }]));
    }
}
