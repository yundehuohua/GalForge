// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// Nexas/ImageGRP.cs
using System.Globalization;

namespace GalForge.Engines.Classic;

// NeXAS TPF (ref ArcFormats/Nexas/ArcTPF.cs)
public sealed class NexasTpfArchiveFormat()
    : ClassicArchive("archive.nexas.tpf", "NeXAS TPF", "NeXAS", ".tpf")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("TPF FILE"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x40 || l.MaxProbeBytes < 0x10 || !Magic(s, "TPF FILE"u8)) return false;
        int count = s.ReadInt32LE(0x0C);
        return count > 0 && count <= l.MaxEntryCount &&
               (long)count * 0x30L <= l.MaxIndexBytes &&
               checked(0x10L + (long)count * 0x30L) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0x0C), c.Limits.MaxEntryCount);
        long indexBytes = Size((long)count * 0x30L, c.Limits.MaxIndexBytes);
        byte[] table = Bytes(s, 0x10, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        long sentinelOffPos = 0x10L + indexBytes + 0x24L;
        long? trailingNextOff = sentinelOffPos + 4 <= s.Length ? s.ReadUInt32LE(sentinelOffPos) : null;

        for (int i = 0; i < count; i++)
        {
            int p = i * 0x30;
            uint unpacked = U32(table, p + 0x2C);
            if (unpacked == 0) continue;
            string entryName = Wave6Batch4Helper.ReadCString(table, p, 0x20);
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName), "Invalid TPF entry name.");
            byte compression = table[p + 0x23];
            long off = U32(table, p + 0x24);
            long interim = U32(table, p + 0x28);
            long nextOff = i + 1 < count
                ? U32(table, p + 0x30 + 0x24)
                : (trailingNextOff ?? s.Length);
            Require(nextOff >= off, "Invalid TPF entry offset order.");
            long size = nextOff - off;
            Bounds(off, size, s.Length);

            if (compression is 0 or > 2)
            {
                yield return new(safeName, off, size, size);
            }
            else
            {
                yield return new(safeName, off, size, unpacked, ctx =>
                {
                    long budget = ctx.Limits.MaxMemoryCacheBytes;
                    long needed = compression == 2 ? checked(size + interim + unpacked) : checked(size + unpacked);
                    Size(needed, budget);
                    byte[] data = Bytes(s, off, size, budget, ctx.CancellationToken);
                    if (compression == 2)
                        data = Wave5Shared.UnpackHuffman(data, 0, (int)interim, budget, ctx.CancellationToken);
                    return Wave2.Lzss(data, (int)unpacked, cancellationToken: ctx.CancellationToken);
                });
            }
        }
    }
}

