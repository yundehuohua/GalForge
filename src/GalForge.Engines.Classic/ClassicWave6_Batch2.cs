// Format references (MIT): GARbro / GARbro-Mod ArcFormats for BlackRainbow, Cyberworks,
// DxLib MED, Entis/Terios PAC, Eushully GPC/SND/SNR, F&C/AGSI MRG0/PAK/SCXA, FAVORITE ACPXPK,
// and FrontWing DAT/FG.
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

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

// 1. BlackRainbow / ADVDX ADS (structural, encrypted with NScripter-style block RC4+HMAC)
public sealed class BlackRainbowAdsArchiveFormat()
    : ClassicFormat("archive.blackrainbow.ads", "ADVDX ADS", "BlackRainbow", ".ads"), IArchiveFormat
{
    private static readonly Lazy<byte[][]> KnownKeys = new(LoadKnownKeys);

    private static byte[][] LoadKnownKeys()
    {
        var list = new List<byte[]>();
        foreach (JsonElement el in Wave6Schemes.GetObjectValues("ADS", "KnownKeys"))
        {
            byte[]? key = Wave6Schemes.DecodeBase64(el);
            if (key is { Length: > 0 }) list.Add(key);
        }
        return [.. list];
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 0x10 + 4 + 0x24 || limits.MaxProbeBytes < 0x10)
            return false;
        if (Wave6Batch2.IsAllZeroOrStandardMagic(s, limits)) return false;
        foreach (byte[] key in KnownKeys.Value)
        {
            if (TryValidateKey(s, key, limits)) return true;
        }
        return false;
    }

    private static bool TryValidateKey(IBinarySource s, byte[] key, ResourceLimits limits)
    {
        byte[] hdr = Wave6Batch2.ReadAdsRange(s, key, 0, 0x10, CancellationToken.None);
        uint sig = U32(hdr, 0);
        if (sig is not (2u or 4u or 5u)) return false;
        int count = I32(hdr, 8);
        uint baseOffset = U32(hdr, 12);
        long indexSize = count * 4L;
        if (count <= 0 || count > limits.MaxEntryCount || indexSize > limits.MaxIndexBytes)
            return false;
        if (baseOffset >= s.Length || baseOffset < 0x10L + indexSize)
            return false;
        int sampleCount = (int)Math.Min(count, Math.Max(1, Math.Min(16, (limits.MaxProbeBytes - 0x10) / 4)));
        byte[] sample = Wave6Batch2.ReadAdsRange(s, key, 0x10, sampleCount * 4, CancellationToken.None);
        long firstValid = -1;
        for (int i = 0; i < sampleCount; i++)
        {
            uint rel = U32(sample, i * 4);
            if (rel == uint.MaxValue) continue;
            long full = checked(baseOffset + rel);
            if (full + 0x24 > s.Length) return false;
            if (firstValid < 0) firstValid = full;
        }
        if (firstValid < 0) return false;
        byte[] entryHdr = Wave6Batch2.ReadAdsRange(s, key, firstValid, 0x24, CancellationToken.None);
        uint size = U32(entryHdr, 0x20);
        if (checked(firstValid + 0x24 + size) > s.Length) return false;
        int nul = entryHdr.AsSpan(0, 0x20).IndexOf((byte)0);
        if (nul > 0 && !Wave6Batch2.IsCleanCString(entryHdr.AsSpan(0, 0x20), false, out _))
            return false;
        return true;
    }

    public ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Extension(virtualName) && source.Length >= 0x10 + 4 + 0x24, "Invalid ADS archive.");
            byte[]? callerKey = Wave6Batch2.ParseKeyBytes(Key(context, "ads_key"));
            byte[]? matchedKey = null;
            if (callerKey is { Length: > 0 })
            {
                if (!TryValidateKey(source, callerKey, context.Limits))
                    throw Protected(false, "ads_key");
                matchedKey = callerKey;
            }
            else
            {
                foreach (byte[] key in KnownKeys.Value)
                {
                    if (TryValidateKey(source, key, context.Limits))
                    {
                        matchedKey = key;
                        break;
                    }
                }
            }
            if (matchedKey is null) throw Protected(true, "ads_key");

            byte[] hdr = Wave6Batch2.ReadAdsRange(source, matchedKey, 0, 0x10, context.CancellationToken);
            int count = Size(I32(hdr, 8), context.Limits.MaxEntryCount);
            uint baseOffset = U32(hdr, 12);
            int indexBytes = Size(count * 4L, context.Limits.MaxIndexBytes);
            Require(baseOffset < source.Length && baseOffset >= 0x10L + indexBytes, "Invalid ADS index bounds.");
            byte[] table = Wave6Batch2.ReadAdsRange(source, matchedKey, 0x10, indexBytes, context.CancellationToken);
            string baseName = Path.GetFileNameWithoutExtension(virtualName);
            var entries = new List<Wave6Batch2.SimpleEntry>();
            for (int i = 0; i < count; i++)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                uint rel = U32(table, i * 4);
                if (rel == uint.MaxValue) continue;
                long offset = checked(baseOffset + rel);
                Bounds(offset, 0x24, source.Length);
                byte[] entryHdr = Wave6Batch2.ReadAdsRange(source, matchedKey, offset, 0x24, context.CancellationToken);
                long entryOff = checked(offset + 0x24);
                long entrySize = U32(entryHdr, 0x20);
                Bounds(entryOff, entrySize, source.Length);
                string entryName = NameLenient(entryHdr.AsSpan(0, 0x20));
                if (entryName.Length == 0) entryName = $"{baseName}#{entries.Count:D5}";
                byte[] keyCopy = matchedKey;
                entries.Add(new Wave6Batch2.SimpleEntry(entryName, entryOff, entrySize, entrySize,
                    ctx => Wave6Batch2.ReadAdsRange(source, keyCopy, entryOff, Size(entrySize, ctx.Limits.MaxExtractionBytes), ctx.CancellationToken)));
            }
            Require(entries.Count > 0, "Empty ADS archive.");
            return ValueTask.FromResult(Result<IArchiveSession>.Ok(
                new Wave6Batch2.SimpleArchiveSession(FormatId, EngineFamily, virtualName, source, entries)));
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<IArchiveSession>(ex, virtualName));
        }
    }
}

// 2. BlackRainbow CCF audio archive ('CCf"')
public sealed class BlackRainbowCcfArchiveFormat()
    : ClassicArchive("archive.blackrainbow.ccf", "BlackRainbow CCF", "BlackRainbow", ".pak", ".ccf")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 12 || limits.MaxProbeBytes < 12 || !Magic(s, "CCf\""u8)) return false;
        int count = s.ReadInt32LE(4);
        long indexBytes = count * 4L;
        if (count <= 0 || count > limits.MaxEntryCount || indexBytes > limits.MaxIndexBytes) return false;
        long baseOff = 8L + indexBytes;
        if (baseOff >= s.Length) return false;
        long firstOff = checked(baseOff + s.ReadUInt32LE(8));
        if (firstOff >= s.Length) return false;
        int samples = (int)Math.Min(count, Math.Max(1, Math.Min(16, (limits.MaxProbeBytes - 8) / 4)));
        long prev = baseOff;
        for (int i = 0; i < samples; i++)
        {
            long off = checked(baseOff + s.ReadUInt32LE(8 + i * 4L));
            if (off < prev || off > s.Length) return false;
            prev = off;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        int indexBytes = Size(count * 4L, c.Limits.MaxIndexBytes);
        long baseOff = 8L + indexBytes;
        Bounds(8, indexBytes, s.Length);
        byte[] index = Bytes(s, 8, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        string baseName = Path.GetFileNameWithoutExtension(name);
        var offsets = new long[count];
        long prev = baseOff;
        for (int i = 0; i < count; i++)
        {
            long off = checked(baseOff + U32(index, i * 4));
            Require(off >= prev && off <= s.Length, "Invalid CCF offset table.");
            offsets[i] = off;
            prev = off;
        }
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            long off = offsets[i];
            long next = i + 1 < count ? offsets[i + 1] : s.Length;
            long size = next - off;
            Bounds(off, size, s.Length);
            string ext = Wave6Batch2.DetectExtBounded(s, off, size);
            items.Add(new Item($"{baseName}#{i:D4}{ext}", off, size));
        }
        return items;
    }
}

// 3. BlackRainbow DAT (structural, signature 2/4/5/6)
public sealed class BlackRainbowDatArchiveFormat()
    : ClassicArchive("archive.blackrainbow.dat", "BlackRainbow DAT", "BlackRainbow", ".dat", ".pak")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 0x10 + 4 + 0x24 || limits.MaxProbeBytes < 0x10 + 4) return false;
        uint sig = s.ReadUInt32LE(0);
        if (sig is not (2u or 4u or 5u or 6u)) return false;
        int count = s.ReadInt32LE(8);
        uint baseOff = s.ReadUInt32LE(0x0C);
        long indexBytes = count * 4L;
        if (count <= 0 || count > limits.MaxEntryCount || indexBytes > limits.MaxIndexBytes) return false;
        if (baseOff >= s.Length || baseOff < 0x10L + indexBytes) return false;
        int sampleCount = (int)Math.Min(count, Math.Max(1, Math.Min(32, (limits.MaxProbeBytes - 0x10) / 4)));
        long firstValid = -1;
        for (int i = 0; i < sampleCount; i++)
        {
            uint rel = s.ReadUInt32LE(0x10 + i * 4L);
            if (rel == uint.MaxValue) continue;
            long full = checked(baseOff + rel);
            if (full + 0x24 > s.Length) return false;
            if (firstValid < 0) firstValid = full;
        }
        if (firstValid < 0) return false;
        byte[] nameBytes = s.ReadBytesAt(firstValid, 0x24);
        int nul = nameBytes.AsSpan().IndexOf((byte)0);
        if (nul != 0 && !Wave6Batch2.IsCleanCString(nameBytes, true, out _)) return false;
        if (nul == 0)
        {
            for (int i = 0; i < nameBytes.Length; i++)
                if (nameBytes[i] != 0) return false;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        uint baseOff = s.ReadUInt32LE(0x0C);
        int indexBytes = Size(count * 4L, c.Limits.MaxIndexBytes);
        Require(baseOff < s.Length && baseOff >= 0x10L + indexBytes, "Invalid BlackRainbow DAT header.");
        byte[] table = Bytes(s, 0x10, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        var offsets = new List<long>(count);
        for (int i = 0; i < count; i++)
        {
            uint rel = U32(table, i * 4);
            if (rel == uint.MaxValue) continue;
            long full = checked(baseOff + rel);
            Bounds(full, 0x24, s.Length);
            offsets.Add(full);
        }
        Require(offsets.Count > 0, "Empty BlackRainbow DAT archive.");
        offsets.Sort();
        string baseName = Path.GetFileNameWithoutExtension(name);
        var items = new List<Item>(offsets.Count);
        for (int i = 0; i < offsets.Count; i++)
        {
            long off = offsets[i];
            long next = i + 1 < offsets.Count ? offsets[i + 1] : s.Length;
            long dataOff = checked(off + 0x24);
            Require(next >= dataOff, "Overlapping BlackRainbow DAT entries.");
            byte[] nameBytes = Bytes(s, off, 0x24, 0x24, c.CancellationToken);
            string entryName = NameLenient(nameBytes);
            if (entryName.Length == 0)
            {
                entryName = $"{i:D2}_{baseName}#{i:D2}";
                if (Magic(s, "_BMD"u8, dataOff)) entryName += ".bmd";
            }
            items.Add(new Item(entryName, dataOff, next - dataOff));
        }
        return items;
    }
}

