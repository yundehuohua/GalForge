// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// Ivory/AudioCTRK.cs, ArcPX.cs, ImageMMD.cs, ImageMOE.cs
namespace GalForge.Engines.Classic;

// Ivory archive & images
public sealed class IvoryPxArchiveFormat()
    : ClassicArchive("archive.ivory.px", "Ivory fPX", "Ivory", ".px")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("fPX "u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 16 || s.Length < 20) return false;
        if (!Magic(s, "fPX "u8)) return false;
        if (s.ReadUInt32LE(4) != s.Length) return false;
        if (!Magic(s, "cTRK"u8, 8)) return false;
        uint firstSize = s.ReadUInt32LE(12);
        return firstSize >= 12 && checked(8L + firstSize) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        string baseName = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrEmpty(baseName)) baseName = "track";
        long offset = 8;
        while (offset < s.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            if (offset + 12 > s.Length || !Magic(s, "cTRK"u8, offset)) break;
            uint size = s.ReadUInt32LE(offset + 4);
            Require(size >= 12, "Invalid cTRK chunk size.");
            Bounds(offset, size, s.Length);
            int num = s.ReadInt32LE(offset + 8);
            yield return new Item($"{baseName}#{num:D4}.trk", offset, size);
            offset = checked(offset + size);
        }
    }
}

