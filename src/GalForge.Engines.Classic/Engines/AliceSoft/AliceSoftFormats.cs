// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// AliceSoft/ImageDCF.cs
namespace GalForge.Engines.Classic;

// AliceSoft System 4 AFA v1/v2 (ref ArcFormats/AliceSoft/ArcAFA.cs)
public sealed class AliceAfaArchiveFormat()
    : ClassicArchive("archive.alicesoft.afa", "AliceSoft AFA", "AliceSoft / System 4", ".afa")
{
    private static readonly byte[] AffKey =
        [0xC8, 0xBB, 0x8F, 0xB7, 0xED, 0x43, 0x99, 0x4A, 0xA2, 0x7E, 0x5B, 0xB0, 0x68, 0x18, 0xF8, 0x88];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("AFAH"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        s.Length >= 0x2C && Magic(s, "AFAH"u8) && Magic(s, "AlicArch"u8, 8) && Magic(s, "INFO"u8, 0x1C) &&
        s.ReadUInt32LE(0x10) is 1 or 2 &&
        s.ReadUInt32LE(0x28) is > 0 and var count && count <= limits.MaxEntryCount &&
        checked(0x2CL + s.ReadUInt32LE(0x20)) <= s.Length;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int version = (int)s.ReadUInt32LE(0x10);
        long baseOffset = s.ReadUInt32LE(0x18);
        long packedSize = s.ReadUInt32LE(0x20);
        int unpackedSize = Size(s.ReadUInt32LE(0x24), c.Limits.MaxIndexBytes);
        int count = Size(s.ReadUInt32LE(0x28), c.Limits.MaxEntryCount);
        byte[] packed = Bytes(s, 0x2C, packedSize, c.Limits.MaxIndexBytes);
        byte[] index = Inflate(packed, unpackedSize, c.Limits.MaxIndexBytes, allowTrailingPadding: true);
        int p = 0;
        for (int i = 0; i < count; i++)
        {
            Require(p + 8 <= index.Length);
            int nameLen = I32(index, p), step = I32(index, p + 4);
            p += 8;
            Require(nameLen > 0 && nameLen <= step && step <= index.Length - p);
            string entryName = NameLenient(index.AsSpan(p, nameLen));
            p += step;
            int tail = version < 2 ? 20 : 16;
            Require(p + tail <= index.Length);
            long offset = checked(baseOffset + U32(index, p + (version < 2 ? 12 : 8)));
            long size = U32(index, p + (version < 2 ? 16 : 12));
            p += tail;
            Bounds(offset, size, s.Length);
            bool isAff = size > 0x10 && Magic(s, "AFF\0"u8, offset);
            yield return isAff
                ? new(entryName, offset, size, size - 0x10, ctx =>
                {
                    byte[] data = Bytes(s, offset + 0x10, size - 0x10, ctx.Limits.MaxMemoryCacheBytes);
                    int n = Math.Min(0x40, data.Length);
                    for (int j = 0; j < n; j++) data[j] ^= AffKey[j & 0xF];
                    return data;
                })
                : new(entryName, offset, size);
        }
    }
}

// AliceSoft ALK0
public sealed class AliceAlkArchiveFormat() : ClassicArchive("archive.alicesoft.alk", "AliceSoft ALK", "AliceSoft", ".alk")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("ALK0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 8 || !Magic(s, "ALK0"u8)) return false;
        long count = s.ReadUInt32LE(4);
        return count > 0 && count <= l.MaxEntryCount && 8L + count * 8L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(4), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 8, (long)count * 8, c.Limits.MaxIndexBytes);
        string stem = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrWhiteSpace(stem)) stem = "alk";
        for (int i = 0; i < count; i++)
        {
            long off = U32(table, i * 8);
            long size = U32(table, i * 8 + 4);
            if (size == 0) continue;
            Bounds(off, size, s.Length);
            string ext = Wave2.DetectExt(Wave5Shared.ReadRawPrefixOrSniff(s, off, size));
            yield return new($"{stem}#{i:D4}{ext}", off, size);
        }
    }
}

