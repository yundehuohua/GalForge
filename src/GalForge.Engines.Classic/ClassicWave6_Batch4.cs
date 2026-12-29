// Format references (MIT): GARbro / GARbro-Mod ArcFormats for Leaf (A, AM, AR2, LEAFPACK, SDAT, TEX),
// LiLiM (ABM, FGA, IMG), MAGES (GTF, LAY, BIN pair, BIN image), Malie (LIBU), NScripter (NS2),
// NekoPack (NEKOPACK DAT), NeXAS (TPF), Nitroplus (PAK, NPA-SG), and Minato (DAT CRC32).
using System.Numerics;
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

// 1. Leaf A (ref ArcFormats/Leaf/ArcA.cs) — 2-byte 0xAF1E header (STRUCTURAL)
public sealed class LeafAArchiveFormat()
    : ClassicArchive("archive.leaf.a", "Leaf A", "Leaf", ".a")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 4 + 0x20 || l.MaxProbeBytes < 4 + 0x20) return false;
        if (s.ReadUInt16LE(0) != 0xAF1E) return false;
        int count = s.ReadUInt16LE(2);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * 0x20;
        if (indexBytes > l.MaxIndexBytes || 4L + indexBytes > s.Length) return false;

        byte[] first = Bytes(s, 4, 0x20, 0x20);
        if (!Wave6Batch4Helper.IsCleanAsciiOrSjisSegment(first.AsSpan(0, 0x17))) return false;
        byte key = first[0x17];
        long size = U32(first, 0x18);
        long off = 4L + indexBytes + U32(first, 0x1C);
        if (key != 0 && size < 4) return false;
        return off >= 4L + indexBytes && checked(off + size) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt16LE(2), c.Limits.MaxEntryCount);
        long indexBytes = Size((long)count * 0x20, c.Limits.MaxIndexBytes);
        long baseOff = 4L + indexBytes;
        byte[] table = Bytes(s, 4, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x20;
            string entryName = Wave6Batch4Helper.ReadCString(table, p, 0x17);
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName), "Invalid Leaf A entry name.");
            byte key = table[p + 0x17];
            long size = U32(table, p + 0x18);
            long off = checked(baseOff + U32(table, p + 0x1C));
            Bounds(off, size, s.Length);
            if (key == 0)
            {
                yield return new(safeName, off, size);
                continue;
            }
            Require(size >= 4, "Truncated Leaf A packed entry.");
            long unpacked = s.ReadUInt32LE(off);
            yield return new(safeName, off, size, unpacked, ctx =>
            {
                long budget = ctx.Limits.MaxMemoryCacheBytes;
                Size(checked(size - 4 + unpacked), budget);
                byte[] packed = Bytes(s, off + 4, size - 4, budget, ctx.CancellationToken);
                byte[] data = Wave2.Lzss(packed, (int)unpacked, cancellationToken: ctx.CancellationToken);
                if (key is >= 0x7F and <= 0x89 && data.Length > 0x20)
                {
                    uint width = U32(data, 0);
                    uint height = U32(data, 4);
                    ulong imageSize = (ulong)width * height;
                    int type = U16(data, 0x10);
                    int bits = U16(data, 0x12);
                    if (type == 1 && bits == 0x20 && imageSize > 0 && imageSize <= (ulong)((data.Length - 0x20) / 4))
                    {
                        byte k = (byte)(key & 0xF);
                        byte r = 0, g = 0, b = 0;
                        int dst = 0x20;
                        for (ulong px = 0; px < imageSize; px++)
                        {
                            byte a = data[dst + 3];
                            b = unchecked((byte)(b + data[dst] + a - k));
                            g = unchecked((byte)(g + data[dst + 1] + a - k));
                            r = unchecked((byte)(r + data[dst + 2] + a - k));
                            data[dst++] = b;
                            data[dst++] = g;
                            data[dst++] = r;
                            data[dst++] = 0;
                        }
                    }
                }
                return data;
            });
        }
    }
}

// 2. Leaf AM (ref ArcFormats/Leaf/ArcAM.cs, Wave6Schemes "AM/Leaf")
public sealed class LeafAmArchiveFormat()
    : ClassicArchive("archive.leaf.am", "Leaf AM", "Leaf", ".am")
{
    private static readonly Lazy<byte[]?> DecryptTable = new(() =>
        Wave6Schemes.GetBytesProperty("AM/Leaf", "DecryptTable"));

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 18 || l.MaxProbeBytes < 9 || !Magic(s, "am00"u8)) return false;
        long indexSize = s.ReadUInt32LE(4);
        return indexSize >= 10 && indexSize <= l.MaxIndexBytes && checked(9L + indexSize) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int indexSize = Size(s.ReadUInt32LE(4), c.Limits.MaxIndexBytes);
        byte key = s.ReadUInt8(8);
        byte[] index = Bytes(s, 9, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0; i < index.Length; i++)
            index[i] ^= key;

        long baseOff = 9L + indexSize;
        int pos = 0;
        byte[]? table = DecryptTable.Value;
        bool useTable = table is { Length: >= 0x10000 };
        while (pos < index.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int end = Array.IndexOf<byte>(index, 0, pos);
            Require(end > pos, "Invalid Leaf AM entry name.");
            string entryName = Sjis.GetString(index, pos, end - pos);
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName), "Invalid Leaf AM entry path.");
            pos = end + 1;
            Require(pos + 8 <= index.Length, "Truncated Leaf AM entry metadata.");
            long off = checked(baseOff + U32(index, pos));
            long size = U32(index, pos + 4);
            pos += 8;
            Bounds(off, size, s.Length);
            if (!useTable)
            {
                yield return new(safeName, off, size);
            }
            else
            {
                byte[] capturedTable = table!;
                yield return new(safeName, off, size, size,
                    OpenSource: _ => new Wave6Batch4Helper.XorBinarySource(
                        s.Slice(off, size), capturedTable, Wave6Batch4Helper.XorMode.Mask64K));
            }
        }
    }
}

// 3. Leaf AR2 (ref ArcFormats/Leaf/ArcAR2.cs)
public sealed class LeafAr2ArchiveFormat()
    : ClassicArchive("archive.leaf.ar2", "Leaf AR2", "Leaf", ".ar2")
{
    private static readonly byte[] DefaultKey =
    [
        0x1D, 0x4F, 0xA2, 0x33, 0x2D, 0x17, 0x56, 0xBB, 0xCE, 0xF2, 0xC6, 0xDD, 0x01, 0x62, 0x88, 0x51,
        0x21, 0xF2, 0xD3, 0x2C, 0xC7, 0xF3, 0xC4, 0x36, 0x01, 0xC3, 0x43, 0x39, 0x00, 0x91, 0x35, 0x7E,
        0x9B, 0x00, 0x21, 0xE9, 0x7F, 0x46, 0x61, 0xC8, 0x5B, 0x75, 0x15, 0x55, 0x45, 0xC9, 0x67, 0x98,
        0xF8, 0x0B, 0x1C, 0x8F, 0x6C, 0x40, 0x4F, 0x4B, 0xA4, 0xF5, 0xB3, 0x5E, 0xEF, 0x08, 0x42, 0x7C,
        0xDE, 0x9E, 0xCE, 0x13, 0xE2, 0xE2, 0xD4, 0x91, 0x7A, 0xC6, 0x9A, 0x40, 0x52, 0xDB, 0x7A, 0x2E,
        0x5F, 0xBA, 0x64, 0xC9, 0xB4, 0x61, 0x38, 0xBC, 0x0D, 0xFF, 0x31, 0x56, 0x2D, 0xAA, 0x38, 0xBD,
        0x44, 0xF8, 0xAD, 0x6A, 0x40, 0xD7, 0x58, 0x23, 0x36, 0xF9, 0x23, 0xFC, 0x07, 0x33, 0xA5, 0xDD,
        0xA7, 0x10, 0xFA, 0x32, 0x73, 0x23, 0x99, 0x7A, 0xBB, 0x24, 0xEF, 0x92, 0xDE, 0x51, 0x6E, 0x7C,
        0x91, 0x8B, 0x8E, 0x7A, 0x66, 0x2A, 0x06, 0x39, 0x60, 0x48, 0x9B, 0x6B, 0x03, 0x3D, 0xFF, 0x8F,
        0xC6, 0x48, 0x8F, 0x70, 0xB1, 0xCA, 0x34, 0x72, 0xF7, 0xF8, 0xFA, 0xB6, 0x49, 0xE3, 0x63, 0x52,
        0x00, 0x73, 0xFF, 0xE7, 0xD5, 0x90, 0x32, 0x1B, 0x87, 0xF1, 0xA0, 0xF8, 0xF1, 0xE2, 0x76, 0x46,
        0xFE, 0x32, 0x15, 0x7E, 0x1A, 0x7D, 0x60, 0x75, 0x0A, 0xF6, 0x54, 0xE3, 0x02, 0xCC, 0x48, 0x19,
        0xF6, 0x5F, 0xDD, 0xB9, 0x56, 0x05, 0xA2, 0xEE, 0x98, 0x50, 0x4C, 0x43, 0x23, 0x48, 0xBD, 0xD8,
        0xF0, 0xA5, 0x11, 0x7F, 0x52, 0xDE, 0x07, 0xC5, 0x93, 0x82, 0x0D, 0x9A, 0xCC, 0x64, 0x7E, 0x7E,
        0x63, 0x04, 0x1B, 0x54, 0xE1, 0xCE, 0x59, 0x79, 0x6E, 0xB3, 0x79, 0x31, 0xC9, 0xC6, 0x79, 0x01,
        0xBD, 0xCE, 0xF4, 0x5F, 0x0E, 0xDE, 0x9D, 0x82, 0x2A, 0x8D, 0xAC, 0x74, 0x35, 0x58, 0x69, 0x5D,
        0x61, 0x7A, 0x1C, 0x3B, 0x16, 0x3E, 0xE4, 0x8E, 0x83, 0xE6, 0xDB, 0x89, 0x08, 0x1D, 0x93, 0xF6,
        0x95, 0x39, 0xE0, 0xB7, 0x13, 0x81, 0x17, 0xAB, 0xF8, 0x8D, 0x17, 0x05, 0x4C, 0x4E, 0x1F, 0xC7,
        0x4D, 0xCC, 0xB1, 0xC1, 0x61, 0x40, 0xB7, 0x69, 0xEF, 0xE7, 0x33, 0x56, 0xF8, 0x0B, 0x71, 0x3F,
        0xBB, 0x2D, 0xB9, 0xB5, 0xC5, 0x99, 0xE4, 0x78, 0x5C, 0x41, 0xB0, 0x9B, 0x1B, 0xFD, 0xD0, 0x37,
        0x11, 0xBB, 0xE3, 0x7B, 0x76, 0x81, 0x66, 0xD7, 0x03, 0xC9, 0xCC, 0x59, 0x0E, 0x01, 0x03, 0xF7,
        0x7C, 0x53, 0xD8, 0x9C, 0x3E, 0xB2, 0xE2, 0x04, 0xDA, 0x69, 0x1D, 0xFE, 0xDD, 0xB0, 0x02, 0x90,
        0x57, 0x6B, 0x42, 0x35, 0x38, 0xDF, 0x33, 0xA2, 0x10, 0xA5, 0x94, 0x49, 0x2D, 0x3C, 0x33, 0x70,
        0x33, 0x22, 0x2A, 0x12, 0x3B, 0x29, 0xF6, 0xD2, 0x40, 0x53, 0x09, 0x93, 0x8A, 0x9A, 0x8C, 0x2B,
        0xAA, 0x5C, 0xB3, 0x3F, 0x4B, 0x3D, 0x85, 0xC5, 0x8D, 0x69, 0xF1, 0x37, 0x8A, 0x64, 0xD5, 0x30,
        0x94, 0xFD, 0xDF, 0x9E, 0x5B, 0x34, 0x3C, 0x44, 0xD0, 0x74, 0x13, 0xA2, 0x43, 0xEC, 0xF8, 0x6D,
        0xE0, 0xBE, 0xB7, 0x9E, 0x5E, 0x67, 0x70, 0x76, 0x85, 0x90, 0xFE, 0x66, 0x0E, 0xCC, 0x94, 0x7B,
        0xE3, 0x07, 0x63, 0xBC, 0x6D, 0x13, 0x27, 0xFA, 0xC1, 0xAB, 0x65, 0x01, 0xA2, 0xB9, 0xD6, 0x40,
        0x11, 0x95, 0xAB, 0x97, 0xCE, 0x3A, 0x57, 0xC0, 0x82, 0x84, 0xC9, 0xC5, 0x45, 0xE0, 0x82, 0xCB,
        0x5B, 0xD9, 0xF3, 0x02, 0x4E, 0x99, 0xA0, 0x7F, 0xBF, 0xF1, 0x25, 0x85, 0xEF, 0x88, 0xA7, 0xA9,
        0x38, 0x25, 0xAC, 0xD0, 0x04, 0x8A, 0x15, 0x9E, 0x82, 0x12, 0x79, 0xD3, 0x20, 0xB2, 0x11, 0x13,
        0xF3, 0x17, 0x14, 0x34, 0x67, 0x8D, 0xF1, 0xD3, 0x22, 0x1F, 0xC8, 0xC5, 0x51, 0x25, 0xD9, 0x27
    ];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 8 + 15 || l.MaxProbeBytes < 9 || !Magic(s, "ar21"u8)) return false;
        int count = s.ReadInt32LE(4);
        if (count <= 0 || count > l.MaxEntryCount || 8L + (long)count * 13L > s.Length) return false;
        int nameLen = s.ReadUInt8(8);
        return nameLen > 0 && 9L + (long)nameLen * 2L + 12L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        long pos = 8;
        var rawEntries = new List<(string Name, long RelOff, long Size, byte Key)>(Math.Min(count, 4096));
        byte[] nameBuf = new byte[510];
        byte[] metaBuf = new byte[12];
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(pos, 1, s.Length);
            byte nameLen = s.ReadUInt8(pos++);
            Require(nameLen > 0, "Empty Leaf AR2 entry name.");
            int byteLen = nameLen * 2;
            Size(pos + byteLen + 12L - 8L, c.Limits.MaxIndexBytes);
            Bounds(pos, byteLen + 12L, s.Length);
            s.ReadExactlyAt(pos, nameBuf.AsSpan(0, byteLen));
            for (int j = 0; j < byteLen; j += 2)
                nameBuf[j] ^= nameLen;
            string entryName = Encoding.Unicode.GetString(nameBuf, 0, byteLen);
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName), "Invalid Leaf AR2 entry path.");
            pos += byteLen;
            s.ReadExactlyAt(pos, metaBuf);
            rawEntries.Add((safeName, U32(metaBuf, 0), U32(metaBuf, 4), metaBuf[8]));
            pos += 12;
        }
        long baseOff = pos;
        foreach (var e in rawEntries)
        {
            long absOff = checked(baseOff + e.RelOff);
            Bounds(absOff, e.Size, s.Length);
            byte keyPos = e.Key;
            yield return new(e.Name, absOff, e.Size, e.Size,
                OpenSource: _ => new Wave6Batch4Helper.XorBinarySource(
                    s.Slice(absOff, e.Size), DefaultKey, Wave6Batch4Helper.XorMode.Offset256, keyPos));
        }
    }
}

