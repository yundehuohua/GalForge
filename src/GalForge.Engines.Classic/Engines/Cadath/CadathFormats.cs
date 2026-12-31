// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// Cadath/AudioVWF.cs, ImageCGF.cs
using System.IO.Compression;
using System.Numerics;

namespace GalForge.Engines.Classic;

// Cadath KAR (ref ArcFormats/Cadath/ArcKAR.cs)
public sealed class CadathKarArchiveFormat()
    : FixedRecordArchive("archive.cadath.kar", "Cadath KAR", "Cadath", "KAR\0", 4, 12, 0x28, ".bin")
{
    protected override Item Record(byte[] t, int p, long data, IBinarySource s)
    {
        string entryName = Name(t.AsSpan(p, 0x20));
        long size = U32(t, p + 0x20), off = U32(t, p + 0x24);
        int div = entryName.EndsWith(".ns6", StringComparison.OrdinalIgnoreCase) ? 7
            : entryName.EndsWith(".ns5", StringComparison.OrdinalIgnoreCase) ? 13 : 0;
        if (div == 0) return new(entryName, off, size);
        byte key = (byte)(size / div);
        return new(entryName, off, size, size, ctx =>
        {
            byte[] buf = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes);
            for (int i = 0; i < buf.Length; i++) buf[i] ^= key;
            return buf;
        });
    }
}

internal static class CadathCrypto
{
    internal static void Decrypt(byte[] data, int offset, int length, uint seed = 0x3977141Bu)
    {
        if (length < 4)
            return;
        if (offset < 0 || length < 0 || offset + length > data.Length)
            throw new ArgumentOutOfRangeException(nameof(length));
        uint key = seed;
        int end = offset + (length & ~3);
        for (int i = offset; i < end; i += 4)
        {
            key = BitOperations.RotateLeft(key, 3);
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i, 4), v ^ key);
            key += seed;
        }
    }
}

public sealed class CadathCgfImageDecoder() : ClassicImage("image.cadath.cgf", "Cadath CGF", "Cadath", ".cgf")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("CGF\x1A"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 10 || s.Length < 10 || !Magic(s, "CGF\x1A"u8)) return false;
        int method = s.ReadUInt8(4), bpp = s.ReadUInt8(5);
        return method is >= 1 and <= 3 && bpp is 24 or 32 && s.ReadUInt16LE(6) > 0 && s.ReadUInt16LE(8) > 0;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, 10, c.Limits.MaxMetadataBytes, c.CancellationToken);
        int method = h[4], bpp = h[5], w = U16(h, 6), ht = U16(h, 8);
        Pixels(w, ht, c.Limits);
        int pxSize = bpp / 8;
        int planeLen = checked(w * ht);
        byte[] output = new byte[checked(planeLen * pxSize)];
        long pos = 10;
        for (int ch = 0; ch < pxSize; ch++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(pos, 4, s.Length);
            int chLen = I32(Bytes(s, pos, 4, 4, c.CancellationToken), 0);
            Require(chLen >= 4, "Invalid CGF channel length.");
            byte[] buf = Bytes(s, pos + 4, Size(chLen, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            pos = checked(pos + 4L + chLen);
            byte[] plane;
            if (method == 1)
            {
                CadathCrypto.Decrypt(buf, 0, buf.Length);
                plane = ClassicWave4Helper.ReadZlibBounded(buf, 4, buf.Length - 4, planeLen, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
            }
            else if (method == 2)
            {
                int unpLen = I32(buf, 0);
                Require(unpLen >= 0 && unpLen <= planeLen);
                plane = new byte[planeLen];
                int sr = 4, ds = 0; byte last = 0;
                while (ds < unpLen && sr < buf.Length)
                {
                    byte b = buf[sr++];
                    plane[ds++] = b;
                    if (b == last && sr < buf.Length)
                    {
                        int count = buf[sr++];
                        for (int i = 0; i < count && ds < unpLen; i++) plane[ds++] = b;
                    }
                    last = b;
                }
                Require(ds == unpLen, "Truncated CGF plane.");
            }
            else
            {
                plane = ClassicWave4Helper.ReadZlibBounded(buf, 4, buf.Length - 4, planeLen, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
                byte px = 0;
                for (int i = 0; i < plane.Length; i++) { px ^= plane[i]; plane[i] = px; }
            }
            for (int i = 0; i < planeLen; i++) output[i * pxSize + ch] = plane[i];
        }
        byte[] rgba = pxSize == 4
            ? ClassicWave4Helper.BgraToRgba(output, w, ht, w * 4)
            : ClassicWave4Helper.Bgr24ToRgba(output, w, ht, w * 3);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, ht, rgba)]));
    }
}

public sealed class CadathVwfAudioDecoder : IAudioDecoder
{
    private static readonly ushort[] QuantizeTable =
    [
        0x0007, 0x0008, 0x0009, 0x000A, 0x000B, 0x000C, 0x000D, 0x000E,
        0x0010, 0x0011, 0x0013, 0x0015, 0x0017, 0x0019, 0x001C, 0x001F,
        0x0022, 0x0025, 0x0029, 0x002D, 0x0032, 0x0037, 0x003C, 0x0042,
        0x0049, 0x0050, 0x0058, 0x0061, 0x006B, 0x0076, 0x0082, 0x008F,
        0x009D, 0x00AD, 0x00BE, 0x00D1, 0x00E6, 0x00FD, 0x0117, 0x0133,
        0x0151, 0x0173, 0x0198, 0x01C1, 0x01EE, 0x0220, 0x0256, 0x0292,
        0x02D4, 0x031C, 0x036C, 0x03C3, 0x0424, 0x048E, 0x0502, 0x0583,
        0x0610, 0x06AB, 0x0756, 0x0812, 0x08E0, 0x09C3, 0x0ABD, 0x0BD0,
        0x0CFF, 0x0E4C, 0x0FBA, 0x114C, 0x1307, 0x14EE, 0x1706, 0x1954,
        0x1BDC, 0x1EA5, 0x21B6, 0x2515, 0x28CA, 0x2CDF, 0x315B, 0x364B,
        0x3BB9, 0x41B2, 0x4844, 0x4F7E, 0x5771, 0x602F, 0x69CE, 0x7462, 0x7FFF,
    ];

