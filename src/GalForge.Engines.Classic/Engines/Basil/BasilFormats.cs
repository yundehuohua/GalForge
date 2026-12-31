// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// Basil/AudioWHC.cs, ImageBCF.cs, ImageNG3.cs
namespace GalForge.Engines.Classic;

// BasiL MIF (ref ArcFormats/Basil/ArcMIF.cs)
public sealed class BasilMifArchiveFormat()
    : FixedRecordArchive("archive.basil.mif", "BasiL MIF", "BasiL", "MIF\0", 4, 8, 0x18, ".mif")
{
    protected override Item Record(byte[] t, int p, long data, IBinarySource s) =>
        new(Name(t.AsSpan(p, 0x10)), U32(t, p + 0x10), U32(t, p + 0x14));
}

public sealed class BasilBcfImageDecoder() : ClassicImage("image.basil.bcf", "BasiL BCF", "BasiL", ".bcf")
{
    private static readonly byte[] ShiftTable = [3, 4, 5, 6, 7];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("BCF\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 0x20 && s.Length >= 0x20 && Magic(s, "BCF\0"u8)
        && s.ReadUInt16LE(4) > 0 && s.ReadUInt16LE(6) > 0 && s.ReadUInt8(0xC) < 5 && s.ReadUInt8(0xD) < 5;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, 0x20, c.Limits.MaxMetadataBytes, c.CancellationToken);
        int w = U16(h, 4), ht = U16(h, 6), stride = I32(h, 8);
        int dShift = h[0xC], aShift = h[0xD];
        uint dOff = U32(h, 0x10), dbOff = U32(h, 0x14), aOff = U32(h, 0x18), abOff = U32(h, 0x1C);
        Require(dShift < 5 && aShift < 5 && stride >= w * 3);
        Pixels(w, ht, c.Limits);
        uint dataEnd = aOff == 0 ? (uint)s.Length : aOff;
        Require(dbOff < dataEnd && dOff < dbOff);
        byte[] dBits = Bytes(s, dbOff, Size(dataEnd - dbOff, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] dData = Bytes(s, dOff, Size(dbOff - dOff, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] bgr = new byte[Size((long)stride * ht, c.Limits.MaxDecodedImageBytes)];
        UnpackLz(dData, dBits, ShiftTable[dShift], bgr);

        if (aOff == 0)
            return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, ht, ClassicWave4Helper.Bgr24ToRgba(bgr, w, ht, stride, flipVertical: true))]));

        Require(abOff < s.Length && aOff < abOff);
        byte[] aBits = Bytes(s, abOff, Size(s.Length - abOff, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] aData = Bytes(s, aOff, Size(abOff - aOff, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] alpha = new byte[checked(w * ht)];
        UnpackLz(aData, aBits, ShiftTable[aShift], alpha);
        byte[] rgba = ClassicWave4Helper.Bgr24ToRgba(bgr, w, ht, stride, flipVertical: true);
        for (int y = 0; y < ht; y++)
        for (int x = 0; x < w; x++)
            rgba[(y * w + x) * 4 + 3] = alpha[(ht - 1 - y) * w + x];
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, ht, rgba)]));
    }

    private static void UnpackLz(byte[] data, byte[] bits, int shift, byte[] output)
    {
        int src = 0, dst = 0, bitSrc = 0;
        byte mask = 1;
        int lenMask = ~(-1 << shift);
        while (dst < output.Length)
        {
            Bounds(bitSrc, 1, bits.Length);
            if ((mask & bits[bitSrc]) != 0)
            {
                Bounds(src, 2, data.Length);
                ushort v = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(src, 2));
                src += 2;
                int count = (v & lenMask) + 3;
                int offset = (v >> shift) + 1;
                Require(offset <= dst, "BCF back-reference out of range.");
                for (int i = 0; i < count && dst < output.Length; i++)
                {
                    output[dst] = output[dst - offset];
                    dst++;
                }
            }
            else
            {
                Bounds(src, 1, data.Length);
                output[dst++] = data[src++];
            }
            mask <<= 1;
            if (mask == 0) { bitSrc++; mask = 1; }
        }
    }
}

