// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
using System.Globalization;
using System.Numerics;

namespace GalForge.Engines.Classic;

// AZ System ARC\x1a (ALcot Triptych, ref ArcFormats/AZSys/ArcAZSys.cs)
public sealed class AlcotTriptychArchiveFormat()
    : ClassicArchive("archive.azsys.arc", "AZ System ARC", "AZ System", ".arc")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("ARC\x1a"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 0x45 || !Magic(s, "ARC\x1a"u8)) return false;
        long extCount = s.ReadUInt32LE(4), count = s.ReadUInt32LE(8), indexLen = s.ReadUInt32LE(12);
        return extCount is >= 1 and <= 8 && count > 0 && count <= limits.MaxEntryCount &&
               indexLen > 0x14 && checked(0x30L + indexLen) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(8), c.Limits.MaxEntryCount);
        int indexLen = Size(s.ReadUInt32LE(12), c.Limits.MaxIndexBytes);
        byte[] packed = Bytes(s, 0x30, indexLen, c.Limits.MaxIndexBytes);
        Require(U32(packed, 0) == Wave2.Crc32(packed.AsSpan(0x14)), "AZ System index CRC32 mismatch.");
        int unpackedSize = Size(count * 0x40L, c.Limits.MaxIndexBytes);
        byte[] index = UnpackIndex(packed, unpackedSize);
        long baseOff = 0x30L + indexLen;
        uint? asbKey = ParseOptionalKey(Key(c, "az_asb_key"));
        for (int i = 0, p = 0; i < count; i++, p += 0x40)
        {
            string entryName = Name(index.AsSpan(p + 0x10, 0x30));
            if (entryName.Length == 0) continue;
            long off = checked(baseOff + U32(index, p)), size = U32(index, p + 4);
            Bounds(off, size, s.Length);
            if (asbKey.HasValue && size >= 20 && entryName.EndsWith(".asb", StringComparison.OrdinalIgnoreCase) &&
                Magic(s, "ASB\x1a"u8, off))
            {
                uint kBase = asbKey.Value;
                yield return new(entryName, off, size, s.ReadUInt32LE(off + 8), ctx =>
                {
                    long budget = ctx.Limits.MaxMemoryCacheBytes;
                    uint pk = s.ReadUInt32LE(off + 4), up = s.ReadUInt32LE(off + 8);
                    Require(12L + pk == size);
                    uint key = kBase ^ up;
                    key ^= ((key << 12) | key) << 11;
                    byte[] data = Bytes(s, off + 12, pk, budget);
                    for (int j = 0; j + 4 <= data.Length; j += 4)
                        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(j), unchecked(U32(data, j) - key));
                    Require(U32(data, 0) == Wave2.Crc32(data.AsSpan(4)), "ASB checksum mismatch.");
                    return Inflate(data[4..], up, budget, true);
                });
            }
            else
            {
                yield return new(entryName, off, size);
            }
        }
    }

    private static uint? ParseOptionalKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string trimmed = raw.Trim();
        return trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? (uint.TryParse(trimmed[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint h) ? h : null)
            : (uint.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint d) ? d : null);
    }

    private static byte[] UnpackIndex(byte[] packed, int unpackedSize)
    {
        Require(packed.Length >= 0x14, "Truncated AZ System index header.");
        int ctlLen = I32(packed, 4), c1Len = I32(packed, 8);
        int bodyLen = packed.Length - 0x14;
        Require(ctlLen >= 0 && c1Len >= 0 && ctlLen <= bodyLen && c1Len <= bodyLen - ctlLen,
            "Invalid AZ System substream lengths.");
        int ctl = 0x14;
        int ctlEnd = checked(ctl + ctlLen);
        int c1 = ctlEnd;
        int c1End = checked(c1 + c1Len);
        int c2 = c1End;
        int c2End = packed.Length;
        var output = new byte[unpackedSize];
        int dst = 0;
        byte mask = 0x80;
        while (dst < output.Length)
        {
            Require(ctl < ctlEnd, "Truncated AZ System control stream.");
            if ((packed[ctl] & mask) != 0)
            {
                Require(c1End - c1 >= 2, "Truncated AZ System back-ref stream.");
                int val = U16(packed, c1);
                c1 = checked(c1 + 2);
                int count = (val >> 13) + 3, off = (val & 0x1FFF) + 1;
                Require(off <= dst && count <= output.Length - dst, "Invalid AZ System back-ref.");
                for (int k = 0; k < count; k++) output[dst + k] = output[dst - off + k];
                dst = checked(dst + count);
            }
            else
            {
                Require(c2 < c2End, "Truncated AZ System literal stream.");
                int count = packed[c2++] + 1;
                Require(count <= c2End - c2 && count <= output.Length - dst, "Invalid AZ System literal run.");
                packed.AsSpan(c2, count).CopyTo(output.AsSpan(dst));
                c2 = checked(c2 + count);
                dst = checked(dst + count);
            }
            mask >>= 1;
            if (mask == 0) { ctl = checked(ctl + 1); mask = 0x80; }
        }
        Require(dst == output.Length, "Truncated AZ System index.");
        return output;
    }
}