// AliceSoft AAR
public sealed class AliceAarArchiveFormat() : ClassicArchive("archive.alicesoft.aar", "AliceSoft AAR", "AliceSoft", ".aar", ".red")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("AAR\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x1C || l.MaxProbeBytes < 12 || !Magic(s, "AAR\0"u8)) return false;
        long count = s.ReadUInt32LE(8);
        return count > 0 && count <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(8), c.Limits.MaxEntryCount);
        long pos = 0xC;
        byte[] hdr = new byte[12];
        var nameBuf = new List<byte>(64);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(pos, 12, s.Length);
            s.ReadExactlyAt(pos, hdr);
            pos += 12;
            long off = U32(hdr, 0);
            long size = U32(hdr, 4);
            nameBuf.Clear();
            while (pos < s.Length)
            {
                byte b = s.ReadUInt8(pos++);
                if (b == 0) break;
                nameBuf.Add(b);
                Require(nameBuf.Count <= 512, "AAR entry name too long.");
            }
            string entryName = NameLenient(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(nameBuf));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid AAR entry name.");
            Bounds(off, size, s.Length);
            if (size >= 16 && Magic(s, "ZLB\0"u8, off))
            {
                // Read ZLB lengths relative to entry.Offset (not archive header offsets 8/12).
                long unpacked = s.ReadUInt32LE(off + 8);
                long packed = s.ReadUInt32LE(off + 12);
                Bounds(off + 16, packed, off + size);
                long capturedOff = off + 16, capturedPacked = packed, capturedUnpacked = unpacked;
                yield return new(entryName, off, size, capturedUnpacked, ctx =>
                    Inflate(Bytes(s, capturedOff, capturedPacked, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken),
                        capturedUnpacked, ctx.Limits.MaxMemoryCacheBytes, allowTrailingPadding: true));
            }
            else
            {
                yield return new(entryName, off, size);
            }
        }
    }
}

