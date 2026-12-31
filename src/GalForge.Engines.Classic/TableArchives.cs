using System.Security.Cryptography;

namespace GalForge.Engines.Classic;

public sealed class BgiArcArchiveFormat() : ClassicArchive("archive.bgi.arc", "BGI ARC", "BGI / Ethornell", ".arc")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [U32("Pack"u8, 0), U32("BURI"u8, 0)]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        s.Length >= 16 && (Magic(s, "PackFile    "u8) || Magic(s, "BURIKO ARC20"u8));

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        bool v2 = Magic(s, "BURIKO ARC20"u8);
        int stride = v2 ? 128 : 32, width = v2 ? 96 : 16;
        int count = Size(s.ReadUInt32LE(12), c.Limits.MaxEntryCount);
        byte[] index = Bytes(s, 16, (long)count * stride, c.Limits.MaxIndexBytes);
        for (int i = 0; i < index.Length; i += stride)
        {
            long offset = 16L + index.Length + U32(index, i + width);
            long size = U32(index, i + width + 4);
            if (size <= BgiDscCodec.BitStreamOffset || !Magic(s, "DSC FORMAT 1.00\0"u8, offset))
            {
                yield return new(Name(index.AsSpan(i, width)), offset, size);
                continue;
            }
            long unpacked = s.ReadUInt32LE(offset + 0x14);
            yield return new(
                Name(index.AsSpan(i, width)),
                offset,
                size,
                unpacked,
                Decode: ctx => DecodeDsc(s, offset, size, ctx));
        }
    }

    private static byte[] DecodeDsc(IBinarySource s, long offset, long size, OperationContext context)
    {
        byte[] packed = Bytes(s, offset, size, context.Limits.MaxMemoryCacheBytes);
        long maxOutput = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
        return BgiDscCodec.Decode(packed, maxOutput);
    }
}

public sealed class ArtemisPfsArchiveFormat() : ClassicArchive("archive.artemis.pfs", "Artemis PFS", "Artemis", ".pfs")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("pf"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        s.Length >= 11 && Magic(s, "pf"u8) && s.ReadUInt8(2) is 50 or 54 or 56;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int version = s.ReadUInt8(2) - '0';
        var index = Bytes(s, 7, s.ReadUInt32LE(3), c.Limits.MaxIndexBytes);
        byte[]? mask = version == 8 ? SHA1.HashData(index) : null;
        int p = version == 2 ? 8 : 4;
        int count = Size(U32(index, p - 4), c.Limits.MaxEntryCount);
        for (int i = 0; i < count; i++)
        {
            int n = Size(U32(index, p), 32768);
            string path;
            try { path = (version == 2 ? Sjis : Utf8).GetString(index, p + 4, n); }
            catch (DecoderFallbackException) { path = Sjis.GetString(index, p + 4, n); }
            p = checked(p + n + (version == 2 ? 16 : 8));
            long offset = U32(index, p), length = U32(index, p + 4);
            Require(offset >= 7L + index.Length);
            p += 8;
            yield return new(path, offset, length, Decode: mask == null ? null : ctx =>
            {
                var data = Bytes(s, offset, length, ctx.Limits.MaxMemoryCacheBytes);
                for (int j = 0; j < data.Length; j++) data[j] ^= mask[j % mask.Length];
                return data;
            });
        }
    }
}

