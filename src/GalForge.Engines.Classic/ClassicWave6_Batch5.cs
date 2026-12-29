// Format references (MIT): GARbro-Mod ArcFormats for Palette CHR, QLIE ABMP/ABMP7, Rits HBM,
// SAS5 SEC5/SEP5, ShiinaRio WARC 1.0, Softpal VAFS, Unity BIN/IDX, Unity DSM, Unity SpVM,
// Unity PMaster DAT, Unity Utage Image, Xuse BIN/GD/BG/H/WAG/WVB/MIKO/KOTORI, and Yatagarasu PKG v2.
using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using SkiaSharp;

namespace GalForge.Engines.Classic;

internal static class Wave6Batch5Helper
{
    internal static readonly byte[] PngHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    internal static readonly byte[] PngFooter = [0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82];

    internal static bool IsAllZeroOrStandard(IBinarySource source, ResourceLimits limits)
    {
        if (source.Length <= 0 || limits.MaxProbeBytes <= 0)
            return true;

        int take = (int)Math.Min(source.Length, Math.Min(limits.MaxProbeBytes, 64));
        byte[] head = new byte[take];
        source.ReadExactlyAt(0, head);

        bool anyNonZero = false;
        for (int i = 0; i < head.Length; i++)
        {
            if (head[i] != 0) { anyNonZero = true; break; }
        }
        if (!anyNonZero)
            return true;

        return StartsWithStandardMagic(head);
    }

    internal static bool StartsWithStandardMagic(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 2 && head[0] == (byte)'M' && head[1] == (byte)'Z') // PE / DOS executable
            return true;
        if (head.Length >= 4 && head[..4].SequenceEqual("\x7fELF"u8)) // ELF executable
            return true;
        if (head.Length >= 8 && head[..8].SequenceEqual(PngHeader))
            return true;
        if (head.Length >= 2 && head[0] == (byte)'B' && head[1] == (byte)'M')
            return true;
        if (head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF)
            return true;
        if (head.Length >= 4 && head[..4].SequenceEqual("GIF8"u8))
            return true;
        if (head.Length >= 4 && head[..4].SequenceEqual("RIFF"u8)) // WAV / WEBP / AVI
            return true;
        if (head.Length >= 4 && head[0] == (byte)'P' && head[1] == (byte)'K' &&
            ((head[2] == 3 && head[3] == 4) || (head[2] == 5 && head[3] == 6) || (head[2] == 7 && head[3] == 8)))
            return true;
        if (head.Length >= 8 && head.Slice(4, 4).SequenceEqual("ftyp"u8)) // MP4 / ISO BMFF
            return true;
        if (head.Length >= 4 && head[..4].SequenceEqual("OggS"u8))
            return true;
        if (head.Length >= 3 && head[..3].SequenceEqual("ID3"u8))
            return true;
        if (head.Length >= 2 && head[0] == 0xFF && (head[1] & 0xE0) == 0xE0 && (head[1] & 0x06) != 0)
            return true;
        return false;
    }

    internal static bool IsAsciiTag(ReadOnlySpan<byte> tag)
    {
        if (tag.Length != 4) return false;
        for (int i = 0; i < 4; i++)
        {
            byte b = tag[i];
            if (b is < 0x20 or > 0x7E) return false;
        }
        return true;
    }

    internal static bool IsUpperTag(ReadOnlySpan<byte> tag)
    {
        if (tag.Length != 4) return false;
        for (int i = 0; i < 4; i++)
        {
            byte b = tag[i];
            if (b is not ((>= (byte)'A' and <= (byte)'Z') or (>= (byte)'0' and <= (byte)'9') or (byte)'_' or (byte)' '))
                return false;
        }
        return true;
    }

    internal static string SanitizeName(string raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;
        var sb = new StringBuilder(raw.Length);
        foreach (char ch in raw)
        {
            if (char.IsControl(ch)) continue;
            if (ch is ':' or '*' or '?' or '"' or '<' or '>' or '|') sb.Append('_');
            else sb.Append(ch);
        }
        string cleaned = sb.ToString().Trim().TrimStart('/', '\\');
        if (string.IsNullOrEmpty(cleaned))
            return fallback;
        string[] parts = cleaned.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var safeParts = new List<string>(parts.Length);
        foreach (string part in parts)
        {
            if (part is "." or "..") continue;
            safeParts.Add(part);
        }
        return safeParts.Count == 0 ? fallback : string.Join('/', safeParts);
    }

    internal static string Deduplicate(string path, HashSet<string> used, Dictionary<string, int> nextSuffix)
    {
        if (used.Add(path))
            return path;
        int slash = path.LastIndexOf('/');
        string dir = slash >= 0 ? path[..(slash + 1)] : string.Empty;
        string file = slash >= 0 ? path[(slash + 1)..] : path;
        int dot = file.LastIndexOf('.');
        string stem = dot > 0 ? file[..dot] : file;
        string ext = dot > 0 ? file[dot..] : string.Empty;
        int n = nextSuffix.TryGetValue(path, out int stored) ? stored : 2;
        while (true)
        {
            string candidate = $"{dir}{stem}_{n}{ext}";
            n = checked(n + 1);
            if (used.Add(candidate))
            {
                nextSuffix[path] = n;
                return candidate;
            }
        }
    }

    internal static string DetectExtWithId3(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 3 && head[..3].SequenceEqual("ID3"u8)) return ".mp3";
        if (head.Length >= 2 && head[0] == 0xFF && (head[1] & 0xE0) == 0xE0 && (head[1] & 0x06) != 0) return ".mp3";
        return Wave2.DetectExt(head);
    }

    internal static string StemOrDefault(string name, string fallback)
    {
        string stem = Path.GetFileNameWithoutExtension(name);
        return string.IsNullOrWhiteSpace(stem) ? fallback : stem;
    }

    internal static byte[] ReadZlibExact(byte[] packed, int offset, int length, int expectedLength, long maxBytes, CancellationToken ct)
    {
        Bounds(offset, length, packed.Length);
        int outLen = Size(expectedLength, maxBytes);
        byte[] output = new byte[outLen];
        using var ms = new MemoryStream(packed, offset, length, writable: false);
        using var z = new ZLibStream(ms, CompressionMode.Decompress);
        int total = 0;
        while (total < outLen)
        {
            if ((total & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int read = z.Read(output, total, outLen - total);
            if (read <= 0) break;
            total += read;
        }
        Require(total == outLen, "Truncated zlib stream.");
        return output;
    }

    internal static byte[] EncodeRgbaPng(int width, int height, ReadOnlySpan<byte> rgba, CancellationToken ct)
    {
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var bitmap = new SKBitmap(info);
        var pixels = bitmap.GetPixelSpan();
        int rowBytes = width * 4;
        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            rgba.Slice(y * rowBytes, rowBytes).CopyTo(pixels.Slice(y * bitmap.RowBytes, rowBytes));
        }
        using var pixmap = bitmap.PeekPixels();
        using var data = pixmap.Encode(SKEncodedImageFormat.Png, 100);
        Require(data is not null, "Failed to encode PNG image.");
        return data!.ToArray();
    }

    internal static byte[] Unpack1Pc(byte[] input, long maxBytes, CancellationToken ct)
    {
        Require(input.Length >= 12 && U32(input, 0) == 0xFF435031u, "Invalid 1PC stream header.");
        bool shortCount = (input[4] & 1) != 0;
        int unpacked = Size(U32(input, 8), maxBytes);
        var output = new byte[unpacked];
        int p = 12, written = 0;
        byte[] left = new byte[256];
        byte[] right = new byte[256];
        byte[] stack = new byte[256];
        while (p < input.Length)
        {
            ct.ThrowIfCancellationRequested();
            for (int i = 0; i < 256; i++) left[i] = (byte)i;
            for (int i = 0; i < 256;)
            {
                Require(p < input.Length, "Truncated 1PC dictionary.");
                int run = input[p++];
                if (run > 127)
                {
                    i += run - 127;
                    if (i >= 256) break;
                    run = 0;
                }
                Require(run < 256 - i, "Invalid 1PC dictionary run.");
                for (int j = 0; j <= run; j++, i++)
                {
                    Require(p < input.Length, "Truncated 1PC dictionary entry.");
                    left[i] = input[p++];
                    if (left[i] != i)
                    {
                        Require(p < input.Length, "Truncated 1PC dictionary pair.");
                        right[i] = input[p++];
                    }
                }
            }
            int countSize = shortCount ? 2 : 4;
            Bounds(p, countSize, input.Length);
            int count = shortCount ? U16(input, p) : I32(input, p);
            p += countSize;
            Bounds(p, count, input.Length);
            int end = p + count, depth = 0;
            while (p < end || depth != 0)
            {
                if ((written & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
                byte code = depth == 0 ? input[p++] : stack[--depth];
                int steps = 0;
                while (left[code] != code)
                {
                    Require(++steps < 256 && depth < stack.Length, "Cyclic 1PC byte pair.");
                    stack[depth++] = right[code];
                    code = left[code];
                }
                Require(written < output.Length, "1PC output overflow.");
                output[written++] = code;
            }
        }
        Require(written == output.Length, "1PC output size mismatch.");
        return output;
    }

    internal static byte[] UnpackIarLz(byte[] input, int unpackedLength, long maxBytes, CancellationToken ct)
    {
        int outLen = Size(unpackedLength, maxBytes);
        byte[] output = new byte[outLen];
        int src = 0, dst = 0, bits = 1, iter = 0;

        int GetBit()
        {
            if (bits == 1)
            {
                Bounds(src, 2, input.Length);
                bits = U16(input, src) | 0x10000;
                src += 2;
            }
            int b = bits & 1;
            bits >>= 1;
            return b;
        }

        while (dst < outLen)
        {
            if ((++iter & 0x3FFF) == 0)
                ct.ThrowIfCancellationRequested();

            if (GetBit() == 1)
            {
                Require(src < input.Length, "Truncated IAR literal stream.");
                output[dst++] = input[src++];
                continue;
            }

            int offset, count;
            if (GetBit() == 1)
            {
                int tmp = GetBit();
                if (GetBit() == 1) offset = 1;
                else if (GetBit() == 1) offset = 0x201;
                else
                {
                    tmp = (tmp << 1) | GetBit();
                    if (GetBit() == 1) offset = 0x401;
                    else
                    {
                        tmp = (tmp << 1) | GetBit();
                        if (GetBit() == 1) offset = 0x801;
                        else
                        {
                            offset = 0x1001;
                            tmp = (tmp << 1) | GetBit();
                        }
                    }
                }
                Require(src < input.Length, "Truncated IAR match offset.");
                offset += (tmp << 8) | input[src++];

                if (GetBit() == 1) count = 3;
                else if (GetBit() == 1) count = 4;
                else if (GetBit() == 1) count = 5;
                else if (GetBit() == 1) count = 6;
                else if (GetBit() == 1) count = 7 + GetBit();
                else if (GetBit() == 1)
                {
                    Require(src < input.Length, "Truncated IAR match count.");
                    count = 17 + input[src++];
                }
                else
                {
                    count = (GetBit() << 2) | (GetBit() << 1) | GetBit();
                    count += 9;
                }
            }
            else
            {
                count = 2;
                if (GetBit() == 1)
                {
                    int hi = (GetBit() << 10) | (GetBit() << 9) | (GetBit() << 8);
                    Require(src < input.Length, "Truncated IAR short match offset.");
                    offset = (hi | input[src++]) + 0x100;
                }
                else
                {
                    Require(src < input.Length, "Truncated IAR short match offset.");
                    offset = 1 + input[src++];
                    if (offset == 0x100)
                        break;
                }
            }

            Require(offset > 0 && offset <= dst && count <= outLen - dst, "Invalid IAR LZ back-reference.");
            for (int i = 0; i < count; i++, dst++)
                output[dst] = output[dst - offset];
        }
        return output;
    }

    internal sealed record SessionItem(
        string Path,
        long Offset,
        long Size,
        long Unpacked,
        Func<OperationContext, IBinarySource> Open);

    internal sealed class CustomSession(
        ClassicFormat format,
        string name,
        IBinarySource source,
        List<SessionItem> entries,
        IBinarySource? companion = null) : IArchiveSession
    {
        private int _disposed;
        public string FormatId => format.FormatId;
        public string EngineFamily => format.EngineFamily;
        public string SourceName => name;
        public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>();

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            await Task.CompletedTask;
            for (int i = 0; i < entries.Count; i++)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                context.CancellationToken.ThrowIfCancellationRequested();
                var item = entries[i];
                yield return new(new(i), item.Path, item.Path.Replace('\\', '/'), item.Size, item.Unpacked,
                    ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess);
            }
        }

        public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            context.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                Require(entryId.Value >= 0 && entryId.Value < entries.Count);
                var item = entries[(int)entryId.Value];
                if (item.Unpacked > context.Limits.MaxExtractionBytes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Entry exceeds extraction budget.");
                return ValueTask.FromResult(Result<IBinarySource>.Ok(item.Open(context)));
            }
            catch (UnauthorizedAccessException e)
            { return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.IoError, e.Message, name)); }
            catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
            { return ValueTask.FromResult(Failure<IBinarySource>(e, name)); }
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var result = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            if (!result.IsSuccess) return result.MapFailure<Stream>();
            using var entry = result.Value;
            return Result<Stream>.Ok(new BinarySourceReadStream(entry));
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                if (companion is not null)
                    await companion.DisposeAsync().ConfigureAwait(false);
                await source.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}

