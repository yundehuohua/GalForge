// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// SysD/ArcDPK.cs::DpkOpener (DPK/SYSD, STRUCTURAL)
public sealed class SysDDpkArchiveFormat()
    : ClassicArchive("archive.sysd.dpk", "SYSD DPK Archive", "SysD", ".dpk")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("PA"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 8 + 0x14 || l.MaxProbeBytes < 8) return false;
        if (!Magic(s, "PA"u8)) return false;
        int count = s.ReadInt16LE(2);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        if (s.ReadUInt32LE(4) != (ulong)s.Length) return false;
        long indexBytes = (long)count * 0x14L;
        if (indexBytes > l.MaxIndexBytes || 8L + indexBytes > s.Length) return false;
        if (l.MaxProbeBytes < 28) return false;
        byte[] table = Bytes(s, 8, 20, l.MaxIndexBytes);
        return Wave7Batch4Helper.IsCleanName(Wave7Batch4Helper.ReadCString(table.AsSpan(0, 16))) &&
            8L + indexBytes + U32(table, 16) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt16LE(2), c.Limits.MaxEntryCount);
        long indexBytes = Size((long)count * 0x14L, c.Limits.MaxIndexBytes);
        byte[] table = Bytes(s, 8, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        long dataOff = 8L + indexBytes;
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x14;
            string entryName = Wave7Batch4Helper.ReadCString(table.AsSpan(p, 0x10));
            Require(Wave7Batch4Helper.IsCleanName(entryName), "Invalid SYSD DPK entry name.");
            uint size = U32(table, p + 0x10);
            Bounds(dataOff, size, s.Length);
            items.Add(new Item(entryName, dataOff, size));
            dataOff += size;
        }
        return items;
    }
}

// SysD/ImageDBM.cs::DbmFormat (DBM, IMAGE)
public sealed class SysDDbmImageDecoder()
    : ClassicImage("image.sysd.dbm", "SYSD DBM Bitmap", "SysD", ".dbm")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x21 || l.MaxProbeBytes < 0x18) return false;
        uint sig = s.ReadUInt32LE(0) & 0x00FFFFFFu;
        if (sig is not (0x004D44u or 0x014D44u or 0x044D44u)) return false;
        if (s.ReadUInt32LE(4) != (ulong)s.Length) return false;
        int w = s.ReadUInt16LE(0xA);
        int h = s.ReadUInt16LE(0xC);
        if (w <= 0 || h <= 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        return (long)w * h * 4 <= l.MaxDecodedImageBytes;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = Size(s.ReadUInt16LE(0xA), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt16LE(0xC), c.Limits.MaxImageDimension);
        Pixels(w, h, c.Limits);
        bool isPacked = s.ReadUInt8(0x18) != 0;
        int packedSize = s.ReadInt32LE(0x19) - 9;
        int unpackedSize = Size(s.ReadInt32LE(0x1D), c.Limits.MaxMemoryCacheBytes);
        int stride = checked(w * 3);
        Require(unpackedSize >= (long)stride * h, "DBM unpacked size is smaller than image dimensions.");
        byte[] pixels;
        if (isPacked)
        {
            Require(packedSize >= 0, "Invalid DBM packed size.");
            byte[] packed = Bytes(s, 0x21, packedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            pixels = Wave2.Lzss(packed, unpackedSize, 0, 0xFEE, c.CancellationToken);
        }
        else
        {
            pixels = Bytes(s, 0x21, unpackedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        }
        byte[] rgba = Wave7Batch4Helper.PixelsToRgba(pixels, w, h, 24, stride, hasAlpha: false, flipped: true);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

// SysD/AudioDWV.cs::DwvAudio (DWV, AUDIO)
public sealed class SysDDwvAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.sysd.dwv";
    public string DisplayName => "SYSD DWV Audio";
    public string EngineFamily => "SysD";
    public IReadOnlyList<string> KnownExtensions => [".dwv"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length < 0x1C || limits.MaxProbeBytes < 0x1C) return FormatProbeResult.NoMatch(FormatId);
            if (!Magic(source, "DW"u8) || source.ReadUInt32LE(4) != (ulong)source.Length)
                return FormatProbeResult.NoMatch(FormatId);
            int channels = source.ReadUInt16LE(0xA);
            uint sampleRate = source.ReadUInt32LE(0xC);
            uint avgBytes = source.ReadUInt32LE(0x10);
            uint pcmSize = source.ReadUInt32LE(0x18);
            if (channels is < 1 or > 8 || sampleRate == 0 || avgBytes == 0)
                return FormatProbeResult.NoMatch(FormatId);
            if (0x1CL + pcmSize > source.Length)
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.95, ["SYSD DWV audio header"]);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return FormatProbeResult.NoMatch(FormatId);
        }
    }

    public ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(source.Length >= 0x1C && Magic(source, "DW"u8) && source.ReadUInt32LE(4) == (ulong)source.Length,
                "Invalid DWV header.");
            byte[] hdr = Bytes(source, 0, 0x1C, 0x1C);
            int formatTag = U16(hdr, 8);
            int channels = U16(hdr, 0xA);
            uint sampleRate = U32(hdr, 0xC);
            uint avgBytes = U32(hdr, 0x10);
            uint pcmSize = U32(hdr, 0x18);
            if (formatTag != 1)
                throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported DWV format tag: {formatTag}.");
            Require(channels is >= 1 and <= 8 && sampleRate > 0 && avgBytes > 0, "Invalid DWV audio parameters.");
            long bits = (long)avgBytes * 8 / sampleRate / channels;
            Require(bits is 8 or 16 or 24 or 32 && avgBytes == sampleRate * bits * channels / 8 && pcmSize % (bits * channels / 8) == 0, "Invalid DWV PCM stream.");
            byte[] pcm = Bytes(source, 0x1C, pcmSize, context.Limits.MaxMemoryCacheBytes, context.CancellationToken);
            byte[] wav = ClassicWavHelper.CreatePcmWav(pcm, sampleRate, channels, (int)bits, context.Limits.MaxMemoryCacheBytes);
            return ValueTask.FromResult(Result<DecodedAudio>.Ok(
                new DecodedAudio(wav, "wav", (int)sampleRate, channels, (int)bits, ".wav")));
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<DecodedAudio>(ex, virtualName));
        }
    }
}
