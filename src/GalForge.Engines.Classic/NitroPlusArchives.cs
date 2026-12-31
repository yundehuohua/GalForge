using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using ZstdSharp;

namespace GalForge.Engines.Classic;

internal sealed record NpaSchemeSpec(string Title, int TitleId, uint NameKey, byte[] Order)
{
    private readonly Lazy<byte[]> _keyTable = new(() => NitroPlusNpaArchiveFormat.GenerateKeyTable(TitleId, Order));
    public byte[] KeyTable => _keyTable.Value;
}

internal static class NitroSchemes
{
    internal const string ResourceName = "GalForge.NitroSchemes.json";

    private sealed record Catalog(IReadOnlyList<NpaSchemeSpec> NpaSchemes, IReadOnlyDictionary<string, byte[]> NpkKeys);

    private static readonly Lazy<Catalog> Loaded = new(Load);

    internal static IReadOnlyList<NpaSchemeSpec> NpaSchemes => Loaded.Value.NpaSchemes;
    internal static IReadOnlyDictionary<string, byte[]> NpkKeys => Loaded.Value.NpkKeys;

    private static Catalog Load()
    {
        var npa = new List<NpaSchemeSpec>();
        var npk = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        using var stream = typeof(NitroSchemes).Assembly.GetManifestResourceStream(ResourceName);
        if (stream is null)
            return new(npa, npk);

        try
        {
            using var doc = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 8 });
            var root = doc.RootElement;

            if (root.TryGetProperty("NPA", out var npaNode)
                && npaNode.TryGetProperty("knownSchemes", out var schemesNode)
                && schemesNode.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in schemesNode.EnumerateArray())
                {
                    if (!item.TryGetProperty("title", out var titleEl)
                        || !item.TryGetProperty("titleId", out var tidEl)
                        || !item.TryGetProperty("nameKey", out var nkEl)
                        || !item.TryGetProperty("order", out var orderEl))
                    {
                        continue;
                    }

                    string? title = titleEl.GetString();
                    string? orderHex = orderEl.GetString();
                    if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(orderHex))
                        continue;

                    byte[] order = Convert.FromHexString(orderHex);
                    if (order.Length < 16 || (order.Length > 16 && (order.Length & 1) != 0))
                        continue;

                    npa.Add(new NpaSchemeSpec(title, tidEl.GetInt32(), nkEl.GetUInt32(), order));
                }
            }

            if (root.TryGetProperty("NPK", out var npkNode)
                && npkNode.TryGetProperty("knownKeys", out var keysNode)
                && keysNode.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in keysNode.EnumerateObject())
                {
                    string? hex = prop.Value.GetString();
                    if (string.IsNullOrWhiteSpace(hex))
                        continue;
                    byte[] key = Convert.FromHexString(hex);
                    if (key.Length is 16 or 24 or 32)
                        npk[prop.Name] = key;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            return new([], new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase));
        }

        return new(npa, npk);
    }
}

internal static class NitroHelper
{
    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    internal static readonly Encoding Gb18030 = CodePagesEncodingProvider.Instance.GetEncoding(
        54936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;

    internal static string NormalizeSafePath(string rawPath)
    {
        Require(!string.IsNullOrWhiteSpace(rawPath), "Archive entry path is empty.");
        foreach (char ch in rawPath)
            Require(!char.IsControl(ch) && ch != ':', "Archive entry path contains invalid characters.");

        string normalized = rawPath.Replace('\\', '/');
        Require(!normalized.StartsWith('/') && !Path.IsPathRooted(normalized),
            "Archive entry path must be relative.");

        string[] parts = normalized.Split('/');
        var clean = new List<string>(parts.Length);
        foreach (string part in parts)
        {
            Require(part.Length > 0 && part != "." && part != "..",
                "Archive entry path contains invalid traversal or empty segments.");
            clean.Add(part);
        }

        return string.Join('/', clean);
    }

    internal static void ChargeMetadata(ref long used, long chars, long limit)
    {
        long next = checked(used + checked(chars * 2L));
        if (next > limit)
            throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, $"Metadata size {next} exceeds limit {limit}.");
        used = next;
    }