// 1. Palette CHR multi-frame PNG archive (ref ArcFormats/Palette/ArcCHR.cs)
public sealed class PaletteChrArchiveFormat()
    : ClassicArchive("archive.palette.chr", "Palette CHR", "Palette", ".chr")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 21 || l.MaxProbeBytes < 16 || !Magic(s, "char"u8)) return false;
        uint indexOff = s.ReadUInt32LE(4);
        if (indexOff < 21 || indexOff + 4L > s.Length) return false;
        byte[] ihdrTag = new byte[4];
        s.ReadExactlyAt(12, ihdrTag);
        if (!ihdrTag.AsSpan().SequenceEqual("IHDR"u8)) return false;
        long count = (long)s.ReadInt32LE(indexOff) + 1;
        return count >= 1 && count <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint indexOff = s.ReadUInt32LE(4);
        Require(indexOff >= 21 && indexOff + 4L <= s.Length, "Invalid CHR index offset.");
        int count = Size((long)s.ReadInt32LE(indexOff) + 1, c.Limits.MaxEntryCount);
        string baseName = Wave6Batch5Helper.StemOrDefault(name, "chr");
        var items = new List<Item>(count * 2);

        long baseBodyOff = 8;
        long baseBodySize = indexOff - 8;
        Bounds(baseBodyOff, baseBodySize, s.Length);
        items.Add(new($"{baseName}#0.png", baseBodyOff, baseBodySize,
            checked(baseBodySize + Wave6Batch5Helper.PngHeader.Length + Wave6Batch5Helper.PngFooter.Length),
            ctx => BuildPng(s, baseBodyOff, baseBodySize, 0, 0, injectOffsets: false, ctx)));

        long pos = indexOff + 4L;
        byte[] lenBuf = new byte[4];
        for (int i = 1; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(pos, 1, s.Length);
            int nameLen = s.ReadUInt8(pos++);
            Bounds(pos, nameLen + 4L, s.Length);
            string partName = Wave6Batch5Helper.SanitizeName(
                NameLenient(Bytes(s, pos, nameLen, c.Limits.MaxMetadataBytes, c.CancellationToken)),
                i.ToString(CultureInfo.InvariantCulture));
            pos += nameLen;
            s.ReadExactlyAt(pos, lenBuf);
            uint size = U32(lenBuf, 0);
            pos += 4;
            if (size > 8)
            {
                Bounds(pos, size, s.Length);
                short ox = (short)s.ReadUInt16LE(pos);
                short oy = (short)s.ReadUInt16LE(pos + 2);
                long bodyOff = pos + 8;
                long bodySize = size - 8;
                bool hasOffset = ox != 0 || oy != 0;
                long extra = hasOffset ? 21L : 0L;
                items.Add(new($"{baseName}#{partName}.png", bodyOff, bodySize,
                    checked(bodySize + Wave6Batch5Helper.PngHeader.Length + Wave6Batch5Helper.PngFooter.Length + extra),
                    ctx => BuildPng(s, bodyOff, bodySize, ox, oy, hasOffset, ctx)));

                items.Add(new($"{baseName}#blend#{partName}.png", bodyOff, bodySize, null,
                    ctx => BlendPng(s, baseBodyOff, baseBodySize, bodyOff, bodySize, ox, oy, ctx)));
            }
            pos = checked(pos + size);
        }
        return items;
    }

    private static byte[] BuildPng(IBinarySource s, long bodyOff, long bodySize, int ox, int oy, bool injectOffsets, OperationContext ctx)
    {
        byte[] body = Bytes(s, bodyOff, bodySize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
        using var ms = new MemoryStream(checked(body.Length + 40));
        ms.Write(Wave6Batch5Helper.PngHeader);
        if (injectOffsets && body.Length >= 12)
        {
            int ihdrLen = BinaryPrimitives.ReadInt32BigEndian(body.AsSpan(0, 4));
            int chunkTotal = checked(ihdrLen + 12);
            if (ihdrLen >= 0 && chunkTotal <= body.Length)
            {
                ms.Write(body, 0, chunkTotal);
                byte[] offsChunk = new byte[21];
                BinaryPrimitives.WriteInt32BigEndian(offsChunk.AsSpan(0, 4), 9);
                "oFFs"u8.CopyTo(offsChunk.AsSpan(4, 4));
                BinaryPrimitives.WriteInt32BigEndian(offsChunk.AsSpan(8, 4), ox);
                BinaryPrimitives.WriteInt32BigEndian(offsChunk.AsSpan(12, 4), oy);
                offsChunk[16] = 0;
                uint crc = Wave2.Crc32(offsChunk.AsSpan(4, 13));
                BinaryPrimitives.WriteUInt32BigEndian(offsChunk.AsSpan(17, 4), crc);
                ms.Write(offsChunk);
                ms.Write(body, chunkTotal, body.Length - chunkTotal);
            }
            else
            {
                ms.Write(body);
            }
        }
        else
        {
            ms.Write(body);
        }
        ms.Write(Wave6Batch5Helper.PngFooter);
        return ms.ToArray();
    }

    private static byte[] BlendPng(
        IBinarySource s, long baseOff, long baseSize, long overOff, long overSize, int ox, int oy, OperationContext ctx)
    {
        byte[] basePng = BuildPng(s, baseOff, baseSize, 0, 0, false, ctx);
        byte[] overPng = BuildPng(s, overOff, overSize, 0, 0, false, ctx);
        var (bw, bh, baseRgba) = SkiaImageRgba.Decode(basePng, ctx.Limits, ctx.CancellationToken);
        var (ow, oh, overRgba) = SkiaImageRgba.Decode(overPng, ctx.Limits, ctx.CancellationToken);
        for (int y = 0; y < oh; y++)
        {
            int dy = oy + y;
            if (dy < 0 || dy >= bh) continue;
            if ((y & 63) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
            for (int x = 0; x < ow; x++)
            {
                int dx = ox + x;
                if (dx < 0 || dx >= bw) continue;
                int sp = (y * ow + x) * 4;
                int dp = (dy * bw + dx) * 4;
                int sa = overRgba[sp + 3];
                if (sa == 0) continue;
                if (sa == 255)
                {
                    overRgba.AsSpan(sp, 4).CopyTo(baseRgba.AsSpan(dp, 4));
                }
                else
                {
                    int da = baseRgba[dp + 3];
                    int outA = sa + (da * (255 - sa) + 127) / 255;
                    if (outA > 0)
                    {
                        baseRgba[dp] = (byte)Math.Clamp((overRgba[sp] * sa + baseRgba[dp] * da * (255 - sa) / 255 + outA / 2) / outA, 0, 255);
                        baseRgba[dp + 1] = (byte)Math.Clamp((overRgba[sp + 1] * sa + baseRgba[dp + 1] * da * (255 - sa) / 255 + outA / 2) / outA, 0, 255);
                        baseRgba[dp + 2] = (byte)Math.Clamp((overRgba[sp + 2] * sa + baseRgba[dp + 2] * da * (255 - sa) / 255 + outA / 2) / outA, 0, 255);
                        baseRgba[dp + 3] = (byte)outA;
                    }
                }
            }
        }
        return Wave6Batch5Helper.EncodeRgbaPng(bw, bh, baseRgba, ctx.CancellationToken);
    }
}

// 2. QLIE ABMP v10-12 multi-frame archive (ref ArcFormats/Qlie/ArcABMP.cs)
public sealed class QlieAbmpArchiveFormat()
    : ClassicArchive("archive.qlie.abmp", "QLIE ABMP", "QLIE", ".b")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x10 || !Magic(s, "abmp"u8)) return false;
        int d0 = s.ReadUInt8(4), d1 = s.ReadUInt8(5), nul = s.ReadUInt8(6);
        if (nul != 0 || d0 is < (byte)'0' or > (byte)'9' || d1 is < (byte)'0' or > (byte)'9') return false;
        int version = (d0 - '0') * 10 + (d1 - '0');
        if (version is < 10 or > 12) return false;
        if (l.MaxProbeBytes >= 0x20)
        {
            byte[] tag = new byte[16];
            s.ReadExactlyAt(0x10, tag);
            if (!tag.AsSpan().StartsWith("abdata"u8) &&
                !tag.AsSpan().StartsWith("abimage10\0"u8) &&
                !tag.AsSpan().StartsWith("absound10\0"u8))
                return false;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        string baseName = Wave6Batch5Helper.StemOrDefault(name, "abmp");
        var items = new List<Item>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nextSuffix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        long pos = 0x10;
        int n = 0;
        byte[] typeBuf = new byte[0x10];

        while (pos + 0x10 <= s.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            s.ReadExactlyAt(pos, typeBuf);
            pos += 0x10;

            if (typeBuf.AsSpan().StartsWith("abdata"u8))
            {
                Bounds(pos, 4, s.Length);
                uint size = s.ReadUInt32LE(pos);
                pos += 4;
                Bounds(pos, size, s.Length);
                string entryName = Wave6Batch5Helper.Deduplicate($"{baseName}#{n++}.dat", used, nextSuffix);
                items.Add(CreateEntry(s, entryName, pos, size));
                pos = checked(pos + size);
            }
            else if (typeBuf.AsSpan().StartsWith("abimage10\0"u8) ||
                     typeBuf.AsSpan().StartsWith("absound10\0"u8))
            {
                Bounds(pos, 1, s.Length);
                int count = s.ReadUInt8(pos++);
                for (int i = 0; i < count; i++)
                {
                    c.CancellationToken.ThrowIfCancellationRequested();
                    if (pos + 0x10 > s.Length) break;
                    s.ReadExactlyAt(pos, typeBuf);
                    pos += 0x10;
                    int tagEnd = typeBuf.AsSpan().IndexOf((byte)0);
                    string tag = Encoding.ASCII.GetString(typeBuf, 0, tagEnd < 0 ? 0x10 : tagEnd);
                    string? rawName = null;

                    if (tag == "abimgdat15")
                    {
                        Bounds(pos, 6, s.Length);
                        int ver = s.ReadInt32LE(pos);
                        pos += 4;
                        int ulen = s.ReadUInt16LE(pos);
                        pos += 2;
                        if (ulen > 0)
                        {
                            int byteLen = checked(ulen * 2);
                            Bounds(pos, byteLen, s.Length);
                            rawName = Wide.GetString(Bytes(s, pos, byteLen, c.Limits.MaxMetadataBytes, c.CancellationToken));
                            pos += byteLen;
                        }
                        Bounds(pos, 2, s.Length);
                        int alen = s.ReadUInt16LE(pos);
                        pos += 2;
                        if (alen > 0)
                        {
                            Bounds(pos, alen, s.Length);
                            if (string.IsNullOrEmpty(rawName))
                                rawName = NameLenient(Bytes(s, pos, alen, c.Limits.MaxMetadataBytes, c.CancellationToken));
                            pos += alen;
                        }
                        pos = checked(pos + 1 + (ver == 2 ? 0x1D : 0x11));
                    }
                    else if (tag == "absnddat12")
                    {
                        Bounds(pos, 6, s.Length);
                        pos += 4; // version
                        int ulen = s.ReadUInt16LE(pos);
                        pos += 2;
                        if (ulen > 0)
                        {
                            int byteLen = checked(ulen * 2);
                            Bounds(pos, byteLen, s.Length);
                            rawName = Wide.GetString(Bytes(s, pos, byteLen, c.Limits.MaxMetadataBytes, c.CancellationToken));
                            pos += byteLen;
                        }
                        if (s.Length - pos <= 7) break;
                        pos += 7;
                    }
                    else
                    {
                        Bounds(pos, 2, s.Length);
                        int alen = s.ReadUInt16LE(pos);
                        pos += 2;
                        if (alen > 0)
                        {
                            Bounds(pos, alen, s.Length);
                            rawName = NameLenient(Bytes(s, pos, alen, c.Limits.MaxMetadataBytes, c.CancellationToken));
                            pos += alen;
                        }
                        if (tag != "abimgdat10" && tag != "absnddat10")
                        {
                            Bounds(pos, 2, s.Length);
                            int skip = s.ReadUInt16LE(pos);
                            pos = checked(pos + 2 + skip);
                            if (tag == "abimgdat13") pos = checked(pos + 0x0C);
                            else if (tag == "abimgdat14") pos = checked(pos + 0x4C);
                        }
                        Bounds(pos, 1, s.Length);
                        pos += 1;
                    }

                    Bounds(pos, 4, s.Length);
                    uint size = s.ReadUInt32LE(pos);
                    pos += 4;
                    if (size != 0 && pos + size <= s.Length)
                    {
                        string fallback = $"{baseName}#{n++}";
                        string entryName = string.IsNullOrWhiteSpace(rawName)
                            ? fallback
                            : Wave6Batch5Helper.SanitizeName(rawName, fallback);
                        if (!Path.HasExtension(entryName))
                        {
                            byte[] head = s.ReadBytesAt(pos, (int)Math.Min(16, size));
                            string ext = Wave6Batch5Helper.DetectExtWithId3(head);
                            if (ext != ".bin") entryName += ext;
                        }
                        entryName = Wave6Batch5Helper.Deduplicate(entryName, used, nextSuffix);
                        items.Add(CreateEntry(s, entryName, pos, size));
                    }
                    pos = checked(pos + size);
                }
            }
            else
            {
                long remain = s.Length - pos;
                if (remain <= 0) break;
                int tagEnd = typeBuf.AsSpan().IndexOf((byte)0);
                var slice = tagEnd < 0 ? typeBuf.AsSpan() : typeBuf.AsSpan(0, tagEnd);
                bool ascii = true;
                foreach (byte b in slice) { if (b is < 0x20 or > 0x7E) { ascii = false; break; } }
                string typeName = ascii && slice.Length > 0 ? Encoding.ASCII.GetString(slice).Trim() : "unknown";
                string entryName = Wave6Batch5Helper.Deduplicate(
                    Wave6Batch5Helper.SanitizeName($"{baseName}#{n++}#{typeName}", $"{baseName}#{n}.bin"), used, nextSuffix);
                items.Add(CreateEntry(s, entryName, pos, remain));
                break;
            }
        }
        return items;
    }

    internal static Item CreateEntry(IBinarySource s, string name, long off, long size)
    {
        if (size >= 12 && s.ReadUInt32LE(off) == 0xFF435031u)
        {
            long unpacked = s.ReadUInt32LE(off + 8);
            return new(name, off, size, unpacked, ctx =>
            {
                byte[] packed = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                return Wave6Batch5Helper.Unpack1Pc(packed, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
            });
        }
        return new(name, off, size);
    }
}

// 3. QLIE ABMP7 multi-frame image archive (ref ArcFormats/Qlie/ArcABMP.cs)
public sealed class QlieAbmp7ArchiveFormat()
    : ClassicArchive("archive.qlie.abmp7", "QLIE ABMP7", "QLIE", ".b")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x14 || l.MaxProbeBytes < 0x10 || !Magic(s, "ABMP"u8)) return false;
        if (s.ReadUInt16LE(4) != '7') return false;
        uint firstSize = s.ReadUInt32LE(0x0C);
        return firstSize > 0 && 0x10L + firstSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        string baseName = Wave6Batch5Helper.StemOrDefault(name, "abmp7");
        var items = new List<Item>();
        long offset = 0x0C;
        uint size = s.ReadUInt32LE(offset);
        offset += 4;
        Bounds(offset, size, s.Length);
        items.Add(QlieAbmpArchiveFormat.CreateEntry(s, $"{baseName}#0.dat", offset, size));
        offset = checked(offset + size);

        int n = 1;
        while (offset + 4 <= s.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            size = s.ReadUInt32LE(offset);
            if (size == 0) break;
            offset += 4;
            if (offset + size > s.Length) break;
            byte[] head = s.ReadBytesAt(offset, (int)Math.Min(16, size));
            string ext = Wave6Batch5Helper.DetectExtWithId3(head);
            items.Add(QlieAbmpArchiveFormat.CreateEntry(s, $"{baseName}#{n++}{ext}", offset, size));
            offset = checked(offset + size);
        }
        return items;
    }
}

