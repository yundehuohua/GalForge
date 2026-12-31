// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// FC01/ImageTIL.cs, ImageWM2.cs, ImageWMK.cs
using System.Security.Cryptography;

namespace GalForge.Engines.Classic;

// F&C Co. FC01 MRG (ref ArcFormats/FC01/ArcMRG.cs)
public sealed class Fc01MrgArchiveFormat()
    : ClassicArchive("archive.fc01.mrg", "F&C FC01 MRG", "F&C Co.", ".mrg")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("MRG\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 0x50 || !Magic(s, "MRG\0"u8)) return false;
        int k1 = s.ReadUInt16LE(4), k2 = s.ReadUInt16LE(6);
        if (k2 >= 2 || (k2 != 0 && k1 == 0)) return false;
        long indexEnd = s.ReadUInt32LE(8), count = s.ReadUInt32LE(12);
        long indexSize = indexEnd - 0x10;
        return count > 0 && count <= limits.MaxEntryCount &&
               indexSize >= (count + 1) * 0x20 && indexEnd <= s.Length && s.Length <= uint.MaxValue;
    }

    private static byte? GuessKey(byte[] index, uint fileSize)
    {
        if (index.Length < 4) return null;
        byte v = Wave2.RotL8(index[^1], 1);
        byte key = (byte)(v ^ (fileSize >> 24));
        int remaining = 1;
        uint last = (byte)(v ^ key);
        for (int i = index.Length - 2; i >= index.Length - 4; i--)
        {
            key -= (byte)++remaining;
            v = Wave2.RotL8(index[i], 1);
            last = (last << 8) | (uint)(v ^ key);
        }
        if (last != fileSize) return null;
        while (remaining++ < index.Length) key -= (byte)remaining;
        return key;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(12), c.Limits.MaxEntryCount);
        int indexSize = Size((long)s.ReadUInt32LE(8) - 0x10, c.Limits.MaxIndexBytes);
        Require(indexSize >= checked((count + 1) * 0x20));
        byte[] index = Bytes(s, 0x10, indexSize, c.Limits.MaxIndexBytes);
        byte key = GuessKey(index, (uint)s.Length) ?? throw new InvalidDataException("Invalid FC01 MRG index key.");
        int rem = index.Length;
        for (int i = 0; i < index.Length; i++)
        {
            index[i] = (byte)(Wave2.RotL8(index[i], 1) ^ key);
            key += (byte)rem--;
        }
        long nextOff = U32(index, 0x1C);
        for (int i = 0, p = 0; i < count; i++, p += 0x20)
        {
            string entryName = Name(index.AsSpan(p, 0x0E));
            long off = nextOff;
            nextOff = U32(index, p + 0x3C);
            long size = nextOff - off;
            long unpacked = U32(index, p + 0x0E);
            int method = index[p + 0x12];
            Require(off >= 0x10L + index.Length && size >= 0);
            Bounds(off, size, s.Length);
            if (method == 0 || method > 3)
            {
                yield return new(entryName, off, size);
                continue;
            }
            yield return new(entryName, off, size, unpacked, ctx =>
            {
                long budget = Math.Min(ctx.Limits.MaxExtractionBytes, ctx.Limits.MaxMemoryCacheBytes);
                Size(size, budget);
                int expected = Size(unpacked, budget);
                Size(checked(size + unpacked), ctx.Limits.MaxMemoryCacheBytes);
                byte[] data = Bytes(s, off, size, budget);
                if (method >= 2)
                {
                    if (data.Length < 0x108)
                    {
                        Require(data.Length == expected, "Truncated MRG range-coded stream.");
                        return data;
                    }
                    data = RangeDecode(data, budget);
                }
                byte[] decoded = method < 3 ? MrgLzss(data, expected) : data;
                Require(decoded.Length == expected, "MRG decoded length mismatch.");
                return decoded;
            });
        }
    }

    private static byte[] MrgLzss(byte[] input, int unpacked)
    {
        Require(unpacked >= 0);
        var output = new byte[unpacked];
        var frame = new byte[0x1000];
        int src = 0, dst = 0, framePos = 0xFEE;
        while (src < input.Length && dst < output.Length)
        {
            int ctl = input[src++];
            for (int bit = 1; bit != 0x100 && src < input.Length && dst < output.Length; bit <<= 1)
            {
                if ((ctl & bit) != 0)
                {
                    byte b = input[src++];
                    frame[framePos] = b;
                    framePos = (framePos + 1) & 0xFFF;
                    output[dst++] = b;
                }
                else
                {
                    Require(input.Length - src >= 2, "Truncated MRG LZSS stream.");
                    int offset = U16(input, src);
                    src += 2;
                    int count = (offset >> 12) + 3;
                    for (int k = 0; k < count && dst < output.Length; k++)
                    {
                        byte v = frame[offset & 0xFFF];
                        offset++;
                        frame[framePos] = v;
                        framePos = (framePos + 1) & 0xFFF;
                        output[dst++] = v;
                    }
                }
            }
        }
        Require(dst == output.Length, "Truncated MRG LZSS stream.");
        return output;
    }

    private static byte[] RangeDecode(byte[] input, long budget)
    {
        Require(input.Length >= 0x108, "Truncated MRG range-coded stream.");
        int unpacked = Size(U32(input, 0) ^ U32(input, 0x104), budget);
        var output = new byte[unpacked];
        var freq = new ushort[0x200];
        var sym = new byte[0xFF00];
        uint total = 0;
        int src = 4, t = 0;
        for (int i = 0; i < 0x100; i++)
        {
            byte c = input[src++];
            freq[i * 2] = (ushort)total;
            freq[i * 2 + 1] = c;
            total += c;
            Require(t + c <= sym.Length && total <= 0x10000);
            for (int j = 0; j < c; j++) sym[t++] = (byte)i;
        }
        Require(total > 0);
        uint d = (total - 1) >> 8, mask = 0xFF;
        while (d > 0) { d >>= 1; mask = (mask << 1) | 1; }
        uint scale = 0x10000u / total;
        uint b = 0, cRange = 0xFFFFFFFFu;
        uint a = BinaryPrimitives.ReadUInt32BigEndian(input.AsSpan(src));
        src += 4;
        int dst = 0;
        while (dst < output.Length)
        {
            cRange = ((cRange >> 8) * scale) >> 8;
            Require(cRange > 0);
            uint v = (a - b) / cRange;
            Require(v < total);
            byte symbol = sym[v];
            output[dst++] = symbol;
            b += freq[symbol * 2] * cRange;
            cRange *= freq[symbol * 2 + 1];
            while (((cRange + b) ^ b) < 0x01000000u)
            {
                if (src >= input.Length)
                {
                    Require(dst == output.Length, "Truncated MRG range-coded stream.");
                    return output;
                }
                a = (a << 8) | input[src++];
                b <<= 8;
                cRange <<= 8;
            }
            while (cRange <= mask)
            {
                if (src >= input.Length)
                {
                    Require(dst == output.Length, "Truncated MRG range-coded stream.");
                    return output;
                }
                cRange = (~b & mask) << 8;
                a = (a << 8) | input[src++];
                b <<= 8;
            }
        }
        Require(dst == output.Length, "Truncated MRG range-coded stream.");
        return output;
    }
}

