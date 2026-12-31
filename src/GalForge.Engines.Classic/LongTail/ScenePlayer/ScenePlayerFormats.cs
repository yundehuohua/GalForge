// Format references (MIT): GARbro-Mod ArcFormats/ScenePlayer/ArcPMA.cs, ArcPMX.cs, AudioPMW.cs & ImagePMP.cs (morkt).
using System.IO.Compression;

namespace GalForge.Engines.Classic;

internal static class ScenePlayerCodec
{
    private const byte XorKey = 0x21;

    internal static bool HasXorZlibHeader(IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 6 || l.MaxProbeBytes < 2) return false;
        byte cmf = (byte)(s.ReadUInt8(0) ^ XorKey);
        byte flg = (byte)(s.ReadUInt8(1) ^ XorKey);
        return cmf == 0x78 && (((cmf << 8) | flg) % 31) == 0;
    }

    internal static byte[] DecompressPrefix(IBinarySource s, int maxOutput, long maxProbeInput, CancellationToken ct)
    {
        int readLen = (int)Math.Min(s.Length, Math.Max(64L, maxProbeInput));
        byte[] raw = s.ReadBytesAt(0, readLen);
        for (int i = 0; i < raw.Length; i++) raw[i] ^= XorKey;
        using var ms = new MemoryStream(raw, writable: false);
        using var zlib = new ZLibStream(ms, CompressionMode.Decompress);
        byte[] outBuf = new byte[maxOutput];
        int total = 0;
        while (total < maxOutput)
        {
            ct.ThrowIfCancellationRequested();
            int n = zlib.Read(outBuf, total, maxOutput - total);
            if (n <= 0) break;
            total += n;
        }
        return total == maxOutput ? outBuf : outBuf.AsSpan(0, total).ToArray();
    }

    internal static byte[] DecompressAll(IBinarySource s, long maxBytes, CancellationToken ct)
    {
        byte[] raw = Bytes(s, 0, s.Length, maxBytes, ct);
        for (int i = 0; i < raw.Length; i++)
        {
            if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            raw[i] ^= XorKey;
        }
        return Wave7Batch4Helper.UnpackZlibBounded(raw, maxBytes, ct);
    }
}

internal sealed class ScenePlayerPmaArchive()
    : ClassicFormat("archive.sceneplayer.pma", "ScenePlayer PMA", "ScenePlayer", ".pma"), IArchiveFormat
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !ScenePlayerCodec.HasXorZlibHeader(s, l)) return false;
        try
        {
            byte[] prefix = ScenePlayerCodec.DecompressPrefix(s, 16, l.MaxProbeBytes, default);
            if (prefix.Length < 11) return false;
            int count = I32(prefix, 0);
            if (count <= 0 || count > l.MaxEntryCount) return false;
            return prefix[5] == (byte)'B' && prefix[6] == (byte)'M';
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
        {
            return false;
        }
    }

    public ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Extension(virtualName) && ScenePlayerCodec.HasXorZlibHeader(source, context.Limits), "Invalid PMA header.");
            long max = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
            byte[] data = ScenePlayerCodec.DecompressAll(source, max, context.CancellationToken);
            Require(data.Length >= 4, "Truncated PMA payload.");
            int count = Size(I32(data, 0), context.Limits.MaxEntryCount);
            Require(count > 0, "Empty PMA archive.");

            string stem = Path.GetFileNameWithoutExtension(virtualName);
            if (string.IsNullOrWhiteSpace(stem)) stem = "pma";
            var entries = new List<Wave6Batch4Helper.SessionEntry>(count);
            long pos = 4;
            for (int i = 0; i < count; i++)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                Bounds(pos, 7, data.Length);
                pos++; // frame flag
                long bmpOff = pos;
                Require(data[bmpOff] == (byte)'B' && data[bmpOff + 1] == (byte)'M', "Invalid PMA BMP frame signature.");
                uint size = U32(data, (int)bmpOff + 2);
                Bounds(bmpOff, size, data.Length);
                int capOff = (int)bmpOff, capSize = (int)size;
                entries.Add(new Wave6Batch4Helper.SessionEntry($"{stem}#{i}.bmp", capOff, capSize, capSize,
                    _ => data.AsSpan(capOff, capSize).ToArray()));
                pos = bmpOff + size;
            }
            return ValueTask.FromResult(Result<IArchiveSession>.Ok(
                new Wave6Batch4Helper.Batch4Session(this, virtualName, source, entries)));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<IArchiveSession>(ex, virtualName));
        }
    }
}

