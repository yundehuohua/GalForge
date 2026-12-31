// Format references (MIT): GARbro-Mod ArcFormats/Vitamin/ImageSBI.cs & ImageMFC.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class VitaminSbiImage() : ClassicImage("image.vitamin.sbi", "Vitamin SBI", "Vitamin", ".cmp", ".sbi")
{
    internal readonly record struct SbiMeta(int Width, int Height, int Bpp, int InputSize, bool IsPacked, bool HasPalette);

    internal static bool TryReadMeta(IBinarySource s, long baseOff, ResourceLimits l, out SbiMeta meta)
    {
        meta = default;
        if (baseOff < 0 || baseOff + 0x20 > s.Length) return false;
        Span<byte> h = stackalloc byte[0x20];
        s.ReadExactlyAt(baseOff, h);
        if (!h[..4].SequenceEqual("SBI\n"u8)) return false;
        if (h[4] != 1 || h[5] != 0) return false;
        int bpp = h[6];
        if (bpp is not (8 or 16 or 24 or 32)) return false;
        int width = U16(h, 7);
        int height = U16(h, 9);
        if (width <= 0 || height <= 0 || width > l.MaxImageDimension || height > l.MaxImageDimension) return false;
        if ((long)width * height * 4 > l.MaxDecodedImageBytes) return false;
        int inputSize = I32(h, 0x0B);
        if (inputSize < 0x20 || baseOff + inputSize > s.Length) return false;
        bool hasPalette = bpp == 8 && h[0x0F] == 0;
        if (hasPalette && inputSize < 0x320) return false;
        bool isPacked = h[0x10] != 0;
        meta = new SbiMeta(width, height, bpp, inputSize, isPacked, hasPalette);
        return true;
    }

    internal static byte[] DecodeAt(IBinarySource s, long baseOff, SbiMeta meta, ResourceLimits l, CancellationToken ct)
    {
        int rgbaLen = Pixels(meta.Width, meta.Height, l);
        int pixelSize = meta.Bpp / 8;
        int stride = (checked(meta.Width * pixelSize) + 3) & ~3;
        byte[] output = new byte[Size(checked((long)stride * meta.Height), l.MaxMemoryCacheBytes)];
        long pos = baseOff + 0x20;
        int remaining = meta.InputSize - 0x20;

        byte[]? paletteRgb = null;
        if (meta.HasPalette)
        {
            Require(remaining >= 0x300, "Truncated SBI palette.");
            paletteRgb = Bytes(s, pos, 0x300, 0x300, ct);
            pos += 0x300;
            remaining -= 0x300;
        }

        byte[] payload = Bytes(s, pos, remaining, l.MaxMemoryCacheBytes, ct);
        int src = 0;
        int y = meta.Height - 1;
        int dst = stride * y;

        if (!meta.IsPacked)
        {
            while (y >= 0)
            {
                ct.ThrowIfCancellationRequested();
                Require(src + stride <= payload.Length, "Truncated raw SBI image data.");
                Buffer.BlockCopy(payload, src, output, dst, stride);
                src += stride;
                y--;
                dst = stride * y;
            }
        }
        else
        {
            int x = 0;
            byte[] buf = new byte[0x180];
            while (src < payload.Length && y >= 0)
            {
                if ((y & 63) == 0 && x == 0) ct.ThrowIfCancellationRequested();
                int count = payload[src++];
                if (count < 0x80)
                {
                    if (count == 0) continue;
                    int byteCount = count * pixelSize;
                    Require(byteCount <= buf.Length && src + byteCount <= payload.Length, "Truncated SBI literal run.");
                    Buffer.BlockCopy(payload, src, buf, 0, byteCount);
                    src += byteCount;
                }
                else
                {
                    count &= 0x7F;
                    if (count == 0) continue;
                    Require(src + pixelSize <= payload.Length, "Truncated SBI repeat run.");
                    for (int k = 0; k < count; k++)
                        Buffer.BlockCopy(payload, src, buf, k * pixelSize, pixelSize);
                    src += pixelSize;
                }

                int bp = 0;
                while (count > 0 && y >= 0)
                {
                    int take = Math.Min(count, meta.Width - x);
                    int chunk = take * pixelSize;
                    Buffer.BlockCopy(buf, bp, output, dst, chunk);
                    bp += chunk;
                    x += take;
                    if (x == meta.Width)
                    {
                        x = 0;
                        y--;
                        dst = stride * y;
                    }
                    else
                    {
                        dst += chunk;
                    }
                    count -= take;
                }
            }
        }

        byte[] rgba = new byte[rgbaLen];
        for (int row = 0; row < meta.Height; row++)
        {
            if ((row & 63) == 0) ct.ThrowIfCancellationRequested();
            int sr = row * stride;
            int dr = row * meta.Width * 4;
            switch (meta.Bpp)
            {
                case 8:
                    for (int x = 0; x < meta.Width; x++)
                    {
                        int idx = output[sr + x];
                        if (paletteRgb is not null)
                        {
                            int p = idx * 3;
                            rgba[dr] = paletteRgb[p];
                            rgba[dr + 1] = paletteRgb[p + 1];
                            rgba[dr + 2] = paletteRgb[p + 2];
                        }
                        else
                        {
                            rgba[dr] = rgba[dr + 1] = rgba[dr + 2] = (byte)idx;
                        }
                        rgba[dr + 3] = 255;
                        dr += 4;
                    }
                    break;
                case 16:
                    for (int x = 0; x < meta.Width; x++)
                    {
                        ushort v = BinaryPrimitives.ReadUInt16LittleEndian(output.AsSpan(sr + x * 2, 2));
                        rgba[dr] = (byte)(((v >> 11) & 0x1F) * 255 / 31);
                        rgba[dr + 1] = (byte)(((v >> 5) & 0x3F) * 255 / 63);
                        rgba[dr + 2] = (byte)((v & 0x1F) * 255 / 31);
                        rgba[dr + 3] = 255;
                        dr += 4;
                    }
                    break;
                case 24:
                    for (int x = 0; x < meta.Width; x++)
                    {
                        int sp = sr + x * 3;
                        rgba[dr] = output[sp + 2];
                        rgba[dr + 1] = output[sp + 1];
                        rgba[dr + 2] = output[sp];
                        rgba[dr + 3] = 255;
                        dr += 4;
                    }
                    break;
                case 32:
                    for (int x = 0; x < meta.Width; x++)
                    {
                        int sp = sr + x * 4;
                        rgba[dr] = output[sp + 2];
                        rgba[dr + 1] = output[sp + 1];
                        rgba[dr + 2] = output[sp];
                        rgba[dr + 3] = 255;
                        dr += 4;
                    }
                    break;
            }
        }
        return rgba;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x20) return false;
        return TryReadMeta(s, 0, l, out _);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadMeta(s, 0, c.Limits, out var meta), "Invalid Vitamin SBI header.");
        byte[] rgba = DecodeAt(s, 0, meta, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(meta.Width, meta.Height, rgba)]));
    }
}