// 4. Rit's HBM 16-bit BGR555 image decoder (ref ArcFormats/Rits/ImageHBM.cs)
public sealed class RitsHbmImageDecoder()
    : ClassicImage("image.rits.hbm", "Rit's HBM", "Rits", ".hbm")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x14 || l.MaxProbeBytes < 0x10) return false;
        if (s.ReadUInt32LE(0) != 0x004D4248u) return false; // "HBM\0"
        uint w = s.ReadUInt32LE(4), h = s.ReadUInt32LE(8);
        if (w == 0 || h == 0 || w > (uint)l.MaxImageDimension || h > (uint)l.MaxImageDimension) return false;
        bool compressed = (s.ReadUInt8(12) & 0x10) != 0;
        if (compressed)
        {
            if (s.Length < 0x16 || l.MaxProbeBytes < 0x16) return false;
            int cmf = s.ReadUInt8(0x14), flg = s.ReadUInt8(0x15);
            return (cmf & 0x0F) == 8 && ((cmf << 8) | flg) % 31 == 0;
        }
        long stride = (2L * w + 3L) & ~3L;
        return 0x10L + stride * h <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = Size(s.ReadUInt32LE(4), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(8), c.Limits.MaxImageDimension);
        byte flags = s.ReadUInt8(12);
        bool isCompressed = (flags & 0x10) != 0;
        bool isFlipped = (flags & 0x20) != 0;
        int rgbaSize = Pixels(w, h, c.Limits);
        int stride = checked((2 * w + 3) & ~3);
        int rawSize = Size(checked((long)stride * h), c.Limits.MaxDecodedImageBytes);

        byte[] raw;
        if (isCompressed)
        {
            byte[] packed = Bytes(s, 0x14, s.Length - 0x14, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            raw = Wave6Batch5Helper.ReadZlibExact(packed, 0, packed.Length, rawSize, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        }
        else
        {
            raw = Bytes(s, 0x10, rawSize, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        }

        byte[] rgba = new byte[rgbaSize];
        for (int r = 0; r < h; r++)
        {
            if ((r & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int y = isFlipped ? h - 1 - r : r;
            int srcRow = r * stride;
            int dstRow = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int v = U16(raw, srcRow + x * 2);
                int rv = (v >> 10) & 0x1F;
                int gv = (v >> 5) & 0x1F;
                int bv = v & 0x1F;
                int dp = dstRow + x * 4;
                rgba[dp] = (byte)((rv << 3) | (rv >> 2));
                rgba[dp + 1] = (byte)((gv << 3) | (gv >> 2));
                rgba[dp + 2] = (byte)((bv << 3) | (bv >> 2));
                rgba[dp + 3] = 255;
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

// 5. SAS5 SEC5 resource index archive (ref ArcFormats/Sas5/ArcSec5.cs)
public sealed class Sas5Sec5ArchiveFormat()
    : ClassicArchive("archive.sas5.sec5", "SAS5 SEC5", "SAS5", ".sec5")
{
    internal static void DecryptCodeSection(byte[] code)
    {
        byte key = 0;
        for (int i = 0; i < code.Length; i++)
        {
            int x = code[i] + 18;
            code[i] ^= key;
            key = unchecked((byte)(key + x));
        }
    }

    internal static Dictionary<string, (long Offset, long Size)> ReadSectionMap(IBinarySource s, CancellationToken ct)
    {
        var map = new Dictionary<string, (long Offset, long Size)>(StringComparer.Ordinal);
        long pos = 8;
        byte[] tag = new byte[4];
        while (pos + 8 <= s.Length)
        {
            ct.ThrowIfCancellationRequested();
            s.ReadExactlyAt(pos, tag);
            if (!Wave6Batch5Helper.IsAsciiTag(tag)) break;
            string secName = Encoding.ASCII.GetString(tag);
            if (secName == "ENDS") break;
            uint size = s.ReadUInt32LE(pos + 4);
            pos += 8;
            Bounds(pos, size, s.Length);
            map[secName] = (pos, size);
            pos = checked(pos + size);
        }
        return map;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 16 || !Magic(s, "SEC5"u8)) return false;
        byte[] tag = new byte[4];
        s.ReadExactlyAt(8, tag);
        if (!Wave6Batch5Helper.IsUpperTag(tag)) return false;
        if (tag.AsSpan().SequenceEqual("ENDS"u8)) return false;
        uint size = s.ReadUInt32LE(12);
        return 16L + size <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        var items = new List<Item>();
        long pos = 8;
        byte[] tag = new byte[4];
        while (pos + 8 <= s.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            s.ReadExactlyAt(pos, tag);
            Require(Wave6Batch5Helper.IsAsciiTag(tag), "Invalid SEC5 section tag.");
            string secName = Encoding.ASCII.GetString(tag);
            if (secName == "ENDS") break;
            uint size = s.ReadUInt32LE(pos + 4);
            pos += 8;
            Bounds(pos, size, s.Length);
            long capturedOff = pos, capturedSize = size;
            if (secName == "CODE")
            {
                items.Add(new(secName, capturedOff, capturedSize, capturedSize, ctx =>
                {
                    byte[] data = Bytes(s, capturedOff, capturedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    DecryptCodeSection(data);
                    return data;
                }));
            }
            else
            {
                items.Add(new(secName, capturedOff, capturedSize));
            }
            pos = checked(pos + size);
        }
        return items;
    }
}

// 6. SAS5 SEP5 patched resource index archive (ref ArcFormats/Sas5/ArcSec5.cs)
public sealed class Sas5Sep5ArchiveFormat()
    : ClassicFormat("archive.sas5.sep5", "SAS5 SEP5", "SAS5", ".sep5"), IArchiveFormat
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 16 || !Magic(s, "SEP5"u8)) return false;
        byte[] tag = new byte[4];
        s.ReadExactlyAt(8, tag);
        if (!Wave6Batch5Helper.IsUpperTag(tag)) return false;
        if (tag.AsSpan().SequenceEqual("ENDS"u8)) return false;
        uint size = s.ReadUInt32LE(12);
        return 16L + size <= s.Length;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        IBinarySource? sec5Source = null;
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid SEP5 signature or header.");

            var sections = new List<(string Name, long Offset, uint Size)>();
            string? oldfName = null;
            long pos = 8;
            byte[] tag = new byte[4];
            while (pos + 8 <= source.Length)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                source.ReadExactlyAt(pos, tag);
                Require(Wave6Batch5Helper.IsAsciiTag(tag), "Invalid SEP5 section tag.");
                string secName = Encoding.ASCII.GetString(tag);
                if (secName == "ENDS") break;
                uint size = source.ReadUInt32LE(pos + 4);
                pos += 8;
                Bounds(pos, size, source.Length);
                if (secName == "OLDF")
                {
                    Require(size > 0x18, "Truncated SEP5 OLDF section.");
                    byte[] rawOld = Bytes(source, pos + 0x18, size - 0x18, context.Limits.MaxMetadataBytes, context.CancellationToken);
                    int nul = rawOld.AsSpan().IndexOf((byte)0);
                    string rawText = Encoding.ASCII.GetString(rawOld, 0, nul < 0 ? rawOld.Length : nul);
                    oldfName = Path.GetFileName(rawText.Replace('\\', '/'));
                }
                else
                {
                    sections.Add((secName, pos, size));
                }
                pos = checked(pos + size);
            }

            if (string.IsNullOrWhiteSpace(oldfName))
                throw new InvalidDataException("SEP5 archive is missing OLDF base reference.");
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"SEP5 requires companion base index '{oldfName}'.");

            var opened = await context.CompanionResolver.TryOpenCompanionAsync(oldfName, context).ConfigureAwait(false);
            if (!opened.IsSuccess)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing SEP5 companion '{oldfName}'.");
            sec5Source = opened.Value;
            Require(Magic(sec5Source, "SEC5"u8), "Invalid companion SEC5 signature.");
            var sec5Map = Sas5Sec5ArchiveFormat.ReadSectionMap(sec5Source, context.CancellationToken);

            var items = new List<Wave6Batch5Helper.SessionItem>(sections.Count);
            foreach (var (secName, off, size) in sections)
            {
                Require(size >= 1, "Empty SEP5 patch section.");
                Require(sec5Map.TryGetValue(secName, out var baseEntry), $"SEP5 section '{secName}' missing from base SEC5.");
                byte ptype = source.ReadUInt8(off);
                long patchOff = off + 1;
                long patchSize = size - 1;
                long unpackedSize;
                switch (ptype)
                {
                    case 0:
                        Require(size == 1, "Invalid SEP5 unchanged section size.");
                        unpackedSize = baseEntry.Size;
                        break;
                    case 1:
                        unpackedSize = patchSize;
                        break;
                    case 2:
                        Require(patchSize >= 0x1D, "Truncated SEP5 delta patch header.");
                        if (secName == "CODE")
                        {
                            byte[] tmp = Bytes(source, patchOff, 0x1D, 0x1D, context.CancellationToken);
                            Sas5Sec5ArchiveFormat.DecryptCodeSection(tmp);
                            unpackedSize = U32(tmp, 0x19);
                        }
                        else
                        {
                            unpackedSize = source.ReadUInt32LE(patchOff + 0x19);
                        }
                        break;
                    default:
                        throw new InvalidDataException($"Unsupported SEP5 patch type {ptype}.");
                }

                string capturedName = secName;
                byte capturedType = ptype;
                long capturedPatchOff = patchOff, capturedPatchSize = patchSize, capturedUnpacked = unpackedSize;
                long capturedBaseOff = baseEntry.Offset, capturedBaseSize = baseEntry.Size;
                var localSec5 = sec5Source;
                items.Add(new(capturedName, capturedPatchOff, capturedPatchSize, capturedUnpacked, ctx =>
                {
                    byte[] result = OpenPatchedSection(
                        source, localSec5, capturedName, capturedType,
                        capturedBaseOff, capturedBaseSize,
                        capturedPatchOff, capturedPatchSize, capturedUnpacked, ctx);
                    return new MemoryBinarySource(result);
                }));
            }

            Require(items.Count > 0, "Empty SEP5 archive.");
            return Result<IArchiveSession>.Ok(new Wave6Batch5Helper.CustomSession(this, virtualName, source, items, sec5Source));
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            if (sec5Source is not null)
                await sec5Source.DisposeAsync().ConfigureAwait(false);
            return Failure<IArchiveSession>(e, virtualName);
        }
    }

    private static byte[] OpenPatchedSection(
        IBinarySource sep5, IBinarySource sec5, string secName, byte ptype,
        long baseOff, long baseSize, long patchOff, long patchSize, long unpackedSize, OperationContext ctx)
    {
        byte[] src = Bytes(sec5, baseOff, baseSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
        if (secName == "CODE") Sas5Sec5ArchiveFormat.DecryptCodeSection(src);
        if (ptype == 0) return src;

        byte[] patch = Bytes(sep5, patchOff, patchSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
        if (secName == "CODE") Sas5Sec5ArchiveFormat.DecryptCodeSection(patch);
        if (ptype == 1) return patch;

        Require(patch.Length >= 0x1D, "Truncated SEP5 delta patch.");
        byte flags = patch[0];
        uint[] psizes = [U32(patch, 1), U32(patch, 5), U32(patch, 9)];
        uint[] usizes = [U32(patch, 13), U32(patch, 17), U32(patch, 21)];
        byte[][] bufs = new byte[3][];
        int p = 0x1D;
        for (int i = 0; i < 3; i++)
        {
            Bounds(p, psizes[i], patch.Length);
            byte[] packed = new byte[psizes[i]];
            Buffer.BlockCopy(patch, p, packed, 0, packed.Length);
            p += packed.Length;
            bufs[i] = (flags & (1 << i)) != 0
                ? Wave6Batch5Helper.UnpackIarLz(packed, Size(usizes[i], ctx.Limits.MaxMemoryCacheBytes), ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken)
                : packed;
        }

        byte[] output = new byte[Size(unpackedSize, ctx.Limits.MaxMemoryCacheBytes)];
        ApplyPatch(src, output, bufs[0], bufs[1], bufs[2]);
        return output;
    }

    private static void ApplyPatch(byte[] original, byte[] output, byte[] control, byte[] basic, byte[] append)
    {
        int origIdx = 0, outIdx = 0, basicIdx = 0, appendIdx = 0;
        int count = control.Length / 12;
        for (int i = 0; i < count; i++)
        {
            int cp = i * 12;
            int baseLen = I32(control, cp);
            int tailLen = I32(control, cp + 4);
            int skipOff = I32(control, cp + 8);
            Require(baseLen >= 0 && tailLen >= 0, "Invalid SEP5 patch control record.");
            Bounds(basicIdx, baseLen, basic.Length);
            Bounds(origIdx, baseLen, original.Length);
            Bounds(appendIdx, tailLen, append.Length);
            Bounds(outIdx, checked(baseLen + tailLen), output.Length);
            for (int j = 0; j < baseLen; j++)
                output[outIdx + j] = unchecked((byte)(basic[basicIdx + j] + original[origIdx + j]));
            Buffer.BlockCopy(append, appendIdx, output, outIdx + baseLen, tailLen);
            basicIdx += baseLen;
            appendIdx += tailLen;
            origIdx = checked(origIdx + baseLen + skipOff);
            outIdx += baseLen + tailLen;
        }
    }
}

// 7. ShiinaRio WARC 1.0 archive (ref ArcFormats/ShiinaRio/ArcWARC1.0.cs)
public sealed class ShiinaRioWar0ArchiveFormat()
    : ClassicArchive("archive.shiinario.war10", "ShiinaRio WARC 1.0", "ShiinaRio", ".war", ".warc")
{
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

// 8. Softpal VAFS archive with ADPCM audio decoding (ref ArcFormats/Softpal/ArcVAFS.cs)
public sealed class SoftpalVafsArchiveFormat()
    : ClassicArchive("archive.softpal.vafs", "Softpal VAFS", "Softpal", ".052", ".054", ".055", ".056", ".058")
{
    private const string WaveTable1DeltaZlibB64 =
        "eNqlWdmS4zgM02H5kPP/v+sRb1JWMrO1jrurq18oUgAIMin/76fWusFnvG3bttbG29oOn/Ec8BnPeZzwXOcFT7/6eO67p//25FLh" +
        "QyHhGcHG3wXDNzjBOMI+fu/b3o5xgKMd+7ljeD7AOEG/KHzvn38Ny1FrziVXfuE/8IPha20/8h9HOMcBRuzz7Nc5gl//mD9ljIUu" +
        "9Blvpf/Cr61ALSA65N/gCI3Sp/hafkj/4PJj/jf8/A4OMXLKHD1z9ILJQ/r44gnC/Y8LwPrDCfT+sf4XIqDzBfTPr/hQ5CTRIXiq" +
        "CaOP8HgAugEuAKIBToDhtf54/8eu+OP8Oxfge/wiwZOGl+pD+Ez1VywSIKH4FbMfsTcOj/lj/Q+8f4h+3b/vf0TDyPIXFR+iS/hc" +
        "pf6IP86/ISMIAO7+gQHXeEf+HRjQmX/f8ufck8u/AAlSkQuA6mdOHw5AJ2gV0C/4pwugAyACjP8Sfh2fkn8wOBVA8TcSF/wjJctW" +
        "VH8IgAo/pt+Ivh/+/oH/P/MfARMEThQ4Ufmx/lh9h38KT+wn+DP/Y/1Zfw7mP6R/Yfi+DE/RM0MAz2AACPwn/all0/yJ/3P9OX/H" +
        "/3tA8F7pH188Vj/QTwRI9U+kWPjHAtS4ApQ+h3fwPwH9xL9V/pT+iPtA2lIAgB9XQPhP4QuHh/JT/hyd+c/37/Rf8ddX+CtPhgNw" +
        "7snR3/S3igAx/bgb1cYdSeovFwAEPKUA19n5/kf4+119Cq4IsAPgryIHKFwAkT9uiMo/J/+qP0TAfvbv+oew5wvIT0Hs6wlK9vnD" +
        "EQB6hfrfxg/xLxwAGzDV3/N/oX+ZYyfif0IEkACMcxTkPzKQ9c/w11SARX+o/wv/OX3kv5R/0f+zpj/dP11AJQDi4/S/tIr4aySB" +
        "+BytTfUfEnxJ/jcycJk/Qv+lv77+HF3lb+Kf4Z8qIPQD/BH8vt1/1h/Dv5Nfi16k/2v48WH+jfsnBLj+5/Xf+v8rfy3+KEB5suJf" +
        "BFj4T8WXAsDr+CcNAOkn/o/pfx399Pz/LOD/SP1T1gasDQgVoKIGB/1j/d08/cL975fgHwi41v+cHPhEAZ3/MgNYnP5h+zf7hQeg" +
        "/nc06/8ogOg+WIBW/S/bHcT+E/0n5F9JAioXYKtkv5n/Wv+3//f4m/Qv5E/8n/hX3P2r/yb4V59/a9L/28H6b/2/U3zof1P8BwI+" +
        "rAHMvyz4R/lx+K8gQpv3X3T/s/8H/RsfagAXH+Be3H9+cnIEXOiP3EApev1bLdP8taw/HID7j/d/n1/4S47+bIBr9vmb/sn81eb6" +
        "m/6Q/Jwkv+dK/6H85DyAf+L/hADkv+X+ObrqH89fVdq/zD/m/3T++O7/s1wCq9+Tvf6WrP1PBVDtBzowDF9J/rbDBOB4448uIMw/" +
        "gDy7flG/UP4iBlD0z/FPBFDnn9D/D/Mfyv9l/o6ADD7yvyWx/o0hDPp/sfmD7I82wIj/HfV3jGCXCEA3/E33n6j2w3ZgBUpy6bP5" +
        "S97/kf8R/YP8Yf4g9IP/BvH3Bvw61X+h+435A/yeQhic/RfU3vFfDag2ACJAffkPGz/Mf582/92r7hf1VwcQ6T/o/6vN3zj+103K" +
        "T/uPxvafCHDM/uvb/JPFAyH+Jvsh+kPLDzhE7H91U/3b6QRc/d3wN5of2M+zv/2/kz9iX0muAbD+6vxHA9BWbP6g9u/tL/d/bH+7" +
        "tB+YgFf6x+FTvH9r/97/qf1G98vsl/Yn80/c/4zsSf+0/yzmn8wkMP1d9V/n/3X+BfXj+V/8n9NfGD9s/lb8xf47Qj4qPs7/qPqk" +
        "4vcfuoFA/Ln5/zV/hvu3/csd4w/6cWDCQEEZCAOQKJDNfwqArW4hf6k/3r/iH/ovrv+W/ifHEUz6b7H+w/NXybyA0PULI4D8P/Zf" +
        "6sCx//L8afib8E+1t/kvZeu/HD4b/53+M//IgIv/EwOw3L+u/GdOKfj/lwEoasD8/s+2sdx/Wov6g/qP78X4l/4f+JeecIDs/L8b" +
        "QOL+h82/bgD9/K/yN/tPm39d/qj+YgAYAl/8l+hfcekT/2T+xfmH5Cf2f5wAv+GPQj/ZK9BsQBR+jD9ZQIf5nw3A4f33cZn+2/xx" +
        "r+if3PSbvPwx+kx+cg3zj9Pf3c3/un89dP4g//32/2q+dP+D/MP2i6un5Py/6g/5b2o/JL/B/8n8yfO3q/9q/ib/Sf2vTAD08w/h" +
        "j/Rfv44w/ZP6+/kbnn74/cvn1X68/2QQyv6D3afePh9ALqD5/YfWf9r/uP3DlD+57zj/x/6D1Rf7b/s/Kn+19Zf6PwLga//ST9n/" +
        "TfprJ1D/P43fWScQQV957X/E/8j+J+w/uP+J/t5L/zHv35J+/8LVj/uPcQWw/QX7V8V+7TqA+v0P+o91/xH94fvX7beuv8SCuvmn" +
        "mPxUtr9u/+v7/7FP33+MAkD5+0Q+9r8ph/13rH+m4dsaoMxfrP8igNKAT9u/2vzbGYCx+yd1njb/Zbf/Fv0D87ll3P/xAI4K1Ih/" +
        "1H9p/6X9n+034a//Zf8g3EslefmN/AcV9P7ztX/cv/Nv4b/ztAJjBQj6m6rb/yj9ef8a/K/7/oEXIOI/sf+99w9wAU78pf2H/i/z" +
        "t6N/8fjT/kv9jy5g1/lf91+W/2e9fnjs+58c/I/uP0z/aQFiBtD4L/sf3T9q/1nuH4L8OP01/4fTZw4F2MwAz/5jtwV06L+CvzB/" +
        "jmwfW7+x/1T+EfxTKX7/W70A+Plf9h/ef5v/kO+fsP3efwAN9MHV";

    private static readonly sbyte[] WaveTable2Units =
    [
        -17,-14,-12,-10,-8,-7,-5,-4,-3,-2,-2,-1,-1,0,0,0,1,1,1,1,1,1,1,2,2,2,2,2,3,3,3,3,
        4,4,4,5,5,6,6,7,7,8,8,9,9,10,10,11,12,12,13,14,14,15,16,17,17,18,19,20,21,22,23,24,
        25,26,27,28,29,30,31,32,33,34,35,36,38,39,40,41,43,44,45,47,48,49,51,52,54,55,57,58,60,61,63,63,
        63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63
    ];

    private static readonly Lazy<short[]> WaveTable1 = new(LoadWaveTable1);
    private static readonly Lazy<short[]> WaveTable2 = new(LoadWaveTable2);

    private static short[] LoadWaveTable1()
    {
        byte[] comp = Convert.FromBase64String(WaveTable1DeltaZlibB64);
        byte[] delta = Wave6Batch5Helper.ReadZlibExact(comp, 0, comp.Length, 64 * 128, 64 * 128, CancellationToken.None);
        short[] table = new short[64 * 256];
        for (int r = 0; r < 64; r++)
        {
            for (int c = 0; c < 128; c++)
            {
                int left = c > 0 ? table[r * 256 + c - 1] : 0;
                int up = r > 0 ? table[(r - 1) * 256 + c] : 0;
                int ul = (r > 0 && c > 0) ? table[(r - 1) * 256 + c - 1] : 0;
                short val = (short)((sbyte)delta[r * 128 + c] + left + up - ul);
                table[r * 256 + c] = val;
                table[r * 256 + 128 + c] = (short)-val;
            }
        }
        return table;
    }

    private static short[] LoadWaveTable2()
    {
        short[] table = new short[256];
        for (int i = 0; i < 128; i++)
        {
            short v = (short)(WaveTable2Units[i] * 256);
            table[i] = v;
            table[128 + i] = v;
        }
        return table;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x18 || l.MaxProbeBytes < 0x14 || !Magic(s, "VAFSH"u8)) return false;
        uint dataOff = s.ReadUInt32LE(0x10);
        if (dataOff == 0)
            return string.Equals(Path.GetFileNameWithoutExtension(name), "TP", StringComparison.OrdinalIgnoreCase) && s.Length >= 0x28;
        if (dataOff < 0x14 || dataOff >= s.Length) return false;
        long count = (dataOff - 0x10L) / 4L;
        return count > 0 && count <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        string baseName = Wave6Batch5Helper.StemOrDefault(name, "vafs").ToUpperInvariant();
        uint dataOff = s.ReadUInt32LE(0x10);
        if (dataOff == 0 && baseName == "TP")
        {
            string ext = Path.GetExtension(name).TrimStart('.');
            bool isV055 = int.TryParse(ext, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ver) && ver >= 54;
            return isV055 ? IndexTp055(s, c) : IndexTp(s, c);
        }

        Require(dataOff >= 0x14 && dataOff < s.Length, "Invalid VAFS data offset.");
        int count = Size((dataOff - 0x10L) / 4L, c.Limits.MaxEntryCount);
        bool isBgm = baseName == "BGM";
        bool isPic = baseName == "PIC";
        var items = new List<Item>(count);
        long indexOff = 0x10;
        long nextOff = dataOff;

        for (int i = 0; nextOff != s.Length && i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            indexOff += 4;
            long off = nextOff;
            nextOff = indexOff == dataOff ? s.Length : s.ReadUInt32LE(indexOff);
            if (nextOff == uint.MaxValue || nextOff < off) break;
            if (nextOff == 0) nextOff = s.Length;
            long size = nextOff - off;
            if (size < 4) continue;
            Bounds(off, size, s.Length);

            string entryName = $"{baseName}#{i:D5}";
            if (isBgm)
            {
                entryName += ".wav";
                if (Magic(s, "RIFF"u8, off))
                {
                    items.Add(new(entryName, off, size));
                }
                else
                {
                    long capturedOff = off, capturedSize = size;
                    items.Add(new(entryName, capturedOff, capturedSize, null,
                        ctx => DecodeBgmAdpcm(s, capturedOff, capturedSize, ctx)));
                }
            }
            else if (isPic)
            {
                items.Add(new($"{entryName}.pic", off, size));
            }
            else
            {
                byte[] head = s.ReadBytesAt(off, (int)Math.Min(16, size));
                uint sig = head.Length >= 4 ? U32(head, 0) : 0;
                uint s16 = sig & 0xFFFF;
                string ext = s16 is 1 or 3 or 4 ? ".pic"
                    : size > 0x200 && (size >> 9) == (sig >> 9) ? ".wav"
                    : Wave6Batch5Helper.DetectExtWithId3(head);
                items.Add(new($"{entryName}{ext}", off, size));
            }
        }
        return items;
    }

    private static List<Item> IndexTp(IBinarySource s, OperationContext c)
    {
        long idx = 0x20;
        uint dataOff = 0;
        while (idx + 8 <= s.Length && idx < 0xA010)
        {
            dataOff = s.ReadUInt32LE(idx);
            if (dataOff != 0) break;
            idx += 0x10;
        }
        Require(dataOff > 0 && dataOff < s.Length, "Invalid VAFS TP index.");
        var items = new List<Item>();
        while (idx + 8 <= dataOff && idx < dataOff)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            uint off = s.ReadUInt32LE(idx);
            if (off != 0)
            {
                long size = checked(0x402L * s.ReadUInt32LE(idx + 4));
                Bounds(off, size, s.Length);
                long capturedOff = off, capturedSize = size;
                items.Add(new($"TP#{idx / 0x10 - 1:D5}.wav", capturedOff, capturedSize,
                    checked(ClassicWavHelper.PcmHeaderSize + (capturedSize / 0x402L) * 0x800L),
                    ctx => DecodeTpAdpcm(s, capturedOff, capturedSize, ctx)));
            }
            idx += 0x10;
        }
        return items;
    }

    private static List<Item> IndexTp055(IBinarySource s, OperationContext c)
    {
        long idx = 0x20;
        uint dataOff = 0;
        while (idx + 8 <= s.Length && idx < 0xA010)
        {
            dataOff = s.ReadUInt32LE(idx);
            if (dataOff != 0) break;
            idx += 0x10;
        }
        Require(dataOff > 0 && dataOff < s.Length, "Invalid VAFS TP055 index.");
        var rawEntries = new List<(string Name, long Offset, int Chunks)>();
        while (idx + 8 <= dataOff && idx < dataOff)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            uint off = s.ReadUInt32LE(idx);
            if (off != 0)
            {
                Require(off < s.Length, "VAFS TP055 offset out of range.");
                int chunks = s.ReadInt32LE(idx + 4);
                Require(chunks >= 0, "Invalid VAFS TP055 chunk count.");
                rawEntries.Add(($"TP#{idx / 0x10 - 1:D6}.wav", off, chunks));
            }
            idx += 0x10;
        }
        var items = new List<Item>(rawEntries.Count);
        for (int i = 0; i < rawEntries.Count; i++)
        {
            var e = rawEntries[i];
            long next = i + 1 < rawEntries.Count ? rawEntries[i + 1].Offset : s.Length;
            Require(next >= e.Offset, "Non-monotonic VAFS TP055 offsets.");
            long size = next - e.Offset;
            long pcmSize = checked((long)e.Chunks * 0x800L);
            long capturedOff = e.Offset, capturedSize = size;
            int capturedChunks = e.Chunks;
            items.Add(new(e.Name, capturedOff, capturedSize, checked(ClassicWavHelper.PcmHeaderSize + pcmSize),
                ctx => DecodeTp055Adpcm(s, capturedOff, capturedSize, capturedChunks, ctx)));
        }
        return items;
    }

    private static byte[] DecodeBgmAdpcm(IBinarySource s, long off, long size, OperationContext ctx)
    {
        Bounds(off, 4, s.Length);
        int encodedSize = s.ReadInt32LE(off);
        Require(encodedSize >= 0, "Invalid VAFS BGM size.");
        int chunks = encodedSize >> 9;
        int pcmSize = Size(checked((long)chunks * 0x400L), ctx.Limits.MaxMemoryCacheBytes - ClassicWavHelper.PcmHeaderSize);
        long needed = checked(4L + (long)chunks * 0x204L);
        Require(needed <= size, "Truncated VAFS BGM ADPCM payload.");
        byte[] wav = new byte[ClassicWavHelper.PcmHeaderSize + pcmSize];
        ClassicWavHelper.WritePcm16WavHeader(wav, 22050, 2, pcmSize);
        byte[] buf = new byte[0x204];
        short[] wt1 = WaveTable1.Value;
        short[] wt2 = WaveTable2.Value;
        long pos = off + 4;
        int dstBase = ClassicWavHelper.PcmHeaderSize;
        for (int ch = 0; ch < chunks; ch++)
        {
            if ((ch & 63) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
            s.ReadExactlyAt(pos, buf);
            pos += 0x204;
            int src = 0;
            for (int c = 0; c < 2; c++)
            {
                int addend = buf[src++] << 8;
                int pcm = (short)U16(buf, src);
                src += 2;
                int dst = dstBase + ch * 0x400 + c * 2;
                BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(dst, 2), (short)pcm);
                for (int i = 0; i < 255; i++)
                {
                    byte v = buf[src++];
                    pcm += wt1[v + addend];
                    pcm = Math.Clamp(pcm, -32767, 32767);
                    dst += 4;
                    BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(dst, 2), (short)pcm);
                    addend = Math.Clamp(addend + wt2[v], 0, 16128);
                }
            }
        }
        return wav;
    }

    private static byte[] DecodeTpAdpcm(IBinarySource s, long off, long size, OperationContext ctx)
    {
        int chunks = Size(size / 0x402L, int.MaxValue);
        int pcmSize = Size(checked((long)chunks * 0x800L), ctx.Limits.MaxMemoryCacheBytes - ClassicWavHelper.PcmHeaderSize);
        byte[] wav = new byte[ClassicWavHelper.PcmHeaderSize + pcmSize];
        ClassicWavHelper.WritePcm16WavHeader(wav, 22050, 1, pcmSize);
        byte[] buf = new byte[0x402];
        short[] wt1 = WaveTable1.Value;
        short[] wt2 = WaveTable2.Value;
        long pos = off;
        int dst = ClassicWavHelper.PcmHeaderSize;
        for (int ch = 0; ch < chunks; ch++)
        {
            if ((ch & 63) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
            s.ReadExactlyAt(pos, buf);
            pos += 0x402;
            int addend = buf[0] << 8;
            int pcm = (short)U16(buf, 1);
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(dst, 2), (short)pcm);
            dst += 2;
            for (int src = 3; src < buf.Length; src++)
            {
                byte v = buf[src];
                pcm = Math.Clamp(pcm + wt1[v + addend], -32767, 32767);
                BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(dst, 2), (short)pcm);
                dst += 2;
                addend = Math.Clamp(addend + wt2[v], 0, 16128);
            }
        }
        return wav;
    }

    private static byte[] DecodeTp055Adpcm(IBinarySource s, long off, long size, int chunks, OperationContext ctx)
    {
        int pcmSize = Size(checked((long)chunks * 0x800L), ctx.Limits.MaxMemoryCacheBytes - ClassicWavHelper.PcmHeaderSize);
        byte[] wav = new byte[ClassicWavHelper.PcmHeaderSize + pcmSize];
        ClassicWavHelper.WritePcm16WavHeader(wav, 22050, 1, pcmSize);
        byte[] buf = new byte[0x402];
        int[] mix = new int[0x400];
        short[] wt1 = WaveTable1.Value;
        short[] wt2 = WaveTable2.Value;
        long pos = off;
        long end = checked(off + size);
        int dst = ClassicWavHelper.PcmHeaderSize;
        for (int i = 0; i < chunks; i++)
        {
            if ((i & 63) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
            Require(pos < end, "Truncated VAFS TP055 chunk.");
            int ctl = s.ReadUInt8(pos++) & 0x3F;
            Array.Clear(mix);
            for (; ctl != 0; ctl >>= 1)
            {
                if ((ctl & 1) == 0) continue;
                Require(pos + 0x402 <= end, "Truncated VAFS TP055 voice layer.");
                s.ReadExactlyAt(pos, buf);
                pos += 0x402;
                int addend = buf[0] << 8;
                int pcm = (short)U16(buf, 1);
                mix[0] += pcm;
                for (int src = 3, j = 1; src < buf.Length; src++, j++)
                {
                    byte v = buf[src];
                    pcm += wt1[v + addend];
                    mix[j] += (short)pcm;
                    addend = Math.Clamp(addend + wt2[v], 0, 16128);
                }
            }
            for (int j = 0; j < mix.Length; j++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(dst, 2), (short)Math.Clamp(mix[j], -32767, 32767));
                dst += 2;
            }
        }
        return wav;
    }
}