public sealed class IvoryMmdImageDecoder()
    : ClassicImage("image.ivory.mmd", "Ivory MMD", "Ivory", ".mmd")
{
    private static readonly byte[] ShiftTable =
    [
        0, 0, 0, 0, 1, 1, 2, 2, 2, 4, 4, 4, 8, 8, 8, 16,
        0, 2, 4, 8, 0, 2, 0, 2, 4, 0, 2, 4, 0, 2, 4, 0
    ];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("MMD\x1A"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 0x18 || s.Length < 0x18) return false;
        if (!Magic(s, "MMD\x1A"u8)) return false;
        int w = s.ReadUInt16LE(4);
        int h = s.ReadUInt16LE(6);
        int size1 = s.ReadInt32LE(8);
        int size2 = s.ReadInt32LE(0x0C);
        int size3 = s.ReadInt32LE(0x10);
        int colors = s.ReadInt32LE(0x14);
        if (w == 0 || (w & 3) != 0 || h == 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        if (size1 <= 0 || size2 <= size1 || size3 <= 0 || colors <= 0 || colors > 0x100) return false;
        return checked(0x18L + size2 + size3 + (long)colors * 3L) <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = s.ReadUInt16LE(4);
        int h = s.ReadUInt16LE(6);
        int size1 = Size(s.ReadInt32LE(8), c.Limits.MaxMemoryCacheBytes);
        int size2 = Size(s.ReadInt32LE(0x0C), c.Limits.MaxMemoryCacheBytes);
        int size3 = Size(s.ReadInt32LE(0x10), c.Limits.MaxMemoryCacheBytes);
        int colors = s.ReadInt32LE(0x14);
        Require(size2 > size1 && colors is > 0 and <= 0x100, "Invalid MMD header fields.");
        int rgbaSize = Pixels(w, h, c.Limits);
        int pixelCount = checked(w * h);

        byte[] buf1 = Bytes(s, 0x18, size1, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] buf2 = Bytes(s, 0x18L + size1, size2 - size1, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] lit = Bytes(s, 0x18L + size2, size3, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] pal = new byte[0x300];
        byte[] rawPal = Bytes(s, 0x18L + size2 + size3, colors * 3L, 0x300, c.CancellationToken);
        Buffer.BlockCopy(rawPal, 0, pal, 0, rawPal.Length);

        byte[] pixels = new byte[pixelCount];
        int cols = w / 4;
        byte[] line = new byte[cols];
        int mask = 0x80;
        int b1 = 0, b2 = 0, litPos = 0, dst = 0;

        for (int y = 0; y < h; y++)
        {
            if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            for (int x = 0; x < cols; x++)
            {
                Require(b1 < buf1.Length, "Truncated MMD mask stream.");
                if ((mask & buf1[b1]) != 0)
                {
                    Require(b2 < buf2.Length, "Truncated MMD diff stream.");
                    line[x] ^= buf2[b2++];
                }
                mask >>= 1;
                if (mask == 0)
                {
                    mask = 0x80;
                    b1++;
                }
                byte p = line[x];
                int q = p >> 4;
                for (int j = 0; j < 2; j++)
                {
                    if (q != 0)
                    {
                        int off = ShiftTable[q + 16] + w * ShiftTable[q];
                        int src = dst - off;
                        Require(src >= 0 && dst + 2 <= pixels.Length, "Invalid MMD backref.");
                        pixels[dst++] = pixels[src];
                        pixels[dst++] = pixels[src + 1];
                    }
                    else
                    {
                        Require(litPos + 2 <= lit.Length && dst + 2 <= pixels.Length, "Truncated MMD literals.");
                        pixels[dst++] = lit[litPos++];
                        pixels[dst++] = lit[litPos++];
                    }
                    q = p & 0x0F;
                }
            }
        }

        byte[] rgba = new byte[rgbaSize];
        for (int i = 0; i < pixelCount; i++)
        {
            int po = pixels[i] * 3;
            int d = i * 4;
            rgba[d] = pal[po];
            rgba[d + 1] = pal[po + 1];
            rgba[d + 2] = pal[po + 2];
            rgba[d + 3] = 255;
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

public sealed class IvoryMoeImageDecoder()
    : ClassicImage("image.ivory.moe", "Ivory MOE/SHW", "Ivory", ".moe", ".shw")
{
    private static bool IsShw(string name) =>
        Path.GetExtension(name).Equals(".shw", StringComparison.OrdinalIgnoreCase);

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || l.MaxProbeBytes < 4 || s.Length < 6) return false;
        if (Wave6Batch3Helper.HasStandardMediaOrArchiveMagic(s, l)) return false;
        int w = s.ReadUInt16LE(0);
        int h = s.ReadUInt16LE(2);
        if (w == 0 || w > 800 || h == 0 || h > 600 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        int pixelSize = IsShw(name) ? 1 : 3;
        long total = (long)w * h;
        if (total * pixelSize < (s.Length - 4) / 10) return false;
        if (s.Length <= l.MaxProbeBytes)
        {
            byte[] data = s.ReadBytesAt(4, (int)(s.Length - 4));
            return ValidateRle(data, total, pixelSize);
        }
        return true;
    }

    private static bool ValidateRle(byte[] data, long totalPixels, int pixelSize)
    {
        int pos = 0;
        long dst = 0;
        while (dst < totalPixels)
        {
            if (pos >= data.Length) return false;
            int count = data[pos++];
            if ((count & 0x7F) == 0) return false;
            if ((count & 0x80) != 0)
            {
                int n = (int)Math.Min(count & 0x7F, totalPixels - dst);
                pos += n * pixelSize;
                if (pos > data.Length) return false;
                dst += n;
            }
            else
            {
                pos += pixelSize;
                if (pos > data.Length) return false;
                dst += count;
            }
            if (dst > totalPixels) return false;
        }
        return pos == data.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = s.ReadUInt16LE(0);
        int h = s.ReadUInt16LE(2);
        Require(w is > 0 and <= 800 && h is > 0 and <= 600, "Invalid MOE/SHW dimensions.");
        bool isShw = IsShw(name);
        int pixelSize = isShw ? 1 : 3;
        int rgbaSize = Pixels(w, h, c.Limits);
        int totalBytes = checked(w * h * pixelSize);
        byte[] data = Bytes(s, 4, s.Length - 4, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] pixels = new byte[totalBytes];

        int src = 0;
        int dst = 0;
        while (dst < pixels.Length)
        {
            if ((dst & 0x3FFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            Require(src < data.Length, "Truncated MOE/SHW stream.");
            int count = data[src++];
            Require((count & 0x7F) != 0, "Invalid zero-length MOE/SHW run.");
            if ((count & 0x80) != 0)
            {
                int n = Math.Min(pixelSize * (count & 0x7F), pixels.Length - dst);
                Require(src + n <= data.Length, "Truncated MOE/SHW literal run.");
                Buffer.BlockCopy(data, src, pixels, dst, n);
                src += n;
                dst += n;
            }
            else
            {
                int n = count * pixelSize;
                Require(src + pixelSize <= data.Length && dst + n <= pixels.Length, "Invalid MOE/SHW repeat run.");
                Buffer.BlockCopy(data, src, pixels, dst, pixelSize);
                src += pixelSize;
                if (n > pixelSize)
                    Wave6Batch3Helper.CopyOverlapped(pixels, dst, dst + pixelSize, n - pixelSize);
                dst += n;
            }
        }

        if (!isShw)
        {
            byte[] rgba = ClassicWave4Helper.Bgr24ToRgba(pixels, w, h, w * 3);
            Require(rgba.Length == rgbaSize);
            return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
        }

        byte[] maskRgba = new byte[rgbaSize];
        for (int i = 0; i < pixels.Length; i++)
        {
            byte idx = pixels[i];
            Require(idx <= 16, "SHW alpha index out of range.");
            byte g = (byte)(idx * 255 / 16);
            int d = i * 4;
            maskRgba[d] = g;
            maskRgba[d + 1] = g;
            maskRgba[d + 2] = g;
            maskRgba[d + 3] = 255;
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, maskRgba)]));
    }
}

public sealed class IvoryCtrkAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.ivory.ctrk";
    public string DisplayName => "Ivory cTRK Audio";
    public string EngineFamily => "Ivory";
    public IReadOnlyList<string> KnownExtensions => [".trk", ".ctrk"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x24 || source.Length < 0x24)
            return FormatProbeResult.NoMatch(FormatId);
        try
        {
            uint s0 = source.ReadUInt32LE(0);
            int off = s0 == 0x20585066 ? 8 : 0; // "fPX "
            if (off + 0x24 > source.Length || off + 0x24 > limits.MaxProbeBytes)
                return FormatProbeResult.NoMatch(FormatId);
            if (source.ReadUInt32LE(off) != 0x4B525463) // "cTRK"
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.96, ["Ivory cTRK Audio"]);
        }
        catch { return FormatProbeResult.NoMatch(FormatId); }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            int startOff = source.ReadUInt32LE(0) == 0x20585066 ? 8 : 0;
            if (source.Length < startOff + 0x24)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "cTRK stream too short.", virtualName);
            byte[] h = new byte[0x24];
            await source.ReadExactlyAtAsync(startOff, h, context.CancellationToken).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(0, 4)) != 0x4B525463)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid cTRK magic.", virtualName);

            int totalChunk = BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(4, 4));
            int hdrLen = BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(0xC, 4));
            int sampleCount = BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(0x10, 4));
            uint sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(0x14, 4));
            int channels = BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(0x1A, 2));
            int bits = BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(0x1C, 2));
            int type = BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(0x1E, 2));
            if (hdrLen < 0x20 || totalChunk < hdrLen || channels is < 1 or > 8 || sampleRate == 0)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid cTRK header fields.", virtualName);

            long dataOffset = checked(startOff + hdrLen);
            int dataLen = Size(checked(totalChunk - hdrLen), context.Limits.MaxMemoryCacheBytes);
            Bounds(dataOffset, dataLen, source.Length);

            if (type == 0)
            {
                if (bits is not (8 or 16 or 24 or 32))
                    return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid cTRK PCM bit depth.", virtualName);
                byte[] pcm = new byte[dataLen];
                await source.ReadExactlyAtAsync(dataOffset, pcm, context.CancellationToken).ConfigureAwait(false);
                byte[] wav = ClassicWavHelper.CreatePcmWav(pcm, sampleRate, channels, bits, context.Limits.MaxMemoryCacheBytes);
                return Result<DecodedAudio>.Ok(new DecodedAudio(wav, "wav", (int)sampleRate, channels, bits, ".wav"));
            }
            if (type == 3)
            {
                byte[] ogg = new byte[dataLen];
                await source.ReadExactlyAtAsync(dataOffset, ogg, context.CancellationToken).ConfigureAwait(false);
                return Result<DecodedAudio>.Ok(new DecodedAudio(ogg, "ogg", SuggestedExtension: ".ogg"));
            }
            if (type != 2)
                return Result<DecodedAudio>.Fail(DiagnosticCode.UnsupportedVariant, $"Unsupported cTRK audio type ({type}).", virtualName);

            if (sampleCount < 0)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid cTRK sample count.", virtualName);

            byte[] encoded = new byte[dataLen];
            await source.ReadExactlyAtAsync(dataOffset, encoded, context.CancellationToken).ConfigureAwait(false);
            int blockAlign = checked(2 * channels);
            byte[] outPcm = new byte[Size(checked((long)sampleCount * blockAlign), context.Limits.MaxMemoryCacheBytes)];
            int[] refs = new int[channels];
            int bitPos = 0;
            int totalBits = encoded.Length * 8;

            int GetBits(int count)
            {
                if (bitPos + count > totalBits) return -1;
                int v = 0;
                for (int i = 0; i < count; i++, bitPos++)
                    v = (v << 1) | ((encoded[bitPos >> 3] >> (7 - (bitPos & 7))) & 1);
                return v;
            }

            int dstBlock = 0;
            int remaining = sampleCount;
            while (remaining > 0)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                int blockCount = Math.Min(remaining, 28);
                remaining -= blockCount;
                for (int c = 0; c < channels; c++)
                {
                    int sample = refs[c];
                    int first = GetBits(8);
                    int shift = GetBits(4);
                    int firstShift = GetBits(4);
                    if (first < 0 || shift < 0 || firstShift < 0)
                        return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Truncated cTRK block header.", virtualName);
                    int diff = first << ((firstShift & 7) + 1);
                    sample = (firstShift & 8) != 0 ? Math.Max(-32768, sample - diff) : Math.Min(0x7FFF, sample + diff);

                    int dst = dstBlock + 2 * c;
                    for (int i = 0; i < blockCount; i++)
                    {
                        int nibble = GetBits(4);
                        if (nibble < 0)
                            return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Truncated cTRK sample stream.", virtualName);
                        if ((nibble & 8) != 0)
                            sample = Math.Max(-32768, sample - (((((nibble & 7) ^ 7) + 1) & 0xFF) << shift));
                        else
                            sample = Math.Min(0x7FFF, sample + ((nibble & 7) << shift));
                        BinaryPrimitives.WriteInt16LittleEndian(outPcm.AsSpan(dst, 2), (short)sample);
                        dst += blockAlign;
                    }
                    refs[c] = sample;
                }
                dstBlock += blockCount * blockAlign;
            }

            byte[] outWav = ClassicWavHelper.CreatePcmWav(outPcm, sampleRate, channels, 16, context.Limits.MaxMemoryCacheBytes);
            return Result<DecodedAudio>.Ok(new DecodedAudio(outWav, "wav", (int)sampleRate, channels, 16, ".wav"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { return Failure<DecodedAudio>(ex, virtualName); }
    }
}