// F&C Co. MRG0 ('mrg0')
public sealed class Fc01Mrg0ArchiveFormat()
    : ClassicArchive("archive.fc01.mrg0", "F&C MRG0", "F&C Co.", ".mrg", ".mrg0")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("mrg0"u8);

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

// FC01 / AGSI PAK (plain 'PACK' or rotated header + MT19937 index + optional DES-ECB via Wave6Schemes "PAK/AGSI")
public sealed class Fc01AgsiPakArchiveFormat()
    : ClassicArchive("archive.fc01.agsipak", "FC01 AGSI PAK", "F&C Co. / AGSI", ".pak")
{
    private static readonly Wave6Schemes.SchemeCache<Dictionary<string, List<byte[]>>> KnownKeysByArchive = Wave6Schemes.CreateCache(LoadKnownKeys);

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

// FC01 SCXA ('SCXA')
public sealed class Fc01ScxaArchiveFormat()
    : ClassicArchive("archive.fc01.scxa", "FC01 SCXA", "F&C Co.", ".scx", ".bin", ".dat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("SCXA"u8);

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

public sealed class Fc01TilImageDecoder() : ClassicImage("image.fc01.til", "FC01 TIL", "F&C", ".til")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("TIL0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x14 || s.Length < 0x14 || !Magic(s, "TIL0"u8)) return false;
        int w = s.ReadInt32LE(4), h = s.ReadInt32LE(8), tw = s.ReadInt32LE(0x0C), th = s.ReadInt32LE(0x10);
        return w > 0 && h > 0 && tw > 0 && th > 0 && w >= tw && h >= th;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, 0x14, c.Limits.MaxMetadataBytes, c.CancellationToken);
        int w = I32(h, 4), ht = I32(h, 8), tw = I32(h, 0x0C), th = I32(h, 0x10);
        Require(tw > 0 && th > 0 && w % tw == 0 && ht % th == 0);
        int stride = w * 4;
        byte[] bgra = new byte[Pixels(w, ht, c.Limits)];
        int cols = w / tw, rows = ht / th;
        long pos = 0x14;
        for (int ty = 0; ty < rows; ty++)
        for (int tx = 0; tx < cols; tx++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            for (int y = 0; y < th; y++)
            {
                Bounds(pos, 8, s.Length);
                uint lineLen = s.ReadUInt32LE(pos);
                int hasData = s.ReadInt32LE(pos + 4);
                Require(lineLen >= 8);
                Bounds(pos, lineLen, s.Length);
                if (hasData != 0)
                {
                    Bounds(pos + 8, 8, s.Length);
                    int offPx = checked(s.ReadInt32LE(pos + 8) * 4);
                    int lenPx = checked(s.ReadInt32LE(pos + 12) * 4);
                    Bounds(offPx, lenPx, tw * 4);
                    Require(16L + lenPx <= lineLen);
                    int dst = (ty * th + y) * stride + tx * tw * 4 + offPx;
                    Bounds(dst, lenPx, bgra.Length);
                    byte[] seg = Bytes(s, pos + 16, lenPx, bgra.Length, c.CancellationToken);
                    Buffer.BlockCopy(seg, 0, bgra, dst, lenPx);
                }
                pos = checked(pos + lineLen);
            }
        }
        ClassicWave4Helper.BgraToRgbaInPlace(bgra);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, ht, bgra)]));
    }
}