// Shared helper for AZ System encrypted archives (scheme + SFMT + ASB decrypt).
internal static class AzSysEncryptedShared
{
    private const int SfmtMexp = 19937;
    private const int SfmtN = SfmtMexp / 128 + 1;
    private const int SfmtN32 = SfmtN * 4;
    private const int SfmtPos1 = 122;
    private const uint Msk1 = 0xDFFFFFEFu, Msk2 = 0xDDFECB7Fu, Msk3 = 0xBFFAFFFFu, Msk4 = 0xBFFFFFF6u;
    private static readonly uint[] Parity = [0x00000001u, 0x00000000u, 0x00000000u, 0x13C9E684u];

    internal static uint GenerateKey(uint[] seed)
    {
        Require(seed.Length >= 4, "Invalid AZSys seed.");
        byte[] seedBytes = new byte[16];
        for (int i = 0; i < 4; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(seedBytes.AsSpan(i * 4, 4), seed[i]);
        uint key = Wave6Batch1Helper.UpdateCrc32(~seed[0], seedBytes)
                 ^ Wave6Batch1Helper.UpdateCrc32(~(seed[1] & 0xFFFFu), seedBytes)
                 ^ Wave6Batch1Helper.UpdateCrc32(~(seed[1] >> 16), seedBytes)
                 ^ Wave6Batch1Helper.UpdateCrc32(~seed[2], seedBytes)
                 ^ Wave6Batch1Helper.UpdateCrc32(~seed[3], seedBytes);
        return seed[0] ^ ~key;
    }

    internal static uint GenerateContentKey(ReadOnlySpan<byte> envBytes)
    {
        Require(envBytes.Length >= 16, "Invalid sysenv seed.");
        uint crc = Wave2.Crc32(envBytes[..16]);
        var sfmt = new Sfmt(crc);
        uint[] seed = new uint[4];
        seed[0] = sfmt.NextUInt32();
        seed[1] = (sfmt.NextUInt32() & 0xFFFFu) | (sfmt.NextUInt32() << 16);
        seed[2] = sfmt.NextUInt32();
        seed[3] = sfmt.NextUInt32();
        return GenerateKey(seed);
    }

    internal static void DecryptStream(byte[] data, long offset, uint key)
    {
        ulong hash = unchecked((ulong)key * 0x9E370001UL);
        if ((offset & 0x3F) != 0)
            hash = BitOperations.RotateLeft(hash, (int)offset);
        for (int i = 0; i < data.Length; i++)
        {
            data[i] ^= (byte)hash;
            hash = BitOperations.RotateLeft(hash, 1);
        }
    }

    internal static byte[] DecodeAsbIfPresent(byte[] data, long maxBytes, CancellationToken ct)
    {
        if (data.Length <= 0x14 || !data.AsSpan(0, 4).SequenceEqual("ASB\0"u8))
            return data;
        int packedSize = I32(data, 4);
        if (packedSize <= 4 || packedSize > data.Length - 0x10)
            return data;
        uint unpackedSize = U32(data, 8);
        uint key = unpackedSize ^ 0x9E370001u;
        int words = packedSize / 4;
        for (int i = 0, p = 0x10; i < words; i++, p += 4)
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(p, 4), unchecked(U32(data, p) - key));
        if (U32(data, 0x10) != Adler(data.AsSpan(0x14)))
            return data;
        byte[] inflated = Wave6Batch1Helper.UnpackZlibAutoBounded(data, 0x14, data.Length - 0x14, maxBytes, ct);
        byte[] result = new byte[checked(0x10 + inflated.Length)];
        data.AsSpan(0, 0x10).CopyTo(result);
        inflated.CopyTo(result.AsSpan(0x10));
        return result;
    }

