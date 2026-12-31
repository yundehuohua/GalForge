// Format reference (MIT): GARbro-Mod ArcFormats/Scoop/ImageSCP.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class ScoopScpImage()
    : ClassicImage("image.scoop.scp", "Scoop SCP Bitmap", "Scoop", ".scp")
{
    private const uint DefaultHeaderKey = 0x65641538u;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("SCPz"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 12 || l.MaxProbeBytes < 12 || !Magic(s, "SCPz"u8))
            return false;
        uint length = s.ReadUInt32LE(4) ^ DefaultHeaderKey;
        long maxLen = Math.Min(l.MaxMemoryCacheBytes, checked(l.MaxDecodedImageBytes + 0x10000L));
        if (length < 0x36 || length > maxLen)
            return false;
        int probeLen = (int)Math.Min(s.Length - 8, Math.Min(l.MaxProbeBytes - 8, 256));
        if (probeLen < 4) return false;
        byte[] sample = s.ReadBytesAt(8, probeLen);
        byte[] header = new byte[0x36];
        int produced = Unpack(sample, header, allowTruncated: true, CancellationToken.None);
        return produced >= 30 && Wave7Batch1Helper.IsValidBmpHeader(header.AsSpan(0, produced), length, l);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        uint length = s.ReadUInt32LE(4) ^ DefaultHeaderKey;
        long maxLen = Math.Min(c.Limits.MaxMemoryCacheBytes, checked(c.Limits.MaxDecodedImageBytes + 0x10000L));
        Require(length >= 0x36, "Invalid SCP unpacked size.");
        int outLen = Size(length, maxLen);
        byte[] packed = Bytes(s, 8, s.Length - 8, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] bmp = new byte[outLen];
        int produced = Unpack(packed, bmp, allowTruncated: false, c.CancellationToken);
        Require(produced >= 0x36 && bmp[0] == (byte)'B' && bmp[1] == (byte)'M', "Decompressed SCP stream is not a BMP.");
        var (w, h, rgba) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    internal static int Unpack(ReadOnlySpan<byte> input, byte[] output, bool allowTruncated, CancellationToken ct)
    {
        uint bits = 0;
        int src = 0;
        int dst = 0;
        byte v = 0x7F;
        byte x = 0;

        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            uint ctl = bits >> 31;
            bits <<= 1;
            if (bits == 0)
            {
                if (src + 4 > input.Length)
                {
                    if (allowTruncated) return dst;
                    throw new EndOfStreamException("Truncated SCP control word.");
                }
                bits = U32(input, src);
                src += 4;
                continue;
            }
            if (ctl == 0)
            {
                if (src >= input.Length)
                {
                    if (allowTruncated) return dst;
                    throw new EndOfStreamException("Truncated SCP literal byte.");
                }
                x = v;
                v ^= input[src++];
                output[dst++] = v;
            }
            else
            {
                if (src + 2 > input.Length)
                {
                    if (allowTruncated) return dst;
                    throw new EndOfStreamException("Truncated SCP match token.");
                }
                ushort z = BinaryPrimitives.ReadUInt16LittleEndian(input.Slice(src, 2));
                src += 2;
                z = unchecked((ushort)(z + (ushort)bits));
                int count = (z >> 12) & 0x0F;
                if (count == 0)
                {
                    if (src >= input.Length)
                    {
                        if (allowTruncated) return dst;
                        throw new EndOfStreamException("Truncated SCP extended match count.");
                    }
                    count = (x + input[src++]) & 0xFF;
                    if (count == 0)
                        break;
                    count += 15;
                }
                int offset = ~(z & 0xFFF);
                int copySrc = dst + offset;
                if (allowTruncated && (copySrc < 0 || copySrc >= dst))
                    return dst;
                count = Math.Min(count + 2, output.Length - dst);
                Wave7Batch1Helper.CopyOverlapped(output, copySrc, dst, count);
                dst += count;
            }
        }
        return dst;
    }
}