// 9. Unity BIN/IDX AES-CBC archive (ref ArcFormats/Unity/ArcBIN.cs, Wave6Schemes "BIN/IDX")
public sealed class UnityBinIdxArchiveFormat()
    : ClassicFormat("archive.unity.binidx", "Unity BIN/IDX", "Unity", ".bin"), IArchiveFormat
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        Extension(name) && s.Length >= 16 && l.MaxProbeBytes >= 16 && !Wave6Batch5Helper.IsAllZeroOrStandard(s, l);

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid Unity BIN container.");
            string idxFile = Path.GetFileName(Path.ChangeExtension(virtualName, ".idx"));
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Unity BIN requires companion index '{idxFile}'.");

            var openedIdx = await context.CompanionResolver.TryOpenCompanionAsync(idxFile, context).ConfigureAwait(false);
            if (!openedIdx.IsSuccess)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing Unity IDX companion '{idxFile}'.");

            byte[] idxBytes;
            using (var idxSource = openedIdx.Value)
                idxBytes = Bytes(idxSource, 0, idxSource.Length, context.Limits.MaxIndexBytes, context.CancellationToken);

            var candidates = LoadCandidateKeys(context);
            if (candidates.Count == 0)
                throw Protected(true, "unity_bin_key", "unity_bin_iv");

            foreach (var (key, iv) in candidates)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (key.Length is not (16 or 24 or 32) || iv.Length != 16) continue;
                var items = TryParseIndex(source, idxBytes, key, iv, context);
                if (items is not null && items.Count > 0)
                    return Result<IArchiveSession>.Ok(new Wave6Batch5Helper.CustomSession(this, virtualName, source, items));
            }
            throw Protected(false, "unity_bin_key", "unity_bin_iv");
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException or CryptographicException)
        {
            return Failure<IArchiveSession>(e, virtualName);
        }
    }

    private List<(byte[] Key, byte[] IV)> LoadCandidateKeys(OperationContext context)
    {
        var list = new List<(byte[] Key, byte[] IV)>();
        string? customKey = Key(context, "unity_bin_key");
        string? customIv = Key(context, "unity_bin_iv");
        if (!string.IsNullOrWhiteSpace(customKey) && !string.IsNullOrWhiteSpace(customIv))
        {
            list.Add((ParseKeyMaterial(customKey), ParseKeyMaterial(customIv)));
        }
        foreach (var obj in Wave6Schemes.GetObjectValues("BIN/IDX", "KnownKeys"))
        {
            if (obj.ValueKind == JsonValueKind.Object &&
                obj.TryGetProperty("Key", out var kEl) &&
                obj.TryGetProperty("IV", out var ivEl))
            {
                byte[]? k = Wave6Schemes.DecodeBase64(kEl);
                byte[]? iv = Wave6Schemes.DecodeBase64(ivEl);
                if (k is not null && iv is not null)
                    list.Add((k, iv));
            }
        }
        return list;
    }

    private static byte[] ParseKeyMaterial(string text)
    {
        string trimmed = text.Trim();
        string hex = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? trimmed[2..] : trimmed;
        if (hex.Length is 32 or 48 or 64 && hex.All(Uri.IsHexDigit))
            return Convert.FromHexString(hex);
        byte[] utf8 = Encoding.UTF8.GetBytes(trimmed);
        if (utf8.Length is 16 or 24 or 32)
            return utf8;
        return Convert.FromBase64String(trimmed);
    }

    private static List<Wave6Batch5Helper.SessionItem>? TryParseIndex(
        IBinarySource source, byte[] idxBytes, byte[] key, byte[] iv, OperationContext context)
    {
        try
        {
            using var aes = Aes.Create();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            aes.Key = key;
            aes.IV = iv;

            var items = new List<Wave6Batch5Helper.SessionItem>();
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var nextSuffix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int pos = 0;

            while (pos < idxBytes.Length)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (pos + 4 > idxBytes.Length) return null;
                int recLen = I32(idxBytes, pos);
                pos += 4;
                if (recLen <= 0 || recLen > idxBytes.Length - pos) return null;

                byte[] plain;
                using (var decryptor = aes.CreateDecryptor())
                    plain = decryptor.TransformFinalBlock(idxBytes, pos, recLen);
                pos += recLen;

                var map = ReadFixMap(plain);
                if (map is null ||
                    !map.TryGetValue("fileName", out var nameObj) || nameObj is not string rawName ||
                    !map.TryGetValue("index", out var offObj) ||
                    !map.TryGetValue("size", out var sizeObj))
                    return null;

                long entryOff = ConvertToLong(offObj);
                long entrySize = ConvertToLong(sizeObj);
                if (entryOff < 0 || entrySize < 0 || entryOff > source.Length || entrySize > source.Length - entryOff)
                    return null;

                string safeName = Wave6Batch5Helper.Deduplicate(
                    Wave6Batch5Helper.SanitizeName(rawName, $"entry_{items.Count}"), used, nextSuffix);
                Size(items.Count + 1L, context.Limits.MaxEntryCount);

                byte[] capturedKey = key, capturedIv = iv;
                long capturedOff = entryOff, capturedSize = entrySize;
                items.Add(new(safeName, capturedOff, capturedSize, capturedSize, ctx =>
                {
                    byte[] enc = Bytes(source, capturedOff, capturedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    using var entryAes = Aes.Create();
                    entryAes.Mode = CipherMode.CBC;
                    entryAes.Padding = PaddingMode.PKCS7;
                    entryAes.Key = capturedKey;
                    entryAes.IV = capturedIv;
                    using var dec = entryAes.CreateDecryptor();
                    return new MemoryBinarySource(dec.TransformFinalBlock(enc, 0, enc.Length));
                }));
            }
            return items;
        }
        catch (Exception e) when (BadInput(e) || e is CryptographicException)
        {
            return null;
        }
    }

    private static long ConvertToLong(object? v) => v switch
    {
        int i => i,
        sbyte sb => sb,
        short s => s,
        long l => l,
        _ => throw new FormatException("Invalid BIN/IDX integer field.")
    };

    private static Dictionary<string, object?>? ReadFixMap(byte[] data)
    {
        int pos = 0;
        if (pos >= data.Length) return null;
        int header = data[pos++];
        if (header is < 0x80 or > 0x8F) return null;
        int fieldCount = header & 0x0F;
        var map = new Dictionary<string, object?>(fieldCount, StringComparer.Ordinal);
        for (int i = 0; i < fieldCount; i++)
        {
            if (pos >= data.Length) return null;
            int ktag = data[pos++];
            if (ktag is < 0xA0 or > 0xBF) return null;
            int klen = ktag & 0x1F;
            if (pos + klen > data.Length) return null;
            string fieldKey = Encoding.UTF8.GetString(data, pos, klen);
            pos += klen;
            map[fieldKey] = ReadField(data, ref pos);
        }
        return map;
    }

    private static object? ReadField(byte[] data, ref int pos)
    {
        if (pos >= data.Length) throw new FormatException("Truncated BIN/IDX field.");
        int tag = data[pos++];
        if (tag < 0x80) return tag;
        if (tag is >= 0xA0 and < 0xC0)
        {
            int len = tag & 0x1F;
            Bounds(pos, len, data.Length);
            string s = Encoding.UTF8.GetString(data, pos, len);
            pos += len;
            return s;
        }
        switch (tag)
        {
            case 0xD0:
                Bounds(pos, 1, data.Length);
                return (sbyte)data[pos++];
            case 0xD1:
                Bounds(pos, 2, data.Length);
                short s16 = BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(pos, 2));
                pos += 2;
                return s16;
            case 0xD2:
                Bounds(pos, 4, data.Length);
                int s32 = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(pos, 4));
                pos += 4;
                return s32;
            case 0xDA:
                Bounds(pos, 2, data.Length);
                int len16 = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos, 2));
                pos += 2;
                Bounds(pos, len16, data.Length);
                string str = Encoding.UTF8.GetString(data, pos, len16);
                pos += len16;
                return str;
            default:
                throw new FormatException($"Unsupported BIN/IDX field tag 0x{tag:X2}.");
        }
    }
}

