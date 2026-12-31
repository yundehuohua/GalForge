using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace GalForge.Engines.Classic;

/// <summary>
/// Leaf/Selene KCAP archives. Covers Leaf v0/v1/v2 (used by WHITE ALBUM 2)
/// and the older Selene layout, including optional LZSS and passphrase layer.
/// </summary>
public sealed class LeafKcapArchiveFormat()
    : ClassicArchive("archive.leaf.kcap", "Leaf / Selene KCAP", "Leaf / Selene", ".pack", ".pak")
{
    private enum Layout
    {
        LeafV0,
        LeafV1,
        LeafV2,
        Selene
    }

    private sealed record HeaderInfo(
        Layout Layout,
        int IndexOffset,
        int Count,
        int Stride,
        int NameWidth,
        int PackedOffset,
        int UnpackedOffset,
        int OffsetOffset,
        int SizeOffset,
        int EncryptedOffset);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 16 || !Magic(s, "KCAP"u8)) return false;
        var header = Detect(s, limits);
        return header is not null && s.Length >= header.IndexOffset + (long)header.Count * header.Stride;
    }

    protected override bool HasProtection(string name, IBinarySource source)
    {
        // Only the old Selene layout marks individual entries as encrypted.
        var header = source.Length >= 16 ? Detect(source, new ResourceLimits()) : null;
        return header?.Layout == Layout.Selene;
    }

    private const string DefaultSelenePassphrase = "Selene.Default.Password";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        var header = Detect(s, c.Limits) ?? throw new InvalidDataException("Invalid KCAP index.");
        byte[]? keyTable = null;
        bool requiresPassphrase = header.Layout == Layout.Selene && HeaderHasEncryptedEntry(s, header);
        if (requiresPassphrase)
            keyTable = ResolveSeleneKeyTable(s, header, c);

        for (int i = 0; i < header.Count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            long p = header.IndexOffset + (long)i * header.Stride;
            byte[] record = Bytes(s, p, header.Stride, c.Limits.MaxIndexBytes);
            string entryName = header.Layout == Layout.Selene
                ? Name(record.AsSpan(0, header.NameWidth))
                : NameLenient(record.AsSpan(header.Layout == Layout.LeafV0 ? 0 : 4, header.NameWidth));
            Require(entryName.Length > 0 && !entryName.Any(char.IsControl), "Invalid KCAP entry name.");

            bool packed = header.Layout == Layout.LeafV0 || record[header.PackedOffset] != 0;
            bool encrypted = header.PackedOffset >= 0 && header.EncryptedOffset > 0 &&
                             U32(record, header.EncryptedOffset) != 0;
            long offset;
            long size;
            if (header.Layout == Layout.Selene)
            {
                offset = U32(record, header.OffsetOffset);
                size = U32(record, header.SizeOffset);
            }
            else
            {
                offset = U32(record, header.OffsetOffset);
                size = U32(record, header.SizeOffset);
            }
            if (size == 0) continue;
            Bounds(offset, size, s.Length);

            long unpacked = size;
            Func<OperationContext, byte[]>? decode = null;
            string? unavailable = null;
            if (encrypted && keyTable is null)
            {
                throw Protected(true, "kcap_passphrase");
            }

            if (header.Layout == Layout.Selene)
            {
                byte[]? table = keyTable;
                if (encrypted)
                {
                    decode = ctx => DecryptKcap(
                        Bytes(s, offset, size, ctx.Limits.MaxMemoryCacheBytes),
                        table!);
                }
            }
            else if (packed)
            {
                if (size < 8)
                {
                    unavailable = "KCAP packed entry is smaller than its 8-byte prefix.";
                }
                else
                {
                    uint declaredUnpacked = s.ReadUInt32LE(offset + 4);
                    if (declaredUnpacked == 0 || declaredUnpacked > c.Limits.MaxExtractionBytes)
                    {
                        unavailable = "KCAP packed entry has an invalid unpacked size.";
                    }
                    else
                    {
                        unpacked = declaredUnpacked;
                        decode = ctx =>
                        {
                            if (unpacked > ctx.Limits.MaxExtractionBytes)
                                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "KCAP entry exceeds extraction budget.");
                            byte[] packedBytes = Bytes(
                                s,
                                offset + 8,
                                size - 8,
                                ctx.Limits.MaxMemoryCacheBytes);
                            return Wave2.Lzss(packedBytes, (int)unpacked, fill: 0x20);
                        };
                    }
                }
            }

            yield return new(
                entryName,
                offset,
                size,
                unpacked,
                decode,
                Metadata: new Dictionary<string, string>
                {
                    ["kcap.layout"] = header.Layout.ToString(),
                    ["kcap.packed"] = packed.ToString()
                },
                UnavailableReason: unavailable);
        }
    }

    private static HeaderInfo? Detect(IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 16) return null;

        int c0 = TryCount(s.ReadUInt32LE(4), limits);
        if (c0 > 0 && s.Length >= 0x24)
        {
            uint first = s.ReadUInt32LE(0x20);
            if (first == (uint)(checked(c0 * 0x20L + 8)))
            {
                return new(Layout.LeafV0, 8, c0, 0x20, 0x18, 0, 0, 0x18, 0x1C, 0);
            }
        }
        if (c0 > 0 && s.Length >= 0x28)
        {
            uint first = s.ReadUInt32LE(0x24);
            if (first == (uint)(checked(c0 * 0x24L + 8)))
            {
                return new(Layout.LeafV1, 8, c0, 0x24, 0x18, 0, 0, 0x1C, 0x20, 0);
            }
        }

        if (s.Length >= 0x2C)
        {
            int c1 = TryCount(s.ReadUInt32LE(8), limits);
            uint first = s.ReadUInt32LE(0x28);
            if (c1 > 0 && first == (uint)(checked(c1 * 0x24L + 0xC)))
            {
                return new(Layout.LeafV1, 0xC, c1, 0x24, 0x18, 0, 0, 0x1C, 0x20, 0);
            }
        }
        if (s.Length >= 0x38)
        {
            int c2 = TryCount(s.ReadUInt32LE(12), limits);
            uint first = s.ReadUInt32LE(0x34);
            if (c2 > 0 && first == (uint)(checked(c2 * 0x2CL + 0x10)))
            {
                return new(Layout.LeafV2, 0x10, c2, 0x2C, 0x18, 0, 0x1C, 0x24, 0x28, 0);
            }
        }

        // Older Selene layout: count at +4, 0x54-byte entries from +8.
        if (c0 > 0 && s.Length >= 8 + 0x54)
        {
            long indexEnd = checked(8L + (long)c0 * 0x54);
            if (indexEnd <= s.Length)
            {
                string firstName = Name(s.ReadBytesAt(8, 0x40, 0x40));
                uint first = s.ReadUInt32LE(8 + 0x48);
                uint size0 = s.ReadUInt32LE(8 + 0x4C);
                if (firstName.Length > 0 && !firstName.Any(char.IsControl) &&
                    first >= indexEnd && first < s.Length && first <= s.Length - size0)
                {
                    return new(Layout.Selene, 8, c0, 0x54, 0x40, 0x50, 0, 0x48, 0x4C, 0x50);
                }
            }
        }
        return null;
    }

    private static bool HeaderHasEncryptedEntry(IBinarySource s, HeaderInfo h)
    {
        for (int i = 0; i < h.Count; i++)
        {
            long p = h.IndexOffset + (long)i * h.Stride + h.EncryptedOffset;
            if (s.ReadUInt32LE(p) != 0) return true;
        }
        return false;
    }

    private static int TryCount(uint value, ResourceLimits limits) =>
        value is > 0 && value <= limits.MaxEntryCount ? (int)value : 0;

    private static byte[] DecryptKcap(byte[] data, byte[] keyTable)
    {
        for (int i = 0; i < data.Length; i++)
            data[i] ^= keyTable[i & 0xFFFF];
        return data;
    }

    private byte[] ResolveSeleneKeyTable(IBinarySource s, HeaderInfo header, OperationContext c)
    {
        string? explicitPass = Key(c, "kcap_passphrase");
        if (!string.IsNullOrEmpty(explicitPass))
            return BuildKcapKeyTable(explicitPass);

        var known = LoadSeleneKnownSchemes();
        string? explicitScheme = Key(c, "kcap_scheme");
        if (!string.IsNullOrEmpty(explicitScheme))
        {
            if (known.TryGetValue(explicitScheme.Trim(), out string? mapped) && !string.IsNullOrEmpty(mapped))
                return BuildKcapKeyTable(mapped);
            throw Protected(false, "kcap_passphrase", "kcap_scheme");
        }

        // Find the first non-empty encrypted entry for validation probing.
        string probeName = string.Empty;
        long probeOff = 0;
        long probeSize = 0;
        for (int i = 0; i < header.Count; i++)
        {
            long p = header.IndexOffset + (long)i * header.Stride;
            byte[] rec = Bytes(s, p, header.Stride, c.Limits.MaxIndexBytes);
            if (U32(rec, header.EncryptedOffset) == 0) continue;
            long sz = U32(rec, header.SizeOffset);
            if (sz <= 0) continue;
            long off = U32(rec, header.OffsetOffset);
            if (off < 0 || sz > s.Length - off) continue;
            probeName = Name(rec.AsSpan(0, header.NameWidth));
            probeOff = off;
            probeSize = Math.Min(sz, 4096);
            break;
        }

        if (probeSize <= 0)
            throw Protected(true, "kcap_passphrase");

        byte[] sample = Bytes(s, probeOff, probeSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var candidates = new List<string>(known.Count + 1);
        candidates.AddRange(known.Values);
        candidates.Add(DefaultSelenePassphrase);
        foreach (string candidate in candidates.Distinct(StringComparer.Ordinal))
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            byte[] table = BuildKcapKeyTable(candidate);
            byte[] buf = (byte[])sample.Clone();
            DecryptKcap(buf, table);
            if (LooksValidSelenePayload(buf, probeName))
                return table;
        }
        throw Protected(true, "kcap_passphrase");
    }

    private static Dictionary<string, string> LoadSeleneKnownSchemes()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!Wave6Schemes.TryGetScheme("KCAP", out var scheme) ||
            !scheme.TryGetProperty("KnownSchemes", out var known) ||
            known.ValueKind != JsonValueKind.Object)
            return map;
        foreach (var prop in known.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { Length: > 0 } val)
                map[prop.Name] = val;
        }
        return map;
    }

    private static bool LooksValidSelenePayload(byte[] data, string entryName)
    {
        if (data.Length == 0) return false;
        ReadOnlySpan<byte> head = data.AsSpan(0, Math.Min(16, data.Length));
        string ext = Path.GetExtension(entryName).ToLowerInvariant();
        switch (ext)
        {
            case ".bmp":
                return head.Length >= 2 && head[0] == 'B' && head[1] == 'M';
            case ".png":
                return head.Length >= 8 && head[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
            case ".jpg" or ".jpeg":
                return head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF;
            case ".ogg":
                return head.Length >= 4 && head[..4].SequenceEqual("OggS"u8);
            case ".wav":
                return head.Length >= 4 && head[..4].SequenceEqual("RIFF"u8);
            case ".dds":
                return head.Length >= 4 && head[..4].SequenceEqual("DDS "u8);
        }

        if (Wave2.DetectExt(head) != ".bin") return true;
        if (head.Length >= 4 && (head[..4].SequenceEqual("DDS "u8) || head[..4].SequenceEqual("RIFF"u8) ||
                                 head[..4].SequenceEqual("OggS"u8) || head[..4].SequenceEqual("GIF8"u8) ||
                                 head[..4].SequenceEqual("KCAP"u8) || head[..4].SequenceEqual("PK\x03\x04"u8)))
            return true;

        int n = Math.Min(data.Length, 128);
        bool hasHigh = false;
        for (int i = 0; i < n; i++)
        {
            byte b = data[i];
            if (b == 0 || (b < 0x20 && b is not (0x09 or 0x0A or 0x0D)) || b == 0x7F)
                return false;
            if (b >= 0x80) hasHigh = true;
        }
        if (!hasHigh) return true;

        try
        {
            string utf8 = StrictUtf8.GetString(data, 0, n);
            if (utf8.Length > 0 && !utf8.Any(ch => char.IsControl(ch) && ch is not ('\t' or '\r' or '\n')))
                return true;
        }
        catch (DecoderFallbackException) { }

        int pairs = 0;
        for (int i = 0; i < n; i++)
        {
            byte b = data[i];
            if (b < 0x80) continue;
            if ((b is >= 0x81 and <= 0x9F or >= 0xE0 and <= 0xEF) && i + 1 < n)
            {
                byte t = data[i + 1];
                if (t is >= 0x40 and <= 0x7E or >= 0x80 and <= 0xFC)
                {
                    pairs++;
                    i++;
                    continue;
                }
            }
            return false;
        }
        return pairs > 0;
    }

    private static byte[] BuildKcapKeyTable(string passphrase)
    {
        if (passphrase.Length < 8) passphrase = DefaultSelenePassphrase;
        byte[] passBytes = Encoding.GetEncoding(932).GetBytes(passphrase);
        uint seed = Wave2.Crc32(passBytes);
        var rng = new SignedMersenneTwister(unchecked((int)seed));
        var table = new byte[0x10000];
        for (int i = 0; i < table.Length; i++)
        {
            int key = rng.Random();
            table[i] = (byte)(passphrase[i % passphrase.Length] ^ (key >> 16));
        }
        return table;
    }

    private sealed class SignedMersenneTwister
    {
        private const int StateLength = 624;
        private const int StateM = 397;
        private const int MatrixA = unchecked((int)0x9908B0DF);
        private const int MaskB = unchecked((int)0x9D2C5680);
        private const int MaskC = unchecked((int)0xEFC60000);
        private readonly int[] _state = new int[StateLength];
        private int _position;

        public SignedMersenneTwister(int seed)
        {
            _state[0] = seed;
            for (int i = 1; i < StateLength; i++)
            {
                _state[i] = unchecked(i + 0x6C078965 * (_state[i - 1] ^ (_state[i - 1] >> 30)));
            }
            _position = StateLength;
        }

        public int Random()
        {
            if (_position >= StateLength)
            {
                int i;
                for (i = 0; i < StateLength - StateM; i++)
                {
                    int x = _state[i] ^ _state[i + 1];
                    _state[i] = _state[i + StateM] ^
                                (((_state[i] ^ x) & 1) != 0 ? MatrixA : 0) ^
                                ((_state[i] ^ (x & 0x7FFFFFFF)) >> 1);
                }
                for (; i < StateLength - 1; i++)
                {
                    int x = _state[i] ^ _state[i + 1];
                    _state[i] = _state[i + StateM - StateLength] ^
                                (((_state[i] ^ x) & 1) != 0 ? MatrixA : 0) ^
                                ((_state[i] ^ (x & 0x7FFFFFFF)) >> 1);
                }
                int z = _state[StateLength - 1] ^ ((_state[0] ^ _state[StateLength - 1]) & 0x7FFFFFFF);
                _state[StateLength - 1] = _state[StateM - 1] ^ (z >> 1) ^ ((z & 1) != 0 ? MatrixA : 0);
                _position = 0;
            }
            int y = _state[_position++];
            y ^= y >> 11;
            y ^= (y << 7) & MaskB;
            y ^= (y << 15) & MaskC;
            y ^= y >> 18;
            return y;
        }
    }
}

