// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// Leaf/AudioG.cs, AudioP16.cs, AudioW.cs, ImageLFG.cs
namespace GalForge.Engines.Classic;

/// <summary>Leaf <c>LEAFCODE</c> 16-color LZSS image decoder.</summary>
public sealed class LeafLfgImageDecoder() : ClassicImage("image.leaf.lfg", "Leaf LFG", "Leaf", ".lfg")
{
    private static ReadOnlySpan<byte> LfgMagic => "LEAFCODE"u8;

    private static ReadOnlySpan<byte> ColorMap =>
    [
        0x00, 0x01, 0x10, 0x11, 0x02, 0x03, 0x12, 0x13, 0x20, 0x21, 0x30, 0x31, 0x22, 0x23, 0x32, 0x33,
        0x04, 0x05, 0x14, 0x15, 0x06, 0x07, 0x16, 0x17, 0x24, 0x25, 0x34, 0x35, 0x26, 0x27, 0x36, 0x37,
        0x40, 0x41, 0x50, 0x51, 0x42, 0x43, 0x52, 0x53, 0x60, 0x61, 0x70, 0x71, 0x62, 0x63, 0x72, 0x73,
        0x44, 0x45, 0x54, 0x55, 0x46, 0x47, 0x56, 0x57, 0x64, 0x65, 0x74, 0x75, 0x66, 0x67, 0x76, 0x77,
        0x08, 0x09, 0x18, 0x19, 0x0A, 0x0B, 0x1A, 0x1B, 0x28, 0x29, 0x38, 0x39, 0x2A, 0x2B, 0x3A, 0x3B,
        0x0C, 0x0D, 0x1C, 0x1D, 0x0E, 0x0F, 0x1E, 0x1F, 0x2C, 0x2D, 0x3C, 0x3D, 0x2E, 0x2F, 0x3E, 0x3F,
        0x48, 0x49, 0x58, 0x59, 0x4A, 0x4B, 0x5A, 0x5B, 0x68, 0x69, 0x78, 0x79, 0x6A, 0x6B, 0x7A, 0x7B,
        0x4C, 0x4D, 0x5C, 0x5D, 0x4E, 0x4F, 0x5E, 0x5F, 0x6C, 0x6D, 0x7C, 0x7D, 0x6E, 0x6F, 0x7E, 0x7F,
        0x80, 0x81, 0x90, 0x91, 0x82, 0x83, 0x92, 0x93, 0xA0, 0xA1, 0xB0, 0xB1, 0xA2, 0xA3, 0xB2, 0xB3,
        0x84, 0x85, 0x94, 0x95, 0x86, 0x87, 0x96, 0x97, 0xA4, 0xA5, 0xB4, 0xB5, 0xA6, 0xA7, 0xB6, 0xB7,
        0xC0, 0xC1, 0xD0, 0xD1, 0xC2, 0xC3, 0xD2, 0xD3, 0xE0, 0xE1, 0xF0, 0xF1, 0xE2, 0xE3, 0xF2, 0xF3,
        0xC4, 0xC5, 0xD4, 0xD5, 0xC6, 0xC7, 0xD6, 0xD7, 0xE4, 0xE5, 0xF4, 0xF5, 0xE6, 0xE7, 0xF6, 0xF7,
        0x88, 0x89, 0x98, 0x99, 0x8A, 0x8B, 0x9A, 0x9B, 0xA8, 0xA9, 0xB8, 0xB9, 0xAA, 0xAB, 0xBA, 0xBB,
        0x8C, 0x8D, 0x9C, 0x9D, 0x8E, 0x8F, 0x9E, 0x9F, 0xAC, 0xAD, 0xBC, 0xBD, 0xAE, 0xAF, 0xBE, 0xBF,
        0xC8, 0xC9, 0xD8, 0xD9, 0xCA, 0xCB, 0xDA, 0xDB, 0xE8, 0xE9, 0xF8, 0xF9, 0xEA, 0xEB, 0xFA, 0xFB,
        0xCC, 0xCD, 0xDC, 0xDD, 0xCE, 0xCF, 0xDE, 0xDF, 0xEC, 0xED, 0xFC, 0xFD, 0xEE, 0xEF, 0xFE, 0xFF
    ];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(LfgMagic);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x30 || s.Length < 0x30 || !Magic(s, LfgMagic))
            return false;
        int x1 = s.ReadInt16LE(0x20), y1 = s.ReadInt16LE(0x22);
        int x2 = s.ReadInt16LE(0x24), y2 = s.ReadInt16LE(0x26);
        int imgSize = s.ReadInt32LE(0x2C);
        return x2 >= x1 && y2 >= y1 && imgSize > 0;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(s.Length >= 0x30 && Magic(s, LfgMagic), "Invalid LFG header.");
        byte[] header = Bytes(s, 0, 0x30, 0x30, c.CancellationToken);
        int x1 = BinaryPrimitives.ReadInt16LittleEndian(header.AsSpan(0x20));
        int y1 = BinaryPrimitives.ReadInt16LittleEndian(header.AsSpan(0x22));
        int x2 = BinaryPrimitives.ReadInt16LittleEndian(header.AsSpan(0x24));
        int y2 = BinaryPrimitives.ReadInt16LittleEndian(header.AsSpan(0x26));
        Require(x2 >= x1 && y2 >= y1, "Invalid LFG bounds.");

        int w = Size(checked((long)(x2 - x1 + 1) * 8), c.Limits.MaxImageDimension);
        int h = Size(checked((long)(y2 - y1 + 1)), c.Limits.MaxImageDimension);
        byte mode = header[0x28];
        byte keyColor = header[0x29];
        int length = Size(I32(header, 0x2C), c.Limits.MaxDecodedImageBytes);
        int rgbaSize = Pixels(w, h, c.Limits);
        int stride = w / 2;
        int packed4Len = checked(stride * h);
        Require(length <= packed4Len, "LFG image length exceeds dimensions.");

        Span<byte> pal = stackalloc byte[16 * 4];
        Span<byte> colorData = stackalloc byte[0x30];
        for (int i = 0; i < 0x18; i++)
        {
            byte b = header[8 + i];
            colorData[i * 2] = (byte)((b >> 4) * 0x11);
            colorData[i * 2 + 1] = (byte)((b & 0x0F) * 0x11);
        }
        for (int i = 0; i < 16; i++)
        {
            pal[i * 4] = colorData[i * 3];
            pal[i * 4 + 1] = colorData[i * 3 + 1];
            pal[i * 4 + 2] = colorData[i * 3 + 2];
            pal[i * 4 + 3] = i == keyColor ? (byte)0 : (byte)255;
        }

        byte[] input = Bytes(s, 0x30, s.Length - 0x30, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] packed4 = new byte[packed4Len];
        byte[] frame = new byte[0x1000];
        int framePos = 0xFEE, dst = 0, x = 0, y = 0, produced = 0, src = 0, ctl = 0, mask = 0, iter = 0;

        void Advance()
        {
            if (mode == 1)
            {
                dst++;
                if (++x >= stride)
                {
                    x = 0;
                    dst = ++y * stride;
                }
            }
            else
            {
                dst += stride;
                if (++y >= h)
                {
                    y = 0;
                    dst = ++x;
                }
            }
        }

        while (produced < length)
        {
            if ((++iter & 0x3FFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            mask >>= 1;
            if (mask == 0)
            {
                Require(src < input.Length, "Truncated LFG control byte.");
                ctl = input[src++];
                mask = 0x80;
            }
            if ((ctl & mask) != 0)
            {
                Require(src < input.Length, "Truncated LFG literal byte.");
                byte color = ColorMap[input[src++]];
                frame[framePos++ & 0xFFF] = color;
                packed4[dst] = color;
                Advance();
                produced++;
            }
            else
            {
                Bounds(src, 2, input.Length);
                int code = U16(input, src);
                src += 2;
                int count = (code & 0xF) + 3;
                int off = code >> 4;
                while (count-- > 0 && produced < length)
                {
                    byte color = frame[off++ & 0xFFF];
                    frame[framePos++ & 0xFFF] = color;
                    packed4[dst] = color;
                    Advance();
                    produced++;
                }
            }
        }

        byte[] rgba = new byte[rgbaSize];
        for (int row = 0; row < h; row++)
        {
            if ((row & 63) == 0 && row > 0) c.CancellationToken.ThrowIfCancellationRequested();
            int srcRow = row * stride;
            int dstRow = row * w * 4;
            for (int col = 0; col < stride; col++)
            {
                byte b = packed4[srcRow + col];
                int hi = (b >> 4) * 4;
                int lo = (b & 0x0F) * 4;
                int dp = dstRow + col * 8;
                pal.Slice(hi, 4).CopyTo(rgba.AsSpan(dp, 4));
                pal.Slice(lo, 4).CopyTo(rgba.AsSpan(dp + 4, 4));
            }
        }

        return ValueTask.FromResult(new DecodedImageSet([
            new DecodedImage(w, h, rgba) { OffsetX = x1, OffsetY = y1 }
        ]));
    }
}