    internal static bool TryParseIndexEntries(byte[] indexRaw, int count, long baseOffset, long fileLength,
        out List<(string Name, long Offset, long Size)> entries)
    {
        entries = [];
        int expected = count * 0x30;
        if (indexRaw.Length < expected) return false;
        entries = new List<(string, long, long)>(count);
        for (int i = 0, p = 0; i < count; i++, p += 0x30)
        {
            long off = checked(baseOffset + U32(indexRaw, p));
            long size = U32(indexRaw, p + 4);
            string entryName = Wave6Batch1Helper.DecodeSjisOrLenient(indexRaw.AsSpan(p + 0x10, 0x20));
            if (!Wave6Batch1Helper.IsCleanName(entryName) || off < 0 || size < 0 || off + size > fileLength)
                return false;
            entries.Add((entryName, off, size));
        }
        return true;
    }

    private sealed class Sfmt
    {
        private readonly uint[,] _state = new uint[SfmtN, 4];
        private int _idx;

        internal Sfmt(uint seed)
        {
            uint prev = _state[0, 0] = seed;
            for (int i = 1; i < SfmtN32; i++)
            {
                prev = unchecked(1812433253u * (prev ^ (prev >> 30)) + (uint)i);
                _state[i >> 2, i & 3] = prev;
            }
            _idx = SfmtN32;
            CertifyPeriod();
        }

        internal uint NextUInt32()
        {
            if (_idx >= SfmtN32)
            {
                GenerateAll();
                _idx = 0;
            }
            uint r = _state[_idx >> 2, _idx & 3];
            _idx++;
            return r;
        }

        private void GenerateAll()
        {
            int i;
            int r1 = SfmtN - 2;
            int r2 = SfmtN - 1;
            for (i = 0; i < SfmtN - SfmtPos1; i++)
            {
                Recurse(i, i, i + SfmtPos1, r1, r2);
                r1 = r2;
                r2 = i;
            }
            for (; i < SfmtN; i++)
            {
                Recurse(i, i, i + SfmtPos1 - SfmtN, r1, r2);
                r1 = r2;
                r2 = i;
            }
        }

        private void Recurse(int r, int a, int b, int c, int d)
        {
            uint[] x = new uint[4];
            uint[] y = new uint[4];
            LShift128(x, a, 1);
            RShift128(y, c, 1);
            _state[r, 0] = _state[a, 0] ^ x[0] ^ ((_state[b, 0] >> 11) & Msk1) ^ y[0] ^ (_state[d, 0] << 18);
            _state[r, 1] = _state[a, 1] ^ x[1] ^ ((_state[b, 1] >> 11) & Msk2) ^ y[1] ^ (_state[d, 1] << 18);
            _state[r, 2] = _state[a, 2] ^ x[2] ^ ((_state[b, 2] >> 11) & Msk3) ^ y[2] ^ (_state[d, 2] << 18);
            _state[r, 3] = _state[a, 3] ^ x[3] ^ ((_state[b, 3] >> 11) & Msk4) ^ y[3] ^ (_state[d, 3] << 18);
        }

        private void LShift128(uint[] result, int idx, int shift)
        {
            ulong th = ((ulong)_state[idx, 3] << 32) | _state[idx, 2];
            ulong tl = ((ulong)_state[idx, 1] << 32) | _state[idx, 0];
            ulong oh = (th << (shift * 8)) | (tl >> (64 - shift * 8));
            ulong ol = tl << (shift * 8);
            result[0] = (uint)ol;
            result[1] = (uint)(ol >> 32);
            result[2] = (uint)oh;
            result[3] = (uint)(oh >> 32);
        }

        private void RShift128(uint[] result, int idx, int shift)
        {
            ulong th = ((ulong)_state[idx, 3] << 32) | _state[idx, 2];
            ulong tl = ((ulong)_state[idx, 1] << 32) | _state[idx, 0];
            ulong oh = th >> (shift * 8);
            ulong ol = (tl >> (shift * 8)) | (th << (64 - shift * 8));
            result[0] = (uint)ol;
            result[1] = (uint)(ol >> 32);
            result[2] = (uint)oh;
            result[3] = (uint)(oh >> 32);
        }