/// <summary>Leaf LAC archive (0x78-byte entries, optional LZSS).</summary>
public sealed class LeafLacArchiveFormat()
    : ClassicArchive("archive.leaf.lac", "Leaf LAC", "Leaf", ".lac")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 8 + 0x78 || !Magic(s, "LAC\0"u8)) return false;
        int count = Size(s.ReadUInt32LE(4), limits.MaxEntryCount);
        long indexEnd = checked(8L + (long)count * 0x78);
        if (count <= 0 || indexEnd > s.Length) return false;
        string first = Name(s.ReadBytesAt(8, 0x3E, 0x3E));
        long size = s.ReadUInt32LE(8 + 0x4C);
        long offset = s.ReadInt64LE(8 + 0x58);
        return first.Length > 0 && !first.Any(char.IsControl) &&
               offset >= indexEnd && size >= 0 && offset <= s.Length - size;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(4), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 8, (long)count * 0x78, c.Limits.MaxIndexBytes);
        for (int i = 0, p = 0; i < count; i++, p += 0x78)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            string entryName = Name(table.AsSpan(p, 0x3E));
            bool packed = table[p + 0x3E] != 0;
            long size = U32(table, p + 0x4C);
            long unpacked = U32(table, p + 0x50);
            long offset = BinaryPrimitives.ReadInt64LittleEndian(table.AsSpan(p + 0x58));
            if (string.IsNullOrWhiteSpace(entryName) || size <= 0) continue;
            Bounds(offset, size, s.Length);

            Func<OperationContext, byte[]>? decode = null;
            string? unavailable = null;
            if (packed)
            {
                if (unpacked <= 0 || unpacked > c.Limits.MaxExtractionBytes)
                {
                    unavailable = "Leaf LAC packed entry has an invalid unpacked size.";
                }
                else
                {
                    decode = ctx =>
                    {
                        if (unpacked > ctx.Limits.MaxExtractionBytes)
                            throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Leaf LAC entry exceeds extraction budget.");
                        return Wave2.Lzss(
                            Bytes(s, offset, size, ctx.Limits.MaxMemoryCacheBytes),
                            (int)unpacked,
                            fill: 0x20);
                    };
                }
            }
            else unpacked = size;

            yield return new(entryName, offset, size, unpacked, decode, UnavailableReason: unavailable);
        }
    }
}

