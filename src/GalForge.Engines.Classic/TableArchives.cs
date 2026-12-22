using System.Security.Cryptography;

namespace GalForge.Engines.Classic;

public sealed class BgiArcArchiveFormat() : ClassicArchive("archive.bgi.arc", "BGI ARC", "BGI / Ethornell", ".arc")
{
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
            yield return new(Name(index.AsSpan(i, width)), offset, U32(index, i + width + 4));
        }
    }
}

public sealed class ArtemisPfsArchiveFormat() : ClassicArchive("archive.artemis.pfs", "Artemis PFS", "Artemis", ".pfs")
{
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

public sealed class AdvHdArcArchiveFormat() : ClassicArchive("archive.advhd.arc", "WillPlus ARC", "AdvHD / WillPlus", ".arc")
{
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
            long total = 4 + 12L * count;
            for (int i = 0; i < count; i++)
            {
                long p = 4 + i * 12;
                string ext = Name(s.ReadBytesAt(p, 4));
                int n = Size(s.ReadUInt32LE(p + 4), c.Limits.MaxEntryCount);
                long dir = s.ReadUInt32LE(p + 8);
                Require(n > 0 && dir >= 4 + 12 * count);
                long next = i + 1 == count ? s.Length : s.ReadUInt32LE(p + 20);
                int width = next - dir == 21L * n ? 13 : 9;
                if (i + 1 == count && (s.ReadUInt32LE(dir + 13) < dir + 17L * n ||
                    s.ReadUInt32LE(dir + 13) + (long)s.ReadUInt32LE(dir + 9) > s.Length)) width = 13;
                int stride = width + 8;
                Size(total += (long)n * stride, c.Limits.MaxIndexBytes);
                var table = Bytes(s, dir, (long)n * stride, next - dir);
                for (int j = 0; j < table.Length; j += stride)
                {
                    long offset = U32(table, j + width + 4);
                    Require(offset >= dir + table.Length);
                    yield return new(Name(table.AsSpan(j, width)) + "." + ext, offset, U32(table, j + width));
                }
            }
            yield break;
        }
        var index = Bytes(s, 8, s.ReadUInt32LE(4), c.Limits.MaxIndexBytes);
        int at = 0;
        for (int i = 0; i < count; i++)
        {
            long length = U32(index, at), offset = U32(index, at + 4);
            int start = at += 8;
            while (U16(index, at) != 0) at = checked(at + 2);
            yield return new(Wide.GetString(index, start, at - start), 8L + index.Length + offset, length);
            at += 2;
        }
        Require(at == index.Length);
    }
}

public sealed class SiglusPckArchiveFormat() : ClassicArchive("archive.siglus.pck", "Siglus Scene PCK / OVK", "SiglusEngine", ".pck", ".ovk")
{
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
        return n is 84 or 88 or 92 && s.Length >= n && s.ReadUInt32LE(52) >= n &&
            s.ReadUInt32LE(56) > 0 && s.ReadUInt32LE(56) == s.ReadUInt32LE(72) &&
            s.ReadUInt32LE(76) <= s.Length;
    }

    protected override bool HasProtection(string name, IBinarySource source) =>
        name.EndsWith(".pck", StringComparison.OrdinalIgnoreCase) && source.ReadUInt32LE(0) >= 88 && source.ReadUInt32LE(84) != 0;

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
        int count = Size(s.ReadUInt32LE(56), c.Limits.MaxEntryCount);
        long ni = s.ReadUInt32LE(52), names = s.ReadUInt32LE(60);
        long di = s.ReadUInt32LE(68), data = s.ReadUInt32LE(76);
        Require(ni + 8L * count <= names && names <= di && di + 8L * count <= data);
        Size(data, c.Limits.MaxIndexBytes);
        byte[]? key = null;
        if (HasProtection(name, s))
        {
            var hex = Key(c, "siglus_key") ?? throw Protected(true, "siglus_key");
            if (hex.Length != 32 || !hex.All(Uri.IsHexDigit)) throw Protected(false, "siglus_key");
            key = Convert.FromHexString(hex);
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
                for (int j = 0; j < bytes.Length; j++) bytes[j] ^= key[j % 16];
                return bytes;
            });
        }
    }
}
