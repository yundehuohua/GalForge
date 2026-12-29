// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
using System.IO.Compression;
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