public sealed class LeafGAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.leaf.g";
    public string DisplayName => "Leaf G Ogg Audio";
    public string EngineFamily => "Leaf";
    public IReadOnlyList<string> KnownExtensions => [".g"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (!Path.GetExtension(virtualName).Equals(".g", StringComparison.OrdinalIgnoreCase) || limits.MaxProbeBytes < 0x1C || source.Length < 0x1C)
            return FormatProbeResult.NoMatch(FormatId);
        try
        {
            Span<byte> h = stackalloc byte[0x1C];
            source.ReadExactlyAt(0, h);
            if (h[..4].SequenceEqual("OggS"u8) || h[..4].SequenceEqual("RIFF"u8))
                return FormatProbeResult.NoMatch(FormatId);
            if (h[4] != 0 || h[5] != 2 || BinaryPrimitives.ReadInt64LittleEndian(h.Slice(6, 8)) != 0 || h[0x1A] == 0)
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.90, ["Leaf G (stripped Ogg Vorbis)"]);
        }
        catch { return FormatProbeResult.NoMatch(FormatId); }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            byte[] raw = new byte[Size(source.Length, context.Limits.MaxMemoryCacheBytes)];
            await source.ReadExactlyAtAsync(0, raw, context.CancellationToken).ConfigureAwait(false);
            if (raw.Length < 0x1C || raw[4] != 0 || raw[5] != 2 || BinaryPrimitives.ReadInt64LittleEndian(raw.AsSpan(6, 8)) != 0)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid Leaf G header.", virtualName);

            using var output = new MemoryStream(Math.Min(raw.Length + 64, checked((int)Math.Min(int.MaxValue, context.Limits.MaxMemoryCacheBytes))));
            byte[] page = new byte[0x10000];
            int pos = 0;
            int state = 0; // 0=Header, 1=Comment, 2=Setup, 3=Payload, 4=Broken

            while (pos < raw.Length)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                int take = Math.Min(0x1B, raw.Length - pos);
                Buffer.BlockCopy(raw, pos, page, 0, take);
                pos += take;
                int pageLen = take;
                if (take < 0x1B)
                {
                    output.Write(page, 0, pageLen);
                    break;
                }
                "OggS"u8.CopyTo(page.AsSpan(0, 4));
                int segCount = page[0x1A];
                if (segCount == 0)
                {
                    UpdatePageCrc(page, pageLen);
                    output.Write(page, 0, pageLen);
                    continue;
                }
                int segRead = Math.Min(segCount, raw.Length - pos);
                Buffer.BlockCopy(raw, pos, page, pageLen, segRead);
                pos += segRead;
                pageLen += segRead;
                if (segRead < segCount)
                {
                    UpdatePageCrc(page, pageLen);
                    output.Write(page, 0, pageLen);
                    break;
                }

                int segSize = 0;
                for (int i = 0; i < segCount; i++) segSize += page[0x1B + i];

                if (state == 0 && pos + 2 <= raw.Length && segSize >= 2)
                {
                    byte id = raw[pos++];
                    byte next = raw[pos++];
                    page[pageLen++] = id;
                    segSize -= 2;
                    if (id == 1)
                    {
                        "vorbis"u8.CopyTo(page.AsSpan(pageLen, 6));
                        pageLen += 6;
                        page[0x1B] = (byte)(page[0x1B] + 5);
                        state = 1;
                    }
                    else { page[pageLen++] = next; state = 4; }
                }
                else if (state == 1 && pos + 2 <= raw.Length && segSize >= 2)
                {
                    byte id = raw[pos++];
                    byte next = raw[pos++];
                    page[pageLen++] = id;
                    segSize -= 2;
                    if (id == 3)
                    {
                        "vorbis"u8.CopyTo(page.AsSpan(pageLen, 6));
                        pageLen += 6;
                        int commentRest = Math.Max(0, page[0x1B] - 2);
                        int copyC = Math.Min(commentRest, raw.Length - pos);
                        Buffer.BlockCopy(raw, pos, page, pageLen, copyC);
                        pos += copyC;
                        pageLen += copyC;
                        segSize -= copyC;
                        page[0x1B] = (byte)(page[0x1B] + 5);
                        state = 2;
                        if (segSize > 0 && pos + 2 <= raw.Length && segSize >= 2)
                        {
                            byte id2 = raw[pos++];
                            byte next2 = raw[pos++];
                            page[pageLen++] = id2;
                            segSize -= 2;
                            if (id2 == 5)
                            {
                                "vorbis"u8.CopyTo(page.AsSpan(pageLen, 6));
                                pageLen += 6;
                                page[0x1B + segCount - 1] = (byte)(page[0x1B + segCount - 1] + 5);
                                state = 3;
                            }
                            else { page[pageLen++] = next2; state = 4; }
                        }
                    }
                    else { page[pageLen++] = next; state = 4; }
                }
                else if (state == 2 && pos + 2 <= raw.Length && segSize >= 2)
                {
                    byte id = raw[pos++];
                    byte next = raw[pos++];
                    page[pageLen++] = id;
                    segSize -= 2;
                    if (id == 5)
                    {
                        "vorbis"u8.CopyTo(page.AsSpan(pageLen, 6));
                        pageLen += 6;
                        page[0x1B + segCount - 1] = (byte)(page[0x1B + segCount - 1] + 5);
                        state = 3;
                    }
                    else { page[pageLen++] = next; state = 4; }
                }

                int rem = Math.Clamp(segSize, 0, raw.Length - pos);
                if (pageLen + rem > page.Length)
                    return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Leaf G Ogg page overflow.", virtualName);
                Buffer.BlockCopy(raw, pos, page, pageLen, rem);
                pos += rem;
                pageLen += rem;
                UpdatePageCrc(page, pageLen);
                if (output.Length + pageLen > context.Limits.MaxMemoryCacheBytes)
                    return Result<DecodedAudio>.Fail(DiagnosticCode.ResourceLimitExceeded, "Leaf G output exceeds memory limit.", virtualName);
                output.Write(page, 0, pageLen);
            }

            return Result<DecodedAudio>.Ok(new DecodedAudio(output.ToArray(), "ogg", SuggestedExtension: ".ogg"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { return Failure<DecodedAudio>(ex, virtualName); }
    }

    private static void UpdatePageCrc(byte[] page, int length)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(0x16, 4), 0);
        uint crc = ClassicWavHelper.ComputeOggCrc32(page.AsSpan(0, length));
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(0x16, 4), crc);
    }
}

