// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// Circus PCK
public sealed class CircusPckArchiveFormat() : ClassicArchive("archive.circus.pck", "Circus PCK", "Circus", ".pck", ".dat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 4 + 0x48 || l.MaxProbeBytes < 8) return false;
        int count = s.ReadInt32LE(0);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexSize = (long)count * 0x48 + 4;
        if (indexSize > s.Length || indexSize > l.MaxIndexBytes) return false;
        long firstOff = s.ReadUInt32LE(4);
        long tableStart = 4L + count * 8L;
        return firstOff >= indexSize && firstOff < s.Length && firstOff == s.ReadUInt32LE(tableStart + 0x38);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0), c.Limits.MaxEntryCount);
        long tableStart = 4L + (long)count * 8L;
        byte[] table = Bytes(s, tableStart, (long)count * 0x40, c.Limits.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x40;
            string entryName = NameLenient(table.AsSpan(p, 0x38));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid Circus PCK name.");
            long off = U32(table, p + 0x38), size = U32(table, p + 0x3C);
            Bounds(off, size, s.Length);
            yield return new(entryName, off, size);
        }
    }
}

// Circus DAT archive (STRUCTURAL)
public sealed class CircusDatArchiveFormat()
    : ClassicArchive("archive.circus.dat", "Circus DAT", "Circus", ".dat")
{
    private static readonly int[] V1NameLengths = [0x24, 0x30, 0x3C];

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 16 || l.MaxProbeBytes < 16) return false;
        if (TryReadV1(s, l, default, out _)) return true;
        return TryReadV2(s, l, default, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        if (TryReadV1(s, c.Limits, c.CancellationToken, out var v1))
            return v1;
        Require(TryReadV2(s, c.Limits, c.CancellationToken, out var v2), "Invalid Circus DAT index.");
        return v2;
    }

    private static bool TryReadV1(IBinarySource s, ResourceLimits l, CancellationToken ct, out List<Item> result)
    {
        result = [];
        int rawCount = s.ReadInt32LE(0);
        if (rawCount <= 1 || rawCount > Math.Min(0xFFFFF, l.MaxEntryCount)) return false;
        foreach (int nameLen in V1NameLengths)
        {
            long indexSize = (long)(nameLen + 4) * rawCount;
            if (indexSize > l.MaxIndexBytes || 4L + indexSize > s.Length) continue;
            int count = rawCount - 1;
            byte[] index = s.ReadBytesAt(4, (int)indexSize);
            long nextOffset = U32(index, nameLen);
            if (nextOffset < 4L + indexSize || nextOffset > s.Length) continue;
            uint firstSize = U32(index, nameLen - 4);
            long secondOffset = U32(index, nameLen * 2 + 4);
            if (secondOffset - nextOffset == firstSize) continue;
            var list = new List<Item>(count);
            bool ok = true;
            for (int i = 0, p = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                string entryName = Wave6Batch1Helper.DecodeSjisOrLenient(index.AsSpan(p, nameLen));
                if (!Wave6Batch1Helper.IsCleanName(entryName)) { ok = false; break; }
                p += nameLen;
                long off = nextOffset;
                nextOffset = (i + 1 == count) ? s.Length : U32(index, p + 4 + nameLen);
                if (nextOffset < off || off < indexSize || nextOffset > s.Length) { ok = false; break; }
                list.Add(new(entryName, off, nextOffset - off));
                p += 4;
            }
            if (ok && list.Count > 0)
            {
                result = list;
                return true;
            }
        }
        return false;
    }

    private static bool TryReadV2(IBinarySource s, ResourceLimits l, CancellationToken ct, out List<Item> result)
    {
        result = [];
        if (s.Length < 16) return false;
        int count = s.ReadInt32LE(s.Length - 4);
        long startOffset = s.ReadInt32LE(s.Length - 8);
        if (count <= 1 || count > Math.Min(0xFFFFF, l.MaxEntryCount)) return false;
        long footerEnd = s.Length - 8;
        if (startOffset < 0 || startOffset >= footerEnd || footerEnd - startOffset > l.MaxIndexBytes) return false;
        byte[] index = s.ReadBytesAt(startOffset, (int)(footerEnd - startOffset));
        int p = 0;
        var list = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (p + 1 > index.Length) return false;
            int nameLen = index[p++];
            if (nameLen == 0 || nameLen > 0x40 || p + nameLen + 12 > index.Length) return false;
            string entryName = Wave6Batch1Helper.DecodeSjisOrLenient(index.AsSpan(p, nameLen));
            if (!Wave6Batch1Helper.IsCleanName(entryName)) return false;
            p += nameLen;
            long size = U32(index, p);
            p += 8;
            long off = I32(index, p);
            p += 4;
            if (off < 0 || off + size > startOffset) return false;
            list.Add(new(entryName, off, size));
        }
        if (p != index.Length || list.Count == 0) return false;
        result = list;
        return true;
    }
}

