// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// Key PAK
public sealed class KeyPakArchiveFormat() : ClassicArchive("archive.key.pak", "Key PAK", "Key", ".pak")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x30 || l.MaxProbeBytes < 0x28) return false;
        long dataOff = s.ReadUInt32LE(0);
        int count = s.ReadInt32LE(4);
        uint blockSize = s.ReadUInt32LE(0xC);
        if (count <= 0 || count > l.MaxEntryCount || blockSize == 0) return false;
        if (dataOff <= 0x24 || dataOff >= s.Length || dataOff > l.MaxIndexBytes) return false;
        long firstOff = dataOff / blockSize;
        if (firstOff * blockSize != dataOff || firstOff > uint.MaxValue) return false;
        long idx = FindIndexOffset(s, dataOff, (uint)firstOff);
        if (idx < 0 || idx + (long)count * 8L > dataOff) return false;
        long off = (long)s.ReadUInt32LE(idx) * blockSize;
        long size = s.ReadUInt32LE(idx + 4);
        return off == dataOff && size >= 0 && off + size <= s.Length;
    }

    private static long FindIndexOffset(IBinarySource s, long dataOff, uint firstOff)
    {
        byte[] header = Bytes(s, 0x24, dataOff - 0x24, dataOff);
        for (int pos = 0; pos + 4 <= header.Length; pos += 4)
        {
            if (U32(header, pos) == firstOff)
                return 0x24 + pos;
        }
        return -1;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long dataOff = s.ReadUInt32LE(0);
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        uint blockSize = s.ReadUInt32LE(0xC);
        Require(blockSize > 0, "Invalid Key PAK block size.");
        uint firstOff = checked((uint)(dataOff / blockSize));
        byte flags = s.ReadUInt8(0x21);
        long idxOff = FindIndexOffset(s, dataOff, firstOff);
        Require(idxOff >= 0x24 && idxOff + (long)count * 8L <= dataOff, "Invalid Key PAK index offset.");

        string[] names = new string[count];
        if ((flags & 2) != 0)
        {
            long namesOff = s.ReadUInt32LE(idxOff - 4);
            Require(namesOff >= 0 && namesOff < dataOff, "Invalid Key PAK names offset.");
            byte[] namesBuf = Bytes(s, namesOff, dataOff - namesOff, c.Limits.MaxIndexBytes);
            int p = 0;
            for (int i = 0; i < count; i++)
            {
                Require(p < namesBuf.Length, "Truncated Key PAK name table.");
                int len = Wave5Shared.ReadCStringLength(namesBuf, p, namesBuf.Length - p);
                string raw = Utf8.GetString(namesBuf, p, len);
                names[i] = Wave5Shared.SafeNameOrFallback(raw, $"{i:D5}");
                p += len + 1;
            }
        }
        else
        {
            for (int i = 0; i < count; i++) names[i] = $"{i:D5}";
        }

        byte[] table = Bytes(s, idxOff, (long)count * 8L, c.Limits.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            long off = (long)U32(table, i * 8) * blockSize;
            long size = U32(table, i * 8 + 4);
            Bounds(off, size, s.Length);
            string entryName = names[i];
            if (string.IsNullOrEmpty(Path.GetExtension(entryName)) && size >= 4)
            {
                byte[] sig = Wave5Shared.ReadRawPrefixOrSniff(s, off, size);
                string ext = SniffKeyExt(sig);
                if (!string.IsNullOrEmpty(ext)) entryName += ext;
            }
            yield return new(entryName, off, size);
        }
    }

    private static string SniffKeyExt(ReadOnlySpan<byte> sig)
    {
        if (sig.Length >= 6 && sig[..6].SequenceEqual("OGGPAK"u8)) return ".oggpak";
        if (sig.Length >= 3 && sig[0] == 'C' && sig[1] == 'Z' && sig[2] is >= (byte)'0' and <= (byte)'4')
            return $".cz{(char)sig[2]}";
        return sig.Length >= 4 ? Wave2.DetectExt(sig) : string.Empty;
    }
}