public sealed class LeafP16AudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.leaf.p16";
    public string DisplayName => "Leaf P16 Raw PCM";
    public string EngineFamily => "Leaf";
    public IReadOnlyList<string> KnownExtensions => [".p16"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (!Path.GetExtension(virtualName).Equals(".p16", StringComparison.OrdinalIgnoreCase)
            || source.Length < 2 || (source.Length & 1) != 0)
            return FormatProbeResult.NoMatch(FormatId);
        return new FormatProbeResult(FormatId, 0.85, ["Leaf P16 (44.1kHz mono PCM16)"]);
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (source.Length < 2 || (source.Length & 1) != 0)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid P16 PCM length.", virtualName);
            byte[] pcm = new byte[Size(source.Length, context.Limits.MaxMemoryCacheBytes)];
            await source.ReadExactlyAtAsync(0, pcm, context.CancellationToken).ConfigureAwait(false);
            byte[] wav = ClassicWavHelper.CreatePcmWav(pcm, 44100, 1, 16, context.Limits.MaxMemoryCacheBytes);
            return Result<DecodedAudio>.Ok(new DecodedAudio(wav, "wav", 44100, 1, 16, ".wav"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { return Failure<DecodedAudio>(ex, virtualName); }
    }
}

public sealed class LeafWAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.leaf.w";
    public string DisplayName => "Leaf W Audio";
    public string EngineFamily => "Leaf";
    public IReadOnlyList<string> KnownExtensions => [".w"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (!Path.GetExtension(virtualName).Equals(".w", StringComparison.OrdinalIgnoreCase) || limits.MaxProbeBytes < 0x12 || source.Length < 0x12)
            return FormatProbeResult.NoMatch(FormatId);
        try
        {
            Span<byte> h = stackalloc byte[0x12];
            source.ReadExactlyAt(0, h);
            if (!TryParse(h, source.Length, out _, out _, out _, out _))
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.90, ["Leaf W PCM"]);
        }
        catch { return FormatProbeResult.NoMatch(FormatId); }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (source.Length < 0x12)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Leaf W stream too short.", virtualName);
            byte[] h = new byte[0x12];
            await source.ReadExactlyAtAsync(0, h, context.CancellationToken).ConfigureAwait(false);
            if (!TryParse(h, source.Length, out uint rate, out int ch, out int bps, out uint pcmSize))
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid Leaf W header.", virtualName);
            byte[] pcm = new byte[Size(pcmSize, context.Limits.MaxMemoryCacheBytes)];
            await source.ReadExactlyAtAsync(0x12, pcm, context.CancellationToken).ConfigureAwait(false);
            byte[] wav = ClassicWavHelper.CreatePcmWav(pcm, rate, ch, bps, context.Limits.MaxMemoryCacheBytes);
            return Result<DecodedAudio>.Ok(new DecodedAudio(wav, "wav", (int)rate, ch, bps, ".wav"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { return Failure<DecodedAudio>(ex, virtualName); }
    }

    private static bool TryParse(ReadOnlySpan<byte> h, long length, out uint rate, out int ch, out int bps, out uint pcmSize)
    {
        ch = h[0];
        int align = h[1];
        rate = BinaryPrimitives.ReadUInt16LittleEndian(h.Slice(2, 2));
        bps = BinaryPrimitives.ReadUInt16LittleEndian(h.Slice(4, 2));
        uint avg = BinaryPrimitives.ReadUInt32LittleEndian(h.Slice(6, 4));
        pcmSize = BinaryPrimitives.ReadUInt32LittleEndian(h.Slice(0xA, 4));
        return pcmSize > 0 && avg > 0 && bps >= 8 && ch is >= 1 and <= 8
            && (uint)align * rate == avg && (long)pcmSize + 0x12 == length;
    }
}