// 4. BlackRainbow DX PACK ('PACK', hierarchical)
public sealed class BlackRainbowDxPackArchiveFormat()
    : ClassicArchive("archive.blackrainbow.dxpack", "BlackRainbow DX PACK", "BlackRainbow", ".pak")
{
    private const int MaxTreeDepth = 64;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 16 || limits.MaxProbeBytes < 16 || !Magic(s, "PACK"u8)) return false;
        long indexLen = s.ReadUInt32LE(4);
        if (indexLen < 12 || indexLen >= s.Length || indexLen > limits.MaxIndexBytes) return false;
        int dirCount = s.ReadInt32LE(8);
        if (dirCount < 0 || dirCount > limits.MaxEntryCount) return false;
        if (dirCount == 0)
        {
            if (indexLen < 16) return false;
            int fileCount = s.ReadInt32LE(12);
            if (fileCount <= 0 || fileCount > limits.MaxEntryCount || 16L + fileCount * 0x28L > indexLen)
                return false;
            if (limits.MaxProbeBytes < 0x38) return false;
            byte[] first = s.ReadBytesAt(16, 0x28);
            if (!Wave6Batch2.IsCleanCString(first.AsSpan(0, 0x20), false, out _)) return false;
            long off = checked(indexLen + U32(first, 0x20));
            long size = U32(first, 0x24);
            return checked(off + size) <= s.Length;
        }
        if (12L + dirCount * 0x28L > indexLen) return false;
        if (limits.MaxProbeBytes < 0x34) return false;
        byte[] firstDir = s.ReadBytesAt(12, 0x28);
        if (!Wave6Batch2.IsCleanCString(firstDir.AsSpan(0, 0x20), false, out _)) return false;
        uint subOff = U32(firstDir, 0x20);
        uint dataOff = U32(firstDir, 0x24);
        return subOff > 12 && subOff + 4 <= indexLen && dataOff <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int indexLen = Size(s.ReadUInt32LE(4), Math.Min(s.Length - 1, c.Limits.MaxIndexBytes));
        byte[] index = Bytes(s, 0, indexLen, c.Limits.MaxIndexBytes, c.CancellationToken);
        var items = new List<Item>();
        var visited = new HashSet<int>();
        ReadDir(s, index, "", 8, (uint)indexLen, 0, visited, items, c);
        Require(items.Count > 0, "Empty DX PACK archive.");
        return items;
    }

    private static void ReadDir(
        IBinarySource s,
        byte[] index,
        string root,
        int dirOffset,
        uint baseOffset,
        int depth,
        HashSet<int> visited,
        List<Item> items,
        OperationContext c)
    {
        Require(depth <= MaxTreeDepth, "DX PACK directory nesting exceeded.");
        Require(visited.Add(dirOffset), "Cyclic DX PACK directory reference.");
        Require(dirOffset >= 8 && dirOffset + 4 <= index.Length, "Invalid DX PACK directory offset.");
        int dirCount = I32(index, dirOffset);
        Require(dirCount >= 0 && dirCount <= c.Limits.MaxEntryCount, "Invalid DX PACK directory count.");
        int cur = checked(dirOffset + 4);
        for (int i = 0; i < dirCount; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(cur + 0x28 <= index.Length, "Truncated DX PACK directory entry.");
            string dirName = NameLenient(index.AsSpan(cur, 0x20));
            uint subOff = U32(index, cur + 0x20);
            uint dataOff = U32(index, cur + 0x24);
            Require(subOff > (uint)cur && subOff < (uint)index.Length && dataOff <= s.Length, "Invalid DX PACK subdirectory offset.");
            string childRoot = root.Length == 0 ? dirName : $"{root}/{dirName}";
            ReadDir(s, index, childRoot, (int)subOff, dataOff, depth + 1, visited, items, c);
            cur += 0x28;
        }
        Require(cur + 4 <= index.Length, "Truncated DX PACK file count.");
        int fileCount = I32(index, cur);
        cur += 4;
        if (fileCount == 0) return;
        Require(fileCount > 0 && fileCount <= c.Limits.MaxEntryCount, "Invalid DX PACK file count.");
        for (int i = 0; i < fileCount; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Size(items.Count + 1L, c.Limits.MaxEntryCount);
            Require(cur + 0x28 <= index.Length, "Truncated DX PACK file entry.");
            string fileName = NameLenient(index.AsSpan(cur, 0x20));
            string fullName = root.Length == 0 ? fileName : $"{root}/{fileName}";
            long off = checked((long)baseOffset + U32(index, cur + 0x20));
            long size = U32(index, cur + 0x24);
            Bounds(off, size, s.Length);
            bool isHse = Path.GetExtension(fullName).Equals(".hse", StringComparison.OrdinalIgnoreCase);
            items.Add(isHse
                ? new Item(fullName, off, size, size, ctx =>
                {
                    byte[] data = Bytes(s, off, size, ctx.Limits.MaxExtractionBytes, ctx.CancellationToken);
                    for (int j = 0; j < data.Length; j++) data[j] = unchecked((byte)-data[j]);
                    return data;
                })
                : new Item(fullName, off, size));
            cur += 0x28;
        }
    }
}

// 5. BlackRainbow GSP (structural)
public sealed class BlackRainbowGspArchiveFormat()
    : ClassicArchive("archive.blackrainbow.gsp", "BlackRainbow GSP", "BlackRainbow", ".gsp", ".dat")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 4 + 0x40 || limits.MaxProbeBytes < 4 + 0x40) return false;
        int count = s.ReadInt32LE(0);
        long indexSize = count * 0x40L;
        if (count <= 0 || count > limits.MaxEntryCount || indexSize > limits.MaxIndexBytes) return false;
        long dataOff = 4L + indexSize;
        if (dataOff > s.Length) return false;
        int samples = (int)Math.Min(count, Math.Max(1, Math.Min(16, (limits.MaxProbeBytes - 4) / 0x40)));
        byte[] buf = s.ReadBytesAt(4, samples * 0x40);
        for (int i = 0; i < samples; i++)
        {
            int p = i * 0x40;
            long off = U32(buf, p);
            long size = U32(buf, p + 4);
            if (off < dataOff || checked(off + size) > s.Length) return false;
            if (!Wave6Batch2.IsCleanCString(buf.AsSpan(p + 8, 0x38), true, out string entryName) ||
                string.IsNullOrWhiteSpace(entryName))
                return false;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0), c.Limits.MaxEntryCount);
        int indexSize = Size(count * 0x40L, c.Limits.MaxIndexBytes);
        long dataOff = 4L + indexSize;
        byte[] index = Bytes(s, 4, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        var items = new List<Item>(count);
        for (int i = 0, p = 0; i < count; i++, p += 0x40)
        {
            long off = U32(index, p);
            long size = U32(index, p + 4);
            Require(off >= dataOff, "GSP entry overlaps index.");
            Bounds(off, size, s.Length);
            Require(Wave6Batch2.IsCleanCString(index.AsSpan(p + 8, 0x38), false, out string entryName) &&
                    !string.IsNullOrWhiteSpace(entryName), "Invalid GSP entry name.");
            items.Add(new Item(entryName, off, size));
        }
        return items;
    }
}

// 6. BlackRainbow IMP image archive (structural uint32 keys, XOR+LZSS -> 32-bit BMP)
public sealed class BlackRainbowImpArchiveFormat()
    : ClassicArchive("archive.blackrainbow.imp", "BlackRainbow IMP", "BlackRainbow", ".imp", ".pak")
{
    private static bool TryGetKey(uint sig, out uint key)
    {
        switch (sig)
        {
            case 0x3D66u: key = 0xCE032ADBu; return true;
            case 0x59E8u: key = 0xD36050ECu; return true;
            default: key = 0; return false;
        }
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 0x404 + 0x10 || limits.MaxProbeBytes < 0x404) return false;
        if (!TryGetKey(s.ReadUInt32LE(0), out _)) return false;
        byte[] table = s.ReadBytesAt(4, 0x400);
        uint prev = U32(table, 0);
        bool found = false;
        if (0x404L + prev > s.Length) return false;
        for (int i = 1; i < 0x100; i++)
        {
            uint next = U32(table, i * 4);
            if (next < prev || 0x404L + next > s.Length) return false;
            if (next - prev > 0x10) found = true;
            prev = next;
        }
        return found;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryGetKey(s.ReadUInt32LE(0), out uint key), "Unsupported IMP signature.");
        byte[] keyBytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(keyBytes, key);
        byte[] table = Bytes(s, 4, 0x400, 0x400, c.CancellationToken);
        string baseName = Path.GetFileNameWithoutExtension(name);
        uint offset = U32(table, 0);
        var items = new List<Item>();
        for (int i = 0; i < 0xFF; i++)
        {
            uint next = U32(table, (i + 1) * 4);
            Require(next >= offset, "Invalid IMP offset order.");
            uint size = next - offset;
            if (size > 0x10)
            {
                long entryOff = checked(0x404L + offset);
                Bounds(entryOff, size, s.Length);
                byte[] hdr = Bytes(s, entryOff, 0x10, 0x10, c.CancellationToken);
                int w = Size(U32(hdr, 0), c.Limits.MaxImageDimension);
                int h = Size(U32(hdr, 4), c.Limits.MaxImageDimension);
                uint packedSize = U32(hdr, 8);
                bool hasAlpha = U32(hdr, 12) != 0;
                Bounds(entryOff + 0x10, packedSize, s.Length);
                long unpackedPixels = checked((long)w * h * 4);
                long outBmpSize = checked(54L + unpackedPixels);
                items.Add(new Item($"{baseName}#{i:D3}.bmp", entryOff, checked(0x10L + packedSize), outBmpSize, ctx =>
                {
                    int pixelBytes = Pixels(w, h, ctx.Limits);
                    byte[] packed = Bytes(s, entryOff + 0x10, packedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    for (int j = 0; j < packed.Length; j++)
                        packed[j] ^= keyBytes[j & 3];
                    byte[] bgra = Wave2.Lzss(packed, pixelBytes, cancellationToken: ctx.CancellationToken);
                    return Wave6Batch2.EncodeBgraBmp(w, h, bgra, hasAlpha);
                }));
            }
            offset = next;
        }
        Require(items.Count > 0, "Empty IMP archive.");
        return items;
    }
}