/// <summary>Legacy Leaf LAC/Pak archive (XOR-0xFF names, 0x28-byte entries).</summary>
public sealed class LeafLacPakArchiveFormat()
    : ClassicArchive("archive.leaf.lac.pak", "Leaf LAC/Pak", "Leaf", ".pak")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 8 + 0x28 || !Magic(s, "LAC\0"u8)) return false;
        int count = Size(s.ReadUInt32LE(4), limits.MaxEntryCount);
        long indexEnd = checked(8L + (long)count * 0x28);
        if (count <= 0 || indexEnd > s.Length) return false;
        byte[] first = s.ReadBytesAt(8, 0x28, 0x28);
        string firstName = DecodeName(first.AsSpan(0, 0x1F));
        long size = U32(first, 0x20);
        long offset = U32(first, 0x24);
        return firstName.Length > 0 && !firstName.Any(char.IsControl) &&
               offset >= indexEnd && size > 0 && offset <= s.Length - size;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(4), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 8, (long)count * 0x28, c.Limits.MaxIndexBytes);
        for (int i = 0, p = 0; i < count; i++, p += 0x28)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            string entryName = DecodeName(table.AsSpan(p, 0x1F));
            bool packed = table[p + 0x1F] != 0;
            long size = U32(table, p + 0x20);
            long offset = U32(table, p + 0x24);
            if (string.IsNullOrWhiteSpace(entryName) || size <= 0) continue;
            Bounds(offset, size, s.Length);

            long unpacked = size;
            Func<OperationContext, byte[]>? decode = null;
            string? unavailable = null;
            if (packed)
            {
                if (size <= 4)
                {
                    unavailable = "Leaf LAC/Pak packed entry is truncated.";
                }
                else
                {
                    byte[] prefix = s.ReadBytesAt(offset, (int)Math.Min(size, 8));
                    long payloadOffset = offset;
                    long payloadSize = size;
                    long ahead = U32(prefix, 0);
                    if (ahead == payloadSize)
                    {
                        payloadOffset += 4;
                        payloadSize -= 4;
                        prefix = s.ReadBytesAt(payloadOffset, 4);
                    }
                    unpacked = U32(prefix, 0);
                    if (unpacked == 0) unpacked = 1;
                    payloadOffset += 4;
                    payloadSize -= 4;
                    if (unpacked > c.Limits.MaxExtractionBytes || payloadSize <= 0)
                    {
                        unavailable = "Leaf LAC/Pak packed entry has an invalid size.";
                    }
                    else
                    {
                        long decodedOffset = payloadOffset;
                        long decodedSize = payloadSize;
                        decode = ctx =>
                        {
                            if (unpacked > ctx.Limits.MaxExtractionBytes)
                                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Leaf LAC/Pak entry exceeds extraction budget.");
                            return Wave2.Lzss(
                                Bytes(s, decodedOffset, decodedSize, ctx.Limits.MaxMemoryCacheBytes),
                                (int)unpacked);
                        };
                    }
                }
            }

            yield return new(entryName, offset, size, unpacked, decode, UnavailableReason: unavailable);
        }
    }

    private static string DecodeName(ReadOnlySpan<byte> raw)
    {
        int length = raw.IndexOf((byte)0);
        if (length <= 0) return "";
        Span<byte> decoded = stackalloc byte[length];
        for (int i = 0; i < length; i++) decoded[i] = (byte)~raw[i];
        return Name(decoded);
    }
}
