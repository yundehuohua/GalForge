using System.Numerics;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Parameters;

namespace GalForge.Engines.Classic;

// Malie System LIBP archive (plain & Camellia-128 / CFI encrypted).
// Reference: MIT GARbro-Mod (ArcFormats/Malie/ArcLIB.cs, MalieEncryption.cs, Camellia.cs).
public sealed class MalieLibpArchiveFormat()
    : ClassicFormat("archive.malie.libp", "Malie LIBP", "Malie", ".dat", ".lib"), IArchiveFormat
{
    private const int PlainAlign = 1024;
    private sealed record LibpEntry(string Path, long Offset, uint Size);

    private interface IMalieCipher
    {
        int Align { get; }
        void DecryptBlock(long blockOffset, byte[] buffer, int index);
    }

    private sealed class CamelliaCipher(byte[] key16, int align) : IMalieCipher
    {
        private readonly KeyParameter _key = new(key16);
        public int Align => align;

        public void DecryptBlock(long blockOffset, byte[] buffer, int index)
        {
            var engine = new CamelliaEngine();
            engine.Init(forEncryption: false, _key);
            DecryptBlock(engine, blockOffset, buffer, index, new byte[16]);
        }

        internal CamelliaEngine CreateEngine()
        {
            var engine = new CamelliaEngine();
            engine.Init(forEncryption: false, _key);
            return engine;
        }

        internal static void DecryptBlock(CamelliaEngine engine, long blockOffset, byte[] buffer, int index, byte[] tmp)
        {
            int roll = ((int)(blockOffset >> 4) & 0x0F) + 16;
            uint s0 = BitOperations.RotateLeft(BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(index)), roll);
            uint s1 = BitOperations.RotateRight(BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(index + 4)), roll);
            uint s2 = BitOperations.RotateLeft(BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(index + 8)), roll);
            uint s3 = BitOperations.RotateRight(BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(index + 12)), roll);
            // GARbro CopyConvertEndianness16 byte-swaps each LE uint32 before feeding RFC 3713 BE block words:
            // writing LE uint32 bytes makes BouncyCastle's BE reader see those exact byte-swapped words.
            BinaryPrimitives.WriteUInt32LittleEndian(tmp.AsSpan(0), s0);
            BinaryPrimitives.WriteUInt32LittleEndian(tmp.AsSpan(4), s1);
            BinaryPrimitives.WriteUInt32LittleEndian(tmp.AsSpan(8), s2);
            BinaryPrimitives.WriteUInt32LittleEndian(tmp.AsSpan(12), s3);
            engine.ProcessBlock(tmp, 0, buffer, index);
        }
    }

    private sealed class CfiCipher(byte[] key, uint[] rotateKey, int align) : IMalieCipher
    {
        public int Align => align;

        public void DecryptBlock(long blockOffset, byte[] data, int index)
        {
            int offset = unchecked((int)blockOffset);
            int o = offset & 0x0F;
            byte first = data[index + o];
            for (int i = 0; i < 0x10; i++)
                if (i != o) data[index + i] ^= first;

            offset >>= 4;
            uint d0 = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(index));
            uint d1 = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(index + 4));
            uint d2 = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(index + 8));
            uint d3 = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(index + 12));

            uint k = BitOperations.RotateRight(rotateKey[0], key[offset & 0x1F] ^ 0xA5);
            d0 = BitOperations.RotateRight(d0 ^ k, key[(offset + 12) & 0x1F] ^ 0xA5);
            k = BitOperations.RotateLeft(rotateKey[1], key[(offset + 3) & 0x1F] ^ 0xA5);
            d1 = BitOperations.RotateLeft(d1 ^ k, key[(offset + 15) & 0x1F] ^ 0xA5);
            k = BitOperations.RotateRight(rotateKey[2], key[(offset + 6) & 0x1F] ^ 0xA5);
            d2 = BitOperations.RotateRight(d2 ^ k, key[(offset - 14) & 0x1F] ^ 0xA5);
            k = BitOperations.RotateLeft(rotateKey[3], key[(offset + 9) & 0x1F] ^ 0xA5);
            d3 = BitOperations.RotateLeft(d3 ^ k, key[(offset - 11) & 0x1F] ^ 0xA5);

            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(index), d0);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(index + 4), d1);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(index + 8), d2);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(index + 12), d3);
        }
    }

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 4 && source.Length >= 16 && (Magic(source, "LIBP"u8)
            || (limits.MaxProbeBytes >= 5 && Extension(name) && source.Length % 16 == 0
                && Wave1Schemes.IsProtectedLibp(source)));

    protected override bool HasProtection(string name, IBinarySource source) => !Magic(source, "LIBP"u8);

    public ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            bool hasExplicitKey = Key(context, "malie_key") is not null;
            Require(Matches(virtualName, source, context.Limits)
                || (hasExplicitKey && Extension(virtualName) && source.Length >= 16 && source.Length % 16 == 0),
                "Invalid Malie LIBP archive.");
            var (entries, cipher) = ReadArchive(virtualName, source, context);
            return ValueTask.FromResult(Result<IArchiveSession>.Ok(new Session(this, virtualName, source, entries, cipher)));
        }
        catch (UnauthorizedAccessException e)
        { return ValueTask.FromResult(Result<IArchiveSession>.Fail(DiagnosticCode.IoError, e.Message, virtualName)); }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        { return ValueTask.FromResult(Failure<IArchiveSession>(e, virtualName)); }
    }

    private (List<LibpEntry> Entries, IMalieCipher? Cipher) ReadArchive(string name, IBinarySource source, OperationContext context)
    {
        var limits = context.Limits;
        IMalieCipher? cipher = null;
        byte[] header;
        if (!HasProtection(name, source))
        {
            header = source.ReadBytesAt(0, 16);
            return (ParseEntries(source, header, null, limits, context.CancellationToken), null);
        }

        string? explicitKey = Key(context, "malie_key");
        if (explicitKey is not null)
        {
            byte[] keyBytes = ParseCamelliaKey(explicitKey);
            int[] aligns = ResolveExplicitAligns(Key(context, "malie_align"));
            bool headerMatched = false;
            Exception? lastError = null;
            foreach (int align in aligns)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var candidate = new CamelliaCipher(keyBytes, align);
                byte[] h = source.ReadBytesAt(0, 16);
                candidate.DecryptBlock(0, h, 0);
                if (!h.AsSpan(0, 4).SequenceEqual("LIBP"u8)) continue;
                headerMatched = true;
                if (!IsValidHeader(h, source.Length, limits, align)) continue;
                try
                {
                    return (ParseEntries(source, h, candidate, limits, context.CancellationToken), candidate);
                }
                catch (Exception ex) when (BadInput(ex))
                {
                    lastError = ex;
                }
            }
            if (!headerMatched) throw Protected(false, "malie_key");
            throw lastError ?? new InvalidDataException("Invalid Malie LIBP alignment or directory layout.");
        }

        header = [];
        foreach (var sc in Wave1Schemes.Libp.Value.KnownSchemes)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            IMalieCipher candidate = sc.IsCfi
                ? new CfiCipher(sc.Key, sc.RotateKey!, sc.Align)
                : new CamelliaCipher(sc.Key, sc.Align);
            byte[] h = source.ReadBytesAt(0, 16);
            candidate.DecryptBlock(0, h, 0);
            if (IsValidHeader(h, source.Length, limits, sc.Align))
            {
                cipher = candidate;
                header = h;
                break;
            }
        }
        if (cipher is null)
            throw ProtectedVariant(true, "Protected Malie LIBP directory did not match any built-in scheme.", "malie_key");
        return (ParseEntries(source, header, cipher, limits, context.CancellationToken), cipher);
    }

    private static int[] ResolveExplicitAligns(string? alignText)
    {
        if (string.IsNullOrWhiteSpace(alignText)) return [4096, 1024];
        string trimmed = alignText.Trim();
        if (trimmed == "4096" || string.Equals(trimmed, "0x1000", StringComparison.OrdinalIgnoreCase)) return [4096];
        if (trimmed == "1024" || string.Equals(trimmed, "0x400", StringComparison.OrdinalIgnoreCase)) return [1024];
        throw new InvalidDataException("Invalid malie_align (expected 1024 or 4096).");
    }

    private static List<LibpEntry> ParseEntries(
        IBinarySource source,
        byte[] header,
        IMalieCipher? cipher,
        ResourceLimits limits,
        CancellationToken ct)
    {
        int nodes = Size(U32(header, 4), limits.MaxEntryCount);
        int offsets = Size(U32(header, 8), limits.MaxEntryCount);
        Require(nodes > 0 && offsets > 0 && offsets <= nodes);
        int length = Size(nodes * 32L + offsets * 4L, limits.MaxIndexBytes);
        long alignMask = (cipher?.Align ?? PlainAlign) - 1L;
        long data = (16L + length + alignMask) & ~alignMask;
        Bounds(data, 0, source.Length);

        byte[] table = cipher is null
            ? source.ReadBytesAt(16, length)
            : ReadDecryptedRange(source, cipher, 16, length, limits.MaxIndexBytes, ct);

        // Track each node once, including directories. A range must not overlap
        // another parent's children or point back into its ancestors.
        var entries = new List<LibpEntry>();
        var visited = new bool[nodes];
        var pending = new Stack<(int Next, int End, string Prefix)>();
        pending.Push((0, 1, ""));
        int visitedCount = 0;
        long pathBytes = 0;
        while (pending.TryPop(out var frame))
        {
            ct.ThrowIfCancellationRequested();
            int i = frame.Next;
            Require(!visited[i], "Duplicate LIBP node.");
            visited[i] = true;
            visitedCount++;
            if (i + 1 < frame.End)
                pending.Push((i + 1, frame.End, frame.Prefix));

            int p = i * 32;
            string part = Name(table.AsSpan(p, 20)).TrimStart('/');
            Require((i == 0 || part.Length > 0) && part is not ("." or "..")
                && part.IndexOfAny(['/', '\\', ':']) < 0 && !part.Any(char.IsControl));
            string path = frame.Prefix + part;
            pathBytes = checked(pathBytes + path.Length * 2L);
            Size(pathBytes, limits.MaxMetadataBytes);

            int flags = I32(table, p + 20);
            int offset = I32(table, p + 24);
            uint size = U32(table, p + 28);
            if ((flags & 0x30000) == 0)
            {
                if (size == 0) continue;
                Bounds(offset, size, nodes);
                Require(offset > i, "Backwards LIBP directory range.");
                pending.Push((offset, checked(offset + (int)size), path.Length == 0 ? "" : path + "/"));
                continue;
            }

            Require((uint)offset < (uint)offsets);
            long position = checked(data + 1024L * U32(table, nodes * 32 + offset * 4));
            Bounds(position, size, source.Length);
            Size(entries.Count + 1L, limits.MaxEntryCount);
            entries.Add(new(path, position, size));
        }
        Require(visitedCount == nodes, "Unreachable LIBP nodes.");
        Require(entries.Count > 0, "Empty LIBP archive.");
        return entries;
    }

    private sealed class Session(
        MalieLibpArchiveFormat format,
        string name,
        IBinarySource source,
        List<LibpEntry> entries,
        IMalieCipher? cipher) : IArchiveSession
    {
        private int _disposed;
        public string FormatId => format.FormatId;
        public string EngineFamily => format.EngineFamily;
        public string SourceName => name;
        public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>
        {
            ["encrypted"] = (cipher is not null).ToString(System.Globalization.CultureInfo.InvariantCulture)
        };

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            await Task.CompletedTask;
            for (int i = 0; i < entries.Count; i++)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                context.CancellationToken.ThrowIfCancellationRequested();
                var item = entries[i];
                yield return new(new(i), item.Path, item.Path.Replace('\\', '/'), item.Size, item.Size,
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
                if (item.Size > context.Limits.MaxExtractionBytes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "LIBP entry exceeds extraction budget.");
                IBinarySource result = cipher is null
                    ? source.Slice(item.Offset, item.Size)
                    : new MemoryBinarySource(ReadDecryptedRange(source, cipher, item.Offset, item.Size, context.Limits.MaxMemoryCacheBytes, context.CancellationToken));
                return ValueTask.FromResult(Result<IBinarySource>.Ok(result));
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

        public ValueTask DisposeAsync() => Interlocked.Exchange(ref _disposed, 1) == 0
            ? source.DisposeAsync() : ValueTask.CompletedTask;
    }

    private static bool IsValidHeader(byte[] header, long fileLength, ResourceLimits limits, int align = 1)
    {
        if (!header.AsSpan(0, 4).SequenceEqual("LIBP"u8)) return false;
        uint nodes = U32(header, 4);
        uint offsets = U32(header, 8);
        if (nodes == 0 || nodes > limits.MaxEntryCount || offsets == 0 || offsets > nodes)
            return false;
        long tableEnd = 16L + nodes * 32L + offsets * 4L;
        long alignMask = align - 1L;
        long data = (tableEnd + alignMask) & ~alignMask;
        return tableEnd <= fileLength && data <= fileLength;
    }

    private static byte[] ParseCamelliaKey(string text)
    {
        string trimmed = text.Trim();
        string hex = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? trimmed[2..] : trimmed;
        if (hex.Length == 32 && hex.All(Uri.IsHexDigit))
            return Convert.FromHexString(hex);
        byte[] key = new byte[16];
        int len = Math.Min(Utf8.GetByteCount(trimmed), 16);
        Utf8.GetBytes(trimmed.AsSpan(0, Math.Min(trimmed.Length, 16)), key.AsSpan(0, len));
        return key;
    }

    private static byte[] ReadDecryptedRange(
        IBinarySource source,
        IMalieCipher cipher,
        long offset,
        long length,
        long maxBytes,
        CancellationToken ct)
    {
        int outLen = Size(length, maxBytes);
        if (outLen == 0) return [];
        Bounds(offset, outLen, source.Length);

        int pad = (int)(offset & 0x0F);
        long alignedOff = offset - pad;
        int alignedLen = Size((pad + (long)outLen + 0x0F) & ~0x0FL, Math.Max(maxBytes, checked((long)pad + outLen + 16)));
        int readLen = (int)Math.Min(alignedLen, source.Length - alignedOff);
        byte[] buffer = new byte[alignedLen];
        source.ReadExactlyAt(alignedOff, buffer.AsSpan(0, readLen));

        if (cipher is CamelliaCipher cam)
        {
            var engine = cam.CreateEngine();
            byte[] tmp = new byte[16];
            for (int pos = 0; pos + 16 <= alignedLen; pos += 16)
            {
                if ((pos & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
                CamelliaCipher.DecryptBlock(engine, alignedOff + pos, buffer, pos, tmp);
            }
        }
        else
        {
            for (int pos = 0; pos + 16 <= alignedLen; pos += 16)
            {
                if ((pos & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
                cipher.DecryptBlock(alignedOff + pos, buffer, pos);
            }
        }

        if (pad == 0 && alignedLen == outLen) return buffer;
        return buffer.AsSpan(pad, outLen).ToArray();
    }
}
