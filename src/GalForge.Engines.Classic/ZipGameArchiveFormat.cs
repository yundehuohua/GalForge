using System.IO.Compression;

namespace GalForge.Engines.Classic;

/// <summary>ZIP32/64, including PKZIP split disks and byte-split .zip.001 sets.</summary>
public sealed partial class ZipGameArchiveFormat() : ClassicArchive("archive.zip", "ZIP / NW.js / LÖVE", "ZIP",
    ".zip", ".nw", ".love", ".apk", ".jar", ".obb", ".pak", ".dat", ".bin", ".z01", ".001")
{
    private static readonly Encoding Gbk = CodePagesEncodingProvider.Instance.GetEncoding(
        936,
        EncoderFallback.ExceptionFallback,
        DecoderFallback.ExceptionFallback)!;

    private static readonly string[] KnownZipCryptoPasswords =
    [
        "IrsysPack_CipherKey" // CatSystem2 Unity IrsysPack ZIP cipher key
    ];

    private readonly record struct EntryRecord(
        string Path,
        long Pos,
        long Size,
        long Unpacked,
        uint Crc,
        int Flags,
        int Method,
        int ModTime);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 4 || limits.MaxProbeBytes < 4) return false;
        uint magic = s.ReadUInt32LE(0);
        if (magic == 0x04034b50)
        {
            if (CatSystemAtxImageDecoder.MatchesAtxHeader(name, s, limits)) return false;
            return s.Length >= 30 || IsNumbered(name);
        }
        if (magic == 0x08074b50 && (s is ZipParts || IsFirstDisk(name))) return true;
        if (s is ZipParts || !IsLastDisk(name) || limits.MaxProbeBytes < 26 || s.Length < 22) return false;
        // The last part can start in the middle of a compressed file.
        long bytes = Math.Min(limits.MaxProbeBytes - 4, limits.MaxMemoryCacheBytes);
        return bytes >= 22 && DirectoryEnd(s, limits, bytes) >= 0;
    }

    private static long DirectoryEnd(IBinarySource s, ResourceLimits limits, long maxLength = 65557)
    {
        int length = (int)Math.Min(Math.Min(65557, maxLength), s.Length);
        var tail = Bytes(s, s.Length - length, length, limits.MaxMemoryCacheBytes);
        // Search forward: a comment may itself contain a plausible empty footer.
        for (int i = 0; i <= length - 22; i++)
        {
            if (tail[i] != 0x50 || U32(tail, i) != 0x06054b50 || i + 22 + U16(tail, i + 20) != length)
                continue;
            long end = s.Length - length + i;
            if (U16(tail, i + 10) == 0 || U16(tail, i + 6) > U16(tail, i + 4)) continue;
            if (U16(tail, i + 4) == 0 &&
                (long)U32(tail, i + 16) + U32(tail, i + 12) != end &&
                (i < 20 || U32(tail, i - 20) != Locator))
                continue;
            return end;
        }
        return -1;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        var (start, length, count) = ReadDirectory(s, c.Limits);
        var index = Bytes(s, start, length, c.Limits.MaxIndexBytes, c.CancellationToken);
        var records = new List<EntryRecord>(count);
        int p = 0;
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(U32(index, p) == 0x02014b50);
            int flags = U16(index, p + 8), method = U16(index, p + 10), modTime = U16(index, p + 12);
            uint crc = U32(index, p + 16);
            long size = U32(index, p + 20), unpacked = U32(index, p + 24);
            int n = U16(index, p + 28);
            long local = U32(index, p + 42), disk = U16(index, p + 34);
            Require(n > 0);
            string path = DecodePath(index, p + 46, n, flags);
            int next = checked(p + 46 + n + U16(index, p + 30) + U16(index, p + 32));
            Require(next <= index.Length);
            if (unpacked == uint.MaxValue || size == uint.MaxValue || local == uint.MaxValue || disk == ushort.MaxValue)
                ReadExtendedFields(index.AsSpan(p + 46 + n, U16(index, p + 30)), ref unpacked, ref size, ref local, ref disk);
            local = Absolute(s, disk, local);
            Bounds(local, 30L + n, start);
            var header = s.ReadBytesAt(local, 30 + n);
            Require(U32(header, 0) == 0x04034b50 && U16(header, 6) == flags && U16(header, 8) == method &&
                U16(header, 26) == n && header.AsSpan(30).SequenceEqual(index.AsSpan(p + 46, n)));
            p = next;
            long pos = local + 30 + n + U16(header, 28);
            Bounds(pos, size, start);
            if (path.EndsWith('/') || path.EndsWith('\\')) continue;
            records.Add(new EntryRecord(path, pos, size, unpacked, crc, flags, method, modTime));
        }
        Require(p == index.Length);

        byte[]? resolvedPassword = ResolveZipCryptoPassword(s, records, c);

        foreach (var r in records)
        {
            if (r.Method is not (0 or 8))
            {
                yield return new(r.Path, r.Pos, r.Size, r.Unpacked,
                    UnavailableReason: $"Unsupported ZIP compression {r.Method}.");
                continue;
            }
            if ((r.Flags & 1) != 0)
            {
                if (resolvedPassword is null || r.Size < 12 || (r.Method == 0 && r.Size - 12 != r.Unpacked))
                {
                    yield return new(r.Path, r.Pos, r.Size, r.Unpacked,
                        UnavailableReason: "Encrypted ZIP entry.");
                    continue;
                }
                var entry = r;
                byte[] pwd = resolvedPassword;
                yield return new(entry.Path, entry.Pos, entry.Size, entry.Unpacked,
                    OpenSource: ctx => OpenEntrySource(s, entry, pwd, ctx),
                    OpenProbeSource: ctx => OpenProbeSource(s, entry, pwd, ctx));
            }
            else
            {
                Require(r.Method != 0 || r.Size == r.Unpacked);
                var entry = r;
                yield return new(entry.Path, entry.Pos, entry.Size, entry.Unpacked,
                    OpenSource: ctx => OpenEntrySource(s, entry, null, ctx),
                    OpenProbeSource: ctx => OpenProbeSource(s, entry, null, ctx));
            }
        }
    }

    private byte[]? ResolveZipCryptoPassword(IBinarySource s, List<EntryRecord> records, OperationContext c)
    {
        var eligible = new List<EntryRecord>();
        foreach (var r in records)
        {
            if ((r.Flags & 1) != 0 && r.Method is (0 or 8) && r.Size >= 12 &&
                (r.Method != 0 || r.Size - 12 == r.Unpacked))
                eligible.Add(r);
        }
        if (eligible.Count == 0)
            return null;

        var probeEntries = eligible
            .Where(r => r.Unpacked <= c.Limits.MaxMemoryCacheBytes)
            .OrderBy(r => r.Unpacked == 0 ? 1 : 0)
            .ThenBy(r => r.Unpacked)
            .Take(3)
            .ToList();
        if (probeEntries.Count == 0)
        {
            var smallest = eligible.OrderBy(r => r.Unpacked).First();
            if (smallest.Unpacked <= 4 * 1024 * 1024)
                probeEntries.Add(smallest);
        }
        if (probeEntries.Count == 0)
            return null;

        string? explicitPassword = Key(c, "zip_password");
        if (explicitPassword is not null)
        {
            if (string.IsNullOrEmpty(explicitPassword))
                throw Protected(false, "zip_password");
            foreach (byte[] candidate in EncodePasswordCandidates(explicitPassword))
            {
                if (ValidatePassword(s, probeEntries, candidate, c))
                    return candidate;
            }
            throw Protected(false, "zip_password");
        }

        foreach (string known in KnownZipCryptoPasswords)
        {
            byte[] candidate = Encoding.UTF8.GetBytes(known);
            if (ValidatePassword(s, probeEntries, candidate, c))
                return candidate;
        }
        return null;
    }

    private static List<byte[]> EncodePasswordCandidates(string password)
    {
        var candidates = new List<byte[]> { Utf8.GetBytes(password) };
        bool hasNonAscii = false;
        bool fitsLatin1 = true;
        foreach (char ch in password)
        {
            if (ch > 0x7F) hasNonAscii = true;
            if (ch > 0xFF) fitsLatin1 = false;
        }
        if (!hasNonAscii)
            return candidates;

        void AddIfDistinct(byte[] bytes)
        {
            foreach (byte[] existing in candidates)
            {
                if (existing.AsSpan().SequenceEqual(bytes))
                    return;
            }
            candidates.Add(bytes);
        }

        try { AddIfDistinct(Sjis.GetBytes(password)); }
        catch (EncoderFallbackException) { }
        if (fitsLatin1)
            AddIfDistinct(Encoding.Latin1.GetBytes(password));
        return candidates;
    }

    private static bool ValidatePassword(
        IBinarySource s, List<EntryRecord> probeEntries, byte[] passwordBytes, OperationContext c)
    {
        byte[] buffer = new byte[65536];
        foreach (var r in probeEntries)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var part = s.Slice(r.Pos, r.Size);
                using var raw = new BinarySourceReadStream(part);
                if (!TryInitializeCryptoHeader(raw, passwordBytes, r.Crc, r.Flags, r.ModTime, out var crypto))
                    return false;
                using var ownedCrypto = crypto;
                using var inflater = r.Method == 8 ? new DeflateStream(ownedCrypto!, CompressionMode.Decompress) : null;
                Stream input = inflater is null ? ownedCrypto! : inflater;
                uint state = uint.MaxValue;
                for (long offset = 0; offset < r.Unpacked;)
                {
                    c.CancellationToken.ThrowIfCancellationRequested();
                    int take = (int)Math.Min(r.Unpacked - offset, buffer.Length);
                    input.ReadExactly(buffer.AsSpan(0, take));
                    for (int j = 0; j < take; j++)
                        state = (state >> 8) ^ CrcTable[(state ^ buffer[j]) & 255];
                    offset += take;
                }
                if (input.ReadByte() != -1 || ~state != r.Crc)
                    return false;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or ArgumentException)
            {
                return false;
            }
        }
        return true;
    }

    private static IBinarySource OpenEntrySource(
        IBinarySource s, EntryRecord r, byte[]? passwordBytes, OperationContext ctx)
    {
        using var part = s.Slice(r.Pos, r.Size);
        using var raw = new BinarySourceReadStream(part);
        ZipCryptoStream? crypto = null;
        if (passwordBytes is not null)
        {
            Require(TryInitializeCryptoHeader(raw, passwordBytes, r.Crc, r.Flags, r.ModTime, out crypto),
                "Invalid ZIP password or encryption header.");
        }
        using var ownedCrypto = crypto;
        Stream decrypted = ownedCrypto is null ? raw : ownedCrypto;
        using var inflater = r.Method == 8 ? new DeflateStream(decrypted, CompressionMode.Decompress) : null;
        Stream input = inflater is null ? decrypted : inflater;
        void Copy(Stream output)
        {
            byte[] buffer = new byte[65536];
            uint state = uint.MaxValue;
            for (long offset = 0; offset < r.Unpacked;)
            {
                ctx.CancellationToken.ThrowIfCancellationRequested();
                int take = (int)Math.Min(r.Unpacked - offset, buffer.Length);
                input.ReadExactly(buffer.AsSpan(0, take));
                for (int j = 0; j < take; j++)
                    state = (state >> 8) ^ CrcTable[(state ^ buffer[j]) & 255];
                output.Write(buffer, 0, take);
                offset += take;
            }
            Require(input.ReadByte() == -1 && ~state == r.Crc, "Invalid ZIP length or CRC-32.");
        }
        if (r.Unpacked <= ctx.Limits.MaxMemoryCacheBytes && r.Unpacked <= Array.MaxLength)
        {
            byte[] data = new byte[(int)r.Unpacked];
            using var output = new MemoryStream(data, writable: true);
            Copy(output);
            return new MemoryBinarySource(data);
        }
        if (r.Unpacked > ctx.Limits.MaxTempDiskBytes)
            throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "ZIP entry exceeds temporary disk budget.");
        return FileBinarySource.CreateTemporary(ctx.TempDirectory, Copy);
    }

    private static IBinarySource OpenProbeSource(
        IBinarySource s, EntryRecord r, byte[]? passwordBytes, OperationContext ctx)
    {
        int probeLimit = (int)Math.Clamp(ctx.Limits.MaxProbeBytes, 1, 4096);
        if (r.Unpacked <= probeLimit)
            return OpenEntrySource(s, r, passwordBytes, ctx);

        if (passwordBytes is null && r.Method == 0)
            return new PrefixBinarySource(s.ReadBytesAt(r.Pos, probeLimit), r.Unpacked);

        using var part = s.Slice(r.Pos, r.Size);
        using var raw = new BinarySourceReadStream(part);
        ZipCryptoStream? crypto = null;
        if (passwordBytes is not null)
        {
            Require(TryInitializeCryptoHeader(raw, passwordBytes, r.Crc, r.Flags, r.ModTime, out crypto),
                "Invalid ZIP password or encryption header.");
        }
        using var ownedCrypto = crypto;
        Stream decrypted = ownedCrypto is null ? raw : ownedCrypto;
        using var inflater = r.Method == 8 ? new DeflateStream(decrypted, CompressionMode.Decompress) : null;
        Stream input = inflater is null ? decrypted : inflater;
        ctx.CancellationToken.ThrowIfCancellationRequested();
        byte[] prefix = new byte[probeLimit];
        input.ReadExactly(prefix);
        return new PrefixBinarySource(prefix, r.Unpacked);
    }

    private static void UpdateKeys(byte value, ref uint k0, ref uint k1, ref uint k2)
    {
        k0 = (k0 >> 8) ^ CrcTable[(k0 ^ value) & 255];
        k1 = unchecked((k1 + (k0 & 255)) * 134775813u + 1u);
        k2 = (k2 >> 8) ^ CrcTable[(k2 ^ (k1 >> 24)) & 255];
    }

    private static byte DecryptByte(byte cipherByte, ref uint k0, ref uint k1, ref uint k2)
    {
        uint temp = (k2 | 2u) & 0xFFFFu;
        byte plain = (byte)(cipherByte ^ ((temp * (temp ^ 1u)) >> 8));
        UpdateKeys(plain, ref k0, ref k1, ref k2);
        return plain;
    }

    private static bool TryInitializeCryptoHeader(
        Stream raw, ReadOnlySpan<byte> password, uint crc, int flags, int modTime, out ZipCryptoStream? cryptoStream)
    {
        cryptoStream = null;
        uint k0 = 0x12345678u, k1 = 0x23456789u, k2 = 0x34567890u;
        foreach (byte b in password)
            UpdateKeys(b, ref k0, ref k1, ref k2);

        Span<byte> header = stackalloc byte[12];
        int filled = 0;
        while (filled < header.Length)
        {
            int read = raw.Read(header[filled..]);
            if (read <= 0)
                return false;
            filled += read;
        }
        for (int i = 0; i < header.Length; i++)
            header[i] = DecryptByte(header[i], ref k0, ref k1, ref k2);

        byte check = header[11];
        bool valid = (flags & 8) == 0
            ? check == (byte)(crc >> 24)
            : check == (byte)(modTime >> 8) || check == (byte)(crc >> 24);
        if (!valid)
            return false;

        cryptoStream = new ZipCryptoStream(raw, k0, k1, k2);
        return true;
    }

    private sealed class ZipCryptoStream(Stream inner, uint k0, uint k1, uint k2) : Stream
    {
        private uint _k0 = k0;
        private uint _k1 = k1;
        private uint _k2 = k2;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
            => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int read = inner.Read(buffer);
            for (int i = 0; i < read; i++)
                buffer[i] = DecryptByte(buffer[i], ref _k0, ref _k1, ref _k2);
            return read;
        }

        public override int ReadByte()
        {
            int value = inner.ReadByte();
            return value < 0 ? -1 : DecryptByte((byte)value, ref _k0, ref _k1, ref _k2);
        }
    }

    private sealed class PrefixBinarySource(byte[] prefix, long logicalLength) : IBinarySource
    {
        public long Length => logicalLength;

        public int ReadAt(long offset, Span<byte> destination)
        {
            if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
            if (destination.IsEmpty || offset >= logicalLength) return 0;
            if (offset >= prefix.Length)
                throw new EndOfStreamException("Read extends beyond buffered probe prefix.");
            int available = prefix.Length - (int)offset;
            int take = Math.Min(destination.Length, available);
            prefix.AsSpan((int)offset, take).CopyTo(destination);
            return take;
        }

        public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(ReadAt(offset, destination.Span));
        }

        public IBinarySource Slice(long offset, long length) => throw new NotSupportedException();
        public Stream OpenRead() => throw new NotSupportedException();
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static string DecodePath(byte[] data, int offset, int count, int flags)
    {
        bool TryDecode(Encoding encoding, out string text)
        {
            try
            {
                text = encoding.GetString(data, offset, count);
                return true;
            }
            catch (DecoderFallbackException)
            {
                text = string.Empty;
                return false;
            }
        }

        if ((flags & 2048) != 0 && TryDecode(Utf8, out string flagged))
            return flagged;

        string? best = null;
        int bestScore = int.MinValue;
        int bestPriority = -1;
        foreach ((Encoding Encoding, int Priority) candidate in new[]
                 {
                     (Utf8, 3),
                     (Sjis, 2),
                     (Gbk, 1)
                 })
        {
            if (!TryDecode(candidate.Encoding, out string decoded)) continue;
            int score = PathScore(decoded);
            if (score > bestScore || (score == bestScore && candidate.Priority > bestPriority))
            {
                best = decoded;
                bestScore = score;
                bestPriority = candidate.Priority;
            }
        }
        if (best is not null) return best;
        return Encoding.Latin1.GetString(data, offset, count);
    }

    private static int PathScore(string text)
    {
        int score = 0;
        foreach (char value in text)
        {
            if (value < 0x20 || value == 0x7F) score -= 20;
            else if (value < 0x7F) score += 1;
            else if (value is >= '\u3040' and <= '\u30FF') score += 4;
            else if (value is >= '\u4E00' and <= '\u9FFF') score += 2;
            else if (value is >= '\uFF61' and <= '\uFF9F') score -= 3;
            else if (value is >= '\uFF01' and <= '\uFF60') score += 1;
            else if (value is >= '\u3400' and <= '\u4DBF') score += 1;
        }
        return score;
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(i =>
    {
        uint value = (uint)i;
        for (int j = 0; j < 8; j++) value = (value >> 1) ^ ((value & 1) != 0 ? 0xedb88320u : 0);
        return value;
    }).ToArray();
}
