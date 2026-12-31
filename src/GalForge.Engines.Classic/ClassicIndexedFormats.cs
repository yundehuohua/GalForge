namespace GalForge.Engines.Classic;

internal sealed class WintersNamesArchive(bool cfp) : ClassicArchive(
    cfp ? "archive.winters.cfp" : "archive.winters.dat", cfp ? "Winters CFP" : "Winters DAT", "Winters", cfp ? ".cfp" : ".dat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("CAPY"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        int field = cfp ? 20 : 16;
        if (l.MaxProbeBytes < field + 8 || !Magic(s, cfp ? "CAPYBARA DAT 002"u8 : "CAPYBARA DAT 001"u8)) return false;
        long names = s.ReadUInt32LE(field), length = s.ReadUInt32LE(field + 4);
        return names >= (cfp ? 44 : 32) && length > 0 && names + length <= s.Length && names + length <= l.MaxIndexBytes;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int field = cfp ? 20 : 16, stride = cfp ? 12 : 8;
        long names = s.ReadUInt32LE(field);
        byte[] list = Bytes(s, names, s.ReadUInt32LE(field + 4), c.Limits.MaxIndexBytes, c.CancellationToken);
        using var reader = new StringReader(Sjis.GetString(list));
        for (long p = cfp ? 32 : 24; p + stride <= names; p += stride)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            string? path = reader.ReadLine();
            if (path is null || (!cfp && path == ":END")) yield break;
            if (path.Length != 0) yield return new Item(path, s.ReadUInt32LE(p), s.ReadUInt32LE(p + 4));
        }
    }
}

internal sealed class WintersFramesArchive(bool ifx) : ClassicArchive(
    ifx ? "archive.winters.ifx" : "archive.winters.ifp", ifx ? "Winters IFX" : "Winters IFP", "Winters", ifx ? ".ifx" : ".ifp")
{
    private long End(IBinarySource s) => ifx ? 65536 : 16L + s.ReadUInt32LE(24);

    public override FormatProbeHints ProbeHints => ifx ? FormatProbeHints.ByExtension : FormatProbeHints.FromMagic("IAGS"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 48 || l.MaxProbeBytes < 32) return false;
        if (ifx ? !Extension(name) || s.ReadUInt32LE(0) != 101 :
            !Magic(s, "IAGS_IFP_01     "u8) || s.ReadInt32LE(16) != 1) return false;
        long end = End(s);
        return end >= 48 && end % 16 == 0 && end < s.Length && end <= l.MaxIndexBytes;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        string stem = Path.GetFileNameWithoutExtension(name);
        long end = End(s);
        for (long p = 32; p < end; p += 16)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int type = s.ReadUInt16LE(p);
            if (type == 0) continue;
            string path = $"{stem}#{(p - 32) / 16:D5}";
            long pos = s.ReadUInt32LE(p + 4), size = s.ReadUInt32LE(p + 8);
            Require(pos >= end);
            string ext = ifx ? "" : type switch { 11 => ".bmp", 12 => ".png", 13 => ".jpg", _ => "" };
            yield return new Item(path + ext, pos, size);
            uint mask = s.ReadUInt32LE(p + 12);
            if (!ifx && mask > 0 && s.ReadUInt16LE(p + 2) == 11)
                yield return new Item(path + "M.bmp", pos + size, mask);
        }
    }
}