// 10. Unity DSM encrypted script container (ref ArcFormats/Unity/ArcDSM.cs)
public sealed class UnityDsmArchiveFormat()
    : ClassicArchive("archive.unity.dsm", "Unity DSM", "Unity", ".dsm")
{
    private const string DefaultPassword = "pass";
    private static readonly byte[] DefaultSalt = Encoding.UTF8.GetBytes("saltは必ず8バイト以上");

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!string.Equals(Path.GetFileName(name), "data.dsm", StringComparison.OrdinalIgnoreCase))
            return false;
        if (s.Length < 7 || l.MaxProbeBytes < 7) return false;
        int take = (int)Math.Min(s.Length, Math.Min(l.MaxProbeBytes, 64));
        byte[] head = new byte[take];
        s.ReadExactlyAt(0, head);
        if (head[0] != 0xEF || head[1] != 0xBB || head[2] != 0xBF) return false;
        for (int i = 3; i < head.Length; i++)
        {
            byte b = head[i];
            if (b is not ((>= (byte)'A' and <= (byte)'Z') or (>= (byte)'a' and <= (byte)'z') or
                          (>= (byte)'0' and <= (byte)'9') or (byte)'+' or (byte)'/' or (byte)'=' or
                          (byte)'\r' or (byte)'\n'))
                return false;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        string password = Key(c, "dsm_password") ?? DefaultPassword;
        long estimated = checked(s.Length / 4 * 3);
        return
        [
            new("data.txt", 0, s.Length, estimated, ctx =>
            {
                byte[] raw = Bytes(s, 0, s.Length, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                int start = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF ? 3 : 0;
                string b64 = Encoding.UTF8.GetString(raw, start, raw.Length - start).Trim();
                byte[] cipher = Convert.FromBase64String(b64);
                byte[] keyIv = Rfc2898DeriveBytes.Pbkdf2(
                    Encoding.UTF8.GetBytes(password), DefaultSalt, 1000, HashAlgorithmName.SHA1, 48);
                using var aes = Aes.Create();
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = keyIv[..32];
                aes.IV = keyIv[32..48];
                using var dec = aes.CreateDecryptor();
                return dec.TransformFinalBlock(cipher, 0, cipher.Length);
            })
        ];
    }
}