internal sealed class ScenePlayerPmxArchive()
    : ClassicFormat("archive.sceneplayer.pmx", "ScenePlayer PMX", "ScenePlayer", ".pmx"), IArchiveFormat
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !ScenePlayerCodec.HasXorZlibHeader(s, l)) return false;
        try
        {
            byte[] prefix = ScenePlayerCodec.DecompressPrefix(s, 0x28, l.MaxProbeBytes, default);
            if (prefix.Length < 0x28) return false;
            int count = I32(prefix, 0);
            if (count <= 0 || count > l.MaxEntryCount) return false;
            string first = NameLenient(prefix.AsSpan(4, 0x20));
            return Wave6Batch4Helper.TryNormalizeRelativePath(first, out _);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
        {
            return false;
        }
    }

    public ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Extension(virtualName) && ScenePlayerCodec.HasXorZlibHeader(source, context.Limits), "Invalid PMX header.");
            long max = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
            byte[] data = ScenePlayerCodec.DecompressAll(source, max, context.CancellationToken);
            Require(data.Length >= 4, "Truncated PMX payload.");
            int count = Size(I32(data, 0), context.Limits.MaxEntryCount);
            Require(count > 0, "Empty PMX archive.");
            long tableBytes = Size((long)count * 0x24L, context.Limits.MaxIndexBytes);
            Bounds(4, tableBytes, data.Length);

            var entries = new List<Wave6Batch4Helper.SessionEntry>(count);
            long dataOff = 4L + tableBytes;
            for (int i = 0; i < count; i++)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                int p = 4 + i * 0x24;
                string rawName = NameLenient(data.AsSpan(p, 0x20));
                Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName), "Invalid PMX entry name.");
                long size = U32(data, p + 0x20);
                Bounds(dataOff, size, data.Length);
                int capOff = (int)dataOff, capSize = (int)size;
                entries.Add(new Wave6Batch4Helper.SessionEntry(safeName, capOff, capSize, capSize,
                    _ => data.AsSpan(capOff, capSize).ToArray()));
                dataOff += size;
            }
            return ValueTask.FromResult(Result<IArchiveSession>.Ok(
                new Wave6Batch4Helper.Batch4Session(this, virtualName, source, entries)));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<IArchiveSession>(ex, virtualName));
        }
    }
}

internal sealed class ScenePlayerPmwAudio() : LongTailAudio("ScenePlayer", "PMW", ".pmw")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!ScenePlayerCodec.HasXorZlibHeader(s, l)) return false;
        try
        {
            byte[] prefix = ScenePlayerCodec.DecompressPrefix(s, 12, l.MaxProbeBytes, default);
            return prefix.Length >= 12 && prefix.AsSpan(0, 4).SequenceEqual("RIFF"u8) &&
                   prefix.AsSpan(8, 4).SequenceEqual("WAVE"u8);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
        {
            return false;
        }
    }

    protected override DecodedAudio Decode(IBinarySource source, OperationContext context)
    {
        long max = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
        byte[] wav = ScenePlayerCodec.DecompressAll(source, max, context.CancellationToken);
        Require(wav.Length >= 44 && wav.AsSpan(0, 4).SequenceEqual("RIFF"u8) && wav.AsSpan(8, 4).SequenceEqual("WAVE"u8),
            "PMW payload is not a valid WAV stream.");
        int channels = U16(wav, 22);
        int rate = I32(wav, 24);
        int bits = U16(wav, 34);
        return new DecodedAudio(wav, "wav", rate > 0 ? rate : null, channels > 0 ? channels : null, bits > 0 ? bits : null, ".wav");
    }
}

internal sealed class ScenePlayerPmpImage() : ClassicImage("image.sceneplayer.pmp", "ScenePlayer PMP", "ScenePlayer", ".pmp")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!ScenePlayerCodec.HasXorZlibHeader(s, l)) return false;
        try
        {
            byte[] prefix = ScenePlayerCodec.DecompressPrefix(s, 30, l.MaxProbeBytes, default);
            return Wave7Batch1Helper.IsValidBmpHeader(prefix, 0, l);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
        {
            return false;
        }
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        long max = Math.Min(c.Limits.MaxMemoryCacheBytes, c.Limits.MaxExtractionBytes);
        byte[] bmp = ScenePlayerCodec.DecompressAll(s, max, c.CancellationToken);
        Require(Wave7Batch1Helper.IsValidBmpHeader(bmp, bmp.Length, c.Limits), "PMP payload is not a valid BMP image.");
        var (w, h, rgba) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