// Key CZ (CZ0..CZ4)
public sealed class KeyCzImageDecoder() : ClassicImage("image.key.cz", "Key CZ", "Key", ".cz", ".cz0", ".cz1", ".cz2", ".cz3", ".cz4")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x10 || l.MaxProbeBytes < 0x10) return false;
        byte[] h = Bytes(s, 0, 0x10, 0x10);
        if (h[0] != 'C' || h[1] != 'Z' || h[2] is < (byte)'0' or > (byte)'4') return false;
        uint headerLen = U32(h, 4);
        int w = U16(h, 8), hgt = U16(h, 10), bpp = U16(h, 12);
        return headerLen >= 0x10 && headerLen <= s.Length && bpp is 8 or 32 &&
               w > 0 && hgt > 0 && w <= l.MaxImageDimension && hgt <= l.MaxImageDimension;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 0, 0x10, 0x10);
        int version = hdr[2] - '0';
        long headerLen = U32(hdr, 4);
        int w = Size(U16(hdr, 8), c.Limits.MaxImageDimension);
        int h = Size(U16(hdr, 10), c.Limits.MaxImageDimension);
        int bpp = U16(hdr, 12);
        int offX = 0, offY = 0;
        if (headerLen > 0x18 && s.Length >= 0x14)
        {
            offX = s.ReadInt16LE(0x10);
            offY = s.ReadInt16LE(0x12);
        }

        int rgbaLen = Pixels(w, h, c.Limits);
        long pos = headerLen;
        byte[]? palette = null;
        if (bpp == 8)
        {
            Bounds(pos, 0x400, s.Length);
            palette = Bytes(s, pos, 0x400, 0x400);
            pos += 0x400;
        }

        int outLen = checked(w * h * bpp / 8);
        byte[] raw = version == 0
            ? Bytes(s, pos, outLen, c.Limits.MaxDecodedImageBytes, c.CancellationToken)
            : UnpackCz1(s, pos, outLen, c);

        if (version == 2)
        {
            Require((raw.Length & 3) == 0 && (w * bpp / 8) % 4 == 0, "CZ2 row width must be 4-byte aligned.");
            int stride = w * bpp / 8 / 4;
            int third = (h + 2) / 3;
            uint[] px = new uint[raw.Length / 4];
            Buffer.BlockCopy(raw, 0, px, 0, raw.Length);
            for (int y = 0; y < h; y++)
            {
                if (y % third == 0) continue;
                int dst = stride * y;
                for (int x = 0; x < stride; x++) px[dst + x] = unchecked(px[dst + x] + px[dst + x - stride]);
            }
            Buffer.BlockCopy(px, 0, raw, 0, raw.Length);
        }
        else if (version == 3)
        {
            int stride = w * bpp / 8;
            int third = (h + 2) / 3;
            for (int y = 0; y < h; y++)
            {
                if (y % third == 0) continue;
                int dst = y * stride;
                for (int x = 0; x < stride; x++) raw[dst + x] = unchecked((byte)(raw[dst + x] + raw[dst + x - stride]));
            }
        }
        else if (version == 4)
        {
            Require(bpp == 32, "CZ4 requires 32bpp.");
            int third = (h + 2) / 3;
            int rgbStride = w * 3;
            for (int y = 0; y < h; y++)
            {
                if (y % third == 0) continue;
                int dst = y * rgbStride;
                for (int x = 0; x < rgbStride; x++) raw[dst + x] = unchecked((byte)(raw[dst + x] + raw[dst + x - rgbStride]));
            }
            int pixelCount = w * h;
            int alphaStart = pixelCount * 3;
            for (int y = 0; y < h; y++)
            {
                if (y % third == 0) continue;
                int dst = alphaStart + y * w;
                for (int x = 0; x < w; x++) raw[dst + x] = unchecked((byte)(raw[dst + x] + raw[dst + x - w]));
            }
            byte[] rgba4 = new byte[rgbaLen];
            for (int i = 0; i < pixelCount; i++)
            {
                int pr = i * 3, pd = i * 4;
                rgba4[pd] = raw[pr];
                rgba4[pd + 1] = raw[pr + 1];
                rgba4[pd + 2] = raw[pr + 2];
                rgba4[pd + 3] = raw[alphaStart + i];
            }
            return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba4) { OffsetX = offX, OffsetY = offY }]));
        }

        byte[] rgba;
        if (bpp == 8)
        {
            rgba = new byte[rgbaLen];
            for (int i = 0; i < w * h; i++)
            {
                int pi = raw[i] * 4, di = i * 4;
                rgba[di] = palette![pi];
                rgba[di + 1] = palette[pi + 1];
                rgba[di + 2] = palette[pi + 2];
                rgba[di + 3] = palette[pi + 3];
            }
        }
        else
        {
            rgba = raw; // CZ0..3 32bpp is already RGBA byte order
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba) { OffsetX = offX, OffsetY = offY }]));
    }

    private static byte[] UnpackCz1(IBinarySource s, long pos, int outLen, OperationContext c)
    {
        Bounds(pos, 4, s.Length);
        int partCount = Size(s.ReadInt32LE(pos), c.Limits.MaxEntryCount);
        pos += 4;
        int[] partSizes = new int[partCount];
        long total = 0;
        for (int i = 0; i < partCount; i++)
        {
            Bounds(pos, 8, s.Length);
            int partSize = checked(s.ReadInt32LE(pos) * 2);
            Require(partSize >= 0, "Invalid CZ part size.");
            partSizes[i] = partSize;
            total = checked(total + partSize);
            pos += 8;
        }
        Bounds(pos, total, s.Length);
        byte[] output = new byte[outLen];
        var cache = new Dictionary<int, (int Start, int Length)>();
        int dst = 0;
        for (int i = 0; i < partCount; i++)
        {
            cache.Clear();
            byte[] part = Bytes(s, pos, partSizes[i], c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            pos += partSizes[i];
            for (int j = 0; j + 1 < part.Length; j += 2)
            {
                if ((dst & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                if (part[j + 1] == 0)
                {
                    Require(dst < output.Length, "CZ output overflow.");
                    output[dst++] = part[j];
                }
                else
                {
                    dst += CopyRange(part, GetOffset(part, j), output, dst, cache, 0);
                }
            }
        }
        return output;
    }

    private static int GetOffset(byte[] input, int src) => ((input[src] | (input[src + 1] << 8)) - 0x101) * 2;

    private static int CopyRange(byte[] input, int src, byte[] output, int dst, Dictionary<int, (int Start, int Length)> cache, int depth)
    {
        Require(depth <= 1024, "CZ dictionary recursion depth exceeded.");
        if (cache.TryGetValue(src, out var range))
        {
            Require(range.Start >= 0 && dst + range.Length <= output.Length, "CZ cached copy out of bounds.");
            for (int i = 0; i < range.Length; i++) output[dst + i] = output[range.Start + i];
            return range.Length;
        }
        Require(src >= 0 && src + 3 < input.Length, "Invalid CZ dictionary offset.");
        int start = dst;
        if (input[src + 1] == 0)
        {
            Require(dst < output.Length, "CZ output overflow.");
            output[dst++] = input[src];
        }
        else if (GetOffset(input, src) == src)
        {
            Require(dst < output.Length, "CZ output overflow.");
            output[dst++] = 0;
        }
        else
        {
            dst += CopyRange(input, GetOffset(input, src), output, dst, cache, depth + 1);
        }

        if (input[src + 3] == 0)
        {
            Require(dst < output.Length, "CZ output overflow.");
            output[dst++] = input[src + 2];
        }
        else if (GetOffset(input, src + 2) == src)
        {
            Require(dst < output.Length, "CZ output overflow.");
            output[dst++] = output[start];
        }
        else
        {
            Require(dst < output.Length, "CZ output overflow.");
            output[dst++] = CopyOne(input, GetOffset(input, src + 2), depth + 1);
        }

        cache[src] = (start, dst - start);
        return dst - start;
    }

    private static byte CopyOne(byte[] input, int src, int depth)
    {
        Require(depth <= 1024, "CZ dictionary recursion depth exceeded.");
        Require(src >= 0 && src + 1 < input.Length, "Invalid CZ dictionary offset.");
        if (input[src + 1] == 0) return input[src];
        int next = GetOffset(input, src);
        return next == src ? (byte)0 : CopyOne(input, next, depth + 1);
    }
}

// Key OGGPAK Audio
public sealed class KeyOggPakAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.key.oggpak";
    public string DisplayName => "Key OGGPAK";
    public string EngineFamily => "Key";
    public IReadOnlyList<string> KnownExtensions => [".oggpak"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x13 || source.Length < 0x13)
            return FormatProbeResult.NoMatch(FormatId);
        try
        {
            byte[] header = Bytes(source, 0, 0x13, 0x13);
            if (!header.AsSpan(0, 6).SequenceEqual("OGGPAK"u8))
                return FormatProbeResult.NoMatch(FormatId);
            long len = U32(header, 0xB);
            if (len < 4 || 0xFL + len > source.Length || !header.AsSpan(0xF, 4).SequenceEqual("OggS"u8))
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.98, ["OGGPAK"]);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return FormatProbeResult.NoMatch(FormatId);
        }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            Bounds(0, 0xF, source.Length);
            byte[] header = Bytes(source, 0, 0xF, 0xF);
            if (!header.AsSpan(0, 6).SequenceEqual("OGGPAK"u8))
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid OGGPAK header.", virtualName);
            int len = Size(U32(header, 0xB), context.Limits.MaxMemoryCacheBytes);
            Bounds(0xF, len, source.Length);
            byte[] data = new byte[len];
            await source.ReadExactlyAtAsync(0xF, data, context.CancellationToken).ConfigureAwait(false);
            if (data.Length < 4 || !data.AsSpan(0, 4).SequenceEqual("OggS"u8))
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "OGGPAK payload is not valid Ogg.", virtualName);
            return Result<DecodedAudio>.Ok(new DecodedAudio(data, "ogg", SuggestedExtension: ".ogg"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<DecodedAudio>(ex, virtualName);
        }
    }
}