// 4. Leaf LEAFPACK (ref ArcFormats/Leaf/ArcLEAF.cs, Wave6Schemes "PAK/LEAF")
public sealed class LeafPackArchiveFormat()
    : ClassicArchive("archive.leaf.pak", "Leaf LEAFPACK", "Leaf", ".pak")
{
    private static readonly byte[] DefaultKey =
        [0x71, 0x48, 0x6A, 0x55, 0x9F, 0x13, 0x58, 0xF7, 0xD1, 0x7C, 0x3E];

    private static readonly Lazy<List<byte[]>> BuiltInKeys = new(LoadKeys);

    private static List<byte[]> LoadKeys()
    {
        var keys = new List<byte[]>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement el in Wave6Schemes.GetObjectValues("PAK/LEAF", "KnownSchemes"))
        {
            byte[]? key = Wave6Schemes.DecodeBase64(el);
            if (key is { Length: > 0 } && seen.Add(Convert.ToHexString(key)))
                keys.Add(key);
        }
        if (seen.Add(Convert.ToHexString(DefaultKey)))
            keys.Add(DefaultKey);
        return keys;
    }

    private static void SubtractKey(byte[] data, byte[] key)
    {
        for (int i = 0; i < data.Length; i++)
            data[i] = unchecked((byte)(data[i] - key[i % key.Length]));
    }

    private static bool TryParseEmbedded(IBinarySource s, ResourceLimits l, out List<(string Name, long Off, long Size)> entries, out byte[] key)
    {
        entries = [];
        key = [];
        long size = s.Length;
        if (size < 0x1C) return false;
        int keyLen = s.ReadUInt8(size - 1);
        int count = s.ReadInt16LE(size - 3);
        if (keyLen <= 0 || count <= 0 || count > l.MaxEntryCount) return false;
        long indexSize = (long)count * 0x18;
        long indexOffset = size - 3 - indexSize;
        long keyEnd = 8L + keyLen;
        if (indexSize > l.MaxIndexBytes || indexOffset < keyEnd) return false;

        byte[] candidateKey = Bytes(s, 8, keyLen, 255);
        byte[] index = Bytes(s, indexOffset, indexSize, l.MaxIndexBytes);
        SubtractKey(index, candidateKey);

        var list = new List<(string, long, long)>(count);
        long prevEnd = keyEnd;
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x18;
            if (!Wave6Batch4Helper.IsCleanAsciiOrSjisSegment(index.AsSpan(p, 8))) return false;
            string baseName = Wave6Batch4Helper.ReadCString(index, p, 8).TrimEnd();
            string ext = Wave6Batch4Helper.ReadCString(index, p + 8, 3).TrimEnd();
            string fullName = string.IsNullOrWhiteSpace(ext) ? baseName : Path.ChangeExtension(baseName, ext);
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(fullName, out string safeName)) return false;

            uint off = U32(index, p + 0x0C);
            uint entrySize = U32(index, p + 0x10);
            uint end = U32(index, p + 0x14);
            if (off < prevEnd || (long)off + entrySize != end || end > indexOffset) return false;
            prevEnd = end;
            list.Add((safeName, off, entrySize));
        }
        if (list.Count == 0) return false;
        entries = list;
        key = candidateKey;
        return true;
    }

    private static bool TryParseClassicWithKey(byte[] rawIndex, int count, long dataEnd, byte[] candidateKey, out List<(string Name, long Off, long Size)> entries)
    {
        entries = [];
        byte[] index = (byte[])rawIndex.Clone();
        SubtractKey(index, candidateKey);

        var list = new List<(string, long, long)>(count);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x18;
            if (!Wave6Batch4Helper.IsCleanAsciiOrSjisSegment(index.AsSpan(p, 8))) return false;
            string baseName = Wave6Batch4Helper.ReadCString(index, p, 8).TrimEnd();
            string ext = Wave6Batch4Helper.ReadCString(index, p + 8, 3).TrimEnd();
            if (ext.Length > 0 && !Wave6Batch4Helper.IsCleanAsciiOrSjisSegment(index.AsSpan(p + 8, 3))) return false;
            string fullName = string.IsNullOrWhiteSpace(ext) ? baseName : Path.ChangeExtension(baseName, ext);
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(fullName, out string safeName)) return false;

            long off = U32(index, p + 0x0C);
            long entrySize = U32(index, p + 0x10);
            if (off < 10 || checked(off + entrySize) > dataEnd) return false;
            list.Add((safeName, off, entrySize));
        }
        if (list.Count == 0) return false;
        entries = list;
        return true;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x1C || l.MaxProbeBytes < 10 || !Magic(s, "LEAFPACK"u8)) return false;
        if (TryParseEmbedded(s, l, out _, out _)) return true;
        int count = s.ReadInt16LE(8);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexSize = (long)count * 0x18;
        return indexSize <= l.MaxIndexBytes && indexSize + 10 <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        if (TryParseEmbedded(s, c.Limits, out var embEntries, out byte[] embKey))
        {
            foreach (var e in embEntries)
            {
                long off = e.Off, sz = e.Size;
                byte[] k = embKey;
                yield return new(e.Name, off, sz, sz, ctx =>
                {
                    byte[] data = Bytes(s, off, sz, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    SubtractKey(data, k);
                    return data;
                });
            }
            yield break;
        }

        int count = Size(s.ReadInt16LE(8), c.Limits.MaxEntryCount);
        long indexSize = Size((long)count * 0x18, c.Limits.MaxIndexBytes);
        long dataEnd = s.Length - indexSize;
        Require(dataEnd >= 10, "Invalid Leaf LEAFPACK index.");
        byte[] rawIndex = Bytes(s, dataEnd, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);

        List<(string Name, long Off, long Size)>? entries = null;
        byte[]? resolvedKey = null;
        string? callerKeyText = Key(c, "leaf_key");
        if (callerKeyText is not null)
        {
            Require(Wave6Batch4Helper.TryParseHexBytes(callerKeyText, out byte[] callerKey), "Invalid leaf_key (expected hex bytes).");
            if (TryParseClassicWithKey(rawIndex, count, dataEnd, callerKey, out var parsed))
            {
                entries = parsed;
                resolvedKey = callerKey;
            }
            else
            {
                throw Protected(false, "leaf_key");
            }
        }
        else
        {
            foreach (byte[] candidate in BuiltInKeys.Value)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                if (TryParseClassicWithKey(rawIndex, count, dataEnd, candidate, out var parsed))
                {
                    entries = parsed;
                    resolvedKey = candidate;
                    break;
                }
            }
            if (entries is null || resolvedKey is null)
                throw Protected(true, "leaf_key");
        }

        foreach (var e in entries)
        {
            long off = e.Off, sz = e.Size;
            byte[] k = resolvedKey;
            yield return new(e.Name, off, sz, sz, ctx =>
            {
                byte[] data = Bytes(s, off, sz, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                SubtractKey(data, k);
                return data;
            });
        }
    }
}

