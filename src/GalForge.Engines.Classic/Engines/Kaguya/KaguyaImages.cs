// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// Kaguya/ArcPL00.cs, ArcPL10.cs, ArcPLT.cs, ImageAPS.cs
namespace GalForge.Engines.Classic;

// KaGuYa PL00 / PL10 / APS3 / APS
public sealed class KaguyaPl00ImageDecoder()
    : ClassicImage("image.kaguya.pl00", "KaGuYa PL00", "KaGuYa", ".plt")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("PL00"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 42 || s.Length < 42) return false;
        if (!Magic(s, "PL00"u8)) return false;
        int count = s.ReadUInt16LE(4);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        int bw = s.ReadInt32LE(14);
        int bh = s.ReadInt32LE(18);
        int fw = s.ReadInt32LE(30);
        int fh = s.ReadInt32LE(34);
        int ch = s.ReadInt32LE(38);
        if (bw <= 0 || bh <= 0 || bw > l.MaxImageDimension || bh > l.MaxImageDimension) return false;
        if (fw <= 0 || fh <= 0 || fw > l.MaxImageDimension || fh > l.MaxImageDimension) return false;
        return ch is 1 or 3 or 4 && checked(42L + (long)fw * fh * ch) <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt16LE(4), c.Limits.MaxEntryCount);
        Require(count > 0, "PL00 contains no frames.");
        int baseX = s.ReadInt32LE(6);
        int baseY = s.ReadInt32LE(10);
        int baseW = s.ReadInt32LE(14);
        int baseH = s.ReadInt32LE(18);
        Pixels(baseW, baseH, c.Limits);

        string stem = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrEmpty(stem)) stem = "pl00";
        long pos = 22;
        long usedBytes = 0;
        var frames = new List<DecodedImage>(count);
        try
        {
            for (int i = 0; i < count; i++)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                Bounds(pos, 20, s.Length);
                int ox = checked(baseX + s.ReadInt32LE(pos));
                int oy = checked(baseY + s.ReadInt32LE(pos + 4));
                int fw = s.ReadInt32LE(pos + 8);
                int fh = s.ReadInt32LE(pos + 12);
                int ch = s.ReadInt32LE(pos + 16);
                Require(ch is 1 or 3 or 4, "Unsupported PL00 channel count.");
                int rgbaBytes = Pixels(fw, fh, c.Limits, usedBytes);
                usedBytes = checked(usedBytes + rgbaBytes);
                pos += 20;
                byte[] raw = Bytes(s, pos, (long)fw * fh * ch, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                pos += raw.Length;
                frames.Add(new DecodedImage(fw, fh, Wave6Batch3Helper.DecodeKaguyaPlanes(raw, fw, fh, ch))
                {
                    Name = count == 1 ? null : $"{stem}#{i:D2}",
                    OffsetX = ox,
                    OffsetY = oy,
                    CanvasWidth = baseW,
                    CanvasHeight = baseH
                });
            }
        }
        catch
        {
            foreach (var img in frames) img.Dispose();
            throw;
        }
        return ValueTask.FromResult(new DecodedImageSet(frames) { CanvasWidth = baseW, CanvasHeight = baseH });
    }
}

