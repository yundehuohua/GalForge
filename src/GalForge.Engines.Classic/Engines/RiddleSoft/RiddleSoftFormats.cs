// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// Riddle Soft PAC1
public sealed class RiddleSoftPac1ArchiveFormat() : ClassicArchive("archive.riddlesoft.pac1", "Riddle Soft PAC1", "RiddleSoft", ".pac")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("PAC1"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x28 || l.MaxProbeBytes < 8 || !Magic(s, "PAC1"u8)) return false;
        int count = s.ReadInt32LE(4);
        return count > 0 && count <= l.MaxEntryCount && 8L + (long)count * 0x20L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 8, (long)count * 0x20L, c.Limits.MaxIndexBytes);
        long off = 8L + (long)count * 0x20L;
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x20;
            string entryName = NameLenient(table.AsSpan(p, 0x10));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid Riddle Soft PAC1 entry name.");
            long size = U32(table, p + 0x10);
            Bounds(off, size, s.Length);
            bool isCmpScript = entryName.EndsWith(".scp", StringComparison.OrdinalIgnoreCase) &&
                               size > 12 &&
                               table.AsSpan(p + 0x14, 4).SequenceEqual("CMP1"u8);
            long entryOff = off;
            if (isCmpScript)
            {
                long unpacked = U32(table, p + 0x18);
                yield return new(entryName, entryOff, size, unpacked, ctx =>
                {
                    byte[] raw = Bytes(s, entryOff + 12, size - 12, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return Wave5Shared.UnpackRiddleCmp(raw, Size(unpacked, ctx.Limits.MaxMemoryCacheBytes),
                        ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                });
            }
            else
            {
                yield return new(entryName, entryOff, size);
            }
            off += size;
        }
    }
}

// Riddle Soft GCP (CMP1-compressed BMP)
public sealed class RiddleSoftGcpImageDecoder() : ClassicImage("image.riddlesoft.gcp", "Riddle Soft GCP", "RiddleSoft", ".gcp")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("CMP1"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 12 || !Magic(s, "CMP1"u8)) return false;
        int dataSize = s.ReadInt32LE(4);
        int packSize = s.ReadInt32LE(8);
        if (dataSize < 54 || packSize <= 0 || 12L + packSize > s.Length) return false;
        try
        {
            byte[] sample = Bytes(s, 12, Math.Min(packSize, 128), 128);
            byte[] head = Wave5Shared.UnpackRiddleCmp(sample, 0x22, 0x22, CancellationToken.None);
            return head[0] == 'B' && head[1] == 'M';
        }
        catch { return false; }
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int dataSize = Size(s.ReadInt32LE(4), c.Limits.MaxDecodedImageBytes);
        int packSize = Size(s.ReadInt32LE(8), c.Limits.MaxMemoryCacheBytes);
        Bounds(12, packSize, s.Length);
        byte[] packed = Bytes(s, 12, packSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] bmp = Wave5Shared.UnpackRiddleCmp(packed, dataSize, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        Require(bmp.Length >= 54 && bmp[0] == 'B' && bmp[1] == 'M', "Decoded GCP payload is not a BMP.");
        int bw = I32(bmp, 0x12), bh = I32(bmp, 0x16), bpp = U16(bmp, 0x1C);
        if (bpp == 24 && (bw & 3) != 0 && bh > 0 && bw > 0 && 54L + (long)bw * bh * 3 == bmp.Length)
        {
            int w = Size(bw, c.Limits.MaxImageDimension);
            int h = Size(bh, c.Limits.MaxImageDimension);
            int rgbaLen = Pixels(w, h, c.Limits);
            byte[] rgba = new byte[rgbaLen];
            int stride = w * 3;
            for (int y = 0; y < h; y++)
            {
                int sy = 54 + (h - 1 - y) * stride;
                int dy = y * w * 4;
                for (int x = 0; x < w; x++)
                {
                    rgba[dy + x * 4] = bmp[sy + x * 3 + 2];
                    rgba[dy + x * 4 + 1] = bmp[sy + x * 3 + 1];
                    rgba[dy + x * 4 + 2] = bmp[sy + x * 3];
                    rgba[dy + x * 4 + 3] = 255;
                }
            }
            return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
        }
        var (w2, h2, rgba2) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w2, h2, rgba2)]));
    }
}