internal sealed class SeparateNamesArchive(bool antique) : ClassicArchive(
    antique ? "archive.antique.dat" : "archive.abel.fpk", antique ? "Antique ACHV" : "Abel FPK",
    antique ? "Antique" : "Abel", antique ? ".dat" : ".fpk")
{
    private readonly int header = antique ? 20 : 12;
    private readonly int stride = antique ? 16 : 8;
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(antique ? "ACHV"u8 : "FPK\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < header || !Magic(s, antique ? "ACHV"u8 : "FPK\0"u8)) return false;
        int count = s.ReadInt32LE(header - 8);
        long length = s.ReadUInt32LE(header - 4), end = header + (long)stride * count + length;
        return count > 0 && count <= l.MaxEntryCount && length >= count * 2L && end <= s.Length && end <= l.MaxIndexBytes;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = s.ReadInt32LE(header - 8);
        long start = header + (long)count * stride;
        byte[] names = Bytes(s, start, s.ReadUInt32LE(header - 4), c.Limits.MaxIndexBytes, c.CancellationToken);
        int cursor = 0;
        for (int i = 0; i < count; i++)
        {
            int end = Array.IndexOf(names, (byte)0, cursor);
            Require(end > cursor);
            long p = header + (long)i * stride, offset = s.ReadUInt32LE(p);
            Require(offset >= start + names.Length);
            yield return new Item(Sjis.GetString(names, cursor, end - cursor), offset, s.ReadUInt32LE(p + 4));
            cursor = end + 1;
        }
    }
}

internal sealed class VariableNamesArchive(bool tlz) : ClassicArchive(
    tlz ? "archive.otemoto.tlz" : "archive.eternity.glnk", tlz ? "Otemoto TLZ1" : "Eternity GLNK",
    tlz ? "Otemoto" : "Eternity", tlz ? [".tlz"] : [".dat", ".glk", ".mlk", ".slk", ".gl", ".ml", ".sl", ".ets", ".etg", ".etm"])
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(tlz ? "TLZ1"u8 : "GLNK"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 18 || !Magic(s, tlz ? "TLZ1"u8 : "GLNK"u8)) return false;
        int count = s.ReadInt32LE(tlz ? 12 : 6);
        long start = s.ReadUInt32LE(tlz ? 4 : 10);
        long length = tlz ? count * 17L : s.ReadInt32LE(14);
        return count > 0 && count <= l.MaxEntryCount && start >= (tlz ? 16 : 18) &&
            length >= count * 10L && length <= l.MaxIndexBytes && start + length <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = s.ReadInt32LE(tlz ? 12 : 6);
        long p = s.ReadUInt32LE(tlz ? 4 : 10);
        long end = p + (tlz ? Math.Min(s.Length - p, c.Limits.MaxIndexBytes) : s.ReadInt32LE(14));
        int tail = tlz ? 0 : s.ReadUInt16LE(4) >= 0x6e ? 12 : 8;
        for (int i = 0; i < count; i++)
        {
            Bounds(p, tlz ? 16 : 1, end);
            int len = tlz ? s.ReadInt32LE(p + 12) : s.ReadUInt8(p);
            Require(len is > 0 and <= 256);
            long text = p + (tlz ? 16 : 1);
            Bounds(text, len + tail, end);
            string path = Name(s.ReadBytesAt(text, len));
            long offset = s.ReadUInt32LE(tlz ? p + 8 : text + len);
            long size = s.ReadUInt32LE(tlz ? p + 4 : text + len + 4);
            long unpacked = tlz ? s.ReadUInt32LE(p) : size;
            yield return size == unpacked ? new Item(path, offset, size)
                : ClassicTableFormat.LzEntry(s, path, offset, size, unpacked);
            p = text + len + tail;
        }
    }
}

internal sealed class ElfVsdArchive() : ClassicArchive("archive.elf.vsd", "elf VSD1", "elf", ".vsd")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("VSD1"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        l.MaxProbeBytes >= 8 && Magic(s, "VSD1"u8) && s.ReadUInt32LE(4) + 8L < s.Length;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long p = 8L + s.ReadUInt32LE(4);
        yield return new Item(Path.GetFileNameWithoutExtension(name) + ".mpg", p, s.Length - p);
    }
}

internal sealed class ElfVolArchive() : ClassicArchive("archive.elf.vol", "elf VOL", "elf", ".vol")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || l.MaxProbeBytes < 8 || s.Length < 17) return false;
        long start = s.ReadUInt32LE(0), next = s.ReadUInt32LE(4);
        return start >= 16 && start % 16 == 0 && start <= l.MaxIndexBytes && start < s.Length &&
            start / 4 <= l.MaxEntryCount && next >= start && next <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long first = s.ReadUInt32LE(0), last = first;
        for (int i = 0; i + 1 < first / 4 && last < s.Length; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            long next = s.ReadUInt32LE(i * 4L + 4);
            Require(next >= last && next <= s.Length);
            if (next > last) yield return new Item($"{Path.GetFileNameWithoutExtension(name)}#{i:D4}", last, next - last);
            last = next;
        }
        Require(last == s.Length);
    }
}