// 5. Leaf SDAT (ref ArcFormats/Leaf/ArcSDAT.cs)
public sealed class LeafSdatArchiveFormat()
    : ClassicArchive("archive.leaf.sdat", "Leaf SDAT", "Leaf", ".sdat", ".dat")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x30 || l.MaxProbeBytes < 0x14 || !Magic(s, "Filename    "u8)) return false;
        long fnSize = s.ReadUInt32LE(0x0C);
        if (fnSize < 0x16 || fnSize > l.MaxIndexBytes || fnSize >= s.Length) return false;
        long packStart = (fnSize + 7L) & ~7L;
        if (packStart + 0x14 > s.Length || !Magic(s, "Pack        "u8, packStart)) return false;
        long firstNameOff = 0x10L + s.ReadUInt32LE(0x10);
        if (firstNameOff <= 0x10 || firstNameOff >= fnSize || ((firstNameOff - 0x10) & 3) != 0) return false;
        long fnCount = (firstNameOff - 0x10) / 4;
        long packCount = s.ReadUInt32LE(packStart + 0x10);
        return fnCount > 0 && fnCount == packCount && fnCount <= l.MaxEntryCount &&
               checked(packStart + 0x14L + packCount * 8L) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int fnSize = Size(s.ReadUInt32LE(0x0C), c.Limits.MaxIndexBytes);
        byte[] fnBuf = Bytes(s, 0, fnSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        long firstNameOff = 0x10L + U32(fnBuf, 0x10);
        Require(firstNameOff > 0x10 && firstNameOff < fnSize && ((firstNameOff - 0x10) & 3) == 0, "Invalid SDAT filename section.");
        int count = Size((firstNameOff - 0x10) / 4, c.Limits.MaxEntryCount);

        long packStart = (fnSize + 7L) & ~7L;
        Require(packStart + 0x14L <= s.Length && Magic(s, "Pack        "u8, packStart), "Missing SDAT Pack section.");
        Require(s.ReadUInt32LE(packStart + 0x10) == count, "Mismatched SDAT entry count.");
        long packTableBytes = Size((long)count * 8L, checked(c.Limits.MaxIndexBytes - fnSize));
        byte[] packBuf = Bytes(s, packStart + 0x14, packTableBytes, c.Limits.MaxIndexBytes, c.CancellationToken);

        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            long nameOff = 0x10L + U32(fnBuf, 0x10 + i * 4);
            Require(nameOff >= firstNameOff && nameOff < fnSize, "Invalid SDAT filename offset.");
            int end = Array.IndexOf<byte>(fnBuf, 0, (int)nameOff, fnSize - (int)nameOff);
            int nameLen = end < 0 ? fnSize - (int)nameOff : end - (int)nameOff;
            string entryName = Utf8.GetString(fnBuf, (int)nameOff, nameLen);
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName), "Invalid SDAT entry path.");
            long off = U32(packBuf, i * 8);
            long size = U32(packBuf, i * 8 + 4);
            Bounds(off, size, s.Length);
            yield return new(safeName, off, size);
        }
    }
}

// 6. Leaf TEX (ref ArcFormats/Leaf/ArcTEX.cs)
public sealed class LeafTexArchiveFormat()
    : ClassicArchive("archive.leaf.tex", "Leaf TEX", "Leaf", ".tex")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x48 || l.MaxProbeBytes < 0x10 || !Magic(s, "TEX PACK0.02"u8)) return false;
        int count = s.ReadInt32LE(12);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * 0x28;
        if (indexBytes > l.MaxIndexBytes || 0x20L + indexBytes > s.Length) return false;
        byte[] first = Bytes(s, 0x20, 0x28, 0x28);
        if (!Wave6Batch4Helper.IsCleanAsciiOrSjisSegment(first.AsSpan(0, 0x20))) return false;
        long off = 0x20L + indexBytes + U32(first, 0x20);
        long size = U32(first, 0x24);
        return checked(off + size) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(12), c.Limits.MaxEntryCount);
        long indexBytes = Size((long)count * 0x28, c.Limits.MaxIndexBytes);
        long baseOff = 0x20L + indexBytes;
        byte[] table = Bytes(s, 0x20, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x28;
            string entryName = Wave6Batch4Helper.ReadCString(table, p, 0x20);
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName), "Invalid Leaf TEX entry name.");
            long off = checked(baseOff + U32(table, p + 0x20));
            long size = U32(table, p + 0x24);
            Bounds(off, size, s.Length);
            yield return new(safeName, off, size);
        }
    }
}

// 7. LiLiM Multi-frame ABM (ref ArcFormats/Lilim/ArcABM.cs) — STRUCTURAL
public sealed class LilimAbmArchiveFormat()
    : ClassicArchive("archive.lilim.abm", "LiLiM ABM Multi-Frame", "LiLiM", ".abm")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x46 || l.MaxProbeBytes < 0x46 || !Magic(s, "BM"u8)) return false;
        int type = (sbyte)s.ReadUInt8(0x1C);
        if (type is not (1 or 2)) return false;
        if (type == 1 && Wave6Batch4Helper.IsStandardOneBitBmp(s)) return false;
        int count = s.ReadInt16LE(0x3A);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long tableBytes = (long)count * 4L;
        if (tableBytes > l.MaxIndexBytes || 0x42L + tableBytes >= s.Length) return false;
        uint w = s.ReadUInt32LE(0x12);
        uint h = s.ReadUInt32LE(0x16);
        if (w == 0 || h == 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        if ((long)w * h * 4L > l.MaxDecodedImageBytes) return false;
        long firstOff = s.ReadUInt32LE(0x42);
        if (firstOff < 0x42L + tableBytes || firstOff >= s.Length) return false;
        if (type == 1 && checked(firstOff + (long)w * h * 3L) > s.Length) return false;
        long prev = firstOff;
        for (int i = 1; i < count; i++)
        {
            long offPos = 0x42 + i * 4L;
            if (offPos + 4L > l.MaxProbeBytes) break;
            long next = s.ReadUInt32LE(offPos);
            if (next <= prev || next >= s.Length) return false;
            prev = next;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int type = (sbyte)s.ReadUInt8(0x1C);
        int count = Size(s.ReadInt16LE(0x3A), c.Limits.MaxEntryCount);
        int w = Size(s.ReadUInt32LE(0x12), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(0x16), c.Limits.MaxImageDimension);
        int bgraLen = Pixels(w, h, c.Limits);
        byte[] offsetTable = Bytes(s, 0x42, (long)count * 4L, c.Limits.MaxIndexBytes);
        long baseOff = U32(offsetTable, 0);
        string baseName = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "frame";

        for (int i = 0; i < count; i++)
        {
            long start = U32(offsetTable, i * 4);
            long end = i + 1 < count ? U32(offsetTable, (i + 1) * 4) : s.Length;
            Require(end > start && end <= s.Length, "Invalid ABM frame offset table.");
            long frameSize = end - start;
            int frameIdx = i;
            yield return new($"{baseName}#{i:D4}.png", start, frameSize, bgraLen, ctx =>
            {
                byte[] full = Bytes(s, 0, s.Length, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                if (type == 1)
                {
                    int bgrLen = checked(w * h * 3);
                    Bounds(baseOff, bgrLen, full.Length);
                    byte[] bgr = new byte[bgrLen];
                    Buffer.BlockCopy(full, (int)baseOff, bgr, 0, bgrLen);
                    if (frameIdx != 0)
                        Wave6Batch4Helper.ReadAbmStream24(full, (int)start, bgr, bgrLen, ctx.CancellationToken);
                    byte[] rgba = Wave6Batch4Helper.Bgr24ToRgba(bgr, w, h);
                    return Wave6Batch4Helper.EncodeRgbaPng(rgba, w, h, ctx.CancellationToken);
                }
                else
                {
                    byte[] canvas = new byte[bgraLen];
                    var baseFrame = Wave6Batch4Helper.ReadAbmV2Frame(full, (int)baseOff, ctx.Limits, ctx.CancellationToken);
                    Wave6Batch4Helper.BlitAbmFrame(canvas, w, h, baseFrame.X, baseFrame.Y, baseFrame.W, baseFrame.H, baseFrame.Bgra);
                    if (frameIdx != 0)
                    {
                        var delta = Wave6Batch4Helper.ReadAbmV2Frame(full, (int)start, ctx.Limits, ctx.CancellationToken);
                        Wave6Batch4Helper.BlitAbmFrame(canvas, w, h, delta.X, delta.Y, delta.W, delta.H, delta.Bgra);
                    }
                    byte[] rgba = Wave6Batch4Helper.Bgra32ToRgba(canvas);
                    return Wave6Batch4Helper.EncodeRgbaPng(rgba, w, h, ctx.CancellationToken);
                }
            });
        }
    }
}

// 8. LiLiM / SFA FGA (ref ArcFormats/Lilim/ArcFGA.cs) — STRUCTURAL
public sealed class LilimFgaArchiveFormat()
    : ClassicArchive("archive.lilim.fga", "LiLiM FGA", "LiLiM", ".fga")
{
    private const int BlockSize = 0x318;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < BlockSize || l.MaxProbeBytes < 0x18) return false;
        byte[] first = Bytes(s, 0, 0x18, 0x18);
        if (first[0] == 0) return false;
        if (first[0] == 0xFF)
        {
            long nextOff = U32(first, 0x0C);
            return nextOff > 0 && checked(nextOff + BlockSize) <= s.Length;
        }
        if (!Wave6Batch4Helper.IsCleanAsciiOrSjisSegment(first.AsSpan(0, 0x0C))) return false;
        long off = U32(first, 0x0C);
        long size = U32(first, 0x10);
        return off >= BlockSize && checked(off + size) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        var items = new List<Item>();
        var visited = new HashSet<long>();
        long indexOff = 0;
        long indexBytesRead = 0;
        byte[] buf = new byte[BlockSize];

        while (true)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(visited.Add(indexOff), "Cyclic FGA index link.");
            indexBytesRead = checked(indexBytesRead + BlockSize);
            Size(indexBytesRead, c.Limits.MaxIndexBytes);
            Bounds(indexOff, BlockSize, s.Length);
            s.ReadExactlyAt(indexOff, buf);

            bool linked = false;
            for (int pos = 0; pos + 0x18 <= BlockSize; pos += 0x18)
            {
                if (buf[pos] == 0) break;
                if (buf[pos] == 0xFF)
                {
                    long nextOff = U32(buf, pos + 0x0C);
                    Require(nextOff > indexOff && checked(nextOff + BlockSize) <= s.Length, "Invalid FGA link offset.");
                    indexOff = nextOff;
                    linked = true;
                    break;
                }
                string entryName = Wave6Batch4Helper.ReadCString(buf, pos, 0x0C);
                Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName), "Invalid FGA entry name.");
                long off = U32(buf, pos + 0x0C);
                long size = U32(buf, pos + 0x10);
                Bounds(off, size, s.Length);
                if (safeName.EndsWith(".scr", StringComparison.OrdinalIgnoreCase))
                {
                    Require(size >= 4, "Truncated FGA packed script.");
                    long unpacked = s.ReadUInt32LE(off);
                    items.Add(new(safeName, off, size, unpacked, ctx =>
                    {
                        long budget = ctx.Limits.MaxMemoryCacheBytes;
                        Size(checked(size - 4 + unpacked), budget);
                        byte[] packed = Bytes(s, off + 4, size - 4, budget, ctx.CancellationToken);
                        return Wave5Shared.UnpackHuffman(packed, 0, (int)unpacked, budget, ctx.CancellationToken);
                    }));
                }
                else
                {
                    items.Add(new(safeName, off, size));
                }
            }
            if (!linked) break;
        }
        return items;
    }
}