        private void CertifyPeriod()
        {
            uint inner = 0;
            for (int i = 0; i < 4; i++) inner ^= _state[0, i] & Parity[i];
            for (int i = 16; i > 0; i >>= 1) inner ^= inner >> i;
            if ((inner & 1) == 1) return;
            for (int i = 0; i < 4; i++)
            {
                for (int j = 0; j < 32; j++)
                {
                    uint work = 1u << j;
                    if ((work & Parity[i]) != 0)
                    {
                        _state[0, i] ^= work;
                        return;
                    }
                }
            }
        }
    }
}

// AZ System encrypted ARC (STRUCTURAL, scheme tag "ARC/AZ/encrypted")
public sealed class AzSysEncryptedArchiveFormat()
    : ClassicArchive("archive.azsys.encrypted", "AZ System Encrypted ARC", "AZ System", ".arc")
{
    private readonly record struct Scheme(uint IndexKey, uint? ContentKey);

    private static readonly Wave6Schemes.SchemeCache<Scheme[]> Schemes = Wave6Schemes.CreateCache(LoadSchemes);

    private static Scheme[] LoadSchemes()
    {
        if (!Wave6Schemes.TryGetScheme("ARC/AZ/encrypted", out var el) ||
            !el.TryGetProperty("KnownSchemes", out var map) ||
            map.ValueKind != JsonValueKind.Object)
            return [];
        var list = new List<Scheme>();
        foreach (var prop in map.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object ||
                !prop.Value.TryGetProperty("IndexKey", out var ik))
                continue;
            uint indexKey = ik.TryGetUInt32(out uint u) ? u : unchecked((uint)ik.GetInt64());
            uint? contentKey = null;
            if (prop.Value.TryGetProperty("ContentKey", out var ck) && ck.ValueKind == JsonValueKind.Number)
                contentKey = ck.TryGetUInt32(out uint cu) ? cu : unchecked((uint)ck.GetInt64());
            list.Add(new(indexKey, contentKey));
        }
        return [.. list];
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x45 || l.MaxProbeBytes < 0x30) return false;
        byte[] enc = s.ReadBytesAt(0, 0x30);
        byte[] hdr = new byte[0x30];
        foreach (var scheme in Schemes.Value)
        {
            Buffer.BlockCopy(enc, 0, hdr, 0, 0x30);
            AzSysEncryptedShared.DecryptStream(hdr, 0, scheme.IndexKey);
            if (!hdr.AsSpan(0, 4).SequenceEqual("ARC\0"u8)) continue;
            int extCount = I32(hdr, 4);
            int count = I32(hdr, 8);
            uint indexLen = U32(hdr, 12);
            if (extCount is >= 1 and <= 8 && count > 0 && count <= l.MaxEntryCount &&
                indexLen > 4 && indexLen <= l.MaxIndexBytes && 0x30L + indexLen <= s.Length)
                return true;
        }
        return false;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        byte[] encHeader = Bytes(s, 0, 0x30, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var candidates = new List<Scheme>();
        if (Wave6Batch1Helper.TryParseOptionalUInt(Key(c, "az_index_key"), out uint customIdx))
        {
            uint? customContent = Wave6Batch1Helper.TryParseOptionalUInt(Key(c, "az_content_key"), out uint cc) ? cc : null;
            candidates.Add(new(customIdx, customContent));
        }
        candidates.AddRange(Schemes.Value);

        Scheme matched = default;
        byte[]? header = null;
        bool found = false;
        foreach (var scheme in candidates)
        {
            byte[] trial = (byte[])encHeader.Clone();
            AzSysEncryptedShared.DecryptStream(trial, 0, scheme.IndexKey);
            if (!trial.AsSpan(0, 4).SequenceEqual("ARC\0"u8)) continue;
            int extCount = I32(trial, 4);
            int count = I32(trial, 8);
            uint indexLen = U32(trial, 12);
            if (extCount is >= 1 and <= 8 && count > 0 && count <= c.Limits.MaxEntryCount &&
                indexLen > 4 && indexLen <= c.Limits.MaxIndexBytes && 0x30L + indexLen <= s.Length)
            {
                matched = scheme;
                header = trial;
                found = true;
                break;
            }
        }
        Require(found && header is not null, "No matching AZ System encryption scheme.");
        int entryCount = Size(I32(header!, 8), c.Limits.MaxEntryCount);
        int packedIndexLen = Size(U32(header!, 12), c.Limits.MaxIndexBytes);
        byte[] packedIndex = Bytes(s, 0x30, packedIndexLen, c.Limits.MaxIndexBytes, c.CancellationToken);
        AzSysEncryptedShared.DecryptStream(packedIndex, 0x30, matched.IndexKey);
        uint checksum = U32(packedIndex, 0);
        Require(checksum == Adler(packedIndex.AsSpan(4)) || checksum == Wave2.Crc32(packedIndex.AsSpan(4)),
            "AZ System encrypted index checksum mismatch.");
        int rawIndexExpected = Size(checked((long)entryCount * 0x30), c.Limits.MaxIndexBytes);
        byte[] indexRaw = Wave6Batch1Helper.UnpackZlibAutoBounded(packedIndex, 4, packedIndex.Length - 4,
            rawIndexExpected, c.CancellationToken);
        Require(AzSysEncryptedShared.TryParseIndexEntries(indexRaw, entryCount, 0x30L + packedIndexLen, s.Length,
            out var entries), "Invalid AZ System encrypted index.");

        uint? contentKey = matched.ContentKey;
        if (!contentKey.HasValue)
        {
            var sysenv = entries.Find(e => e.Name.Equals("sysenv.tbl", StringComparison.OrdinalIgnoreCase));
            if (sysenv.Name is not null)
                contentKey = TryDeriveContentKey(s, sysenv.Offset, sysenv.Size, matched.IndexKey, c);
            else if (c.CompanionResolver is not null)
                contentKey = TryDeriveFromCompanionSystemArc(matched.IndexKey, c);
        }

        uint sysKey = matched.IndexKey;
        foreach (var e in entries)
        {
            string entryName = e.Name;
            long capOff = e.Offset, capSize = e.Size;
            if (entryName.Equals("sysenv.tbl", StringComparison.OrdinalIgnoreCase))
            {
                yield return new(entryName, capOff, capSize, null, ctx =>
                {
                    byte[] data = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    AzSysEncryptedShared.DecryptStream(data, capOff, sysKey);
                    if (data.Length > 4 && U32(data, 0) == Adler(data.AsSpan(4)))
                        return Wave6Batch1Helper.UnpackZlibAutoBounded(data, 4, data.Length - 4,
                            ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return data;
                });
            }
            else if (contentKey.HasValue)
            {
                uint ck = contentKey.Value;
                yield return new(entryName, capOff, capSize, null, ctx =>
                {
                    byte[] data = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    AzSysEncryptedShared.DecryptStream(data, capOff, ck);
                    return AzSysEncryptedShared.DecodeAsbIfPresent(data, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                });
            }
            else
            {
                yield return new(entryName, capOff, capSize,
                    UnavailableReason: "Companion system.arc with sysenv.tbl or az_content_key is required.");
            }
        }
    }

    private static uint? TryDeriveContentKey(IBinarySource s, long off, long size, uint indexKey, OperationContext c)
    {
        if (size <= 4) return null;
        byte[] data = Bytes(s, off, size, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        AzSysEncryptedShared.DecryptStream(data, off, indexKey);
        if (U32(data, 0) != Adler(data.AsSpan(4))) return null;
        byte[] env = Wave6Batch1Helper.UnpackZlibAutoBounded(data, 4, data.Length - 4, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        return env.Length >= 16 ? AzSysEncryptedShared.GenerateContentKey(env) : null;
    }

    private static uint? TryDeriveFromCompanionSystemArc(uint indexKey, OperationContext c)
    {
        try
        {
            var open = c.CompanionResolver!.TryOpenCompanionAsync("system.arc", c).GetAwaiter().GetResult();
            if (!open.IsSuccess) return null;
            using var sysArc = open.Value;
            if (sysArc.Length < 0x45) return null;
            byte[] hdr = Bytes(sysArc, 0, 0x30, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            AzSysEncryptedShared.DecryptStream(hdr, 0, indexKey);
            if (!hdr.AsSpan(0, 4).SequenceEqual("ARC\0"u8)) return null;
            int count = I32(hdr, 8);
            int idxLen = Size(U32(hdr, 12), c.Limits.MaxIndexBytes);
            if (count <= 0 || count > c.Limits.MaxEntryCount || 0x30L + idxLen > sysArc.Length) return null;
            byte[] packed = Bytes(sysArc, 0x30, idxLen, c.Limits.MaxIndexBytes, c.CancellationToken);
            AzSysEncryptedShared.DecryptStream(packed, 0x30, indexKey);
            if (U32(packed, 0) != Adler(packed.AsSpan(4)) && U32(packed, 0) != Wave2.Crc32(packed.AsSpan(4)))
                return null;
            byte[] raw = Wave6Batch1Helper.UnpackZlibAutoBounded(packed, 4, packed.Length - 4,
                Size(checked((long)count * 0x30), c.Limits.MaxIndexBytes), c.CancellationToken);
            if (!AzSysEncryptedShared.TryParseIndexEntries(raw, count, 0x30L + idxLen, sysArc.Length, out var entries))
                return null;
            var sysenv = entries.Find(e => e.Name.Equals("sysenv.tbl", StringComparison.OrdinalIgnoreCase));
            return sysenv.Name is not null ? TryDeriveContentKey(sysArc, sysenv.Offset, sysenv.Size, indexKey, c) : null;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return null;
        }
    }
}

// AZ System ISAAC-encrypted ARC (STRUCTURAL)
public sealed class AzSysIsaacArchiveFormat()
    : ClassicArchive("archive.azsys.isaac", "AZ System ISAAC ARC", "AZ System", ".arc")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x45 || l.MaxProbeBytes < 0x30) return false;
        byte[] header = s.ReadBytesAt(0, 0x30);
        new AzIsaacCipher((uint)s.Length).Decrypt(header, 0, header.Length, 0);
        if (!header.AsSpan(0, 4).SequenceEqual("ARC\0"u8)) return false;
        int extCount = I32(header, 4);
        int count = I32(header, 8);
        uint indexLen = U32(header, 12);
        return extCount is >= 1 and <= 8 && count > 0 && count <= l.MaxEntryCount &&
               indexLen > 0 && indexLen <= l.MaxIndexBytes && 0x30L + indexLen <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        byte[] header = Bytes(s, 0, 0x30, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var cipher = new AzIsaacCipher((uint)s.Length);
        cipher.Decrypt(header, 0, header.Length, 0);
        Require(header.AsSpan(0, 4).SequenceEqual("ARC\0"u8), "Invalid AZ System ISAAC header.");
        int count = Size(I32(header, 8), c.Limits.MaxEntryCount);
        int packedIndexLen = Size(U32(header, 12), c.Limits.MaxIndexBytes);
        byte[] packedIndex = Bytes(s, 0x30, packedIndexLen, c.Limits.MaxIndexBytes, c.CancellationToken);
        cipher.Decrypt(packedIndex, 0, packedIndex.Length, 0x30);
        int rawIndexExpected = Size(checked((long)count * 0x30), c.Limits.MaxIndexBytes);
        byte[] indexRaw = Wave6Batch1Helper.UnpackZlibAutoBounded(packedIndex, 0, packedIndex.Length,
            rawIndexExpected, c.CancellationToken);
        Require(AzSysEncryptedShared.TryParseIndexEntries(indexRaw, count, 0x30L + packedIndexLen, s.Length,
            out var entries), "Invalid AZ System ISAAC index.");
        foreach (var e in entries)
        {
            long capOff = e.Offset, capSize = e.Size;
            yield return new(e.Name, capOff, capSize, null, ctx =>
            {
                byte[] data = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                new AzIsaacCipher((uint)capSize).Decrypt(data, 0, data.Length, 0);
                return AzSysEncryptedShared.DecodeAsbIfPresent(data, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
            });
        }
    }

    internal sealed class AzIsaacCipher
    {
        private readonly uint[] _key = new uint[0x100];

        internal AzIsaacCipher(uint seed)
        {
            var isaac = new Isaac64Cipher(seed);
            for (int i = 0; i < _key.Length; i++)
                _key[i] = isaac.NextUInt32();
        }

        internal void Decrypt(byte[] data, int index, int length, ushort offset)
        {
            for (int i = 0; i < length; i++)
            {
                data[index + i] ^= (byte)BitOperations.RotateLeft(_key[offset & 0xFF] ^ 0x1000193u, offset >> 8);
                offset++;
            }
        }
    }

    private sealed class Isaac64Cipher
    {
        private int _count;
        private readonly ulong[] _entropy = new ulong[0x100];
        private readonly ulong[] _state = new ulong[0x100];
        private ulong _aa, _bb, _cc;
        private ulong _a, _b, _c, _d, _e, _f, _g, _h;

        internal Isaac64Cipher(uint seed)
        {
            uint[] e32 = new uint[0x200];
            e32[0] = seed ^ 0x9E370001u;
            for (uint i = 1; i < 0x200u; i++)
                e32[i] = unchecked(i - 0x61C88647u * (e32[i - 1] ^ (e32[i - 1] >> 30)));
            for (int i = 0; i < 0x100; i++)
                _entropy[i] = e32[i * 2] | ((ulong)e32[i * 2 + 1] << 32);
            Init();
        }

        private void Mix()
        {
            _a -= _e; _f ^= _h >> 9;  _h += _a;
            _b -= _f; _g ^= _a << 9;  _a += _b;
            _c -= _g; _h ^= _b >> 23; _b += _c;
            _d -= _h; _a ^= _c << 15; _c += _d;
            _e -= _a; _b ^= _d >> 14; _d += _e;
            _f -= _b; _c ^= _e << 20; _e += _f;
            _g -= _c; _d ^= _f >> 17; _f += _g;
            _h -= _d; _e ^= _g << 14; _g += _h;
        }

        private void Init()
        {
            _aa = _bb = _cc = 0;
            _a = _b = _c = _d = _e = _f = _g = _h = 0x9E3779B97F4A7C13UL;
            for (int i = 0; i < 4; i++) Mix();
            for (int i = 0; i < 0x100; i += 8)
            {
                _a += _entropy[i];     _b += _entropy[i + 1]; _c += _entropy[i + 2]; _d += _entropy[i + 3];
                _e += _entropy[i + 4]; _f += _entropy[i + 5]; _g += _entropy[i + 6]; _h += _entropy[i + 7];
                Mix();
                _state[i] = _a;     _state[i + 1] = _b; _state[i + 2] = _c; _state[i + 3] = _d;
                _state[i + 4] = _e; _state[i + 5] = _f; _state[i + 6] = _g; _state[i + 7] = _h;
            }
            for (int i = 0; i < 0x100; i += 8)
            {
                _a += _state[i];     _b += _state[i + 1]; _c += _state[i + 2]; _d += _state[i + 3];
                _e += _state[i + 4]; _f += _state[i + 5]; _g += _state[i + 6]; _h += _state[i + 7];
                Mix();
                _state[i] = _a;     _state[i + 1] = _b; _state[i + 2] = _c; _state[i + 3] = _d;
                _state[i + 4] = _e; _state[i + 5] = _f; _state[i + 6] = _g; _state[i + 7] = _h;
            }
            Shuffle();
            _count = 0x100;
        }

        private void RngStep(ulong mix, ref int m, ref int m2, ref int r)
        {
            ulong x = _state[m];
            _aa = mix + _state[m2++];
            ulong y = _state[(x >> 3) & 0xFF] + _aa + _bb;
            _state[m++] = y;
            _entropy[r++] = _bb = _state[(y >> 11) & 0xFF] + x;
        }

        private void Shuffle()
        {
            int m1 = 0, r = 0, mend = 0x80, m2 = 0x80;
            _bb += ++_cc;
            while (m1 < mend)
            {
                RngStep(~(_aa ^ (_aa << 21)), ref m1, ref m2, ref r);
                RngStep(_aa ^ (_aa >> 5), ref m1, ref m2, ref r);
                RngStep(_aa ^ (_aa << 12), ref m1, ref m2, ref r);
                RngStep(_aa ^ (_aa >> 33), ref m1, ref m2, ref r);
            }
            m2 = 0;
            while (m2 < mend)
            {
                RngStep(~(_aa ^ (_aa << 21)), ref m1, ref m2, ref r);
                RngStep(_aa ^ (_aa >> 5), ref m1, ref m2, ref r);
                RngStep(_aa ^ (_aa << 12), ref m1, ref m2, ref r);
                RngStep(_aa ^ (_aa >> 33), ref m1, ref m2, ref r);
            }
        }

        internal uint NextUInt32()
        {
            if (_count-- == 0)
            {
                Shuffle();
                _count = 0xFF;
            }
            ulong num = _entropy[_count];
            return (uint)num ^ (uint)(num >> 32);
        }
    }
}
