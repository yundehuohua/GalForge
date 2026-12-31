// Format references: GARbro-Mod ArcFormats/Cmvs/ArcCPZ.cs, CpzHeader.cs, CmvsMD5.cs, HuffmanDecoder.cs (MIT, morkt).
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;

namespace GalForge.Engines.Classic;

public sealed class CmvsCpzArchiveFormat()
    : ClassicFormat("archive.cmvs.cpz", "CMVS CPZ", "CMVS", ".cpz"), IArchiveFormat
{
    private sealed record CpzHeader(
        int Version,
        int DirCount,
        int DirEntriesSize,
        int FileEntriesSize,
        uint[] CmvsMd5,
        uint MasterKey,
        bool IsEncrypted,
        uint EntryKey,
        int IndexKeySize,
        uint IndexOffset,
        uint IndexSize,
        byte[] IndexMd5,
        int EntryNameOffset)
    {
        public bool IsLongSize => Version > 6;
    }

    private sealed record CpzArchiveKey(uint IndexDirKey, uint IndexEntryKey, uint EntryDataKey1, uint EntryDataKey2)
    {
        public static readonly CpzArchiveKey Zero = new(0, 0, 0, 0);
    }

    private sealed record CpzScheme(
        string Name,
        int Version,
        uint[] Cpz5Secret,
        string Md5Variant,
        uint DecoderFactor,
        uint EntryInitKey,
        uint EntrySubKey,
        byte EntryTailKey,
        byte EntryKeyPos,
        uint IndexSeed,
        uint IndexAddend,
        uint IndexSubtrahend,
        uint[] DirKeyAddend);

    private sealed record CpzEntry(string Path, long Offset, long Size, uint Key);

    private static readonly Lazy<List<CpzScheme>> KnownSchemes = new(LoadEmbeddedSchemes);

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("CPZ"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 4 && s.Length > 0x40 && Magic(s, "CPZ"u8)
        && (s.ReadUInt8(3) switch { 0x35 or 0x36 => true, 0x37 => s.Length > 0x48, _ => false });

    protected override bool HasProtection(string name, IBinarySource source) => true;

    public async ValueTask<Result<IArchiveSession>> OpenAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid CPZ archive header.");

            var header = ParseHeader(source);
            Require(header.DirCount > 0 && header.DirEntriesSize > 0 && header.FileEntriesSize > 0,
                "Invalid CPZ header counts or table sizes.");
            Size(header.DirCount, context.Limits.MaxEntryCount);
            Require(header.Version < 7 || header.IndexKeySize >= 0, "Invalid CPZ7 index key size.");

            int fileTableSize = checked(header.DirEntriesSize + header.FileEntriesSize);
            long expectedIndexSize = header.Version < 7
                ? fileTableSize
                : checked((long)fileTableSize + header.IndexKeySize);
            Require(expectedIndexSize == header.IndexSize, "CPZ index size mismatch.");

            byte[] index = Bytes(source, header.IndexOffset, header.IndexSize, context.Limits.MaxIndexBytes);
            Require(MD5.HashData(index).AsSpan().SequenceEqual(header.IndexMd5), "CPZ index MD5 mismatch.");

            if (header.Version > 6 && header.IndexKeySize > 0x10)
            {
                byte[] innerMd5 = MD5.HashData(index.AsSpan(fileTableSize + 0x10, header.IndexKeySize - 0x10));
                Require(innerMd5.AsSpan().SequenceEqual(index.AsSpan(fileTableSize, 0x10)),
                    "CPZ7 index key MD5 mismatch.");
            }
            if (header.IndexKeySize > 24)
            {
                byte[] indexKey = UnpackIndexKey(index, fileTableSize, header.IndexKeySize, context.Limits.MaxIndexBytes);
                Require(indexKey.Length > 0, "Empty CPZ7 index key.");
                int mod = Math.Min(0x3FF, indexKey.Length);
                Require(indexKey.Length >= Math.Min(0x3FF, fileTableSize + 3), "Truncated CPZ7 index key.");
                for (int i = 0; i < fileTableSize; i++)
                    index[i] ^= indexKey[(i + 3) % mod];
            }

            CpzArchiveKey arcKey = await ResolveArchiveKeyAsync(virtualName, header, context).ConfigureAwait(false);
            IReadOnlyList<CpzScheme> candidates = ResolveSchemeCandidates(header.Version, Key(context, "cpz_scheme"));

            byte[] cleanTable = index.AsSpan(0, fileTableSize).ToArray();
            foreach (var scheme in candidates)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                byte[] working = cleanTable.ToArray();
                uint[] md5State = (uint[])header.CmvsMd5.Clone();
                var entries = TryReadIndex(source.Length, header, scheme, working, md5State, arcKey, context);
                if (entries is not null)
                {
                    var session = new Session(this, virtualName, source, header, scheme, md5State, arcKey, entries);
                    return Result<IArchiveSession>.Ok(session);
                }
            }

            throw ProtectedVariant(false,
                $"CPZ{header.Version}: 未找到匹配的解密方案（可通过 cpz_scheme 或 cpz_archive_key 指定）。",
                "cpz_scheme", "cpz_archive_key");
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

    private static CpzHeader ParseHeader(IBinarySource s)
    {
        int version = s.ReadUInt8(3) - '0';
        byte[] raw = Bytes(s, 0, version < 7 ? 0x40 : 0x48, 0x48);
        int dirCount, dirEntriesSize, fileEntriesSize;
        uint masterKey, entryKey;
        uint[] cmvsMd5;
        bool isEncrypted;
        if (version < 6)
        {
            dirCount = -0x1C5AC27 ^ I32(raw, 4);
            dirEntriesSize = 0x37F298E7 ^ I32(raw, 8);
            fileEntriesSize = 0x7A6F3A2C ^ I32(raw, 0x0C);
            masterKey = 0xAE7D39BFu ^ U32(raw, 0x30);
            isEncrypted = (0xFB73A955u ^ U32(raw, 0x34)) != 0;
            entryKey = 0;
            cmvsMd5 =
            [
                0x43DE7C19u ^ U32(raw, 0x20),
                0xCC65F415u ^ U32(raw, 0x24),
                0xD016A93Cu ^ U32(raw, 0x28),
                0x97A3BA9Au ^ U32(raw, 0x2C)
            ];
        }
        else
        {
            uint dirKeyRaw = 0x37ACF832u ^ U32(raw, 0x38);
            dirCount = -0x1C5AC26 ^ I32(raw, 4);
            dirEntriesSize = 0x37F298E8 ^ I32(raw, 8);
            fileEntriesSize = 0x7A6F3A2D ^ I32(raw, 0x0C);
            masterKey = 0xAE7D39B7u ^ U32(raw, 0x30);
            isEncrypted = (0xFB73A956u ^ U32(raw, 0x34)) != 0;
            entryKey = unchecked(0x7DA8F173u * BitOperations.RotateRight(dirKeyRaw, 5) + 0x13712765u);
            cmvsMd5 =
            [
                0x43DE7C1Au ^ U32(raw, 0x20),
                0xCC65F416u ^ U32(raw, 0x24),
                0xD016A93Du ^ U32(raw, 0x28),
                0x97A3BA9Bu ^ U32(raw, 0x2C)
            ];
        }
        byte[] indexMd5 = raw.AsSpan(0x10, 0x10).ToArray();

        if (version < 7)
        {
            uint expectedChecksum = HeaderChecksum(raw, 0x3C, 0x923A564Cu);
            Require(U32(raw, 0x3C) == expectedChecksum, $"CPZ{version} header checksum mismatch.");
            uint indexSize = unchecked((uint)(dirEntriesSize + fileEntriesSize));
            return new(version, dirCount, dirEntriesSize, fileEntriesSize, cmvsMd5, masterKey, isEncrypted,
                entryKey, 0, 0x40u, indexSize, indexMd5, 0x18);
        }
        else
        {
            int rawIndexKeySize = I32(raw, 0x40);
            int indexKeySize = 0x65EF99F3 ^ rawIndexKeySize;
            uint initChecksum = unchecked((uint)rawIndexKeySize - 0x6DC5A9B4u);
            uint expectedChecksum = HeaderChecksum(raw, 0x40, initChecksum);
            Require(U32(raw, 0x44) == expectedChecksum, "CPZ7 header checksum mismatch.");
            uint indexSize = unchecked((uint)(dirEntriesSize + fileEntriesSize + indexKeySize));
            return new(version, dirCount, dirEntriesSize, fileEntriesSize, cmvsMd5, masterKey, isEncrypted,
                entryKey, indexKeySize, 0x48u, indexSize, indexMd5, 0x1C);
        }
    }

    private static uint HeaderChecksum(byte[] data, int length, uint crc)
    {
        int i = 0;
        for (; i + 4 <= length; i += 4)
            crc = unchecked(crc + U32(data, i));
        for (; i < length; i++)
            crc = unchecked(crc + data[i]);
        return crc;
    }

    private async ValueTask<CpzArchiveKey> ResolveArchiveKeyAsync(
        string virtualName,
        CpzHeader header,
        OperationContext context)
    {
        if (header.Version <= 6) return CpzArchiveKey.Zero;

        string? overrideText = Key(context, "cpz_archive_key");
        if (!string.IsNullOrWhiteSpace(overrideText))
        {
            var parsed = ParseArchiveKeyOverride(overrideText);
            if (parsed is not null) return parsed;
        }

        if (context.CompanionResolver is null)
            return CpzArchiveKey.Zero;

        var open = await context.CompanionResolver.TryOpenCompanionAsync("start.ps3", context).ConfigureAwait(false);
        if (!open.IsSuccess) return CpzArchiveKey.Zero;

        using var startSource = open.Value;
        long limit = Math.Min(context.Limits.MaxMemoryCacheBytes, 32 * 1024 * 1024);
        if (startSource.Length < 0x30 || startSource.Length > limit || !Magic(startSource, "PS2A"u8))
            return CpzArchiveKey.Zero;

        try
        {
            byte[] packed = Bytes(startSource, 0, startSource.Length, limit);
            byte[] script = UnpackPs2(packed, limit);
            return ExtractArchiveKeyFromStartPs3(script, virtualName);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
        {
            return CpzArchiveKey.Zero;
        }
    }

    private static CpzArchiveKey? ParseArchiveKeyOverride(string text)
    {
        string trimmed = text.Trim();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var root = doc.RootElement;
                return new(
                    root.GetProperty("IndexDirKey").GetUInt32(),
                    root.GetProperty("IndexEntryKey").GetUInt32(),
                    root.GetProperty("EntryDataKey1").GetUInt32(),
                    root.GetProperty("EntryDataKey2").GetUInt32());
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                return null;
            }
        }

        string[] parts = trimmed.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 4) return null;
        uint[] words = new uint[4];
        for (int i = 0; i < 4; i++)
        {
            string p = parts[i];
            bool ok = p.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? uint.TryParse(p.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out words[i])
                : uint.TryParse(p, NumberStyles.Integer, CultureInfo.InvariantCulture, out words[i]);
            if (!ok) return null;
        }
        return new(words[0], words[1], words[2], words[3]);
    }

    private static CpzArchiveKey ExtractArchiveKeyFromStartPs3(byte[] data, string archiveVirtualName)
    {
        if (data.Length < 0x30) return CpzArchiveKey.Zero;
        int tableCount = I32(data, 0x10);
        if (tableCount < 0) return CpzArchiveKey.Zero;
        long stringsOffsetL = 0x30L + tableCount * 4L + I32(data, 0x14);
        int stringsSize = I32(data, 0x1C);
        if (stringsOffsetL < 0x30 || stringsSize <= 0 || stringsOffsetL + stringsSize > data.Length)
            return CpzArchiveKey.Zero;

        int stringsOffset = (int)stringsOffsetL;
        int stringsEnd = stringsOffset + stringsSize;
        string targetName = Path.GetFileName(archiveVirtualName);
        int arcId = -1;
        int pos = stringsOffset;
        while (pos < stringsEnd)
        {
            int end = Array.IndexOf(data, (byte)0, pos, stringsEnd - pos);
            if (end < 0) end = stringsEnd;
            if (end > pos)
            {
                string raw;
                try { raw = Sjis.GetString(data, pos, end - pos); }
                catch (DecoderFallbackException) { raw = ""; }
                string fileName = Path.GetFileName(raw.Replace('\\', '/'));
                if (string.Equals(fileName, targetName, StringComparison.OrdinalIgnoreCase))
                {
                    arcId = pos - stringsOffset;
                    break;
                }
            }
            pos = end + 1;
        }
        if (arcId < 0) return CpzArchiveKey.Zero;

        Span<byte> idBytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(idBytes, arcId);
        int scanStart = Math.Max(0x30 + tableCount * 4, 0x33);
        for (int p = scanStart; p + 4 <= stringsOffset; p++)
        {
            if (data.AsSpan(p, 4).SequenceEqual(idBytes) &&
                data[p - 0x33] == 2 && data[p - 0x32] == 0 && data[p - 0x31] == 1)
            {
                return new(
                    U32(data, p - 0x0C),
                    U32(data, p - 0x18),
                    U32(data, p - 0x24),
                    U32(data, p - 0x30));
            }
        }
        return CpzArchiveKey.Zero;
    }

    private static IReadOnlyList<CpzScheme> ResolveSchemeCandidates(int version, string? schemeOverride)
    {
        if (!string.IsNullOrWhiteSpace(schemeOverride))
        {
            string trimmed = schemeOverride.Trim();
            if (trimmed.StartsWith('{'))
            {
                try
                {
                    using var doc = JsonDocument.Parse(trimmed);
                    var custom = ParseScheme("caller-override", doc.RootElement);
                    return custom is null ? [] : [custom];
                }
                catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
                {
                    return [];
                }
            }
            return KnownSchemes.Value
                .Where(s => s.Version == version && string.Equals(s.Name, trimmed, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        return KnownSchemes.Value.Where(s => s.Version == version).ToList();
    }

    private static List<CpzEntry>? TryReadIndex(
        long fileLength,
        CpzHeader header,
        CpzScheme scheme,
        byte[] index,
        uint[] md5,
        CpzArchiveKey arcKey,
        OperationContext context)
    {
        ComputeCmvsMd5(scheme.Md5Variant, md5);
        DecryptIndexStage1(index, header.MasterKey ^ 0x3795B39Au, scheme);

        byte[] dirTable = BuildDecodeTable(scheme, header.MasterKey, md5[1]);
        DecodeWithTable(dirTable, index, 0, header.DirEntriesSize, 0x3A);

        uint[] key =
        [
            md5[0] ^ unchecked(header.MasterKey + 0x76A3BF29u),
            md5[1] ^ header.MasterKey,
            md5[2] ^ unchecked(header.MasterKey + 0x10000000u),
            md5[3] ^ header.MasterKey
        ];
        DecryptIndexDirectory(index, header.DirEntriesSize, key, arcKey.IndexDirKey);

        byte[] entryTable = BuildDecodeTable(scheme, header.MasterKey, md5[2]);
        long baseOffset = checked((long)header.IndexOffset + header.IndexSize);
        int dirOffset = 0;
        var result = new List<CpzEntry>();

        for (int i = 0; i < header.DirCount; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (dirOffset < 0 || dirOffset + 16 > header.DirEntriesSize) return null;
            int dirSize = I32(index, dirOffset);
            if (dirSize <= 0x10 || dirSize > header.DirEntriesSize - dirOffset) return null;
            int fileCount = I32(index, dirOffset + 4);
            if (fileCount < 0 || fileCount >= 0x10000) return null;
            int entriesOffset = I32(index, dirOffset + 8);
            uint dirKey = U32(index, dirOffset + 0x0C);

            string? dirName = TryReadSjisCString(index.AsSpan(dirOffset + 0x10, dirSize - 0x10));
            if (string.IsNullOrEmpty(dirName) || dirName.Any(char.IsControl)) return null;

            int nextEntriesOffset;
            if (i + 1 == header.DirCount)
            {
                nextEntriesOffset = header.FileEntriesSize;
            }
            else
            {
                if (dirOffset + dirSize + 12 > header.DirEntriesSize) return null;
                nextEntriesOffset = I32(index, dirOffset + dirSize + 8);
            }

            int curEntriesSize = nextEntriesOffset - entriesOffset;
            if (entriesOffset < 0 || curEntriesSize <= 0 || entriesOffset > header.FileEntriesSize - curEntriesSize)
                return null;

            int curOffset = header.DirEntriesSize + entriesOffset;
            int curEnd = curOffset + curEntriesSize;
            DecodeWithTable(entryTable, index, curOffset, curEntriesSize, 0x7E);

            for (int j = 0; j < 4; j++)
                key[j] = md5[j] ^ unchecked(dirKey + scheme.DirKeyAddend[j]);

            DecryptIndexEntry(index, curOffset, curEntriesSize, key, scheme.IndexSeed, arcKey.IndexEntryKey);
            bool isRoot = dirName == "root";

            for (int j = 0; j < fileCount; j++)
            {
                if (curOffset + 4 > curEnd) return null;
                int entrySize = I32(index, curOffset);
                if (entrySize <= header.EntryNameOffset || entrySize > curEnd - curOffset) return null;
                if (curOffset + (header.IsLongSize ? 0x1C : 0x18) > curEnd) return null;

                ReadOnlySpan<byte> nameSpan = index.AsSpan(curOffset + header.EntryNameOffset, entrySize - header.EntryNameOffset);
                string? fileName = TryReadSjisCString(nameSpan, requireNullTerminator: true);
                if (string.IsNullOrEmpty(fileName) || fileName.Any(char.IsControl)) return null;

                string fullPath = isRoot ? fileName : $"{dirName}/{fileName}";
                long rawRelOffset = BinaryPrimitives.ReadInt64LittleEndian(index.AsSpan(curOffset + 4, 8));
                if (rawRelOffset < 0 || rawRelOffset > fileLength - baseOffset) return null;
                long absOffset = baseOffset + rawRelOffset;
                long dataSize = U32(index, curOffset + 0x0C);
                if (dataSize > fileLength - absOffset) return null;

                int keyOffset = curOffset + (header.IsLongSize ? 0x14 : 0x10);
                uint entryKey = unchecked(U32(index, keyOffset + 4) + dirKey);

                if (result.Count >= context.Limits.MaxEntryCount)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "CPZ entry count exceeds limit.");
                result.Add(new(fullPath, absOffset, dataSize, entryKey));
                curOffset += entrySize;
            }
            dirOffset += dirSize;
        }
        return result.Count > 0 ? result : null;
    }

    private static string? TryReadSjisCString(ReadOnlySpan<byte> span, bool requireNullTerminator = false)
    {
        int zero = span.IndexOf((byte)0);
        if (requireNullTerminator && zero < 0) return null;
        ReadOnlySpan<byte> text = zero < 0 ? span : span[..zero];
        if (text.Length == 0) return null;
        try { return Sjis.GetString(text); }
        catch (DecoderFallbackException) { return null; }
    }

    private static byte[] UnpackIndexKey(byte[] data, int offset, int length, long maxBytes)
    {
        int keyOffset = offset + 20;
        int packedOffset = offset + 24;
        int packedLength = length - 24;
        for (int i = 0; i < packedLength; i++)
            data[packedOffset + i] ^= data[keyOffset + (i & 3)];

        int unpackedLength = Size(I32(data, offset + 16), maxBytes);
        var output = new byte[unpackedLength];
        int src = packedOffset, srcEnd = packedOffset + packedLength;
        int bits = 0, bitCount = 0;
        var lhs = new ushort[512];
        var rhs = new ushort[512];
        ushort token = 256;

        int GetBits(int count)
        {
            int value = 0;
            while (count-- > 0)
            {
                if (bitCount == 0)
                {
                    Bounds(src, 4, srcEnd);
                    bits = I32(data, src);
                    src += 4;
                    bitCount = 32;
                }
                value = (value << 1) | (bits & 1);
                bits = (int)((uint)bits >> 1);
                bitCount--;
            }
            return value;
        }

        ushort CreateTree()
        {
            if (GetBits(1) != 0)
            {
                Require(token < 511, "Invalid CPZ7 Huffman tree.");
                ushort v = token++;
                lhs[v] = CreateTree();
                rhs[v] = CreateTree();
                return v;
            }
            return (ushort)GetBits(8);
        }

        ushort root = CreateTree();
        for (int dst = 0; dst < unpackedLength; dst++)
        {
            ushort sym = root;
            while (sym >= 0x100)
                sym = GetBits(1) != 0 ? rhs[sym] : lhs[sym];
            output[dst] = (byte)sym;
        }
        return output;
    }

    private static void DecryptIndexStage1(byte[] data, uint key, CpzScheme scheme)
    {
        int secretLen = Math.Min(24, scheme.Cpz5Secret.Length);
        Span<uint> secretKey = stackalloc uint[24];
        for (int i = 0; i < secretLen; i++)
            secretKey[i] = unchecked(scheme.Cpz5Secret[i] - key);

        int shift = (int)(((key >> 24) ^ (key >> 16) ^ (key >> 8) ^ key ^ 0xB) & 0xF) + 7;
        int si = 5;
        int p = 0;
        for (; p + 4 <= data.Length; p += 4)
        {
            uint v = U32(data, p);
            v = unchecked(BitOperations.RotateRight(unchecked((secretKey[si] ^ v) + scheme.IndexAddend), shift) + 0x01010101u);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(p, 4), v);
            si = (si + 1) % 24;
        }
        for (int n = data.Length - p; n > 0; n--, p++)
        {
            data[p] = unchecked((byte)((data[p] ^ (secretKey[si] >> (n * 4))) - scheme.IndexSubtrahend));
            si = (si + 1) % 24;
        }
    }

    private static void DecryptIndexDirectory(byte[] data, int length, uint[] key, uint arcKey)
    {
        uint seed = 0x76548AEFu;
        int word = 0, p = 0;
        for (; p + 4 <= length; p += 4, word++)
        {
            uint v = U32(data, p);
            v = unchecked(BitOperations.RotateLeft(unchecked((v ^ key[word & 3]) - 0x4A91C262u), 3) - seed);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(p, 4), v);
            seed = unchecked(seed + (0x10FB562Au ^ arcKey));
        }
        for (; p < length; p++, word++)
            data[p] = unchecked((byte)((data[p] ^ (key[word & 3] >> 6)) + 0x37));
    }

    private static void DecryptIndexEntry(byte[] data, int offset, int length, uint[] key, uint seed, uint arcKey)
    {
        int word = 0, p = offset, end = offset + length;
        for (; p + 4 <= end; p += 4, word++)
        {
            uint v = U32(data, p);
            v = unchecked(BitOperations.RotateLeft(unchecked((v ^ key[word & 3]) - seed), 2) + 0x37A19E8Bu);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(p, 4), v);
            seed = unchecked(seed - (0x139FA9Bu ^ arcKey));
        }
        for (; p < end; p++, word++)
            data[p] = unchecked((byte)((data[p] ^ (key[word & 3] >> 4)) + 5));
    }

    private static byte[] BuildDecodeTable(CpzScheme scheme, uint key, uint summand)
    {
        var table = new byte[256];
        for (int i = 0; i < 256; i++) table[i] = (byte)i;
        for (int i = 0; i < 256; i++)
        {
            uint i0 = (key >> 16) & 0xFF;
            uint i1 = key & 0xFF;
            (table[i0], table[i1]) = (table[i1], table[i0]);

            i0 = (key >> 8) & 0xFF;
            i1 = key >> 24;
            (table[i0], table[i1]) = (table[i1], table[i0]);

            key = unchecked(summand + scheme.DecoderFactor * BitOperations.RotateRight(key, 2));
        }
        return table;
    }

    private static void DecodeWithTable(byte[] table, byte[] data, int offset, int length, byte key)
    {
        for (int i = 0; i < length; i++)
            data[offset + i] = table[key ^ data[offset + i]];
    }

    private static void DecryptEntryPayload(byte[] data, CpzScheme scheme, byte[] decodeTable, uint[] md5, uint seed)
    {
        int secretWords = Math.Min(scheme.Cpz5Secret.Length, 16);
        byte[] keyBytes = new byte[secretWords * 4];
        for (int i = 0; i < secretWords; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(keyBytes.AsSpan(i * 4, 4), scheme.Cpz5Secret[i]);
        byte kshift = (byte)(md5[1] >> 2);
        for (int i = 0; i < keyBytes.Length; i++)
            keyBytes[i] = (byte)(kshift ^ decodeTable[keyBytes[i]]);

        uint[] secretKey = new uint[16];
        for (int i = 0; i < secretWords; i++)
            secretKey[i] = U32(keyBytes, i * 4) ^ seed;
        for (int i = secretWords; i < 16; i++)
            secretKey[i] = seed;

        uint key = scheme.EntryInitKey;
        int k = scheme.EntryKeyPos & 0xF;
        int p = 0;
        for (; p + 4 <= data.Length; p += 4)
        {
            uint v = U32(data, p);
            v = md5[key & 3] ^ unchecked((v ^ secretKey[(key >> 6) & 0xF] ^ (secretKey[k] >> 1)) - seed);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(p, 4), v);
            k = (k + 1) & 0xF;
            key = unchecked(key + seed + v);
        }
        for (; p < data.Length; p++)
            data[p] = decodeTable[data[p] ^ scheme.EntryTailKey];
    }

    internal static byte[] UnpackPss0Lzss(byte[] data, long maxBytes)
    {
        Require(data.Length >= 0x30, "Truncated PSS0 block.");
        int unpackedSize = Size(I32(data, 0x28), maxBytes - 0x30);
        byte[] output = new byte[checked(0x30 + unpackedSize)];
        data.AsSpan(0, 0x30).CopyTo(output);
        byte[] frame = new byte[0x800];
        int framePos = 0x7DF, src = 0x30, dst = 0x30, ctl = 1;
        while (dst < output.Length && src < data.Length)
        {
            if (ctl == 1) ctl = data[src++] | 0x100;
            if ((ctl & 1) != 0)
            {
                if (src >= data.Length) break;
                byte b = data[src++];
                output[dst++] = b;
                frame[framePos] = b;
                framePos = (framePos + 1) & 0x7FF;
            }
            else
            {
                if (src + 2 > data.Length) break;
                int lo = data[src++];
                int hi = data[src++];
                int off = lo | ((hi & 0xE0) << 3);
                int count = (hi & 0x1F) + 2;
                for (int i = 0; i < count && dst < output.Length; i++)
                {
                    byte b = frame[(off + i) & 0x7FF];
                    output[dst++] = b;
                    frame[framePos] = b;
                    framePos = (framePos + 1) & 0x7FF;
                }
            }
            ctl >>= 1;
        }
        Require(dst == output.Length, "Truncated PSS0 stream.");
        return output;
    }

    internal static byte[] UnpackPs2(byte[] data, long maxBytes)
    {
        Require(data.Length >= 0x30, "Truncated PS2A block.");
        uint key = U32(data, 12);
        int shift = (int)((key >> 20) % 5) + 1;
        byte xkey = unchecked((byte)((key >> 24) + (key >> 3)));
        for (int i = 0x30; i < data.Length; i++)
            data[i] = Wave2.RotR8((byte)(xkey ^ unchecked((byte)(data[i] - 0x7C))), shift);

        int unpackedSize = Size(I32(data, 0x28), maxBytes - 0x30);
        byte[] output = new byte[checked(0x30 + unpackedSize)];
        data.AsSpan(0, 0x30).CopyTo(output);
        byte[] frame = new byte[0x800];
        int framePos = 0x7DF, src = 0x30, dst = 0x30, ctl = 1;
        while (dst < output.Length && src < data.Length)
        {
            if (ctl == 1) ctl = data[src++] | 0x100;
            if ((ctl & 1) != 0)
            {
                if (src >= data.Length) break;
                byte b = data[src++];
                output[dst++] = b;
                frame[framePos] = b;
                framePos = (framePos + 1) & 0x7FF;
            }
            else
            {
                if (src + 2 > data.Length) break;
                int lo = data[src++];
                int hi = data[src++];
                int off = lo | ((hi & 0xE0) << 3);
                int count = (hi & 0x1F) + 2;
                for (int i = 0; i < count && dst < output.Length; i++)
                {
                    byte b = frame[(off + i) & 0x7FF];
                    output[dst++] = b;
                    frame[framePos] = b;
                    framePos = (framePos + 1) & 0x7FF;
                }
            }
            ctl >>= 1;
        }
        Require(dst == output.Length, "Truncated PS2A stream.");
        return output;
    }

    internal static void DecryptPb3(byte[] data)
    {
        byte key1 = data[^3];
        byte key2 = data[^2];
        int src = data.Length - 0x2F;
        for (int i = 8; i < 0x34; i += 2)
        {
            data[i] = unchecked((byte)((data[i] ^ key1) - data[src++]));
            data[i + 1] = unchecked((byte)((data[i + 1] ^ key2) - data[src++]));
        }
    }

    private static readonly byte[,] Md5Shifts =
    {
        { 7, 12, 17, 22 }, { 5, 9, 14, 20 }, { 4, 11, 16, 23 }, { 6, 10, 15, 21 }
    };

    private static readonly uint[] Md5Sine =
    [
        0xD76AA478u, 0xE8C7B756u, 0x242070DBu, 0xC1BDCEEEu, 0xF57C0FAFu, 0x4787C62Au, 0xA8304613u, 0xFD469501u,
        0x698098D8u, 0x8B44F7AFu, 0xFFFF5BB1u, 0x895CD7BEu, 0x6B901122u, 0xFD987193u, 0xA679438Eu, 0x49B40821u,
        0xF61E2562u, 0xC040B340u, 0x265E5A51u, 0xE9B6C7AAu, 0xD62F105Du, 0x02441453u, 0xD8A1E681u, 0xE7D3FBC8u,
        0x21E1CDE6u, 0xC33707D6u, 0xF4D50D87u, 0x455A14EDu, 0xA9E3E905u, 0xFCEFA3F8u, 0x676F02D9u, 0x8D2A4C8Au,
        0xFFFA3942u, 0x8771F681u, 0x6D9D6122u, 0xFDE5380Cu, 0xA4BEEA44u, 0x4BDECFA9u, 0xF6BB4B60u, 0xBEBFBC70u,
        0x289B7EC6u, 0xEAA127FAu, 0xD4EF3085u, 0x04881D05u, 0xD9D4D039u, 0xE6DB99E5u, 0x1FA27CF8u, 0xC4AC5665u,
        0xF4292244u, 0x432AFF97u, 0xAB9423A7u, 0xFC93A039u, 0x655B59C3u, 0x8F0CCC92u, 0xFFEFF47Du, 0x85845DD1u,
        0x6FA87E4Fu, 0xFE2CE6E0u, 0xA3014314u, 0x4E0811A1u, 0xF7537E82u, 0xBD3AF235u, 0x2AD7D2BBu, 0xEB86D391u
    ];

    private static void ComputeCmvsMd5(string variant, uint[] data)
    {
        uint s0, s1, s2, s3;
        switch (variant)
        {
            case "A":
            case "Chrono":
                (s0, s1, s2, s3) = (0xC74A2B01u, 0xE7C8AB8Fu, 0xD8BEDC4Eu, 0x7302A4C5u);
                break;
            case "B":
                (s0, s1, s2, s3) = (0x53FE9B2Cu, 0xF2C93EA8u, 0xEE81BA59u, 0xA2C8973Eu);
                break;
            case "Memoria":
                (s0, s1, s2, s3) = (0xA79463F9u, 0xB6E755C5u, 0xC696AF21u, 0x6983E978u);
                break;
            case "Natsu":
                (s0, s1, s2, s3) = (0x63FE9A7Cu, 0xC2B93E98u, 0xEF91BA5Cu, 0x72C9A82Eu);
                break;
            case "Aoi":
                (s0, s1, s2, s3) = (0xC74A2B02u, 0xE7C8AB8Fu, 0x38BEBC4Eu, 0x7531A4C3u);
                break;
            case "Mirai":
                (s0, s1, s2, s3) = (0x64FE9A8Cu, 0xC2F93EA8u, 0xEF81BA5Du, 0x92C8A72Fu);
                break;
            default:
                throw new InvalidDataException($"Unknown CMVS MD5 variant: {variant}");
        }

        Span<uint> buf = stackalloc uint[16];
        buf[0] = data[0];
        buf[1] = data[1];
        buf[2] = data[2];
        buf[3] = data[3];
        buf[4] = 0x80u;
        buf[14] = 0x80u;

        uint a = s0, b = s1, c = s2, d = s3;
        for (int i = 0; i < 64; i++)
        {
            uint f;
            int g;
            if (i < 16) { f = d ^ (b & (c ^ d)); g = i; }
            else if (i < 32) { f = c ^ (d & (b ^ c)); g = (5 * i + 1) & 0xF; }
            else if (i < 48) { f = b ^ c ^ d; g = (3 * i + 5) & 0xF; }
            else { f = c ^ (b | ~d); g = (7 * i) & 0xF; }
            uint t = d;
            d = c;
            c = b;
            b = unchecked(b + BitOperations.RotateLeft(unchecked(a + f + buf[g] + Md5Sine[i]), Md5Shifts[i >> 4, i & 3]));
            a = t;
        }
        s0 = unchecked(s0 + a);
        s1 = unchecked(s1 + b);
        s2 = unchecked(s2 + c);
        s3 = unchecked(s3 + d);

        switch (variant)
        {
            case "A":
                data[0] = s3; data[1] = s1; data[2] = s2; data[3] = s0;
                break;
            case "Chrono":
                data[0] = s2 ^ 0x45A76C2Fu;
                data[1] = unchecked(s1 - 0x5BA17FCBu);
                data[2] = s0 ^ 0x79ABE8ADu;
                data[3] = unchecked(s3 - 0x1C08561Bu);
                break;
            case "B":
                data[0] = s1 ^ 0x49875325u;
                data[1] = unchecked(s2 + 0x54F46D7Du);
                data[2] = s3 ^ 0xAD7948B7u;
                data[3] = unchecked(s0 + 0x1D0638ADu);
                break;
            case "Memoria":
                data[0] = s1; data[1] = s2; data[2] = s3; data[3] = s0;
                break;
            case "Natsu":
                data[0] = unchecked(s1 + 0x45876329u);
                data[1] = s2 ^ 0x54F36D6Cu;
                data[2] = unchecked(s3 + 0x4387A749u);
                data[3] = s0 ^ 0xE3F9A742u;
                break;
            case "Aoi":
                data[0] = s2 ^ 0x53A76D2Eu;
                data[1] = unchecked(s1 + 0x5BB17FDAu);
                data[2] = unchecked(s0 + 0x6853E14Du);
                data[3] = s3 ^ 0xF5C6A9A3u;
                break;
            case "Mirai":
                data[0] = s1 ^ 0x49876325u;
                data[1] = unchecked(s2 + 0x54F46D7Cu);
                data[2] = s3 ^ 0xAC7958B7u;
                data[3] = unchecked(s0 + 0x1C0638BDu);
                break;
        }
    }

    private static List<CpzScheme> LoadEmbeddedSchemes()
    {
        using var doc = Wave2.TryLoadEmbeddedJson("GalForge.Wave2Schemes.json");
        if (doc is null || !doc.RootElement.TryGetProperty("CPZ", out var cpz)
            || !cpz.TryGetProperty("KnownSchemes", out var known) || known.ValueKind != JsonValueKind.Object)
            return [];

        var list = new List<CpzScheme>();
        foreach (var prop in known.EnumerateObject())
        {
            var scheme = ParseScheme(prop.Name, prop.Value);
            if (scheme is not null) list.Add(scheme);
        }
        return list;
    }

    private static CpzScheme? ParseScheme(string name, JsonElement el)
    {
        int version = el.GetProperty("Version").GetInt32();
        string md5Variant = el.GetProperty("Md5Variant").GetString() ?? "";
        uint[] secret = el.GetProperty("Cpz5Secret").EnumerateArray().Select(x => x.GetUInt32()).ToArray();
        uint[] dirAddend = el.GetProperty("DirKeyAddend").EnumerateArray().Select(x => x.GetUInt32()).ToArray();
        if (secret.Length == 0 || dirAddend.Length != 4) return null;

        return new(
            name,
            version,
            secret,
            md5Variant,
            el.GetProperty("DecoderFactor").GetUInt32(),
            el.GetProperty("EntryInitKey").GetUInt32(),
            el.TryGetProperty("EntrySubKey", out var esk) ? esk.GetUInt32() : 0x5C29E87Bu,
            el.GetProperty("EntryTailKey").GetByte(),
            el.TryGetProperty("EntryKeyPos", out var ekp) ? ekp.GetByte() : (byte)9,
            el.TryGetProperty("IndexSeed", out var isd) ? isd.GetUInt32() : 0x2A65CB4Eu,
            el.TryGetProperty("IndexAddend", out var iad) ? iad.GetUInt32() : 0x784C5962u,
            el.TryGetProperty("IndexSubtrahend", out var isb) ? isb.GetUInt32() : 0x79u,
            dirAddend);
    }

    private sealed class Session(
        CmvsCpzArchiveFormat format,
        string sourceName,
        IBinarySource source,
        CpzHeader header,
        CpzScheme scheme,
        uint[] md5State,
        CpzArchiveKey arcKey,
        List<CpzEntry> entries) : IArchiveSession
    {
        private int _disposed;
        public string FormatId => format.FormatId;
        public string EngineFamily => format.EngineFamily;
        public string SourceName => sourceName;
        public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>
        {
            ["cpz.version"] = header.Version.ToString(CultureInfo.InvariantCulture),
            ["cpz.scheme"] = scheme.Name
        };

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            await Task.CompletedTask;
            for (int i = 0; i < entries.Count; i++)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                context.CancellationToken.ThrowIfCancellationRequested();
                var e = entries[i];
                yield return new(new(i), e.Path, e.Path.Replace('\\', '/'), e.Size, e.Size,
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
                var entry = entries[(int)entryId.Value];
                if (entry.Size > context.Limits.MaxExtractionBytes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Entry exceeds extraction budget.");

                long memBudget = context.Limits.MaxMemoryCacheBytes;
                byte[] data = Bytes(source, entry.Offset, entry.Size, memBudget);
                if (header.IsEncrypted)
                {
                    byte[] table = BuildDecodeTable(scheme, md5State[3], header.MasterKey);
                    uint key = unchecked((header.MasterKey ^ entry.Key) + (uint)header.DirCount);
                    key ^= arcKey.EntryDataKey2;
                    key = unchecked(key - scheme.EntrySubKey);
                    key ^= unchecked(header.EntryKey + arcKey.EntryDataKey1);
                    DecryptEntryPayload(data, scheme, table, md5State, key);
                }

                if (data.Length > 0x30 && data.AsSpan(0, 4).SequenceEqual("PS2A"u8))
                {
                    long ps2Limit = Math.Min(context.Limits.MaxExtractionBytes, memBudget);
                    data = UnpackPs2(data, ps2Limit);
                }
                else if (data.Length > 0x40 && data.AsSpan(0, 4).SequenceEqual("PB3B"u8))
                {
                    DecryptPb3(data);
                }

                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(data)));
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

        public ValueTask DisposeAsync() => Interlocked.Exchange(ref _disposed, 1) == 0
            ? source.DisposeAsync() : ValueTask.CompletedTask;
    }
}