// 7. BlackRainbow SP script archive (magic uint32 -> XOR + RotR8(2))
public sealed class BlackRainbowSpPakArchiveFormat()
    : ClassicArchive("archive.blackrainbow.sppak", "BlackRainbow SP PAK", "BlackRainbow", ".pak")
{
    private static bool TryGetKey(uint sig, out byte key)
    {
        switch (sig)
        {
            case 0x69695669u: key = 0x07; return true;
            case 0x8492E36Fu: key = 0x9C; return true;
            default: key = 0; return false;
        }
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 12 || limits.MaxProbeBytes < 12) return false;
        if (!TryGetKey(s.ReadUInt32LE(0), out _)) return false;
        int count = s.ReadInt32LE(4);
        long indexBytes = count * 4L;
        if (count <= 0 || count > limits.MaxEntryCount || indexBytes > limits.MaxIndexBytes) return false;
        long baseOff = 8L + indexBytes;
        if (baseOff > s.Length) return false;
        int samples = (int)Math.Min(count, Math.Max(1, Math.Min(16, (limits.MaxProbeBytes - 8) / 4)));
        long prev = baseOff;
        for (int i = 0; i < samples; i++)
        {
            long off = checked(baseOff + s.ReadUInt32LE(8 + i * 4L));
            if (off < prev || off > s.Length) return false;
            prev = off;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryGetKey(s.ReadUInt32LE(0), out byte key), "Unsupported SP PAK signature.");
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        int indexBytes = Size(count * 4L, c.Limits.MaxIndexBytes);
        long baseOff = 8L + indexBytes;
        byte[] table = Bytes(s, 8, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        var offsets = new long[count];
        long prev = baseOff;
        for (int i = 0; i < count; i++)
        {
            long off = checked(baseOff + U32(table, i * 4));
            Require(off >= prev && off <= s.Length, "Invalid SP PAK offset table.");
            offsets[i] = off;
            prev = off;
        }
        string baseName = Path.GetFileNameWithoutExtension(name);
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            long off = offsets[i];
            long next = i + 1 < count ? offsets[i + 1] : s.Length;
            long size = next - off;
            Bounds(off, size, s.Length);
            items.Add(new Item($"{baseName}#{i:D4}", off, size, size, ctx =>
            {
                byte[] data = Bytes(s, off, size, ctx.Limits.MaxExtractionBytes, ctx.CancellationToken);
                for (int j = 0; j < data.Length; j++)
                    data[j] = Wave2.RotR8((byte)(data[j] ^ key), 2);
                return data;
            }));
        }
        return items;
    }
}

// 8. Cyberworks APPENDIX (.appendix) — note Wave6Schemes "APP/Csystem" holds image-level AImageSchemes.
public sealed class CyberworksAppArchiveFormat()
    : ClassicArchive("archive.cyberworks.app", "Cyberworks APPENDIX", "Cyberworks", ".appendix")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 24 || limits.MaxProbeBytes < 20) return false;
        long indexOff = 4L + s.ReadInt32LE(0) * 2L;
        if (indexOff <= 4 || indexOff + 16 >= s.Length) return false;
        try
        {
            byte[] toc = Wave6Batch2.DecodeCyberworksToc(s, indexOff, 8, false, limits, CancellationToken.None, out uint packedSize);
            long dataOff = checked(indexOff + 16 + packedSize);
            return CyberworksIndexParser.TryParseAppendix(toc, s.Length, dataOff, limits, out var dir) && dir.Count > 0;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return false;
        }
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long indexOff = 4L + s.ReadInt32LE(0) * 2L;
        byte[] toc = Wave6Batch2.DecodeCyberworksToc(s, indexOff, 8, false, c.Limits, c.CancellationToken, out uint packedSize);
        long dataOff = checked(indexOff + 16 + packedSize);
        Require(CyberworksIndexParser.TryParseAppendix(toc, s.Length, dataOff, c.Limits, out var dir) && dir.Count > 0,
            "Invalid Cyberworks APPENDIX index.");
        return dir.ConvertAll(e => CyberworksIndexParser.ToItem(s, e));
    }
}

internal static class CyberworksIndexParser
{
    internal sealed record EntryInfo(string Name, long Offset, long Size, long Unpacked, bool IsPacked);

    internal static bool TryParseAppendix(byte[] toc, long fileLength, long dataOffset, ResourceLimits limits, out List<EntryInfo> dir)
        => TryParseBinary(toc, fileLength, limits, reversedOrder: false, singleByteType: false, filterArc: null, dataOffset, out dir);

    internal static bool TryParseArc(byte[] toc, long fileLength, int arcIdx, bool reversedOrder, ResourceLimits limits, out List<EntryInfo> dir)
        => TryParseBinary(toc, fileLength, limits, reversedOrder, singleByteType: false, filterArc: arcIdx, dataOffset: 0, out dir);

    internal static bool TryParseOld2(byte[] toc, long fileLength, ResourceLimits limits, out List<EntryInfo> dir)
        => TryParseBinary(toc, fileLength, limits, reversedOrder: false, singleByteType: true, filterArc: null, dataOffset: 0, out dir);

    private static bool TryParseBinary(
        byte[] toc,
        long fileLength,
        ResourceLimits limits,
        bool reversedOrder,
        bool singleByteType,
        int? filterArc,
        long dataOffset,
        out List<EntryInfo> dir)
    {
        dir = [];
        if (toc.Length < 21) return false;
        long pos = 0;
        uint faultId = 100000;
        while (pos < toc.Length)
        {
            if (pos + 4 > toc.Length) return false;
            int entrySize = I32(toc, (int)pos);
            if (entrySize < 0x11 || pos + 4L + entrySize > toc.Length) return false;
            if (singleByteType && entrySize > 0x11) return false;
            int p = (int)pos + 4;
            uint id = U32(toc, p);
            if (id > faultId) id = faultId++;
            uint unpacked = U32(toc, p + 4);
            uint size, relOff;
            if (reversedOrder)
            {
                relOff = U32(toc, p + 8);
                size = U32(toc, p + 12);
            }
            else
            {
                size = U32(toc, p + 8);
                relOff = U32(toc, p + 12);
            }
            byte t0 = toc[p + 16];
            byte t1 = !singleByteType && entrySize >= 18 ? toc[p + 17] : (byte)0;
            int entryArc = 0;
            if (filterArc.HasValue && entrySize >= 0x17)
                entryArc = toc[p + 22];
            pos += 4L + entrySize;

            if (filterArc.HasValue && entryArc != filterArc.Value) continue;
            long fullOff = checked(dataOffset + relOff);
            if (fullOff < 0 || checked(fullOff + size) > fileLength) continue;
            string entryName = id.ToString("D6", CultureInfo.InvariantCulture);
            if (t0 is >= 0x21 and <= 0x7E)
            {
                string ext = !singleByteType && t1 is >= 0x21 and <= 0x7E
                    ? $"{(char)t0}{(char)t1}"
                    : $"{(char)t0}";
                entryName = $"{entryName}.{ext}";
            }
            bool isPacked = unpacked != size && unpacked != 0;
            if (dir.Count + 1 > limits.MaxEntryCount) return false;
            dir.Add(new EntryInfo(entryName, fullOff, size, unpacked, isPacked));
        }
        return dir.Count > 0;
    }