// 9. LiLiM ABM single image (ref ArcFormats/Lilim/ImageABM.cs)
public sealed class LilimAbmImageDecoder()
    : ClassicImage("image.lilim.abm", "LiLiM ABM", "LiLiM", ".abm")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x46 || l.MaxProbeBytes < 0x46 || !Magic(s, "BM"u8)) return false;
        int type = s.ReadInt16LE(0x1C);
        uint w = s.ReadUInt32LE(0x12);
        uint h = s.ReadUInt32LE(0x16);
        if (w == 0 || h == 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        if ((long)w * h * 4L > l.MaxDecodedImageBytes) return false;

        long frameOffset;
        if (type is 1 or 2)
        {
            if (!Extension(name)) return false;
            if (type == 1 && Wave6Batch4Helper.IsStandardOneBitBmp(s)) return false;
            int count = s.ReadUInt16LE(0x3A);
            if (count == 0 || count > 0xFF) return false;
            frameOffset = s.ReadUInt32LE(0x42);
            if (frameOffset < 0x42L + count * 4L || frameOffset >= s.Length) return false;
            if (type == 1 && checked(frameOffset + (long)w * h * 3L) > s.Length) return false;
            return true;
        }
        if (type is 32 or 24 or 8 or -8)
        {
            uint bfSize = s.ReadUInt32LE(2);
            if (bfSize == 0 || bfSize == s.Length) return false;
            frameOffset = s.ReadUInt32LE(0x0A);
            if (frameOffset < (type is 8 or -8 ? 0x436L : 0x36L) || frameOffset >= s.Length) return false;
            return true;
        }
        return false;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int type = s.ReadInt16LE(0x1C);
        int w = Size(s.ReadUInt32LE(0x12), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(0x16), c.Limits.MaxImageDimension);
        int rgbaLen = Pixels(w, h, c.Limits);
        long baseOff = type is 1 or 2 ? s.ReadUInt32LE(0x42) : s.ReadUInt32LE(0x0A);
        byte[] file = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba;

        switch (type)
        {
            case 8:
            case -8:
            {
                Bounds(0x36, 1024, file.Length);
                int count = checked(w * h);
                byte[] indices = new byte[count];
                byte[] alpha = new byte[count];
                if (type == 8)
                {
                    Bounds(baseOff, count, file.Length);
                    Buffer.BlockCopy(file, (int)baseOff, indices, 0, count);
                    Array.Fill(alpha, (byte)0xFF);
                }
                else
                {
                    Wave6Batch4Helper.ReadAbmStream8(file, (int)baseOff, indices, alpha, c.CancellationToken);
                }
                rgba = new byte[rgbaLen];
                for (int i = 0; i < count; i++)
                {
                    int pi = 0x36 + indices[i] * 4;
                    int di = i * 4;
                    rgba[di] = file[pi + 2];
                    rgba[di + 1] = file[pi + 1];
                    rgba[di + 2] = file[pi];
                    rgba[di + 3] = alpha[i];
                }
                break;
            }
            case 1:
            {
                int bgrLen = checked(w * h * 3);
                Bounds(baseOff, bgrLen, file.Length);
                byte[] bgr = new byte[bgrLen];
                Buffer.BlockCopy(file, (int)baseOff, bgr, 0, bgrLen);
                rgba = Wave6Batch4Helper.Bgr24ToRgba(bgr, w, h);
                break;
            }
            case 24:
            {
                int bgrLen = checked(w * h * 3);
                byte[] bgr = new byte[bgrLen];
                Wave6Batch4Helper.ReadAbmStream24(file, (int)baseOff, bgr, bgrLen, c.CancellationToken);
                rgba = Wave6Batch4Helper.Bgr24ToRgba(bgr, w, h);
                break;
            }
            case 2:
            {
                byte[] canvas = new byte[rgbaLen];
                var frame = Wave6Batch4Helper.ReadAbmV2Frame(file, (int)baseOff, c.Limits, c.CancellationToken);
                Wave6Batch4Helper.BlitAbmFrame(canvas, w, h, frame.X, frame.Y, frame.W, frame.H, frame.Bgra);
                rgba = Wave6Batch4Helper.Bgra32ToRgba(canvas);
                break;
            }
            case 32:
            {
                byte[] bgra = new byte[rgbaLen];
                int p = (int)baseOff;
                Wave6Batch4Helper.ReadAbmStream32(file, ref p, bgra, rgbaLen, c.CancellationToken);
                rgba = Wave6Batch4Helper.Bgra32ToRgba(bgra);
                break;
            }
            default:
                throw new InvalidDataException($"Unsupported ABM mode {type}.");
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

// 10a. LiLiM obfuscated BMP (ref ArcFormats/Lilim/ImageIMG.cs)
public sealed class LilimImgBmpImageDecoder()
    : ClassicImage("image.lilim.imgbmp", "LiLiM IMG/BMP", "LiLiM", ".img")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x36 || l.MaxProbeBytes < 0x20) return false;
        byte[] h = Bytes(s, 0, 0x20, 0x20);
        for (int i = 0; i < h.Length; i++) h[i] ^= 0xFF;
        if (h[0] != (byte)'B' || h[1] != (byte)'M') return false;
        uint bfSize = U32(h, 2);
        uint bfOffBits = U32(h, 10);
        uint biSize = U32(h, 14);
        int w = I32(h, 18);
        int ht = Math.Abs(I32(h, 22));
        int planes = U16(h, 26);
        int bpp = U16(h, 28);
        return bfSize >= 0x36 && bfSize <= s.Length && bfOffBits >= 0x36 && bfOffBits < s.Length &&
               biSize is 40 or 52 or 56 or 108 or 124 &&
               w > 0 && ht > 0 && w <= l.MaxImageDimension && ht <= l.MaxImageDimension &&
               planes == 1 && bpp is 1 or 4 or 8 or 16 or 24 or 32;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] data = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        Require(data.Length >= 0x20, "Truncated IMG/BMP header.");
        for (int i = 0; i < 0x20; i++) data[i] ^= 0xFF;
        var (w, h, rgba) = SkiaImageRgba.Decode(data, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

// 10b. LiLiM obfuscated PNG (ref ArcFormats/Lilim/ImageIMG.cs)
public sealed class LilimImgPngImageDecoder()
    : ClassicImage("image.lilim.imgpng", "LiLiM IMG/PNG", "LiLiM", ".img")
{
    private static readonly byte[] InvertedPngMagic = [0x76, 0xAF, 0xB1, 0xB8, 0xF2, 0xF5, 0xE5, 0xF5];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        s.Length >= 0x20 && l.MaxProbeBytes >= InvertedPngMagic.Length && Magic(s, InvertedPngMagic);

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] data = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        Require(data.Length >= 0x20, "Truncated IMG/PNG header.");
        for (int i = 0; i < 0x20; i++) data[i] ^= 0xFF;
        var (w, h, rgba) = SkiaImageRgba.Decode(data, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

// 11. MAGES GTF archive (ref ArcFormats/MAGES/ArcGTF.cs)
public sealed class MagesGtfArchiveFormat()
    : ClassicArchive("archive.mages.gtf", "MAGES GTF", "MAGES / 5pb.", ".gtf")
{
    private static readonly byte[] GtfMagic = [0x02, 0x02, 0x00, 0xFF];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 + 36 || l.MaxProbeBytes < 16 + 36 || !Magic(s, GtfMagic)) return false;
        int count = s.ReadInt32BE(8);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * 36L;
        if (indexBytes > l.MaxIndexBytes || 16L + indexBytes > s.Length) return false;
        long off = s.ReadUInt32BE(16);
        long size = s.ReadUInt32BE(20);
        int w = s.ReadUInt16BE(32);
        int h = s.ReadUInt16BE(34);
        return w > 0 && h > 0 && off >= 16L + indexBytes && checked(off + size) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32BE(8), c.Limits.MaxEntryCount);
        long indexBytes = Size((long)count * 36L, c.Limits.MaxIndexBytes);
        byte[] table = Bytes(s, 16, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        string baseName = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "gtf";

        for (int i = 0; i < count; i++)
        {
            int p = i * 36;
            long off = BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(p));
            long size = BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(p + 4));
            ushort w = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(p + 16));
            ushort h = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(p + 18));
            Require(w > 0 && h > 0, "Invalid MAGES GTF entry dimensions.");
            Bounds(off, size, s.Length);
            long unpacked = checked(size + 8);
            yield return new($"{baseName}_{i}.bin", off, size, unpacked, ctx =>
            {
                long budget = ctx.Limits.MaxMemoryCacheBytes;
                Size(unpacked, budget);
                byte[] output = new byte[(int)unpacked];
                BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(0), w);
                BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(2), h);
                BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(4), 32);
                s.ReadExactlyAt(off, output.AsSpan(8, (int)size));
                return output;
            });
        }
    }
}