public sealed class AdvHdArcArchiveFormat() : ClassicArchive("archive.advhd.arc", "WillPlus ARC", "AdvHD / WillPlus", ".arc", ".ar2")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 20) return false;
        long n = s.ReadUInt32LE(0), len = s.ReadUInt32LE(4);
        if (n < 1 || n > limits.MaxEntryCount) return false;
        if (Legacy(s, n)) return true;
        if (len < n * 12 || len + 8 > s.Length || (len & 1) != 0) return false;
        long first = s.ReadUInt32LE(8), pos = s.ReadUInt32LE(12);
        return pos + first <= s.Length - len - 8 && s.ReadUInt16LE(16) >= 32 && s.ReadUInt16LE(len + 6) == 0;
    }

    private static bool Legacy(IBinarySource s, long n) =>
        n <= 255 && s.ReadUInt8(4) is >= 32 and < 127 && s.ReadUInt8(7) == 0 &&
        s.ReadUInt32LE(8) > 0 && s.ReadUInt32LE(12) == 4 + n * 12;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(0), c.Limits.MaxEntryCount);
        if (Legacy(s, count))
        {
            var nine = TryLegacy(s, count, 9, c);
            var thirteen = nine is { Score: 3 } ? null : TryLegacy(s, count, 13, c);
            var best = nine is null ? thirteen
                : thirteen is null ? nine
                : thirteen.Value.Score > nine.Value.Score ? thirteen : nine;
            if (best is null) throw new InvalidDataException("Invalid legacy ARC directory.");
            foreach (var item in best.Value.Items) yield return item;
            yield break;
        }
        var index = Bytes(s, 8, s.ReadUInt32LE(4), c.Limits.MaxIndexBytes);
        bool isModel = Path.GetFileName(name).Contains("Model", StringComparison.Ordinal);
        int at = 0;
        for (int i = 0; i < count; i++)
        {
            long length = U32(index, at), offset = U32(index, at + 4);
            int start = at += 8;
            while (U16(index, at) != 0) at = checked(at + 2);
            string entryName = Wide.GetString(index, start, at - start);
            long absOffset = 8L + index.Length + offset;
            if (!isModel && (entryName.EndsWith(".ws2", StringComparison.OrdinalIgnoreCase) ||
                             entryName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
            {
                yield return new(entryName, absOffset, length, length, ctx =>
                {
                    byte[] data = Bytes(s, absOffset, length, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    for (int k = 0; k < data.Length; k++)
                        data[k] = Wave2.RotR8(data[k], 2);
                    return data;
                });
            }
            else if (!isModel && entryName.EndsWith(".psp", StringComparison.OrdinalIgnoreCase) && length >= 4)
            {
                Bounds(absOffset, length, s.Length);
                long unpacked = s.ReadUInt32LE(absOffset);
                yield return new(entryName, absOffset, length, unpacked, ctx =>
                {
                    byte[] packed = Bytes(s, absOffset, length, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return UnpackPulltopPsp(packed, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                });
            }
            else
            {
                yield return new(entryName, absOffset, length);
            }
            at += 2;
        }
        Require(at == index.Length);
    }

    private static byte[] UnpackPulltopPsp(byte[] packed, long maxBytes, CancellationToken ct)
    {
        Require(packed.Length >= 4, "Truncated PSP stream.");
        int unpackedSize = Size(I32(packed, 0), maxBytes);
        byte[] output = new byte[unpackedSize];
        byte[] frame = new byte[0x1000];
        int framePos = 1, src = 4, dst = 0;
        while (dst < unpackedSize)
        {
            ct.ThrowIfCancellationRequested();
            Require(src < packed.Length, "Truncated PSP control byte.");
            int ctl = packed[src++];
            for (int bit = 1; dst < unpackedSize && bit != 0x100; bit <<= 1)
            {
                if ((ctl & bit) != 0)
                {
                    Require(src < packed.Length, "Truncated PSP literal.");
                    byte b = packed[src++];
                    output[dst++] = frame[framePos++ & 0xFFF] = b;
                }
                else
                {
                    Require(src + 2 <= packed.Length, "Truncated PSP match.");
                    int hi = packed[src++];
                    int lo = packed[src++];
                    int offset = (hi << 4) | (lo >> 4);
                    int count = 2 + (lo & 0xF);
                    for (int k = 0; k < count && dst < unpackedSize; k++)
                    {
                        byte v = frame[offset++ & 0xFFF];
                        output[dst++] = frame[framePos++ & 0xFFF] = v;
                    }
                }
            }
        }
        return output;
    }

    private static (List<Item> Items, int Score)? TryLegacy(
        IBinarySource s, int count, int width, OperationContext c)
    {
        try
        {
            var groups = new List<(string Ext, int Count, long Dir)>(count);
            long tableEnd = 4 + 12L * count;
            for (int i = 0; i < count; i++)
            {
                long p = 4 + i * 12L;
                string ext = Name(s.ReadBytesAt(p, 4));
                int n = Size(s.ReadUInt32LE(p + 4), c.Limits.MaxEntryCount);
                long dir = s.ReadUInt32LE(p + 8);
                Require(n > 0 && dir >= 4 + 12L * count);
                long tableLength = checked((long)n * (width + 8));
                Bounds(dir, tableLength, s.Length);
                tableEnd = Math.Max(tableEnd, checked(dir + tableLength));
                Size(tableEnd, c.Limits.MaxIndexBytes);
                groups.Add((ext, n, dir));
            }

            var items = new List<Item>();
            int zeros = 0;
            bool firstAfterTable = false;
            long firstOffset = -1;
            foreach (var (ext, n, dir) in groups)
            {
                int stride = width + 8;
                byte[] table = Bytes(s, dir, (long)n * stride, c.Limits.MaxIndexBytes);
                for (int j = 0; j < table.Length; j += stride)
                {
                    string baseName = Name(table.AsSpan(j, width));
                    Require(!string.IsNullOrWhiteSpace(baseName) && !baseName.Any(char.IsControl));
                    long size = U32(table, j + width), offset = U32(table, j + width + 4);
                    Require(offset >= tableEnd);
                    Bounds(offset, size, s.Length);
                    if (firstOffset < 0) firstOffset = offset;
                    if (size == 0) zeros++;
                    items.Add(new(baseName + "." + ext, offset, size));
                }
            }
            firstAfterTable = firstOffset == tableEnd;
            int score = (zeros == 0 ? 2 : 0) + (firstAfterTable ? 1 : 0);
            return (items, score);
        }
        catch (InvalidDataException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (OverflowException)
        {
            return null;
        }
    }
}

public sealed class SiglusPckArchiveFormat() : ClassicArchive("archive.siglus.pck", "Siglus Scene PCK / OVK", "SiglusEngine", ".pck", ".ovk")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 20) return false;
        long n = s.ReadUInt32LE(0);
        if (name.EndsWith(".ovk", StringComparison.OrdinalIgnoreCase))
        {
            long pos = s.ReadUInt32LE(8);
            return n > 0 && n <= limits.MaxEntryCount && 4 + n * 16 <= pos &&
                pos + s.ReadUInt32LE(4) <= s.Length && Magic(s, "OggS"u8, pos);
        }
        if (n is not (84 or 88 or 92) || s.Length < n) return false;
        long nameCount = s.ReadUInt32LE(56);
        long dataCount = s.ReadUInt32LE(72);
        long nameIndex = s.ReadUInt32LE(52);
        long names = s.ReadUInt32LE(60);
        long dataIndex = s.ReadUInt32LE(68);
        long data = s.ReadUInt32LE(76);
        return nameCount > 0 && dataCount > 0 &&
            nameCount <= limits.MaxEntryCount && dataCount <= limits.MaxEntryCount &&
            nameIndex >= n && nameIndex + 8L * nameCount <= names &&
            names <= dataIndex && dataIndex + 8L * dataCount <= data && data <= s.Length;
    }

    protected override bool HasProtection(string name, IBinarySource source)
    {
        if (!name.EndsWith(".pck", StringComparison.OrdinalIgnoreCase)) return false;
        long headerSize = source.ReadUInt32LE(0);
        return headerSize >= 88 && source.Length >= headerSize && source.ReadUInt32LE(84) != 0;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        if (name.EndsWith(".ovk", StringComparison.OrdinalIgnoreCase))
        {
            int n = Size(s.ReadUInt32LE(0), c.Limits.MaxEntryCount);
            var table = Bytes(s, 4, n * 16L, c.Limits.MaxIndexBytes);
            for (int p = 0; p < table.Length; p += 16)
            {
                uint pos = U32(table, p + 4);
                Require(pos >= 4L + table.Length);
                yield return new($"{U32(table, p + 8):D5}.ogg", pos, U32(table, p));
            }
            yield break;
        }
        int nameCount = Size(s.ReadUInt32LE(56), c.Limits.MaxEntryCount);
        int count = Size(s.ReadUInt32LE(72), c.Limits.MaxEntryCount);
        long ni = s.ReadUInt32LE(52), names = s.ReadUInt32LE(60);
        long di = s.ReadUInt32LE(68), data = s.ReadUInt32LE(76);
        Require(count > 0 && nameCount > 0);
        Require(ni + 8L * nameCount <= names && names <= di && di + 8L * count <= data);
        Size(data, c.Limits.MaxIndexBytes);
        byte[]? key = null;
        if (HasProtection(name, s))
        {
            var hex = Key(c, "siglus_key") ?? throw Protected(true, "siglus_key");
            if (hex.Length != 32 || !hex.All(Uri.IsHexDigit)) throw Protected(false, "siglus_key");
            key = Convert.FromHexString(hex);
            var sample = SiglusSceneKeyValidator.TryReadSample(s, c.Limits);
            if (!sample.IsSuccess ||
                !SiglusSceneKeyValidator.Validate(sample.Value, key).IsValid)
            {
                throw Protected(false, "siglus_key");
            }
        }
        long totalNames = 0;
        for (int i = 0; i < count; i++, ni += 8, di += 8)
        {
            long start = names + s.ReadUInt32LE(ni) * 2L;
            long size = s.ReadUInt32LE(ni + 4) * 2L;
            Bounds(start, size, s.ReadUInt32LE(68));
            Size(totalNames = checked(totalNames + size), c.Limits.MaxIndexBytes);
            string path = Wide.GetString(Bytes(s, start, size, 65536)).TrimEnd('\0');
            long offset = data + s.ReadUInt32LE(di), length = s.ReadUInt32LE(di + 4);
            Require(path.Length > 0);
            yield return new(path + ".ss", offset, length, Decode: key == null ? null : ctx =>
            {
                var bytes = Bytes(s, offset, length, ctx.Limits.MaxMemoryCacheBytes);
                return SiglusCrypto.TryDecodeEntry(bytes, key, out byte[] decoded)
                    ? decoded
                    : bytes;
            });
        }
    }
}