    internal static bool TryParseCsv(byte[] toc, long fileLength, ResourceLimits limits, out List<EntryInfo> dir)
    {
        dir = [];
        string text;
        try { text = Sjis.GetString(toc); }
        catch (DecoderFallbackException) { text = Encoding.Latin1.GetString(toc); }
        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0) continue;
            string[] fields = line.Split(',');
            if (fields.Length != 5) return false;
            if (!uint.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out uint unpacked) ||
                !uint.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out uint size) ||
                !uint.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out uint offset))
                return false;
            if (checked((long)offset + size) > fileLength) return false;
            string ext = fields[4];
            string entryName = string.IsNullOrEmpty(ext) ? fields[0] : Path.ChangeExtension(fields[0], ext);
            if (!Wave2.IsCleanName(entryName)) return false;
            bool isPacked = unpacked != size && unpacked != 0;
            if (dir.Count + 1 > limits.MaxEntryCount) return false;
            dir.Add(new EntryInfo(entryName, offset, size, unpacked, isPacked));
        }
        return dir.Count > 0;
    }

    internal static ClassicArchive.Item ToItem(IBinarySource s, EntryInfo e) =>
        e.IsPacked
            ? new(e.Name, e.Offset, e.Size, e.Unpacked, ctx =>
            {
                byte[] packed = Bytes(s, e.Offset, e.Size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                return Wave2.Lzss(packed, Size(e.Unpacked, ctx.Limits.MaxExtractionBytes), cancellationToken: ctx.CancellationToken);
            })
            : new(e.Name, e.Offset, e.Size);

    internal static Wave6Batch2.SimpleEntry ToSimpleEntry(IBinarySource s, EntryInfo e) =>
        e.IsPacked
            ? new(e.Name, e.Offset, e.Size, e.Unpacked, ctx =>
            {
                byte[] packed = Bytes(s, e.Offset, e.Size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                return Wave2.Lzss(packed, Size(e.Unpacked, ctx.Limits.MaxExtractionBytes), cancellationToken: ctx.CancellationToken);
            })
            : new(e.Name, e.Offset, e.Size);
}

// 9-10. Cyberworks DAT / DAT2024 (companion TOC archive)
public abstract class CyberworksDatArchiveBase(string id, string display, bool reversed2024)
    : ClassicFormat(id, display, "Cyberworks", ".dat", ".04", ".05", ".06", ".app"), IArchiveFormat, IFormatProbe
{
    private static readonly Regex ArcRe = new(@"^.+0?(?<num>[4568])(?<idx>[a-z])?(?:\..*)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DatRe = new(@"^(?<name>d[a-z]+?)(?<idx>[ah])?\.dat$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PatchRe = new(@"^patch0(?<num>[2468])\.dat$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    internal static readonly Regex OldArcRe = new(@"^Arc0(?<num>[235])\..*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool TryParseModernName(string fileName, out string tocName, out int arcIdx)
    {
        arcIdx = 0;
        Match m = ArcRe.Match(fileName);
        if (m.Success)
        {
            char num = m.Groups["num"].Value[0];
            int idxNum = num switch { '4' => 1, '5' => 2, '6' => 3, '8' => 7, _ => -1 };
            if (idxNum >= 0)
            {
                if (m.Groups["idx"].Success)
                    arcIdx = char.ToUpperInvariant(m.Groups["idx"].Value[0]) - '@';
                int start = m.Groups["num"].Index;
                int len = m.Groups["num"].Length + (m.Groups["idx"].Success ? m.Groups["idx"].Length : 0);
                tocName = string.Concat(fileName.AsSpan(0, start), idxNum.ToString(CultureInfo.InvariantCulture), fileName.AsSpan(start + len));
                return true;
            }
        }
        m = DatRe.Match(fileName);
        if (m.Success)
        {
            string stem = m.Groups["name"].Value;
            if (m.Groups["idx"].Success && char.ToLowerInvariant(m.Groups["idx"].Value[0]) == 'a')
                arcIdx = 1;
            tocName = $"{stem}h.dat";
            return !string.Equals(tocName, fileName, StringComparison.OrdinalIgnoreCase);
        }
        m = PatchRe.Match(fileName);
        if (m.Success)
        {
            int idxNum = m.Groups["num"].Value[0] - '0' - 1;
            int start = m.Groups["num"].Index;
            tocName = string.Concat(fileName.AsSpan(0, start), idxNum.ToString(CultureInfo.InvariantCulture), fileName.AsSpan(start + 1));
            return true;
        }
        tocName = string.Empty;
        return false;
    }

    internal static bool TryParseOldName(string fileName, out string tocName)
    {
        Match m = OldArcRe.Match(fileName);
        if (m.Success)
        {
            int idxNum = m.Groups["num"].Value[0] switch { '2' => 0, '3' => 1, '5' => 4, _ => -1 };
            if (idxNum >= 0)
            {
                int start = m.Groups["num"].Index;
                tocName = string.Concat(fileName.AsSpan(0, start), idxNum.ToString(CultureInfo.InvariantCulture), fileName.AsSpan(start + 1));
                return true;
            }
        }
        tocName = string.Empty;
        return false;
    }

    FormatProbeResult IFormatProbe.Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            string fileName = Wave6Batch2.BaseFileName(virtualName);
            if (source.Length > 0 && limits.MaxProbeBytes > 0 && Extension(virtualName) &&
                !Wave6Batch2.IsAllZeroOrStandardMagic(source, limits) &&
                (TryParseModernName(fileName, out _, out _) || TryParseOldName(fileName, out _)))
                return new FormatProbeResult(FormatId, 0.35, [$"{DisplayName} companion archive candidate"]);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { }
        return FormatProbeResult.NoMatch(FormatId);
    }

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits) =>
        ((IFormatProbe)this).Probe(name, source, limits).IsMatch;

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (context.CompanionResolver is null)
                return Result<IArchiveSession>.Fail(DiagnosticCode.MissingCompanion,
                    "Cyberworks archive requires a companion TOC file via CompanionResolver.", virtualName);

            string fileName = Wave6Batch2.BaseFileName(virtualName);
            string? tocName = null;
            int arcIdx = 0;

            bool hasArc06 = !string.Equals(fileName, "Arc06.dat", StringComparison.OrdinalIgnoreCase);
            if (hasArc06)
            {
                using IBinarySource? meta = await Wave6Batch2.TryOpenCompanionCaseAsync(context.CompanionResolver, "Arc06.dat", context).ConfigureAwait(false);
                if (meta is { Length: > 0 and <= 0x1000 } && TryParseOldName(fileName, out string oldToc))
                    tocName = oldToc;
            }
            if (tocName is null && !TryParseModernName(fileName, out tocName, out arcIdx))
                return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "Archive filename does not match Cyberworks pattern.", virtualName);

            using IBinarySource? tocSrc = await Wave6Batch2.TryOpenCompanionCaseAsync(context.CompanionResolver, tocName, context).ConfigureAwait(false);
            if (tocSrc is null)
                return Result<IArchiveSession>.Fail(DiagnosticCode.MissingCompanion,
                    $"Required Cyberworks companion TOC '{tocName}' not found.", virtualName);

            byte[] toc = Wave6Batch2.DecodeCyberworksToc(tocSrc, 0, 8, reversed2024, context.Limits, context.CancellationToken, out _);
            Require(CyberworksIndexParser.TryParseArc(toc, source.Length, arcIdx, reversed2024, context.Limits, out var dir),
                "Invalid Cyberworks TOC index.");
            var entries = dir.ConvertAll(e => CyberworksIndexParser.ToSimpleEntry(source, e));
            return Result<IArchiveSession>.Ok(new Wave6Batch2.SimpleArchiveSession(FormatId, EngineFamily, virtualName, source, entries));
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(ex, virtualName);
        }
    }
}

public sealed class CyberworksDatArchiveFormat()
    : CyberworksDatArchiveBase("archive.cyberworks.dat", "Cyberworks DAT", reversed2024: false);

public sealed class CyberworksDat2024ArchiveFormat()
    : CyberworksDatArchiveBase("archive.cyberworks.dat2024", "Cyberworks DAT (2024)", reversed2024: true);

// 11-12. Cyberworks Old DAT (CSV / binary 0x11-byte records)
public abstract class CyberworksOldDatArchiveBase(string id, string display, bool binaryIndex)
    : ClassicFormat(id, display, "Cyberworks", ".dat"), IArchiveFormat, IFormatProbe
{
    FormatProbeResult IFormatProbe.Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            string fileName = Wave6Batch2.BaseFileName(virtualName);
            if (source.Length > 0 && limits.MaxProbeBytes > 0 && Extension(virtualName) &&
                !Wave6Batch2.IsAllZeroOrStandardMagic(source, limits) &&
                CyberworksDatArchiveBase.TryParseOldName(fileName, out _))
                return new FormatProbeResult(FormatId, 0.35, [$"{DisplayName} companion archive candidate"]);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { }
        return FormatProbeResult.NoMatch(FormatId);
    }

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits) =>
        ((IFormatProbe)this).Probe(name, source, limits).IsMatch;

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (context.CompanionResolver is null)
                return Result<IArchiveSession>.Fail(DiagnosticCode.MissingCompanion,
                    "Cyberworks legacy archive requires a companion TOC file via CompanionResolver.", virtualName);
            string fileName = Wave6Batch2.BaseFileName(virtualName);
            if (!CyberworksDatArchiveBase.TryParseOldName(fileName, out string tocName))
                return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "Archive filename does not match legacy Cyberworks pattern.", virtualName);
            using IBinarySource? tocSrc = await Wave6Batch2.TryOpenCompanionCaseAsync(context.CompanionResolver, tocName, context).ConfigureAwait(false);
            if (tocSrc is null)
                return Result<IArchiveSession>.Fail(DiagnosticCode.MissingCompanion,
                    $"Required Cyberworks companion TOC '{tocName}' not found.", virtualName);
            byte[] toc = Wave6Batch2.DecodeCyberworksToc(tocSrc, 0, 4, false, context.Limits, context.CancellationToken, out _);
            bool ok = binaryIndex
                ? CyberworksIndexParser.TryParseOld2(toc, source.Length, context.Limits, out var dir)
                : CyberworksIndexParser.TryParseCsv(toc, source.Length, context.Limits, out dir);
            Require(ok, "Invalid legacy Cyberworks TOC index.");
            var entries = dir.ConvertAll(e => CyberworksIndexParser.ToSimpleEntry(source, e));
            return Result<IArchiveSession>.Ok(new Wave6Batch2.SimpleArchiveSession(FormatId, EngineFamily, virtualName, source, entries));
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(ex, virtualName);
        }
    }
}

public sealed class CyberworksOldDatArchiveFormat()
    : CyberworksOldDatArchiveBase("archive.cyberworks.olddat", "Cyberworks Old DAT", binaryIndex: false);

public sealed class CyberworksOldDat2ArchiveFormat()
    : CyberworksOldDatArchiveBase("archive.cyberworks.olddat2", "Cyberworks Old DAT v2", binaryIndex: true);

