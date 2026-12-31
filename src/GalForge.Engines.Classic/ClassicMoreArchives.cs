namespace GalForge.Engines.Classic;

internal sealed class VnSystemVfsArchive() : ClassicArchive("archive.vnsystem.vfs", "VnSystem VFS", "VnSystem", ".vfs")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("VFS File"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 16 || !Magic(s, "VFS File"u8)) return false;
        int count = s.ReadInt32LE(12);
        return count > 0 && count <= l.MaxEntryCount && 28L * count <= l.MaxIndexBytes && 16 + 28L * count <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = s.ReadInt32LE(12);
        long start = 16 + count * 28L;
        bool packed = s.ReadInt32LE(8) != 0;
        for (int i = 0; i < count; i++)
        {
            long p = 16 + i * 28L;
            string path = Name(s.ReadBytesAt(p, 20));
            long offset = start + s.ReadUInt32LE(p + 20), size = s.ReadUInt32LE(p + 24);
            Bounds(offset, size, s.Length);
            if (!packed) yield return new Item(path, offset, size);
            else
            {
                Require(size >= 4);
                long raw = s.ReadUInt32LE(offset);
                Require(raw <= (size - 4) * 4);
                yield return new Item(path, offset, size, raw, ctx =>
                    Expand(Bytes(s, offset + 4, size - 4, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken), raw, ctx));
            }
        }
    }

    private static byte[] Expand(byte[] input, long raw, OperationContext c)
    {
        var bits = new Wave5Shared.MsbBitReader(input, 0);
        var output = new byte[Size(raw, c.Limits.MaxMemoryCacheBytes)];
        for (int i = 0; i < output.Length; i++)
        {
            if ((i & 65535) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int flag = bits.ReadBits(1);
            Require(flag >= 0);
            if (flag == 0)
            {
                int value = bits.ReadBits(8);
                Require(value >= 0);
                output[i] = (byte)value;
            }
            else
            {
                // Gamma-coded distances address a zero-initialized 16-byte history.
                int zeros = 0, bit;
                while ((bit = bits.ReadBits(1)) == 0) Require(++zeros <= 4);
                int low = bits.ReadBits(zeros);
                int distance = (1 << zeros) + low;
                Require(bit == 1 && low >= 0 && distance <= 16);
                output[i] = i >= distance ? output[i - distance] : (byte)0;
            }
        }
        return output;
    }
}

internal sealed class AoiVfsArchive() : ClassicArchive("archive.aoi.vfs", "Aoi VF/VL", "Aoi", ".vfs")
{
    public override FormatProbeHints ProbeHints => new(MagicWordsLE: [0x4656, 0x4C56]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 16 || !(Magic(s, "VF"u8) || Magic(s, "VL"u8))) return false;
        int version = s.ReadUInt16LE(2), count = s.ReadInt16LE(4), stride = s.ReadInt16LE(6);
        return count > 0 && count <= l.MaxEntryCount && version is >= 0x100 and < 0x300 &&
            stride >= (version < 512 ? 32 : 23) && s.ReadInt32LE(8) > 0 && s.ReadUInt32LE(12) == s.Length &&
            (long)stride * count <= Math.Min(l.MaxIndexBytes, s.Length - 16);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        bool wide = s.ReadUInt16LE(2) >= 512;
        int count = s.ReadInt16LE(4), stride = s.ReadInt16LE(6);
        long start = 16L + count * stride;
        string? names = null;
        if (wide)
        {
            long length = s.ReadInt32LE(start) * 2L;
            names = Wide.GetString(Bytes(s, start + 8, length, c.Limits.MaxIndexBytes - (start - 16), c.CancellationToken));
            start += 8 + length;
        }
        for (int i = 0; i < count; i++)
        {
            long p = 16L + i * stride;
            string path;
            if (names is null) path = Name(s.ReadBytesAt(p, 19));
            else
            {
                int text = s.ReadInt32LE(p);
                Require(text >= 0 && text < names.Length);
                int end = names.IndexOf('\0', text, Math.Min(names.Length - text, 4096));
                if (end < 0) end = names.Length;
                Require(end > text && end - text <= 4096);
                path = names[text..end];
            }
            p += wide ? 10 : 19;
            long pos = s.ReadUInt32LE(p), size = s.ReadUInt32LE(p + 4);
            Require(pos >= start);
            // Keep the stored bytes intact for records flagged as packed.
            yield return new Item(path, pos, size, Metadata: s.ReadUInt8(p + 12) == 0 ? null :
                new Dictionary<string, string> { ["vfs.packed"] = "true", ["vfs.originalSize"] = s.ReadUInt32LE(p + 8).ToString(System.Globalization.CultureInfo.InvariantCulture) });
        }
    }
}