// Circus VC PAK archive (MAGIC, CP932 fullwidth VC trial/retail header)
public sealed class CircusVcPakArchiveFormat()
    : ClassicArchive("archive.circus.vcpak", "Circus VC PAK", "Circus", ".pak")
{
    private static readonly byte[] TrialSignature = [0x82, 0x75, 0x82, 0x62, 0x91, 0xCC, 0x8C, 0xB1, 0x94, 0xC5];
    private static readonly byte[] RetailSignature = [0x82, 0x75, 0x82, 0x62, 0x90, 0xBB, 0x95, 0x69, 0x94, 0xC5];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x20) return false;
        bool isTrial = Magic(s, TrialSignature);
        if (!isTrial && !Magic(s, RetailSignature)) return false;
        uint key = isTrial ? 0x38u : 0x58u;
        uint ukey = key | (key << 8) | (key << 16) | (key << 24);
        long count = s.ReadUInt32LE(0x18) ^ ukey;
        long indexSize = s.ReadUInt32LE(0x1C) ^ ukey;
        return count > 0 && count <= l.MaxEntryCount &&
               indexSize >= count * 0x10 && indexSize <= l.MaxIndexBytes &&
               0x20L + indexSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        bool isTrial = Magic(s, TrialSignature);
        byte indexKey = (byte)(isTrial ? 0x38 : 0x58);
        byte dataKey = (byte)(isTrial ? 0x25 : 0x24);
        uint ukey = (uint)(indexKey | (indexKey << 8) | (indexKey << 16) | (indexKey << 24));
        int count = Size(s.ReadUInt32LE(0x18) ^ ukey, c.Limits.MaxEntryCount);
        int indexSize = Size(s.ReadUInt32LE(0x1C) ^ ukey, c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, 0x20, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0; i < index.Length; i++) index[i] ^= indexKey;

        int indexPos = 4;
        int namesPos = checked(count * 0x10);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(indexPos + 12 <= index.Length, "Truncated VC PAK index entry.");
            int nameLen = I32(index, indexPos);
            Require(nameLen > 0 && namesPos + nameLen <= index.Length, "Invalid VC PAK name length.");
            string entryName = Wave6Batch1Helper.DecodeSjisOrLenient(index.AsSpan(namesPos, nameLen));
            Require(Wave6Batch1Helper.IsCleanName(entryName), "Invalid VC PAK entry name.");
            long off = U32(index, indexPos + 4);
            long size = U32(index, indexPos + 8);
            Bounds(off, size, s.Length);
            indexPos += 0x10;
            namesPos += nameLen + 1;

            long capOff = off, capSize = size;
            bool isCs = entryName.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
            bool isCps = entryName.EndsWith(".cps", StringComparison.OrdinalIgnoreCase);
            yield return new(entryName, capOff, capSize, null, ctx =>
            {
                byte[] data = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                for (int j = 0; j < data.Length; j++) data[j] ^= dataKey;
                if (isCs)
                {
                    for (int j = 0; j < data.Length; j++) data[j]--;
                }
                else if (isCps && data.Length >= 4)
                {
                    data = UnpackCps(data, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                }
                return data;
            });
        }
    }

    private static byte[] UnpackCps(byte[] input, long maxBytes, CancellationToken ct)
    {
        uint unpackedSize = (U32(input, 0) ^ 0x0A415FCFu) & 0x0FFFFFFFu;
        int type = input[3] >> 4;
        if (type > 3) return input;
        DecryptCps(input);
        int outLen = Size(unpackedSize, maxBytes);
        byte[] output = new byte[outLen];
        switch (type)
        {
            case 0:
                Require(4 + outLen <= input.Length, "Truncated CPS v0 stream.");
                Buffer.BlockCopy(input, 4, output, 0, outLen);
                break;
            case 1:
                UnpackCpsV1(input, output, ct);
                break;
            case 2:
                UnpackCpsV2(input, output, ct);
                break;
            case 3:
                UnpackCpsV3(input, output, ct);
                break;
        }
        return output;
    }

    private static void DecryptCps(byte[] input)
    {
        int length = input.Length;
        if (length < 0x308) return;
        input[4] ^= input[length - 1];
        const int key = 0xFF;
        length -= 8;
        int a = 8 + length - key;
        int b = 8 + length / 0x200 + key;
        (input[a], input[b]) = (input[b], input[a]);
        a = 8 + key + 2 * (length / 0x200);
        b = 8 + length - 2 * key;
        (input[a], input[b]) = (input[b], input[a]);
    }

    private static void UnpackCpsV1(byte[] input, byte[] output, CancellationToken ct)
    {
        var bits = new ReverseBitReader(input, 4);
        int dst = 0;
        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int count = bits.ReadBits(4);
            Require(count >= 0, "Truncated CPS v1 stream.");
            int flag = bits.ReadBits(1);
            Require(flag >= 0, "Truncated CPS v1 flag.");
            if (flag != 0)
            {
                for (int i = 0; i <= count && dst < output.Length; i++)
                {
                    int b = bits.ReadBits(8);
                    Require(b >= 0, "Truncated CPS v1 literal.");
                    output[dst++] = (byte)b;
                }
            }
            else
            {
                int b = bits.ReadBits(8);
                Require(b >= 0, "Truncated CPS v1 fill.");
                for (int i = 0; i < count && dst < output.Length; i++)
                    output[dst++] = (byte)b;
            }
        }
    }

    private static void UnpackCpsV2(byte[] input, byte[] output, CancellationToken ct)
    {
        Require(input.Length >= 38 && output.Length > 0, "Truncated CPS v2 header.");
        output[^1] = input[36];
        var bits = new ReverseBitReader(input, 38);
        for (int dst = 0; dst + 1 < output.Length; dst += 2)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int flag = bits.ReadBits(1);
            Require(flag >= 0, "Truncated CPS v2 flag.");
            if (flag != 0)
            {
                int hi = bits.ReadBits(8);
                int lo = bits.ReadBits(8);
                Require(hi >= 0 && lo >= 0, "Truncated CPS v2 literal.");
                output[dst + 1] = (byte)hi;
                output[dst] = (byte)lo;
            }
            else
            {
                int j = 0;
                for (; j < 30; j += 2)
                {
                    int bit = bits.ReadBits(1);
                    Require(bit >= 0, "Truncated CPS v2 palette bit.");
                    if (bit != 0) break;
                }
                output[dst] = input[4 + j];
                output[dst + 1] = input[5 + j];
            }
        }
    }

    private static void UnpackCpsV3(byte[] input, byte[] output, CancellationToken ct)
    {
        if (output.Length <= 128)
        {
            Require(4 + output.Length <= input.Length, "Truncated CPS v3 stream.");
            Buffer.BlockCopy(input, 4, output, 0, output.Length);
            return;
        }
        Require(132 <= input.Length, "Truncated CPS v3 prefix.");
        Buffer.BlockCopy(input, 4, output, 0, 128);
        int dst = 128;
        var bits = new ReverseBitReader(input, 132);
        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int flag = bits.ReadBits(1);
            Require(flag >= 0, "Truncated CPS v3 flag.");
            if (flag != 0)
            {
                int offset = bits.ReadBits(7) + 1;
                int count = bits.ReadBits(4) + 2;
                Require(offset > 0 && count > 0, "Truncated CPS v3 match.");
                if (dst + count > output.Length) count = output.Length - dst;
                Wave6Batch1Helper.CopyOverlapped(output, dst - offset, dst, count);
                dst += count;
            }
            else
            {
                int b = bits.ReadBits(8);
                Require(b >= 0, "Truncated CPS v3 literal.");
                output[dst++] = (byte)b;
            }
        }
    }

    private struct ReverseBitReader(byte[] data, int pos)
    {
        private int _pos = pos;
        private int _bits;
        private int _cached;

        internal int ReadBits(int count)
        {
            while (_cached < count)
            {
                if (_pos >= data.Length) return -1;
                _bits |= data[_pos++] << _cached;
                _cached += 8;
            }
            int value = 0;
            _cached -= count;
            while (count-- > 0)
            {
                value |= (_bits & 1) << count;
                _bits >>= 1;
            }
            return value;
        }
    }
}