// 11. Unity SpVM DAT/INF archive with safe bounded NRBF parser (ref ArcFormats/Unity/ArcSpVM.cs)
public sealed class UnitySpVmArchiveFormat()
    : ClassicFormat("archive.unity.spvm", "Unity SpVM DAT/INF", "Unity", ".bytes"), IArchiveFormat
{
    private const string DatSuffix = "DAT.bytes";
    private const string InfSuffix = "INF.bytes";

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        name.EndsWith(DatSuffix, StringComparison.OrdinalIgnoreCase) &&
        s.Length > 0 && l.MaxProbeBytes > 0 &&
        !Wave6Batch5Helper.IsAllZeroOrStandard(s, l);

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid Unity SpVM DAT archive.");
            string fileName = Path.GetFileName(virtualName);
            string infName = string.Concat(fileName.AsSpan(0, fileName.Length - DatSuffix.Length), InfSuffix);
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Unity SpVM requires companion '{infName}'.");

            var openedInf = await context.CompanionResolver.TryOpenCompanionAsync(infName, context).ConfigureAwait(false);
            if (!openedInf.IsSuccess)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing Unity SpVM companion '{infName}'.");

            byte[] infBytes;
            using (var infSource = openedInf.Value)
                infBytes = Bytes(infSource, 0, infSource.Length, context.Limits.MaxIndexBytes, context.CancellationToken);

            var reader = new LinkerListNrbfReader(infBytes, context.Limits.MaxEntryCount, context.CancellationToken);
            var list = reader.ReadEntries();
            Require(list.Count > 0, "Empty Unity SpVM INF index.");

            var items = new List<Wave6Batch5Helper.SessionItem>(list.Count);
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var nextSuffix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < list.Count; i++)
            {
                var (entryName, off, size) = list[i];
                Bounds(off, size, source.Length);
                string safe = Wave6Batch5Helper.Deduplicate(
                    Wave6Batch5Helper.SanitizeName(entryName, $"entry_{i}"), used, nextSuffix);
                long capturedOff = off, capturedSize = size;
                items.Add(new(safe, capturedOff, capturedSize, capturedSize, _ => source.Slice(capturedOff, capturedSize)));
            }
            return Result<IArchiveSession>.Ok(new Wave6Batch5Helper.CustomSession(this, virtualName, source, items));
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(e, virtualName);
        }
    }

    // Minimal, non-executing NRBF parser strictly whitelisted for List<SpVM.Library.LinkerInfo>.
    private sealed class LinkerListNrbfReader(byte[] data, int maxEntries, CancellationToken ct)
    {
        private const int MaxDepth = 16;
        private readonly Dictionary<int, object> _objects = [];
        private readonly Dictionary<int, ClassMeta> _meta = [];
        private readonly long _maxRecords = checked((long)Math.Max(maxEntries, 0) * 6L + 2048L);
        private int _pos;
        private int _rootId;
        private bool _ended;
        private long _records;

        private sealed record ClassMeta(int Id, string Name, string[] Fields, byte[] Types, byte?[] PrimTypes);
        private sealed record Obj(string Name, Dictionary<string, object?> Fields);
        private sealed record Ref(int Id);

        public List<(string Name, long Offset, long Size)> ReadEntries()
        {
            Require(data.Length >= 17 && data[0] == 0, "Invalid SpVM NRBF stream.");
            while (!_ended && _pos < data.Length)
            {
                ct.ThrowIfCancellationRequested();
                ReadRecord(0);
            }
            Obj? root = _ended && _objects.TryGetValue(_rootId, out var rootObj) ? rootObj as Obj : null;
            Require(root is not null, "Missing SpVM NRBF root List.");
            Require(root!.Name.StartsWith("System.Collections.Generic.List`1[[SpVM.Library.LinkerInfo", StringComparison.Ordinal),
                "Disallowed SpVM NRBF root type.");

            int count = root.Fields.TryGetValue("_size", out var szObj) && szObj is int sz ? sz : 0;
            Require(count >= 0 && count <= maxEntries, "Invalid SpVM List size.");
            if (count == 0) return [];

            Require(root.Fields.TryGetValue("_items", out var itemsObj), "Missing SpVM _items field.");
            object? resolvedItems = Deref(itemsObj);
            Require(resolvedItems is object?[] itemsArr && count <= itemsArr.Length, "Invalid SpVM _items array.");
            var arr = (object?[])resolvedItems!;

            var result = new List<(string, long, long)>(count);
            for (int i = 0; i < count; i++)
            {
                object? elem = Deref(arr[i]);
                Require(elem is Obj { Name: "SpVM.Library.LinkerInfo" }, "Invalid SpVM LinkerInfo element.");
                var fields = ((Obj)elem!).Fields;
                object? nameVal = Deref(GetField(fields, "<name>k__BackingField", "name"));
                object? offVal = GetField(fields, "<offset>k__BackingField", "offset");
                object? sizeVal = GetField(fields, "<size>k__BackingField", "size");
                Require(nameVal is string && offVal is int && sizeVal is int, "Invalid SpVM LinkerInfo fields.");
                result.Add(((string)nameVal!, (int)offVal!, (int)sizeVal!));
            }
            return result;
        }

        private static object? GetField(Dictionary<string, object?> map, string primary, string fallback) =>
            map.TryGetValue(primary, out var v) ? v : map.TryGetValue(fallback, out v) ? v : null;

        private object? Deref(object? value) =>
            value is Ref r ? (_objects.TryGetValue(r.Id, out var target) ? target : throw new InvalidDataException("Unresolved NRBF ref.")) : value;

        private static bool IsAllowedType(string name) =>
            name == "SpVM.Library.LinkerInfo" ||
            name == "SpVM.Library.LinkerInfo[]" ||
            name.StartsWith("System.Collections.Generic.List`1[[SpVM.Library.LinkerInfo", StringComparison.Ordinal);

        private object? ReadValueRecord(int depth)
        {
            while (true)
            {
                Require(_pos < data.Length, "Unexpected end of SpVM NRBF stream.");
                if (data[_pos] == 12) { ReadRecord(depth); continue; }
                return ReadRecord(depth);
            }
        }

        private object? ReadRecord(int depth)
        {
            Require(depth <= MaxDepth && ++_records <= _maxRecords, "SpVM NRBF limit exceeded.");
            byte rec = ReadByte();
            switch (rec)
            {
                case 0:
                    Require(_pos == 1 && _rootId == 0, "Unexpected NRBF header.");
                    _rootId = ReadI32();
                    _ = ReadI32();
                    Require(ReadI32() == 1 && ReadI32() == 0, "Unsupported NRBF version.");
                    return null;
                case 1:
                {
                    int id = ReadI32(), metaId = ReadI32();
                    Require(_meta.TryGetValue(metaId, out var m), "Unknown NRBF class metadata.");
                    return ReadMembers(id, m!, depth + 1);
                }
                case 4:
                case 5:
                {
                    int id = ReadI32();
                    string className = ReadStr();
                    Require(IsAllowedType(className), "Disallowed SpVM NRBF class.");
                    int count = ReadI32();
                    Require(count is >= 0 and <= 16, "Invalid SpVM NRBF member count.");
                    string[] names = new string[count];
                    for (int i = 0; i < count; i++) names[i] = ReadStr();
                    byte[] types = new byte[count];
                    for (int i = 0; i < count; i++) types[i] = ReadByte();
                    byte?[] prims = new byte?[count];
                    for (int i = 0; i < count; i++)
                    {
                        switch (types[i])
                        {
                            case 0:
                                byte pt = ReadByte();
                                Require(pt is 8 or 9, "Disallowed SpVM primitive type.");
                                prims[i] = pt;
                                break;
                            case 1:
                                break;
                            case 3:
                                Require(IsAllowedType(ReadStr()), "Disallowed SpVM system class member.");
                                break;
                            case 4:
                                string tname = ReadStr();
                                _ = ReadI32();
                                Require(IsAllowedType(tname), "Disallowed SpVM class member.");
                                break;
                            default:
                                throw new InvalidDataException($"Unsupported SpVM member type {types[i]}.");
                        }
                    }
                    if (rec == 5) _ = ReadI32();
                    var meta = new ClassMeta(id, className, names, types, prims);
                    Require(_meta.TryAdd(id, meta), "Duplicate SpVM metadata id.");
                    return ReadMembers(id, meta, depth + 1);
                }
                case 6:
                {
                    int id = ReadI32();
                    string s = ReadStr();
                    Register(id, s);
                    return s;
                }
                case 7:
                {
                    int id = ReadI32();
                    Require(ReadByte() == 0 && ReadI32() == 1, "Unsupported SpVM array kind.");
                    int len = ReadI32();
                    Size(len, Math.Max(maxEntries, 1024));
                    byte elemType = ReadByte();
                    Require(elemType is 3 or 4, "Unsupported SpVM array element type.");
                    Require(IsAllowedType(ReadStr()), "Disallowed SpVM array element class.");
                    if (elemType == 4) _ = ReadI32();
                    var arr = new object?[len];
                    for (int idx = 0; idx < len;)
                    {
                        ct.ThrowIfCancellationRequested();
                        Require(_pos < data.Length, "Truncated SpVM array.");
                        byte next = data[_pos];
                        if (next is 13 or 14)
                        {
                            _pos++;
                            int nulls = next == 13 ? ReadByte() : ReadI32();
                            Require(nulls > 0 && nulls <= len - idx, "Invalid SpVM null run.");
                            idx += nulls;
                        }
                        else
                        {
                            arr[idx++] = ReadValueRecord(depth + 1);
                        }
                    }
                    Register(id, arr);
                    return arr;
                }
                case 9:
                    return new Ref(ReadI32());
                case 10:
                    return null;
                case 11:
                    Require(depth == 0, "Unexpected SpVM MessageEnd.");
                    _ended = true;
                    return null;
                case 12:
                    _ = ReadI32();
                    _ = ReadStr();
                    return null;
                default:
                    throw new InvalidDataException($"Unsupported SpVM NRBF record {rec}.");
            }
        }

        private Obj ReadMembers(int id, ClassMeta meta, int depth)
        {
            var dict = new Dictionary<string, object?>(meta.Fields.Length, StringComparer.Ordinal);
            for (int i = 0; i < meta.Fields.Length; i++)
            {
                dict[meta.Fields[i]] = meta.Types[i] == 0
                    ? (meta.PrimTypes[i] == 8 ? (object)ReadI32() : ReadI64())
                    : ReadValueRecord(depth);
            }
            var obj = new Obj(meta.Name, dict);
            Register(id, obj);
            return obj;
        }

        private void Register(int id, object value)
        {
            Require(id != 0 && _objects.TryAdd(id, value), "Invalid SpVM NRBF object id.");
        }

        private byte ReadByte() { Require(_pos < data.Length, "Truncated NRBF byte."); return data[_pos++]; }
        private int ReadI32() { Bounds(_pos, 4, data.Length); int v = I32(data, _pos); _pos += 4; return v; }
        private long ReadI64() { Bounds(_pos, 8, data.Length); long v = Wave2.I64(data, _pos); _pos += 8; return v; }

        private string ReadStr()
        {
            int len = 0, shift = 0;
            while (true)
            {
                Require(shift <= 28, "Invalid NRBF string length.");
                byte b = ReadByte();
                if (shift == 28 && (b & 0xF8) != 0) throw new InvalidDataException("NRBF string overflow.");
                len |= (b & 0x7F) << shift;
                if ((b & 0x80) == 0) break;
                shift += 7;
            }
            Bounds(_pos, len, data.Length);
            string s = Utf8.GetString(data.AsSpan(_pos, len));
            _pos += len;
            return s;
        }
    }
}

// 12. Unity PMaster DAT archive (ref ArcFormats/Unity/PMaster/ArcDAT.cs)
public sealed class UnityPMasterDatArchiveFormat()
    : ClassicArchive("archive.unity.pmaster", "Unity PMaster DAT", "Unity", ".dat")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length <= 0x414 || l.MaxProbeBytes < 0x410) return false;
        byte[] head = new byte[16];
        s.ReadExactlyAt(0, head);
        if (Wave6Batch5Helper.StartsWithStandardMagic(head)) return false;

        byte[] header = new byte[0x400];
        s.ReadExactlyAt(0, header);
        long count = 0;
        for (int i = 0; i < 0x400; i += 4)
        {
            int bucket = I32(header, i);
            if (bucket < 0) return false;
            count += bucket;
            if (count > l.MaxEntryCount) return false;
        }
        if (count <= 0) return false;
        long indexLen = count * 0x10L;
        if (indexLen > l.MaxIndexBytes || 0x400L + indexLen >= s.Length) return false;

        byte[] first = new byte[16];
        s.ReadExactlyAt(0x400, first);
        DecryptData(first, U32(header, 0xD4));
        int namePos = I32(first, 0);
        uint firstOff = U32(first, 4);
        uint firstSize = U32(first, 8);
        long namesStart = 0x400L + indexLen;
        if (firstOff <= namesStart || firstOff >= s.Length || (long)firstOff + firstSize > s.Length)
            return false;
        long namesLen = firstOff - namesStart;
        if (namePos < 0 || namePos >= namesLen || namesLen > l.MaxIndexBytes)
            return false;
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        byte[] header = Bytes(s, 0, 0x400, 0x400, c.CancellationToken);
        long total = 0;
        for (int i = 0; i < 0x400; i += 4)
        {
            int bucket = I32(header, i);
            Require(bucket >= 0, "Invalid PMaster bucket count.");
            total = checked(total + bucket);
        }
        int count = Size(total, c.Limits.MaxEntryCount);
        Require(count > 0, "Empty PMaster archive.");
        long indexLen = checked((long)count * 0x10L);
        byte[] index = Bytes(s, 0x400, indexLen, c.Limits.MaxIndexBytes, c.CancellationToken);
        DecryptData(index, U32(header, 0xD4));

        long namesStart = checked(0x400L + indexLen);
        uint firstOff = U32(index, 4);
        Require(firstOff > namesStart && firstOff < s.Length, "Invalid PMaster names range.");
        byte[] names = Bytes(s, namesStart, firstOff - namesStart, c.Limits.MaxIndexBytes, c.CancellationToken);
        DecryptData(names, U32(header, 0x5C));

        var items = new List<Item>(count);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nextSuffix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * 16;
            int namePos = I32(index, p);
            Require(namePos >= 0 && namePos < names.Length, "Invalid PMaster name offset.");
            int nul = names.AsSpan(namePos).IndexOf((byte)0);
            int nameLen = nul < 0 ? names.Length - namePos : nul;
            string entryName = Wave6Batch5Helper.Deduplicate(
                Wave6Batch5Helper.SanitizeName(NameLenient(names.AsSpan(namePos, nameLen)), $"entry_{i}"),
                used, nextSuffix);
            long off = U32(index, p + 4);
            long size = U32(index, p + 8);
            uint entryKey = U32(index, p + 12);
            Bounds(off, size, s.Length);
            items.Add(new(entryName, off, size, size, ctx =>
            {
                byte[] data = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                DecryptData(data, entryKey);
                return data;
            }));
        }
        return items;
    }

    private static void DecryptData(byte[] data, uint seed)
    {
        byte[] key = GenerateKey(seed);
        for (int i = 0; i < data.Length; i++)
        {
            byte b = data[i];
            b ^= key[i & 0xFF];
            b = unchecked((byte)(b + 0x4D));
            b = unchecked((byte)(b + key[i % 0x2B]));
            b = unchecked((byte)(b - key[i & 0xFF]));
            b ^= 0x23;
            data[i] = b;
        }
    }

    private static byte[] GenerateKey(uint seed)
    {
        byte[] key = new byte[256];
        uint n = unchecked(seed * 2281u + 59455u);
        uint n2 = (n << 17) ^ n;
        for (int i = 0; i < 256; i++)
        {
            n >>= 5;
            n ^= n2;
            n = unchecked(n * 471u);
            n = unchecked(n - seed);
            n = unchecked(n + n2);
            n2 = unchecked(n + 87u);
            n ^= n2 & 91u;
            key[i] = (byte)n;
            n >>= 1;
        }
        return key;
    }
}

// 13. Unity Utage XOR-encrypted PNG/JPEG image decoder (ref ArcFormats/Unity/Utage/ImageUTAGE.cs)
public sealed class UnityUtageImageDecoder()
    : ClassicImage("image.unity.utage", "Unity Utage Image", "Unity", ".utage", ".png", ".jpg", ".jpeg")
{
    private static readonly byte[] DefaultKey = Encoding.UTF8.GetBytes("InputOriginalKey");

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 24 || l.MaxProbeBytes < 8) return false;
        byte[] head = new byte[8];
        s.ReadExactlyAt(0, head);
        if (Wave6Batch5Helper.StartsWithStandardMagic(head)) return false;
        Decrypt(head, DefaultKey);
        if (head.AsSpan().SequenceEqual(Wave6Batch5Helper.PngHeader)) return true;
        return head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF &&
               head[3] is 0xE0 or 0xE1 or 0xE2 or 0xDB or 0xEE or 0xC0 or 0xC2;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        string? custom = Key(c, "utage_key");
        byte[] key = string.IsNullOrEmpty(custom) ? DefaultKey : Encoding.UTF8.GetBytes(custom);
        Require(key.Length > 0, "Empty Utage image key.");
        byte[] data = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        Decrypt(data, key);
        var (w, h, rgba) = SkiaImageRgba.Decode(data, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private static void Decrypt(byte[] buffer, byte[] key)
    {
        int keyLen = key.Length;
        for (int i = 0; i < buffer.Length; i++)
        {
            byte k = key[i % keyLen];
            if (buffer[i] != 0 && buffer[i] != k)
                buffer[i] ^= k;
        }
    }
}

// 14. Xuse BIN audio/resource archive (ref ArcFormats/Xuse/ArcBIN.cs)
public sealed class XuseBinArchiveFormat()
    : ClassicArchive("archive.xuse.bin", "Xuse BIN", "Xuse / ETERNAL", ".bin")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        string ext = Path.GetExtension(name);
        if (ext.Length != 0 && !ext.Equals(".bin", StringComparison.OrdinalIgnoreCase)) return false;
        if (s.Length < 0x1C || l.MaxProbeBytes < 0x14) return false;
        if (Wave6Batch5Helper.IsAllZeroOrStandard(s, l)) return false;
        if (s.ReadUInt32LE(0) != 1u) return false;

        uint firstOff = s.ReadUInt32LE(8);
        if (firstOff <= 0x14 || firstOff >= s.Length || firstOff > int.MaxValue) return false;
        int indexSize = (int)(firstOff - 4);
        if ((indexSize & 0x0F) != 0) return false;
        int count = indexSize / 0x10;
        if (count <= 0 || count > l.MaxEntryCount) return false;

        uint firstSize = s.ReadUInt32LE(4);
        if (firstSize < 4 || (long)firstOff + firstSize > s.Length) return false;
        if (firstOff + 4L > l.MaxProbeBytes) return false;
        byte[] head = new byte[(int)Math.Min(12, Math.Min(firstSize, (uint)(l.MaxProbeBytes - firstOff)))];
        s.ReadExactlyAt(firstOff, head);
        if (Wave6Batch5Helper.DetectExtWithId3(head) == ".bin") return false;

        long checkLimit = Math.Min(count, 16);
        uint lastOff = 0;
        for (int i = 0; i < checkLimit; i++)
        {
            long pos = 4L + i * 0x10L;
            if (pos + 8 > l.MaxProbeBytes && i > 0) break;
            uint off = s.ReadUInt32LE(pos + 4);
            if (off == 0) break;
            if (off <= lastOff || off >= s.Length) return false;
            uint size = s.ReadUInt32LE(pos);
            if ((long)off + size > s.Length) return false;
            lastOff = off;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint firstOff = s.ReadUInt32LE(8);
        Require(firstOff > 0x14 && firstOff < s.Length && (firstOff - 4) % 0x10 == 0, "Invalid Xuse BIN header.");
        int count = Size((firstOff - 4L) / 0x10L, c.Limits.MaxEntryCount);
        string baseName = Wave6Batch5Helper.StemOrDefault(name, "xuse");
        var items = new List<Item>(count);
        long indexOff = 4;
        uint lastOff = 0;
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            uint size = s.ReadUInt32LE(indexOff);
            uint off = s.ReadUInt32LE(indexOff + 4);
            if (off == 0) break;
            Require(off > lastOff, "Non-monotonic Xuse BIN offset.");
            Bounds(off, size, s.Length);
            byte[] head = s.ReadBytesAt(off, (int)Math.Min(16, size));
            string ext = Wave6Batch5Helper.DetectExtWithId3(head);
            items.Add(new($"{baseName}#{i:D4}{ext}", off, size));
            lastOff = off;
            indexOff += 0x10;
        }
        return items;
    }
}