internal sealed class VitaminMfcImage() : ClassicImage("image.vitamin.mfc", "Vitamin MFC", "Vitamin", ".mfc")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x38 || l.MaxProbeBytes < 0x18) return false;
        Span<byte> h = stackalloc byte[0x18];
        s.ReadExactlyAt(0, h);
        if (!h[..4].SequenceEqual("MFC\n"u8)) return false;
        if (h[4] != 1 || h[5] != 0 || h[6] != 1 || h[7] != 4) return false;
        int alphaSize = I32(h, 12);
        if (alphaSize < 0x18 || alphaSize + 0x20L > s.Length) return false;
        return VitaminSbiImage.TryReadMeta(s, alphaSize, l, out _);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, 0x18, 0x18);
        int alphaSize = I32(h, 12);
        Require(alphaSize >= 0x18 && alphaSize + 0x20L <= s.Length, "Invalid MFC alpha size.");
        Require(VitaminSbiImage.TryReadMeta(s, alphaSize, c.Limits, out var sbi), "Invalid embedded SBI in MFC.");

        byte[] rgba = VitaminSbiImage.DecodeAt(s, alphaSize, sbi, c.Limits, c.CancellationToken);
        int alphaLen = checked((sbi.Width * sbi.Height + 1) / 2);
        byte[] alphaPacked = Bytes(s, 0x18, alphaSize - 0x18, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] alpha = new byte[alphaLen];
        UnpackRle(alphaPacked, alpha, c.CancellationToken);

        int pixelCount = sbi.Width * sbi.Height;
        for (int i = 0; i < pixelCount; i++)
        {
            if ((i & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int byteIdx = i >> 1;
            int nibble = (i & 1) == 0 ? (alpha[byteIdx] & 0x0F) : ((alpha[byteIdx] >> 4) & 0x0F);
            rgba[i * 4 + 3] = (byte)(nibble * 0x11);
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(sbi.Width, sbi.Height, rgba)]));
    }

    private static void UnpackRle(byte[] input, byte[] output, CancellationToken ct)
    {
        int src = 0, dst = 0;
        while (src < input.Length && dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int b = input[src++];
            if (b >= 0x80)
            {
                Require(src < input.Length, "Truncated MFC alpha RLE stream.");
                byte v = input[src++];
                int count = b & 0x7F;
                Require(dst + count <= output.Length, "MFC alpha RLE overflow.");
                output.AsSpan(dst, count).Fill(v);
                dst += count;
            }
            else
            {
                Require(src + b <= input.Length && dst + b <= output.Length, "Truncated MFC alpha literal run.");
                Buffer.BlockCopy(input, src, output, dst, b);
                src += b;
                dst += b;
            }
        }
    }
}