// 13. Cyberworks DATA (DataXX.dat + companion Data00.dat, Wave6Schemes "DATA/Csystem")
public sealed class CyberworksDataArchiveFormat()
    : ClassicFormat("archive.cyberworks.data", "Cyberworks DATA", "Cyberworks", ".dat"), IArchiveFormat, IFormatProbe
{
    private static readonly Regex DataNameRe = new(@"^Data(?<idx>\d+)\.dat$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Lazy<int[]> ExtraHeaderSizes = new(LoadExtraHeaderSizes);

    private static int[] LoadExtraHeaderSizes()
    {
        var sizes = new List<int>();
        foreach (JsonElement el in Wave6Schemes.GetObjectValues("DATA/Csystem", "KnownSchemes"))
        {
            if (el.TryGetProperty("ExtraHeaderSize", out JsonElement prop) && prop.TryGetInt32(out int v) && v >= 0 && !sizes.Contains(v))
                sizes.Add(v);
        }
        if (sizes.Count == 0) { sizes.Add(0); sizes.Add(4); }
        return [.. sizes];
    }

    private static bool TryParseIndex(string fileName, out int arcIndex)
    {
        arcIndex = 0;
        Match m = DataNameRe.Match(fileName);
        if (!m.Success) return false;
        if (!int.TryParse(m.Groups["idx"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out arcIndex))
            return false;
        return arcIndex > 0;
    }

    FormatProbeResult IFormatProbe.Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length > 0 && limits.MaxProbeBytes > 0 && Extension(virtualName) &&
                !Wave6Batch2.IsAllZeroOrStandardMagic(source, limits) &&
                TryParseIndex(Wave6Batch2.BaseFileName(virtualName), out _))
                return new FormatProbeResult(FormatId, 0.35, ["Cyberworks DATA companion archive candidate"]);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { }
        return FormatProbeResult.NoMatch(FormatId);
    }

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits) =>
        ((IFormatProbe)this).Probe(name, source, limits).IsMatch;

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (context.CompanionResolver is null)
                return Result<IArchiveSession>.Fail(DiagnosticCode.MissingCompanion,
                    "Cyberworks DATA archive requires companion Data00.dat via CompanionResolver.", virtualName);
            if (!TryParseIndex(Wave6Batch2.BaseFileName(virtualName), out int arcIndex))
                return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "Archive filename does not match DataXX.dat pattern.", virtualName);
            using IBinarySource? tocSrc = await Wave6Batch2.TryOpenCompanionCaseAsync(context.CompanionResolver, "Data00.dat", context).ConfigureAwait(false);
            if (tocSrc is null)
                return Result<IArchiveSession>.Fail(DiagnosticCode.MissingCompanion, "Required companion 'Data00.dat' not found.", virtualName);
            byte[] toc = Bytes(tocSrc, 0, tocSrc.Length, context.Limits.MaxIndexBytes, context.CancellationToken);

            foreach (int extraSize in ExtraHeaderSizes.Value)
            {
                if (TryScan(toc, arcIndex, extraSize, source.Length, context.Limits, out var dir) && dir.Count > 0)
                {
                    var entries = dir.ConvertAll(e => CyberworksIndexParser.ToSimpleEntry(source, e));
                    return Result<IArchiveSession>.Ok(new Wave6Batch2.SimpleArchiveSession(FormatId, EngineFamily, virtualName, source, entries));
                }
            }
            return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "Failed to parse Cyberworks Data00.dat index.", virtualName);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(ex, virtualName);
        }
    }

    private static bool TryScan(byte[] toc, int arcIndex, int extraHeaderSize, long fileLength, ResourceLimits limits, out List<CyberworksIndexParser.EntryInfo> dir)
    {
        dir = [];
        long pos = 0;
        if (pos + 4 > toc.Length) return false;
        int fileCount = I32(toc, 0);
        pos += 4;
        if (fileCount <= 0 || arcIndex >= fileCount || fileCount > 4096) return false;
        long recordStride = 0x0CL + extraHeaderSize;
        for (int i = 0; i < fileCount; i++)
        {
            if (pos + 4 > toc.Length) return false;
            int entryCount = I32(toc, (int)pos);
            pos += 4;
            if (entryCount < 0 || entryCount > limits.MaxEntryCount) return false;
            if (pos + entryCount * recordStride > toc.Length) return false;
            for (int j = 0; j < entryCount; j++)
            {
                if (i == arcIndex)
                {
                    uint unpacked = U32(toc, (int)pos);
                    uint size = U32(toc, (int)pos + 4);
                    uint offset = U32(toc, (int)pos + 8);
                    if (checked((long)offset + size) > fileLength) return false;
                    dir.Add(new CyberworksIndexParser.EntryInfo(j.ToString("D4", CultureInfo.InvariantCulture), offset, size, unpacked, unpacked != 0));
                }
                pos += recordStride;
            }
            if (pos + 4 > toc.Length) return false;
            int chunkACount = I32(toc, (int)pos);
            pos += 4;
            if (chunkACount < 0 || chunkACount > 0x100000) return false;
            for (int j = 0; j < chunkACount; j++)
            {
                pos += 0x0C;
                if (pos + 4 > toc.Length) return false;
                int extraCount = I32(toc, (int)pos);
                pos += 4;
                if (extraCount < 0 || extraCount > 0x100000) return false;
                long skip = (extraCount - 1L) * 4L + extraCount * 0x0CL;
                if (skip < 0 || pos + skip > toc.Length) return false;
                pos += skip;
            }
            if (pos + 4 > toc.Length) return false;
            int chunkBCount = I32(toc, (int)pos);
            pos += 4;
            if (chunkBCount != 0)
            {
                pos += 4;
                if (pos + 4 > toc.Length) return false;
                int extraB = I32(toc, (int)pos);
                pos += 4;
                if (extraB < 0 || extraB > 0x100000) return false;
                long skip = extraB * 8L;
                if (pos + skip > toc.Length) return false;
                pos += skip;
            }
        }
        return pos == toc.Length;
    }
}

// 14. Cyberworks P8 PAK (structural .pak)
public sealed class CyberworksP8ArchiveFormat()
    : ClassicArchive("archive.cyberworks.p8", "Cyberworks P8 PAK", "Cyberworks", ".pak")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 4 + 0x1C || limits.MaxProbeBytes < 4 + 0x1C) return false;
        int count = s.ReadInt32LE(0);
        long indexBytes = count * 0x1CL;
        if (count <= 0 || count > limits.MaxEntryCount || indexBytes > limits.MaxIndexBytes) return false;
        long indexEnd = 4L + indexBytes;
        if (indexEnd > s.Length) return false;
        int samples = (int)Math.Min(count, Math.Max(1, Math.Min(16, (limits.MaxProbeBytes - 4) / 0x1C)));
        byte[] buf = s.ReadBytesAt(4, samples * 0x1C);
        int nonEmpty = 0;
        for (int i = 0; i < samples; i++)
        {
            int p = i * 0x1C;
            if (buf[p] == 0)
            {
                for (int k = 0; k < 0x10; k++)
                    if (buf[p + k] != 0) return false;
                continue;
            }
            if (!Wave6Batch2.IsCleanCString(buf.AsSpan(p, 0x10), true, out _)) return false;
            long size = U32(buf, p + 0x10);
            long off = U32(buf, p + 0x18);
            if (off < indexEnd || checked(off + size) > s.Length) return false;
            nonEmpty++;
        }
        return nonEmpty > 0;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0), c.Limits.MaxEntryCount);
        int indexBytes = Size(count * 0x1CL, c.Limits.MaxIndexBytes);
        long indexEnd = 4L + indexBytes;
        byte[] index = Bytes(s, 4, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        var items = new List<Item>(count);
        for (int i = 0, p = 0; i < count; i++, p += 0x1C)
        {
            if (index[p] == 0) continue;
            Require(Wave6Batch2.IsCleanCString(index.AsSpan(p, 0x10), false, out string entryName), "Invalid P8 entry name.");
            long size = U32(index, p + 0x10);
            long off = U32(index, p + 0x18);
            Require(off >= indexEnd, "P8 entry overlaps index.");
            Bounds(off, size, s.Length);
            items.Add(new Item(entryName, off, size));
        }
        Require(items.Count > 0, "Empty P8 archive.");
        return items;
    }
}

// 15. DxLib MED ('MD', optional caller-supplied script key; Wave6Schemes "MED" loaded for scheme count)
public sealed class DxLibMedArchiveFormat()
    : ClassicArchive("archive.dxlib.med", "DxLib MED", "DxLib", ".med", ".dat")
{
    private static readonly Lazy<int> BundledScriptKeyCount = new(() => Wave6Schemes.GetObjectValues("MED", "KnownSchemes").Count);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 0x10 || limits.MaxProbeBytes < 0x10 || !Magic(s, "MD"u8)) return false;
        int entryLength = s.ReadUInt16LE(4);
        int count = s.ReadUInt16LE(6);
        long indexBytes = count * (long)entryLength;
        if (entryLength <= 8 || entryLength > 0x200 || count <= 0 || count > limits.MaxEntryCount || indexBytes > limits.MaxIndexBytes)
            return false;
        long indexEnd = 0x10L + indexBytes;
        if (indexEnd > s.Length) return false;
        int nameLen = entryLength - 8;
        int samples = (int)Math.Min(count, Math.Max(1, Math.Min(16, (limits.MaxProbeBytes - 0x10) / entryLength)));
        if (samples <= 0) return false;
        byte[] buf = s.ReadBytesAt(0x10, samples * entryLength);
        for (int i = 0; i < samples; i++)
        {
            int p = i * entryLength;
            if (!Wave6Batch2.IsCleanCString(buf.AsSpan(p, nameLen), false, out _)) return false;
            long size = U32(buf, p + nameLen);
            long off = U32(buf, p + nameLen + 4);
            if (off < indexEnd || checked(off + size) > s.Length) return false;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int entryLength = s.ReadUInt16LE(4);
        int count = Size(s.ReadUInt16LE(6), c.Limits.MaxEntryCount);
        int nameLen = entryLength - 8;
        int indexBytes = Size(count * (long)entryLength, c.Limits.MaxIndexBytes);
        long indexEnd = 0x10L + indexBytes;
        byte[] index = Bytes(s, 0x10, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        bool isScriptArc = Path.GetFileNameWithoutExtension(name).EndsWith("_scr", StringComparison.OrdinalIgnoreCase);
        byte[]? scriptKey = null;
        if (isScriptArc)
        {
            string? callerKey = Key(c, "med_key");
            if (!string.IsNullOrEmpty(callerKey))
                scriptKey = Sjis.GetBytes(callerKey);
            _ = BundledScriptKeyCount.Value;
        }

        var items = new List<Item>(count);
        for (int i = 0, p = 0; i < count; i++, p += entryLength)
        {
            Require(Wave6Batch2.IsCleanCString(index.AsSpan(p, nameLen), false, out string entryName), "Invalid MED entry name.");
            long size = U32(index, p + nameLen);
            long off = U32(index, p + nameLen + 4);
            Require(off >= indexEnd, "MED entry overlaps index.");
            Bounds(off, size, s.Length);
            if (scriptKey is { Length: > 0 } && size > 0x10)
            {
                byte[] keyCopy = scriptKey;
                items.Add(new Item(entryName, off, size, size, ctx =>
                {
                    byte[] data = Bytes(s, off, size, ctx.Limits.MaxExtractionBytes, ctx.CancellationToken);
                    if (I32(data, 0) + 0x10 == data.Length)
                    {
                        for (int j = 0x10; j < data.Length; j++)
                            data[j] = unchecked((byte)(data[j] + keyCopy[j % keyCopy.Length]));
                    }
                    return data;
                }));
            }
            else
            {
                items.Add(new Item(entryName, off, size));
            }
        }
        return items;
    }
}

