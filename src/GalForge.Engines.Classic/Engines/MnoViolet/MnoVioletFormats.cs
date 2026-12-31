// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// MnoViolet/ImageDIF.cs
namespace GalForge.Engines.Classic;

// M no Violet DAT (strict no-magic 76B record table, ref ArcFormats/MnoViolet/ArcMnoViolet.cs)
public sealed class HellGuideDatArchiveFormat()
    : ClassicArchive("archive.mnoviolet.dat", "M no Violet DAT", "M no Violet", ".dat")
{
    private const int NameWidth = 68;
    private const int Stride = 76;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 4 + Stride) return false;
        long count = s.ReadUInt32LE(0);
        if (count <= 0 || count > limits.MaxEntryCount) return false;
        long dataStart = checked(4L + count * Stride);
        if (dataStart >= s.Length) return false;
        byte[] first = s.ReadBytesAt(4, Stride);
        long size0 = U32(first, NameWidth), off0 = U32(first, NameWidth + 4);
        if (off0 != dataStart || checked(off0 + size0) > s.Length) return false;
        int end = first.AsSpan(0, NameWidth).IndexOf((byte)0);
        if (end <= 0) return false;
        string name0 = Sjis.GetString(first, 0, end);
        if (!Wave2.IsCleanName(name0)) return false;
        if (count == 1) return off0 + size0 == s.Length;
        long off1 = s.ReadUInt32LE(4 + Stride + NameWidth + 4);
        return off1 == off0 + size0;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(0), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 4, count * (long)Stride, c.Limits.MaxIndexBytes);
        long cur = 4L + table.Length;
        for (int i = 0, p = 0; i < count; i++, p += Stride)
        {
            string entryName = Name(table.AsSpan(p, NameWidth));
            long size = U32(table, p + NameWidth), off = U32(table, p + NameWidth + 4);
            Require(off == cur, "Non-contiguous M no Violet DAT entry offset.");
            Bounds(off, size, s.Length);
            cur = checked(cur + size);
            yield return new(entryName, off, size);
        }
    }
}

public sealed class MnoVioletDifImageDecoder() : ClassicImage("image.mnoviolet.dif", "M no Violet DIF", "M no Violet", ".dif")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("dif\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x7C || s.Length < 0x7C || !Magic(s, "dif\0"u8)) return false;
        Span<byte> h = stackalloc byte[0x7C];
        s.ReadExactlyAt(0, h);
        if (h[4] == 0) return false;
        int pIdx = BinaryPrimitives.ReadInt32LittleEndian(h.Slice(0x68, 4));
        int idxSize = BinaryPrimitives.ReadInt32LittleEndian(h.Slice(0x6C, 4));
        int pDiff = BinaryPrimitives.ReadInt32LittleEndian(h.Slice(0x70, 4));
        int diffCount = BinaryPrimitives.ReadInt32LittleEndian(h.Slice(0x78, 4));
        return pIdx > 0 && idxSize > 0 && pDiff > 0 && diffCount > 0 && 0x7CL + pIdx + pDiff <= s.Length;
    }

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, 0x7C, c.Limits.MaxMetadataBytes, c.CancellationToken);
        string baseName = Name(h.AsSpan(4, 100));
        Require(baseName.Length > 0, "DIF missing base image name.");
        if (c.CompanionResolver is null)
            throw new FormatFailure(DiagnosticCode.MissingCompanion, $"M no Violet DIF requires companion base image '{baseName}'.");

        IBinarySource? baseSrc = null;
        string foundName = baseName;
        foreach (string ext in (string[])["", ".gra", ".bmp", ".png", ".jpg"])
        {
            string cand = baseName + ext;
            var r = await c.CompanionResolver.TryOpenCompanionAsync(cand, c).ConfigureAwait(false);
            if (r.IsSuccess) { baseSrc = r.Value; foundName = cand; break; }
        }
        if (baseSrc is null)
            throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Base image '{baseName}' not found for DIF.");

        int w, ht;
        byte[] baseRgba;
        using (baseSrc)
        {
            var gra = new MnoVioletGraImageDecoder();
            if (gra.Probe(foundName, baseSrc, c.Limits).IsMatch)
            {
                var r = await gra.DecodeAsync(foundName, baseSrc, c).ConfigureAwait(false);
                if (!r.IsSuccess) throw new FormatFailure(r.Error!.Code, r.Error.Message);
                using var imgSet = r.Value;
                w = imgSet.Images[0].Width; ht = imgSet.Images[0].Height;
                baseRgba = (byte[])imgSet.Images[0].Pixels.Clone();
            }
            else
            {
                byte[] raw = Bytes(baseSrc, 0, Size(baseSrc.Length, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                (w, ht, baseRgba) = SkiaImageRgba.Decode(raw, c.Limits, c.CancellationToken);
            }
        }

        int srcStride = w * 3;
        int dstStride = (srcStride + 3) & ~3;
        byte[] bgr = new byte[Size((long)dstStride * ht, c.Limits.MaxDecodedImageBytes)];
        for (int y = 0; y < ht; y++)
        {
            int dstRow = (ht - 1 - y) * dstStride;
            int srcRow = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                bgr[dstRow + x * 3] = baseRgba[srcRow + x * 4 + 2];
                bgr[dstRow + x * 3 + 1] = baseRgba[srcRow + x * 4 + 1];
                bgr[dstRow + x * 3 + 2] = baseRgba[srcRow + x * 4];
            }
        }

        int packedIdx = I32(h, 0x68), idxSize = I32(h, 0x6C);
        int packedDiff = I32(h, 0x70), diffSize = I32(h, 0x74), diffCount = I32(h, 0x78);
        byte[] idxRaw = Bytes(s, 0x7C, Size(packedIdx, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] index = ClassicWave4Helper.UnpackLzss(idxRaw, idxSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] diffRaw = Bytes(s, 0x7CL + packedIdx, Size(packedDiff, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] diffData = ClassicWave4Helper.UnpackLzss(diffRaw, diffSize, c.Limits.MaxDecodedImageBytes, c.CancellationToken);

        int dSrc = 0;
        for (int i = 0; i < diffCount; i++)
        {
            Require(i * 8 + 8 <= index.Length, "DIF index truncated.");
            int off = I32(index, i * 8);
            int sz = I32(index, i * 8 + 4);
            Bounds(off, sz, bgr.Length);
            Bounds(dSrc, sz, diffData.Length);
            Buffer.BlockCopy(diffData, dSrc, bgr, off, sz);
            dSrc += sz;
        }
        return new([new DecodedImage(w, ht, ClassicWave4Helper.Bgr24ToRgba(bgr, w, ht, dstStride, flipVertical: true))]);
    }
}
