// Format references: GARbro-Mod ArcFormats/ShiinaRio/ArcWARC.cs and WarcEncryption.cs (MIT, morkt).
// Standard quasistatic range coding per M. Schindler's public algorithm (1997-2000).
using System.IO.Compression;
using System.Numerics;

namespace GalForge.Engines.Classic;

public sealed class ShiinaRioWarcArchiveFormat() : ClassicArchive(
    "archive.shiinario.warc", "ShiinaRio WARC", "ShiinaRio", ".war", ".warc")
{
    private const uint HeaderOffsetMask = 0xF182AD82u;
    private const uint PackedSigMask = 0x0082AD82u;
    private const uint SigYh1 = 0x314859u; // 'YH1'
    private const uint SigYpk = 0x4B5059u; // 'YPK'
    private const uint SigYlz = 0x5A4C59u; // 'YLZ'

    private sealed record WarcIndexEntry(string Name, long Offset, long Size, long UnpackedSize, uint Flags);

    private static readonly Lazy<WarcSchemeDatabase> Database = new(WarcSchemeDatabase.LoadEmbedded);

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("WARC 1."u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 8 && s.Length > 12 && Magic(s, "WARC 1."u8)
        && s.ReadUInt8(7) is >= 0x34 and <= 0x37;

    protected override bool HasProtection(string name, IBinarySource source) => true;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int warcVersion = 100 + (s.ReadUInt8(7) - '0') * 10;
        uint indexOffset = HeaderOffsetMask ^ s.ReadUInt32LE(8);
        Require(indexOffset >= 12 && indexOffset < s.Length, "Invalid WARC index offset.");

        long available = s.Length - indexOffset;
        Require(available >= 8, "Truncated WARC index.");

        var db = Database.Value;
        string? schemeOverride = Key(c, "warc_scheme");
        string? keyOverride = Key(c, "warc_key");

        IReadOnlyList<WarcScheme> candidates = ResolveCandidates(db, schemeOverride, keyOverride);
        if (candidates.Count == 0)
        {
            throw ProtectedVariant(false,
                $"WARC 1.{(char)s.ReadUInt8(7)}: 未找到匹配的解密方案（可通过 warc_scheme 或 warc_key 指定）。",
                "warc_scheme", "warc_key");
        }

        var matched = new List<(WarcScheme Scheme, List<WarcIndexEntry> Entries)>();
        var rawCache = new Dictionary<uint, byte[]>();
        var failedIndexKeys = new HashSet<(uint MaxLen, int NameSize, byte[] CryptKey)>(IndexKeyComparer.Instance);

        foreach (var scheme in candidates)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            uint maxIndexLen = WarcDecoder.GetMaxIndexLength(warcVersion, scheme.Version, scheme.EntryNameSize);
            if (failedIndexKeys.Contains((maxIndexLen, scheme.EntryNameSize, scheme.CryptKey)))
                continue;

            int readLen = Size(Math.Min(maxIndexLen, available), c.Limits.MaxIndexBytes);
            if (!rawCache.TryGetValue(maxIndexLen, out byte[]? rawIndex))
            {
                rawIndex = Bytes(s, indexOffset, readLen, c.Limits.MaxIndexBytes);
                rawCache[maxIndexLen] = rawIndex;
            }

            var entries = TryReadIndex(warcVersion, scheme, indexOffset, rawIndex, maxIndexLen, s.Length, c);
            if (entries is null)
            {
                failedIndexKeys.Add((maxIndexLen, scheme.EntryNameSize, scheme.CryptKey));
                continue;
            }

            matched.Add((scheme, entries));
            if (schemeOverride is not null || keyOverride is not null)
                break;
        }

        if (matched.Count == 0)
        {
            throw ProtectedVariant(false,
                $"WARC 1.{(char)s.ReadUInt8(7)}: 内置方案无法解密索引，请提供正确的 warc_scheme 或 warc_key。",
                "warc_scheme", "warc_key");
        }

        var (winner, indexEntries) = matched.Count == 1
            ? matched[0]
            : SelectBestScheme(s, warcVersion, matched, c);

        return indexEntries.Select(entry => new Item(
            entry.Name,
            entry.Offset,
            entry.Size,
            entry.UnpackedSize,
            ctx => ExtractEntry(s, warcVersion, winner, entry, ctx)));
    }

    private static IReadOnlyList<WarcScheme> ResolveCandidates(
        WarcSchemeDatabase db,
        string? schemeOverride,
        string? keyOverride)
    {
        if (!string.IsNullOrWhiteSpace(schemeOverride))
        {
            string trimmed = schemeOverride.Trim();
            if (trimmed.StartsWith('{'))
            {
                var custom = WarcSchemeDatabase.ParseCustomScheme(trimmed);
                return custom is null ? [] : [custom];
            }
            return db.FindByName(trimmed);
        }

        if (!string.IsNullOrWhiteSpace(keyOverride))
        {
            string trimmed = keyOverride.Trim();
            var byName = db.FindByName(trimmed);
            if (byName.Count > 0) return byName;

            byte[]? keyBytes = TryDecodeKeyBytes(trimmed);
            if (keyBytes is not { Length: > 0 }) return [];
            var overrides = db.Schemes
                .Where(sc => sc.CryptKey.AsSpan().SequenceEqual(keyBytes))
                .ToList();
            if (overrides.Count > 0) return overrides;
            return db.BuildTemplatesWithKey(keyBytes);
        }

        return db.Schemes;
    }

    private static byte[]? TryDecodeKeyBytes(string value)
    {
        string compact = value.Replace(" ", "").Replace("-", "");
        if (compact.Length >= 2 && compact.Length % 2 == 0)
        {
            try { return Convert.FromHexString(compact); }
            catch (FormatException) { }
        }
        try { return Convert.FromBase64String(value); }
        catch (FormatException) { return null; }
    }

    private static List<WarcIndexEntry>? TryReadIndex(
        int warcVersion,
        WarcScheme scheme,
        uint indexOffset,
        byte[] rawIndex,
        uint maxIndexLen,
        long fileLength,
        OperationContext c)
    {
        if (rawIndex.Length < 8 || maxIndexLen < 8) return null;
        var enc = new byte[maxIndexLen];
        rawIndex.AsSpan().CopyTo(enc);

        var decoder = new WarcDecoder(warcVersion, scheme);
        decoder.DecryptIndex(indexOffset, enc);

        byte[] plainIndex;
        if (warcVersion >= 170)
        {
            if (rawIndex.Length <= 10 || enc[8] != 0x78) return null;
            if (((enc[8] << 8) | enc[9]) % 31 != 0) return null;
            plainIndex = TryInflateBounded(enc, 8, rawIndex.Length - 8, c.Limits.MaxIndexBytes, c.CancellationToken)
                ?? [];
            if (plainIndex.Length == 0) return null;
        }
        else
        {
            plainIndex = new byte[maxIndexLen];
            uint decodedLen = WarcRangeCoder.Decode(enc, rawIndex.Length, plainIndex, c.CancellationToken);
            if (decodedLen == 0) return null;
            if (decodedLen < plainIndex.Length)
                plainIndex = plainIndex[..(int)decodedLen];
        }

        int nameSize = scheme.EntryNameSize;
        int stride = checked(nameSize + 24);
        if (plainIndex.Length < stride) return null;

        var entries = new List<WarcIndexEntry>();
        var unique = new HashSet<string>(StringComparer.Ordinal);
        int pos = 0;
        while (pos + stride <= plainIndex.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> nameBuf = plainIndex.AsSpan(pos, nameSize);
            long offset = U32(plainIndex, pos + nameSize);
            long size = U32(plainIndex, pos + nameSize + 4);
            long unpacked = U32(plainIndex, pos + nameSize + 8);
            uint flags = U32(plainIndex, pos + nameSize + 20);
            pos += stride;

            if (offset < 0 || size < 0 || offset > fileLength || size > fileLength - offset)
                return null;

            int zero = nameBuf.IndexOf((byte)0);
            ReadOnlySpan<byte> slice = zero < 0 ? nameBuf : nameBuf[..zero];
            if (slice.Length == 0 || nameBuf[0] >= 0x80)
                continue;

            string entryName;
            try { entryName = Sjis.GetString(slice); }
            catch (DecoderFallbackException) { return null; }

            if (entryName.Length == 0 || entryName.Any(char.IsControl))
                return null;

            if (unique.Add(entryName))
            {
                if (entries.Count >= c.Limits.MaxEntryCount) return null;
                entries.Add(new(entryName, offset, size, unpacked, flags));
            }
        }
        return entries.Count > 0 ? entries : null;
    }

    private static (WarcScheme Scheme, List<WarcIndexEntry> Entries) SelectBestScheme(
        IBinarySource s,
        int warcVersion,
        List<(WarcScheme Scheme, List<WarcIndexEntry> Entries)> candidates,
        OperationContext c)
    {
        var probeEntry = candidates[0].Entries
            .Where(e => e.Size >= 1024)
            .OrderBy(e => e.Size)
            .FirstOrDefault()
            ?? candidates[0].Entries.Where(e => e.Size >= 8).OrderBy(e => e.Size).FirstOrDefault();

        if (probeEntry is null)
            return candidates[0];

        long probeLimit = Math.Min(c.Limits.MaxMemoryCacheBytes, 8 * 1024 * 1024);
        if (probeEntry.Size > probeLimit)
            return candidates[0];

        byte[] rawEncrypted = Bytes(s, probeEntry.Offset, probeEntry.Size, probeLimit);
        int bestScore = int.MinValue;
        var best = candidates[0];
        foreach (var candidate in candidates)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int score = ScoreCandidate(warcVersion, candidate.Scheme, probeEntry, rawEncrypted);
            if (score > bestScore)
            {
                bestScore = score;
                best = candidate;
            }
        }
        return best;
    }

    private static int ScoreCandidate(int warcVersion, WarcScheme scheme, WarcIndexEntry entry, byte[] rawEncrypted)
    {
        if (rawEncrypted.Length <= 8) return 0;
        try
        {
            byte[] buf = rawEncrypted.ToArray();
            uint sig = U32(buf, 0);
            uint unpackedSize = U32(buf, 4);
            uint plainSig = sig;
            sig ^= (unpackedSize ^ PackedSigMask) & 0xFFFFFFu;
            if (!IsPackedSig(sig) && IsPackedSig(plainSig))
                sig = plainSig;

            var decoder = new WarcDecoder(warcVersion, scheme);
            if ((entry.Flags & 0x80000000u) != 0)
                decoder.Decrypt(buf, 8, (uint)(buf.Length - 8));
            scheme.ExtraCrypt?.Decrypt(buf, 8, (uint)(buf.Length - 8), 0x202);
            if ((entry.Flags & 0x20000000u) != 0)
                decoder.Decrypt2(buf, 8, (uint)(buf.Length - 8));

            uint method = sig & 0xFFFFFFu;
            byte[]? head;
            int score = 0;
            if (method == SigYpk)
            {
                if (buf[3] != 0) XorYpkPayload(buf);
                if (buf.Length <= 10 || buf[8] != 0x78 || ((buf[8] << 8) | buf[9]) % 31 != 0) return -100;
                head = TryInflatePrefix(buf, 8, buf.Length - 8, (int)Math.Min(unpackedSize, 0x400));
                if (head is null) return -100;
                score += 10;
            }
            else if (method == SigYlz)
            {
                if (buf[3] != 0) XorYlzPayload(buf);
                head = new byte[Math.Min(unpackedSize, 0x400)];
                UnpackYlz(buf, 8, head, allowPartial: true, CancellationToken.None);
                score += 5;
            }
            else if (method == SigYh1)
            {
                if (buf[3] != 0) XorYh1Payload(buf);
                head = new byte[Math.Min(unpackedSize, 0x400)];
                UnpackYh1(buf, 8, buf.Length - 8, head, CancellationToken.None);
                score += 5;
            }
            else
            {
                head = buf;
            }

            // Apply post-unpack transforms if the prefix covers the affected window.
            uint postLen = method is SigYpk or SigYlz or SigYh1 ? unpackedSize : (uint)buf.Length;
            if ((entry.Flags & 0x40000000u) != 0 && head.Length >= 0x400)
                decoder.Decrypt2(head, 0, (uint)head.Length);
            if (scheme.ExtraCrypt is not null && head.Length >= 0x100)
                scheme.ExtraCrypt.Decrypt(head, 0, Math.Min(postLen, (uint)head.Length), 0x204);

            string ext = Path.GetExtension(entry.Name).ToUpperInvariant();
            if (ext == ".S25" && head.Length >= 4 && head.AsSpan(0, 4).SequenceEqual("S25\0"u8))
                score += 100;
            else if (ext == ".PNG" && head.Length >= 4 && head.AsSpan(0, 4).SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47]))
                score += 100;
            else if (ext == ".OGG" && head.Length >= 4 && head.AsSpan(0, 4).SequenceEqual("OggS"u8))
                score += 100;
            else if (ext == ".WAV" && head.Length >= 4 && head.AsSpan(0, 4).SequenceEqual("RIFF"u8))
                score += 100;
            else if (ext == ".BMP" && head.Length >= 2 && head[0] == 'B' && head[1] == 'M')
                score += 100;
            else if (ext == ".MI4" && head.Length >= 4 && head.AsSpan(0, 4).SequenceEqual("MI4 "u8))
                score += 100;
            else if (ext == ".OGV" && head.Length >= 4 &&
                     (head.AsSpan(0, 4).SequenceEqual("OggS"u8) || head.AsSpan(0, 3).SequenceEqual("OGV"u8)))
                score += 100;
            else if (scheme.ExtraCrypt is null)
                score += 1;
            return score;
        }
        catch (Exception ex) when (BadInput(ex))
        {
            return -100;
        }
    }

    private static byte[] ExtractEntry(
        IBinarySource s,
        int warcVersion,
        WarcScheme scheme,
        WarcIndexEntry entry,
        OperationContext c)
    {
        long budget = c.Limits.MaxMemoryCacheBytes;
        byte[] data = Bytes(s, entry.Offset, entry.Size, budget);
        if (data.Length <= 8)
        {
            Size(data.Length, c.Limits.MaxExtractionBytes);
            return data;
        }

        uint sig = U32(data, 0);
        uint unpackedSize = U32(data, 4);
        uint plainSig = sig;
        sig ^= (unpackedSize ^ PackedSigMask) & 0xFFFFFFu;
        if (!IsPackedSig(sig) && IsPackedSig(plainSig))
            sig = plainSig;

        int outLen = 0;
        if (IsPackedSig(sig))
        {
            outLen = Size(unpackedSize, c.Limits.MaxExtractionBytes);
            if (entry.UnpackedSize > 0)
                Require(unpackedSize == entry.UnpackedSize, "WARC unpacked size mismatch.");
            Size(checked((long)data.Length + unpackedSize), budget);
        }

        var decoder = new WarcDecoder(warcVersion, scheme);
        if ((entry.Flags & 0x80000000u) != 0)
            decoder.Decrypt(data, 8, (uint)(data.Length - 8));
        scheme.ExtraCrypt?.Decrypt(data, 8, (uint)(data.Length - 8), 0x202);
        if ((entry.Flags & 0x20000000u) != 0)
            decoder.Decrypt2(data, 8, (uint)(data.Length - 8));

        byte[] output;
        switch (sig & 0xFFFFFFu)
        {
            case SigYh1:
            {
                if (data[3] != 0) XorYh1Payload(data);
                output = new byte[outLen];
                UnpackYh1(data, 8, data.Length - 8, output, c.CancellationToken);
                break;
            }
            case SigYpk:
            {
                Require(data.Length >= 14, "Truncated WARC YPK zlib stream.");
                if (data[3] != 0) XorYpkPayload(data);
                Require(data[8] == 0x78 && ((data[8] << 8) | data[9]) % 31 == 0, "Invalid WARC YPK zlib header.");
                output = new byte[outLen];
                using var z = new ZLibStream(new MemoryStream(data, 8, data.Length - 8, false), CompressionMode.Decompress);
                z.ReadExactly(output);
                Require(z.ReadByte() == -1
                    && ComputeAdler32(output) == BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(^4)),
                    "Invalid WARC YPK zlib length or checksum.");
                break;
            }
            case SigYlz:
            {
                if (data[3] != 0) XorYlzPayload(data);
                output = new byte[outLen];
                UnpackYlz(data, 8, output, allowPartial: false, c.CancellationToken);
                break;
            }
            default:
                Size(data.Length, c.Limits.MaxExtractionBytes);
                return data;
        }

        if ((entry.Flags & 0x40000000u) != 0)
            decoder.Decrypt2(output, 0, (uint)output.Length);
        scheme.ExtraCrypt?.Decrypt(output, 0, (uint)output.Length, 0x204);
        return output;
    }

    private static bool IsPackedSig(uint sig) => (sig & 0xFFFFFFu) is SigYh1 or SigYpk or SigYlz;

    private static void XorYh1Payload(byte[] input)
    {
        const uint key = 0x6393528Eu ^ 0x4B4Du;
        for (int i = 8; i + 4 <= input.Length; i += 4)
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(i, 4), U32(input, i) ^ key);
    }

    private static void XorYpkPayload(byte[] input)
    {
        const uint key = ~0x4B4D4B4Du;
        int i = 8;
        for (; i + 4 <= input.Length; i += 4)
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(i, 4), U32(input, i) ^ key);
        for (; i < input.Length; i++)
            input[i] ^= unchecked((byte)key);
    }

    private static void XorYlzPayload(byte[] input)
    {
        uint key = 0x4B4D4B4Du;
        int i = 8;
        for (; i + 4 <= input.Length; i += 4)
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(i, 4), U32(input, i) ^ key);
        for (; i < input.Length; i++)
        {
            input[i] ^= (byte)key;
            key >>= 8;
        }
    }

    private static byte[]? TryInflateBounded(byte[] data, int offset, int length, long maxBytes, CancellationToken ct)
    {
        if (length < 6) return null;
        try
        {
            using var input = new MemoryStream(data, offset, length, false);
            using var z = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            byte[] buf = new byte[4096];
            long total = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int read = z.Read(buf, 0, buf.Length);
                if (read == 0) break;
                total = checked(total + read);
                if (total > maxBytes) return null;
                output.Write(buf, 0, read);
            }
            byte[] plain = output.ToArray();
            // .NET ZLibStream silently finishes on truncated trailers, so verify the trailing Adler-32 explicitly.
            uint expectedAdler = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset + length - 4, 4));
            if (ComputeAdler32(plain) != expectedAdler) return null;
            return plain;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            return null;
        }
    }

    private static uint ComputeAdler32(ReadOnlySpan<byte> data)
    {
        const uint mod = 65521;
        uint s1 = 1, s2 = 0;
        for (int i = 0; i < data.Length; i++)
        {
            s1 += data[i];
            if (s1 >= mod) s1 -= mod;
            s2 += s1;
            if (s2 >= mod) s2 -= mod;
        }
        return (s2 << 16) | s1;
    }

    private static byte[]? TryInflatePrefix(byte[] data, int offset, int length, int prefixLength)
    {
        try
        {
            using var input = new MemoryStream(data, offset, length, false);
            using var z = new ZLibStream(input, CompressionMode.Decompress);
            var output = new byte[prefixLength];
            int total = 0;
            while (total < prefixLength)
            {
                int read = z.Read(output, total, prefixLength - total);
                if (read == 0) break;
                total += read;
            }
            return total == prefixLength ? output : output[..total];
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            return null;
        }
    }

    private static void UnpackYlz(byte[] input, int srcStart, byte[] output, bool allowPartial, CancellationToken ct)
    {
        int src = srcStart;
        uint ctl = 0, mask = 0;
        bool GetBit()
        {
            bool bit = (ctl & mask) != 0;
            mask >>= 1;
            if (mask == 0)
            {
                Bounds(src, 4, input.Length);
                ctl = U32(input, src);
                src += 4;
                mask = 0x80000000u;
            }
            return bit;
        }
        int GetBits(int n)
        {
            int v = 0;
            for (int i = 0; i < n; i++)
            {
                v <<= 1;
                if (GetBit()) v |= 1;
            }
            return v;
        }

        GetBit();
        int dst = 0;
        while (dst < output.Length)
        {
            if ((dst & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            if (GetBit())
            {
                Require(src < input.Length, "Truncated YLZ literal.");
                output[dst++] = input[src++];
                continue;
            }
            bool nextBit = GetBit();
            Require(src < input.Length, "Truncated YLZ offset.");
            int offset = input[src++] | ~0xFFFF;
            int ah = 0xFF;
            int count;
            if (nextBit)
            {
                if (GetBit()) ah = (ah << 1) | GetBits(1);
                else if (GetBit()) { ah = (ah << 1) | GetBits(1); offset -= 0x200; }
                else if (GetBit()) { ah = (ah << 2) | GetBits(2); offset -= 0x400; }
                else if (GetBit()) { ah = (ah << 3) | GetBits(3); offset -= 0x800; }
                else { ah = (ah << 4) | GetBits(4); offset -= 0x1000; }

                if (GetBit()) count = 3;
                else if (GetBit()) count = 4;
                else if (GetBit()) count = 5 + GetBits(1);
                else if (GetBit()) count = 7 + GetBits(2);
                else if (GetBit()) count = 0x0B + GetBits(3);
                else
                {
                    Require(src < input.Length, "Truncated YLZ count.");
                    count = 0x13 + input[src++];
                }
            }
            else if (GetBit())
            {
                ah = ((ah << 3) | GetBits(3)) - 1;
                ah &= 0xFF;
                count = 2;
            }
            else if ((offset & 0xFF) == 0xFF)
            {
                break;
            }
            else
            {
                count = 2;
            }
            offset += (ah & 0xFF) << 8;
            int srcPos = dst + offset;
            Require(srcPos >= 0 && srcPos < dst, "Invalid YLZ back-reference.");
            int copyLen = allowPartial ? Math.Min(count, output.Length - dst) : count;
            Require(copyLen <= output.Length - dst, "YLZ match overflows output.");
            for (int i = 0; i < copyLen; i++, dst++, srcPos++)
                output[dst] = output[srcPos];
        }
        if (!allowPartial)
            Require(dst == output.Length, "Truncated YLZ stream.");
    }

    private static void UnpackYh1(byte[] input, int index, int length, byte[] output, CancellationToken ct)
    {
        int pos = index, remaining = length, curBits = 0;
        uint cache = 0;
        var tree0 = new ushort[511];
        var tree1 = new ushort[511];
        ushort curIndex = 256;

        uint ReadWord()
        {
            if (remaining >= 4)
            {
                uint v = U32(input, pos);
                pos += 4;
                remaining -= 4;
                return v;
            }
            Require(remaining > 0, "Unexpected end of YH1 stream.");
            uint partial = input[pos++];
            remaining--;
            int shift = 8;
            while (remaining > 0)
            {
                partial |= (uint)(input[pos++] << shift);
                remaining--;
                shift += 8;
            }
            return partial;
        }

        uint GetBits(int reqBits)
        {
            uint ret = 0;
            if (reqBits > curBits)
            {
                reqBits -= curBits;
                ret |= (cache & ((1u << curBits) - 1u)) << reqBits;
                cache = ReadWord();
                curBits = 32;
            }
            curBits -= reqBits;
            return ret | (((1u << reqBits) - 1u) & (cache >> curBits));
        }

        ushort CreateTree()
        {
            if (GetBits(1) != 0)
            {
                Require(curIndex < 511, "Invalid YH1 Huffman tree.");
                ushort node = curIndex++;
                tree0[node] = CreateTree();
                tree1[node] = CreateTree();
                return node;
            }
            return (ushort)GetBits(8);
        }

        ushort root = CreateTree();
        for (int i = 0; i < output.Length; i++)
        {
            if ((i & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            ushort sym = root;
            while (sym >= 256)
                sym = GetBits(1) != 0 ? tree1[sym] : tree0[sym];
            output[i] = (byte)sym;
        }
    }

    private sealed class IndexKeyComparer : IEqualityComparer<(uint MaxLen, int NameSize, byte[] CryptKey)>
    {
        public static readonly IndexKeyComparer Instance = new();

        public bool Equals((uint MaxLen, int NameSize, byte[] CryptKey) x, (uint MaxLen, int NameSize, byte[] CryptKey) y) =>
            x.MaxLen == y.MaxLen && x.NameSize == y.NameSize && x.CryptKey.AsSpan().SequenceEqual(y.CryptKey);

        public int GetHashCode((uint MaxLen, int NameSize, byte[] CryptKey) obj)
        {
            var hc = new HashCode();
            hc.Add(obj.MaxLen);
            hc.Add(obj.NameSize);
            hc.AddBytes(obj.CryptKey);
            return hc.ToHashCode();
        }
    }

    private sealed class WarcSchemeDatabase(List<WarcScheme> schemes)
    {
        public List<WarcScheme> Schemes { get; } = schemes;

        public IReadOnlyList<WarcScheme> FindByName(string name) =>
            Schemes.Where(s =>
                string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s.OriginalTitle, name, StringComparison.OrdinalIgnoreCase)).ToList();

        public IReadOnlyList<WarcScheme> BuildTemplatesWithKey(byte[] key)
        {
            var result = new List<WarcScheme>();
            var seen = new HashSet<(int NameSize, bool SmallCap)>();
            foreach (var s in Schemes)
            {
                bool smallCap = s.Version < 2310;
                if (!seen.Add((s.EntryNameSize, smallCap))) continue;
                result.Add(s with { Name = "caller-override", CryptKey = key, ExtraCrypt = null });
            }
            if (result.Count == 0)
            {
                result.Add(new WarcScheme("caller-override", "", 2500, 32, key, [0, 0, 0, 0, 0],
                    new byte[0x2400], null, [], [], null));
            }
            return result;
        }

        public static WarcSchemeDatabase LoadEmbedded()
        {
            using var doc = Wave2.TryLoadEmbeddedJson("GalForge.Wave2Schemes.json");
            if (doc is null || !doc.RootElement.TryGetProperty("WAR", out var war))
                return new([]);

            var blobs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            if (war.TryGetProperty("Blobs", out var blobObj))
            {
                foreach (var prop in blobObj.EnumerateObject())
                {
                    string? b64 = prop.Value.GetString();
                    if (b64 is not null) blobs[prop.Name] = Convert.FromBase64String(b64);
                }
            }

            if (!war.TryGetProperty("KnownSchemes", out var known) || known.ValueKind != JsonValueKind.Array)
                return new([]);

            var list = new List<WarcScheme>();
            foreach (var item in known.EnumerateArray())
            {
                var scheme = ParseScheme(item, blobs);
                if (scheme is not null) list.Add(scheme);
            }
            return new(list);
        }

        public static WarcScheme? ParseCustomScheme(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                return ParseScheme(doc.RootElement, null);
            }
            catch (Exception ex) when (ex is JsonException or FormatException or KeyNotFoundException or InvalidOperationException)
            {
                return null;
            }
        }

        private static WarcScheme? ParseScheme(JsonElement item, Dictionary<string, byte[]>? blobs)
        {
            byte[] GetBlob(string blobProp, string inlineProp)
            {
                if (blobs is not null && item.TryGetProperty(blobProp, out var bp) && bp.ValueKind == JsonValueKind.String)
                    return blobs[bp.GetString()!];
                if (item.TryGetProperty(inlineProp, out var ip) && ip.ValueKind == JsonValueKind.String)
                    return Convert.FromBase64String(ip.GetString()!);
                return [];
            }

            byte[] cryptKey = GetBlob("CryptKeyBlob", "CryptKey");
            if (cryptKey.Length == 0) return null;

            string name = item.TryGetProperty("Name", out var np) ? np.GetString() ?? "" : "";
            string title = item.TryGetProperty("OriginalTitle", out var tp) ? tp.GetString() ?? "" : "";
            int version = item.TryGetProperty("Version", out var vp) ? vp.GetInt32() : 2500;
            int entryNameSize = item.TryGetProperty("EntryNameSize", out var esp) ? esp.GetInt32() : 32;
            if (entryNameSize is <= 0 or > 256) return null;

            uint[] helperKey = new uint[5];
            if (item.TryGetProperty("HelperKey", out var hp) && hp.ValueKind == JsonValueKind.Array)
            {
                int i = 0;
                foreach (var w in hp.EnumerateArray())
                {
                    if (i < helperKey.Length) helperKey[i++] = w.GetUInt32();
                }
            }

            byte[] region = GetBlob("RegionBlob", "Region");
            byte[]? decodeBin = null;
            if (blobs is not null && item.TryGetProperty("DecodeBinBlob", out var dbp) && dbp.ValueKind == JsonValueKind.String)
                decodeBin = blobs[dbp.GetString()!];
            else if (item.TryGetProperty("DecodeBin", out var dip) && dip.ValueKind == JsonValueKind.String)
                decodeBin = Convert.FromBase64String(dip.GetString()!);

            byte[] common = GetBlob("ShiinaImageCommonBlob", "ShiinaImageCommon");
            byte[] extra = GetBlob("ShiinaImageExtraBlob", "ShiinaImageExtra");
            WarcExtraCrypt? extraCrypt = null;
            if (item.TryGetProperty("ExtraCrypt", out var ecp) && ecp.ValueKind == JsonValueKind.Object)
                extraCrypt = WarcExtraCrypt.Parse(ecp, blobs);

            return new(name, title, version, entryNameSize, cryptKey, helperKey, region, decodeBin, common, extra, extraCrypt);
        }
    }

    private sealed record WarcScheme(
        string Name,
        string OriginalTitle,
        int Version,
        int EntryNameSize,
        byte[] CryptKey,
        uint[] HelperKey,
        byte[] Region,
        byte[]? DecodeBin,
        byte[] ImageCommon,
        byte[] ImageExtra,
        WarcExtraCrypt? ExtraCrypt)
    {
        public int ImageLength => ImageCommon.Length + ImageExtra.Length;
        public byte ImageAt(int index) =>
            index < ImageCommon.Length ? ImageCommon[index] : ImageExtra[index - ImageCommon.Length];
    }

    private sealed class WarcDecoder(int warcVersion, WarcScheme scheme)
    {
        private static readonly uint[] CustomCrcTable = InitCustomCrcTable();
        private static readonly uint[] NormalCrcTable = InitNormalCrcTable();
        private uint _rand;

        public static uint GetMaxIndexLength(int warcVersion, int schemeVersion, int entryNameSize)
        {
            uint maxEntries = warcVersion < 150 || schemeVersion < 2310 ? 8192u : 16384u;
            return (uint)(entryNameSize + 0x18) * maxEntries;
        }

        public void DecryptIndex(uint indexOffset, byte[] index)
        {
            Decrypt(index, 0, (uint)index.Length);
            for (int i = 0; i + 4 <= index.Length; i += 4)
                BinaryPrimitives.WriteUInt32LittleEndian(index.AsSpan(i, 4), U32(index, i) ^ indexOffset);
            if (warcVersion >= 170)
            {
                byte key = unchecked((byte)~warcVersion);
                for (int i = 0; i < index.Length; i++)
                    index[i] ^= key;
            }
        }

        public void Decrypt(byte[] data, int index, uint dataLength)
        {
            if (dataLength < 3 || warcVersion < 120 || scheme.CryptKey.Length == 0) return;
            uint maxIndexLen = GetMaxIndexLength(warcVersion, scheme.Version, scheme.EntryNameSize);
            uint effLen = Math.Min(dataLength, 1024u);
            int a, b;
            uint fac = 0;
            _rand = dataLength;
            if (warcVersion > 120)
            {
                a = unchecked((sbyte)data[index]) ^ unchecked((sbyte)dataLength);
                b = unchecked((sbyte)data[index + 1]) ^ unchecked((sbyte)(dataLength / 2));
                if (dataLength != maxIndexLen && (warcVersion > 130 || scheme.Version > 2150) && scheme.ImageLength > 0)
                {
                    int idx = (int)((double)NextRand() * (scheme.ImageLength / 4294967296.0));
                    if (warcVersion >= 160)
                    {
                        fac = Helper3(unchecked(_rand + scheme.ImageAt(idx))) & 0x0FFFFFFFu;
                        if (effLen > 0x80 && scheme.Version > 2350)
                        {
                            Helper4(data, index + 4);
                            index += 0x80;
                            effLen -= 0x80;
                        }
                    }
                    else if (warcVersion == 150)
                    {
                        fac = unchecked(_rand + scheme.ImageAt(idx));
                        fac ^= unchecked((fac & 0xFFFu) * (fac & 0xFFFu));
                        uint v = 0;
                        for (int i = 0; i < 32; i++)
                        {
                            uint bit = fac & 1;
                            fac >>= 1;
                            if (bit != 0) v = unchecked(v + fac);
                        }
                        fac = v;
                    }
                    else if (warcVersion == 140)
                    {
                        fac = scheme.ImageAt(idx);
                    }
                    else if (warcVersion == 130)
                    {
                        fac = scheme.ImageAt(idx & 0xFF);
                    }
                }
            }
            else
            {
                a = data[index];
                b = data[index + 1];
            }

            _rand ^= unchecked((uint)(long)(Helper1(a) * 100000000.0));
            double token = 0.0;
            if ((a | b) != 0)
            {
                token = Math.Acos((double)a / Math.Sqrt((double)(a * a + b * b))) / Math.PI * 180.0;
            }
            if (b < 0) token = 360.0 - token;

            int x = (int)(unchecked(fac + (byte)Helper2(token)) % (uint)scheme.CryptKey.Length);
            int n = 0;
            byte[] ck = scheme.CryptKey;
            for (int i = 2; i < effLen; i++)
            {
                byte d = data[index + i];
                if (warcVersion > 120)
                    d ^= (byte)((double)NextRand() / 16777216.0);
                d = Wave2.RotR8(d, 1);
                d ^= (byte)(ck[n++] ^ ck[x]);
                data[index + i] = d;
                x = d % ck.Length;
                if (n >= ck.Length) n = 0;
            }
        }

        public void Decrypt2(byte[] data, int index, uint length)
        {
            if (length < 0x400 || scheme.DecodeBin is null || scheme.DecodeBin.Length < 0x2000) return;
            uint crc = 0xFFFFFFFFu;
            for (int i = 0; i < 0x100; i++)
                crc = NormalCrcTable[(crc >> 24) ^ data[index + i]] ^ (crc << 8);
            int pos = index + 0x100;
            for (int i = 0; i < 0x40; i++)
            {
                int src = (int)(U32(data, pos) & 0x1FFCu);
                uint key = U32(scheme.DecodeBin, src) ^ crc;
                data[pos + 0x100] ^= (byte)key;
                data[pos + 0x101] ^= (byte)(key >> 8);
                data[pos + 0x102] ^= (byte)(key >> 16);
                data[pos + 0x103] ^= (byte)(key >> 24);
                pos += 4;
            }
        }

        private uint NextRand()
        {
            _rand = unchecked(1566083941u * _rand + 1u);
            return _rand;
        }

        private static double Helper1(double a)
        {
            if (a < 0) return -Helper1(-a);
            double v0, v1;
            if (a < 18.0)
            {
                v0 = a;
                v1 = a;
                double v2 = -(a * a);
                for (int j = 3; j < 1000; j += 2)
                {
                    v1 *= v2 / (j * (j - 1));
                    v0 += v1 / j;
                    if (v0 == v2) break;
                }
                return v0;
            }
            int flags = 0, i = 0;
            double v0L = 0, v1L = 0, v0H = 2.0, v1H = 2.0, div = 1.0 / a;
            v0 = 0;
            v1 = 0;
            do
            {
                v0 += div;
                div *= ++i / a;
                if (v0 < v0H) v0H = v0; else flags |= 1;

                v1 += div;
                div *= ++i / a;
                if (v1 < v1H) v1H = v1; else flags |= 2;

                v0 -= div;
                div *= ++i / a;
                if (v0 > v0L) v0L = v0; else flags |= 4;

                v1 -= div;
                div *= ++i / a;
                if (v1 > v1L) v1L = v1; else flags |= 8;
            }
            while (flags != 0xF);
            return ((Math.PI - Math.Cos(a) * (v0L + v0H)) - (Math.Sin(a) * (v1L + v1H))) / 2.0;
        }

        private uint Helper2(double a)
        {
            double v0, v1, v2, v3;
            if (a > 1.0)
            {
                v0 = Math.Sqrt(a * 2.0 - 1.0);
                for (; ; )
                {
                    v1 = 1.0 - (double)NextRand() / 4294967296.0;
                    v2 = 2.0 * (double)NextRand() / 4294967296.0 - 1.0;
                    if (v1 * v1 + v2 * v2 > 1.0) continue;
                    v2 /= v1;
                    v3 = v2 * v0 + a - 1.0;
                    if (v3 <= 0) continue;
                    v1 = (a - 1.0) * Math.Log(v3 / (a - 1.0)) - v2 * v0;
                    if (v1 < -50.0) continue;
                    if ((double)NextRand() / 4294967296.0 <= Math.Exp(v1) * (v2 * v2 + 1.0))
                        break;
                }
            }
            else
            {
                v0 = Math.Exp(1.0) / (a + Math.Exp(1.0));
                do
                {
                    v1 = (double)NextRand() / 4294967296.0;
                    v2 = (double)NextRand() / 4294967296.0;
                    if (v1 < v0)
                    {
                        v3 = Math.Pow(v2, 1.0 / a);
                        v1 = Math.Exp(-v3);
                    }
                    else
                    {
                        v3 = 1.0 - Math.Log(v2);
                        v1 = Math.Pow(v3, a - 1.0);
                    }
                }
                while ((double)NextRand() / 4294967296.0 >= v1);
            }
            return warcVersion > 120 ? unchecked((uint)(long)(v3 * 256.0)) : (byte)((double)NextRand() / 4294967296.0);
        }

        private static uint Helper3(uint key)
        {
            float f0 = (float)(1.5 * (byte)key + 0.1);
            uint v0 = BinaryPrimitives.ReverseEndianness(BitConverter.SingleToUInt32Bits(f0));
            float f1 = (float)(1.5 * (byte)(key >> 8) + 0.1);
            uint v1 = unchecked((uint)f1);
            float f2 = (float)(1.5 * (byte)(key >> 16) + 0.1);
            uint v2 = unchecked((uint)(-BitConverter.SingleToInt32Bits(f2)));
            float f3 = (float)(1.5 * (byte)(key >> 24) + 0.1);
            uint v3 = ~BitConverter.SingleToUInt32Bits(f3);
            return unchecked((v0 + v1) | (v2 - v3));
        }

        private void Helper4(byte[] data, int index)
        {
            uint[] buf = new uint[0x50];
            for (int i = 0; i < 0x10; i++)
                buf[i] = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(index + 40 + 4 * i, 4));
            for (int i = 0x10; i < 0x50; i++)
                buf[i] = BitOperations.RotateLeft(buf[i - 16] ^ buf[i - 14] ^ buf[i - 8] ^ buf[i - 3], 1);

            uint[] key = new uint[10];
            scheme.HelperKey.AsSpan(0, Math.Min(5, scheme.HelperKey.Length)).CopyTo(key);
            uint k0 = key[0], k1 = key[1], k2 = key[2], k3 = key[3], k4 = key[4];
            for (int i = 0; i < 0x50; i++)
            {
                uint f, c;
                if (i < 0x10) { f = k1 ^ k2 ^ k3; c = 0; }
                else if (i < 0x20) { f = (k1 & k2) | (k3 & ~k1); c = 0x5A827999u; }
                else if (i < 0x30) { f = k3 ^ (k1 | ~k2); c = 0x6ED9EBA1u; }
                else if (i < 0x40) { f = (k1 & k3) | (k2 & ~k3); c = 0x8F1BBCDCu; }
                else { f = k1 ^ (k2 | ~k3); c = 0xA953FD4Eu; }
                uint newK0 = unchecked(buf[i] + k4 + f + c + BitOperations.RotateLeft(k0, 5));
                uint newK2 = BitOperations.RotateRight(k1, 2);
                k1 = k0;
                k4 = k3;
                k3 = k2;
                k2 = newK2;
                k0 = newK0;
            }
            unchecked
            {
                key[0] += k0;
                key[1] += k1;
                key[2] += k2;
                key[3] += k3;
                key[4] += k4;
            }

            (ushort year, ushort month, ushort hour, ushort minute, ushort second, ushort ms) =
                FileTimeToSystemTime(key[1], key[0] & 0x7FFFFFFFu);
            key[5] = (uint)(year | (month << 16));
            key[7] = (uint)(hour | (minute << 16));
            key[8] = (uint)(second | (ms << 16));

            uint flags = U32(data, index + 40) | 0x80000000u;
            uint rgb = buf[1] >> 8;
            if ((flags & 0x78000000u) == 0) flags |= 0x98000000u;
            key[6] = scheme.Region.Length >= 48 * 48 * 4 ? RegionCrc32(scheme.Region, flags, rgb) : 0u;
            key[9] = unchecked((uint)(((int)key[2] * (long)(int)key[3]) >> 8));
            if (scheme.Version >= 2390)
                key[6] = unchecked(key[6] + key[9]);

            for (int i = 0; i < 10; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(index + i * 4, 4), U32(data, index + i * 4) ^ key[i]);
        }

        private static (ushort Year, ushort Month, ushort Hour, ushort Minute, ushort Second, ushort Ms)
            FileTimeToSystemTime(uint ftLow, uint ftHigh)
        {
            ulong ticks = ((ulong)ftHigh << 32) | ftLow;
            ulong totalMs = ticks / 10_000UL;
            ushort ms = (ushort)(totalMs % 1000UL);
            ulong totalSec = totalMs / 1000UL;
            ushort sec = (ushort)(totalSec % 60UL);
            ulong totalMin = totalSec / 60UL;
            ushort min = (ushort)(totalMin % 60UL);
            ulong totalHours = totalMin / 60UL;
            ushort hour = (ushort)(totalHours % 24UL);
            long days = (long)(totalHours / 24UL);
            // Convert days since 1601-01-01 to proleptic Gregorian year/month (Howard Hinnant algorithm).
            long z = days - 134_774L + 719_468L;
            long era = (z >= 0 ? z : z - 146_096L) / 146_097L;
            long doe = z - era * 146_097L;
            long yoe = (doe - doe / 1_460L + doe / 36_524L - doe / 146_096L) / 365L;
            long y = yoe + era * 400L;
            long doy = doe - (365L * yoe + yoe / 4L - yoe / 100L);
            long mp = (5L * doy + 2L) / 153L;
            long m = mp + (mp < 10L ? 3L : -9L);
            if (m <= 2L) y++;
            return (unchecked((ushort)y), unchecked((ushort)m), hour, min, sec, ms);
        }

        private static uint RegionCrc32(byte[] src, uint flags, uint rgb)
        {
            int srcAlpha = (int)flags & 0x1FF;
            int dstAlpha = (int)(flags >> 12) & 0x1FF;
            flags >>= 24;
            if ((flags & 0x10) == 0) dstAlpha = 0;
            if ((flags & 0x08) == 0) srcAlpha = 0x100;
            int yStep = 0, xStep = 4, width = 48, pos = 0;
            if ((flags & 0x40) != 0) { yStep += width; pos += (width - 1) * 4; xStep = -xStep; }
            if ((flags & 0x20) != 0) { yStep -= width; pos += width * 0x2F * 4; }
            yStep <<= 3;
            uint checksum = 0;
            for (int y = 0; y < 48; y++)
            {
                for (int x = 0; x < 48; x++)
                {
                    int alpha = (src[pos + 3] * srcAlpha) >> 8;
                    uint color = rgb;
                    for (int i = 0; i < 3; i++)
                    {
                        int v = src[pos + i];
                        int c = (int)(color & 0xFF);
                        c -= v;
                        c = (c * dstAlpha) >> 8;
                        c = (c + v) & 0xFF;
                        c = (c * alpha) >> 8;
                        checksum = (checksum >> 8) ^ CustomCrcTable[(c ^ checksum) & 0xFF];
                        color >>= 8;
                    }
                    pos += xStep;
                }
                pos += yStep;
            }
            return checksum;
        }

        private static uint[] InitCustomCrcTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint poly = i;
                for (int j = 0; j < 8; j++)
                {
                    uint bit = poly & 1;
                    poly = BitOperations.RotateRight(poly, 1);
                    if (bit == 0) poly ^= 0x6DB88320u;
                }
                table[i] = poly;
            }
            return table;
        }

        private static uint[] InitNormalCrcTable()
        {
            var table = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n << 24;
                for (int k = 0; k < 8; k++)
                    c = (c & 0x80000000u) != 0 ? 0x04C11DB7u ^ (c << 1) : c << 1;
                table[n] = c;
            }
            return table;
        }
    }

    private sealed class WarcExtraCrypt
    {
        private readonly string _type;
        private readonly uint _seed;
        private readonly byte[]? _table;
        private readonly uint _minLength;
        private readonly int _postDataOffset;
        private readonly int _encryptedSize;

        private WarcExtraCrypt(string type, uint seed, byte[]? table, uint minLength, int postDataOffset, int encryptedSize)
        {
            _type = type;
            _seed = seed;
            _table = table;
            _minLength = minLength;
            _postDataOffset = postDataOffset;
            _encryptedSize = encryptedSize;
        }

        public static WarcExtraCrypt? Parse(JsonElement el, Dictionary<string, byte[]>? blobs)
        {
            if (!el.TryGetProperty("Type", out var tp) || tp.ValueKind != JsonValueKind.String) return null;
            string type = tp.GetString()!;
            uint seed = el.TryGetProperty("Seed", out var sp) ? sp.GetUInt32()
                : el.TryGetProperty("Key", out var kp) ? kp.GetUInt32() : 0u;
            uint minLength = el.TryGetProperty("MinLength", out var mp) ? mp.GetUInt32() : 0x400u;
            int postOffset = el.TryGetProperty("PostDataOffset", out var pop) ? pop.GetInt32() : 0x200;
            int encSize = el.TryGetProperty("EncryptedSize", out var esp) ? esp.GetInt32() : 0xFF;

            byte[]? table = null;
            if (blobs is not null && el.TryGetProperty("DecodeTableBlob", out var dtb) && dtb.ValueKind == JsonValueKind.String)
                table = blobs[dtb.GetString()!];
            else if (blobs is not null && el.TryGetProperty("KeyBlob", out var kb) && kb.ValueKind == JsonValueKind.String)
                table = blobs[kb.GetString()!];
            else if (el.TryGetProperty("DecodeTable", out var dti) && dti.ValueKind == JsonValueKind.String)
                table = Convert.FromBase64String(dti.GetString()!);
            else if (el.TryGetProperty("KeyBytes", out var kbi) && kbi.ValueKind == JsonValueKind.String)
                table = Convert.FromBase64String(kbi.GetString()!);

            return new(type, seed, table, minLength, postOffset, encSize);
        }

        public void Decrypt(byte[] data, int index, uint length, uint flags)
        {
            switch (_type)
            {
                case "ShojoMamaCrypt":
                case "YuruPlusCrypt":
                case "TestamentCrypt":
                    if (length < _minLength) return;
                    if ((flags & 0x202) == 0x202 && _table is { Length: > 0 })
                        ApplyXorShift(data, index);
                    if ((flags & 0x204) == 0x204)
                        XorSeedPost(data, index, length);
                    break;
                case "MakiFesCrypt":
                    if (length < _minLength) return;
                    if ((flags & 0x202) == 0x202 && _table is { Length: > 0 })
                    {
                        uint k = _seed;
                        for (int i = 0; i < 0x100 && i < length; i++)
                        {
                            k = unchecked(0x343FDu * k + 0x269EC3u);
                            data[index + i] ^= _table[(int)(((k >> 16) & 0x7FFFu) % (uint)_table.Length)];
                        }
                    }
                    if ((flags & 0x204) == 0x204)
                        XorSeedPost(data, index, length);
                    break;
                case "KeyAdlerCrypt":
                    if (length < _minLength) return;
                    if ((flags & 0x202) == 0x202)
                        XorU32(data, index + 0x204, Adler(data.AsSpan(index, 0x100)));
                    if ((flags & 0x204) == 0x204)
                        XorSeedPost(data, index, length);
                    break;
                case "MajimeCrypt":
                    if (length >= 0x200 && (flags & 0x202) == 0x202)
                    {
                        int sum = RotateBytesRight(data, index, 0x100);
                        data[index + 0x104] ^= (byte)sum;
                        data[index + 0x105] ^= (byte)(sum >> 8);
                    }
                    break;
                case "NyaruCrypt":
                    if (length >= 0x200 && (flags & 0x204) == 0x204)
                    {
                        int sum = RotateBytesRight(data, index, 0x100);
                        data[index + 0x100] ^= (byte)sum;
                        data[index + 0x101] ^= (byte)(sum >> 8);
                    }
                    break;
                case "AlcotCrypt":
                    if (length >= 0x400 && (flags & 0x204) == 0x204)
                    {
                        ushort crc = 0xFFFF;
                        int span = (int)(length & 0x7E) | 1;
                        for (int i = 0; i < span; i++)
                        {
                            crc ^= data[index + i];
                            for (int b = 0; b < 8; b++)
                                crc = (crc & 1) != 0 ? (ushort)((crc >> 1) ^ 0x8408) : (ushort)(crc >> 1);
                        }
                        ushort sum = (ushort)(crc ^ 0xFFFF);
                        data[index + 0x104] ^= (byte)sum;
                        data[index + 0x105] ^= (byte)(sum >> 8);
                    }
                    break;
                case "PostAdlerCrypt":
                    if (length >= 0x400 && (flags & 0x204) == 0x204)
                        XorU32(data, index + 0x200, Adler(data.AsSpan(index, 0xFF)));
                    break;
                case "PreAdlerCrypt":
                    if (length >= 0x400 && (flags & 0x202) == 0x202)
                        XorU32(data, index + 0x200, Adler(data.AsSpan(index, 0xFF)));
                    break;
                case "CountCrypt":
                    if (length >= 0x200 && (flags & 0x204) == 0x204)
                        ApplyCount(data, index, (int)length, invert: false);
                    break;
                case "AltCountCrypt":
                    if (length >= 0x400 && (flags & 0x204) == 0x204)
                        ApplyCount(data, index, (int)length, invert: true);
                    break;
                case "UshimitsuCrypt":
                    if (length >= 0x100 && (flags & 0x204) == 0x204)
                    {
                        for (int i = 0; i < 0x100; i += 4)
                            XorU32(data, index + i, _seed);
                    }
                    break;
                case "Nukitashi2Crypt":
                    if (length >= 0x200 && (flags & 0x202) == 0x202 && _table is { Length: >= 0x40 })
                    {
                        int span = (int)(length & 0x7E) | 1;
                        for (int i = 0; i < span; i++)
                            data[index + i] ^= _table[i % 0x40];
                        XorU32(data, index + 0x100, length);
                    }
                    break;
                case "SaiminCrypt":
                    if (length >= 0x200 && (flags & 0x202) == 0x202 && _table is { Length: >= 0x40 })
                    {
                        int span = (int)(length & 0x7E) | 1;
                        for (int i = 0; i < span; i++)
                            data[index + i] ^= _table[i % 0x40];
                        XorU32(data, index + 0x104, length);
                    }
                    break;
                case "DodakureCrypt":
                    if (length >= 0x200 && (flags & 0x204) == 0x204)
                    {
                        if (U32(data, index) == 0x718E958Du)
                            UnpackDodakure(data, index, (int)length);
                        XorTailLength(data, index, length);
                    }
                    break;
                case "JokersCrypt":
                    if (length >= 0x400 && (flags & 0x204) == 0x204)
                    {
                        if (U32(data, index) == 0x718E958Du)
                            UnpackJokers(data, index, (int)length);
                        XorTailLength(data, index, length);
                    }
                    break;
                case "BinboCrypt":
                    if (length >= 0x200 && (flags & 0x204) == 0x204)
                    {
                        if (U32(data, index) == 0x718E958Du)
                            UnpackBinbo(data, index, (int)length);
                        XorTailLength(data, index, length);
                    }
                    break;
            }
        }

        private void ApplyXorShift(byte[] data, int index)
        {
            uint k0, k1, k2, k3;
            unchecked
            {
                if (_type == "ShojoMamaCrypt") { k0 = _seed + 1; k1 = _seed + 4; k2 = _seed + 2; k3 = _seed + 3; }
                else if (_type == "YuruPlusCrypt") { k0 = _seed + 4; k1 = _seed + 3; k2 = _seed + 2; k3 = _seed + 1; }
                else { k0 = _seed + 3; k1 = _seed + 2; k2 = _seed + 1; k3 = _seed; }
            }
            for (int i = 0; i < _encryptedSize; i++)
            {
                uint j = k3 ^ (k3 << 11) ^ k0 ^ ((k3 ^ (k3 << 11) ^ (k0 >> 11)) >> 8);
                k3 = k2;
                k2 = k1;
                k1 = k0;
                k0 = j;
                data[index + i] ^= _table![j % (uint)_table.Length];
            }
        }

        private void XorSeedPost(byte[] data, int index, uint length)
        {
            if (_postDataOffset >= 0 && _postDataOffset + 4 <= length)
                XorU32(data, index + _postDataOffset, _seed);
        }

        private static void XorU32(byte[] data, int pos, uint value)
        {
            data[pos] ^= (byte)value;
            data[pos + 1] ^= (byte)(value >> 8);
            data[pos + 2] ^= (byte)(value >> 16);
            data[pos + 3] ^= (byte)(value >> 24);
        }

        private static void XorTailLength(byte[] data, int index, uint length)
        {
            for (int b = 0; b < 4; b++)
            {
                if (length > 0x200u + (uint)b)
                    data[index + 0x200 + b] ^= (byte)(length >> (b * 8));
            }
        }

        private static int RotateBytesRight(byte[] data, int index, int length)
        {
            int sum = 0, bit = 0;
            for (int i = 0; i < length; i++)
            {
                byte v = data[index + i];
                sum += v >> 1;
                data[index + i] = (byte)((v >> 1) | bit);
                bit = v << 7;
            }
            data[index] |= (byte)bit;
            return sum;
        }

        private static void ApplyCount(byte[] data, int index, int length, bool invert)
        {
            int span = (length & 0x7E) | 1;
            byte c0 = 0, cFf = 0;
            for (int i = 0; i < span; i++)
            {
                byte b = data[index + i];
                if (b == 0xFF) cFf++;
                else if (b == 0x00) c0++;
            }
            if (invert) { data[index + 0x100] ^= cFf; data[index + 0x104] ^= c0; }
            else { data[index + 0x100] ^= c0; data[index + 0x104] ^= cFf; }
        }

        private static void UnpackDodakure(byte[] data, int index, int length)
        {
            byte[] input = data.AsSpan(index, 0x200).ToArray();
            int remaining = I32(input, 8);
            Require(remaining >= 0 && remaining <= length, "Invalid Dodakure block size.");
            int src = 12, dst = index;
            bool rle = false;
            while (remaining > 0)
            {
                Require(src < input.Length, "Truncated Dodakure stream.");
                int count = input[src++];
                Require(count <= remaining, "Dodakure run overflows buffer.");
                if (rle)
                {
                    Require(dst > index, "Invalid Dodakure RLE state.");
                    byte v = data[dst - 1];
                    for (int i = 0; i < count; i++) data[dst++] = v;
                }
                else
                {
                    Bounds(src, count, input.Length);
                    input.AsSpan(src, count).CopyTo(data.AsSpan(dst, count));
                    src += count;
                    dst += count;
                }
                remaining -= count;
                if (count < 0xFF) rle = !rle;
            }
        }

        private static void UnpackJokers(byte[] data, int index, int length)
        {
            byte[] input = data.AsSpan(index, 0x200).ToArray();
            int remaining = I32(input, 8);
            Require(remaining >= 0 && remaining <= length, "Invalid Jokers block size.");
            int src = 12;
            uint[] rangesHi = new uint[256];
            uint[] rangesLo = new uint[257];
            for (int i = 0; i < 256; i++)
            {
                uint v = input[src++];
                rangesHi[i] = v;
                rangesLo[i + 1] = v + rangesLo[i];
            }
            uint denom = rangesLo[256];
            Require(denom > 0, "Invalid Jokers frequency table.");
            byte[] symTable = new byte[denom];
            for (int i = 0; i < 256; i++)
            {
                for (uint p = rangesLo[i]; p < rangesLo[i + 1]; p++)
                    symTable[p] = (byte)i;
            }
            uint low = 0, high = 0xFFFFFFFFu;
            uint current = BinaryPrimitives.ReadUInt32BigEndian(input.AsSpan(src, 4));
            src += 4;
            for (int i = 0; i < remaining; i++)
            {
                uint range = high / denom;
                Require(range > 0, "Jokers range underflow.");
                uint symIdx = (current - low) / range;
                Require(symIdx < denom, "Jokers symbol out of range.");
                byte symbol = symTable[symIdx];
                data[index + i] = symbol;
                low = unchecked(low + rangesLo[symbol] * range);
                high = unchecked(rangesHi[symbol] * range);
                while (((low ^ unchecked(high + low)) & 0xFF000000u) == 0)
                {
                    Require(src < input.Length, "Truncated Jokers stream.");
                    low <<= 8;
                    high <<= 8;
                    current = (current << 8) | input[src++];
                }
                while (high < 0x10000u)
                {
                    Require(src < input.Length, "Truncated Jokers stream.");
                    low <<= 8;
                    high = unchecked(0x1000000u - (low & 0xFFFF00u));
                    current = (current << 8) | input[src++];
                }
            }
        }

        private static void UnpackBinbo(byte[] data, int index, int length)
        {
            byte[] input = data.AsSpan(index, 0x200).ToArray();
            int src = 8, bitsCount = 0;
            uint bits = 0;

            void FillBits()
            {
                Bounds(src, 4, input.Length);
                bits = U32(input, src);
                src += 4;
                bitsCount = 32;
            }
            int GetBit()
            {
                uint v = bits >> --bitsCount;
                if (bitsCount <= 0) FillBits();
                return (int)(v & 1);
            }

            FillBits();
            int dst = index, end = index + length;
            while (src < input.Length && dst < end)
            {
                if (GetBit() != 0)
                {
                    Require(src < input.Length, "Truncated Binbo literal.");
                    data[dst++] = input[src++];
                    continue;
                }
                int count, offset;
                if (GetBit() != 0)
                {
                    Bounds(src, 2, input.Length);
                    count = U16(input, src);
                    src += 2;
                    offset = (count >> 3) | -0x2000;
                    count &= 7;
                    if (count > 0) count += 2;
                    else
                    {
                        Require(src < input.Length, "Truncated Binbo count.");
                        count = input[src++];
                        if (count == 0) break;
                        count += 9;
                    }
                }
                else
                {
                    count = (GetBit() << 1) | GetBit();
                    count += 2;
                    Require(src < input.Length, "Truncated Binbo offset.");
                    offset = input[src++] | -0x100;
                }
                int matchPos = dst + offset;
                Require(matchPos >= index && matchPos < dst && count <= end - dst, "Invalid Binbo match.");
                for (int i = 0; i < count; i++, dst++, matchPos++)
                    data[dst] = data[matchPos];
            }
        }
    }

    // Quasistatic adaptive range decoder (M. Schindler, 1997-2000; uniform 257-symbol model, lg_totf=12).
    private static class WarcRangeCoder
    {
        private const int Symbols = 257;
        private const int TotalBits = 12;
        private const int TotalFreq = 1 << TotalBits;
        private const int TargetRescale = 2000;
        private const int SearchShift = TotalBits - 7;
        private const uint BottomValue = 1u << 23;

        public static uint Decode(byte[] src, int srcLen, byte[] dst, CancellationToken ct)
        {
            if (srcLen < 2 || dst.Length == 0) return 0;
            int srcPos = 2; // byte 0 unused, byte 1 is initial buffer
            byte buffer = src[1];
            uint low = (uint)(buffer >> 1);
            uint range = 1u << 7;

            ushort[] cf = new ushort[Symbols + 1];
            ushort[] newf = new ushort[Symbols + 1];
            ushort[] search = new ushort[(1 << 7) + 1];
            cf[Symbols] = TotalFreq;
            search[1 << 7] = Symbols - 1;

            int rescale = (Symbols >> 4) | 2;
            int nextLeft = 0, left = 0, incr = 0;
            int initVal = TotalFreq / Symbols;
            int initRem = TotalFreq % Symbols;
            for (int i = 0; i < Symbols; i++)
                newf[i] = (ushort)(i < initRem ? initVal + 1 : initVal);

            void Rescale()
            {
                if (nextLeft != 0)
                {
                    incr++;
                    left = nextLeft;
                    nextLeft = 0;
                    return;
                }
                if (rescale < TargetRescale)
                {
                    rescale <<= 1;
                    if (rescale > TargetRescale) rescale = TargetRescale;
                }
                int cum = TotalFreq, missing = TotalFreq;
                for (int i = Symbols - 1; i != 0; i--)
                {
                    int tmp = newf[i];
                    cum -= tmp;
                    cf[i] = (ushort)cum;
                    tmp = (tmp >> 1) | 1;
                    missing -= tmp;
                    newf[i] = (ushort)tmp;
                }
                newf[0] = (ushort)((newf[0] >> 1) | 1);
                missing -= newf[0];
                incr = missing / rescale;
                nextLeft = missing % rescale;
                left = rescale - nextLeft;
                int symIdx = Symbols;
                while (symIdx != 0)
                {
                    int end = (cf[symIdx] - 1) >> SearchShift;
                    symIdx--;
                    int start = cf[symIdx] >> SearchShift;
                    while (start <= end) search[start++] = (ushort)symIdx;
                }
            }

            Rescale();
            int dstPos = 0;
            while (srcPos < srcLen)
            {
                if ((dstPos & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
                while (range <= BottomValue)
                {
                    low = (low << 8) | (byte)(buffer << 7);
                    if (srcPos >= srcLen) return 0;
                    buffer = src[srcPos++];
                    low |= (uint)(buffer >> 1);
                    range <<= 8;
                }
                uint help = range >> TotalBits;
                if (help == 0) return 0;
                uint tmp = low / help;
                int ltFreq = (int)((tmp >> TotalBits) != 0 ? TotalFreq - 1 : tmp);

                int slot = ltFreq >> SearchShift;
                int lo = search[slot];
                int hi = search[slot + 1] + 1;
                while (lo + 1 < hi)
                {
                    int mid = (lo + hi) >> 1;
                    if (ltFreq < cf[mid]) hi = mid;
                    else lo = mid;
                }
                if (lo == 256) break;
                if (dstPos >= dst.Length) return 0;
                dst[dstPos++] = (byte)lo;

                int lt = cf[lo];
                int sy = cf[lo + 1] - lt;
                uint sub = help * (uint)lt;
                low -= sub;
                range = lt + sy < TotalFreq ? help * (uint)sy : range - sub;

                if (left <= 0) Rescale();
                left--;
                newf[lo] += (ushort)incr;
            }
            return (uint)dstPos;
        }
    }
}