/// <summary>NeXAS <c>GR1</c>/<c>GR2</c>/<c>GR3</c> image decoder (8/16/24/32 bpp).</summary>
public sealed class NexasGrpImageDecoder() : ClassicImage("image.nexas.grp", "NeXAS GRP", "NeXAS", ".grp")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x0D || s.Length < 0x0D)
            return false;
        byte b0 = s.ReadUInt8(0), b1 = s.ReadUInt8(1), b2 = s.ReadUInt8(2);
        if (b0 != (byte)'G' || b1 != (byte)'R' || b2 is < (byte)'1' or > (byte)'3')
            return false;
        int version = b2 - '0';
        if (version > 1 && (limits.MaxProbeBytes < 0x11 || s.Length < 0x11))
            return false;
        int bpp = s.ReadUInt16LE(3);
        uint w = s.ReadUInt32LE(5);
        uint h = s.ReadUInt32LE(9);
        return bpp is 8 or 16 or 24 or 32
               && w > 0 && h > 0
               && w <= (uint)limits.MaxImageDimension
               && h <= (uint)limits.MaxImageDimension;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(s.Length >= 0x0D && s.ReadUInt8(0) == (byte)'G' && s.ReadUInt8(1) == (byte)'R', "Invalid GRP header.");
        int version = s.ReadUInt8(2) - '0';
        Require(version is >= 1 and <= 3, $"Unsupported GRP version {version}.");
        int bpp = s.ReadUInt16LE(3);
        Require(bpp is 8 or 16 or 24 or 32, $"Unsupported GRP bit depth {bpp}.");
        int w = Size(s.ReadUInt32LE(5), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(9), c.Limits.MaxImageDimension);
        int rgbaSize = Pixels(w, h, c.Limits);

        int pixelBytes = Size(checked((long)w * h * (bpp / 8)), c.Limits.MaxDecodedImageBytes);
        int expectedUnpacked = checked(pixelBytes + (bpp == 8 ? 0x300 : 0));
        int unpackedSize = version > 1
            ? Size(s.ReadUInt32LE(0x0D), c.Limits.MaxMemoryCacheBytes)
            : expectedUnpacked;
        Require(unpackedSize >= expectedUnpacked, "GRP unpacked buffer smaller than image dimensions.");

        byte[] raw;
        if (version == 1)
        {
            raw = Bytes(s, 0x0D, unpackedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        }
        else
        {
            Bounds(0x11, 4, s.Length);
            long ctlBits = s.ReadUInt32LE(0x11);
            int ctlLen = Size((ctlBits + 7) / 8, c.Limits.MaxMemoryCacheBytes);
            long dataStart = checked(0x15L + ctlLen + 4);
            Require(dataStart <= s.Length, "Truncated GRP LZSS header.");
            byte[] ctl = Bytes(s, 0x15, ctlLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            byte[] srcData = Bytes(s, dataStart, s.Length - dataStart, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            raw = new byte[unpackedSize];
            int countBits = version > 2 ? 3 : 5;
            int countMask = (1 << countBits) - 1;
            int src = 0, dst = 0, ctlIdx = 0, mask = 1, iter = 0;

            while (dst < raw.Length)
            {
                if ((++iter & 0x3FFF) == 0)
                    c.CancellationToken.ThrowIfCancellationRequested();
                if (ctlIdx >= ctl.Length)
                    break;
                bool isMatch = (ctl[ctlIdx] & mask) != 0;
                mask <<= 1;
                if (mask == 0x100)
                {
                    mask = 1;
                    ctlIdx++;
                }

                if (!isMatch)
                {
                    Require(src < srcData.Length, "Truncated GRP literal stream.");
                    raw[dst++] = srcData[src++];
                }
                else
                {
                    Bounds(src, 2, srcData.Length);
                    int code = U16(srcData, src);
                    src += 2;
                    int count = (code & countMask) + 1;
                    int dist = (code >> countBits) + 1;
                    Require(dist > 0 && dist <= dst && count <= raw.Length - dst, "Invalid GRP LZSS back-reference.");
                    for (int k = 0; k < count; k++, dst++)
                        raw[dst] = raw[dst - dist];
                }
            }
            Require(dst == raw.Length, "Truncated GRP LZSS output.");
        }

        byte[] rgba = new byte[rgbaSize];
        int pixels = checked(w * h);
        switch (bpp)
        {
            case 8:
                {
                    int palBase = raw.Length - 0x300;
                    for (int i = 0; i < pixels; i++)
                    {
                        if ((i & 0xFFFF) == 0 && i > 0) c.CancellationToken.ThrowIfCancellationRequested();
                        int cIdx = palBase + raw[i] * 3;
                        int dp = i * 4;
                        rgba[dp] = raw[cIdx];
                        rgba[dp + 1] = raw[cIdx + 1];
                        rgba[dp + 2] = raw[cIdx + 2];
                        rgba[dp + 3] = 255;
                    }
                    break;
                }
            case 16:
                {
                    bool is565 = version == 2;
                    for (int i = 0; i < pixels; i++)
                    {
                        if ((i & 0xFFFF) == 0 && i > 0) c.CancellationToken.ThrowIfCancellationRequested();
                        int v = U16(raw, i * 2);
                        int dp = i * 4;
                        int b = (v & 0x1F) * 255 / 31;
                        int g = is565 ? ((v >> 5) & 0x3F) * 255 / 63 : ((v >> 5) & 0x1F) * 255 / 31;
                        int r = is565 ? ((v >> 11) & 0x1F) * 255 / 31 : ((v >> 10) & 0x1F) * 255 / 31;
                        rgba[dp] = (byte)r;
                        rgba[dp + 1] = (byte)g;
                        rgba[dp + 2] = (byte)b;
                        rgba[dp + 3] = 255;
                    }
                    break;
                }
            case 24:
                for (int i = 0; i < pixels; i++)
                {
                    if ((i & 0xFFFF) == 0 && i > 0) c.CancellationToken.ThrowIfCancellationRequested();
                    Bgra(raw.AsSpan(i * 3, 3), rgba.AsSpan(i * 4, 4), 3);
                }
                break;
            case 32:
                for (int i = 0; i < pixels; i++)
                {
                    if ((i & 0xFFFF) == 0 && i > 0) c.CancellationToken.ThrowIfCancellationRequested();
                    Bgra(raw.AsSpan(i * 4, 4), rgba.AsSpan(i * 4, 4), 3);
                }
                break;
        }

        return ValueTask.FromResult(new DecodedImageSet([
            new DecodedImage(w, h, rgba, metadata: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["grp.version"] = $"GR{version}",
                ["grp.bpp"] = bpp.ToString(CultureInfo.InvariantCulture)
            })
        ]));
    }
}