// 12. MAGES composite LAY archive (ref ArcFormats/MAGES/ArcLAY.cs) — STRUCTURAL
public sealed class MagesLayArchiveFormat()
    : ClassicFormat("archive.mages.lay", "MAGES LAY", "MAGES / 5pb.", ".lay"), IArchiveFormat
{
    private const int CanvasWidth = 1920;
    private const int CanvasHeight = 1080;
    private const int BlockSize = 32;

    private sealed record LayerInfo(uint Id, int First, int Count);
    private sealed record TileCoord(float TargetX, float TargetY, float SourceX, float SourceY);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 8 + 12 + 16 || l.MaxProbeBytes < 8) return false;
        int layerCount = s.ReadInt32LE(0);
        int coordCount = s.ReadInt32LE(4);
        if (layerCount <= 0 || layerCount > l.MaxEntryCount || coordCount <= 0 || coordCount > 1_000_000) return false;
        long expectedSize = checked(8L + (long)layerCount * 12L + (long)coordCount * 16L);
        if (expectedSize != s.Length || expectedSize > l.MaxIndexBytes) return false;
        if (l.MaxProbeBytes >= 20)
        {
            int first = s.ReadInt32LE(12);
            int cnt = s.ReadInt32LE(16);
            if (first < 0 || cnt < 0 || (long)first + cnt > coordCount) return false;
        }
        return true;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid MAGES LAY archive.");
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, "MAGES LAY requires a companion PNG texture sheet.");

            string baseName = Path.GetFileNameWithoutExtension(virtualName).TrimEnd('_');
            if (string.IsNullOrEmpty(baseName)) baseName = "layer";
            string pngName = baseName + ".png";
            var openedPng = await context.CompanionResolver.TryOpenCompanionAsync(pngName, context).ConfigureAwait(false);
            if (!openedPng.IsSuccess)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Companion PNG '{pngName}' was not found.");

            byte[] pngBytes;
            await using (var pngSource = openedPng.Value)
                pngBytes = await pngSource.ReadAllBytesBoundedAsync((int)Math.Min(context.Limits.MaxMemoryCacheBytes, int.MaxValue), context.CancellationToken).ConfigureAwait(false);

            var (srcW, srcH, srcRgba) = SkiaImageRgba.Decode(pngBytes, context.Limits, context.CancellationToken);

            int layerCount = Size(source.ReadInt32LE(0), context.Limits.MaxEntryCount);
            int coordCount = Size(source.ReadInt32LE(4), 1_000_000);
            int indexBytes = Size(source.Length - 8, context.Limits.MaxIndexBytes);
            byte[] data = Bytes(source, 8, indexBytes, context.Limits.MaxIndexBytes, context.CancellationToken);

            var layers = new List<LayerInfo>(layerCount);
            var layerMap = new Dictionary<uint, LayerInfo>(layerCount);
            int pos = 0;
            for (int i = 0; i < layerCount; i++, pos += 12)
            {
                uint id = U32(data, pos);
                int first = I32(data, pos + 4);
                int count = I32(data, pos + 8);
                Require(first >= 0 && count >= 0 && (long)first + count <= coordCount, "Invalid MAGES LAY tile range.");
                var info = new LayerInfo(id, first, count);
                layers.Add(info);
                layerMap[id] = info;
            }

            var coords = new TileCoord[coordCount];
            for (int i = 0; i < coordCount; i++, pos += 16)
            {
                float tx = BitConverter.Int32BitsToSingle(I32(data, pos)) + 1f;
                float ty = BitConverter.Int32BitsToSingle(I32(data, pos + 4)) + 1f;
                float sx = BitConverter.Int32BitsToSingle(I32(data, pos + 8)) - 1f;
                float sy = BitConverter.Int32BitsToSingle(I32(data, pos + 12)) - 1f;
                Require(float.IsFinite(tx) && float.IsFinite(ty) && float.IsFinite(sx) && float.IsFinite(sy), "Invalid MAGES LAY coordinate.");
                coords[i] = new TileCoord(tx, ty, sx, sy);
            }

            var entries = new List<Wave6Batch4Helper.SessionEntry>(layerCount);
            foreach (var layer in layers)
            {
                var captured = layer;
                entries.Add(new Wave6Batch4Helper.SessionEntry(
                    $"{baseName}#{captured.Id:X8}.png", 0, source.Length, (long)CanvasWidth * CanvasHeight * 4L,
                    Decode: ctx =>
                    {
                        int rgbaLen = Pixels(CanvasWidth, CanvasHeight, ctx.Limits);
                        byte[] canvas = new byte[rgbaLen];
                        if (captured.Id != 1 && layerMap.TryGetValue(1, out var baseLayer))
                            DrawLayer(canvas, srcRgba, srcW, srcH, coords, baseLayer, ctx.CancellationToken);
                        if ((captured.Id >> 28) == 4)
                        {
                            uint faceId = ((captured.Id >> 8) & 0xFu) | 0x20000000u;
                            if (layerMap.TryGetValue(faceId, out var faceLayer) || layerMap.TryGetValue(faceId - 1, out faceLayer))
                                DrawLayer(canvas, srcRgba, srcW, srcH, coords, faceLayer, ctx.CancellationToken);
                        }
                        DrawLayer(canvas, srcRgba, srcW, srcH, coords, captured, ctx.CancellationToken);
                        return Wave6Batch4Helper.EncodeRgbaPng(canvas, CanvasWidth, CanvasHeight, ctx.CancellationToken);
                    }));
            }
            return Result<IArchiveSession>.Ok(new Wave6Batch4Helper.Batch4Session(this, virtualName, source, entries));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(e, virtualName);
        }
    }

    private static void DrawLayer(byte[] dst, byte[] src, int srcW, int srcH, TileCoord[] coords, LayerInfo layer, CancellationToken ct)
    {
        int end = layer.First + layer.Count;
        for (int i = layer.First; i < end; i++)
        {
            if ((i & 63) == 0) ct.ThrowIfCancellationRequested();
            var t = coords[i];
            int sx0 = (int)t.SourceX;
            int sy0 = (int)t.SourceY;
            int dx0 = (int)(t.TargetX + CanvasWidth / 2);
            int dy0 = (int)(t.TargetY + CanvasHeight / 2);
            for (int y = 0; y < BlockSize; y++)
            {
                int sy = sy0 + y;
                int dy = dy0 + y;
                if ((uint)sy >= (uint)srcH || (uint)dy >= CanvasHeight) continue;
                for (int x = 0; x < BlockSize; x++)
                {
                    int sx = sx0 + x;
                    int dx = dx0 + x;
                    if ((uint)sx >= (uint)srcW || (uint)dx >= CanvasWidth) continue;
                    int sp = (sy * srcW + sx) * 4;
                    int dp = (dy * CanvasWidth + dx) * 4;
                    byte sa = src[sp + 3];
                    if (sa == 0) continue;
                    if (sa == 255 || dst[dp + 3] == 0)
                    {
                        dst[dp] = src[sp];
                        dst[dp + 1] = src[sp + 1];
                        dst[dp + 2] = src[sp + 2];
                        dst[dp + 3] = sa;
                    }
                    else
                    {
                        int da = dst[dp + 3];
                        int invSa = 255 - sa;
                        int outA = sa + (da * invSa + 127) / 255;
                        if (outA > 0)
                        {
                            dst[dp] = (byte)((src[sp] * sa + dst[dp] * da * invSa / 255) / outA);
                            dst[dp + 1] = (byte)((src[sp + 1] * sa + dst[dp + 1] * da * invSa / 255) / outA);
                            dst[dp + 2] = (byte)((src[sp + 2] * sa + dst[dp + 2] * da * invSa / 255) / outA);
                            dst[dp + 3] = (byte)outA;
                        }
                    }
                }
            }
        }
    }
}

// 13. MAGES paired list.bin/data.bin archive — STRUCTURAL
public sealed class MagesBinPairArchiveFormat()
    : ClassicFormat("archive.mages.binpair", "MAGES BIN", "MAGES / 5pb.", ".bin"), IArchiveFormat
{
    private const int RecordSize = 0x50;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!string.Equals(Path.GetFileName(name), "list.bin", StringComparison.OrdinalIgnoreCase)) return false;
        if (s.Length < RecordSize || (s.Length % RecordSize) != 0 || l.MaxProbeBytes < RecordSize) return false;
        if (s.Length > l.MaxIndexBytes) return false;
        long count = s.Length / RecordSize;
        if (count <= 0 || count > l.MaxEntryCount) return false;
        byte[] first = Bytes(s, 0, RecordSize, RecordSize);
        if (U32(first, 4) != 0 || U32(first, 12) != 0) return false;
        return Wave6Batch4Helper.IsCleanAsciiOrSjisSegment(first.AsSpan(0x10, 0x40));
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        IBinarySource? dataSource = null;
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid MAGES BIN list index.");
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, "MAGES BIN requires companion file 'data.bin'.");

            var opened = await context.CompanionResolver.TryOpenCompanionAsync("data.bin", context).ConfigureAwait(false);
            if (!opened.IsSuccess)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, "Companion file 'data.bin' was not found.");
            dataSource = opened.Value;

            int indexLen = Size(source.Length, context.Limits.MaxIndexBytes);
            int count = Size(indexLen / RecordSize, context.Limits.MaxEntryCount);
            byte[] table = Bytes(source, 0, indexLen, context.Limits.MaxIndexBytes, context.CancellationToken);
            var entries = new List<Wave6Batch4Helper.SessionEntry>(count);

            for (int i = 0; i < count; i++)
            {
                int p = i * RecordSize;
                long size = U32(table, p);
                Require(U32(table, p + 4) == 0 && U32(table, p + 12) == 0, "Invalid MAGES BIN record padding.");
                long off = U32(table, p + 8);
                string entryName = Wave6Batch4Helper.ReadCString(table, p + 0x10, 0x40);
                Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName), "Invalid MAGES BIN entry name.");
                Bounds(off, size, dataSource.Length);
                entries.Add(new Wave6Batch4Helper.SessionEntry(safeName, off, size, size));
            }
            var session = new Wave6Batch4Helper.Batch4Session(this, virtualName, source, entries, dataSource);
            dataSource = null;
            return Result<IArchiveSession>.Ok(session);
        }
        catch (OperationCanceledException)
        {
            if (dataSource is not null) await dataSource.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            if (dataSource is not null) await dataSource.DisposeAsync().ConfigureAwait(false);
            return Failure<IArchiveSession>(e, virtualName);
        }
    }
}