// 16. Entis / Terios PAC (structural .pac, fixed 0x40000 data base)
public sealed class EntisTeriosPacArchiveFormat()
    : ClassicArchive("archive.entis.teriospac", "Terios PAC", "Entis / Terios", ".pac")
{
    private const long DataBase = 0x40000;
    private const int MaxEntries = 0x2000;
    private static readonly Lazy<byte[]> DefaultPassword = new(() =>
        Sjis.GetBytes("パブロ・ディエゴ・ホセ・フランチスコ・ド・ポール・ジャン・ネボムチェーノ・クリスバン・ クリスピアノ・ド・ラ・ンチシュ・トリニダット・ルイス・イ・ピカソのシプリアーノ･サンティシマ･トリニダードは三位一体の事だったりする"));

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < DataBase || limits.MaxProbeBytes < 0x20) return false;
        byte[] buf = s.ReadBytesAt(0, 0x20);
        if (buf[0] == 0x20) return false;
        int nameLen = FindSpaceNameEnd(buf.AsSpan(0, 0x18));
        if (nameLen <= 0) return false;
        long off = checked(DataBase + U32(buf, 0x18));
        long size = U32(buf, 0x1C);
        return checked(off + size) <= s.Length;
    }

    private static int FindSpaceNameEnd(ReadOnlySpan<byte> nameBytes)
    {
        for (int i = 0; i < nameBytes.Length; i++)
        {
            if (nameBytes[i] < 0x20) return -1;
            if (nameBytes[i] == 0x20) return i;
        }
        return -1;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        var items = new List<Item>();
        long indexOff = 0;
        while (indexOff + 0x20 <= s.Length && indexOff < DataBase && items.Count < MaxEntries)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            byte[] buf = Bytes(s, indexOff, 0x20, 0x20, c.CancellationToken);
            if (buf[0] == 0x20) break;
            int nameLen = FindSpaceNameEnd(buf.AsSpan(0, 0x18));
            Require(nameLen > 0, "Invalid Terios PAC entry name.");
            string entryName = Sjis.GetString(buf, 0, nameLen);
            long off = checked(DataBase + U32(buf, 0x18));
            long size = U32(buf, 0x1C);
            Bounds(off, size, s.Length);
            Size(items.Count + 1L, c.Limits.MaxEntryCount);
            if (size > 0 && s.ReadUInt8(off) == 0)
            {
                items.Add(new Item(entryName, off, size, size - 1, ctx =>
                {
                    byte[] data = Bytes(s, off + 1, size - 1, ctx.Limits.MaxExtractionBytes, ctx.CancellationToken);
                    byte[] pw = DefaultPassword.Value;
                    int k = 0;
                    for (int j = 0; j < data.Length; j++)
                    {
                        data[j] ^= (byte)~pw[k++];
                        if (k >= pw.Length) k = 0;
                    }
                    return data;
                }));
            }
            else
            {
                items.Add(new Item(entryName, off, size));
            }
            indexOff += 0x20;
        }
        Require(items.Count > 0 && items.Count < MaxEntries, "Invalid or empty Terios PAC archive.");
        return items;
    }
}

// 17-19. Eushully GPC / SND / SNR (companion .GPH / .SNH index archives)
public abstract class EushullyHArchiveBase(string id, string display, string ext, string entryExt, bool wrapWav)
    : ClassicFormat(id, display, "Eushully", ext), IArchiveFormat, IFormatProbe
{
    FormatProbeResult IFormatProbe.Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length > 0 && limits.MaxProbeBytes > 0 && Extension(virtualName) &&
                !Wave6Batch2.IsAllZeroOrStandardMagic(source, limits))
                return new FormatProbeResult(FormatId, 0.40, [$"{DisplayName} companion-indexed archive candidate"]);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { }
        return FormatProbeResult.NoMatch(FormatId);
    }

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits) =>
        ((IFormatProbe)this).Probe(name, source, limits).IsMatch;

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (!Extension(virtualName))
                return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, $"Expected {KnownExtensions[0]} file.", virtualName);
            if (context.CompanionResolver is null)
                return Result<IArchiveSession>.Fail(DiagnosticCode.MissingCompanion,
                    "Eushully archive requires companion *H index via CompanionResolver.", virtualName);

            string fileName = Wave6Batch2.BaseFileName(virtualName);
            string extText = Path.GetExtension(fileName);
            if (extText.Length != 4 || char.ToUpperInvariant(extText[3]) == 'H')
                return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "Invalid Eushully archive extension.", virtualName);
            string hChar = char.IsUpper(extText[1]) ? "H" : "h";
            string idxName = Path.ChangeExtension(fileName, string.Concat(extText.AsSpan(0, 3), hChar));
            using IBinarySource? idxSrc = await Wave6Batch2.TryOpenCompanionCaseAsync(context.CompanionResolver, idxName, context).ConfigureAwait(false);
            if (idxSrc is null)
                return Result<IArchiveSession>.Fail(DiagnosticCode.MissingCompanion,
                    $"Required Eushully companion index '{idxName}' not found.", virtualName);

            byte[] idx = Bytes(idxSrc, 0, idxSrc.Length, context.Limits.MaxIndexBytes, context.CancellationToken);
            var raw = new List<(string Name, long Offset)>();
            int pos = 0;
            while (pos < idx.Length)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                int nameLen = idx[pos++];
                Require(nameLen > 0 && pos + nameLen + 4 <= idx.Length, "Truncated Eushully companion index.");
                byte[] nameBuf = new byte[nameLen];
                for (int i = 0; i < nameLen; i++)
                    nameBuf[i] = (byte)(idx[pos + i] ^ 0xFF);
                pos += nameLen;
                string entryName = Sjis.GetString(nameBuf) + entryExt;
                long offset = U32(idx, pos);
                pos += 4;
                Require(offset <= source.Length && Wave2.IsCleanName(entryName), "Invalid Eushully index entry.");
                Size(raw.Count + 1L, context.Limits.MaxEntryCount);
                raw.Add((entryName, offset));
            }
            Require(raw.Count > 0, "Empty Eushully companion index.");
            raw.Sort((a, b) => a.Offset.CompareTo(b.Offset));

            var entries = new List<Wave6Batch2.SimpleEntry>(raw.Count);
            for (int i = 0; i < raw.Count; i++)
            {
                long off = raw[i].Offset;
                long next = i + 1 < raw.Count ? raw[i + 1].Offset : source.Length;
                long size = next - off;
                Bounds(off, size, source.Length);
                if (wrapWav && size >= 0x16)
                {
                    uint dataSize = source.ReadUInt32LE(off + 0x11);
                    if (0x15L + dataSize <= size)
                    {
                        long wavSize = checked(0x2CL + dataSize);
                        entries.Add(new Wave6Batch2.SimpleEntry(raw[i].Name, off, size, wavSize, ctx =>
                        {
                            int len = Size(wavSize, ctx.Limits.MaxExtractionBytes);
                            byte[] wav = new byte[len];
                            "RIFF"u8.CopyTo(wav.AsSpan(0));
                            BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4), dataSize + 0x24u);
                            "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
                            wav[0x10] = 0x10;
                            source.ReadExactlyAt(off + 1, wav.AsSpan(0x14, 0x10));
                            "data"u8.CopyTo(wav.AsSpan(0x24));
                            BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(0x28), dataSize);
                            source.ReadExactlyAt(off + 0x15, wav.AsSpan(0x2C, (int)dataSize));
                            return wav;
                        }));
                        continue;
                    }
                }
                entries.Add(new Wave6Batch2.SimpleEntry(raw[i].Name, off, size));
            }
            return Result<IArchiveSession>.Ok(new Wave6Batch2.SimpleArchiveSession(FormatId, EngineFamily, virtualName, source, entries));
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(ex, virtualName);
        }
    }
}

public sealed class EushullyGpcArchiveFormat()
    : EushullyHArchiveBase("archive.eushully.gpc", "Eushully GPC", ".gpc", ".gpcf", wrapWav: false);

public sealed class EushullySndArchiveFormat()
    : EushullyHArchiveBase("archive.eushully.snd", "Eushully SND", ".snd", ".wav", wrapWav: true);

public sealed class EushullySnrArchiveFormat()
    : EushullyHArchiveBase("archive.eushully.snr", "Eushully SNR", ".snr", "", wrapWav: false);

// 20. F&C Co. MRG0 ('mrg0')
public sealed class Fc01Mrg0ArchiveFormat()
    : ClassicArchive("archive.fc01.mrg0", "F&C MRG0", "F&C Co.", ".mrg", ".mrg0")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 0x10 + 0x4C || limits.MaxProbeBytes < 0x10 + 0x4C || !Magic(s, "mrg0"u8))
            return false;
        int count = s.ReadInt32LE(4);
        long dataOff = s.ReadUInt32LE(8);
        long indexBytes = count * 0x4CL;
        if (count <= 0 || count > limits.MaxEntryCount || indexBytes > limits.MaxIndexBytes) return false;
        if (dataOff < 0x10L + indexBytes || dataOff > s.Length) return false;
        byte[] first = s.ReadBytesAt(0x10, 0x44);
        if (!Wave6Batch2.IsCleanCString(first.AsSpan(0, 0x40), false, out _)) return false;
        long size = U32(first, 0x40);
        return checked(dataOff + size) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        long dataOff = s.ReadUInt32LE(8);
        int indexBytes = Size(count * 0x4CL, c.Limits.MaxIndexBytes);
        Require(dataOff >= 0x10L + indexBytes && dataOff <= s.Length, "Invalid MRG0 header.");
        byte[] index = Bytes(s, 0x10, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        var items = new List<Item>(count);
        for (int i = 0, p = 0; i < count; i++, p += 0x4C)
        {
            Require(Wave6Batch2.IsCleanCString(index.AsSpan(p, 0x40), false, out string entryName), "Invalid MRG0 entry name.");
            long size = U32(index, p + 0x40);
            Bounds(dataOff, size, s.Length);
            items.Add(new Item(entryName, dataOff, size));
            dataOff = checked(dataOff + size);
        }
        return items;
    }
}