    internal static void CheckMemoryBudget(long packedBytes, long unpackedBytes, ResourceLimits limits)
    {
        long total = checked(packedBytes + unpackedBytes);
        if (total > limits.MaxMemoryCacheBytes)
            throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded,
                $"Buffer budget {total} (packed {packedBytes} + unpacked {unpackedBytes}) exceeds MaxMemoryCacheBytes ({limits.MaxMemoryCacheBytes}).");
    }

    internal static bool LooksLikeZlibHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length < 6) return false;
        byte cmf = data[0], flg = data[1];
        return (cmf & 0x0F) == 8 && (cmf >> 4) <= 7 && (((cmf << 8) | flg) % 31) == 0;
    }

    internal static byte[] InflateZlibStrict(byte[] packed, long unpackedSize, ResourceLimits limits, CancellationToken ct)
    {
        CheckMemoryBudget(packed.Length, unpackedSize, limits);
        int size = Size(unpackedSize, limits.MaxMemoryCacheBytes);
        Require(packed.Length >= 6, "Truncated zlib stream.");

        using var ms = new MemoryStream(packed, writable: false);
        using var zlib = new ZLibStream(ms, CompressionMode.Decompress);
        byte[] output = new byte[size];
        int dst = 0;
        while (dst < output.Length)
        {
            ct.ThrowIfCancellationRequested();
            int read = zlib.Read(output, dst, Math.Min(65536, output.Length - dst));
            if (read == 0) break;
            dst += read;
        }

        Require(dst == output.Length, "Truncated zlib payload.");
        Require(zlib.ReadByte() == -1, "Trailing uncompressed data in zlib payload.");
        Require(BinaryPrimitives.ReadUInt32BigEndian(packed.AsSpan(^4)) == Adler(output),
            "Invalid zlib Adler-32 checksum.");
        return output;
    }

    internal static bool MatchesKnownMagic(string extension, ReadOnlySpan<byte> head)
    {
        if (head.Length < 2) return false;
        return extension switch
        {
            ".png" => head.Length >= 8 && head[..8].SequenceEqual(PngMagic),
            ".jpg" or ".jpeg" => head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF,
            ".bmp" => head[0] == 'B' && head[1] == 'M',
            ".gif" => head.Length >= 6 && (head[..6].SequenceEqual("GIF87a"u8) || head[..6].SequenceEqual("GIF89a"u8)),
            ".dds" => head.Length >= 4 && head[..4].SequenceEqual("DDS "u8),
            ".ogg" => head.Length >= 4 && head[..4].SequenceEqual("OggS"u8),
            ".wav" => head.Length >= 12 && head[..4].SequenceEqual("RIFF"u8) && head[8..12].SequenceEqual("WAVE"u8),
            ".webp" => head.Length >= 12 && head[..4].SequenceEqual("RIFF"u8) && head[8..12].SequenceEqual("WEBP"u8),
            ".mp4" or ".m4a" => head.Length >= 8 && head[4..8].SequenceEqual("ftyp"u8),
            ".mpg" or ".mpeg" => head.Length >= 4 && head[0] == 0 && head[1] == 0 && head[2] == 1 && head[3] is 0xBA or 0xB3,
            ".usm" => head.Length >= 4 && head[..4].SequenceEqual("CRID"u8),
            _ => false
        };
    }

    internal static bool IsRecognizedExtensionMagic(string extension) => extension is
        ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".dds" or ".ogg" or ".wav" or ".webp" or ".mp4" or ".m4a" or ".mpg" or ".mpeg" or ".usm";

    internal static byte[] ReadExactlyChunked(IBinarySource source, long offset, int length, CancellationToken ct)
    {
        Bounds(offset, length, source.Length);
        byte[] buffer = new byte[length];
        int pos = 0;
        while (pos < length)
        {
            ct.ThrowIfCancellationRequested();
            int read = source.ReadAt(offset + pos, buffer.AsSpan(pos, Math.Min(65536, length - pos)));
            if (read == 0) throw new EndOfStreamException("Unexpected EOF reading archive payload.");
            pos += read;
        }
        return buffer;
    }

    /// <summary>
    /// Zero-copy wrapper overlaying a small decrypted prefix on top of a raw archive slice.
    /// </summary>
    internal sealed class PrefixedBinarySource : IBinarySource
    {
        private readonly byte[] _prefix;
        private readonly IBinarySource _tail;
        private readonly long _totalLength;
        private readonly long _start;
        private int _disposed;

        public PrefixedBinarySource(byte[] prefix, IBinarySource tail, long start = 0, long? length = null)
        {
            _prefix = prefix;
            _tail = tail;
            long full = checked(prefix.LongLength + tail.Length);
            long len = length ?? (full - start);
            Bounds(start, len, full);
            _start = start;
            _totalLength = len;
        }

        public long Length => _totalLength;

        public int ReadAt(long offset, Span<byte> destination)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (offset < 0 || offset >= _totalLength || destination.IsEmpty)
                return 0;

            long abs = checked(_start + offset);
            int maxRead = (int)Math.Min(destination.Length, _totalLength - offset);
            int copied = 0;

            if (abs < _prefix.Length)
            {
                int fromPrefix = (int)Math.Min(maxRead, _prefix.Length - abs);
                _prefix.AsSpan((int)abs, fromPrefix).CopyTo(destination[..fromPrefix]);
                copied += fromPrefix;
                abs += fromPrefix;
            }

            if (copied < maxRead)
            {
                long tailOffset = abs - _prefix.Length;
                int tailRead = _tail.ReadAt(tailOffset, destination.Slice(copied, maxRead - copied));
                copied += tailRead;
            }

            return copied;
        }

        public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(ReadAt(offset, destination.Span));
        }

        public IBinarySource Slice(long offset, long length)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            Bounds(offset, length, _totalLength);
            // Retain tail lease via fresh slice over the same underlying tail span.
            return new PrefixedBinarySource(_prefix, _tail.Slice(0, _tail.Length), checked(_start + offset), length);
        }

        public Stream OpenRead()
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            return new BinarySourceReadStream(this);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                _tail.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                return _tail.DisposeAsync();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>
/// Clean-room MIT GARbro-Mod implementation of Nitroplus <c>NPA\x01</c> archives.
/// Supports embedded NitroSchemes.json auto-matching plus explicit <c>npa_scheme</c>/<c>npa_key</c>.
/// Note: headerless <c>NPA/SG</c> (Steins;Gate) is intentionally not matched by this format.
/// </summary>
public sealed class NitroPlusNpaArchiveFormat()
    : ClassicFormat("archive.nitroplus.npa", "Nitroplus NPA", "Nitroplus", ".npa"), IArchiveFormat
{
    private const int HeaderSize = 41;
    private const int LamentoTitleId = 9;
    private const int TotonoTitleId = 22;
    private const uint DefaultNameKey = 0x87654321u;
    private const string SchemeParam = "npa_scheme";
    private const string KeyParam = "npa_key";

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".dds", ".tga", ".webp", ".tif", ".tiff", ".psd"
    };

    private static readonly byte[] BaseTable =
    [
        0x6F,0x05,0x6A,0xBF,0xA1,0xC7,0x8E,0xFB,0xD4,0x2F,0x80,0x58,0x4A,0x17,0x3B,0xB1,
        0x89,0xEC,0xA0,0x9F,0xD3,0xFC,0xC2,0x04,0x68,0x03,0xF3,0x25,0xBE,0x24,0xF1,0xBD,
        0xB8,0x41,0xC9,0x27,0x0E,0xA3,0xD8,0x7F,0x5B,0x8F,0x16,0x49,0xAA,0xB2,0x18,0xA7,
        0x33,0xE4,0xDB,0x48,0xCA,0xDE,0xAE,0xCD,0x13,0x1F,0x15,0x2E,0x39,0xF5,0x1E,0xDD,
        0x0F,0x88,0x4C,0x98,0x36,0xB4,0x3F,0x09,0x83,0xFD,0x32,0xBA,0x14,0x30,0x7A,0x63,
        0xB9,0x56,0x95,0x61,0xCC,0x8B,0xEF,0xDA,0xE5,0x2C,0xDC,0x12,0x1A,0x67,0x23,0x50,
        0xD1,0xC3,0x7E,0x6D,0xB6,0x90,0x3C,0xB3,0x0B,0xE2,0x91,0x70,0xA8,0xDF,0x44,0xC4,
        0xF4,0x01,0x5C,0x10,0x06,0xE7,0x54,0x40,0x43,0x72,0x38,0xBC,0xE3,0x07,0xFA,0x34,
        0x02,0xA4,0xF7,0x74,0xA9,0x4D,0x42,0xA5,0x85,0x35,0x79,0xD2,0x76,0x97,0x45,0x4F,
        0x08,0x5A,0xB0,0xEE,0x51,0x73,0x69,0x9E,0x94,0x47,0x77,0x29,0xD9,0x64,0x11,0xEB,
        0x37,0xAC,0x20,0x62,0x9A,0x6B,0x9C,0x75,0x22,0x87,0xAB,0x78,0x53,0xC8,0x5D,0xAD,
        0x2A,0xF2,0xCB,0xB7,0x0D,0xED,0x86,0x55,0xFF,0x19,0x57,0xD7,0xD5,0x60,0xC6,0x3D,
        0xEA,0xC1,0x6C,0xE1,0xC0,0x65,0x84,0xC5,0xE0,0x3E,0x7D,0x28,0x66,0xAF,0x1C,0x9B,
        0xCF,0x81,0x4E,0x26,0x59,0x2B,0x5F,0x7B,0xE8,0x8D,0x52,0x7C,0xF8,0x82,0x0C,0xF9,
        0x8C,0xE9,0xB5,0xE6,0x31,0x93,0x46,0x5E,0x1D,0x1B,0x4B,0x71,0xD6,0x92,0x3A,0xA6,
        0x2D,0x00,0x9D,0xBB,0x6E,0xF0,0x99,0xCE,0x21,0x0A,0xD0,0xF6,0xFE,0xA2,0x8A,0x96
    ];

    private sealed record NpaEntryRecord(
        string Path,
        string OriginalName,
        byte[] RawName,
        long Offset,
        long Size,
        long UnpackedSize,
        bool ArchiveCompressed,
        bool IsImageExtension);

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("NPA\x01"u8);

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < HeaderSize || source.Length < HeaderSize)
            return false;
        if (!Magic(source, "NPA\x01"u8))
            return false;

        int totalCount = source.ReadInt32LE(17);
        int folderCount = source.ReadInt32LE(21);
        int fileCount = source.ReadInt32LE(25);
        uint dirSize = source.ReadUInt32LE(37);

        if (totalCount < 0 || folderCount < 0 || fileCount < 0)
            return false;
        if (totalCount < (long)folderCount + fileCount || totalCount > limits.MaxEntryCount)
            return false;
        if (dirSize > limits.MaxIndexBytes || HeaderSize + (long)dirSize > source.Length)
            return false;

        return true;
    }

    protected override bool HasProtection(string name, IBinarySource source)
        => source.Length >= 17 && source.ReadUInt8(16) != 0;

    public ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid Nitroplus NPA header.");

            byte[] header = NitroHelper.ReadExactlyChunked(source, 0, HeaderSize, context.CancellationToken);
            int key1 = I32(header, 7);
            int key2 = I32(header, 11);
            bool compressed = header[15] != 0;
            bool encrypted = header[16] != 0;
            int totalCount = I32(header, 17);
            uint dirSize = U32(header, 37);

            byte[] indexBytes = Bytes(source, HeaderSize, dirSize, context.Limits.MaxIndexBytes, context.CancellationToken);

            NpaSchemeSpec? explicitScheme = null;
            string? schemeParam = Key(context, SchemeParam);
            string? keyParam = Key(context, KeyParam);
            bool hasCallerKey = schemeParam is not null || keyParam is not null;

            if (encrypted && hasCallerKey)
                explicitScheme = ParseExplicitScheme(schemeParam, keyParam, context.Limits);

            List<NpaEntryRecord>? entries = null;
            int arcKey = 0;
            NpaSchemeSpec? resolvedScheme = null;

            if (!encrypted)
            {
                arcKey = GetArchiveKey(0, key1, key2);
                entries = ParseIndex(indexBytes, totalCount, HeaderSize + (long)dirSize, source.Length,
                    arcKey, compressed, context.Limits, context.CancellationToken);
                Require(entries is not null && entries.Count > 0, "Invalid or empty Nitroplus NPA directory.");
            }
            else if (explicitScheme is not null)
            {
                arcKey = GetArchiveKey(explicitScheme.TitleId, key1, key2);
                entries = ParseIndex(indexBytes, totalCount, HeaderSize + (long)dirSize, source.Length,
                    arcKey, compressed, context.Limits, context.CancellationToken);
                if (entries is null || entries.Count == 0
                    || !ValidateScheme(source, entries, explicitScheme, arcKey, context.Limits, context.CancellationToken, strict: true))
                {
                    throw ProtectedVariant(missing: false,
                        $"指定的 NPA 方案 \"{explicitScheme.Title}\" 无法通过索引或条目校验。",
                        SchemeParam, KeyParam);
                }

                resolvedScheme = explicitScheme;
            }
            else
            {
                // Auto-match against embedded GARbro-Mod NitroSchemes.json (mul mode first, then Lamento add mode).
                foreach (bool useLamento in new[] { false, true })
                {
                    int candidateArcKey = useLamento ? unchecked(key1 + key2) : unchecked(key1 * key2);
                    var candidateEntries = ParseIndex(indexBytes, totalCount, HeaderSize + (long)dirSize, source.Length,
                        candidateArcKey, compressed, context.Limits, context.CancellationToken);
                    if (candidateEntries is null || candidateEntries.Count == 0)
                        continue;

                    entries ??= candidateEntries;
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var spec in NitroSchemes.NpaSchemes)
                    {
                        context.CancellationToken.ThrowIfCancellationRequested();
                        if ((spec.TitleId == LamentoTitleId) != useLamento)
                            continue;
                        string sig = $"{spec.TitleId}:{spec.NameKey:X8}:{Convert.ToHexString(spec.Order)}";
                        if (!seen.Add(sig))
                            continue;

                        if (ValidateScheme(source, candidateEntries, spec, candidateArcKey,
                                context.Limits, context.CancellationToken, strict: false))
                        {
                            entries = candidateEntries;
                            arcKey = candidateArcKey;
                            resolvedScheme = spec;
                            break;
                        }
                    }

                    if (resolvedScheme is not null)
                        break;
                }

                if (resolvedScheme is null)
                {
                    throw ProtectedVariant(missing: true,
                        "未能自动匹配此加密 NPA 封包的密钥方案。请在密钥页提供 npa_scheme（游戏名或 JSON）或 npa_key。",
                        SchemeParam, KeyParam);
                }
            }

            var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["npa.encrypted"] = encrypted ? "true" : "false",
                ["npa.compressed"] = compressed ? "true" : "false"
            };
            if (resolvedScheme is not null)
                metadata["npa.scheme"] = resolvedScheme.Title;

            return ValueTask.FromResult(Result<IArchiveSession>.Ok(
                new NpaSession(this, virtualName, source, entries!, resolvedScheme, arcKey, metadata)));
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

    internal static byte[] GenerateKeyTable(int titleId, byte[] order)
    {
        Require(order.Length >= 16, "NPA order table must be at least 16 bytes.");
        var table = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            int edx = i << 4;
            int dl = (edx + order[i & 0x0F]) & 0xFF;
            int dh = (edx + (order[i >> 4] << 8)) & 0xFF00;
            edx = (dh | dl) >> 4;
            table[BaseTable[i]] = (byte)(edx & 0xFF);
        }

        for (int i = 17; i < order.Length; i += 2)
        {
            int a = order[i - 1];
            int b = order[i];
            (table[a], table[b]) = (table[b], table[a]);
        }

        if (titleId == TotonoTitleId)
        {
            var totono = new byte[256];
            for (int i = 0; i < 256; i++)
            {
                byte r = table[i];
                r = table[r];
                r = table[r];
                totono[i] = (byte)~r;
            }
            return totono;
        }

        return table;
    }

    private static int GetArchiveKey(int titleId, int key1, int key2)
        => titleId == LamentoTitleId ? unchecked(key1 + key2) : unchecked(key1 * key2);

    private static byte DecryptNameByte(int index, int entryIndex, int arcKey)
    {
        int key = unchecked(0xFC * index);
        key = unchecked(key - (arcKey >> 24) - (arcKey >> 16) - (arcKey >> 8) - (arcKey & 0xFF));
        key = unchecked(key - (entryIndex >> 24) - (entryIndex >> 16) - (entryIndex >> 8) - entryIndex);
        return (byte)(key & 0xFF);
    }

    private static byte GetEntryKey(byte[] rawName, long unpackedSize, NpaSchemeSpec scheme, int arcKey)
    {
        int key = unchecked((int)scheme.NameKey);
        for (int i = 0; i < rawName.Length; i++)
            key = unchecked(key - rawName[i]);
        key = unchecked(key * rawName.Length);
        if (scheme.TitleId != LamentoTitleId)
        {
            key = unchecked(key + arcKey);
            key = unchecked(key * (int)unpackedSize);
        }
        return (byte)(key & 0xFF);
    }

    private static int GetEncryptedLength(byte[] rawName, long packedSize, int titleId)
    {
        int encLen = 0x1000 + (titleId == LamentoTitleId ? 0 : rawName.Length);
        return (int)Math.Min(packedSize, encLen);
    }

    private static void DecryptPrefixInPlace(Span<byte> data, byte[] rawName, long unpackedSize, NpaSchemeSpec scheme, int arcKey)
    {
        byte[] table = scheme.KeyTable;
        byte entryKey = GetEntryKey(rawName, unpackedSize, scheme, arcKey);
        if (scheme.TitleId == LamentoTitleId)
        {
            for (int i = 0; i < data.Length; i++)
                data[i] = unchecked((byte)(table[data[i]] - entryKey));
        }
        else
        {
            for (int i = 0; i < data.Length; i++)
                data[i] = unchecked((byte)(table[data[i]] - entryKey - i));
        }
    }

    private static List<NpaEntryRecord>? ParseIndex(
        byte[] indexBytes,
        int totalCount,
        long dataBaseOffset,
        long archiveLength,
        int arcKey,
        bool archiveCompressed,
        ResourceLimits limits,
        CancellationToken ct)
    {
        var entries = new List<NpaEntryRecord>(Math.Min(totalCount, 4096));
        int pos = 0;
        long metadataBytes = 0;

        for (int i = 0; i < totalCount; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            if (indexBytes.Length - pos < 21) return null;
            int nameSize = I32(indexBytes, pos);
            pos += 4;
            if (nameSize <= 0 || nameSize > indexBytes.Length - pos - 17)
                return null;
            Size(nameSize, limits.MaxMetadataBytes);

            int nameStart = pos;
            pos += nameSize;
            byte entryType = indexBytes[pos++];
            int _folderId = I32(indexBytes, pos);
            uint relOffset = U32(indexBytes, pos + 4);
            uint size = U32(indexBytes, pos + 8);
            uint unpackedSize = U32(indexBytes, pos + 12);
            pos += 16;

            if (entryType == 1)
                continue;
            if (entryType != 2 && entryType != 0)
                return null;

            long absOffset = checked(dataBaseOffset + relOffset);
            if (absOffset < 0 || size > archiveLength - absOffset)
                return null;

            Size(entries.Count + 1L, limits.MaxEntryCount);
            byte[] rawName = indexBytes.AsSpan(nameStart, nameSize).ToArray();
            for (int x = 0; x < rawName.Length; x++)
                rawName[x] = unchecked((byte)(rawName[x] + DecryptNameByte(x, i, arcKey)));

            if (!TryDecodeEntryName(rawName, out string originalName))
                return null;

            string safePath;
            try
            {
                safePath = NitroHelper.NormalizeSafePath(originalName);
            }
            catch (InvalidDataException)
            {
                return null;
            }

            NitroHelper.ChargeMetadata(ref metadataBytes, safePath.Length, limits.MaxMetadataBytes);

            string ext = Path.GetExtension(safePath);
            entries.Add(new NpaEntryRecord(
                safePath,
                originalName,
                rawName,
                absOffset,
                size,
                unpackedSize,
                archiveCompressed,
                ImageExtensions.Contains(ext)));
        }

        if (pos != indexBytes.Length)
            return null;

        return entries;
    }

    private static bool TryDecodeEntryName(byte[] rawName, out string name)
    {
        try
        {
            string sjis = Sjis.GetString(rawName);
            if (!sjis.Any(char.IsControl))
            {
                name = sjis;
                return true;
            }
        }
        catch (DecoderFallbackException)
        {
        }

        // Fan-translated Chinese-patched archives (e.g. Muramasa CN patches) may store GBK/GB18030 names.
        try
        {
            string gb = NitroHelper.Gb18030.GetString(rawName);
            if (!gb.Any(char.IsControl))
            {
                name = gb;
                return true;
            }
        }
        catch (DecoderFallbackException)
        {
        }

        name = string.Empty;
        return false;
    }

    private static bool ValidateScheme(
        IBinarySource source,
        List<NpaEntryRecord> entries,
        NpaSchemeSpec scheme,
        int arcKey,
        ResourceLimits limits,
        CancellationToken ct,
        bool strict)
    {
        var samples = PickValidationSamples(entries, limits);
        if (samples.Count == 0)
            return strict;

        int confirmed = 0;
        int unverifiable = 0;

        foreach (var entry in samples)
        {
            ct.ThrowIfCancellationRequested();
            string ext = Path.GetExtension(entry.Path).ToLowerInvariant();
            bool tryZlib = entry.ArchiveCompressed
                && entry.Size >= 6
                && (!entry.IsImageExtension || entry.Size != entry.UnpackedSize);

            if (tryZlib && checked(entry.Size + entry.UnpackedSize) <= limits.MaxMemoryCacheBytes)
            {
                byte[] buf = NitroHelper.ReadExactlyChunked(source, entry.Offset, (int)entry.Size, ct);
                int encLen = GetEncryptedLength(entry.RawName, buf.Length, scheme.TitleId);
                DecryptPrefixInPlace(buf.AsSpan(0, encLen), entry.RawName, entry.UnpackedSize, scheme, arcKey);

                if (NitroHelper.LooksLikeZlibHeader(buf))
                {
                    try
                    {
                        _ = NitroHelper.InflateZlibStrict(buf, entry.UnpackedSize, limits, ct);
                        confirmed++;
                        continue;
                    }
                    catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
                    {
                        if (!entry.IsImageExtension)
                            return false;
                    }
                }
                else if (!entry.IsImageExtension)
                {
                    return false;
                }

                if (entry.IsImageExtension && NitroHelper.MatchesKnownMagic(ext, buf))
                {
                    confirmed++;
                    continue;
                }

                return false;
            }

            // Uncompressed (or large) entry: inspect only the first encrypted prefix.
            int peekLen = (int)Math.Min(entry.Size, 64);
            if (peekLen == 0) continue;
            byte[] head = NitroHelper.ReadExactlyChunked(source, entry.Offset, peekLen, ct);
            DecryptPrefixInPlace(head, entry.RawName, entry.UnpackedSize, scheme, arcKey);

            if (NitroHelper.IsRecognizedExtensionMagic(ext))
            {
                if (!NitroHelper.MatchesKnownMagic(ext, head))
                    return false;
                confirmed++;
            }
            else if (entry.ArchiveCompressed && entry.Size >= 6)
            {
                // Compressed entry exceeded cache limit for full inflate: check zlib header bytes only.
                if (!NitroHelper.LooksLikeZlibHeader(head))
                    return false;
                confirmed++;
            }
            else
            {
                unverifiable++;
            }
        }

        if (confirmed > 0)
            return true;
        return strict && unverifiable > 0;
    }

    private static List<NpaEntryRecord> PickValidationSamples(List<NpaEntryRecord> entries, ResourceLimits limits)
    {
        var preferred = new List<NpaEntryRecord>(3);
        // 1. Small compressed non-image entries (strongest cryptographic check via zlib + Adler-32).
        foreach (var e in entries)
        {
            if (preferred.Count >= 3) break;
            if (e.ArchiveCompressed && !e.IsImageExtension && e.Size >= 6 && e.Size <= 256 * 1024
                && checked(e.Size + e.UnpackedSize) <= limits.MaxMemoryCacheBytes)
            {
                preferred.Add(e);
            }
        }

        // 2. Entries with recognizable file magic (images, audio, video).
        if (preferred.Count < 3)
        {
            foreach (var e in entries)
            {
                if (preferred.Count >= 3) break;
                if (e.Size >= 8 && NitroHelper.IsRecognizedExtensionMagic(Path.GetExtension(e.Path).ToLowerInvariant())
                    && !preferred.Contains(e))
                {
                    preferred.Add(e);
                }
            }
        }

        // 3. Fallback to first non-empty entries.
        if (preferred.Count == 0)
        {
            foreach (var e in entries)
            {
                if (preferred.Count >= 3) break;
                if (e.Size > 0)
                    preferred.Add(e);
            }
        }

        return preferred;
    }

    private NpaSchemeSpec ParseExplicitScheme(string? schemeParam, string? keyParam, ResourceLimits limits)
    {
        try
        {
            string? text = !string.IsNullOrWhiteSpace(schemeParam) ? schemeParam.Trim() : keyParam?.Trim();
            Require(!string.IsNullOrWhiteSpace(text));
            Size(text!.Length, limits.MaxMetadataBytes);

            if (text.StartsWith('{'))
            {
                using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 4 });
                var root = doc.RootElement;
                Require(root.ValueKind == JsonValueKind.Object);
                string title = root.TryGetProperty("title", out var tEl) && tEl.GetString() is { Length: > 0 } tv ? tv : "Custom";
                int titleId = root.TryGetProperty("titleId", out var tidEl) ? tidEl.GetInt32() : 0;
                uint nameKey = root.TryGetProperty("nameKey", out var nkEl) ? ParseUInt32(nkEl) : DefaultNameKey;
                Require(root.TryGetProperty("order", out var orderEl), "Missing order in npa_scheme JSON.");
                byte[] order = Convert.FromHexString(orderEl.GetString() ?? string.Empty);
                Require(order.Length >= 16 && (order.Length == 16 || (order.Length & 1) == 0));
                return new NpaSchemeSpec(title, titleId, nameKey, order);
            }

            // Lookup by known title name first.
            foreach (var known in NitroSchemes.NpaSchemes)
            {
                if (string.Equals(known.Title, text, StringComparison.OrdinalIgnoreCase))
                    return known;
            }

            // Compact format: "titleId:nameKey:orderHex" or raw hex order table.
            if (text.Contains(':'))
            {
                string[] parts = text.Split(':');
                Require(parts.Length == 3);
                int tid = int.Parse(parts[0], CultureInfo.InvariantCulture);
                uint nk = ParseUInt32Text(parts[1]);
                byte[] ord = Convert.FromHexString(parts[2]);
                Require(ord.Length >= 16 && (ord.Length == 16 || (ord.Length & 1) == 0));
                return new NpaSchemeSpec($"Custom({tid})", tid, nk, ord);
            }

            byte[] rawOrder = Convert.FromHexString(text);
            Require(rawOrder.Length >= 16 && (rawOrder.Length == 16 || (rawOrder.Length & 1) == 0));
            return new NpaSchemeSpec("Custom", 0, DefaultNameKey, rawOrder);
        }
        catch (Exception ex) when (BadInput(ex) || ex is InvalidOperationException)
        {
            throw ProtectedVariant(missing: false,
                "npa_scheme / npa_key 格式无效。可填写方案名称、JSON {\"titleId\":5,\"nameKey\":2271560481,\"order\":\"...\"} 或 \"titleId:nameKey:orderHex\"。",
                SchemeParam, KeyParam);
        }
    }

    private static uint ParseUInt32(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Number => el.GetUInt32(),
        JsonValueKind.String => ParseUInt32Text(el.GetString() ?? string.Empty),
        _ => throw new InvalidDataException("Expected integer or hex string.")
    };

    private static uint ParseUInt32Text(string text)
    {
        string trimmed = text.Trim();
        return trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? uint.Parse(trimmed.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture)
            : uint.Parse(trimmed, CultureInfo.InvariantCulture);
    }

    private sealed class NpaSession(
        NitroPlusNpaArchiveFormat format,
        string sourceName,
        IBinarySource source,
        List<NpaEntryRecord> entries,
        NpaSchemeSpec? scheme,
        int arcKey,
        IReadOnlyDictionary<string, string> metadata) : IArchiveSession
    {
        private int _disposed;
        public string FormatId => format.FormatId;
        public string EngineFamily => format.EngineFamily;
        public string SourceName => sourceName;
        public IReadOnlyDictionary<string, string> Metadata => metadata;

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            await Task.CompletedTask;
            for (int i = 0; i < entries.Count; i++)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                context.CancellationToken.ThrowIfCancellationRequested();
                var e = entries[i];
                long advertisedUnpacked = e.ArchiveCompressed ? e.UnpackedSize : e.Size;
                if (e.ArchiveCompressed && e.IsImageExtension && e.Size > 0 && e.Size != e.UnpackedSize)
                    advertisedUnpacked = IsZlibCompressedImage(e) ? e.UnpackedSize : e.Size;
                yield return new ArchiveEntry(
                    new ArchiveEntryId(i),
                    e.OriginalName,
                    e.Path,
                    e.Size,
                    advertisedUnpacked,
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
                var entry = entries[(int)entryId.Value];

                if (entry.Size == 0)
                {
                    if (entry.ArchiveCompressed && entry.UnpackedSize > context.Limits.MaxExtractionBytes)
                        throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Entry exceeds MaxExtractionBytes.");
                    Require(!entry.ArchiveCompressed || entry.UnpackedSize == 0, "Compressed entry has zero packed size.");
                    return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(ReadOnlyMemory<byte>.Empty)));
                }

                bool maybeZlib = entry.ArchiveCompressed;
                if (maybeZlib && !entry.IsImageExtension)
                {
                    if (entry.UnpackedSize > context.Limits.MaxExtractionBytes)
                        throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Entry exceeds MaxExtractionBytes.");
                    byte[] packed = LoadAndDecryptWhole(entry, context.Limits, context.CancellationToken);
                    byte[] inflated = NitroHelper.InflateZlibStrict(packed, entry.UnpackedSize, context.Limits, context.CancellationToken);
                    return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(inflated)));
                }

                if (maybeZlib && entry.IsImageExtension && IsZlibCompressedImage(entry))
                {
                    // Muramasa cg.npa/cg2.npa zlib-compress PNG/JPG despite GARbro's generic image exclusion.
                    if (entry.UnpackedSize > context.Limits.MaxExtractionBytes)
                        throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Entry exceeds MaxExtractionBytes.");
                    byte[] packed = LoadAndDecryptWhole(entry, context.Limits, context.CancellationToken);
                    byte[] inflated = NitroHelper.InflateZlibStrict(packed, entry.UnpackedSize, context.Limits, context.CancellationToken);
                    return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(inflated)));
                }

                if (entry.Size > context.Limits.MaxExtractionBytes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Entry exceeds MaxExtractionBytes.");

                if (scheme is null)
                    return ValueTask.FromResult(Result<IBinarySource>.Ok(source.Slice(entry.Offset, entry.Size)));

                int encLen = GetEncryptedLength(entry.RawName, entry.Size, scheme.TitleId);
                byte[] prefix = NitroHelper.ReadExactlyChunked(source, entry.Offset, encLen, context.CancellationToken);
                DecryptPrefixInPlace(prefix, entry.RawName, entry.UnpackedSize, scheme, arcKey);

                if (encLen == entry.Size)
                    return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(prefix)));

                var tail = source.Slice(entry.Offset + encLen, entry.Size - encLen);
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new NitroHelper.PrefixedBinarySource(prefix, tail)));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
            {
                return ValueTask.FromResult(Failure<IBinarySource>(e, sourceName));
            }
        }

        private bool IsZlibCompressedImage(NpaEntryRecord entry)
        {
            int peekLen = (int)Math.Min(entry.Size, 16);
            Span<byte> peek = stackalloc byte[peekLen];
            source.ReadExactlyAt(entry.Offset, peek);
            if (scheme is not null)
                DecryptPrefixInPlace(peek, entry.RawName, entry.UnpackedSize, scheme, arcKey);
            string ext = Path.GetExtension(entry.Path).ToLowerInvariant();
            return NitroHelper.LooksLikeZlibHeader(peek) && !NitroHelper.MatchesKnownMagic(ext, peek);
        }

        private byte[] LoadAndDecryptWhole(NpaEntryRecord entry, ResourceLimits limits, CancellationToken ct)
        {
            NitroHelper.CheckMemoryBudget(entry.Size, entry.UnpackedSize, limits);
            byte[] data = NitroHelper.ReadExactlyChunked(source, entry.Offset, Size(entry.Size, limits.MaxMemoryCacheBytes), ct);
            if (scheme is not null)
            {
                int encLen = GetEncryptedLength(entry.RawName, data.Length, scheme.TitleId);
                DecryptPrefixInPlace(data.AsSpan(0, encLen), entry.RawName, entry.UnpackedSize, scheme, arcKey);
            }
            return data;
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var res = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            if (!res.IsSuccess) return res.MapFailure<Stream>();
            using var entry = res.Value;
            return Result<Stream>.Ok(new BinarySourceReadStream(entry));
        }

        public ValueTask DisposeAsync()
            => Interlocked.Exchange(ref _disposed, 1) == 0 ? source.DisposeAsync() : ValueTask.CompletedTask;
    }
}