// 15. Xuse GD archive with companion DLL offset table (ref ArcFormats/Xuse/ArcGD.cs)
public sealed class XuseGdArchiveFormat()
    : ClassicFormat("archive.xuse.gd", "Xuse GD", "Xuse / ETERNAL", ".gd"), IArchiveFormat
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 16 || l.MaxProbeBytes < 16) return false;
        if (Wave6Batch5Helper.IsAllZeroOrStandard(s, l)) return false;
        int count = s.ReadInt32LE(0);
        return count > 0 && count <= l.MaxEntryCount && (count & 0xFFFF) != 0x5A4D;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid Xuse GD header.");
            string dllName = Path.GetFileName(Path.ChangeExtension(virtualName, ".dll"));
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Xuse GD requires companion '{dllName}'.");

            var opened = await context.CompanionResolver.TryOpenCompanionAsync(dllName, context).ConfigureAwait(false);
            if (!opened.IsSuccess)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing Xuse GD companion '{dllName}'.");

            byte[] idx;
            using (var idxSrc = opened.Value)
            {
                Require(idxSrc.Length >= 12, "Truncated Xuse GD companion index.");
                idx = Bytes(idxSrc, 0, idxSrc.Length, context.Limits.MaxIndexBytes, context.CancellationToken);
            }

            string baseName = Wave6Batch5Helper.StemOrDefault(virtualName, "gd");
            var items = new List<Wave6Batch5Helper.SessionItem>();
            int pos = 4;
            uint lastOff = 3;
            int n = 0;
            while (pos + 8 <= idx.Length)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                uint off = U32(idx, pos);
                uint size = U32(idx, pos + 4);
                Require(off > lastOff, "Non-monotonic Xuse GD offset.");
                Bounds(off, size, source.Length);
                Size(items.Count + 1L, context.Limits.MaxEntryCount);
                byte[] head = source.ReadBytesAt(off, (int)Math.Min(16, size));
                string ext = Wave6Batch5Helper.DetectExtWithId3(head);
                long capturedOff = off, capturedSize = size;
                items.Add(new($"{baseName}#{n++:D5}{ext}", capturedOff, capturedSize, capturedSize,
                    _ => source.Slice(capturedOff, capturedSize)));
                lastOff = off;
                pos += 8;
            }
            Require(items.Count > 0, "Empty Xuse GD archive.");
            return Result<IArchiveSession>.Ok(new Wave6Batch5Helper.CustomSession(this, virtualName, source, items));
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(e, virtualName);
        }
    }
}

// 16. Xuse extensionless BG bitmap archive (ref ArcFormats/Xuse/ArcNT.cs)
public sealed class XuseBgArchiveFormat()
    : ClassicArchive("archive.xuse.bg", "Xuse BG Bitmap Archive", "Xuse / ETERNAL")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (Path.GetExtension(name).Length != 0) return false;
        string file = Path.GetFileName(name);
        if (!file.StartsWith("bg00", StringComparison.OrdinalIgnoreCase) &&
            !file.StartsWith("sbg", StringComparison.OrdinalIgnoreCase))
            return false;
        long entrySize = file.StartsWith("sbg", StringComparison.OrdinalIgnoreCase) ? 0x96400L : 0x4B400L;
        if (s.Length < entrySize || s.Length % entrySize != 0) return false;
        long count = s.Length / entrySize;
        if (count <= 0 || count > l.MaxEntryCount) return false;
        byte[] head = new byte[(int)Math.Min(16, l.MaxProbeBytes)];
        if (head.Length == 0) return false;
        s.ReadExactlyAt(0, head);
        if (Wave6Batch5Helper.StartsWithStandardMagic(head)) return false;
        if (entrySize <= l.MaxProbeBytes)
        {
            byte[] pal = new byte[0x400];
            s.ReadExactlyAt(entrySize - 0x400, pal);
            foreach (byte b in pal) { if (b != 0) return true; }
            return false;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        string file = Path.GetFileName(name);
        bool isTall = file.StartsWith("sbg", StringComparison.OrdinalIgnoreCase);
        long entrySize = isTall ? 0x96400L : 0x4B400L;
        int height = isTall ? 960 : 480;
        int count = Size(s.Length / entrySize, c.Limits.MaxEntryCount);
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            long off = i * entrySize;
            items.Add(new($"{file}#{i:D4}.bmp", off, entrySize, checked(54L + entrySize), ctx =>
            {
                byte[] raw = Bytes(s, off, entrySize, ctx.Limits.MaxDecodedImageBytes, ctx.CancellationToken);
                return BuildIndexed8Bmp(640, height, raw);
            }));
        }
        return items;
    }

    private static byte[] BuildIndexed8Bmp(int width, int height, byte[] raw)
    {
        int pixelBytes = checked(width * height);
        int headerSize = 54 + 0x400;
        byte[] bmp = new byte[headerSize + pixelBytes];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2, 4), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10, 4), headerSize);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), height);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28, 2), 8);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(34, 4), pixelBytes);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(46, 4), 256);
        Buffer.BlockCopy(raw, pixelBytes, bmp, 54, 0x400);
        Buffer.BlockCopy(raw, 0, bmp, headerSize, pixelBytes);
        return bmp;
    }
}

// 17. Xuse extensionless H bitmap archive with 1-bit alpha mask (ref ArcFormats/Xuse/ArcNT.cs)
public sealed class XuseHArchiveFormat()
    : ClassicArchive("archive.xuse.h", "Xuse H Bitmap Archive", "Xuse / ETERNAL")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (Path.GetExtension(name).Length != 0) return false;
        string file = Path.GetFileName(name);
        if (!file.StartsWith("H", StringComparison.OrdinalIgnoreCase)) return false;
        long entrySize = file.EndsWith("W", StringComparison.Ordinal) ? 0x2A700L : 0x25480L;
        if (s.Length < entrySize || s.Length % entrySize != 0) return false;
        long count = s.Length / entrySize;
        if (count <= 0 || count > l.MaxEntryCount) return false;
        byte[] head = new byte[(int)Math.Min(16, l.MaxProbeBytes)];
        if (head.Length == 0) return false;
        s.ReadExactlyAt(0, head);
        if (Wave6Batch5Helper.StartsWithStandardMagic(head)) return false;
        if (entrySize <= l.MaxProbeBytes)
        {
            byte[] pal = new byte[0x400];
            s.ReadExactlyAt(entrySize - 0x400, pal);
            foreach (byte b in pal) { if (b != 0) return true; }
            return false;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        string file = Path.GetFileName(name);
        bool isWide = file.EndsWith("W", StringComparison.Ordinal);
        long entrySize = isWide ? 0x2A700L : 0x25480L;
        int width = isWide ? 320 : 280;
        const int height = 480;
        int count = Size(s.Length / entrySize, c.Limits.MaxEntryCount);
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            long off = i * entrySize;
            items.Add(new($"{file}#{i:D4}.png", off, entrySize, null, ctx =>
            {
                byte[] raw = Bytes(s, off, entrySize, ctx.Limits.MaxDecodedImageBytes, ctx.CancellationToken);
                return DecodeToPng(raw, width, height, ctx.CancellationToken);
            }));
        }
        return items;
    }

    private static byte[] DecodeToPng(byte[] raw, int width, int height, CancellationToken ct)
    {
        int alphaStride = (width / 8 + 1) & -2;
        int pixelLen = width * height;
        int alphaBase = pixelLen;
        int palBase = raw.Length - 0x400;
        byte[] rgba = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            int sy = height - 1 - y;
            int srcRow = sy * width;
            int aRow = alphaBase + sy * alphaStride;
            int dstRow = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int cp = palBase + raw[srcRow + x] * 4;
                int dp = dstRow + x * 4;
                rgba[dp] = raw[cp + 2];
                rgba[dp + 1] = raw[cp + 1];
                rgba[dp + 2] = raw[cp];
                int aBit = (raw[aRow + (x >> 3)] << (x & 7)) & 0x80;
                rgba[dp + 3] = (byte)(aBit == 0 ? 0xFF : 0);
            }
        }
        return Wave6Batch5Helper.EncodeRgbaPng(width, height, rgba, ct);
    }
}

// 18. Xuse WAG / GAF4 v2 resource archive (ref ArcFormats/Xuse/ArcWAG.cs)
public sealed class XuseWagArchiveFormat()
    : ClassicArchive("archive.xuse.wag", "Xuse WAG", "Xuse / ETERNAL", ".wag", ".4ag", ".004")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x4E || l.MaxProbeBytes < 0x4A) return false;
        bool isWag = Magic(s, "WAG@"u8);
        bool isGaf4 = Magic(s, "GAF4"u8);
        if (!isWag && !isGaf4) return false;
        ushort version = s.ReadUInt16LE(4);
        if (isWag ? version is not (0x0200 or 0x0300) : version != 0x0200)
            return false;
        uint count = s.ReadUInt32LE(0x46);
        if (count == 0 || count > (uint)l.MaxEntryCount) return false;
        return 0x4AL + (long)count * 4L <= s.Length && s.ReadUInt8(6) != 0;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        ushort version = s.ReadUInt16LE(4);
        int count = Size(s.ReadUInt32LE(0x46), c.Limits.MaxEntryCount);
        byte[] title = Bytes(s, 6, 0x40, 0x40, c.CancellationToken);
        int titleLen = title.AsSpan().IndexOf((byte)0);
        if (titleLen < 0) titleLen = title.Length;

        string? overrideKey = Key(c, "xuse_wag_key");
        string arcName = string.IsNullOrEmpty(overrideKey) ? Path.GetFileName(name) : overrideKey;
        if (version != 0x0200) arcName = arcName.ToLowerInvariant();
        string baseName = Wave6Batch5Helper.StemOrDefault(arcName, "wag");

        byte[] arcNameBytes = Sjis.GetBytes(arcName);
        byte[] nameKey = GenerateKey(arcNameBytes, arcNameBytes.Length);
        uint indexOff = 0x200;
        for (int i = 0; i < nameKey.Length; i++) indexOff = unchecked(indexOff + nameKey[i]);
        for (int i = 0; i < nameKey.Length; i++) indexOff = BitOperations.RotateRight(indexOff ^ nameKey[i], 1);
        for (int i = 0; i < nameKey.Length; i++) indexOff = BitOperations.RotateRight(indexOff ^ nameKey[i], 1);
        indexOff = (indexOff % 0x401u) + 0x4Au;

        int indexLen = Size(checked((long)count * 4L), c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, indexOff, indexLen, c.Limits.MaxIndexBytes, c.CancellationToken);
        byte[] indexKey = new byte[index.Length];
        for (int i = 0; i < indexKey.Length; i++)
        {
            int v = nameKey[(i + 1) % nameKey.Length] ^ unchecked(nameKey[i % nameKey.Length] + i);
            indexKey[i] = unchecked((byte)(count + v));
        }
        Decrypt(indexOff, indexKey, index);

        byte[] dataKey = GenerateKey(title, titleLen);
        var items = new List<Item>(count);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nextSuffix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        uint nextOff = U32(index, 0);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            uint entryOff = nextOff;
            Require(entryOff < s.Length, "WAG entry offset out of range.");
            nextOff = i + 1 == count ? (uint)s.Length : U32(index, (i + 1) * 4);
            Require(nextOff >= entryOff, "Non-monotonic WAG entry offsets.");
            uint entrySize = nextOff - entryOff;

            var (rawName, dataOff, dataSize) = version == 0x0200
                ? ParseV2(s, dataKey, entryOff, entrySize, c.CancellationToken)
                : ParseV3(s, dataKey, entryOff, entrySize, c.CancellationToken);

            Bounds(dataOff, dataSize, s.Length);
            string fallback = $"{baseName}#{i:D4}";
            string entryName = Wave6Batch5Helper.Deduplicate(
                Wave6Batch5Helper.SanitizeName(rawName ?? fallback, fallback), used, nextSuffix);
            long capturedOff = dataOff, capturedSize = dataSize;
            items.Add(new(entryName, capturedOff, capturedSize, capturedSize, ctx =>
            {
                byte[] payload = Bytes(s, capturedOff, capturedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                Decrypt((uint)capturedOff, dataKey, payload);
                return payload;
            }));
        }
        return items;
    }

    private static (string? Name, long DataOff, long DataSize) ParseV2(
        IBinarySource s, byte[] dataKey, uint entryOff, uint entrySize, CancellationToken ct)
    {
        byte[] hdr = Bytes(s, entryOff, 8, 8, ct);
        Decrypt(entryOff, dataKey, hdr);
        uint dataSize = U32(hdr, 0);
        int nameLen = I32(hdr, 4);
        Require(dataSize < entrySize && nameLen >= 0 && nameLen <= 4096, "Invalid WAG v2 entry header.");
        long payloadOff = entryOff + 0x10L;
        string? name = null;
        if (nameLen > 0)
        {
            byte[] nbuf = Bytes(s, checked(payloadOff + dataSize), nameLen, 4096, ct);
            Decrypt((uint)(payloadOff + dataSize), dataKey, nbuf);
            if (nbuf[^1] == (byte)'|') nameLen--;
            name = NameLenient(nbuf.AsSpan(0, nameLen));
        }
        return (name, payloadOff, dataSize);
    }

    private static (string? Name, long DataOff, long DataSize) ParseV3(
        IBinarySource s, byte[] dataKey, uint entryOff, uint entrySize, CancellationToken ct)
    {
        byte[] hdr = Bytes(s, entryOff, 8, 8, ct);
        Decrypt(entryOff, dataKey, hdr);
        Require(hdr.AsSpan(0, 4).SequenceEqual("DSET"u8), "Invalid WAG v3 DSET tag.");
        int chunkCount = I32(hdr, 4);
        Require(chunkCount is > 0 and <= 1024, "Invalid WAG v3 chunk count.");
        long chunkOff = entryOff + 10L;
        long outOff = entryOff, outSize = entrySize;
        bool hasPict = false;
        string? filename = null;
        for (int ch = 0; ch < chunkCount; ch++)
        {
            ct.ThrowIfCancellationRequested();
            byte[] chdr = Bytes(s, chunkOff, 8, 8, ct);
            Decrypt((uint)chunkOff, dataKey, chdr);
            int chunkSize = I32(chdr, 4);
            Require(chunkSize > 0, "Invalid WAG v3 chunk size.");
            if (chdr.AsSpan(0, 4).SequenceEqual("PICT"u8))
            {
                if (!hasPict)
                {
                    Require(chunkSize >= 6, "Invalid WAG v3 PICT chunk.");
                    hasPict = true;
                    outOff = chunkOff + 0x10L;
                    outSize = chunkSize - 6L;
                }
            }
            else if (filename is null && chdr.AsSpan(0, 4).SequenceEqual("FTAG"u8))
            {
                Require(chunkSize >= 2, "Invalid WAG v3 FTAG chunk.");
                byte[] nbuf = Bytes(s, chunkOff + 10L, chunkSize - 2, 4096, ct);
                Decrypt((uint)(chunkOff + 10L), dataKey, nbuf);
                filename = StripDrivePrefix(NameLenient(nbuf));
            }
            chunkOff = checked(chunkOff + 10L + chunkSize);
        }
        return (filename, outOff, outSize);
    }

    private static string StripDrivePrefix(string path)
    {
        int colon = path.IndexOf(':');
        if (colon >= 0) path = path[(colon + 1)..];
        while (path.StartsWith("..\\", StringComparison.Ordinal) || path.StartsWith("../", StringComparison.Ordinal))
            path = path[3..];
        return path.TrimStart('\\', '/');
    }

    private static byte[] GenerateKey(byte[] keyword, int length)
    {
        Require(length > 0 && length <= keyword.Length, "Invalid WAG key seed.");
        int hash = 0;
        for (int i = 0; i < length; i++)
            hash = unchecked((((sbyte)keyword[i] + i) ^ hash) + length);
        int keyLen = (hash & 0xFF) + 0x40;
        for (int i = 0; i < length; i++)
            hash = unchecked(hash + (sbyte)keyword[i]);
        byte[] key = new byte[keyLen--];
        key[1] = (byte)(hash >> 8);
        hash &= 0x0F;
        key[0] = (byte)hash;
        key[2] = 0x46;
        key[3] = 0x88;
        for (int i = 4; i < keyLen; i++)
        {
            hash = unchecked(hash + ((((sbyte)keyword[i % length] ^ hash) + i) & 0xFF));
            key[i] = (byte)hash;
        }
        return key;
    }

    private static void Decrypt(uint offset, byte[] key, byte[] data)
    {
        uint keyLast = (uint)(key.Length - 1);
        Require(keyLast > 0, "Invalid WAG key length.");
        for (uint i = 0; i < data.Length; i++)
            data[i] ^= key[(offset + i) % keyLast];
    }
}