internal sealed class MyAdvPacArchive() : ClassicArchive("archive.myadv.pac", "MyAdv PAC", "MyAdv", ".pac")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 34 || l.MaxProbeBytes < 18) return false;
        int count = s.ReadInt32LE(0), len = s.ReadInt32LE(4), raw = s.ReadInt32LE(8), packed = s.ReadInt32LE(12);
        return count > 0 && count <= l.MaxEntryCount && count * 30L <= Math.Min(s.Length - 4, l.MaxIndexBytes) &&
            len > 0 && len <= raw && raw <= 256 && packed is >= 6 and <= 256 && 28 + packed <= s.Length &&
            s.ReadUInt8(16) == 0x78 && (0x7800 + s.ReadUInt8(17)) % 31 == 0;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = s.ReadInt32LE(0);
        long p = 4;
        string[] paths = new string[count];
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int len = s.ReadInt32LE(p), raw = s.ReadInt32LE(p + 4), packed = s.ReadInt32LE(p + 8);
            Require(len > 0 && len <= raw && raw <= 256 && packed is >= 6 and <= 256);
            Size(p + 12 + packed + count * 12L, c.Limits.MaxIndexBytes);
            byte[] buffer = Inflate(Bytes(s, p + 12, packed, 256), raw, 256);
            paths[i] = Name(buffer.AsSpan(0, len));
            p += packed + 12;
        }
        long start = p + count * 12L;
        for (int i = 0; i < count; i++, p += 12)
        {
            long offset = s.ReadUInt32LE(p), size = s.ReadUInt32LE(p + 4), raw = s.ReadUInt32LE(p + 8);
            Require(offset >= start);
            yield return new Item(paths[i], offset, size, raw, ctx =>
                Inflate(Bytes(s, offset, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken), raw, ctx.Limits.MaxMemoryCacheBytes));
        }
    }
}

internal sealed class AdvSys3Archive() : ClassicArchive("archive.advsys.dat", "AdvSys3 DAT", "AdvSys", ".dat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !Path.GetFileName(name).StartsWith("arc", StringComparison.OrdinalIgnoreCase) ||
            s.Length < 12 || l.MaxProbeBytes < 11) return false;
        int n = s.ReadUInt16LE(8);
        long length = s.ReadUInt32LE(0);
        return n is > 0 and <= 256 && length > 0 && 10L + n + length <= s.Length && s.ReadUInt8(10) != 0;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long budget = 0;
        for (long p = 0; p < s.Length;)
        {
            long size = s.ReadUInt32LE(p);
            if (size == 0) yield break;
            int n = s.ReadUInt16LE(p + 8);
            Require(n is > 0 and <= 256);
            Size(budget += 10 + n, c.Limits.MaxIndexBytes);
            string path = Name(s.ReadBytesAt(p + 10, n));
            p += 10 + n;
            if (size >= 7 && Magic(s, "GWD"u8, p + 4)) path = Path.ChangeExtension(path, ".gwd");
            yield return new Item(path, p, size);
            p += size;
        }
    }
}

internal sealed class AbelBinArchive() : ClassicArchive("archive.abel.bin", "Abel BIN", "Abel", ".bin")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 36 || l.MaxProbeBytes < 24 || s.ReadUInt32LE(0) != s.Length) return false;
        int count = s.ReadInt32LE(4), p = s.ReadInt32LE(20);
        long size = s.ReadUInt32LE(8);
        return count > 0 && count <= l.MaxEntryCount && p >= 24 && p + count * 12L <= size &&
            size <= l.MaxIndexBytes && size < s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = s.ReadInt32LE(4), p = s.ReadInt32LE(20);
        var index = Bytes(s, 0, s.ReadUInt32LE(8), c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0; i < count; i++, p += 12)
        {
            int text = I32(index, p);
            Require(text >= 0 && text < index.Length);
            int end = Array.IndexOf(index, (byte)0, text, Math.Min(4096, index.Length - text));
            Require(end > text);
            string path = Sjis.GetString(index, text, end - text).TrimStart('/', '\\');
            long pos = U32(index, p + 4);
            Require(pos >= index.Length);
            yield return new Item(path, pos, U32(index, p + 8));
        }
    }
}

