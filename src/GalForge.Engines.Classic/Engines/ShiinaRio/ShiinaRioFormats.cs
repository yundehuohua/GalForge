// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// ShiinaRio/AudioPAD.cs
namespace GalForge.Engines.Classic;

// ShiinaRio WARC 1.0 archive (ref ArcFormats/ShiinaRio/ArcWARC1.0.cs)
public sealed class ShiinaRioWar0ArchiveFormat()
    : ClassicArchive("archive.shiinario.war10", "ShiinaRio WARC 1.0", "ShiinaRio", ".war", ".warc")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("WARC 1.0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x24 || l.MaxProbeBytes < 12 || !Magic(s, "WARC 1.0"u8)) return false;
        uint indexOff = s.ReadUInt32LE(8);
        if (indexOff < 12 || indexOff + 0x18L > s.Length) return false;
        byte[] first = new byte[0x18];
        s.ReadExactlyAt(indexOff, first);
        for (int i = 0; i < first.Length; i += 2) { first[i] ^= 0xFE; first[i + 1] ^= 0xE5; }
        uint off = U32(first, 0x10), size = U32(first, 0x14);
        return off >= 12 && (long)off + size <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint indexOff = s.ReadUInt32LE(8);
        Require(indexOff >= 12 && indexOff < s.Length, "Invalid WARC 1.0 index offset.");
        int indexLen = Size(Math.Min(0xC000L, s.Length - indexOff), c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, indexOff, indexLen, c.Limits.MaxIndexBytes, c.CancellationToken);
        int count = index.Length / 0x18;
        Require(count > 0 && count <= c.Limits.MaxEntryCount, "Invalid WARC 1.0 entry count.");
        for (int i = 0; i + 1 < index.Length; i += 2)
        {
            index[i] ^= 0xFE;
            index[i + 1] ^= 0xE5;
        }
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x18;
            long off = U32(index, p + 0x10);
            long size = U32(index, p + 0x14);
            string entryName = Wave6Batch5Helper.SanitizeName(NameLenient(index.AsSpan(p, 0x10)), string.Empty);
            if (entryName.Length == 0 && off == 0 && size == 0) continue;
            Require(entryName.Length > 0, "Empty WARC 1.0 entry name.");
            Bounds(off, size, s.Length);
            bool packed = size >= 8 && Magic(s, "Ylz"u8, off);
            long unpacked = packed ? s.ReadUInt32LE(off + 4) : size;
            long capturedOff = off, capturedSize = size, capturedUnpacked = unpacked;
            if (packed)
            {
                items.Add(new(entryName, capturedOff, capturedSize, capturedUnpacked, ctx =>
                {
                    byte[] raw = Bytes(s, capturedOff + 8, capturedSize - 8, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return UnpackYlz16(raw, Size(capturedUnpacked, ctx.Limits.MaxMemoryCacheBytes), ctx.CancellationToken);
                }));
            }
            else
            {
                items.Add(new(entryName, capturedOff, capturedSize));
            }
        }
        return items;
    }

    private static byte[] UnpackYlz16(byte[] input, int unpackedSize, CancellationToken ct)
    {
        for (int i = 0; i < input.Length; i++) input[i] ^= 0xE6;
        int src = 0, ctl = 0, bitCount = 0;

        int GetCtlBit()
        {
            int bit = ctl & 1;
            ctl >>= 1;
            if (--bitCount <= 0)
            {
                Bounds(src, 2, input.Length);
                ctl = U16(input, src);
                src += 2;
                bitCount = 16;
            }
            return bit;
        }

        _ = GetCtlBit();
        byte[] output = new byte[unpackedSize];
        int dst = 0, iter = 0;
        while (dst < unpackedSize)
        {
            if ((++iter & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            if (GetCtlBit() != 0)
            {
                Require(src < input.Length, "Truncated YLZ16 literal stream.");
                output[dst++] = input[src++];
            }
            else
            {
                int offset, count;
                if (GetCtlBit() == 0)
                {
                    count = ((GetCtlBit() << 1) | GetCtlBit()) + 2;
                    Require(src < input.Length, "Truncated YLZ16 short match.");
                    offset = input[src++] | -0x100;
                }
                else
                {
                    Bounds(src, 2, input.Length);
                    byte lo = input[src++], hi = input[src++];
                    offset = lo | ((hi & ~7) << 5) | -0x2000;
                    count = hi & 7;
                    if (count == 0)
                    {
                        Require(src < input.Length, "Truncated YLZ16 long match length.");
                        count = input[src++];
                        if (count == 0) break;
                        count += 9;
                    }
                    else count += 2;
                }
                int from = dst + offset;
                Require(from >= 0 && from < dst && count <= unpackedSize - dst, "Invalid YLZ16 back-reference.");
                for (int k = 0; k < count; k++)
                    output[dst + k] = output[from + k];
                dst += count;
            }
        }
        return output;
    }
}

public sealed class ShiinaRioPadAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.shiinario.pad";
    public string DisplayName => "ShiinaRio PAD Audio";
    public string EngineFamily => "ShiinaRio";
    public IReadOnlyList<string> KnownExtensions => [".pad"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x2C || source.Length < 0x2C)
            return FormatProbeResult.NoMatch(FormatId);
        try
        {
            if (source.ReadUInt32LE(0) != 0x00444150) // "PAD\0"
                return FormatProbeResult.NoMatch(FormatId);
            int ch = source.ReadUInt16LE(0x16);
            int pcmSize = source.ReadInt32LE(0x28);
            if (ch is < 1 or > 2 || pcmSize < 0)
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.96, ["ShiinaRio PAD ADPCM"]);
        }
        catch { return FormatProbeResult.NoMatch(FormatId); }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (source.Length < 0x2C)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "PAD stream too short.", virtualName);
            byte[] header = new byte[0x2C];
            await source.ReadExactlyAtAsync(0, header, context.CancellationToken).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4)) != 0x00444150)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid PAD magic.", virtualName);

            int channels = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(0x16, 2));
            uint sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x18, 4));
            int pcmSize = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0x28, 4));
            if (channels is < 1 or > 2 || sampleRate == 0 || pcmSize < 0)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid PAD header fields.", virtualName);

            byte[] input = new byte[Size(source.Length - 0x2C, context.Limits.MaxMemoryCacheBytes)];
            await source.ReadExactlyAtAsync(0x2C, input, context.CancellationToken).ConfigureAwait(false);

            int totalOut = Size(checked((long)0x2C + pcmSize), context.Limits.MaxMemoryCacheBytes);
            byte[] wav = new byte[totalOut];
            Buffer.BlockCopy(header, 0, wav, 0, 0x2C);
            "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4, 4), checked((uint)(pcmSize + 0x24)));

            double[] f0 = [0.0, 0.9375, 1.796875, 1.53125, 1.90625];
            double[] f1 = [0.0, 0.0, -0.8125, -0.859375, -0.9375];
            double[] leftSamples = new double[28];
            double[] rightSamples = new double[28];
            double lPrev1 = 0, lPrev2 = 0, rPrev1 = 0, rPrev2 = 0;

            int src = 0;
            int dst = 0x2C;
            int outEnd = 0x2C + pcmSize;
            while (src < input.Length && dst < outEnd)
            {
                byte marker = input[src++];
                if (marker == 0xFF)
                    break;
                if (src >= input.Length)
                    return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Truncated PAD block.", virtualName);
                int c0 = input[src++];
                int filtL = Math.Clamp(c0 >> 4, 0, 4);
                int shiftL = c0 & 0x0F;
                int filtR = 0, shiftR = 0;
                if (channels == 2)
                {
                    if (src + 2 > input.Length)
                        return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Truncated stereo PAD block header.", virtualName);
                    int next = input[src + 1];
                    shiftR = next & 0x0F;
                    filtR = Math.Clamp(next >> 4, 0, 4);
                    src += 2;
                }
                if (src + 14 * channels > input.Length)
                    return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Truncated PAD block payload.", virtualName);

                for (int i = 0; i < 14; i++)
                {
                    int b = input[src++];
                    int s0 = (b & 0x0F) << 12;
                    if ((s0 & 0x8000) != 0) s0 |= ~0xFFFF;
                    int s1 = (b & 0xF0) << 8;
                    if ((s1 & 0x8000) != 0) s1 |= ~0xFFFF;
                    leftSamples[i * 2] = s0 >> shiftL;
                    leftSamples[i * 2 + 1] = s1 >> shiftL;
                }
                if (channels == 2)
                {
                    for (int i = 0; i < 14; i++)
                    {
                        int b = input[src++];
                        int s0 = (b & 0x0F) << 12;
                        if ((s0 & 0x8000) != 0) s0 |= ~0xFFFF;
                        int s1 = (b & 0xF0) << 8;
                        if ((s1 & 0x8000) != 0) s1 |= ~0xFFFF;
                        rightSamples[i * 2] = s0 >> shiftR;
                        rightSamples[i * 2 + 1] = s1 >> shiftR;
                    }
                }
                for (int i = 0; i < 28 && dst + 2 <= outEnd; i++)
                {
                    double lVal = leftSamples[i] + lPrev1 * f0[filtL] + lPrev2 * f1[filtL];
                    lPrev2 = lPrev1;
                    lPrev1 = lVal;
                    BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(dst, 2), (short)Math.Clamp(lVal + 0.5, short.MinValue, short.MaxValue));
                    dst += 2;
                    if (channels == 2 && dst + 2 <= outEnd)
                    {
                        double rVal = rightSamples[i] + rPrev1 * f0[filtR] + rPrev2 * f1[filtR];
                        rPrev2 = rPrev1;
                        rPrev1 = rVal;
                        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(dst, 2), (short)Math.Clamp(rVal + 0.5, short.MinValue, short.MaxValue));
                        dst += 2;
                    }
                }
            }

            return Result<DecodedAudio>.Ok(new DecodedAudio(wav, "wav", (int)sampleRate, channels, 16, ".wav"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { return Failure<DecodedAudio>(ex, virtualName); }
    }
}