public sealed class Fc01Wm2ImageDecoder() : ClassicImage("image.fc01.wm2", "FC01 WM2", "F&C", ".wm2")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x302E32]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 12 || s.Length < 12 || s.ReadUInt32LE(0) != 0x302E32) return false;
        uint w = s.ReadUInt32LE(4), h = s.ReadUInt32LE(8);
        return w is > 0 and <= 0x8000 && h is > 0 and <= 0x8000 && 12L + h * 16L <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = (int)s.ReadUInt32LE(4), h = (int)s.ReadUInt32LE(8);
        Pixels(w, h, c.Limits);
        byte[] gray = new byte[checked(w * h)];
        byte[] table = Bytes(s, 12, checked(h * 16), c.Limits.MaxIndexBytes, c.CancellationToken);
        long dataPos = 12L + h * 16L;
        for (int y = 0; y < h; y++)
        {
            if (I32(table, y * 16) == 0) continue;
            int xOff = I32(table, y * 16 + 4);
            int len = I32(table, y * 16 + 8);
            int relPos = I32(table, y * 16 + 12);
            Require(relPos >= 0);
            Bounds(xOff, len, w);
            byte[] seg = Bytes(s, dataPos + relPos, len, gray.Length, c.CancellationToken);
            Buffer.BlockCopy(seg, 0, gray, y * w + xOff, len);
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, ClassicWave4Helper.Gray8ToRgba(gray, w, h, w))]));
    }
}

public sealed class Fc01WmkImageDecoder() : ClassicImage("image.fc01.wmk", "FC01 WMK", "F&C", ".wmk")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || limits.MaxProbeBytes < 8 || s.Length < 0x11) return false;
        uint w = s.ReadUInt32LE(0), h = s.ReadUInt32LE(4);
        return w > 0 && h > 0 && (long)w * h + 0x10 == s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = (int)s.ReadUInt32LE(0), h = (int)s.ReadUInt32LE(4);
        Pixels(w, h, c.Limits);
        byte[] gray = Bytes(s, 8, checked(w * h), c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, ClassicWave4Helper.Gray8ToRgba(gray, w, h, w))]));
    }
}