internal sealed class TanakaBmxArchive() : ClassicArchive("archive.tanaka.bmx", "Tanaka BMX", "Tanaka", ".bmx")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 48 || l.MaxProbeBytes < 48 || s.ReadUInt32LE(0) != s.Length) return false;
        int count = s.ReadInt32LE(4);
        return count > 0 && count <= l.MaxEntryCount && count * 32L <= l.MaxIndexBytes && s.ReadUInt8(16) != 0 &&
            s.ReadUInt32LE(44) >= 48 && s.ReadUInt32LE(44) < s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = s.ReadInt32LE(4);
        long start = s.ReadUInt32LE(44);
        for (int i = 0; i < count; i++)
        {
            long p = 16 + i * 32L;
            Bounds(p, 32, start);
            string path = Name(s.ReadBytesAt(p, 28));
            long offset = s.ReadUInt32LE(p + 28);
            bool last = i == count - 1 || p + 32 == start || s.ReadUInt8(p + 32) == 0;
            long end = last ? s.Length : s.ReadUInt32LE(p + 60);
            Require(offset >= start && offset <= end);
            yield return new Item(path, offset, end - offset);
            if (last) yield break;
        }
    }
}

internal sealed class MusicaFrames(bool sqz) : ClassicArchive(sqz ? "archive.musica.sqz" : "archive.musica.ani",
    sqz ? "Musica SQZ1" : "Musica ANI", "Musica", sqz ? ".sqz" : ".ani")
{
    public override FormatProbeHints ProbeHints => sqz ? FormatProbeHints.FromMagic("SQZ1"u8) : FormatProbeHints.None;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 20 || s.Length < 20) return false;
        if (sqz)
        {
            if (!Magic(s, "SQZ1"u8)) return false;
            int count = s.ReadInt32LE(4);
            return count > 0 && count <= l.MaxEntryCount && count * 8L <= l.MaxIndexBytes &&
                20 + count * 8L <= s.Length && Pixels(s.ReadInt32LE(8), s.ReadInt32LE(12), l) > 0;
        }
        if (!Extension(name) || s.ReadUInt16LE(0) != 256 || s.ReadUInt32LE(4) != 0) return false;
        int n = s.ReadInt16LE(2);
        if (n <= 0 || n > l.MaxEntryCount || 8 + n * 13L > s.Length) return false;
        int len = Size(Math.Min(Math.Min(s.Length, l.MaxProbeBytes) - 8, 4106), l.MaxIndexBytes);
        byte[] first = s.ReadBytesAt(8, len);
        int at = Array.IndexOf(first, (byte)0) + 1;
        return at > 1 && at + 10 <= len && U16(first, at + 4) is 8 or 16 or 24 or 32 &&
            Pixels(U16(first, at), U16(first, at + 2), l) > 0;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = sqz ? s.ReadInt32LE(4) : s.ReadInt16LE(2);
        string stem = Path.GetFileNameWithoutExtension(name);
        long p = 8, used = 8;
        for (int i = 0; i < count; i++)
        {
            int w, h, depth;
            long pos, size;
            string label;
            if (sqz)
            {
                w = s.ReadInt32LE(8);
                h = s.ReadInt32LE(12);
                depth = 32;
                label = i.ToString("D4", System.Globalization.CultureInfo.InvariantCulture);
                pos = s.ReadUInt32LE(20 + i * 8L);
                size = s.ReadUInt32LE(24 + i * 8L);
                Require(pos >= 20 + count * 8L);
            }
            else
            {
                byte[] header = Bytes(s, p, Math.Min(4106, s.Length - p), c.Limits.MaxMemoryCacheBytes);
                int at = Array.IndexOf(header, (byte)0) + 1;
                Require(at > 1 && at <= 4096 && at + 10 <= header.Length);
                Size(used += at + 10, c.Limits.MaxIndexBytes);
                label = Sjis.GetString(header, 0, at - 1);
                Require(!string.IsNullOrWhiteSpace(label) && label.IndexOfAny(['/', '\\', ':']) < 0);
                w = U16(header, at);
                h = U16(header, at + 2);
                depth = U16(header, at + 4);
                Require(depth is 8 or 16 or 24 or 32);
                size = Pixels(w, h, c.Limits) / 4L * (depth / 8);
                pos = p + at + 10;
                p = pos + size;
            }
            yield return new Item($"{stem}#{label}.png", pos, size, Decode: ctx =>
            {
                int length = Pixels(w, h, ctx.Limits);
                byte[] src = Bytes(s, pos, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                if (sqz) src = Inflate(src, length, ctx.Limits.MaxDecodedImageBytes);
                byte[] rgba = new byte[length];
                for (int from = 0, to = 0; to < length; from += depth / 8, to += 4)
                {
                    if ((to & 65535) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                    if (depth == 16)
                    {
                        int color = U16(src, from);
                        rgba[to] = (byte)((color >> 11) * 255 / 31);
                        rgba[to + 1] = (byte)(((color >> 5) & 63) * 255 / 63);
                        rgba[to + 2] = (byte)((color & 31) * 255 / 31);
                    }
                    else
                    {
                        rgba[to] = src[from + (depth == 8 ? 0 : 2)];
                        rgba[to + 1] = src[from + (depth == 8 ? 0 : 1)];
                        rgba[to + 2] = src[from];
                    }
                    rgba[to + 3] = depth == 32 ? src[from + 3] : (byte)255;
                }
                var png = Wave6Batch4Helper.EncodeRgbaPng(rgba, w, h, ctx.CancellationToken);
                Size(png.Length, Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes));
                return png;
            });
        }
    }
}