public sealed class BasilNg3ImageDecoder() : ClassicImage("image.basil.ng3", "BasiL NG3", "BasiL", ".ng3")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("NG3\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 0xC && s.Length >= 0xC + 768 && Magic(s, "NG3\0"u8)
        && s.ReadUInt32LE(4) > 0 && s.ReadUInt32LE(8) > 0;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, 0xC, c.Limits.MaxMetadataBytes, c.CancellationToken);
        int w = (int)U32(h, 4), ht = (int)U32(h, 8);
        Pixels(w, ht, c.Limits);
        byte[] pal = Bytes(s, 0xC, 768, c.Limits.MaxMetadataBytes, c.CancellationToken);
        byte[] data = Bytes(s, 0xC + 768, Size(s.Length - (0xC + 768), c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        int stride = checked(w * 3);
        byte[] bgr = new byte[Size((long)stride * ht, c.Limits.MaxDecodedImageBytes)];
        int src = 0, dst = 0;
        while (dst < bgr.Length && src < data.Length)
        {
            byte ctl = data[src++];
            if (ctl == 1 && src < data.Length)
            {
                int ci = data[src++] * 3;
                if (dst + 3 <= bgr.Length) { bgr[dst++] = pal[ci]; bgr[dst++] = pal[ci + 1]; bgr[dst++] = pal[ci + 2]; }
            }
            else if (ctl == 2 && src + 1 < data.Length)
            {
                int ci = data[src++] * 3;
                int count = data[src++];
                for (int i = 0; i < count && dst + 3 <= bgr.Length; i++)
                { bgr[dst++] = pal[ci]; bgr[dst++] = pal[ci + 1]; bgr[dst++] = pal[ci + 2]; }
            }
            else
            {
                bgr[dst++] = ctl;
                for (int i = 0; i < 2 && src < data.Length && dst < bgr.Length; i++) bgr[dst++] = data[src++];
            }
        }
        Require(dst == bgr.Length, "Truncated NG3 image.");
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, ht, ClassicWave4Helper.Bgr24ToRgba(bgr, w, ht, stride, flipVertical: true))]));
    }
}

public sealed class BasilWhcAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.basil.whc";
    public string DisplayName => "BasiL WHC Audio";
    public string EngineFamily => "BasiL";
    public IReadOnlyList<string> KnownExtensions => [".whc"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (!Path.GetExtension(virtualName).Equals(".whc", StringComparison.OrdinalIgnoreCase) || limits.MaxProbeBytes < 0x12 || source.Length <= 0x12)
            return FormatProbeResult.NoMatch(FormatId);
        try
        {
            Span<byte> h = stackalloc byte[0x12];
            source.ReadExactlyAt(0, h);
            if (!TryParse(h, out _, out _, out _))
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.90, ["BasiL WHC PCM"]);
        }
        catch { return FormatProbeResult.NoMatch(FormatId); }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (source.Length <= 0x12)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "WHC stream too short.", virtualName);
            byte[] h = new byte[0x12];
            await source.ReadExactlyAtAsync(0, h, context.CancellationToken).ConfigureAwait(false);
            if (!TryParse(h, out uint rate, out int ch, out int bps))
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid WHC header.", virtualName);
            int pcmLen = Size(source.Length - 0x12, context.Limits.MaxMemoryCacheBytes);
            byte[] pcm = new byte[pcmLen];
            await source.ReadExactlyAtAsync(0x12, pcm, context.CancellationToken).ConfigureAwait(false);
            byte[] wav = ClassicWavHelper.CreatePcmWav(pcm, rate, ch, bps, context.Limits.MaxMemoryCacheBytes);
            return Result<DecodedAudio>.Ok(new DecodedAudio(wav, "wav", (int)rate, ch, bps, ".wav"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { return Failure<DecodedAudio>(ex, virtualName); }
    }

    private static bool TryParse(ReadOnlySpan<byte> h, out uint rate, out int ch, out int bps)
    {
        ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(h[..2]);
        ch = BinaryPrimitives.ReadUInt16LittleEndian(h.Slice(2, 2));
        rate = BinaryPrimitives.ReadUInt32LittleEndian(h.Slice(4, 4));
        uint avg = BinaryPrimitives.ReadUInt32LittleEndian(h.Slice(8, 4));
        ushort align = BinaryPrimitives.ReadUInt16LittleEndian(h.Slice(0xC, 2));
        bps = BinaryPrimitives.ReadUInt16LittleEndian(h.Slice(0xE, 2));
        return tag == 1 && ch is 1 or 2 && bps is 8 or 16 or 24 or 32
            && rate is >= 4000 and <= 192000 && align == ch * (bps / 8) && avg == rate * align;
    }
}
