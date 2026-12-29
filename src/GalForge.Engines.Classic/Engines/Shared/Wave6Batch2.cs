// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
using System.Security.Cryptography;

namespace GalForge.Engines.Classic;

internal static class Wave6Batch2
{
    internal static bool IsAllZeroOrStandardMagic(IBinarySource s, ResourceLimits limits)
    {
        if (s.Length <= 0 || limits.MaxProbeBytes <= 0) return true;
        int len = (int)Math.Min(Math.Min(s.Length, limits.MaxProbeBytes), 64);
        byte[] head = s.ReadBytesAt(0, len);
        bool allZero = true;
        foreach (byte b in head)
        {
            if (b != 0) { allZero = false; break; }
        }
        if (allZero) return true;

        if (head.Length >= 8 && head.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
            return true;
        if (head.Length >= 2 && head[0] == 'B' && head[1] == 'M')
            return true;
        if (head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF)
            return true;
        if (head.Length >= 6 && (head.AsSpan(0, 6).SequenceEqual("GIF87a"u8) || head.AsSpan(0, 6).SequenceEqual("GIF89a"u8)))
            return true;
        if (head.Length >= 12 && head.AsSpan(0, 4).SequenceEqual("RIFF"u8) &&
            (head.AsSpan(8, 4).SequenceEqual("WEBP"u8) || head.AsSpan(8, 4).SequenceEqual("WAVE"u8)))
            return true;
        if (head.Length >= 4 && head.AsSpan(0, 4).SequenceEqual(new byte[] { 0x50, 0x4B, 0x03, 0x04 }))
            return true;
        if (head.Length >= 8 && head.AsSpan(4, 4).SequenceEqual("ftyp"u8))
            return true;
        if (head.Length >= 4 && head.AsSpan(0, 4).SequenceEqual("OggS"u8))
            return true;
        if (head.Length >= 3 && head.AsSpan(0, 3).SequenceEqual("ID3"u8))
            return true;
        if (head.Length >= 2 && head[0] == 0xFF && (head[1] & 0xE0) == 0xE0)
            return true;
        return false;
    }

    internal static bool IsCleanAsciiCString(ReadOnlySpan<byte> bytes, bool requireZeroPadding)
    {
        int nul = bytes.IndexOf((byte)0);
        if (nul == 0) return false;
        int end = nul < 0 ? bytes.Length : nul;
        for (int i = 0; i < end; i++)
        {
            if (bytes[i] is < 0x20 or > 0x7E) return false;
        }
        if (requireZeroPadding && nul >= 0)
        {
            for (int i = nul; i < bytes.Length; i++)
            {
                if (bytes[i] != 0) return false;
            }
        }
        return true;
    }

    internal static bool IsCleanCString(ReadOnlySpan<byte> bytes, bool requireZeroPadding, out string text)
    {
        int nul = bytes.IndexOf((byte)0);
        if (nul == 0) { text = string.Empty; return false; }
        if (requireZeroPadding && nul >= 0)
        {
            for (int i = nul; i < bytes.Length; i++)
            {
                if (bytes[i] != 0) { text = string.Empty; return false; }
            }
        }
        ReadOnlySpan<byte> raw = nul < 0 ? bytes : bytes[..nul];
        foreach (byte b in raw)
        {
            if (b < 0x20 || b == 0x7F) { text = string.Empty; return false; }
        }
        try
        {
            text = NameLenient(raw);
            return Wave2.IsCleanName(text);
        }
        catch (Exception ex) when (BadInput(ex))
        {
            text = string.Empty;
            return false;
        }
    }

    internal static byte[]? ParseKeyBytes(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string trimmed = raw.Trim();
        string compact = trimmed.Replace(" ", "", StringComparison.Ordinal)
                                .Replace("-", "", StringComparison.Ordinal)
                                .Replace(":", "", StringComparison.Ordinal);
        if (compact.Length >= 2 && (compact.Length & 1) == 0 && compact.All(Uri.IsHexDigit))
        {
            try { return Convert.FromHexString(compact); }
            catch (FormatException) { }
        }
        try { return Convert.FromBase64String(trimmed); }
        catch (FormatException) { return null; }
    }

    internal static byte[] EncodeBgraBmp(int width, int height, byte[] bgra, bool hasAlpha)
    {
        int stride = checked(width * 4);
        int pixelLen = checked(stride * height);
        Require(bgra.Length >= pixelLen, "Truncated BMP pixel data.");
        byte[] bmp = new byte[checked(54 + pixelLen)];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18), width);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22), -height); // top-down
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(26), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28), 32);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(34), pixelLen);
        bgra.AsSpan(0, pixelLen).CopyTo(bmp.AsSpan(54));
        if (!hasAlpha)
        {
            for (int i = 54 + 3; i < bmp.Length; i += 4)
                bmp[i] = 0xFF;
        }
        return bmp;
    }

    internal static string DetectExtBounded(IBinarySource s, long offset, long size)
    {
        if (size <= 0) return ".bin";
        int want = (int)Math.Min(16, size);
        if (offset < 0 || checked(offset + want) > s.Length) return ".bin";
        byte[] head = s.ReadBytesAt(offset, want);
        return Wave2.DetectExt(head);
    }

    internal static string BaseFileName(string raw)
    {
        int slash = raw.LastIndexOfAny(['/', '\\']);
        return slash >= 0 ? raw[(slash + 1)..] : raw;
    }

    internal static void NibbleSwap(byte[] buffer, int start = 0, int step = 1)
    {
        for (int i = start; i < buffer.Length; i += step)
            buffer[i] = (byte)(((buffer[i] & 0xF0) >> 4) | ((buffer[i] & 0x0F) << 4));
    }

    internal static byte[] DecodeCyberworksToc(
        IBinarySource src,
        long offset,
        int numLength,
        bool reversedDecimal,
        ResourceLimits limits,
        CancellationToken ct,
        out uint packedSize)
    {
        long dataOffset = checked(offset + numLength * 2L);
        Require(offset >= 0 && dataOffset < src.Length, "Cyberworks TOC header out of range.");
        byte[] digits = Bytes(src, offset, numLength * 2L, numLength * 2L, ct);
        uint unpackedSize = DecodeDecimal(digits.AsSpan(0, numLength), reversedDecimal);
        Require(unpackedSize > 4 && unpackedSize <= Math.Min(0x1000000u, (uint)Math.Min(int.MaxValue, limits.MaxIndexBytes)),
            "Invalid Cyberworks TOC unpacked size.");
        packedSize = DecodeDecimal(digits.AsSpan(numLength, numLength), reversedDecimal);
        Require(packedSize > 0 && packedSize <= src.Length - dataOffset && packedSize <= limits.MaxIndexBytes,
            "Invalid Cyberworks TOC packed size.");
        byte[] packed = Bytes(src, dataOffset, packedSize, limits.MaxIndexBytes, ct);
        return Wave2.Lzss(packed, (int)unpackedSize, cancellationToken: ct);
    }

    private static uint DecodeDecimal(ReadOnlySpan<byte> bytes, bool reversed)
    {
        ulong value = 0;
        ulong rank = 1;
        int start = reversed ? 0 : bytes.Length - 1;
        int end = reversed ? bytes.Length : -1;
        int step = reversed ? 1 : -1;
        for (int i = start; i != end; i += step)
        {
            byte b = bytes[i];
            if (b != 0xFF)
            {
                uint digit = (uint)(b ^ 0x7F);
                Require(digit <= 9, "Invalid Cyberworks decimal digit.");
                value = checked(value + digit * rank);
            }
            if (i + step != end)
                rank = checked(rank * 10);
        }
        Require(value <= uint.MaxValue, "Cyberworks decimal overflow.");
        return (uint)value;
    }

    internal static void DecryptAdsBlock(byte[] block, int length, long blockPos, byte[] key)
    {
        int blockNum = unchecked((int)(blockPos / 1024));
        byte[] bn = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(bn, blockNum);
        byte[] md5 = MD5.HashData(bn);
        byte[] sha1 = SHA1.HashData(bn);
        byte[] hmacKey = new byte[16];
        for (int i = 0; i < 16; i++)
            hmacKey[i] = (byte)(md5[i] ^ sha1[i]);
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
        for (int i = 0; i < length; i++)
        {
            i0 = (i0 + 1) & 0xFF;
            byte tmp = map[i0];
            i1 = (i1 + tmp) & 0xFF;
            map[i0] = map[i1];
            map[i1] = tmp;
            block[i] ^= map[(map[i0] + tmp) & 0xFF];
        }
    }

    internal static byte[] ReadAdsRange(IBinarySource src, byte[] key, long offset, int length, CancellationToken ct)
    {
        Bounds(offset, length, src.Length);
        byte[] output = new byte[length];
        if (length == 0) return output;
        byte[] block = new byte[1024];
        int written = 0;
        long pos = offset;
        while (written < length)
        {
            ct.ThrowIfCancellationRequested();
            long blockPos = pos & ~1023L;
            int blockLen = (int)Math.Min(1024L, src.Length - blockPos);
            src.ReadExactlyAt(blockPos, block.AsSpan(0, blockLen));
            DecryptAdsBlock(block, blockLen, blockPos, key);
            int inBlock = (int)(pos - blockPos);
            int take = Math.Min(length - written, blockLen - inBlock);
            block.AsSpan(inBlock, take).CopyTo(output.AsSpan(written, take));
            written += take;
            pos += take;
        }
        return output;
    }

    internal sealed class AdsEncryptedSource(IBinarySource backing, byte[] key, long baseOffset, long length) : IBinarySource
    {
        public long Length => length;

        public int ReadAt(long offset, Span<byte> destination)
        {
            if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
            if (offset >= length || destination.IsEmpty) return 0;
            int toRead = (int)Math.Min(destination.Length, length - offset);
            byte[] block = new byte[1024];
            int done = 0;
            long pos = checked(baseOffset + offset);
            while (done < toRead)
            {
                long blockPos = pos & ~1023L;
                int blockLen = (int)Math.Min(1024L, backing.Length - blockPos);
                backing.ReadExactlyAt(blockPos, block.AsSpan(0, blockLen));
                DecryptAdsBlock(block, blockLen, blockPos, key);
                int inBlock = (int)(pos - blockPos);
                int take = Math.Min(toRead - done, blockLen - inBlock);
                if (take <= 0) break;
                block.AsSpan(inBlock, take).CopyTo(destination.Slice(done, take));
                done += take;
                pos += take;
            }
            return done;
        }

        public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(ReadAt(offset, destination.Span));
        }

        public IBinarySource Slice(long offset, long sliceLength)
        {
            Bounds(offset, sliceLength, length);
            return new AdsEncryptedSource(backing, key, checked(baseOffset + offset), sliceLength);
        }

        public Stream OpenRead() => new BinarySourceReadStream(this);
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    internal sealed record SimpleEntry(
        string Path,
        long Offset,
        long Size,
        long? Unpacked = null,
        Func<OperationContext, byte[]>? Decode = null,
        IReadOnlyDictionary<string, string>? Metadata = null);

    internal sealed class SimpleArchiveSession(
        string formatId,
        string engineFamily,
        string sourceName,
        IBinarySource source,
        List<SimpleEntry> entries,
        IReadOnlyDictionary<string, string>? metadata = null) : IArchiveSession
    {
        private int _disposed;
        public string FormatId => formatId;
        public string EngineFamily => engineFamily;
        public string SourceName => sourceName;
        public IReadOnlyDictionary<string, string> Metadata { get; } = metadata ?? new Dictionary<string, string>();

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            await Task.CompletedTask;
            for (int i = 0; i < entries.Count; i++)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                context.CancellationToken.ThrowIfCancellationRequested();
                var item = entries[i];
                yield return new ArchiveEntry(
                    new ArchiveEntryId(i),
                    item.Path,
                    item.Path.Replace('\\', '/'),
                    item.Size,
                    item.Unpacked ?? item.Size,
                    ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess,
                    Metadata: item.Metadata);
            }
        }

        public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            context.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                Require(entryId.Value >= 0 && entryId.Value < entries.Count);
                var item = entries[(int)entryId.Value];
                if ((item.Unpacked ?? item.Size) > context.Limits.MaxExtractionBytes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Entry exceeds extraction budget.");
                IBinarySource result = item.Decode is null
                    ? source.Slice(item.Offset, item.Size)
                    : new MemoryBinarySource(item.Decode(context));
                return ValueTask.FromResult(Result<IBinarySource>.Ok(result));
            }
            catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
            {
                return ValueTask.FromResult(Failure<IBinarySource>(ex, sourceName));
            }
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var res = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            if (!res.IsSuccess) return res.MapFailure<Stream>();
            using var entry = res.Value;
            return Result<Stream>.Ok(new BinarySourceReadStream(entry));
        }

        public ValueTask DisposeAsync() => Interlocked.Exchange(ref _disposed, 1) == 0
            ? source.DisposeAsync()
            : ValueTask.CompletedTask;
    }

    internal static async ValueTask<IBinarySource?> TryOpenCompanionCaseAsync(
        ICompanionResolver resolver,
        string candidateName,
        OperationContext context)
    {
        var first = await resolver.TryOpenCompanionAsync(candidateName, context).ConfigureAwait(false);
        if (first.IsSuccess) return first.Value;
        string lower = candidateName.ToLowerInvariant();
        if (!string.Equals(lower, candidateName, StringComparison.Ordinal))
        {
            var second = await resolver.TryOpenCompanionAsync(lower, context).ConfigureAwait(false);
            if (second.IsSuccess) return second.Value;
        }
        string upper = candidateName.ToUpperInvariant();
        if (!string.Equals(upper, candidateName, StringComparison.Ordinal) &&
            !string.Equals(upper, lower, StringComparison.Ordinal))
        {
            var third = await resolver.TryOpenCompanionAsync(upper, context).ConfigureAwait(false);
            if (third.IsSuccess) return third.Value;
        }
        return null;
    }
}