public sealed class KaguyaPl10ImageDecoder()
    : ClassicImage("image.kaguya.pl10", "KaGuYa PL10", "KaGuYa", ".plt")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("PL10"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 42 || s.Length < 42) return false;
        if (!Magic(s, "PL10"u8)) return false;
        int count = s.ReadUInt16LE(4);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        int bw = s.ReadInt32LE(14);
        int bh = s.ReadInt32LE(18);
        int fw = s.ReadInt32LE(30);
        int fh = s.ReadInt32LE(34);
        int ch = s.ReadInt32LE(38);
        if (bw <= 0 || bh <= 0 || bw > l.MaxImageDimension || bh > l.MaxImageDimension) return false;
        if (fw <= 0 || fh <= 0 || fw > l.MaxImageDimension || fh > l.MaxImageDimension) return false;
        return ch is 1 or 3 or 4 && checked(42L + (long)fw * fh * ch) <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt16LE(4), c.Limits.MaxEntryCount);
        Require(count > 0, "PL10 contains no frames.");
        int baseW = s.ReadInt32LE(14);
        int baseH = s.ReadInt32LE(18);
        Pixels(baseW, baseH, c.Limits);

        int fx = s.ReadInt32LE(22);
        int fy = s.ReadInt32LE(26);
        int fw = s.ReadInt32LE(30);
        int fh = s.ReadInt32LE(34);
        int ch = s.ReadInt32LE(38);
        Require(ch is 1 or 3 or 4, "Unsupported PL10 channel count.");
        int frameRgba = Pixels(fw, fh, c.Limits);
        Size(checked((long)frameRgba * count), c.Limits.MaxDecodedImageBytes);
        int rawLen = checked(fw * fh * ch);

        long pos = 42;
        byte[] raw = Bytes(s, pos, rawLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        pos += rawLen;

        string stem = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrEmpty(stem)) stem = "pl10";
        var frames = new List<DecodedImage>(count);
        try
        {
            for (int i = 0; i < count; i++)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                if (i > 0)
                {
                    Bounds(pos, 5, s.Length);
                    int step = s.ReadUInt8(pos);
                    Require(step > 0, "Invalid PL10 RLE step.");
                    int packedLen = Size(s.ReadUInt32LE(pos + 1), c.Limits.MaxMemoryCacheBytes - 2L * rawLen);
                    pos += 5;
                    byte[] packed = Bytes(s, pos, packedLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                    pos += packedLen;
                    byte[] delta = Wave2.ExpandKaguyaRuns(packed, rawLen, step, c.CancellationToken);
                    for (int b = 0; b < raw.Length; b++)
                    {
                        if ((b & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                        raw[b] = unchecked((byte)(raw[b] + delta[b]));
                    }
                }
                frames.Add(new DecodedImage(fw, fh, Wave6Batch3Helper.DecodeKaguyaPlanes(raw, fw, fh, ch))
                {
                    Name = count == 1 ? null : $"{stem}#{i:D2}",
                    OffsetX = fx,
                    OffsetY = fy,
                    CanvasWidth = baseW,
                    CanvasHeight = baseH
                });
            }
        }
        catch
        {
            foreach (var img in frames) img.Dispose();
            throw;
        }
        return ValueTask.FromResult(new DecodedImageSet(frames) { CanvasWidth = baseW, CanvasHeight = baseH });
    }
}

public sealed class KaguyaAps3ImageDecoder()
    : ClassicImage("image.kaguya.aps3", "KaGuYa APS3", "KaGuYa", ".aps", ".parts", ".ap3")
{
    private static readonly KaguyaApImageDecoder ApDecoder = new();

    private static ReadOnlySpan<byte> Aps3Magic => [0x04, (byte)'A', (byte)'P', (byte)'S', (byte)'3'];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(Aps3Magic);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 9 || s.Length < 19) return false;
        if (!Magic(s, Aps3Magic)) return false;
        return TryLocatePayload(s, l, forProbe: true, out _, out _, out _, out _);
    }

    internal static bool TryReadCompression(
        IBinarySource s,
        long pos,
        ResourceLimits l,
        bool forProbe,
        out bool isPacked,
        out long packedSize,
        out long unpackedSize,
        out long dataOffset)
    {
        isPacked = false;
        packedSize = 0;
        unpackedSize = 0;
        dataOffset = 0;
        long maxRead = forProbe ? Math.Min(s.Length, l.MaxProbeBytes) : s.Length;
        if (pos + 6 > maxRead) return false;
        int compression = s.ReadInt16LE(pos);
        if (compression == 0)
        {
            unpackedSize = s.ReadUInt32LE(pos + 2);
            dataOffset = pos + 6;
            if (unpackedSize < 12 || unpackedSize > l.MaxMemoryCacheBytes || dataOffset + unpackedSize > s.Length)
                return false;
            return true;
        }
        if (compression == 1)
        {
            if (pos + 10 > maxRead) return false;
            isPacked = true;
            packedSize = s.ReadUInt32LE(pos + 2);
            unpackedSize = s.ReadUInt32LE(pos + 6);
            dataOffset = pos + 10;
            if (packedSize <= 0 || unpackedSize < 12 || unpackedSize > l.MaxMemoryCacheBytes) return false;
            return packedSize <= l.MaxMemoryCacheBytes && dataOffset + packedSize <= s.Length;
        }
        return false;
    }

    private static bool TryLocatePayload(
        IBinarySource s,
        ResourceLimits l,
        bool forProbe,
        out bool isPacked,
        out long packedSize,
        out long unpackedSize,
        out long dataOffset)
    {
        isPacked = false;
        packedSize = 0;
        unpackedSize = 0;
        dataOffset = 0;
        long maxRead = forProbe ? Math.Min(s.Length, l.MaxProbeBytes) : s.Length;
        if (9 > maxRead) return false;
        int count = s.ReadInt32LE(5);
        if (count < 0 || count > l.MaxEntryCount) return false;
        long pos = 9;
        for (int i = 0; i < count; i++)
        {
            if (pos + 5 > maxRead) return false;
            int nameLen = s.ReadUInt8(pos + 4);
            pos = checked(pos + 5 + nameLen + 16 + 12);
            if (pos > maxRead) return false;
        }
        if (pos + 4 > maxRead) return false;
        long dataSize = s.ReadUInt32LE(pos);
        pos += 4;
        if (dataSize > s.Length - pos) return false;
        return TryReadCompression(s, pos, l, forProbe, out isPacked, out packedSize, out unpackedSize, out dataOffset);
    }

    internal static async ValueTask<DecodedImageSet> DecodeEmbeddedApAsync(
        string name,
        IBinarySource s,
        bool isPacked,
        long packedSize,
        long unpackedSize,
        long dataOffset,
        OperationContext c)
    {
        byte[] apBytes;
        if (isPacked)
        {
            Size(checked(packedSize + unpackedSize), c.Limits.MaxMemoryCacheBytes);
            byte[] packed = Bytes(s, dataOffset, packedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            apBytes = Wave2.KaguyaLz(packed, (int)unpackedSize, c.CancellationToken);
        }
        else
        {
            apBytes = Bytes(s, dataOffset, unpackedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        }
        using var apSource = new MemoryBinarySource(apBytes);
        var result = await ApDecoder.DecodeAsync(name, apSource, c).ConfigureAwait(false);
        if (!result.IsSuccess)
            throw new FormatFailure(result.Error!.Code, result.Error.Message);
        return result.Value;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryLocatePayload(s, c.Limits, forProbe: false, out bool isPacked, out long packedSize, out long unpackedSize, out long dataOffset),
            "Invalid APS3 header.");
        return DecodeEmbeddedApAsync(name, s, isPacked, packedSize, unpackedSize, dataOffset, c);
    }
}

