// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// DxLib DXA8 (ref ArcFormats/DxLib/ArcDX8.cs, DxKey.cs, HuffmanDecoder.cs)
public sealed class DxLibDxa8ArchiveFormat()
    : ClassicArchive("archive.dxlib.dxa8", "DxLib DXA8", "DxLib", ".dxa", ".hud", ".usi", ".med", ".dat", ".bin", ".bcx", ".wolf")
{
    private static readonly Lazy<string[]> OptionalKeys = new(LoadOptionalKeys);

    private static string[] LoadOptionalKeys()
    {
        using var doc = Wave2.TryLoadEmbeddedJson("GalForge.Wave1Schemes.json");
        if (doc is null || !doc.RootElement.TryGetProperty("DXA8", out var node)) return [];
        var list = new List<string>();
        if (node.ValueKind == JsonValueKind.Array)
            foreach (var e in node.EnumerateArray())
                if (e.ValueKind == JsonValueKind.String && e.GetString() is { Length: > 0 } k) list.Add(k);
        if (node.ValueKind == JsonValueKind.Object)
            foreach (var prop in node.EnumerateObject())
                if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { Length: > 0 } k) list.Add(k);
        return [.. list];
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("DX\x08\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 0x40 || !Magic(s, "DX\x08\0"u8)) return false;
        long indexSize = s.ReadUInt32LE(4);
        long indexOff = Wave2.I64At(s, 0x10);
        long fileTable = Wave2.I64At(s, 0x18);
        long dirTable = Wave2.I64At(s, 0x20);
        return indexOff >= 0x31 && indexOff < s.Length && fileTable >= 0 && dirTable >= 0 &&
               fileTable < indexSize && dirTable < indexSize;
    }

    protected override bool HasProtection(string name, IBinarySource source) =>
        source.Length >= 0x30 && (source.ReadUInt32LE(0x2C) & 1) == 0;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long indexSize = s.ReadUInt32LE(4);
        long baseOff = Wave2.I64At(s, 8);
        long indexOff = Wave2.I64At(s, 0x10);
        long fileTable = Wave2.I64At(s, 0x18);
        long dirTable = Wave2.I64At(s, 0x20);
        int codePage = unchecked((int)s.ReadUInt32LE(0x28));
        uint flags = s.ReadUInt32LE(0x2C);
        byte huffmanKb = s.ReadUInt8(0x30);
        bool encrypted = (flags & 1) == 0;
        bool headUnpacked = (flags & 2) != 0;

        byte[] rawIndex = Bytes(s, indexOff, checked(s.Length - indexOff), c.Limits.MaxIndexBytes);
        string? password = null;
        byte[] index;
        if (encrypted)
        {
            string? explicitKey = Key(c, "dx_key");
            if (explicitKey is not null)
            {
                if (!TryDecodeHeader(rawIndex, headUnpacked, explicitKey, fileTable, dirTable, codePage, c.Limits.MaxIndexBytes, out index))
                    throw Protected(false, "dx_key");
                password = explicitKey;
            }
            else
            {
                index = [];
                foreach (string candidate in OptionalKeys.Value)
                {
                    if (TryDecodeHeader(rawIndex, headUnpacked, candidate, fileTable, dirTable, codePage, c.Limits.MaxIndexBytes, out index))
                    {
                        password = candidate;
                        break;
                    }
                }
                if (password is null) throw Protected(true, "dx_key");
            }
        }
        else
        {
            index = headUnpacked ? rawIndex : DecodeCompressed(rawIndex, c.Limits.MaxIndexBytes);
        }

        var enc = GetEncoding(codePage);
        var items = new List<Item>();
        var visited = new HashSet<long>();
        ReadDir(s, index, baseOff, fileTable, dirTable, 0, "", huffmanKb, password, codePage, enc, visited, items, c);
        Require(items.Count > 0 && indexSize > 0);
        return items;
    }

    private static Encoding GetEncoding(int codePage)
    {
        try { return codePage == 932 ? Sjis : Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback); }
        catch (ArgumentException) { return Sjis; }
    }

    private static bool TryDecodeHeader(byte[] raw, bool headUnpacked, string password, long fileTable, long dirTable, int codePage, long maxBytes, out byte[] decoded)
    {
        decoded = [];
        try
        {
            var buf = (byte[])raw.Clone();
            byte[] key = DeriveKey8(GetEncoding(codePage).GetBytes(password));
            XorAt(buf, 0, key);
            decoded = headUnpacked ? buf : DecodeCompressed(buf, maxBytes);
            if (decoded.Length < 32 || dirTable < 0 || dirTable + 32 > decoded.Length || fileTable < 0 || fileTable >= decoded.Length)
                return false;
            long dirNameOff = Wave2.I64(decoded, (int)dirTable);
            long parentOff = Wave2.I64(decoded, (int)dirTable + 8);
            long fileCount = Wave2.I64(decoded, (int)dirTable + 16);
            long filesOff = Wave2.I64(decoded, (int)dirTable + 24);
            if (parentOff != -1 || dirNameOff < -1 || fileCount < 0 || filesOff < 0 ||
                fileTable < 0 || fileTable > decoded.Length)
            {
                return false;
            }
            long tableStart = fileTable + filesOff;
            if (tableStart < fileTable || tableStart > decoded.Length)
                return false;
            return fileCount <= (decoded.Length - tableStart) / 0x48L;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
        {
            return false;
        }
    }

    private static byte[] DecodeCompressed(byte[] buf, long maxBytes) =>
        DxUnpackLz(DxHuffmanUnpack(buf, maxBytes), maxBytes);

    private const int MaxDirDepth = 64;
    private const int MaxVisitedDirs = 4096;

    private sealed class DxaDirFrame(long relDir, string root, long cur, int remaining, int depth)
    {
        public long RelDir { get; } = relDir;
        public string Root { get; } = root;
        public long Cur { get; set; } = cur;
        public int Remaining { get; set; } = remaining;
        public int Depth { get; } = depth;
    }

    private static void ReadDir(IBinarySource s, byte[] index, long baseOff, long fileTable, long dirTable,
        long rootRelDir, string initialRoot, byte huffmanKb, string? password, int codePage, Encoding enc,
        HashSet<long> visited, List<Item> items, OperationContext c)
    {
        long pathBytes = 0;
        DxaDirFrame LoadFrame(long relDir, string parentRoot, int depth)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(depth <= MaxDirDepth, "DXA8 directory nesting depth exceeded.");
            Require(visited.Add(relDir) && visited.Count <= MaxVisitedDirs, "Cyclic or excessive DXA8 directory table.");
            int dp = Size(checked(dirTable + relDir), index.Length);
            Require(index.Length - dp >= 32);
            long dirNameOff = Wave2.I64(index, dp);
            long parentOff = Wave2.I64(index, dp + 8);
            int fileCount = Size(Wave2.I64(index, dp + 16), c.Limits.MaxEntryCount);
            long filesOff = Wave2.I64(index, dp + 24);
            string root = parentRoot;
            if (dirNameOff != -1 && parentOff != -1)
            {
                int dnp = Size(checked(fileTable + dirNameOff), index.Length);
                Require(index.Length - dnp >= 8);
                string sub = ExtractName(index, Wave2.I64(index, dnp), enc);
                root = string.IsNullOrEmpty(root) ? sub : $"{root}/{sub}";
                pathBytes = checked(pathBytes + (long)root.Length * 2L);
                Size(pathBytes, c.Limits.MaxMetadataBytes);
            }
            long cur = checked(fileTable + filesOff);
            Require(fileCount == 0 || (filesOff >= 0 && cur >= 0 && index.Length - cur >= (long)fileCount * 0x48L));
            return new DxaDirFrame(relDir, root, cur, fileCount, depth);
        }

        var stack = new Stack<DxaDirFrame>();
        stack.Push(LoadFrame(rootRelDir, initialRoot, 0));
        while (stack.Count > 0)
        {
            var frame = stack.Peek();
            if (frame.Remaining == 0)
            {
                stack.Pop();
                continue;
            }
            c.CancellationToken.ThrowIfCancellationRequested();
            int p = Size(frame.Cur, index.Length);
            Require(index.Length - p >= 0x48);
            frame.Cur = checked(frame.Cur + 0x48);
            frame.Remaining--;
            long nameOff = Wave2.I64(index, p);
            uint attr = (uint)Wave2.I64(index, p + 8);
            long off = Wave2.I64(index, p + 0x28);
            if ((attr & 0x10) != 0)
            {
                Require(off != 0 && off != frame.RelDir, "Infinite DXA8 directory recursion.");
                stack.Push(LoadFrame(off, frame.Root, frame.Depth + 1));
                continue;
            }
            Size(items.Count + 1L, c.Limits.MaxEntryCount);
            long unpacked = Wave2.I64(index, p + 0x30);
            long lzSize = Wave2.I64(index, p + 0x38);
            long hufSize = Wave2.I64(index, p + 0x40);
            Require(unpacked >= 0 && lzSize >= -1 && hufSize >= -1);
            bool isLz = lzSize != -1, isHuf = hufSize != -1;
            long stored = unpacked;
            if (isHuf)
            {
                long outSize = isLz ? lzSize : unpacked;
                long window = (long)huffmanKb * 1024 * 2;
                stored = huffmanKb != 0xFF && outSize > window ? checked(hufSize + (outSize - window)) : hufSize;
            }
            else if (isLz)
            {
                stored = lzSize;
            }
            string entryName = ExtractName(index, nameOff, enc);
            string full = string.IsNullOrEmpty(frame.Root) ? entryName : $"{frame.Root}/{entryName}";
            pathBytes = checked(pathBytes + (long)full.Length * 2L);
            Size(pathBytes, c.Limits.MaxMetadataBytes);
            long absOff = checked(baseOff + off);
            Bounds(absOff, stored, s.Length);
            if (password is null && !isHuf && !isLz)
            {
                items.Add(new(full, absOff, stored));
                continue;
            }
            items.Add(new(full, absOff, stored, unpacked, ctx =>
            {
                long budget = Math.Min(ctx.Limits.MaxExtractionBytes, ctx.Limits.MaxMemoryCacheBytes);
                Size(stored, budget);
                int expected = Size(unpacked, budget);
                if (isLz) Size(lzSize, budget);
                if (isHuf) Size(hufSize, budget);
                Size(checked(stored + unpacked), ctx.Limits.MaxMemoryCacheBytes);
                byte[] buf = Bytes(s, absOff, stored, budget);
                if (password is not null)
                {
                    byte[] eKey = DeriveEntryKey8(password, full, enc);
                    XorAt(buf, unpacked, eKey);
                }
                if (isHuf)
                {
                    int hLen = Size(hufSize, buf.Length);
                    long outSize = isLz ? lzSize : unpacked;
                    byte[] part = DxHuffmanUnpack(buf[..hLen], budget);
                    int win = huffmanKb * 1024;
                    if (huffmanKb != 0xFF && outSize > win * 2L)
                    {
                        int fullLen = Size(outSize, budget);
                        Require(part.Length == win * 2, "DXA8 Huffman window size mismatch.");
                        Require(buf.Length - hLen == fullLen - win * 2, "DXA8 Huffman middle span mismatch.");
                        var fullBuf = new byte[fullLen];
                        part.AsSpan(0, win).CopyTo(fullBuf);
                        part.AsSpan(win, win).CopyTo(fullBuf.AsSpan(fullBuf.Length - win));
                        buf.AsSpan(hLen, fullBuf.Length - win * 2).CopyTo(fullBuf.AsSpan(win));
                        buf = fullBuf;
                    }
                    else
                    {
                        Require(part.Length == outSize, "DXA8 Huffman decoded length mismatch.");
                        buf = part;
                    }
                }
                byte[] decoded = isLz ? DxUnpackLz(buf, budget) : buf;
                Require(decoded.Length == expected, "DXA8 decoded length mismatch.");
                return decoded;
            }));
        }
    }

    private static string ExtractName(byte[] index, long tableOff, Encoding enc)
    {
        int p = Size(tableOff, index.Length);
        Require(p + 2 <= index.Length);
        int nameAt = checked(p + U16(index, p) * 4 + 4);
        Require(nameAt < index.Length);
        int end = index.AsSpan(nameAt).IndexOf((byte)0);
        Require(end > 0);
        return enc.GetString(index, nameAt, end);
    }

    private static byte[] DeriveEntryKey8(string password, string name, Encoding enc)
    {
        string[] parts = name.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        var sb = new StringBuilder(password);
        for (int i = parts.Length - 1; i >= 0; i--) sb.Append(parts[i].ToUpperInvariant());
        return DeriveKey8(enc.GetBytes(sb.ToString()));
    }

    private static byte[] DeriveKey8(byte[] keyword)
    {
        if (keyword.Length < 4)
        {
            int old = keyword.Length;
            Array.Resize(ref keyword, old + 8);
            "DXLIBARC"u8.CopyTo(keyword.AsSpan(old));
        }
        var odd = new byte[(keyword.Length + 1) / 2];
        var even = new byte[keyword.Length / 2];
        int oi = 0, ei = 0;
        for (int i = 0; i < keyword.Length; i++)
            if ((i & 1) == 0) odd[oi++] = keyword[i]; else even[ei++] = keyword[i];
        uint c0 = Wave2.Crc32(odd.AsSpan(0, oi)), c1 = Wave2.Crc32(even.AsSpan(0, ei));
        return [(byte)c0, (byte)(c0 >> 8), (byte)(c0 >> 16), (byte)(c0 >> 24),
                (byte)c1, (byte)(c1 >> 8), (byte)(c1 >> 16)];
    }

    private static void XorAt(byte[] data, long offset, byte[] key)
    {
        if (key.Length == 0) return;
        int kp = (int)(offset % key.Length);
        for (int i = 0; i < data.Length; i++)
        {
            data[i] ^= key[kp++];
            if (kp == key.Length) kp = 0;
        }
    }

    private static byte[] DxUnpackLz(byte[] src, long maxBytes)
    {
        Require(src.Length >= 9, "Truncated DX LZ stream.");
        int unpacked = Size(U32(src, 0), maxBytes);
        int remaining = checked(I32(src, 4) - 9);
        Require(remaining >= 0 && remaining <= src.Length - 9, "Invalid DX LZ length.");
        var output = new byte[unpacked];
        byte ctl = src[8];
        int sp = 9, dst = 0;
        while (remaining > 0 && dst < output.Length)
        {
            byte b = src[sp++]; remaining--;
            if (b != ctl) { output[dst++] = b; continue; }
            Require(remaining > 0);
            b = src[sp++]; remaining--;
            if (b == ctl) { output[dst++] = b; continue; }
            if (b > ctl) b--;
            int count = b >> 3;
            if ((b & 4) != 0)
            {
                Require(remaining > 0);
                count |= src[sp++] << 5;
                remaining--;
            }
            count += 4;
            int off;
            switch (b & 3)
            {
                case 0: Require(remaining >= 1); off = src[sp++]; remaining--; break;
                case 1: Require(remaining >= 2); off = U16(src, sp); sp += 2; remaining -= 2; break;
                case 2: Require(remaining >= 3); off = U16(src, sp) | (src[sp + 2] << 16); sp += 3; remaining -= 3; break;
                default: throw new InvalidDataException("Invalid DX LZ offset mode.");
            }
            off++;
            Require(off <= dst && count <= output.Length - dst, "DX LZ back-ref out of bounds.");
            for (int k = 0; k < count; k++) output[dst + k] = output[dst - off + k];
            dst += count;
        }
        Require(dst == output.Length, "Truncated DX LZ stream.");
        return output;
    }

    private static byte[] DxHuffmanUnpack(byte[] src, long maxBytes)
    {
        int mSrc = 0, bitCount = 0;
        byte mBits = 0;
        ulong readBytes = 0;
        byte readBits = 0;
        ulong GetBits(int n)
        {
            ulong val = 0;
            for (int i = 0; i < n; i++)
            {
                if (bitCount == 0)
                {
                    Require(mSrc < src.Length, "Truncated DXA8 Huffman header.");
                    mBits = src[mSrc++];
                    bitCount = 8;
                }
                val |= ((ulong)((mBits >> (7 - readBits)) & 1)) << (n - 1 - i);
                bitCount--;
                if (++readBits == 8) { readBits = 0; readBytes++; }
            }
            return val;
        }
        int sizeA = (int)GetBits(6) + 1;
        ulong origSize = GetBits(sizeA);
        int sizeB = (int)GetBits(6) + 1;
        ulong compSize = GetBits(sizeB);
        var weights = new ulong[256];
        for (int i = 0; i < 256; i++)
        {
            int bitNum = ((int)GetBits(3) + 1) * 2;
            ulong minus = GetBits(1);
            ushort delta = (ushort)GetBits(bitNum);
            weights[i] = i == 0 ? delta : (ushort)(minus == 1 ? weights[i - 1] - delta : weights[i - 1] + delta);
        }
        ulong headerSize = readBytes + (readBits != 0 ? 1UL : 0UL);
        Require(compSize <= (ulong)src.Length && headerSize == (ulong)src.Length - compSize, "DXA8 Huffman size mismatch.");
        if (origSize > (ulong)maxBytes || origSize > (ulong)Array.MaxLength)
            throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, $"Size {origSize} exceeds the configured limit.");
        int outLen = (int)origSize;
        int compLen = Size((long)compSize, src.Length);
        var weight = new ulong[511];
        var parent = new int[511];
        var child0 = new int[511];
        var child1 = new int[511];
        var index = new int[511];
        Array.Fill(parent, -1);
        Array.Fill(child0, -1);
        Array.Fill(child1, -1);
        for (int i = 0; i < 256; i++) weight[i] = weights[i];
        int nodeNum = 256, dataNum = 256;
        while (dataNum > 1)
        {
            int m1 = -1, m2 = -1, idx = 0;
            for (int i = 0; i < dataNum; idx++)
            {
                if (parent[idx] != -1) continue;
                i++;
                if (m1 == -1 || weight[m1] > weight[idx]) { m2 = m1; m1 = idx; }
                else if (m2 == -1 || weight[m2] > weight[idx]) { m2 = idx; }
            }
            weight[nodeNum] = weight[m1] + weight[m2];
            child0[nodeNum] = m1; child1[nodeNum] = m2;
            index[m1] = 0; index[m2] = 1;
            parent[m1] = nodeNum; parent[m2] = nodeNum;
            nodeNum++; dataNum--;
        }
        var bitLen = new int[510];
        var bitCode = new ushort[510];
        var scratch = new byte[32];
        for (int i = 0; i < 510; i++)
        {
            int ti = 0, tc = 0;
            scratch[0] = 0;
            for (int j = i; parent[j] != -1; j = parent[j])
            {
                if (tc == 8) { tc = 0; scratch[++ti] = 0; }
                scratch[ti] = (byte)((scratch[ti] << 1) | index[j]);
                tc++;
                bitLen[i]++;
            }
            if (bitLen[i] <= 9)
            {
                int bc = 0, code = 0;
                while (ti >= 0)
                {
                    if (bc <= 9) code |= (scratch[ti] & 1) << bc;
                    scratch[ti] >>= 1;
                    if (--tc == 0) { ti--; tc = 8; }
                    bc++;
                }
                bitCode[i] = (ushort)code;
            }
        }
        var lut = new int[512];
        Array.Fill(lut, -1);
        for (int i = 0; i < 512; i++)
        {
            for (int j = 0; j < 510; j++)
            {
                int bl = bitLen[j];
                if (bl is < 1 or > 9) continue;
                int mask = (1 << bl) - 1;
                if ((i & mask) == (bitCode[j] & mask)) { lut[i] = j; break; }
            }
        }
        var comp = new byte[compLen + 2];
        src.AsSpan((int)headerSize, compLen).CopyTo(comp);
        var output = new byte[outLen];
        int pByte = 0, pBit = 0, bits = compLen > 0 ? comp[0] : 0;
        for (int o = 0; o < outLen; o++)
        {
            int node;
            if (outLen < 17 || o >= outLen - 17)
            {
                node = 510;
            }
            else
            {
                if (pBit == 8) { Require(++pByte < compLen); bits = comp[pByte]; pBit = 0; }
                bits = (bits | (comp[pByte + 1] << (8 - pBit))) & 0x1FF;
                node = lut[bits];
                Require(node >= 0, "Invalid DXA8 Huffman code.");
                pBit += bitLen[node];
                if (pBit >= 16) { pByte += 2; pBit -= 16; Require(pByte < comp.Length); bits = comp[pByte] >> pBit; }
                else if (pBit >= 8) { pByte++; pBit -= 8; Require(pByte < comp.Length); bits = comp[pByte] >> pBit; }
                else bits >>= bitLen[node];
            }
            while (node > 255)
            {
                if (pBit == 8) { Require(++pByte < compLen); bits = comp[pByte]; pBit = 0; }
                int branch = bits & 1;
                bits >>= 1; pBit++;
                node = branch == 0 ? child0[node] : child1[node];
                Require(node >= 0, "Invalid DXA8 Huffman tree traversal.");
            }
            output[o] = (byte)node;
        }
        return output;
    }
}

// DxLib MED ('MD', optional caller-supplied script key; Wave6Schemes "MED" loaded for scheme count)
public sealed class DxLibMedArchiveFormat()
    : ClassicArchive("archive.dxlib.med", "DxLib MED", "DxLib", ".med", ".dat")
{
    private static readonly Wave6Schemes.SchemeCache<int> BundledScriptKeyCount = Wave6Schemes.CreateCache(() => Wave6Schemes.GetObjectValues("MED", "KnownSchemes").Count);

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("MD"u8);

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
