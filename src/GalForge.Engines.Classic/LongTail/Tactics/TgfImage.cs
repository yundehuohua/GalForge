// Format references (MIT): GARbro-Mod ArcFormats/Tactics/ImageTGF.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class TacticsTgfImage() : ClassicImage("image.tactics.tgf", "Tactics TGF", "Tactics", ".tgf")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 12 || l.MaxProbeBytes < 12) return false;
        uint bmpSize = s.ReadUInt32LE(0);
        int chunkSize = s.ReadInt32LE(4);
        if (bmpSize is < 54 or > 0xFFFFFF || chunkSize <= 0 || chunkSize > 0x10000 || bmpSize < chunkSize)
            return false;
        if (bmpSize > l.MaxMemoryCacheBytes) return false;
        try
        {
            int probeOut = (int)Math.Max(30, Math.Min(bmpSize, chunkSize + 2L));
            int readIn = (int)Math.Min(s.Length - 8, Math.Max(64L, l.MaxProbeBytes - 8L));
            byte[] input = s.ReadBytesAt(8, readIn);
            byte[] prefix = Unpack(input, probeOut, chunkSize, default, allowPartial: true);
            return Wave7Batch1Helper.IsValidBmpHeader(prefix, bmpSize, l);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
        {
            return false;
        }
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        uint bmpSize = s.ReadUInt32LE(0);
        int chunkSize = s.ReadInt32LE(4);
        Require(bmpSize is >= 54 and <= 0xFFFFFF && chunkSize is > 0 and <= 0x10000 && bmpSize >= chunkSize,
            "Invalid Tactics TGF header.");
        long max = Math.Min(c.Limits.MaxMemoryCacheBytes, c.Limits.MaxExtractionBytes);
        int outLen = Size(bmpSize, max);
        byte[] input = Bytes(s, 8, s.Length - 8, max, c.CancellationToken);
        byte[] bmp = Unpack(input, outLen, chunkSize, c.CancellationToken, allowPartial: false);
        Require(Wave7Batch1Helper.IsValidBmpHeader(bmp, bmp.Length, c.Limits), "TGF payload is not a valid BMP.");
        var (w, h, rgba) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private static byte[] Unpack(byte[] input, int outSize, int chunkSize, CancellationToken ct, bool allowPartial)
    {
        byte[] output = new byte[outSize];
        int src = 0, dst = 0;
        while (dst < outSize)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (src >= input.Length)
            {
                if (allowPartial) break;
                throw new EndOfStreamException("Truncated TGF stream.");
            }
            int code = input[src++];
            if (code == 0)
            {
                if (src >= input.Length)
                {
                    if (allowPartial) break;
                    throw new EndOfStreamException("Truncated TGF literal count.");
                }
                int count = Math.Min(input[src++], outSize - dst);
                if (src + count > input.Length)
                {
                    if (allowPartial) { count = input.Length - src; }
                    else throw new EndOfStreamException("Truncated TGF literal bytes.");
                }
                Buffer.BlockCopy(input, src, output, dst, count);
                src += count;
                dst += count;
            }
            else if (code == 1)
            {
                if (src >= input.Length)
                {
                    if (allowPartial) break;
                    throw new EndOfStreamException("Truncated TGF chunk count.");
                }
                int count = Math.Min(input[src++] * chunkSize, outSize - dst);
                if (src + count > input.Length)
                {
                    if (allowPartial) { count = input.Length - src; }
                    else throw new EndOfStreamException("Truncated TGF literal chunks.");
                }
                Buffer.BlockCopy(input, src, output, dst, count);
                src += count;
                dst += count;
            }
            else
            {
                if (dst + chunkSize > outSize)
                {
                    if (allowPartial)
                    {
                        int rem = Math.Min(outSize - dst, input.Length - src);
                        if (rem > 0) Buffer.BlockCopy(input, src, output, dst, rem);
                    }
                    break;
                }
                if (src + chunkSize > input.Length)
                {
                    if (allowPartial) break;
                    throw new EndOfStreamException("Truncated TGF repeat chunk.");
                }
                Buffer.BlockCopy(input, src, output, dst, chunkSize);
                src += chunkSize;
                int patternPos = dst;
                dst += chunkSize;
                for (int i = 1; i < code && dst + chunkSize <= outSize; i++)
                {
                    Buffer.BlockCopy(output, patternPos, output, dst, chunkSize);
                    dst += chunkSize;
                }
            }
        }
        return output;
    }
}