// 19. Xuse WVB audio resource archive (ref ArcFormats/Xuse/ArcWVB.cs)
public sealed class XuseWvbArchiveFormat()
    : ClassicArchive("archive.xuse.wvb", "Xuse WVB", "Xuse / ETERNAL", ".wvb")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x18) return false;
        if (Wave6Batch5Helper.IsAllZeroOrStandard(s, l)) return false;
        long firstOff = (long)s.ReadInt32LE(4) - 1;
        if (firstOff < 8 || firstOff >= s.Length || (firstOff & 7) != 0) return false;
        long count = firstOff / 8;
        if (count <= 0 || count > l.MaxEntryCount) return false;
        uint rawSize = s.ReadUInt32LE(0);
        if (rawSize < 24 || (long)rawSize - 8 > s.Length - firstOff) return false;
        if (firstOff + 4L > l.MaxProbeBytes) return false;
        uint fmtSize = s.ReadUInt32LE(firstOff);
        if (fmtSize is < 16 or > 64) return false;
        long dataTagOff = firstOff + 4L + fmtSize;
        return dataTagOff + 4 <= s.Length && dataTagOff + 4 <= l.MaxProbeBytes && Magic(s, "data"u8, dataTagOff);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long firstOff = (long)s.ReadInt32LE(4) - 1;
        Require(firstOff >= 8 && firstOff < s.Length && (firstOff & 7) == 0, "Invalid WVB header.");
        int count = Size(firstOff / 8, c.Limits.MaxEntryCount);
        string baseName = Wave6Batch5Helper.StemOrDefault(name, "wvb");
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            long pos = i * 8L;
            uint rawSize = s.ReadUInt32LE(pos);
            uint off = s.ReadUInt32LE(pos + 4);
            if (off == 0) break;
            Require(rawSize >= 8 && off >= 1, "Invalid WVB entry.");
            long dataOff = off - 1L;
            long dataSize = rawSize - 8L;
            Bounds(dataOff, dataSize, s.Length);
            items.Add(new($"{baseName}#{i:D2}.wav", dataOff, dataSize, checked(dataSize + 16L), ctx =>
            {
                byte[] wav = new byte[checked(16 + Size(dataSize, ctx.Limits.MaxMemoryCacheBytes - 16))];
                "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4, 4), checked((uint)(dataSize + 8)));
                "WAVEfmt "u8.CopyTo(wav.AsSpan(8, 8));
                s.ReadExactlyAt(dataOff, wav.AsSpan(16, (int)dataSize));
                return wav;
            }));
        }
        return items;
    }
}

// 20. Xuse MIKO / XARC v1001 archive (ref ArcFormats/Xuse/ArcXuse.cs)
public sealed class XuseMikoArchiveFormat()
    : ClassicArchive("archive.xuse.miko", "Xuse MIKO / XARC v2", "Xuse / ETERNAL", ".arc", ".xarc")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x30 || l.MaxProbeBytes < 0x28) return false;
        if (!Magic(s, "MIKO"u8) && !Magic(s, "XARC"u8)) return false;
        if (s.ReadUInt16LE(0x0A) != 0x1001) return false;
        uint count = s.ReadUInt32LE(0x10);
        if (count == 0 || count > (uint)l.MaxEntryCount) return false;
        return Magic(s, "DFNM"u8, 0x16) && Magic(s, "NDIX"u8, 0x24);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(s.ReadUInt16LE(0x0A) == 0x1001, "Unsupported Xuse archive version.");
        int mode = s.ReadInt32LE(0x0C);
        if ((mode & 0x0F) != 0)
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "Unsupported Xuse archive mode.");
        int count = Size(s.ReadInt32LE(0x10), c.Limits.MaxEntryCount);
        Require(Magic(s, "DFNM"u8, 0x16), "Missing Xuse DFNM tag.");
        long cadrOff = Wave2.I64At(s, 0x1A);
        long ndixOff = 0x24;
        Require(Magic(s, "NDIX"u8, ndixOff), "Missing Xuse NDIX tag.");
        long filenamesOff = checked(ndixOff + 8L + 16L * count);
        Require(Magic(s, "CTIF"u8, filenamesOff), "Missing Xuse CTIF tag.");
        long cadrSize = checked(6L + 12L * count);
        Bounds(cadrOff, cadrSize, s.Length);
        Require(Magic(s, "CADR"u8, cadrOff), "Missing Xuse CADR tag.");

        var items = new List<Item>(count);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nextSuffix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        long curNdix = ndixOff + 6;
        long curCadr = cadrOff + 6;

        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            uint nameRecOff = s.ReadUInt32LE(curNdix);
            Bounds(nameRecOff, 10, s.Length);
            Require(s.ReadUInt16LE(nameRecOff) == 0x1001, "Invalid Xuse name entry version.");
            int nameLen = s.ReadUInt16LE(nameRecOff + 6);
            Bounds(nameRecOff + 0x0A, nameLen, s.Length);
            byte[] nbuf = Bytes(s, nameRecOff + 0x0A, nameLen, c.Limits.MaxMetadataBytes, c.CancellationToken);
            for (int n = 0; n < nbuf.Length; n++) nbuf[n] ^= 0x56;
            string entryName = Wave6Batch5Helper.Deduplicate(
                Wave6Batch5Helper.SanitizeName(NameLenient(nbuf), $"entry_{i:D4}"), used, nextSuffix);

            long dataChunkOff = Wave2.I64At(s, curCadr);
            Bounds(dataChunkOff, 0x1E, s.Length);
            Require(Magic(s, "DATA"u8, dataChunkOff), "Missing Xuse DATA chunk tag.");
            uint dataSize = s.ReadUInt32LE(dataChunkOff + 0x18);
            long payloadOff = dataChunkOff + 0x1E;
            Bounds(payloadOff, dataSize, s.Length);
            items.Add(new(entryName, payloadOff, dataSize));
            curNdix += 8;
            curCadr += 12;
        }
        return items;
    }
}

// 21. Xuse KOTORI encrypted audio archive (ref ArcFormats/Xuse/ArcXuse.cs)
public sealed class XuseKotoriArchiveFormat()
    : ClassicArchive("archive.xuse.kotori", "Xuse KOTORI", "Xuse / ETERNAL", ".bin")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x1E || l.MaxProbeBytes < 0x18) return false;
        if (!Magic(s, "KOTORI"u8)) return false;
        if (s.ReadInt32LE(6) != 0x001A1A00 || s.ReadInt32LE(0x10) != 0x0100A618) return false;
        int count = s.ReadUInt16LE(0x14);
        return count > 0 && count <= l.MaxEntryCount && 0x18L + (count - 1L) * 6L + 4L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt16LE(0x14), c.Limits.MaxEntryCount);
        string baseName = Wave6Batch5Helper.StemOrDefault(name, "kotori");
        var items = new List<Item>(count);
        long curOffPos = 0x18;
        long nextOff = s.ReadUInt32LE(curOffPos);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            long entryOff = nextOff;
            if (i + 1 < count)
            {
                curOffPos += 6;
                nextOff = s.ReadUInt32LE(curOffPos);
            }
            else
            {
                nextOff = s.Length;
            }
            Require(nextOff >= entryOff, "Non-monotonic KOTORI entry offsets.");
            long size = nextOff - entryOff;
            Bounds(entryOff, size, s.Length);
            bool enc = size >= 0x32 && Magic(s, "KOTORi"u8, entryOff) &&
                       s.ReadInt32LE(entryOff + 6) == 0x001A1A00 &&
                       s.ReadInt32LE(entryOff + 0x10) == 0x0100A618;
            long capturedOff = entryOff, capturedSize = size;
            if (enc)
            {
                items.Add(new($"{baseName}#{i:D4}.ogg", capturedOff, capturedSize, capturedSize - 0x32, ctx =>
                {
                    byte[] key = Bytes(s, capturedOff + 0x20, 0x10, 0x10, ctx.CancellationToken);
                    byte[] data = Bytes(s, capturedOff + 0x32, capturedSize - 0x32, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    for (int k = 0; k < data.Length; k++) data[k] ^= key[k & 0x0F];
                    return data;
                }));
            }
            else
            {
                items.Add(new($"{baseName}#{i:D4}.ogg", capturedOff, capturedSize));
            }
        }
        return items;
    }
}

// 22. Yatagarasu PKG v2 archive (ref ArcFormats/Yatagarasu/ArcPKG2.cs, Wave6Schemes "PKG/2")
public sealed class YatagarasuPkg2ArchiveFormat()
    : ClassicArchive("archive.yatagarasu.pkg2", "Yatagarasu PKG v2", "Yatagarasu", ".pkg")
{
    private static readonly Lazy<List<uint[]>> SchemeKeys = new(LoadSchemeKeys);

    private static List<uint[]> LoadSchemeKeys()
    {
        var keys = new List<uint[]>();
        foreach (var el in Wave6Schemes.GetObjectValues("PKG/2", "KnownKeys"))
        {
            uint[] arr = Wave6Schemes.GetUInt32Array(el);
            if (arr.Length >= 8) keys.Add(arr);
        }
        return keys;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x88 || l.MaxProbeBytes < 8) return false;
        if (Wave6Batch5Helper.IsAllZeroOrStandard(s, l)) return false;
        uint firstKey = s.ReadUInt32LE(0) ^ (uint)s.Length;
        foreach (var key in SchemeKeys.Value)
        {
            if (key[0] != firstKey) continue;
            uint count = s.ReadUInt32LE(4) ^ key[0];
            if (count == 0 || count > (uint)l.MaxEntryCount) continue;
            long idxEnd = 8L + (long)count * 0x80L;
            if (idxEnd > s.Length || idxEnd > l.MaxIndexBytes) continue;
            if (l.MaxProbeBytes >= 0x88)
            {
                byte[] first = new byte[0x80];
                s.ReadExactlyAt(8, first);
                XorWithKey(first, key);
                int nul = first.AsSpan(0, 0x74).IndexOf((byte)0);
                if (nul == 0) continue;
                uint sz = U32(first, 0x74), off = U32(first, 0x78);
                if (off < idxEnd || (long)off + sz > s.Length) continue;
            }
            return true;
        }
        return false;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint firstKey = s.ReadUInt32LE(0) ^ (uint)s.Length;
        var candidates = new List<uint[]>();
        string? custom = Key(c, "pkg2_key");
        if (!string.IsNullOrWhiteSpace(custom))
        {
            uint[] parsed = custom.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries)
                .Select(tok => tok.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    ? uint.Parse(tok[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                    : uint.Parse(tok, CultureInfo.InvariantCulture))
                .ToArray();
            if (parsed.Length >= 8) candidates.Add(parsed);
        }
        foreach (var key in SchemeKeys.Value)
        {
            if (key[0] == firstKey) candidates.Add(key);
        }

        foreach (var key in candidates)
        {
            if (key[0] != firstKey) continue;
            uint rawCount = s.ReadUInt32LE(4) ^ key[0];
            if (rawCount == 0 || rawCount > (uint)c.Limits.MaxEntryCount) continue;
            int count = (int)rawCount;
            long indexLen = checked((long)count * 0x80L);
            long idxEnd = checked(8L + indexLen);
            if (idxEnd > s.Length || indexLen > c.Limits.MaxIndexBytes) continue;

            byte[] table = Bytes(s, 8, indexLen, c.Limits.MaxIndexBytes, c.CancellationToken);
            XorWithKey(table, key);
            var items = new List<Item>(count);
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var nextSuffix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            bool ok = true;
            for (int i = 0; i < count; i++)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                int p = i * 0x80;
                int nul = table.AsSpan(p, 0x74).IndexOf((byte)0);
                int nameLen = nul < 0 ? 0x74 : nul;
                if (nameLen == 0) { ok = false; break; }
                string rawName = NameLenient(table.AsSpan(p, nameLen));
                if (!Wave5Shared.IsCleanRelativeName(rawName)) { ok = false; break; }
                long sz = U32(table, p + 0x74);
                long off = U32(table, p + 0x78);
                uint encSz = U32(table, p + 0x7C);
                if (off < idxEnd || off + sz > s.Length) { ok = false; break; }
                string entryName = Wave6Batch5Helper.Deduplicate(
                    Wave6Batch5Helper.SanitizeName(rawName, $"entry_{i}"), used, nextSuffix);
                uint[] capturedKey = key;
                long capturedOff = off, capturedSz = sz;
                uint capturedEncSz = encSz;
                items.Add(new(entryName, capturedOff, capturedSz, capturedSz, ctx =>
                {
                    byte[] data = Bytes(s, capturedOff, capturedSz, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    uint limit = capturedEncSz == 0 || capturedEncSz > capturedSz ? (uint)capturedSz : capturedEncSz;
                    uint paddedLimit = (uint)Math.Min(data.Length, (int)((limit + 3u) & ~3u));
                    uint mask = ((uint)capturedSz / 4u) & 7u;
                    for (uint b = 0; b < paddedLimit; b++)
                    {
                        uint word = capturedKey[(b >> 2) & mask];
                        data[b] ^= (byte)(word >> (int)((b & 3u) * 8u));
                    }
                    return data;
                }));
            }
            if (ok) return items;
        }
        throw Protected(false, "pkg2_key");
    }

    private static void XorWithKey(byte[] buffer, uint[] key)
    {
        int keyByteLen = key.Length * 4;
        for (int i = 0; i < buffer.Length; i++)
        {
            int ki = i % keyByteLen;
            buffer[i] ^= (byte)(key[ki >> 2] >> ((ki & 3) * 8));
        }
    }
}