// 14. MAGES raw BIN image (ref ArcFormats/MAGES/ImageBIN.cs)
public sealed class MagesBinImageDecoder()
    : ClassicImage("image.mages.bin", "MAGES BIN Image", "MAGES / 5pb.", ".bin")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        string ext = Path.GetExtension(name);
        if (ext.Length != 0 && !string.Equals(ext, ".bin", StringComparison.OrdinalIgnoreCase)) return false;
        if (s.Length < 12 || l.MaxProbeBytes < 8) return false;
        int w = s.ReadInt16LE(0);
        int h = s.ReadInt16LE(2);
        int bpp = s.ReadInt16LE(4);
        int hi = s.ReadUInt16LE(6);
        if (w <= 0 || h <= 0 || hi != 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        if (bpp == 32)
            return s.Length == checked(8L + (long)w * h * 4L) && (long)w * h * 4L <= l.MaxDecodedImageBytes;
        if (bpp == 8)
            return s.Length == checked(8L + (long)w * h + 256L) && (long)w * h * 4L <= l.MaxDecodedImageBytes;
        return false;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = s.ReadUInt16LE(0);
        int h = s.ReadUInt16LE(2);
        int bpp = s.ReadInt16LE(4);
        int rgbaLen = Pixels(w, h, c.Limits);
        byte[] rgba = new byte[rgbaLen];
        if (bpp == 32)
        {
            byte[] raw = Bytes(s, 8, rgbaLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            for (int i = 0; i < rgbaLen; i += 4)
            {
                rgba[i] = raw[i + 1];
                rgba[i + 1] = raw[i + 2];
                rgba[i + 2] = raw[i + 3];
                rgba[i + 3] = raw[i];
            }
        }
        else if (bpp == 8)
        {
            int count = checked(w * h);
            byte[] pal = Bytes(s, 8, 256, 256);
            byte[] idx = Bytes(s, 8 + 256, count, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            for (int i = 0; i < count; i++)
            {
                int entry = idx[i];
                int d = i * 4;
                if (entry < 64)
                {
                    int p = entry * 4;
                    rgba[d] = pal[p + 2];
                    rgba[d + 1] = pal[p + 1];
                    rgba[d + 2] = pal[p];
                    rgba[d + 3] = pal[p + 3];
                }
            }
        }
        else
        {
            throw new InvalidDataException($"Unsupported MAGES BIN bit depth {bpp}.");
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

// 15. Malie LIBU (ref ArcFormats/Malie/ArcLIBU.cs)
public sealed class MalieLibUArchiveFormat()
    : ClassicArchive("archive.malie.libu", "Malie LIBU", "Malie", ".lib")
{
    private const int MaxDepth = 16;
    private const int MaxDirs = 4096;
    private const int RecordSize = 0x50;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x10 + RecordSize || l.MaxProbeBytes < 16 || !Magic(s, "LIBU"u8)) return false;
        int count = s.ReadInt32LE(8);
        return count > 0 && count <= l.MaxEntryCount &&
               (long)count * RecordSize <= l.MaxIndexBytes &&
               checked(0x10L + (long)count * RecordSize) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        var items = new List<Item>();
        var visited = new HashSet<long>();
        long indexBytesUsed = 0;
        long pathBytes = 0;
        int dirCount = 0;
        ReadDir(s, "", 0, 0, c, items, visited, ref indexBytesUsed, ref pathBytes, ref dirCount);
        return items;
    }

    private static bool ReadDir(
        IBinarySource s,
        string root,
        long baseOff,
        int depth,
        OperationContext c,
        List<Item> items,
        HashSet<long> visited,
        ref long indexBytesUsed,
        ref long pathBytes,
        ref int dirCount)
    {
        if (depth > MaxDepth || baseOff < 0 || baseOff + 0x10 > s.Length) return false;
        if (!Magic(s, "LIBU"u8, baseOff)) return false;
        if (!visited.Add(baseOff)) return false;
        Require(++dirCount <= MaxDirs, "LIBU directory limit exceeded.");

        int count = s.ReadInt32LE(baseOff + 8);
        if (count <= 0 || count > c.Limits.MaxEntryCount) return false;
        long tableBytes = checked((long)count * RecordSize);
        if (checked(baseOff + 0x10L + tableBytes) > s.Length) return false;
        indexBytesUsed = checked(indexBytesUsed + tableBytes);
        Size(indexBytesUsed, c.Limits.MaxIndexBytes);

        byte[] table = Bytes(s, baseOff + 0x10, tableBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * RecordSize;
            int charLen = 0;
            while (charLen < 0x44 && !(table[p + charLen] == 0 && table[p + charLen + 1] == 0))
                charLen += 2;
            Require(charLen > 0, "Empty LIBU entry name.");
            string part = Encoding.Unicode.GetString(table, p, charLen);
            Require(!part.Any(char.IsControl) && part is not ("." or "..") && part.IndexOfAny(['/', '\\', ':']) < 0, "Invalid LIBU entry name.");
            uint size = U32(table, p + 0x44);
            long relOff = Wave2.I64(table, p + 0x48);
            long entryOff = checked(baseOff + relOff);
            string full = string.IsNullOrEmpty(root) ? part : $"{root}/{part}";
            pathBytes = checked(pathBytes + full.Length * 2L);
            Size(pathBytes, c.Limits.MaxMetadataBytes);

            if (!part.Contains('.') && ReadDir(s, full, entryOff, depth + 1, c, items, visited, ref indexBytesUsed, ref pathBytes, ref dirCount))
                continue;

            Bounds(entryOff, size, s.Length);
            Size(items.Count + 1L, c.Limits.MaxEntryCount);
            items.Add(new(full, entryOff, size));
        }
        return true;
    }
}

// 16. NScripter NS2 (ref ArcFormats/NScripter/ArcNS2.cs) — STRUCTURAL
public sealed class NScripterNs2ArchiveFormat()
    : ClassicFormat("archive.nscripter.ns2", "NScripter NS2", "NScripter / ONScripter", ".ns2"), IArchiveFormat
{
    private static List<Wave6Batch4Helper.SessionEntry>? TryReadIndex(IBinarySource src, ResourceLimits limits, CancellationToken ct)
    {
        if (src.Length < 10) return null;
        long baseOff = src.ReadUInt32LE(0);
        if (baseOff <= 4 || baseOff >= src.Length || baseOff > limits.MaxIndexBytes) return null;
        byte[] index = Bytes(src, 4, baseOff - 4, limits.MaxIndexBytes, ct);
        var entries = new List<Wave6Batch4Helper.SessionEntry>();
        int pos = 0;
        long curOff = baseOff;
        while (pos < index.Length)
        {
            if ((entries.Count & 255) == 0) ct.ThrowIfCancellationRequested();
            if (index[pos++] != (byte)'"') break;
            int endQuote = Array.IndexOf<byte>(index, (byte)'"', pos);
            if (endQuote <= pos || endQuote - pos > 0x100) return null;
            string rawName;
            try { rawName = Sjis.GetString(index, pos, endQuote - pos); }
            catch (DecoderFallbackException) { return null; }
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName)) return null;
            pos = endQuote + 1;
            if (pos + 4 > index.Length) return null;
            uint size = U32(index, pos);
            pos += 4;
            if (curOff < 0 || size > src.Length - curOff) return null;
            if (entries.Count + 1 > limits.MaxEntryCount) return null;
            entries.Add(new Wave6Batch4Helper.SessionEntry(safeName, curOff, size, size));
            curOff += size;
        }
        return entries.Count > 0 ? entries : null;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 12 || l.MaxProbeBytes < 8) return false;
        long baseOff = s.ReadUInt32LE(0);
        if (baseOff <= 4 || baseOff >= s.Length || baseOff > l.MaxIndexBytes) return false;
        if (s.ReadUInt8(4) != (byte)'"') return false;
        if (baseOff <= l.MaxProbeBytes)
            return TryReadIndex(s, l, CancellationToken.None) is not null;

        // Probe first entry only when index exceeds MaxProbeBytes; full index is validated in OpenAsync.
        int peekLen = (int)Math.Min(baseOff - 4, l.MaxProbeBytes - 4);
        if (peekLen < 6) return false;
        byte[] head = Bytes(s, 4, peekLen, peekLen);
        int endQuote = Array.IndexOf<byte>(head, (byte)'"', 1);
        if (endQuote <= 1 || endQuote - 1 > 0x100 || endQuote + 5 > head.Length) return false;
        try
        {
            string rawName = Sjis.GetString(head, 1, endQuote - 1);
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out _)) return false;
        }
        catch (DecoderFallbackException) { return false; }
        uint size = U32(head, endQuote + 1);
        return size <= s.Length - baseOff;
    }

    public ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var plain = TryReadIndex(source, context.Limits, context.CancellationToken);
            if (plain is not null)
                return ValueTask.FromResult(Result<IArchiveSession>.Ok(new Wave6Batch4Helper.Batch4Session(this, virtualName, source, plain)));

            string? password = Key(context, "ns2_password") ?? Key(context, "nsa_password");
            if (string.IsNullOrEmpty(password))
                throw Protected(true, "ns2_password");

            byte[] key = Encoding.ASCII.GetBytes(password);
            using var encProbe = new Wave6Batch4Helper.Ns2EncryptedBinarySource(source.Slice(0, source.Length), key);
            var encEntries = TryReadIndex(encProbe, context.Limits, context.CancellationToken);
            if (encEntries is null)
                throw Protected(false, "ns2_password");

            var wrapped = new List<Wave6Batch4Helper.SessionEntry>(encEntries.Count);
            foreach (var e in encEntries)
            {
                long off = e.Offset, sz = e.Size;
                wrapped.Add(new Wave6Batch4Helper.SessionEntry(e.Path, off, sz, sz,
                    OpenSource: _ => new Wave6Batch4Helper.Ns2EncryptedBinarySource(
                        source.Slice(0, source.Length), key, off, sz)));
            }
            return ValueTask.FromResult(Result<IArchiveSession>.Ok(new Wave6Batch4Helper.Batch4Session(this, virtualName, source, wrapped)));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<IArchiveSession>(e, virtualName));
        }
    }
}

// 17. NekoPack DAT (ref ArcFormats/Nekopack/ArcDAT.cs — disjoint from v1/v2/v3 NEKOPACK)
public sealed class NekoPackItaArchiveFormat()
    : ClassicArchive("archive.nekopack.ita", "NekoPack DAT (Linear)", "NekoPack", ".dat")
{
    private static void InitTable(uint[] table, uint seed)
    {
        uint key = seed;
        for (int i = 0; i < table.Length; i++)
        {
            key = unchecked(key * 0x10DCDu);
            table[i] = key;
        }
    }

    private static int Decrypt(byte[] data, int pos, int length, uint[] table, int tablePos)
    {
        for (int i = pos; i < pos + length; i++)
        {
            if (tablePos == table.Length)
            {
                InitTable(table, table[^1]);
                tablePos = 0;
            }
            uint key = table[tablePos++];
            key ^= key >> 11;
            key ^= (key << 7) & 0x31518A63u;
            key ^= (key << 15) & 0x17F1CA43u;
            key ^= key >> 18;
            data[i] ^= (byte)key;
        }
        return tablePos;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x14 + 11 || l.MaxProbeBytes < 0x16 || !Magic(s, "NEKOPACK"u8)) return false;
        int count = s.ReadInt32LE(0x10);
        if (count <= 0 || count > l.MaxEntryCount || 0x14L + (long)count * 10L > s.Length) return false;
        int nameLen = s.ReadUInt8(0x15);
        if (nameLen <= 0 || 0x16L + nameLen + 8L > s.Length) return false;
        byte[] nameBuf = Bytes(s, 0x16, nameLen, 255);
        uint[] table = new uint[0x270];
        InitTable(table, 0x9999u);
        Decrypt(nameBuf, 0, nameLen, table, 0);
        if (!Wave6Batch4Helper.IsCleanAsciiOrSjisSegment(nameBuf)) return false;
        long off = s.ReadUInt32LE(0x16 + nameLen);
        long size = s.ReadUInt32LE(0x16 + nameLen + 4);
        return off >= 0x16L + nameLen + 8L && checked(off + size) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0x10), c.Limits.MaxEntryCount);
        uint[] table = new uint[0x270];
        InitTable(table, 0x9999u);
        int tablePos = 0;
        long pos = 0x14;
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(pos, 2, s.Length);
            byte extra = s.ReadUInt8(pos);
            int nameLen = s.ReadUInt8(pos + 1);
            Require(nameLen > 0, "Empty NekoPack DAT entry name.");
            Size(pos + 2 + nameLen + 8 - 0x14, c.Limits.MaxIndexBytes);
            Bounds(pos + 2, nameLen + 8, s.Length);
            byte[] nameBuf = Bytes(s, pos + 2, nameLen, 255);
            tablePos = Decrypt(nameBuf, 0, nameLen, table, tablePos);
            string entryName = Wave6Batch4Helper.ReadCString(nameBuf, 0, nameLen);
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName), "Invalid NekoPack DAT entry name.");
            pos += 2 + nameLen;
            long off = s.ReadUInt32LE(pos);
            long size = s.ReadUInt32LE(pos + 4);
            pos += 8;
            Bounds(off, size, s.Length);
            if (extra == 0)
            {
                yield return new(safeName, off, size);
            }
            else
            {
                byte capturedExtra = extra;
                yield return new(safeName, off, size, size, ctx =>
                {
                    byte[] data = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    uint[] entryTable = new uint[0x270];
                    InitTable(entryTable, unchecked(0x9999u + capturedExtra));
                    Decrypt(data, 0, data.Length, entryTable, 0);
                    return data;
                });
            }
        }
    }
}

// 18. NeXAS TPF (ref ArcFormats/Nexas/ArcTPF.cs)
public sealed class NexasTpfArchiveFormat()
    : ClassicArchive("archive.nexas.tpf", "NeXAS TPF", "NeXAS", ".tpf")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x40 || l.MaxProbeBytes < 0x10 || !Magic(s, "TPF FILE"u8)) return false;
        int count = s.ReadInt32LE(0x0C);
        return count > 0 && count <= l.MaxEntryCount &&
               (long)count * 0x30L <= l.MaxIndexBytes &&
               checked(0x10L + (long)count * 0x30L) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0x0C), c.Limits.MaxEntryCount);
        long indexBytes = Size((long)count * 0x30L, c.Limits.MaxIndexBytes);
        byte[] table = Bytes(s, 0x10, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        long sentinelOffPos = 0x10L + indexBytes + 0x24L;
        long? trailingNextOff = sentinelOffPos + 4 <= s.Length ? s.ReadUInt32LE(sentinelOffPos) : null;

        for (int i = 0; i < count; i++)
        {
            int p = i * 0x30;
            uint unpacked = U32(table, p + 0x2C);
            if (unpacked == 0) continue;
            string entryName = Wave6Batch4Helper.ReadCString(table, p, 0x20);
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName), "Invalid TPF entry name.");
            byte compression = table[p + 0x23];
            long off = U32(table, p + 0x24);
            long interim = U32(table, p + 0x28);
            long nextOff = i + 1 < count
                ? U32(table, p + 0x30 + 0x24)
                : (trailingNextOff ?? s.Length);
            Require(nextOff >= off, "Invalid TPF entry offset order.");
            long size = nextOff - off;
            Bounds(off, size, s.Length);

            if (compression is 0 or > 2)
            {
                yield return new(safeName, off, size, size);
            }
            else
            {
                yield return new(safeName, off, size, unpacked, ctx =>
                {
                    long budget = ctx.Limits.MaxMemoryCacheBytes;
                    long needed = compression == 2 ? checked(size + interim + unpacked) : checked(size + unpacked);
                    Size(needed, budget);
                    byte[] data = Bytes(s, off, size, budget, ctx.CancellationToken);
                    if (compression == 2)
                        data = Wave5Shared.UnpackHuffman(data, 0, (int)interim, budget, ctx.CancellationToken);
                    return Wave2.Lzss(data, (int)unpacked, cancellationToken: ctx.CancellationToken);
                });
            }
        }
    }
}