// 21. FC01 / AGSI PAK (plain 'PACK' or rotated header + MT19937 index + optional DES-ECB via Wave6Schemes "PAK/AGSI")
public sealed class Fc01AgsiPakArchiveFormat()
    : ClassicArchive("archive.fc01.agsipak", "FC01 AGSI PAK", "F&C Co. / AGSI", ".pak")
{
    private static readonly Lazy<Dictionary<string, List<byte[]>>> KnownKeysByArchive = new(LoadKnownKeys);

    private static Dictionary<string, List<byte[]>> LoadKnownKeys()
    {
        var map = new Dictionary<string, List<byte[]>>(StringComparer.OrdinalIgnoreCase);
        if (!Wave6Schemes.TryGetScheme("PAK/AGSI", out JsonElement scheme) ||
            !scheme.TryGetProperty("KnownSchemes", out JsonElement known) ||
            known.ValueKind != JsonValueKind.Object)
            return map;
        foreach (JsonProperty game in known.EnumerateObject())
        {
            if (game.Value.ValueKind != JsonValueKind.Object) continue;
            foreach (JsonProperty arc in game.Value.EnumerateObject())
            {
                byte[]? key = Wave6Schemes.DecodeBase64(arc.Value);
                if (key is not { Length: 8 }) continue;
                if (!map.TryGetValue(arc.Name, out var list))
                {
                    list = [];
                    map[arc.Name] = list;
                }
                if (!list.Any(existing => existing.AsSpan().SequenceEqual(key)))
                    list.Add(key);
            }
        }
        return map;
    }

    // Legacy 1998 MT19937 initialization (69069 * seed + 1) matching ArcFormats/MersenneTwister.cs.
    private sealed class AgsiMersenneTwister
    {
        private const int StateLength = 624;
        private const int StateM = 397;
        private const uint MatrixA = 0x9908B0DFu;
        private readonly uint[] _mt = new uint[StateLength];
        private int _mti;

        public AgsiMersenneTwister(uint seed)
        {
            for (_mti = 0; _mti < _mt.Length; _mti++)
            {
                uint upper = seed & 0xFFFF0000u;
                seed = unchecked(69069u * seed + 1u);
                _mt[_mti] = upper | ((seed & 0xFFFF0000u) >> 16);
                seed = unchecked(69069u * seed + 1u);
            }
        }

        public uint Next()
        {
            uint y;
            if (_mti >= StateLength)
            {
                int kk;
                for (kk = 0; kk < StateLength - StateM; kk++)
                {
                    y = (_mt[kk] & 0x80000000u) | (_mt[kk + 1] & 0x7FFFFFFFu);
                    _mt[kk] = _mt[kk + StateM] ^ (y >> 1) ^ ((y & 1) != 0 ? MatrixA : 0);
                }
                for (; kk < StateLength - 1; kk++)
                {
                    y = (_mt[kk] & 0x80000000u) | (_mt[kk + 1] & 0x7FFFFFFFu);
                    _mt[kk] = _mt[kk + StateM - StateLength] ^ (y >> 1) ^ ((y & 1) != 0 ? MatrixA : 0);
                }
                y = (_mt[StateLength - 1] & 0x80000000u) | (_mt[0] & 0x7FFFFFFFu);
                _mt[StateLength - 1] = _mt[StateM - 1] ^ (y >> 1) ^ ((y & 1) != 0 ? MatrixA : 0);
                _mti = 0;
            }
            y = _mt[_mti++];
            y ^= y >> 11;
            y ^= (y << 7) & 0x9D2C5680u;
            y ^= (y << 15) & 0xEFC60000u;
            y ^= y >> 18;
            return y;
        }
    }

    private static void DecryptHeader(byte[] header, byte k1, byte k2)
    {
        int shift = k2 & 7;
        if (shift == 0) shift = 1;
        for (int i = 0; i < header.Length; i++)
        {
            byte x = Wave2.RotL8(header[i], shift);
            header[i] = (byte)(x ^ k1++);
        }
    }

    private static void DecryptIndex(byte[] data, uint seed)
    {
        var rnd = new AgsiMersenneTwister(seed);
        for (int i = 0; i < data.Length; i++)
        {
            uint key = rnd.Next();
            int shift = (int)(key & 7);
            if (shift == 0) shift = 1;
            byte x = Wave2.RotL8(data[i], shift);
            data[i] = (byte)(key ^ x);
        }
    }

    private static bool TryReadHeader(IBinarySource s, ResourceLimits limits, out int count, out int recordSize, out bool encrypted, out long dataOffset)
    {
        count = 0;
        recordSize = 0;
        encrypted = false;
        dataOffset = 0;
        if (s.Length < 12 + 0x11 || limits.MaxProbeBytes < 12) return false;
        byte[] header = s.ReadBytesAt(0, 12);
        if (!header.AsSpan(0, 4).SequenceEqual("PACK"u8))
        {
            byte k1 = s.ReadUInt8(s.Length - 9);
            byte k2 = s.ReadUInt8(s.Length - 6);
            DecryptHeader(header, k1, k2);
            if (!header.AsSpan(0, 4).SequenceEqual("PACK"u8)) return false;
            encrypted = true;
        }
        count = I32(header, 4);
        recordSize = I32(header, 8);
        if (count <= 0 || count > limits.MaxEntryCount || recordSize <= 0x10 || recordSize > 0x100) return false;
        long indexBytes = count * (long)recordSize;
        if (indexBytes > limits.MaxIndexBytes) return false;
        dataOffset = 12L + indexBytes;
        return dataOffset < s.Length;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (Wave6Batch2.IsAllZeroOrStandardMagic(s, limits)) return false;
        if (!TryReadHeader(s, limits, out _, out int recordSize, out bool encrypted, out long dataOffset))
            return false;
        if (limits.MaxProbeBytes < 12 + recordSize) return false;
        byte[] first = s.ReadBytesAt(12, recordSize);
        if (encrypted) DecryptIndex(first, 7524u);
        long size = U32(first, 4);
        int method = I32(first, 8);
        long off = checked(dataOffset + U32(first, 12));
        if (method is < 0 or > 7 || checked(off + size) > s.Length) return false;
        return Wave6Batch2.IsCleanCString(first.AsSpan(0x10, recordSize - 0x10), false, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadHeader(s, c.Limits, out int count, out int recordSize, out bool encrypted, out long dataOffset),
            "Invalid AGSI PAK header.");
        int indexBytes = Size(count * (long)recordSize, c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, 12, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        if (encrypted) DecryptIndex(index, 7524u);

        int nameLen = recordSize - 0x10;
        string arcFile = Wave6Batch2.BaseFileName(name).ToLowerInvariant();
        var candidates = new List<byte[]>();
        byte[]? callerKey = Wave6Batch2.ParseKeyBytes(Key(c, "agsi_key"));
        if (callerKey is { Length: 8 }) candidates.Add(callerKey);
        if (KnownKeysByArchive.Value.TryGetValue(arcFile, out var schemeKeys))
            candidates.AddRange(schemeKeys);

        var items = new List<Item>(count);
        for (int i = 0, p = 0; i < count; i++, p += recordSize)
        {
            long unpacked = U32(index, p);
            long size = U32(index, p + 4);
            int method = I32(index, p + 8);
            long off = checked(dataOffset + U32(index, p + 12));
            Bounds(off, size, s.Length);
            Require(method is >= 0 and <= 7, "Unsupported AGSI compression method.");
            Require(Wave6Batch2.IsCleanCString(index.AsSpan(p + 0x10, nameLen), false, out string entryName), "Invalid AGSI entry name.");
            bool isEnc = method is 3 or 4 or 5 or 7;
            bool isSpecial = entryName.Equals("Copyright.Dat", StringComparison.OrdinalIgnoreCase);

            if (method is 1 or 4)
            {
                items.Add(new Item(entryName, off, size, unpacked,
                    UnavailableReason: "AGSI RLE compression (method 1/4) is not supported."));
                continue;
            }
            if (method == 0)
            {
                items.Add(new Item(entryName, off, size));
                continue;
            }
            byte[][] keyArray = [.. candidates];
            items.Add(new Item(entryName, off, size, unpacked, ctx =>
            {
                byte[] payload;
                if (isEnc)
                {
                    if (keyArray.Length == 0) throw Protected(true, "agsi_key");
                    payload = DecryptEntry(s, off, size, unpacked, isSpecial, keyArray, ctx);
                }
                else
                {
                    payload = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                }
                return method switch
                {
                    3 => payload,
                    2 or 5 => Wave5Shared.UnpackLzssMsb12_4(payload, Size(unpacked, ctx.Limits.MaxExtractionBytes), ctx.Limits.MaxExtractionBytes, ctx.CancellationToken),
                    6 or 7 => Wave2.Lzss(payload, Size(unpacked, ctx.Limits.MaxExtractionBytes), cancellationToken: ctx.CancellationToken),
                    _ => payload
                };
            }));
        }
        return items;
    }

    private static byte[] DecryptEntry(IBinarySource s, long off, long size, long unpacked, bool isSpecial, byte[][] keys, OperationContext ctx)
    {
        if (size == 0) return [];
        int encSize = (int)(size >= 1032 ? 1032 : size);
        int padded = (encSize + 7) & ~7;
        byte[] cipher = new byte[padded];
        s.ReadExactlyAt(off, cipher.AsSpan(0, encSize));

        foreach (byte[] key in keys)
        {
            byte[] plain;
            try
            {
                using var des = DES.Create();
                des.Mode = CipherMode.ECB;
                des.Padding = PaddingMode.None;
                des.Key = key;
                using ICryptoTransform dec = des.CreateDecryptor();
                plain = new byte[padded];
                dec.TransformBlock(cipher, 0, padded, plain, 0);
            }
            catch (CryptographicException)
            {
                continue;
            }
            int headerSize;
            if (!isSpecial)
            {
                if (encSize < 4) continue;
                headerSize = I32(plain, encSize - 4);
                if (headerSize < 0 || headerSize > encSize || headerSize > unpacked) continue;
            }
            else
            {
                if (unpacked < 0 || unpacked > encSize) continue;
                headerSize = (int)unpacked;
            }
            if (!isSpecial && size > encSize)
            {
                int tailLen = Size(size - encSize, ctx.Limits.MaxExtractionBytes);
                byte[] combined = new byte[Size(checked((long)headerSize + tailLen), ctx.Limits.MaxExtractionBytes)];
                plain.AsSpan(0, headerSize).CopyTo(combined);
                Bytes(s, off + encSize, tailLen, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken)
                    .CopyTo(combined.AsSpan(headerSize));
                return combined;
            }
            return plain.AsSpan(0, headerSize).ToArray();
        }
        throw new FormatFailure(DiagnosticCode.ProtectedResource,
            "This variant requires matching caller-supplied key material.",
            new("archive.fc01.agsipak", "FC01 AGSI PAK",
                "This variant requires matching caller-supplied key material.",
                [new ProtectionParameterSpec("agsi_key", "agsi_key", "8-byte DES-ECB key (hex or UTF-8)")]));
    }
}

// 22. FC01 SCXA ('SCXA')
public sealed class Fc01ScxaArchiveFormat()
    : ClassicArchive("archive.fc01.scxa", "FC01 SCXA", "F&C Co.", ".scx", ".bin", ".dat")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 24 || limits.MaxProbeBytes < 16 || !Magic(s, "SCXA"u8)) return false;
        long dataStart = s.ReadUInt32LE(4);
        int count = s.ReadInt32LE(8);
        long tnStart = 12L + count * 4L;
        if (count <= 0 || count > limits.MaxEntryCount || tnStart >= dataStart || dataStart > s.Length)
            return false;
        if (dataStart - 12L > limits.MaxIndexBytes) return false;
        long nameStart = s.ReadUInt32LE(12);
        long metaOff = checked(tnStart + nameStart);
        if (metaOff + 9 > dataStart) return false;
        long fstart = s.ReadUInt32LE(metaOff);
        long flength = s.ReadUInt32LE(metaOff + 4);
        return checked(dataStart + fstart + flength) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long dataStart = s.ReadUInt32LE(4);
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        long tnStart = checked(12L + count * 4L);
        Require(tnStart < dataStart && dataStart <= s.Length, "Invalid SCXA header.");
        int metaLen = Size(dataStart - 12L, c.Limits.MaxIndexBytes);
        byte[] meta = Bytes(s, 12, metaLen, c.Limits.MaxIndexBytes, c.CancellationToken);
        int relBase = count * 4;
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            long nameStart = U32(meta, i * 4);
            long pos = checked(relBase + nameStart);
            Require(pos + 8 <= meta.Length, "Invalid SCXA entry pointer.");
            long fstart = U32(meta, (int)pos);
            long flength = U32(meta, (int)pos + 4);
            int strStart = (int)pos + 8;
            int nul = meta.AsSpan(strStart).IndexOf((byte)0);
            int strLen = nul < 0 ? meta.Length - strStart : nul;
            Require(strLen > 0, "Empty SCXA entry name.");
            string entryName = Encoding.ASCII.GetString(meta, strStart, strLen);
            Require(Wave2.IsCleanName(entryName), "Invalid SCXA entry name.");
            long fullOff = checked(dataStart + fstart);
            Bounds(fullOff, flength, s.Length);
            items.Add(new Item(entryName, fullOff, flength));
        }
        return items;
    }
}

