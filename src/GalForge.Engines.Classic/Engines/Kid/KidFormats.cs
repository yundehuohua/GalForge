// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// Kid/AudioWAF.cs, ArcDATRAW.cs, ArcP2T.cs
namespace GalForge.Engines.Classic;

// KID structural archives (DAT RAW & P2T)
public sealed class KidDatRawArchiveFormat()
    : ClassicArchive("archive.kid.datraw", "KID DAT RAW", "KID", ".dat")
{
    private const int EntryCount = 4096;
    private const int TableSize = EntryCount * 8; // 0x8000

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || l.MaxProbeBytes < TableSize || TableSize > l.MaxIndexBytes || s.Length < TableSize + 1024L)
            return false;
        if (Wave6Batch3Helper.HasStandardMediaOrArchiveMagic(s, l)) return false;

        byte[] table = s.ReadBytesAt(0, TableSize);
        int nonZero = 0;
        for (int i = 0; i < EntryCount; i++)
        {
            uint offSectors = U32(table, i * 8);
            uint sizeKb = U32(table, i * 8 + 4);
            long off = (long)offSectors * 2048L + TableSize;
            long size = (long)sizeKb * 1024L;
            if (off > s.Length || size > s.Length || off + size > s.Length)
                return false;
            if (size > 0) nonZero++;
        }
        return nonZero > 0 && nonZero <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        string stem = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrEmpty(stem)) stem = "dat";
        byte[] table = Bytes(s, 0, TableSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0; i < EntryCount; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            uint offSectors = U32(table, i * 8);
            uint sizeKb = U32(table, i * 8 + 4);
            long off = (long)offSectors * 2048L + TableSize;
            long size = (long)sizeKb * 1024L;
            Bounds(off, size, s.Length);
            if (size == 0) continue;
            yield return new Item($"{stem}{i:D5}", off, size);
        }
    }
}

public sealed class KidP2tArchiveFormat()
    : ClassicArchive("archive.kid.p2t", "KID P2T", "KID", ".p2t")
{
    private const int EntryStride = 64;
    private static readonly byte[] Tim2Header =
    [
        0x54, 0x49, 0x4D, 0x32, 0x04, 0x00, 0x01, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00
    ];

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || l.MaxProbeBytes < 0x20 || s.Length < 0x20) return false;
        if (Wave6Batch3Helper.HasStandardMediaOrArchiveMagic(s, l)) return false;
        long headerEnd = s.ReadUInt32LE(0x08);
        uint numFiles = s.ReadUInt32LE(0x0C);
        long dataStartBase = s.ReadUInt32LE(0x10);
        if (numFiles == 0 || numFiles > 0xFFFF || numFiles > l.MaxEntryCount) return false;
        long tableEnd = checked(headerEnd + (long)numFiles * EntryStride);
        if (headerEnd < 0x14 || tableEnd > s.Length || tableEnd > l.MaxIndexBytes || dataStartBase > s.Length)
            return false;
        if (headerEnd + EntryStride > l.MaxProbeBytes) return false;
        if (s.ReadUInt32LE(headerEnd + 48) != 0xFFFFFFFFu) return false;
        long rawOffset = s.ReadUInt32LE(headerEnd + 52);
        long compLen = s.ReadUInt32LE(headerEnd + 60);
        long sizeInfoOff = checked(dataStartBase + rawOffset);
        return compLen > 0 && checked(sizeInfoOff + 4 + compLen) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long headerEnd = s.ReadUInt32LE(0x08);
        int numFiles = Size(s.ReadUInt32LE(0x0C), Math.Min(0xFFFF, c.Limits.MaxEntryCount));
        long dataStartBase = s.ReadUInt32LE(0x10);
        byte[] table = Bytes(s, headerEnd, (long)numFiles * EntryStride, c.Limits.MaxIndexBytes, c.CancellationToken);

        for (int i = 0; i < numFiles; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * EntryStride;
            Require(U32(table, p + 48) == 0xFFFFFFFFu, "Invalid P2T table marker.");
            long rawOffset = U32(table, p + 52);
            long compLen = U32(table, p + 60);
            long sizeInfoOff = checked(dataStartBase + rawOffset);
            Bounds(sizeInfoOff, checked(4L + compLen), s.Length);
            int realUnpacked = Size(s.ReadUInt32LE(sizeInfoOff), c.Limits.MaxExtractionBytes - 64);
            byte[] timChunk = table.AsSpan(p, 48).ToArray();
            long dataOff = sizeInfoOff + 4;
            long finalSize = checked(Tim2Header.Length + timChunk.Length + realUnpacked);

            yield return new Item($"{i:D4}.tm2", dataOff, compLen, finalSize, ctx =>
            {
                Size(checked(compLen + realUnpacked + 64), ctx.Limits.MaxMemoryCacheBytes);
                byte[] compressed = Bytes(s, dataOff, compLen, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                byte[] body = Wave2.Lzss(compressed, realUnpacked, cancellationToken: ctx.CancellationToken);
                byte[] output = new byte[finalSize];
                Buffer.BlockCopy(Tim2Header, 0, output, 0, Tim2Header.Length);
                Buffer.BlockCopy(timChunk, 0, output, Tim2Header.Length, timChunk.Length);
                Buffer.BlockCopy(body, 0, output, Tim2Header.Length + timChunk.Length, body.Length);
                return output;
            });
        }
    }
}

public sealed class KidWafAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.kid.waf";
    public string DisplayName => "KID WAF Audio";
    public string EngineFamily => "KID";
    public IReadOnlyList<string> KnownExtensions => [".waf"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x38 || source.Length < 0x38)
            return FormatProbeResult.NoMatch(FormatId);
        try
        {
            if (source.ReadUInt32LE(0) != 0x00464157) // "WAF\0"
                return FormatProbeResult.NoMatch(FormatId);
            int ch = source.ReadUInt16LE(6);
            uint rate = source.ReadUInt32LE(8);
            int adpcmLen = source.ReadInt32LE(0x34);
            if (ch is < 1 or > 2 || rate == 0 || adpcmLen < 0 || 0x38L + adpcmLen > source.Length)
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.96, ["KID WAF MS-ADPCM"]);
        }
        catch { return FormatProbeResult.NoMatch(FormatId); }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (source.Length < 0x38)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "WAF stream too short.", virtualName);
            byte[] h = new byte[0x38];
            await source.ReadExactlyAtAsync(0, h, context.CancellationToken).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(0, 4)) != 0x00464157)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid WAF magic.", virtualName);
            ushort channels = BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(6, 2));
            uint sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(8, 4));
            uint avgBytes = BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(0xC, 4));
            ushort blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(0x10, 2));
            ushort bits = BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(0x12, 2));
            int adpcmLen = BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(0x34, 4));
            if (channels is < 1 or > 2 || sampleRate == 0 || blockAlign == 0 || adpcmLen < 0)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid WAF header fields.", virtualName);

            Bounds(0x38, adpcmLen, source.Length);
            byte[] adpcm = new byte[Size(adpcmLen, context.Limits.MaxMemoryCacheBytes)];
            await source.ReadExactlyAtAsync(0x38, adpcm, context.CancellationToken).ConfigureAwait(false);
            byte[] wav = ClassicWavHelper.CreateMsAdpcmWav(adpcm, channels, sampleRate, avgBytes, blockAlign, bits, h.AsSpan(0x14, 0x20), context.Limits.MaxMemoryCacheBytes);
            return Result<DecodedAudio>.Ok(new DecodedAudio(wav, "wav", (int)sampleRate, channels, bits, ".wav"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { return Failure<DecodedAudio>(ex, virtualName); }
    }
}