public sealed class KaguyaApsImageDecoder()
    : ClassicImage("image.kaguya.aps", "KaGuYa APS", "KaGuYa", ".aps", ".parts")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || l.MaxProbeBytes < 16 || s.Length < 20) return false;
        if (Wave6Batch3Helper.HasStandardMediaOrArchiveMagic(s, l)) return false;
        if (!TryLocatePayload(s, l, forProbe: true, out bool isPacked, out _, out _, out long dataOffset))
            return false;
        if (!isPacked && dataOffset + 2 <= l.MaxProbeBytes && dataOffset + 2 <= s.Length && !Magic(s, "AP"u8, dataOffset))
            return false;
        return true;
    }

    private static bool TryLocatePayload(
        IBinarySource s,
        ResourceLimits l,
        bool forProbe,
        out bool isPacked,
        out long packedSize,
        out long unpackedSize,
        out long dataOffset)
    {
        isPacked = false;
        packedSize = 0;
        unpackedSize = 0;
        dataOffset = 0;
        long maxRead = forProbe ? Math.Min(s.Length, l.MaxProbeBytes) : s.Length;
        if (2 > maxRead) return false;
        int nameCount = s.ReadInt16LE(0);
        if (nameCount is <= 0 or > 1000) return false;
        long pos = 2;
        for (int i = 0; i < nameCount; i++)
        {
            if (pos + 4 > maxRead) return false;
            int nameLen = s.ReadInt32LE(pos);
            if (nameLen is <= 0 or > 260) return false;
            pos = checked(pos + 4 + nameLen);
            if (pos > maxRead) return false;
        }
        if (pos + 2 > maxRead) return false;
        int tileCount = s.ReadInt16LE(pos);
        pos += 2;
        if (tileCount is <= 0 or > 1000) return false;
        for (int i = 0; i < tileCount; i++)
        {
            if (pos + 4 > maxRead) return false;
            int nameLen = s.ReadInt32LE(pos);
            if (nameLen is <= 0 or > 260) return false;
            pos = checked(pos + 4 + nameLen + 0x0C + 16 + 0x28);
            if (pos > maxRead) return false;
        }
        return KaguyaAps3ImageDecoder.TryReadCompression(s, pos, l, forProbe, out isPacked, out packedSize, out unpackedSize, out dataOffset);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryLocatePayload(s, c.Limits, forProbe: false, out bool isPacked, out long packedSize, out long unpackedSize, out long dataOffset),
            "Invalid APS header.");
        return KaguyaAps3ImageDecoder.DecodeEmbeddedApAsync(name, s, isPacked, packedSize, unpackedSize, dataOffset, c);
    }
}
