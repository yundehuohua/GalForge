// Format references (MIT): GARbro-Mod ArcFormats/Littlewitch/ArcDAT.cs & MD5.cs (morkt).
using System.Numerics;

namespace GalForge.Engines.Classic;

internal sealed class LittlewitchRepiPackArchive()
    : ClassicArchive("archive.littlewitch.repipack", "Littlewitch RepiPack", "Littlewitch", ".dat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("RepiPack"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x18 || l.MaxProbeBytes < 0x14 || !Magic(s, "RepiPack"u8)) return false;
        int version = s.ReadInt32LE(8);
        if (version is not (2 or 3 or 5)) return false;
        uint nameLen = s.ReadUInt32LE(0x0C);
        return nameLen >= 4 && 0x14L + nameLen <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int version = s.ReadInt32LE(8);
        Require(version is 2 or 3 or 5, $"Unsupported RepiPack version {version}.");
        uint nameLen = s.ReadUInt32LE(0x0C);
        Require(nameLen >= 4 && 0x14L + nameLen <= s.Length, "Invalid RepiPack header.");

        uint rawNameKey = s.ReadUInt32LE(0x10);
        uint[]? key = ResolveKey(name, rawNameKey, c);
        if (key is null)
            throw Protected(missing: true, "repipack_key");

        long countPos = 0x10L + nameLen;
        Bounds(countPos, 4, s.Length);
        int count = Size(s.ReadInt32LE(countPos), c.Limits.MaxEntryCount);
        Require(count > 0, "Empty RepiPack archive.");

        long indexPos = countPos + 4;
        if (version == 5)
            return ReadV5(s, indexPos, count, key, c);
        return ReadV2(s, indexPos, count, key, c);
    }

    private IEnumerable<Item> ReadV2(IBinarySource s, long indexPos, int count, uint[] key, OperationContext c)
    {
        long indexBytes = Size((long)count * 0x50L, c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, indexPos, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        var items = new List<Item>(count);

        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int pos = i * 0x50;
            DecryptData(index, pos, 0x50, key[2], key[1]);
            string rawName = Wave7Batch4Helper.ReadCString(index.AsSpan(pos, 0x40));
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safePath),
                "Invalid RepiPack entry path.");
            long offset = U32(index, pos + 0x40);
            uint unpacked = U32(index, pos + 0x44);
            uint size = U32(index, pos + 0x48);
            int mode = I32(index, pos + 0x4C);
            Bounds(offset, size, s.Length);
            bool isPacked = size != unpacked;

            items.Add(new Item(safePath, offset, size, unpacked,
                ctx => ExtractEntry(s, safePath, offset, size, unpacked, mode, isPacked, key, ctx)));
        }
        return items;
    }

    private IEnumerable<Item> ReadV5(IBinarySource s, long indexPos, int count, uint[] key, OperationContext c)
    {
        long indexBytes = Size((long)count * 0x20L, c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, indexPos, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        Dictionary<string, string> knownNames = BuildKnownNameMap(Key(c, "repipack_names"));
        var items = new List<Item>(count);

        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int pos = i * 0x20;
            DecryptData(index, pos, 0x20, key[2], key[1]);
            string hashHex = Convert.ToHexStringLower(index.AsSpan(pos, 16));
            long offset = U32(index, pos + 0x10);
            uint size = U32(index, pos + 0x14);
            uint unpacked = U32(index, pos + 0x18);
            Bounds(offset, size, s.Length);
            bool isPacked = size != unpacked;

            if (knownNames.TryGetValue(hashHex, out string? resolved) &&
                Wave6Batch4Helper.TryNormalizeRelativePath(resolved, out string safeName))
            {
                items.Add(new Item(safeName, offset, size, unpacked,
                    ctx => ExtractEntry(s, safeName, offset, size, unpacked, -1, isPacked, key, ctx)));
            }
            else
            {
                items.Add(new Item(hashHex, offset, size, unpacked));
            }
        }
        return items;
    }

    private static byte[] ExtractEntry(
        IBinarySource s, string entryName, long offset, uint size, uint unpacked,
        int mode, bool isPacked, uint[] legacyKey, OperationContext ctx)
    {
        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
        byte[] data = Bytes(s, offset, size, max, ctx.CancellationToken);
        if (mode == -1)
        {
            byte[] nameKey = CreateNameKey(entryName);
            int encLen = Math.Min(nameKey.Length, data.Length);
            for (int i = 0; i < encLen; i++)
                data[i] ^= nameKey[i];
        }
        else if (mode == 1)
        {
            DecryptData(data, 0, data.Length, legacyKey[2], legacyKey[1]);
        }
        else if (mode == 2)
        {
            DecryptData2(data, 0, data.Length, (byte)legacyKey[2]);
        }

        if (!isPacked) return data;
        int outLen = Size(unpacked, max);
        return Wave2.Lzss(data, outLen, fill: 0, initPos: 0xFEE, ctx.CancellationToken);
    }

    private static Dictionary<string, string> BuildKnownNameMap(string? rawList)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(rawList)) return map;
        var md5 = new RepiMd5();
        foreach (string line in rawList.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            byte[] lower = Wave6Batch4Helper.ToLowerShiftJisBytes(line);
            byte[] hash = md5.ComputeHash(lower);
            map[Convert.ToHexStringLower(hash)] = line;
        }
        return map;
    }

    private uint[]? ResolveKey(string virtualName, uint rawNameKey, OperationContext c)
    {
        string? explicitKey = Key(c, "repipack_key");
        if (!string.IsNullOrWhiteSpace(explicitKey))
        {
            if (Wave6Batch4Helper.TryParseHexBytes(explicitKey, out byte[] hex) && hex.Length == 12)
                return [U32(hex, 0), U32(hex, 4), U32(hex, 8)];
            string[] parts = explicitKey.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 3 &&
                Wave7Batch4Helper.TryParseOptionalUInt(parts[0], out uint k0) &&
                Wave7Batch4Helper.TryParseOptionalUInt(parts[1], out uint k1) &&
                Wave7Batch4Helper.TryParseOptionalUInt(parts[2], out uint k2))
                return [k0, k1, k2];
        }

        string baseName = Wave7Batch1Helper.BaseFileName(virtualName);
        byte[] nameBytes = Sjis.GetBytes(baseName);
        Span<byte> first4 = stackalloc byte[4];
        nameBytes.AsSpan(0, Math.Min(4, nameBytes.Length)).CopyTo(first4);
        uint targetKey = rawNameKey ^ BinaryPrimitives.ReadUInt32LittleEndian(first4);

        foreach (JsonElement el in Wave6Schemes.GetObjectValues("DAT/RepiPack", "KnownSchemes"))
        {
            uint[] arr = Wave6Schemes.GetUInt32Array(el);
            if (arr.Length >= 3 && arr[0] == targetKey)
                return arr;
        }
        return null;
    }

    internal static byte[] CreateNameKey(string name)
    {
        byte[] nameBytes = Wave6Batch4Helper.ToLowerShiftJisBytes(name);
        Array.Reverse(nameBytes);
        byte[] key = new byte[1024];
        var md5 = new RepiMd5();
        for (int i = 0; i < 64; i++)
        {
            int pos = i % nameBytes.Length;
            md5.Update(nameBytes, pos, nameBytes.Length - pos);
            md5.Final();
            for (int w = 0; w < 4; w++)
                BinaryPrimitives.WriteUInt32LittleEndian(key.AsSpan(i * 16 + w * 4, 4), md5.State[w]);
        }
        return key;
    }

    internal static void DecryptData(byte[] data, int pos, int length, uint key, uint seed)
    {
        for (int off = 0; off + 4 <= length; off += 4)
        {
            int p = pos + off;
            uint w = U32(data, p) ^ key;
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(p, 4), w);
            key = unchecked(key + (BitOperations.RotateLeft(w, 16) ^ seed));
        }
    }

    internal static void DecryptData2(byte[] data, int pos, int length, byte key)
    {
        for (int off = 0; off < length; off++)
        {
            byte b = data[pos + off];
            data[pos + off] = (byte)(key ^ (byte)((b >> 2) | (b << 6)));
        }
    }

    // Exact port of GARbro-Mod ArcFormats/MD5.cs where State and _bitCount persist across Final() calls.
    private sealed class RepiMd5
    {
        private static readonly byte[] Shifts = [7, 12, 17, 22, 5, 9, 14, 20, 4, 11, 16, 23, 6, 10, 15, 21];
        private static readonly uint[] Sine =
        [
            0xd76aa478, 0xe8c7b756, 0x242070db, 0xc1bdceee, 0xf57c0faf, 0x4787c62a, 0xa8304613, 0xfd469501,
            0x698098d8, 0x8b44f7af, 0xffff5bb1, 0x895cd7be, 0x6b901122, 0xfd987193, 0xa679438e, 0x49b40821,
            0xf61e2562, 0xc040b340, 0x265e5a51, 0xe9b6c7aa, 0xd62f105d, 0x02441453, 0xd8a1e681, 0xe7d3fbc8,
            0x21e1cde6, 0xc33707d6, 0xf4d50d87, 0x455a14ed, 0xa9e3e905, 0xfcefa3f8, 0x676f02d9, 0x8d2a4c8a,
            0xfffa3942, 0x8771f681, 0x6d9d6122, 0xfde5380c, 0xa4beea44, 0x4bdecfa9, 0xf6bb4b60, 0xbebfbc70,
            0x289b7ec6, 0xeaa127fa, 0xd4ef3085, 0x04881d05, 0xd9d4d039, 0xe6db99e5, 0x1fa27cf8, 0xc4ac5665,
            0xf4292244, 0x432aff97, 0xab9423a7, 0xfc93a039, 0x655b59c3, 0x8f0ccc92, 0xffeff47d, 0x85845dd1,
            0x6fa87e4f, 0xfe2ce6e0, 0xa3014314, 0x4e0811a1, 0xf7537e82, 0xbd3af235, 0x2ad7d2bb, 0xeb86d391
        ];

        public readonly uint[] State = new uint[4];
        private readonly byte[] _block = new byte[64];
        private long _bitCount;
        private int _bufPos;

        public RepiMd5() => Initialize();

        public void Initialize()
        {
            State[0] = 0x67452301;
            State[1] = 0xEFCDAB89;
            State[2] = 0x98BADCFE;
            State[3] = 0x10325476;
            _bitCount = 0;
            _bufPos = 0;
        }

        public byte[] ComputeHash(byte[] data)
        {
            Initialize();
            Update(data, 0, data.Length);
            Final();
            byte[] hash = new byte[16];
            for (int w = 0; w < 4; w++)
                BinaryPrimitives.WriteUInt32LittleEndian(hash.AsSpan(w * 4, 4), State[w]);
            return hash;
        }

        public void Update(byte[] data, int pos, int count)
        {
            _bitCount += (long)count << 3;
            if (_bufPos != 0)
            {
                int space = 64 - _bufPos;
                if (count < space)
                {
                    Buffer.BlockCopy(data, pos, _block, _bufPos, count);
                    _bufPos += count;
                    return;
                }
                Buffer.BlockCopy(data, pos, _block, _bufPos, space);
                Transform();
                pos += space;
                count -= space;
                _bufPos = 0;
            }
            while (count >= 64)
            {
                Buffer.BlockCopy(data, pos, _block, 0, 64);
                Transform();
                pos += 64;
                count -= 64;
            }
            if (count > 0)
            {
                Buffer.BlockCopy(data, pos, _block, 0, count);
                _bufPos += count;
            }
        }

        public void Final()
        {
            _block[_bufPos++] = 0x80;
            int remaining = 64 - _bufPos;
            if (remaining < 8)
            {
                Array.Clear(_block, _bufPos, remaining);
                Transform();
                _bufPos = 0;
                remaining = 64;
            }
            Array.Clear(_block, _bufPos, remaining - 8);
            BinaryPrimitives.WriteUInt32LittleEndian(_block.AsSpan(56, 4), unchecked((uint)_bitCount));
            BinaryPrimitives.WriteUInt32LittleEndian(_block.AsSpan(60, 4), unchecked((uint)(_bitCount >> 32)));
            Transform();
            _bufPos = 0;
            // _bitCount intentionally persists across Final() calls to match GARbro-Mod.
        }

        private void Transform()
        {
            Span<uint> m = stackalloc uint[16];
            for (int i = 0; i < 16; i++)
                m[i] = U32(_block, i * 4);
            uint a = State[0], b = State[1], c = State[2], d = State[3];
            for (int i = 0; i < 64; i++)
            {
                uint f;
                int g;
                if (i < 16) { f = d ^ (b & (c ^ d)); g = i; }
                else if (i < 32) { f = c ^ (d & (b ^ c)); g = (5 * i + 1) & 15; }
                else if (i < 48) { f = b ^ c ^ d; g = (3 * i + 5) & 15; }
                else { f = c ^ (b | ~d); g = (7 * i) & 15; }
                uint t = d;
                d = c;
                c = b;
                b = unchecked(b + BitOperations.RotateLeft(unchecked(a + f + m[g] + Sine[i]), Shifts[((i >> 4) << 2) | (i & 3)]));
                a = t;
            }
            State[0] = unchecked(State[0] + a);
            State[1] = unchecked(State[1] + b);
            State[2] = unchecked(State[2] + c);
            State[3] = unchecked(State[3] + d);
        }
    }
}
