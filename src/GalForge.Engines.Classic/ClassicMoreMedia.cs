namespace GalForge.Engines.Classic;

// Expose each nonempty record as a standalone single-frame file. The archive
// probe rejects single frames so that the explorer cannot recurse indefinitely.
internal sealed class FrameSequenceArchive(bool cp3) : ClassicArchive(
    cp3 ? "archive.seraphim.cp3" : "archive.patisserie.raw",
    cp3 ? "Seraphim CP3X" : "Patisserie RAW", cp3 ? "Seraphim" : "Patisserie", cp3 ? ".cp3" : ".raw")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(cp3 ? "CP3X"u8 : "RAW\u0004"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 28) return false;
        if (cp3) return s.Length >= 76 && Magic(s, "CP3X"u8) &&
            s.ReadInt32LE(8) > 1 && s.ReadInt32LE(8) <= Math.Min(l.MaxEntryCount, (s.Length - 44) / 16);
        if (s.Length < 48 || !Magic(s, "RAW\u0004"u8)) return false;
        long length = s.ReadUInt32LE(4);
        return length <= s.Length - 8 && 40L + Pixels(s.ReadInt32LE(20), s.ReadInt32LE(24), l) <= length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int prefix = cp3 ? 44 : 8, header = cp3 ? 16 : 20;
        long end = cp3 ? s.Length : 8L + s.ReadUInt32LE(4);
        int count = cp3 ? s.ReadInt32LE(8) : int.MaxValue;
        long p = prefix;
        string stem = Path.GetFileNameWithoutExtension(name);
        int i = 0;
        while (p < end && i < count)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Size(i + 1L, c.Limits.MaxEntryCount);
            Size((long)(i + 1) * header, c.Limits.MaxIndexBytes);
            Bounds(p, header, end);
            int w = s.ReadInt32LE(p + header - 8), h = s.ReadInt32LE(p + header - 4);
            if (cp3 && w == 0 && h == 0) { p += header; i++; continue; }
            long length = header + (long)Pixels(w, h, c.Limits);
            Bounds(p, length, end);
            long offset = p;
            string path = $"{stem}#{i:D4}" + (cp3 ? ".cp3" : ".raw");
            yield return new Item(path, offset, length, length + prefix, ctx =>
            {
                byte[] result = new byte[Size(length + prefix, ctx.Limits.MaxMemoryCacheBytes)];
                ctx.CancellationToken.ThrowIfCancellationRequested();
                s.ReadExactlyAt(0, result.AsSpan(0, prefix));
                if (cp3) BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(8), 1);
                else BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), checked((int)length));
                s.ReadExactlyAt(offset, result.AsSpan(prefix));
                return result;
            });
            p += length;
            i++;
        }
        Require(cp3 ? i == count : p == end);
    }
}

internal sealed class DigitalWorksTxImage() : ClassicImage("image.digitalworks.tx", "DigitalWorks TX", "DigitalWorks", ".tx", ".tmx")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("TX"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 7 || s.Length <= 16 || !Magic(s, "TX"u8)) return false;
        int channels = s.ReadUInt8(6);
        if (channels is not (1 or 3 or 4)) return false;
        int npix = Pixels(s.ReadUInt16LE(2) * 256, s.ReadUInt16LE(4) * 256, l) / 4;
        return s.Length == 16 + (long)npix * channels + (channels == 1 ? 1024 : 0);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int width = s.ReadUInt16LE(2) * 256, height = s.ReadUInt16LE(4) * 256, channels = s.ReadUInt8(6);
        byte[] output = new byte[Pixels(width, height, c.Limits)];
        byte[]? palette = channels == 1 ? Bytes(s, s.Length - 1024, 1024, c.Limits.MaxMetadataBytes) : null;
        byte[] block = new byte[Size(256 * 256 * channels, c.Limits.MaxMemoryCacheBytes)];
        long offset = 16;
        for (int top = 0; top < height; top += 256)
        for (int left = 0; left < width; left += 256)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            s.ReadExactlyAt(offset, block);
            offset += block.Length;
            int src = 0;
            for (int y = top; y < top + 256; y++)
            {
                int dst = 4 * (y * width + left);
                for (int x = 0; x < 256; x++, src += channels, dst += 4)
                {
                    int k = palette == null ? src : 4 * block[src];
                    var color = palette ?? block;
                    output[dst] = color[k + 2];
                    output[dst + 1] = color[k + 1];
                    output[dst + 2] = color[k];
                    output[dst + 3] = channels == 3 ? (byte)255 : color[k + 3];
                }
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, output)]));
    }
}

internal sealed class WildBugWpnAudio() : ClassicFormat("audio.wildbug.wpn", "WildBug WPN", "WildBug", ".wpn"), IAudioDecoder
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("WBD\u001aWAV"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 36 || s.Length < 52 || !Magic(s, "WBD\u001aWAV"u8) || s.ReadInt32LE(8) < 2) return false;
        long fmt = s.ReadUInt32LE(16), fmtSize = s.ReadUInt32LE(20), pos = s.ReadUInt32LE(28), size = s.ReadUInt32LE(32);
        return fmt >= 36 && fmtSize is >= 16 and <= 65536 && fmtSize <= l.MaxMetadataBytes &&
            pos >= 36 && size > 0 && fmt + fmtSize <= s.Length && pos + size <= s.Length &&
            (fmt + fmtSize <= pos || pos + size <= fmt) && s.ReadUInt16LE(fmt + 2) is >= 1 and <= 8 &&
            s.ReadUInt32LE(fmt + 4) is > 0 and <= 768000;
    }

    public ValueTask<Result<DecodedAudio>> DecodeAsync(string name, IBinarySource s, OperationContext c)
    {
        try
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(name, s, c.Limits));
            int fmtSize = s.ReadInt32LE(20), size = Size(s.ReadUInt32LE(32), c.Limits.MaxMemoryCacheBytes);
            int dataHeader = 20 + fmtSize + (fmtSize & 1);
            int total = Size(dataHeader + 8L + size + (size & 1), Math.Min(c.Limits.MaxExtractionBytes, c.Limits.MaxMemoryCacheBytes));
            byte[] wav = new byte[total];
            "RIFF"u8.CopyTo(wav);
            BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4), total - 8);
            "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
            BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16), fmtSize);
            s.ReadExactlyAt(s.ReadUInt32LE(16), wav.AsSpan(20, fmtSize));
            "data"u8.CopyTo(wav.AsSpan(dataHeader));
            BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(dataHeader + 4), size);
            s.ReadExactlyAt(s.ReadUInt32LE(28), wav.AsSpan(dataHeader + 8, size));
            return ValueTask.FromResult(Result<DecodedAudio>.Ok(new(wav, "wav", I32(wav, 24), U16(wav, 22), U16(wav, 34), ".wav")));
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<DecodedAudio>(ex, name));
        }
    }
}
