namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room decoder for GLib2 <c>PGX\0</c> images with optional <c>GMS\0</c> metadata block
/// and GLib inverted-nibble LZSS compression.
/// </summary>
public sealed class Glib2PgxImageDecoder() : ClassicImage("image.glib2.pgx", "GLib2 PGX", "GLib2", ".pgx")
{
    private const int HeaderSize = 0x20;
    private const int GmsHeaderSize = 0x10;
    private const int HasGmsFlag = 0x1000;

    private static ReadOnlySpan<byte> PgxMagic => "PGX\0"u8;
    private static ReadOnlySpan<byte> GmsMagic => "GMS\0"u8;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        Extension(name)
        && limits.MaxProbeBytes >= HeaderSize
        && s.Length >= HeaderSize
        && Magic(s, PgxMagic)
        && s.ReadUInt32LE(8) > 0
        && s.ReadUInt32LE(12) > 0;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] header = Bytes(s, 0, HeaderSize, c.Limits.MaxMetadataBytes, c.CancellationToken);
        int width = Size(U32(header, 8), c.Limits.MaxImageDimension);
        int height = Size(U32(header, 12), c.Limits.MaxImageDimension);
        int flags0 = U16(header, 0x10);
        int flags1 = U16(header, 0x12);
        int declaredPacked = Size(U32(header, 0x14), c.Limits.MaxMemoryCacheBytes);
        int bpp = (flags0 & 1) == 0 ? 24 : 32;
        int pixelBytes = Pixels(width, height, c.Limits);

        long payloadStart = HeaderSize;
        int gmsUnpacked = 0;
        if ((flags1 & HasGmsFlag) != 0)
        {
            Bounds(payloadStart, GmsHeaderSize, s.Length);
            payloadStart += GmsHeaderSize;
        }

        long payloadLen = s.Length - payloadStart;
        int payloadSize = Size(payloadLen, c.Limits.MaxMemoryCacheBytes);
        Size(checked((long)payloadSize + pixelBytes), c.Limits.MaxMemoryCacheBytes);

        byte[] payload = Bytes(s, payloadStart, payloadSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        int src = 0;
        if ((flags1 & HasGmsFlag) != 0)
        {
            byte[] gmsHeader = Bytes(s, HeaderSize, GmsHeaderSize, c.Limits.MaxMetadataBytes, c.CancellationToken);
            (gmsHeader[13], gmsHeader[9]) = (gmsHeader[9], gmsHeader[13]);
            (gmsHeader[15], gmsHeader[11]) = (gmsHeader[11], gmsHeader[15]);
            (gmsHeader[4], gmsHeader[8]) = (gmsHeader[8], gmsHeader[4]);
            (gmsHeader[6], gmsHeader[10]) = (gmsHeader[10], gmsHeader[6]);
            Require(gmsHeader.AsSpan(0, 4).SequenceEqual(GmsMagic), "Invalid PGX GMS header.");
            gmsUnpacked = Size(I32(gmsHeader, 12), c.Limits.MaxMemoryCacheBytes);
            Size(checked((long)payloadSize + gmsUnpacked), c.Limits.MaxMemoryCacheBytes);
            LzssSkip(payload, ref src, payload.Length, gmsUnpacked, c.CancellationToken);
        }

        int remaining = payload.Length - src;
        if (declaredPacked > 0)
        {
            Require(remaining >= declaredPacked, "Truncated PGX compressed payload.");
        }

        int payloadEnd = declaredPacked > 0 ? checked(src + declaredPacked) : payload.Length;
        byte[] pixels = new byte[pixelBytes];
        LzssUnpack(payload, ref src, payloadEnd, pixels,
            allowCleanEof: payloadEnd == payload.Length, c.CancellationToken);

        int channels = bpp == 32 ? 4 : 3;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if ((i & 0xFFFF) == 0 && i > 0)
                c.CancellationToken.ThrowIfCancellationRequested();
            byte b = pixels[i];
            byte g = pixels[i + 1];
            byte r = pixels[i + 2];
            byte a = channels == 4 ? pixels[i + 3] : (byte)255;
            pixels[i] = r;
            pixels[i + 1] = g;
            pixels[i + 2] = b;
            pixels[i + 3] = a;
        }

        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, pixels,
            metadata: new Dictionary<string, string>
            {
                ["pgx.bpp"] = bpp.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["pgx.flags"] = $"0x{flags1:X4}",
                ["pgx.hasGms"] = ((flags1 & HasGmsFlag) != 0) ? "true" : "false"
            })]));
    }

    private static void LzssSkip(byte[] input, ref int src, int inputEnd, int outputLength, CancellationToken ct) =>
        LzssCore(input, ref src, inputEnd, output: null, outputLength, ct);

    private static void LzssUnpack(byte[] input, ref int src, int inputEnd, byte[] output,
        bool allowCleanEof, CancellationToken ct) =>
        LzssCore(input, ref src, inputEnd, output, output.Length, ct, allowCleanEof);

    private static void LzssCore(byte[] input, ref int src, int inputEnd, byte[]? output, int outputLength,
        CancellationToken ct, bool allowCleanEof = false)
    {
        Require(outputLength >= 0);
        Require(src >= 0 && inputEnd >= src && inputEnd <= input.Length, "Invalid PGX LZSS input range.");
        byte[] frame = new byte[0x1000];
        int framePos = 0xFEE;
        int dst = 0;
        int ctl = 2;
        int iter = 0;

        while (dst < outputLength)
        {
            if ((++iter & 0x3FFF) == 0)
                ct.ThrowIfCancellationRequested();
            ctl >>= 1;
            if (ctl == 1)
            {
                if (src >= inputEnd)
                {
                    if (allowCleanEof) break;
                    Require(false, "Truncated PGX LZSS control stream.");
                }

                ctl = input[src++] | 0x100;
            }

            if ((ctl & 1) != 0)
            {
                if (src >= inputEnd)
                {
                    if (allowCleanEof) break;
                    Require(false, "Truncated PGX LZSS literal stream.");
                }

                byte b = input[src++];
                frame[framePos++ & 0xFFF] = b;
                if (output is not null)
                {
                    output[dst] = b;
                }

                dst++;
            }
            else
            {
                if (src + 2 > inputEnd)
                {
                    if (allowCleanEof && src == inputEnd) break;
                    Require(false, "Truncated PGX LZSS match stream.");
                }

                int lo = input[src++];
                int hi = input[src++];
                int offset = ((hi & 0xF0) << 4) | lo;
                int count = (~hi & 0xF) + 3;
                Require(count <= outputLength - dst, "PGX LZSS match exceeds output buffer.");
                while (count-- > 0)
                {
                    byte v = frame[offset++ & 0xFFF];
                    frame[framePos++ & 0xFFF] = v;
                    if (output is not null)
                    {
                        output[dst] = v;
                    }

                    dst++;
                }
            }
        }

        Require(allowCleanEof || dst == outputLength, "Truncated PGX LZSS output stream.");
    }
}