internal sealed class FrontierPcArc() : ClassicArchive("archive.frontierworks.pcarc", "FrontierWorks PCARC", "FrontierWorks", ".pcarc")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("0100"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 480 || l.MaxProbeBytes < 24 || !Magic(s, "0100"u8)) return false;
        long start = s.ReadInt64LE(8), first = s.ReadInt64LE(16);
        return s.ReadInt32LE(4) is > 0 and <= 32 && first >= 400 && first <= start - 80 && start <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int dirs = s.ReadInt32LE(4);
        long start = s.ReadInt64LE(8), used = 0;
        for (int i = 0; i < dirs; i++)
        {
            long dir = s.ReadInt64LE(16 + 8 * i);
            if (dir == 0) break;
            Require(dir >= 400);
            Bounds(dir, 80, start);
            string folder = Name(s.ReadBytesAt(dir, 64)).TrimEnd('/', '\\');
            int count = Size(s.ReadInt32LE(dir + 64), c.Limits.MaxEntryCount);
            Size(used += (count + 1L) * 80, c.Limits.MaxIndexBytes);
            Bounds(dir + 80, 80L * count, start);
            for (int j = 0; j < count; j++)
            {
                long p = dir + (j + 1L) * 80;
                string file = Name(s.ReadBytesAt(p, 64));
                Require(file.Length > 0);
                string path = folder.Length == 0 ? file : folder + "/" + file;
                long offset = checked(start + s.ReadInt64LE(p + 64)), size = s.ReadUInt32LE(p + 72);
                Require(offset >= start);
                Bounds(offset, size, s.Length);
                if (!file.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
                {
                    yield return new Item(path, offset, size);
                    continue;
                }
                Require(file.Length > 3 && size >= 18 && Magic(s, [31,139,8], offset));
                long raw = s.ReadUInt32LE(offset + size - 4);
                yield return new Item(path[..^3], offset, size, raw, ctx =>
                {
                    int length = Size(raw, Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes));
                    byte[] data = Bytes(s, offset, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    using var gz = new System.IO.Compression.GZipStream(new MemoryStream(data, false), System.IO.Compression.CompressionMode.Decompress);
                    var output = new byte[length];
                    for (int k = 0; k < length;)
                    {
                        ctx.CancellationToken.ThrowIfCancellationRequested();
                        int step = Math.Min(65536, length - k);
                        gz.ReadExactly(output.AsSpan(k, step));
                        k += step;
                    }
                    Require(gz.ReadByte() == -1 && Wave2.Crc32(output) == U32(data, data.Length - 8));
                    return output;
                });
            }
        }
    }
}