// Circus VC PAC archive (STRUCTURAL)
public sealed class CircusVcPacArchiveFormat()
    : ClassicArchive("archive.circus.vcpac", "Circus VC PAC", "Circus", ".pac")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x58 || l.MaxProbeBytes < 0x58) return false;
        if (s.ReadUInt32LE(0) != 1) return false;
        int count = s.ReadInt32LE(4);
        long baseOffset = s.ReadUInt32LE(8);
        long fileSize = s.ReadUInt32LE(0xC);
        if (count <= 0 || count > l.MaxEntryCount || fileSize != s.Length) return false;
        long indexSize = (long)count * 0x38;
        if (indexSize > l.MaxIndexBytes || 0x20L + indexSize > baseOffset || baseOffset >= s.Length) return false;
        byte[] first = s.ReadBytesAt(0x20, 0x28);
        string firstName = Wave6Batch1Helper.DecodeSjisOrLenient(first.AsSpan(0, 0x20));
        if (!Wave6Batch1Helper.IsCleanName(firstName)) return false;
        long size = U32(first, 0x20), off = baseOffset + U32(first, 0x24);
        return off + size <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        long baseOffset = s.ReadUInt32LE(8);
        int indexSize = Size(checked((long)count * 0x38), c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, 0x20, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0, p = 0; i < count; i++, p += 0x38)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            string entryName = Wave6Batch1Helper.DecodeSjisOrLenient(index.AsSpan(p, 0x20));
            Require(Wave6Batch1Helper.IsCleanName(entryName), "Invalid VC PAC entry name.");
            long size = U32(index, p + 0x20);
            long off = checked(baseOffset + U32(index, p + 0x24));
            Bounds(off, size, s.Length);
            yield return new(entryName, off, size);
        }
    }
}