public sealed class AliceDcfImageDecoder() : ClassicImage("image.alice.dcf", "AliceSoft DCF", "AliceSoft", ".dcf", ".pcf")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x20666364u, 0x20666370u]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x1C || s.Length < 0x1C) return false;
        uint sig = s.ReadUInt32LE(0);
        if (sig is not (0x20666364u or 0x20666370u)) return false; // "dcf " / "pcf "
        if (s.ReadInt32LE(8) != 1) return false;
        uint w = s.ReadUInt32LE(0x0C), h = s.ReadUInt32LE(0x10);
        int nameLen = s.ReadInt32LE(0x18);
        return w > 0 && h > 0 && nameLen > 0 && 0x1CL + nameLen <= s.Length;
    }

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        return await ReadDcf(name, s, c, 0).ConfigureAwait(false);
    }

    private async ValueTask<DecodedImageSet> ReadDcf(string name, IBinarySource s, OperationContext c, int depth)
    {
        Require(depth < 8, "DCF companion chain is too deep.");
        byte[] header = Bytes(s, 0, 0x1C, c.Limits.MaxMetadataBytes, c.CancellationToken);
        bool isPcf = U32(header, 0) == 0x20666370u;
        long nextPos = 8L + U32(header, 4);
        int width = (int)U32(header, 0x0C);
        int height = (int)U32(header, 0x10);
        int nameLen = I32(header, 0x18);
        Require(nameLen > 0 && 0x1CL + nameLen <= s.Length, "Invalid DCF base name length.");
        byte[] nameBits = Bytes(s, 0x1C, nameLen, c.Limits.MaxMetadataBytes, c.CancellationToken);
        int shift = (nameLen % 7) + 1;
        for (int i = 0; i < nameBits.Length; i++)
            nameBits[i] = (byte)(((nameBits[i] << shift) | (nameBits[i] >> (8 - shift))) & 0xFF);
        Pixels(width, height, c.Limits);
        Require(nextPos >= 0x1CL + nameLen);
        string baseName = Sjis.GetString(nameBits).TrimEnd('\0');

        byte[]? mask = null;
        int ptX = 0, ptY = 0;
        long qntPos = -1;
        for (int guard = 0; guard < 1024; guard++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(nextPos, 8, s.Length);
            uint id = s.ReadUInt32LE(nextPos);
            uint chunkLen = s.ReadUInt32LE(nextPos + 4);
            long payload = nextPos + 8;
            Bounds(payload, chunkLen, s.Length);
            nextPos = checked(payload + chunkLen);
            if (id == 0x6C646664u) // "dfdl"
            {
                if (chunkLen >= 4)
                {
                    int unpacked = s.ReadInt32LE(payload);
                    if (unpacked > 0 && chunkLen > 4)
                    {
                        byte[] comp = Bytes(s, payload + 4, (int)(chunkLen - 4), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                        mask = ClassicWave4Helper.ReadZlibBounded(comp, 0, comp.Length, unpacked, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                    }
                }
            }
            else if (id == 0x6C647470u && chunkLen >= 8) // "ptdl"
            {
                ptX = s.ReadInt32LE(payload);
                ptY = s.ReadInt32LE(payload + 4);
            }
            else if (id is 0x64676364u or 0x64676370u) // "dcgd" / "pcgd"
            {
                qntPos = payload;
                break;
            }
        }
        Require(qntPos >= 0 && qntPos + 4 <= s.Length, "DCF image payload missing.");
        Require(Magic(s, "QNT\0"u8, qntPos), "DCF embedded image is not QNT.");

        using var qntSrc = s.Slice(qntPos, nextPos - qntPos);
        var qntDec = new AliceQntImageDecoder();
        var overlayRes = await qntDec.DecodeAsync(Path.ChangeExtension(name, ".qnt"), qntSrc, c).ConfigureAwait(false);
        if (!overlayRes.IsSuccess)
            throw new FormatFailure(overlayRes.Error!.Code, overlayRes.Error.Message);
        using var overlaySet = overlayRes.Value;
        var overlay = overlaySet.Images[0];

        // Try loading companion base image when available; fall back to standalone embedded QNT overlay.
        DecodedImage? baseImg = null;
        if (c.CompanionResolver is not null && (mask is not null || isPcf) && !string.IsNullOrEmpty(baseName))
        {
            foreach (string ext in (string[])[".qnt", ".pcf"])
            {
                string cand = Path.ChangeExtension(baseName, ext);
                if (cand.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                var baseRes = await c.CompanionResolver.TryOpenCompanionAsync(cand, c).ConfigureAwait(false);
                if (!baseRes.IsSuccess) continue;
                using var bSrc = baseRes.Value;
                var bDec = ext == ".qnt" ? (IImageDecoder)qntDec : this;
                if (!bDec.Probe(cand, bSrc, c.Limits).IsMatch) continue;
                var decoded = bDec == this
                    ? Result<DecodedImageSet>.Ok(await ReadDcf(cand, bSrc, c, depth + 1).ConfigureAwait(false))
                    : await bDec.DecodeAsync(cand, bSrc, c).ConfigureAwait(false);
                if (decoded.IsSuccess && decoded.Value.Images[0].Width == width && decoded.Value.Images[0].Height == height)
                {
                    baseImg = decoded.Value.Images[0];
                    break;
                }
                if (decoded.IsSuccess) decoded.Value.Dispose();
            }
        }

        if (isPcf)
        {
            int canvasBytes = Pixels(width, height, c.Limits);
            byte[] canvas = baseImg is not null ? (byte[])baseImg.Pixels.Clone() : new byte[canvasBytes];
            baseImg?.Dispose();
            int ovW = Math.Min(overlay.Width, width - ptX);
            int ovH = Math.Min(overlay.Height, height - ptY);
            for (int y = Math.Max(0, -ptY); y < ovH; y++)
            for (int x = Math.Max(0, -ptX); x < ovW; x++)
            {
                int src = (y * overlay.Width + x) * 4;
                int dst = ((y + ptY) * width + (x + ptX)) * 4;
                byte sa = overlay.Pixels[src + 3];
                if (sa == 0) continue;
                if (sa == 255 || canvas[dst + 3] == 0)
                {
                    Buffer.BlockCopy(overlay.Pixels, src, canvas, dst, 4);
                }
                else
                {
                    int background = canvas[dst + 3] * (255 - sa);
                    int alpha = sa * 255 + background;
                    for (int channel = 0; channel < 3; channel++)
                        canvas[dst + channel] = (byte)((overlay.Pixels[src + channel] * sa * 255
                            + canvas[dst + channel] * background + alpha / 2) / alpha);
                    canvas[dst + 3] = (byte)((alpha + 127) / 255);
                }
            }
            return new([new DecodedImage(width, height, canvas)]);
        }

        byte[] result = (byte[])overlay.Pixels.Clone();
        if (baseImg is not null && mask is not null && overlay.Width == width && overlay.Height == height)
        {
            int bxCount = width / 16, byCount = height / 16;
            int maskPos = 4;
            for (int by = 0; by < byCount; by++)
            for (int bx = 0; bx < bxCount; bx++)
            {
                if (maskPos >= mask.Length) break;
                if (mask[maskPos++] == 0) continue;
                for (int iy = 0; iy < 16; iy++)
                {
                    int off = ((by * 16 + iy) * width + bx * 16) * 4;
                    Buffer.BlockCopy(baseImg.Pixels, off, result, off, 16 * 4);
                }
            }
        }
        baseImg?.Dispose();
        return new([new DecodedImage(overlay.Width, overlay.Height, result)]);
    }
}