internal sealed class TriangleDatArchive() : ClassicArchive("archive.triangle.dat", "Triangle DAT", "Triangle", ".dat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || l.MaxProbeBytes < 8 || s.Length < 38) return false;
        int n = s.ReadInt32LE(0);
        long start = 4 + 17L * n;
        return n >= 2 && n - 1 <= l.MaxEntryCount && start <= l.MaxIndexBytes &&
            start == s.ReadUInt32LE(4) && start <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = s.ReadInt32LE(0) - 1;
        long offset = s.ReadUInt32LE(4);
        for (int i = 0; i < count; i++)
        {
            long p = 8 + i * 17L, next = s.ReadUInt32LE(p + 13);
            yield return new Item(Name(s.ReadBytesAt(p, 13)), offset, next - offset);
            offset = next;
        }
    }
}

internal sealed class SequentialArchive(string engine, string tag, string ext)
    : ClassicArchive($"archive.{engine.ToLowerInvariant()}.{tag.ToLowerInvariant()}", $"{engine} {tag}", engine, ext)
{
    public override FormatProbeHints ProbeHints => tag switch
    {
        "MC" => FormatProbeHints.FromMagic("\0\0\0\0MC"u8),
        "IAF" or "PACK" => FormatProbeHints.ByExtension,
        _ => FormatProbeHints.None
    };

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 8 || l.MaxProbeBytes < 8) return false;
        return tag switch
        {
            "SUD" => Magic(s, "OggS"u8, 4) && s.ReadUInt32LE(0) >= 4 && s.ReadUInt32LE(0) + 4L <= s.Length,
            "MC" => l.MaxProbeBytes >= 20 && Magic(s, "\0\0\0\0MC"u8) && s.ReadInt32LE(8) > 0 &&
                s.ReadInt32LE(8) <= l.MaxEntryCount && s.ReadUInt32LE(16) + 20L == s.Length,
            "IAF" => Extension(name) && s.Length >= 32 && s.ReadUInt32LE(1) > 0 && s.ReadUInt32LE(1) + 25L < s.Length,
            "PACK" => Extension(name) && l.MaxProbeBytes >= 266 && s.Length > 266 &&
                s.ReadUInt32LE(261) + 266L <= s.Length && s.ReadUInt8(0) != 0 &&
                !Name(s.ReadBytesAt(0, 260)).Any(char.IsControl),
            _ => false
        };
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long p = tag == "MC" ? 20 : 0;
        int count = tag == "MC" ? s.ReadInt32LE(8) : -1;
        string stem = Path.GetFileNameWithoutExtension(name);
        int i = 0, audio = 0;
        while (p < s.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Size(++i, c.Limits.MaxEntryCount);
            int header = tag switch { "PACK" => 266, "IAF" => 25, _ => 4 };
            Bounds(p, header, s.Length);
            long size = s.ReadUInt32LE(p + (tag switch { "PACK" => 261, "IAF" => 1, _ => 0 }));
            Bounds(p + header, size, s.Length);
            if (tag == "PACK") yield return new Item(Name(s.ReadBytesAt(p, 260)), p + header, size);
            else if (tag == "IAF")
            {
                Require(size > 0);
                yield return new Item($"{stem}#{i - 1:D3}.iaf", p, size + header);
            }
            else if (tag == "MC") yield return new Item($"{stem}#{i - 1:D4}.cb", p + header, size);
            else if (size >= 4 && Magic(s, "OggS"u8, p + header))
                yield return new Item($"{audio++:D5}.ogg", p + header, size);
            p += header + size;
        }
        Require(count < 0 || count == i);
    }
}
