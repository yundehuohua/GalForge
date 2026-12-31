// Format references (MIT): GARbro-Mod ArcFormats/Ism/ImageISG.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class IsmIsgImage()
    : ClassicImage("image.ism.isg", "ISM ISG Image", "Ism", ".isg")
{
    private const int RecursionLimit = 32;

    private sealed record IsgHeader(byte Type, int Width, int Height, uint Packed, uint Unpacked, int Colors);

    private static bool TryReadHeader(IBinarySource s, ResourceLimits l, out IsgHeader header)
    {
        header = null!;
        if (s.Length < 0x30 || l.MaxProbeBytes < 0x24 || !Magic(s, "ISM IMAGEFILE\0"u8))
            return false;
        byte type = s.ReadUInt8(0x10);
        if (type is not (0x10 or 0x21 or 0x34)) return false;
        uint packed = s.ReadUInt32LE(0x11);
        uint unpacked = s.ReadUInt32LE(0x15);
        int width = s.ReadUInt16LE(0x1D);
        int height = s.ReadUInt16LE(0x1F);
        int colors = s.ReadUInt8(0x23);
        if (colors == 0) colors = 256;
        if (width <= 0 || height <= 0 || width > l.MaxImageDimension || height > l.MaxImageDimension)
            return false;
        if ((long)width * height * 4 > l.MaxDecodedImageBytes) return false;
        header = new IsgHeader(type, width, height, packed, unpacked, colors);
        return true;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        TryReadHeader(s, l, out _);

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadHeader(s, c.Limits, out var header), "Invalid ISG header.");
        int rgbaLen = Pixels(header.Width, header.Height, c.Limits);
        var (pixels, paletteBgrx) = await UnpackAsync(s, header, c, depth: 0).ConfigureAwait(false);

        byte[] rgba = new byte[rgbaLen];
        int w = header.Width, h = header.Height;
        for (int y = 0; y < h; y++)
        {
            if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int sr = (h - 1 - y) * w;
            int dr = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int idx = pixels[sr + x];
                int p = idx * 4;
                rgba[dr++] = paletteBgrx[p + 2];
                rgba[dr++] = paletteBgrx[p + 1];
                rgba[dr++] = paletteBgrx[p];
                rgba[dr++] = 255;
            }
        }
        return new DecodedImageSet([new DecodedImage(w, h, rgba)]);
    }

    private static async ValueTask<(byte[] Pixels, byte[] Palette)> UnpackAsync(
        IBinarySource s, IsgHeader header, OperationContext c, int depth)
    {
        Require(depth < RecursionLimit, "Recursion limit reached for ISG image.");
        long pos = 0x30;
        if (header.Type == 0x34)
        {
            if (c.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, "Overlay ISG image (type 0x34) requires its base image companion.");
            Bounds(pos, 0x10, s.Length);
            string baseName = Wave7Batch4Helper.ReadCString(s.ReadBytesAt(pos, 0x10));
            pos += 0x10;
            Require(Wave7Batch1Helper.IsCleanName(baseName), "Invalid ISG base image filename.");

            IBinarySource? baseSrc = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(c.CompanionResolver, baseName, c)
                .ConfigureAwait(false);
            if (baseSrc is null && baseName.Length > 12)
            {
                baseSrc = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(c.CompanionResolver, baseName[..12], c)
                    .ConfigureAwait(false);
            }
            if (baseSrc is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing ISG base image '{baseName}'.");

            byte[] basePixels;
            byte[] palette;
            using (baseSrc)
            {
                Require(TryReadHeader(baseSrc, c.Limits, out var baseHdr), "Invalid baseline ISG image.");
                Require(baseHdr.Width == header.Width && baseHdr.Height == header.Height,
                    "Baseline ISG dimensions mismatch.");
                (basePixels, palette) = await UnpackAsync(baseSrc, baseHdr, c, depth + 1).ConfigureAwait(false);
            }

            Bounds(pos, 8, s.Length);
            int count = Size(s.ReadInt32LE(pos), c.Limits.MaxMemoryCacheBytes / 32);
            int packedSize = Size(s.ReadInt32LE(pos + 4), c.Limits.MaxMemoryCacheBytes);
            pos += 8;
            int ovlCtlSize = checked(header.Width * header.Height / 128);
            byte[] overlayCtl = Bytes(s, pos, ovlCtlSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            pos += ovlCtlSize;
            byte[] packed = Bytes(s, pos, packedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            byte[] overlayData = new byte[Size(checked((long)count * 32 + 8), c.Limits.MaxMemoryCacheBytes)];
            DecompressLzss(packed, overlayData, c.CancellationToken);

            int bitCount = 0;
            int ctlSrc = 0;
            int dataSrc = 0;
            for (int y = 0; y < header.Height; y += 4)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                for (int x = 0; x < header.Width; x += 4)
                {
                    if (ctlSrc < overlayCtl.Length && ((1 << bitCount) & overlayCtl[ctlSrc]) != 0)
                    {
                        int dst = y * header.Width + x;
                        for (int r = 0; r < 4 && y + r < header.Height; r++)
                        {
                            int copyW = Math.Min(4, header.Width - x);
                            Bounds(dataSrc, copyW, overlayData.Length);
                            Bounds(dst, copyW, basePixels.Length);
                            Buffer.BlockCopy(overlayData, dataSrc, basePixels, dst, copyW);
                            dataSrc += 4;
                            dst += header.Width;
                        }
                    }
                    if (++bitCount == 8)
                    {
                        bitCount = 0;
                        ctlSrc++;
                    }
                }
            }
            return (basePixels, palette);
        }

        byte[] palBytes = Bytes(s, pos, 1024, 1024);
        pos += 1024;
        int packedLen = Size(header.Packed, c.Limits.MaxMemoryCacheBytes);
        byte[] src = Bytes(s, pos, packedLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] output = new byte[checked(header.Width * header.Height)];
        if (header.Type == 0x21)
            DecompressLzss(src, output, c.CancellationToken);
        else
            Unpack10(src, output, c.CancellationToken);
        return (output, palBytes);
    }

    private static void Unpack10(byte[] input, byte[] output, CancellationToken ct)
    {
        int src = 0;
        int dst = 0;
        if (src >= input.Length) return;
        byte ctl = input[src++];
        int bit = 1;
        while (src < input.Length && dst < output.Length)
        {
            if ((dst & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            byte p = input[src++];
            if ((ctl & bit) != 0)
            {
                Require(src < input.Length, "Truncated ISG RLE count.");
                int count = Math.Min(2 + input[src++], output.Length - dst);
                output.AsSpan(dst, count).Fill(p);
                dst += count;
            }
            else
            {
                output[dst++] = p;
            }
            bit <<= 1;
            if (bit == 0x100)
            {
                if (src >= input.Length) break;
                ctl = input[src++];
                bit = 1;
            }
        }
    }

    private static void DecompressLzss(byte[] input, byte[] output, CancellationToken ct)
    {
        byte[] frame = new byte[2048];
        int framePos = 2039;
        int src = 0;
        int dst = 0;
        if (src >= input.Length) return;
        byte ctl = input[src++];
        int bit = 0x80;
        while (src < input.Length && dst < output.Length)
        {
            if ((dst & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            if ((ctl & bit) != 0)
            {
                Require(src + 1 < input.Length, "Truncated ISG LZSS match.");
                byte hi = input[src++];
                byte lo = input[src++];
                int off = ((hi & 7) << 8) | lo;
                int count = Math.Min((hi >> 3) + 3, output.Length - dst);
                for (int i = 0; i < count; i++)
                {
                    byte p = frame[off];
                    frame[framePos] = p;
                    output[dst++] = p;
                    off = (off + 1) & 0x7FF;
                    framePos = (framePos + 1) & 0x7FF;
                }
            }
            else
            {
                byte p = input[src++];
                output[dst++] = p;
                frame[framePos] = p;
                framePos = (framePos + 1) & 0x7FF;
            }
            bit >>= 1;
            if (bit == 0)
            {
                if (src >= input.Length) break;
                ctl = input[src++];
                bit = 0x80;
            }
        }
    }
}