    // VWF differs from Abogado ADP at index 3 (0 instead of -1).
    private static readonly sbyte[] IncrementTable = [-1, -1, -1, 0, 2, 4, 6, 8, -1, -1, -1, 0, 2, 4, 6, 8];

    public string FormatId => "audio.cadath.vwf";
    public string DisplayName => "Cadath VWF Audio";
    public string EngineFamily => "Cadath";
    public IReadOnlyList<string> KnownExtensions => [".vwf"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x23 || source.Length < 0x23)
            return FormatProbeResult.NoMatch(FormatId);
        try
        {
            if (source.ReadUInt32LE(0) != 0x1A465756)
                return FormatProbeResult.NoMatch(FormatId);
            int b1 = source.ReadInt32LE(0x13);
            int b2 = source.ReadInt32LE(0x17);
            if (b1 < 4 || b2 < 4 || 0x23L + b1 + b2 > source.Length)
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.96, ["Cadath VWF ADPCM"]);
        }
        catch { return FormatProbeResult.NoMatch(FormatId); }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (source.Length < 0x23)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "VWF stream too short.", virtualName);
            byte[] header = new byte[0x23];
            await source.ReadExactlyAtAsync(0, header, context.CancellationToken).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4)) != 0x1A465756)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid VWF magic.", virtualName);

            int unpackedLen = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(5, 4));
            uint sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0xD, 4));
            short init = BinaryPrimitives.ReadInt16LittleEndian(header.AsSpan(0x11, 2));
            int b1Len = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0x13, 4));
            int b2Len = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0x17, 4));
            if (unpackedLen <= 0 || (unpackedLen & 1) != 0 || sampleRate == 0 || b1Len < 4 || b2Len < 4)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid VWF header fields.", virtualName);

            int payloadLen = Size(checked((long)b1Len + b2Len), context.Limits.MaxMemoryCacheBytes);
            Bounds(0x23, payloadLen, source.Length);
            byte[] data = new byte[payloadLen];
            await source.ReadExactlyAtAsync(0x23, data, context.CancellationToken).ConfigureAwait(false);
            CadathCrypto.Decrypt(data, 0, b1Len);

            int sampleCount = unpackedLen >> 1;
            int outLen = Size(unpackedLen, context.Limits.MaxMemoryCacheBytes);
            byte[] bits1 = new byte[Size((sampleCount + 7) >> 3, context.Limits.MaxMemoryCacheBytes)];
            byte[] bits2 = new byte[Size((sampleCount + 1) >> 1, context.Limits.MaxMemoryCacheBytes)];
            using (var z1 = new ZLibStream(new MemoryStream(data, 4, b1Len - 4, false), CompressionMode.Decompress))
                ReadUpTo(z1, bits1);
            using (var z2 = new ZLibStream(new MemoryStream(data, b1Len + 4, b2Len - 4, false), CompressionMode.Decompress))
                ReadUpTo(z2, bits2);

            short[] decoded = new short[sampleCount];
            int src = 0;
            int sample = init;
            int quantIdx = 0;
            byte packed = 0;
            bool odd = false;
            ushort quant = QuantizeTable[0];
            for (int i = 0; i < sampleCount; i++)
            {
                int v;
                if (odd)
                    v = packed & 0x0F;
                else
                {
                    if (src >= bits2.Length) break;
                    packed = bits2[src++];
                    v = packed >> 4;
                }
                quantIdx = Math.Clamp(quantIdx + IncrementTable[v], 0, 0x58);
                int step = quant >> 3;
                if ((v & 4) != 0) step += quant;
                if ((v & 2) != 0) step += quant >> 1;
                if ((v & 1) != 0) step += quant >> 2;
                sample = v < 8 ? Math.Min(0x7FFF, sample + step) : Math.Max(-32768, sample - step);
                quant = QuantizeTable[quantIdx];
                decoded[i] = (short)sample;
                odd = !odd;
            }

            byte[] pcm = new byte[outLen];
            byte bit = 0x80;
            int signIdx = 0;
            for (int i = 0; i < sampleCount; i++)
            {
                short s = Math.Max(decoded[i], (short)0);
                if (signIdx < bits1.Length && (bit & bits1[signIdx]) != 0)
                    s = (short)-s;
                BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2, 2), s);
                bit >>= 1;
                if (bit == 0) { signIdx++; bit = 0x80; }
            }

            byte[] wav = ClassicWavHelper.CreatePcmWav(pcm, sampleRate, 1, 16, context.Limits.MaxMemoryCacheBytes);
            return Result<DecodedAudio>.Ok(new DecodedAudio(wav, "wav", (int)sampleRate, 1, 16, ".wav"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { return Failure<DecodedAudio>(ex, virtualName); }
    }

    private static void ReadUpTo(Stream s, byte[] buf)
    {
        int offset = 0;
        while (offset < buf.Length)
        {
            int n = s.Read(buf, offset, buf.Length - offset);
            if (n <= 0) break;
            offset += n;
        }
    }
}