// 23. FAVORITE ACPXPK ('ACPXPK01' / 'ACP_PK.1', optional 'acp\0' MSB LZW)
public sealed class FavoriteAcpxpkArchiveFormat()
    : ClassicArchive("archive.fvp.acpxpk", "FAVORITE ACPXPK", "FAVORITE / FVP", ".bin")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 12 + 0x28 || limits.MaxProbeBytes < 12 + 0x28) return false;
        if (!Magic(s, "ACPXPK01"u8) && !Magic(s, "ACP_PK.1"u8)) return false;
        int count = s.ReadInt32LE(8);
        long indexBytes = count * 0x28L;
        if (count <= 0 || count > limits.MaxEntryCount || indexBytes > limits.MaxIndexBytes) return false;
        if (12L + indexBytes > s.Length) return false;
        byte[] first = s.ReadBytesAt(12, 0x28);
        if (!Wave6Batch2.IsCleanCString(first.AsSpan(0, 0x20), false, out _)) return false;
        long off = U32(first, 0x20);
        long size = U32(first, 0x24);
        return checked(off + size) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        int indexBytes = Size(count * 0x28L, c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, 12, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        var items = new List<Item>(count);
        for (int i = 0, p = 0; i < count; i++, p += 0x28)
        {
            Require(Wave6Batch2.IsCleanCString(index.AsSpan(p, 0x20), false, out string entryName), "Invalid ACPXPK entry name.");
            long off = U32(index, p + 0x20);
            long size = U32(index, p + 0x24);
            Bounds(off, size, s.Length);
            if (size > 8 && Magic(s, "acp\0"u8, off))
            {
                byte[] lenBuf = Bytes(s, off + 4, 4, 4, c.CancellationToken);
                int unpacked = BinaryPrimitives.ReadInt32BigEndian(lenBuf);
                Require(unpacked >= 0, "Invalid ACPXPK unpacked size.");
                items.Add(new Item(entryName, off, size, unpacked, ctx =>
                {
                    int outLen = Size(unpacked, ctx.Limits.MaxExtractionBytes);
                    byte[] packed = Bytes(s, off + 8, size - 8, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return UnpackLzw(packed, outLen, ctx.CancellationToken);
                }));
            }
            else
            {
                items.Add(new Item(entryName, off, size));
            }
        }
        return items;
    }

    private static byte[] UnpackLzw(byte[] input, int unpackedSize, CancellationToken ct)
    {
        byte[] output = new byte[unpackedSize];
        int[] dict = new int[0x8900];
        int tokenWidth = 9;
        int dictPos = 0;
        int dst = 0;
        int srcPos = 0;
        ulong bitBuf = 0;
        int bitCount = 0;

        int ReadBits(int width)
        {
            while (bitCount < width)
            {
                if (srcPos >= input.Length) return -1;
                bitBuf = (bitBuf << 8) | input[srcPos++];
                bitCount += 8;
            }
            bitCount -= width;
            ulong mask = (1UL << width) - 1UL;
            return (int)((bitBuf >> bitCount) & mask);
        }

        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int token = ReadBits(tokenWidth);
            Require(token >= 0, "Unexpected end of ACPXPK LZW stream.");
            if (token == 0x100) break;
            if (token == 0x101)
            {
                tokenWidth++;
                Require(tokenWidth <= 24, "Invalid ACPXPK LZW code width.");
            }
            else if (token == 0x102)
            {
                tokenWidth = 9;
                dictPos = 0;
            }
            else
            {
                Require(dictPos < dict.Length, "ACPXPK LZW dictionary overflow.");
                dict[dictPos++] = dst;
                if (token < 0x100)
                {
                    output[dst++] = (byte)token;
                }
                else
                {
                    int idx = token - 0x103;
                    Require(idx >= 0 && idx < dictPos && idx + 1 < dict.Length, "Invalid ACPXPK LZW code.");
                    int src = dict[idx];
                    int count = Math.Min(output.Length - dst, dict[idx + 1] - src + 1);
                    Require(count >= 0 && src >= 0 && src < dst, "Invalid ACPXPK LZW copy range.");
                    for (int k = 0; k < count; k++)
                        output[dst + k] = output[src + k];
                    dst += count;
                }
            }
        }
        return output;
    }
}

// 24. FrontWing DAT (tail-indexed structural .dat, optional nibble-swap + XOR/negate decryption)
public sealed class FrontWingDatArchiveFormat()
    : ClassicArchive("archive.frontwing.dat", "FrontWing DAT", "FrontWing", ".dat")
{
    private static readonly byte[] KeyTable =
    [
        0xFF, 0xFF, 0xFF, 0x01,
        0x9C, 0xAA, 0xA5, 0x00,
        0x30, 0xFF, 0x77, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00
    ];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 4 + 0x50 || limits.MaxProbeBytes < 0x54) return false;
        if (Wave6Batch2.IsAllZeroOrStandardMagic(s, limits)) return false;
        int count = s.ReadInt32LE(s.Length - 4);
        long indexBytes = count * 0x50L;
        if (count <= 0 || count > limits.MaxEntryCount || indexBytes > limits.MaxIndexBytes || indexBytes + 4L > s.Length)
            return false;
        long indexOff = s.Length - 4L - indexBytes;
        int sampleCount = (int)Math.Min(count, Math.Max(1, Math.Min(16, limits.MaxProbeBytes / 0x50)));
        byte[] sample = s.ReadBytesAt(indexOff, sampleCount * 0x50);
        bool encrypted = !Wave6Batch2.IsCleanAsciiCString(sample.AsSpan(0, 0x40), true);
        if (encrypted)
        {
            Wave6Batch2.NibbleSwap(sample);
            if (!Wave6Batch2.IsCleanAsciiCString(sample.AsSpan(0, 0x40), true)) return false;
        }
        for (int i = 0; i < sampleCount; i++)
        {
            int p = i * 0x50;
            if (!Wave6Batch2.IsCleanAsciiCString(sample.AsSpan(p, 0x40), true)) return false;
            long off = U32(sample, p + 0x40);
            long size = U32(sample, p + 0x48);
            if (checked(off + size) > indexOff) return false;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(s.Length - 4), c.Limits.MaxEntryCount);
        int indexBytes = Size(count * 0x50L, c.Limits.MaxIndexBytes);
        long indexOff = s.Length - 4L - indexBytes;
        byte[] index = Bytes(s, indexOff, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        bool encrypted = !Wave6Batch2.IsCleanAsciiCString(index.AsSpan(0, 0x40), true);
        if (encrypted) Wave6Batch2.NibbleSwap(index);
        var items = new List<Item>(count);
        for (int i = 0, p = 0; i < count; i++, p += 0x50)
        {
            Require(Wave6Batch2.IsCleanAsciiCString(index.AsSpan(p, 0x40), true), "Invalid FrontWing DAT entry name.");
            string entryName = Name(index.AsSpan(p, 0x40));
            long off = U32(index, p + 0x40);
            long size = U32(index, p + 0x48);
            Bounds(off, size, indexOff);
            items.Add(encrypted
                ? new Item(entryName, off, size, size, ctx =>
                {
                    byte[] data = Bytes(s, off, size, ctx.Limits.MaxExtractionBytes, ctx.CancellationToken);
                    for (int j = 1; j < data.Length; j += 4)
                        data[j] = unchecked((byte)-data[j]);
                    for (int j = 0; j < data.Length; j += 3)
                        data[j] ^= KeyTable[j / 5 % 5 + j % 6];
                    Wave6Batch2.NibbleSwap(data, 2, 6);
                    return data;
                })
                : new Item(entryName, off, size));
        }
        return items;
    }
}

// 25. FrontWing FG multi-layer BMP archive ('FWGI')
public sealed class FrontWingFgArchiveFormat()
    : ClassicArchive("archive.frontwing.fg", "FrontWing FG", "FrontWing", ".fg")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 4 + 0x1AC || limits.MaxProbeBytes < 0x130 || !Magic(s, "FWGI"u8))
            return false;
        if (s.ReadInt32LE(4) != 1) return false;
        byte[] first = s.ReadBytesAt(4, 0x12C);
        if (!Wave6Batch2.IsCleanCString(first.AsSpan(0x20, 0x104), false, out _)) return false;
        long off = U32(first, 0x124) + 4L;
        long size = U32(first, 0x128);
        return checked(off + size) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        var items = new List<Item>();
        long indexOff = 4;
        while (indexOff + 0x1AC <= s.Length && s.ReadInt32LE(indexOff) == 1)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Size(items.Count + 1L, c.Limits.MaxEntryCount);
            Size(indexOff - 4 + 0x1AC, c.Limits.MaxIndexBytes);
            byte[] rec = Bytes(s, indexOff, 0x1AC, 0x1AC, c.CancellationToken);
            int offX = I32(rec, 8);
            int offY = I32(rec, 0x0C);
            uint w = U32(rec, 0x18);
            uint h = U32(rec, 0x1C);
            Require(Wave6Batch2.IsCleanCString(rec.AsSpan(0x20, 0x104), false, out string rawName), "Invalid FG layer name.");
            string entryName = Wave6Batch2.BaseFileName(rawName);
            Require(Wave2.IsCleanName(entryName), "Invalid FG layer basename.");
            long dataOff = U32(rec, 0x124) + 4L;
            long size = U32(rec, 0x128);
            Bounds(dataOff, size, s.Length);
            var meta = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["offsetX"] = offX.ToString(CultureInfo.InvariantCulture),
                ["offsetY"] = offY.ToString(CultureInfo.InvariantCulture),
                ["width"] = w.ToString(CultureInfo.InvariantCulture),
                ["height"] = h.ToString(CultureInfo.InvariantCulture)
            };
            items.Add(new Item(entryName, dataOff, size, Metadata: meta));
            indexOff += 0x1AC;
        }
        Require(items.Count > 0, "Empty FG archive.");
        return items;
    }
}