// 19. Nitroplus PAK v2/v3 (ref ArcFormats/NitroPlus/ArcNitro.cs) — STRUCTURAL
public sealed class NitroPlusPakArchiveFormat()
    : ClassicArchive("archive.nitroplus.pak", "Nitro+ PAK", "Nitroplus", ".pak")
{
    private static uint GetKey(ReadOnlySpan<byte> name)
    {
        int key = 0;
        foreach (byte b in name)
            key = unchecked(key * 0x89 + (sbyte)b);
        return unchecked((uint)key);
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x11A || l.MaxProbeBytes < 0x14) return false;
        int version = s.ReadInt32LE(0);
        if (version == 2)
        {
            int count = s.ReadInt32LE(4);
            int unpacked = s.ReadInt32LE(8);
            uint packed = s.ReadUInt32LE(0x0C);
            if (count <= 0 || count > l.MaxEntryCount || unpacked <= 0 || unpacked > l.MaxIndexBytes) return false;
            if (packed < 6 || packed > l.MaxIndexBytes || 0x114L + packed > s.Length) return false;
            return l.MaxProbeBytes < 0x11A || NonColorFileMap.LooksLikeZlibHeader(Bytes(s, 0x114, 6, 6));
        }
        if (version == 3)
        {
            if (l.MaxProbeBytes < 0x11A) return false;
            uint sizeXor = s.ReadUInt32LE(0x104);
            if (sizeXor != 0x64) return false;
            byte[] nameBuf = Bytes(s, 4, 0x100, 0x100);
            int nameLen = 0;
            for (int i = 0; i < nameBuf.Length; i++)
            {
                if (nameBuf[i] == 0) break;
                if (nameBuf[i] is < 0x20 or >= 0x80) return false;
                nameLen++;
            }
            if (nameLen == 0 || nameLen > 0x10) return false;
            uint headerKey = GetKey(nameBuf.AsSpan(0, nameLen));
            uint unpacked = s.ReadUInt32LE(0x108) ^ headerKey;
            int count = unchecked((int)(s.ReadUInt32LE(0x10C) ^ headerKey));
            uint headerSize = s.ReadUInt32LE(0x110) ^ sizeXor;
            if (count <= 0 || count > l.MaxEntryCount || unpacked == 0 || unpacked > l.MaxIndexBytes) return false;
            if (headerSize < 6 || headerSize > l.MaxIndexBytes || 0x114L + headerSize > s.Length) return false;
            return NonColorFileMap.LooksLikeZlibHeader(Bytes(s, 0x114, 6, 6));
        }
        return false;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int version = s.ReadInt32LE(0);
        if (version == 2) return ReadV2(s, c);
        if (version == 3) return ReadV3(s, c);
        throw new InvalidDataException($"Unsupported Nitro+ PAK version {version}.");
    }

    private static List<Item> ReadV2(IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        int unpacked = Size(s.ReadInt32LE(8), c.Limits.MaxIndexBytes);
        uint packed = (uint)Size(s.ReadUInt32LE(0x0C), c.Limits.MaxIndexBytes);
        long baseOff = 0x114L + packed;
        byte[] index = Inflate(Bytes(s, 0x114, packed, c.Limits.MaxIndexBytes, c.CancellationToken), unpacked, c.Limits.MaxIndexBytes, allowTrailingPadding: true);

        var items = new List<Item>(count);
        int pos = 0;
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            Require(pos + 4 <= index.Length, "Truncated Nitro+ PAK v2 entry.");
            int nameLen = I32(index, pos);
            pos += 4;
            Require(nameLen > 0 && pos + nameLen + 20 <= index.Length, "Invalid Nitro+ PAK v2 name length.");
            string entryName = Sjis.GetString(index, pos, nameLen);
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName), "Invalid Nitro+ PAK v2 entry name.");
            pos += nameLen;
            long off = checked(baseOff + U32(index, pos));
            long unpSize = U32(index, pos + 4);
            long size = U32(index, pos + 8);
            bool isPacked = I32(index, pos + 12) != 0;
            long pSize = U32(index, pos + 16);
            pos += 20;
            if (isPacked) size = pSize;
            Bounds(off, size, s.Length);
            items.Add(isPacked
                ? new(safeName, off, size, unpSize, ctx =>
                {
                    long budget = ctx.Limits.MaxMemoryCacheBytes;
                    Size(checked(size + unpSize), budget);
                    return Inflate(Bytes(s, off, size, budget, ctx.CancellationToken), unpSize, budget, allowTrailingPadding: true);
                })
                : new(safeName, off, size));
        }
        return items;
    }

    private static List<Item> ReadV3(IBinarySource s, OperationContext c)
    {
        byte[] hdrName = Bytes(s, 4, 0x100, 0x100);
        int hdrNameLen = Array.IndexOf<byte>(hdrName, 0);
        if (hdrNameLen < 0) hdrNameLen = hdrName.Length;
        uint sizeXor = s.ReadUInt32LE(0x104);
        uint headerKey = GetKey(hdrName.AsSpan(0, hdrNameLen));
        int unpacked = Size(s.ReadUInt32LE(0x108) ^ headerKey, c.Limits.MaxIndexBytes);
        int count = Size(unchecked((int)(s.ReadUInt32LE(0x10C) ^ headerKey)), c.Limits.MaxEntryCount);
        uint headerSize = (uint)Size(s.ReadUInt32LE(0x110) ^ sizeXor, c.Limits.MaxIndexBytes);
        long baseOff = 0x114L + headerSize;
        byte[] index = Inflate(Bytes(s, 0x114, headerSize, c.Limits.MaxIndexBytes, c.CancellationToken), unpacked, c.Limits.MaxIndexBytes, allowTrailingPadding: true);

        var items = new List<Item>(count);
        int pos = 0;
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            Require(pos + 4 <= index.Length, "Truncated Nitro+ PAK v3 entry.");
            int nameLen = I32(index, pos);
            pos += 4;
            Require(nameLen > 0 && pos + nameLen + 20 <= index.Length, "Invalid Nitro+ PAK v3 name length.");
            uint key = GetKey(index.AsSpan(pos, nameLen));
            string entryName = Sjis.GetString(index, pos, nameLen);
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName), "Invalid Nitro+ PAK v3 entry name.");
            pos += nameLen;
            long off = checked(baseOff + (U32(index, pos) ^ key));
            long unpSize = U32(index, pos + 4) ^ key;
            bool isPacked = (U32(index, pos + 12) ^ key) != 0;
            long pSize = U32(index, pos + 16) ^ key;
            pos += 20;
            long size = isPacked ? pSize : unpSize;
            Bounds(off, size, s.Length);
            if (isPacked)
            {
                items.Add(new(safeName, off, size, unpSize, ctx =>
                {
                    long budget = ctx.Limits.MaxMemoryCacheBytes;
                    Size(checked(size + unpSize), budget);
                    return Inflate(Bytes(s, off, size, budget, ctx.CancellationToken), unpSize, budget, allowTrailingPadding: true);
                }));
            }
            else
            {
                uint entryKey = key;
                items.Add(new(safeName, off, size, size, ctx =>
                {
                    byte[] data = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    int encLen = Math.Min(data.Length, 0x10);
                    uint k = entryKey;
                    for (int j = 0; j < encLen; j++)
                    {
                        data[j] ^= (byte)k;
                        k = BitOperations.RotateRight(k, 8);
                    }
                    return data;
                }));
            }
        }
        return items;
    }
}

// 20. Nitroplus NPA-SG — STRUCTURAL
public sealed class NitroPlusNpaSgArchiveFormat()
    : ClassicArchive("archive.nitroplus.npasg", "Nitro+ NPA-SG", "Nitroplus", ".npa")
{
    private static readonly byte[] KeyBytes =
    [
        (byte)'B' ^ 0xFF, (byte)'U' ^ 0xFF, (byte)'C' ^ 0xFF, (byte)'K' ^ 0xFF,
        (byte)'T' ^ 0xFF, (byte)'I' ^ 0xFF, (byte)'C' ^ 0xFF, (byte)'K' ^ 0xFF
    ];

    private static Encoding GuessEncoding(ReadOnlySpan<byte> raw)
    {
        bool hasZero = false, hasHigh = false;
        foreach (byte b in raw)
        {
            if (b == 0) { hasZero = true; break; }
            if (b > 0x7F) hasHigh = true;
        }
        if (hasZero) return Encoding.Unicode;
        return hasHigh ? Sjis : Encoding.ASCII;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x18 || l.MaxProbeBytes < 8 || Magic(s, "NPA\x01"u8)) return false;
        int indexSize = s.ReadInt32LE(0);
        if (indexSize < 0x14 || 4L + indexSize > s.Length || indexSize > 0xFFFFFF || indexSize > l.MaxIndexBytes) return false;
        byte[] head = Bytes(s, 4, Math.Min(8, indexSize), 8);
        for (int i = 0; i < head.Length; i++) head[i] ^= KeyBytes[i & 7];
        int count = I32(head, 0);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        int rem = indexSize - 4;
        if (rem / count < 0x11) return false;
        if (head.Length >= 8)
        {
            int firstNameLen = I32(head, 4);
            if (firstNameLen <= 0 || firstNameLen + 0x10 > rem) return false;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int indexSize = Size(s.ReadInt32LE(0), c.Limits.MaxIndexBytes);
        byte[] idx = Bytes(s, 4, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0; i < idx.Length; i++) idx[i] ^= KeyBytes[i & 7];

        int count = Size(I32(idx, 0), c.Limits.MaxEntryCount);
        int rem = idx.Length - 4;
        int pos = 4;
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            Require(rem >= 0x10 && pos + 4 <= idx.Length, "Truncated NPA-SG entry.");
            int nameLen = I32(idx, pos);
            Require(nameLen > 0 && nameLen + 0x10 <= rem && pos + 4 + nameLen + 12 <= idx.Length, "Invalid NPA-SG name length.");
            var rawName = idx.AsSpan(pos + 4, nameLen);
            string entryName = GuessEncoding(rawName).GetString(rawName);
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName), "Invalid NPA-SG entry name.");
            pos += 4 + nameLen;
            long size = U32(idx, pos);
            long off = Wave2.I64(idx, pos + 4);
            pos += 12;
            rem -= nameLen + 0x10;
            Bounds(off, size, s.Length);
            yield return new(safeName, off, size, size,
                OpenSource: _ => new Wave6Batch4Helper.XorBinarySource(
                    s.Slice(off, size), KeyBytes, Wave6Batch4Helper.XorMode.Repeating));
        }
    }
}

