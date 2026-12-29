// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
using System.Security.Cryptography;
using SkiaSharp;

namespace GalForge.Engines.Classic;

internal static class Wave6Batch4Helper
{
    internal static string NormalizeRelativePath(string raw)
    {
        Require(!string.IsNullOrWhiteSpace(raw), "Archive entry name is empty.");
        foreach (char ch in raw)
            Require(!char.IsControl(ch) && ch != ':', "Archive entry name contains invalid characters.");

        string normalized = raw.Replace('\\', '/');
        while (normalized.StartsWith('/'))
            normalized = normalized[1..];
        Require(normalized.Length > 0 && !Path.IsPathRooted(normalized), "Archive entry path must be relative.");

        string[] parts = normalized.Split('/');
        var clean = new List<string>(parts.Length);
        foreach (string part in parts)
        {
            Require(part.Length > 0 && part != "." && part != "..", "Archive entry path contains invalid segment.");
            clean.Add(part);
        }
        return string.Join('/', clean);
    }

    internal static bool TryNormalizeRelativePath(string raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        foreach (char ch in raw)
            if (char.IsControl(ch) || ch == ':') return false;

        string text = raw.Replace('\\', '/');
        while (text.StartsWith('/'))
            text = text[1..];
        if (text.Length == 0 || Path.IsPathRooted(text)) return false;

        string[] parts = text.Split('/');
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length == 0 || parts[i] is "." or "..") return false;
        }
        normalized = string.Join('/', parts);
        return true;
    }

    internal static string ReadCString(ReadOnlySpan<byte> data, int offset, int maxLen)
    {
        int len = Wave5Shared.ReadCStringLength(data, offset, maxLen);
        return len <= 0 ? string.Empty : NameLenient(data.Slice(offset, len));
    }

    internal static bool IsCleanAsciiOrSjisSegment(ReadOnlySpan<byte> bytes)
    {
        int end = bytes.IndexOf((byte)0);
        ReadOnlySpan<byte> raw = end < 0 ? bytes : bytes[..end];
        while (!raw.IsEmpty && raw[^1] == (byte)' ')
            raw = raw[..^1];
        if (raw.IsEmpty) return false;
        foreach (byte b in raw)
        {
            if (b < 0x20 || b == 0x7F || b is (byte)'/' or (byte)'\\' or (byte)':' or (byte)'*' or (byte)'?' or (byte)'"' or (byte)'<' or (byte)'>' or (byte)'|')
                return false;
        }
        try
        {
            string s = Sjis.GetString(raw);
            return !string.IsNullOrWhiteSpace(s) && !s.Any(char.IsControl);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    internal static byte[] EncodeRgbaPng(byte[] rgba, int width, int height, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var bitmap = new SKBitmap(info);
        Span<byte> dst = bitmap.GetPixelSpan();
        int srcStride = checked(width * 4);
        int dstStride = bitmap.RowBytes;
        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            rgba.AsSpan(y * srcStride, srcStride).CopyTo(dst.Slice(y * dstStride, srcStride));
        }
        using var pixmap = bitmap.PeekPixels();
        using var data = pixmap.Encode(SKEncodedImageFormat.Png, 100);
        Require(data is not null, "Failed to encode RGBA frame to PNG.");
        return data!.ToArray();
    }

    internal static byte[] ToLowerShiftJisBytes(string text)
    {
        byte[] bytes = Sjis.GetBytes(text);
        ToLowerShiftJisInPlace(bytes);
        return bytes;
    }

    internal static void ToLowerShiftJisInPlace(byte[] bytes)
    {
        for (int i = 0; i < bytes.Length; i++)
        {
            byte c = bytes[i];
            if (c is >= (byte)'A' and <= (byte)'Z')
                bytes[i] = (byte)(c + 0x20);
            else if ((c > 0x7F && c < 0xA1) || c > 0xDF)
                i++;
        }
    }

    internal static bool TryParseHexBytes(string? text, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(text)) return false;
        string trimmed = text.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[2..];
        trimmed = trimmed.Replace(" ", "").Replace("-", "");
        if (trimmed.Length == 0 || (trimmed.Length & 1) != 0) return false;
        try
        {
            bytes = Convert.FromHexString(trimmed);
            return bytes.Length > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    internal static bool IsStandardOneBitBmp(IBinarySource s)
    {
        if (s.Length < 0x3E) return false;
        return s.ReadUInt32LE(2) == s.Length &&
               s.ReadUInt32LE(0x0A) == 0x3E &&
               s.ReadUInt32LE(0x0E) == 40 &&
               s.ReadUInt16LE(0x1A) == 1;
    }

    internal sealed record SessionEntry(
        string Path,
        long Offset,
        long Size,
        long UnpackedSize,
        Func<OperationContext, byte[]>? Decode = null,
        Func<OperationContext, IBinarySource>? OpenSource = null);

    internal sealed class Batch4Session(
        ClassicFormat format,
        string sourceName,
        IBinarySource source,
        List<SessionEntry> entries,
        IBinarySource? companion = null,
        IReadOnlyDictionary<string, string>? metadata = null) : IArchiveSession
    {
        private int _disposed;
        public string FormatId => format.FormatId;
        public string EngineFamily => format.EngineFamily;
        public string SourceName => sourceName;
        public IReadOnlyDictionary<string, string> Metadata { get; } = metadata ?? new Dictionary<string, string>();

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            await Task.CompletedTask;
            for (int i = 0; i < entries.Count; i++)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                context.CancellationToken.ThrowIfCancellationRequested();
                var item = entries[i];
                yield return new ArchiveEntry(
                    new ArchiveEntryId(i),
                    item.Path,
                    item.Path,
                    item.Size,
                    item.UnpackedSize,
                    ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess);
            }
        }

        public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            context.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                Require(entryId.Value >= 0 && entryId.Value < entries.Count, "Invalid entry ID.");
                var item = entries[(int)entryId.Value];
                if (item.UnpackedSize > context.Limits.MaxExtractionBytes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Entry exceeds extraction budget.");
                IBinarySource result = item.OpenSource?.Invoke(context) ?? (item.Decode is null
                    ? (companion ?? source).Slice(item.Offset, item.Size)
                    : new MemoryBinarySource(item.Decode(context)));
                return ValueTask.FromResult(Result<IBinarySource>.Ok(result));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (UnauthorizedAccessException e)
            {
                return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.IoError, e.Message, sourceName));
            }
            catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
            {
                return ValueTask.FromResult(Failure<IBinarySource>(e, sourceName));
            }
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
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            if (companion is not null)
                await companion.DisposeAsync().ConfigureAwait(false);
            await source.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal enum XorMode
    {
        Repeating,
        Mask64K,
        Offset256
    }

    internal sealed class XorBinarySource : IBinarySource
    {
        private readonly IBinarySource _inner;
        private readonly byte[] _key;
        private readonly XorMode _mode;
        private readonly int _keyOffset;
        private readonly long _start;
        private readonly long _length;
        private int _disposed;

        public XorBinarySource(IBinarySource inner, byte[] key, XorMode mode, int keyOffset = 0, long start = 0, long? length = null)
        {
            _inner = inner;
            _key = key;
            _mode = mode;
            _keyOffset = keyOffset;
            long len = length ?? (inner.Length - start);
            Bounds(start, len, inner.Length);
            _start = start;
            _length = len;
        }

        public long Length => _length;

        public int ReadAt(long offset, Span<byte> destination)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (offset < 0 || offset >= _length || destination.IsEmpty) return 0;
            int maxRead = (int)Math.Min(destination.Length, _length - offset);
            long abs = checked(_start + offset);
            int read = _inner.ReadAt(abs, destination[..maxRead]);
            if (read <= 0 || _key.Length == 0) return read;
            switch (_mode)
            {
                case XorMode.Mask64K:
                    for (int i = 0; i < read; i++)
                        destination[i] ^= _key[(int)((abs + i) & 0xFFFF)];
                    break;
                case XorMode.Offset256:
                    for (int i = 0; i < read; i++)
                        destination[i] ^= _key[_keyOffset + (int)((abs + i) & 0xFF)];
                    break;
                default:
                    for (int i = 0; i < read; i++)
                        destination[i] ^= _key[(int)((abs + i) % _key.Length)];
                    break;
            }
            return read;
        }

        public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(ReadAt(offset, destination.Span));
        }

        public IBinarySource Slice(long offset, long length)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            Bounds(offset, length, _length);
            return new XorBinarySource(_inner.Slice(0, _inner.Length), _key, _mode, _keyOffset, checked(_start + offset), length);
        }

        public Stream OpenRead()
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            return new BinarySourceReadStream(this);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                _inner.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                return _inner.DisposeAsync();
            return ValueTask.CompletedTask;
        }
    }

    internal static void DecryptNs2Block(long blockPos, Span<byte> block, byte[] key)
    {
        if (key.Length < 96)
        {
            byte[] bn = new byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(bn, unchecked((int)(blockPos / 1024)));
            byte[] md5Hash = MD5.HashData(bn);
            byte[] sha1Hash = SHA1.HashData(bn);
            byte[] hmacKey = new byte[16];
            for (int i = 0; i < 16; i++)
                hmacKey[i] = (byte)(md5Hash[i] ^ sha1Hash[i]);
            byte[] hmacHash = HMACSHA512.HashData(hmacKey, key);

            byte[] map = new byte[256];
            for (int i = 0; i < 256; i++) map[i] = (byte)i;
            byte index = 0;
            int h = 0;
            for (int i = 0; i < 256; i++)
            {
                if (h == hmacHash.Length) h = 0;
                byte tmp = map[i];
                index = unchecked((byte)(tmp + hmacHash[h++] + index));
                map[i] = map[index];
                map[index] = tmp;
            }
            int i0 = 0, i1 = 0;
            for (int i = 0; i < 300; i++)
            {
                i0 = (i0 + 1) & 0xFF;
                byte tmp = map[i0];
                i1 = (i1 + tmp) & 0xFF;
                map[i0] = map[i1];
                map[i1] = tmp;
            }
            for (int i = 0; i < block.Length; i++)
            {
                i0 = (i0 + 1) & 0xFF;
                byte tmp = map[i0];
                i1 = (i1 + tmp) & 0xFF;
                map[i0] = map[i1];
                map[i1] = tmp;
                block[i] ^= map[(map[i0] + tmp) & 0xFF];
            }
            return;
        }

        byte[] seed = new byte[64];
        byte[] temp = new byte[32];
        for (int src = 0; src + 32 <= block.Length; src += 32)
        {
            int src2 = src + 16;
            block.Slice(src2, 16).CopyTo(seed.AsSpan(0, 16));
            key.AsSpan(0, 48).CopyTo(seed.AsSpan(16, 48));
            byte[] hash = MD5.HashData(seed);
            for (int j = 0; j < 16; j++)
                temp[j] = seed[j] = (byte)(hash[j] ^ block[src + j]);

            key.AsSpan(48, 48).CopyTo(seed.AsSpan(16, 48));
            hash = MD5.HashData(seed);
            for (int j = 0; j < 16; j++)
                temp[16 + j] = seed[j] = (byte)(hash[j] ^ block[src2 + j]);

            key.AsSpan(0, 48).CopyTo(seed.AsSpan(16, 48));
            hash = MD5.HashData(seed);
            temp.AsSpan(16, 16).CopyTo(block.Slice(src, 16));
            for (int j = 0; j < 16; j++)
                block[src2 + j] = (byte)(hash[j] ^ temp[j]);
        }
    }

    internal sealed class Ns2EncryptedBinarySource : IBinarySource
    {
        private const int BlockLength = 1024;
        private readonly IBinarySource _file;
        private readonly byte[] _key;
        private readonly long _start;
        private readonly long _length;
        private long _cachedBlockPos = -1;
        private int _cachedBlockLen;
        private readonly byte[] _blockBuf = new byte[BlockLength];
        private int _disposed;

        public Ns2EncryptedBinarySource(IBinarySource file, byte[] key, long start = 0, long? length = null)
        {
            _file = file;
            _key = key;
            long len = length ?? (file.Length - start);
            Bounds(start, len, file.Length);
            _start = start;
            _length = len;
        }

        public long Length => _length;

        public int ReadAt(long offset, Span<byte> destination)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (offset < 0 || offset >= _length || destination.IsEmpty) return 0;
            int maxRead = (int)Math.Min(destination.Length, _length - offset);
            int total = 0;
            long abs = checked(_start + offset);
            while (total < maxRead)
            {
                long blockPos = abs & ~(BlockLength - 1L);
                if (blockPos != _cachedBlockPos)
                {
                    int want = (int)Math.Min(BlockLength, _file.Length - blockPos);
                    if (want <= 0) break;
                    _file.ReadExactlyAt(blockPos, _blockBuf.AsSpan(0, want));
                    DecryptNs2Block(blockPos, _blockBuf.AsSpan(0, want), _key);
                    _cachedBlockPos = blockPos;
                    _cachedBlockLen = want;
                }
                int srcOff = (int)(abs & (BlockLength - 1L));
                int avail = _cachedBlockLen - srcOff;
                if (avail <= 0) break;
                int copy = Math.Min(maxRead - total, avail);
                _blockBuf.AsSpan(srcOff, copy).CopyTo(destination.Slice(total, copy));
                total += copy;
                abs += copy;
            }
            return total;
        }

        public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(ReadAt(offset, destination.Span));
        }

        public IBinarySource Slice(long offset, long length)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            Bounds(offset, length, _length);
            return new Ns2EncryptedBinarySource(_file.Slice(0, _file.Length), _key, checked(_start + offset), length);
        }

        public Stream OpenRead()
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            return new BinarySourceReadStream(this);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                _file.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                return _file.DisposeAsync();
            return ValueTask.CompletedTask;
        }
    }

    internal static void ReadAbmStream24(ReadOnlySpan<byte> src, int srcStart, byte[] output, int totalLength, CancellationToken ct)
    {
        int p = srcStart;
        int dst = 0;
        while (dst < totalLength)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            Require(p < src.Length, "Truncated ABM 24-bit stream.");
            int v = src[p++];
            if (v == 0)
            {
                Require(p < src.Length, "Truncated ABM 24-bit skip count.");
                int count = src[p++];
                if (count == 0) continue;
                dst = Math.Min(totalLength, dst + count);
            }
            else if (v == 0xFF)
            {
                Require(p < src.Length, "Truncated ABM 24-bit run count.");
                int count = src[p++];
                if (count == 0) continue;
                count = Math.Min(count, totalLength - dst);
                Require(p + count <= src.Length, "Truncated ABM 24-bit literal run.");
                src.Slice(p, count).CopyTo(output.AsSpan(dst, count));
                p += count;
                dst += count;
            }
            else
            {
                Require(p < src.Length, "Truncated ABM 24-bit value.");
                output[dst++] = src[p++];
            }
        }
    }

    internal static void ReadAbmStream32(ReadOnlySpan<byte> src, ref int p, byte[] output, int totalLength, CancellationToken ct)
    {
        int dst = 0;
        int component = 0;
        while (dst < totalLength)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            Require(p < src.Length, "Truncated ABM 32-bit stream.");
            byte v = src[p++];
            if (v == 0)
            {
                Require(p < src.Length, "Truncated ABM 32-bit skip count.");
                int count = src[p++];
                if (count == 0) continue;
                for (int i = 0; i < count && dst < totalLength; i++)
                {
                    dst++;
                    if (++component == 3)
                    {
                        dst++;
                        component = 0;
                    }
                }
            }
            else if (v == 0xFF)
            {
                Require(p < src.Length, "Truncated ABM 32-bit run count.");
                int count = src[p++];
                if (count == 0) continue;
                for (int i = 0; i < count && dst < totalLength; i++)
                {
                    Require(p < src.Length, "Truncated ABM 32-bit literal run.");
                    output[dst++] = src[p++];
                    if (++component == 3)
                    {
                        if (dst < totalLength) output[dst++] = 0xFF;
                        component = 0;
                    }
                }
            }
            else
            {
                Require(p < src.Length, "Truncated ABM 32-bit alpha pixel.");
                output[dst++] = src[p++];
                if (++component == 3)
                {
                    if (dst < totalLength) output[dst++] = v;
                    component = 0;
                }
            }
        }
    }

    internal static void ReadAbmStream8(ReadOnlySpan<byte> src, int srcStart, byte[] output, byte[] alpha, CancellationToken ct)
    {
        int p = srcStart;
        int dst = 0;
        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            Require(p < src.Length, "Truncated ABM 8-bit stream.");
            byte rle = src[p++];
            if (rle == 0)
            {
                Require(p < src.Length, "Truncated ABM 8-bit skip count.");
                int skip = src[p++];
                dst = Math.Min(output.Length, dst + skip);
            }
            else if (rle != 0xFF)
            {
                Require(p < src.Length, "Truncated ABM 8-bit alpha pixel.");
                output[dst] = src[p++];
                alpha[dst] = rle;
                dst++;
            }
            else
            {
                Require(p < src.Length, "Truncated ABM 8-bit run count.");
                int count = Math.Min(src[p++], output.Length - dst);
                Require(p + count <= src.Length, "Truncated ABM 8-bit literal run.");
                src.Slice(p, count).CopyTo(output.AsSpan(dst, count));
                alpha.AsSpan(dst, count).Fill(0xFF);
                p += count;
                dst += count;
            }
        }
    }

    internal static (int X, int Y, int W, int H, byte[] Bgra) ReadAbmV2Frame(
        ReadOnlySpan<byte> src,
        int offset,
        ResourceLimits limits,
        CancellationToken ct)
    {
        Require(offset >= 0 && offset + 17 <= src.Length, "Truncated ABM v2 frame header.");
        int fx = I32(src, offset);
        int fy = I32(src, offset + 4);
        int fw = I32(src, offset + 8);
        int fh = I32(src, offset + 12);
        Require(fx >= 0 && fy >= 0 && fw > 0 && fh > 0, "Invalid ABM v2 frame bounds.");
        int totalLen = Pixels(fw, fh, limits);
        byte[] output = new byte[totalLen];
        int p = offset + 17; // Skip 16-byte rect + 1-byte position number.
        ReadAbmStream32(src, ref p, output, totalLen, ct);
        return (fx, fy, fw, fh, output);
    }

    internal static void BlitAbmFrame(byte[] canvasBgra, int canvasW, int canvasH, int fx, int fy, int fw, int fh, byte[] frameBgra)
    {
        if (fx >= canvasW || fy >= canvasH) return;
        int copyW = Math.Min(fw, canvasW - fx);
        int copyH = Math.Min(fh, canvasH - fy);
        int lineBytes = copyW * 4;
        int srcStride = fw * 4;
        int dstStride = canvasW * 4;
        int left = fx * 4;
        for (int y = 0; y < copyH; y++)
            Buffer.BlockCopy(frameBgra, y * srcStride, canvasBgra, (fy + y) * dstStride + left, lineBytes);
    }

    internal static byte[] Bgr24ToRgba(byte[] bgr, int width, int height)
    {
        byte[] rgba = new byte[checked(width * height * 4)];
        int count = width * height;
        for (int i = 0; i < count; i++)
        {
            int s = i * 3;
            int d = i * 4;
            rgba[d] = bgr[s + 2];
            rgba[d + 1] = bgr[s + 1];
            rgba[d + 2] = bgr[s];
            rgba[d + 3] = 255;
        }
        return rgba;
    }

    internal static byte[] Bgra32ToRgba(byte[] bgra)
    {
        byte[] rgba = new byte[bgra.Length];
        for (int i = 0; i + 3 < bgra.Length; i += 4)
        {
            rgba[i] = bgra[i + 2];
            rgba[i + 1] = bgra[i + 1];
            rgba[i + 2] = bgra[i];
            rgba[i + 3] = bgra[i + 3];
        }
        return rgba;
    }
}