/// <summary>
/// Clean-room MIT GARbro-Mod implementation of Nitroplus/Mware <c>NPK2</c> and <c>NPK3</c> archives.
/// Uses AES-CBC-PKCS7 with deflate (<c>NPK2</c>) or Zstandard (<c>NPK3</c>) per-segment compression.
/// </summary>
public sealed class NitroPlusNpkArchiveFormat()
    : ClassicFormat("archive.nitroplus.npk", "Nitroplus NPK", "Nitroplus", ".npk"), IArchiveFormat
{
    private const int HeaderSize = 0x20;
    private const string KeyParam = "npk_key";

    private sealed record NpkSegment(long Offset, uint AlignedSize, uint Size, uint UnpackedSize)
    {
        public bool IsCompressed => Size < UnpackedSize;
    }

    private sealed record NpkEntryRecord(string Path, long PackedSize, long UnpackedSize, List<NpkSegment> Segments);

    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [U32("NPK2"u8, 0), U32("NPK3"u8, 0)]);

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < HeaderSize || source.Length < HeaderSize)
            return false;
        if (!Magic(source, "NPK2"u8) && !Magic(source, "NPK3"u8))
            return false;

        int count = source.ReadInt32LE(0x18);
        uint indexSize = source.ReadUInt32LE(0x1C);
        return count > 0
            && count <= limits.MaxEntryCount
            && indexSize >= 16
            && (indexSize & 15) == 0
            && indexSize <= limits.MaxIndexBytes
            && HeaderSize + (long)indexSize <= source.Length;
    }

    protected override bool HasProtection(string name, IBinarySource source) => true;

    public ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid Nitroplus NPK header.");

            byte[] header = NitroHelper.ReadExactlyChunked(source, 0, HeaderSize, context.CancellationToken);
            int version = header[3] - '0';
            byte[] iv = header.AsSpan(8, 16).ToArray();
            int count = I32(header, 0x18);
            uint indexSize = U32(header, 0x1C);

            NitroHelper.CheckMemoryBudget(indexSize, indexSize, context.Limits);
            byte[] encryptedIndex = Bytes(source, HeaderSize, indexSize, context.Limits.MaxIndexBytes, context.CancellationToken);

            string? callerKeyText = Key(context, KeyParam);
            if (callerKeyText is not null)
            {
                byte[] key = ParseCallerKey(callerKeyText, context.Limits);
                var entries = TryDecryptAndParseIndex(encryptedIndex, key, iv, count, source.Length, context.Limits, context.CancellationToken);
                if (entries is null || entries.Count == 0)
                    throw ProtectedVariant(missing: false, "提供的 npk_key 无法解密 NPK 索引或校验失败。", KeyParam);

                return ValueTask.FromResult(Result<IArchiveSession>.Ok(
                    new NpkSession(this, virtualName, source, version, key, iv, entries, "custom")));
            }

            foreach (var (title, key) in NitroSchemes.NpkKeys)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var entries = TryDecryptAndParseIndex(encryptedIndex, key, iv, count, source.Length, context.Limits, context.CancellationToken);
                if (entries is not null && entries.Count > 0)
                {
                    return ValueTask.FromResult(Result<IArchiveSession>.Ok(
                        new NpkSession(this, virtualName, source, version, key, iv, entries, title)));
                }
            }

            throw ProtectedVariant(missing: true,
                "未能自动匹配此 NPK 封包的 AES 密钥。请在密钥页提供 npk_key（十六进制 AES 密钥或已知作品名）。",
                KeyParam);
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

    private byte[] ParseCallerKey(string rawKey, ResourceLimits limits)
    {
        try
        {
            string trimmed = rawKey.Trim();
            Size(trimmed.Length, limits.MaxMetadataBytes);
            if (NitroSchemes.NpkKeys.TryGetValue(trimmed, out var known))
                return known;
            if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed[2..];
            byte[] bytes = Convert.FromHexString(trimmed);
            Require(bytes.Length is 16 or 24 or 32, "NPK AES key must be 16, 24, or 32 bytes.");
            return bytes;
        }
        catch (Exception ex) when (BadInput(ex))
        {
            throw ProtectedVariant(missing: false, "npk_key 格式无效，需要 16/24/32 字节十六进制密钥或已知作品名。", KeyParam);
        }
    }

    private static List<NpkEntryRecord>? TryDecryptAndParseIndex(
        byte[] encryptedIndex,
        byte[] key,
        byte[] iv,
        int count,
        long archiveLength,
        ResourceLimits limits,
        CancellationToken ct)
    {
        byte[] decrypted;
        try
        {
            decrypted = DecryptAesCbcPkcs7(encryptedIndex, key, iv);
        }
        catch (CryptographicException)
        {
            return null;
        }

        var entries = new List<NpkEntryRecord>(Math.Min(count, 4096));
        int pos = 0;
        long metadataBytes = 0;

        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            if (decrypted.Length - pos < 3) return null;
            pos++; // isSolid flag
            int nameLen = U16(decrypted, pos);
            pos += 2;
            if (nameLen == 0 || nameLen > 0x104 || decrypted.Length - pos < nameLen + 40)
                return null;

            string rawName;
            try
            {
                rawName = Utf8.GetString(decrypted, pos, nameLen);
            }
            catch (DecoderFallbackException)
            {
                return null;
            }
            pos += nameLen;

            string safePath;
            try
            {
                safePath = NitroHelper.NormalizeSafePath(rawName);
            }
            catch (InvalidDataException)
            {
                return null;
            }

            uint unpackedSize = U32(decrypted, pos);
            pos += 4;
            pos += 32; // SHA-256 checksum
            int segCount = I32(decrypted, pos);
            pos += 4;
            if (segCount < 0 || segCount > (decrypted.Length - pos) / 20)
                return null;

            var segments = new List<NpkSegment>(segCount);
            long packedTotal = 0;
            long unpackedTotal = 0;
            for (int j = 0; j < segCount; j++)
            {
                long segOffset = BinaryPrimitives.ReadInt64LittleEndian(decrypted.AsSpan(pos, 8));
                uint alignedSize = U32(decrypted, pos + 8);
                uint segSize = U32(decrypted, pos + 12);
                uint segUnpacked = U32(decrypted, pos + 16);
                pos += 20;

                if (segOffset < 0 || alignedSize < 16 || (alignedSize & 15) != 0 || alignedSize > archiveLength - segOffset)
                    return null;
                if (segSize > alignedSize || segSize > segUnpacked)
                    return null;

                packedTotal = checked(packedTotal + alignedSize);
                unpackedTotal = checked(unpackedTotal + segUnpacked);
                segments.Add(new NpkSegment(segOffset, alignedSize, segSize, segUnpacked));
            }

            if (segCount == 0 && unpackedSize != 0)
                return null;
            if (segCount > 0 && unpackedTotal != unpackedSize)
                return null;

            Size(entries.Count + 1L, limits.MaxEntryCount);
            NitroHelper.ChargeMetadata(ref metadataBytes, safePath.Length, limits.MaxMetadataBytes);
            entries.Add(new NpkEntryRecord(safePath, packedTotal, unpackedSize, segments));
        }

        return pos == decrypted.Length ? entries : null;
    }

    private static byte[] DecryptAesCbcPkcs7(byte[] ciphertext, byte[] key, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = key;
        aes.IV = iv;
        using var decryptor = aes.CreateDecryptor();
        return decryptor.TransformFinalBlock(ciphertext, 0, ciphertext.Length);
    }

    private sealed class NpkSession(
        NitroPlusNpkArchiveFormat format,
        string sourceName,
        IBinarySource source,
        int version,
        byte[] key,
        byte[] iv,
        List<NpkEntryRecord> entries,
        string matchedTitle) : IArchiveSession
    {
        private int _disposed;
        public string FormatId => format.FormatId;
        public string EngineFamily => format.EngineFamily;
        public string SourceName => sourceName;
        public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["npk.version"] = version.ToString(CultureInfo.InvariantCulture),
            ["npk.keyTitle"] = matchedTitle
        };

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            await Task.CompletedTask;
            for (int i = 0; i < entries.Count; i++)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                context.CancellationToken.ThrowIfCancellationRequested();
                var e = entries[i];
                yield return new ArchiveEntry(
                    new ArchiveEntryId(i),
                    e.Path,
                    e.Path,
                    e.PackedSize,
                    e.UnpackedSize,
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
                var entry = entries[(int)entryId.Value];
                if (entry.UnpackedSize > context.Limits.MaxExtractionBytes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Entry exceeds MaxExtractionBytes.");

                if (entry.UnpackedSize == 0)
                    return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(ReadOnlyMemory<byte>.Empty)));

                int totalOut = Size(entry.UnpackedSize, context.Limits.MaxMemoryCacheBytes);
                long maxSegPacked = 0;
                foreach (var seg in entry.Segments)
                    if (seg.AlignedSize > maxSegPacked) maxSegPacked = seg.AlignedSize;
                // Account for output buffer + encrypted segment + decrypted segment live simultaneously.
                NitroHelper.CheckMemoryBudget(checked(maxSegPacked * 2L), totalOut, context.Limits);

                byte[] output = new byte[totalOut];
                int writePos = 0;

                foreach (var seg in entry.Segments)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    byte[] enc = NitroHelper.ReadExactlyChunked(source, seg.Offset, Size(seg.AlignedSize, context.Limits.MaxMemoryCacheBytes), context.CancellationToken);
                    byte[] dec = DecryptAesCbcPkcs7(enc, key, iv);
                    Require(dec.Length == seg.Size, "NPK decrypted segment length mismatch.");

                    int expectedSegOut = Size(seg.UnpackedSize, totalOut - writePos);
                    if (seg.IsCompressed)
                    {
                        using var ms = new MemoryStream(dec, writable: false);
                        using Stream codec = version switch
                        {
                            2 => new DeflateStream(ms, CompressionMode.Decompress),
                            3 => new DecompressionStream(ms),
                            _ => throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported NPK version {version}.")
                        };

                        int segDst = 0;
                        while (segDst < expectedSegOut)
                        {
                            context.CancellationToken.ThrowIfCancellationRequested();
                            int read = codec.Read(output, writePos + segDst, Math.Min(65536, expectedSegOut - segDst));
                            if (read == 0) break;
                            segDst += read;
                        }
                        Require(segDst == expectedSegOut, "Truncated NPK compressed segment.");
                        Require(codec.ReadByte() == -1, "Trailing data in NPK compressed segment.");
                    }
                    else
                    {
                        Require(dec.Length == expectedSegOut, "NPK raw segment size mismatch.");
                        dec.CopyTo(output.AsSpan(writePos, expectedSegOut));
                    }

                    writePos += expectedSegOut;
                }

                Require(writePos == output.Length, "NPK output size mismatch.");
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(output)));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (CryptographicException ex)
            {
                return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.ProtectedResource, ex.Message, sourceName));
            }
            catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
            {
                return ValueTask.FromResult(Failure<IBinarySource>(e, sourceName));
            }
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var res = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            if (!res.IsSuccess) return res.MapFailure<Stream>();
            using var entry = res.Value;
            return Result<Stream>.Ok(new BinarySourceReadStream(entry));
        }

        public ValueTask DisposeAsync()
            => Interlocked.Exchange(ref _disposed, 1) == 0 ? source.DisposeAsync() : ValueTask.CompletedTask;
    }
}