// 21. Minato CRC32 big-endian DAT (ref ArcFormats/NonColor/ArcMinato.cs) — STRUCTURAL
public sealed class MinatoDatArchiveFormat()
    : ClassicFormat("archive.minato.dat", "Minato DAT", "Minato", ".dat"), IArchiveFormat
{
    private const int HeaderSize = 4;
    private const int RecordSize = 17;
    private const int MaxProbeEntries = 4;

    private static uint ExtendSignedByte(byte v) => unchecked((uint)(int)(sbyte)v);

    private static bool IsPlausibleUnpackedField(uint val, long maxLen) =>
        val <= maxLen + 0xFFL || (~val) <= maxLen + 0xFFL;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || l.MaxProbeBytes < HeaderSize + RecordSize || s.Length < HeaderSize + RecordSize)
            return false;

        uint count = s.ReadUInt32BE(0) ^ NonColorFileMap.NonColorSignatureKey;
        if (count == 0 || count > l.MaxEntryCount) return false;
        long tableBytes = checked((long)count * RecordSize);
        long tableEnd = checked(HeaderSize + tableBytes);
        if (tableBytes > l.MaxIndexBytes || tableEnd > s.Length) return false;

        long probeCount = Math.Min(count, Math.Min(MaxProbeEntries, (l.MaxProbeBytes - HeaderSize) / RecordSize));
        if (probeCount <= 0) return false;
        byte[] buf = Bytes(s, HeaderSize, probeCount * RecordSize, probeCount * RecordSize);
        for (int i = 0; i < probeCount; i++)
        {
            ReadOnlySpan<byte> rec = buf.AsSpan(i * RecordSize, RecordSize);
            uint key = BinaryPrimitives.ReadUInt32BigEndian(rec);
            int flags = rec[4] ^ (byte)key;
            if ((flags & ~7) != 0) return false;
            uint off = BinaryPrimitives.ReadUInt32BigEndian(rec[5..]) ^ key;
            uint psz = BinaryPrimitives.ReadUInt32BigEndian(rec[9..]) ^ key;
            if ((flags & 2) != 0)
            {
                if (psz < 6 || off < tableEnd || checked((long)off + psz) > s.Length)
                    return false;
            }
            else
            {
                if (!IsPlausibleUnpackedField(off, s.Length) || !IsPlausibleUnpackedField(psz, s.Length))
                    return false;
            }
        }
        return true;
    }

    protected override bool HasProtection(string name, IBinarySource source) => true;

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            var ct = context.CancellationToken;
            var limits = context.Limits;
            ct.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, limits), "Invalid Minato DAT header or index.");

            uint count = source.ReadUInt32BE(0) ^ NonColorFileMap.NonColorSignatureKey;
            int entryCount = Size(count, limits.MaxEntryCount);
            long tableBytes = Size((long)entryCount * RecordSize, limits.MaxIndexBytes);
            byte[] table = Bytes(source, HeaderSize, tableBytes, limits.MaxIndexBytes, ct);

            var rawEntries = new NonColorFileMap.RawEntry[entryCount];
            var allHashes = new HashSet<ulong>();
            NonColorFileMap.RawEntry? firstPacked = null;
            for (int i = 0, p = 0; i < entryCount; i++, p += RecordSize)
            {
                uint key = BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(p));
                int flags = table[p + 4] ^ (byte)key;
                uint off = BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(p + 5)) ^ key;
                uint psz = BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(p + 9)) ^ key;
                uint usz = BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(p + 13)) ^ key;
                bool packed = (flags & 2) != 0;
                var rec = new NonColorFileMap.RawEntry(i, key, flags, off, psz, usz, packed);
                rawEntries[i] = rec;
                allHashes.Add(key);
                if (packed && firstPacked is null && psz >= 6 && checked((long)off + psz) <= source.Length)
                    firstPacked = rec;
            }

            string? fileList = Key(context, "minato_filelist") ?? Key(context, "noncolor_filelist");
            string? masterKeyText = Key(context, "minato_key") ?? Key(context, "noncolor_key");
            var fileMap = LoadMinatoFileList(fileList, limits.MaxMetadataBytes, ct);
            bool hasExplicitKey = TryParseMinatoKey(masterKeyText, out ulong explicitKey, out bool explicitZero);

            ulong masterKey = 0;
            bool hasMasterKey = false;
            bool xorUnflaggedPacked = false;
            if (hasExplicitKey)
            {
                masterKey = explicitZero ? 0ul : explicitKey;
                hasMasterKey = !explicitZero;
            }
            else if (firstPacked is not null)
            {
                (masterKey, xorUnflaggedPacked) = DetectMinatoMasterKey(source, firstPacked, context);
                hasMasterKey = masterKey != 0;
            }

            if (fileMap.Count == 0 && allHashes.Count > 0)
            {
                fileMap = NonColorFileMap.TryResolveFromBuiltIn(
                    allHashes, masterKey, hasMasterKey, rawEntries, source.Length, 0u, context);
                if (context.CompanionResolver is not null)
                {
                    var companion = await NonColorFileMap.TryResolveFromCompanionAsync(
                        context.CompanionResolver, allHashes, masterKey, hasMasterKey, rawEntries, source.Length, 0u, context)
                        .ConfigureAwait(false);
                    foreach (var pair in companion)
                        fileMap[pair.Key] = pair.Value;
                }
            }

            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var suffixes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var entries = new List<NonColorFileMap.NonColorEntry>();
            long metadataBytes = 0;
            foreach (var entry in rawEntries)
            {
                ct.ThrowIfCancellationRequested();
                bool hasName = fileMap.TryGetValue(entry.Hash, out var nameInfo);
                string entryPath = hasName
                    ? XuseSupport.DeduplicatePath(nameInfo!.NormalizedPath, used, suffixes)
                    : XuseSupport.DeduplicatePath(FormattableString.Invariant($"{entry.Index:D5}#{entry.Hash:X8}"), used, suffixes);

                long off = entry.RawOffset;
                long size = entry.RawSize;
                long unpacked = entry.RawUnpacked;
                if (!entry.Packed)
                {
                    if (!hasName) continue;
                    byte[] nb = nameInfo!.RawSjisBytes;
                    off = entry.RawOffset ^ ExtendSignedByte(nb[nb.Length >> 1]);
                    size = entry.RawSize ^ ExtendSignedByte(nb[nb.Length >> 2]);
                    unpacked = entry.RawUnpacked ^ ExtendSignedByte(nb[nb.Length >> 3]);
                    if (off < 0 || size < 0 || checked(off + size) > source.Length) continue;
                    metadataBytes = checked(metadataBytes + entryPath.Length * 2L);
                    Size(metadataBytes, limits.MaxMetadataBytes);
                    if (size == 0 || entry.Flags == 0)
                    {
                        entries.Add(new NonColorFileMap.NonColorEntry(entryPath, off, size, size, null));
                    }
                    else
                    {
                        byte[] capturedName = nb;
                        long capOff = off, capSize = size;
                        entries.Add(new NonColorFileMap.NonColorEntry(entryPath, capOff, capSize, capSize, ctx =>
                        {
                            long budget = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                            byte[] data = Bytes(source, capOff, capSize, budget, ctx.CancellationToken);
                            NonColorFileMap.DecryptWithName(data, capturedName, ctx.CancellationToken);
                            return data;
                        }));
                    }
                    continue;
                }

                if (off < 0 || size <= 0 || checked(off + size) > source.Length) continue;
                metadataBytes = checked(metadataBytes + entryPath.Length * 2L);
                Size(metadataBytes, limits.MaxMetadataBytes);
                bool shouldXor = masterKey != 0 || entry.Flags == 6 || xorUnflaggedPacked;
                uint xorKey = masterKey != 0 ? unchecked((uint)(entry.Hash ^ masterKey)) : (uint)entry.Hash;
                long declaredUnpacked = unpacked > 0 ? unpacked : size;
                long capOffP = off, capSizeP = size, capUnpP = unpacked;
                entries.Add(new NonColorFileMap.NonColorEntry(entryPath, capOffP, capSizeP, declaredUnpacked, ctx =>
                {
                    if (declaredUnpacked > ctx.Limits.MaxExtractionBytes)
                        throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Entry exceeds extraction budget.");
                    long cacheBudget = ctx.Limits.MaxMemoryCacheBytes;
                    Size(checked(capSizeP + (capUnpP > 0 ? capUnpP : 0)), cacheBudget);
                    byte[] data = Bytes(source, capOffP, capSizeP, cacheBudget, ctx.CancellationToken);
                    if (shouldXor) NonColorFileMap.DecryptDwords(data, xorKey, ctx.CancellationToken);
                    long maxOut = Math.Min(ctx.Limits.MaxExtractionBytes, checked(cacheBudget - data.Length));
                    return NonColorFileMap.InflateBounded(data, maxOut, capUnpP, ctx.CancellationToken, allowSmallerUnpacked: true);
                }));
            }

            if (entries.Count == 0)
                throw Protected(true, "minato_filelist", "minato_key");

            return Result<IArchiveSession>.Ok(new NonColorFileMap.NonColorSession(this, virtualName, source, entries));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(e, virtualName);
        }
    }

    private static Dictionary<ulong, NonColorFileMap.ResolvedName> LoadMinatoFileList(string? text, long maxBytes, CancellationToken ct)
    {
        var map = new Dictionary<ulong, NonColorFileMap.ResolvedName>();
        if (string.IsNullOrWhiteSpace(text)) return map;
        long used = 0;
        ReadOnlySpan<char> remaining = text.AsSpan();
        while (!remaining.IsEmpty)
        {
            ct.ThrowIfCancellationRequested();
            int nl = remaining.IndexOfAny('\r', '\n');
            ReadOnlySpan<char> line = (nl < 0 ? remaining : remaining[..nl]).Trim();
            remaining = nl < 0 ? ReadOnlySpan<char>.Empty : remaining[(nl + 1)..];
            if (line.IsEmpty) continue;
            used = checked(used + line.Length * 2L);
            Size(used, maxBytes);
            string s = line.ToString();
            string normalized = Wave6Batch4Helper.NormalizeRelativePath(s);
            byte[] raw = Sjis.GetBytes(s);
            byte[] lowered = (byte[])raw.Clone();
            Wave6Batch4Helper.ToLowerShiftJisInPlace(lowered);
            uint hash = Wave2.Crc32(lowered);
            map[hash] = new NonColorFileMap.ResolvedName(normalized, raw);
        }
        return map;
    }

    private static bool TryParseMinatoKey(string? text, out ulong key, out bool explicitZero)
    {
        key = 0;
        explicitZero = false;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string trimmed = text.Trim();
        if (trimmed is "0" || string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase))
        {
            explicitZero = true;
            return true;
        }
        foreach (var sc in Wave1Schemes.NonColorSchemes.Value)
        {
            if (sc.IsCrc32 && (string.Equals(sc.Key, trimmed, StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(sc.Title, trimmed, StringComparison.OrdinalIgnoreCase)))
            {
                key = sc.IgnoreScriptKey ? 0ul : sc.Hash;
                explicitZero = key == 0;
                return true;
            }
        }
        string hex = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? trimmed[2..] : trimmed;
        if (uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out uint u32))
        {
            key = u32;
            explicitZero = key == 0;
            return true;
        }
        throw new InvalidDataException("Invalid minato_key (expected 32-bit hex hash or built-in scheme name).");
    }

    private static (ulong MasterKey, bool XorUnflaggedPacked) DetectMinatoMasterKey(
        IBinarySource source,
        NonColorFileMap.RawEntry probe,
        OperationContext context)
    {
        long budget = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
        if (probe.RawSize < 6 || probe.RawSize > budget || checked((long)probe.RawOffset + probe.RawSize) > source.Length)
            return (0ul, false);

        byte[] sample = source.ReadBytesAt(probe.RawOffset, (int)probe.RawSize);

        bool TryCandidate(bool doXor, uint xorKey)
        {
            byte[] buf = (byte[])sample.Clone();
            if (doXor) NonColorFileMap.DecryptDwords(buf, xorKey, context.CancellationToken);
            if (!NonColorFileMap.LooksLikeZlibHeader(buf)) return false;
            try
            {
                long rem = budget - buf.Length;
                if (rem <= 0) return false;
                _ = NonColorFileMap.InflateBounded(buf, rem, probe.RawUnpacked, context.CancellationToken, allowSmallerUnpacked: true);
                return true;
            }
            catch (Exception e) when (BadInput(e) || e is FormatFailure)
            {
                return false;
            }
        }

        if (probe.Flags != 6 && TryCandidate(false, 0))
            return (0ul, false);
        if (TryCandidate(true, (uint)probe.Hash))
            return (0ul, true);
        foreach (var sc in Wave1Schemes.NonColorSchemes.Value)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (!sc.IsCrc32 || sc.IgnoreScriptKey || sc.Hash == 0) continue;
            if (TryCandidate(true, unchecked((uint)(probe.Hash ^ sc.Hash))))
                return (sc.Hash, true);
        }
        return (0ul, false);
    }
}
