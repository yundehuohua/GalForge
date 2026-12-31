namespace GalForge.Engines.Classic;

// Field offsets below are relative to the beginning of one directory record.
// Each layout has a separate probe and format ID. No extension-only fallback.
internal sealed class ClassicTableFormat(
    string engine, string tag, string extension, string signature, int countAt,
    int tableAt, int stride, int nameBytes, int offsetAt, int sizeAt,
    int nameAt = 0, int baseAt = -1, int unpackedAt = -1, bool shortCount = false)
    : ClassicArchive($"archive.{engine.ToLowerInvariant()}.{tag.ToLowerInvariant()}",
        $"{engine} {tag}", engine, extension)
{
    private readonly byte[] magic = Encoding.ASCII.GetBytes(signature);

    internal static void Register(Action<IArchiveFormat> add)
    {
        add(new ClassicTableFormat("Lambda", "CLS", ".cls", "CLS_FILELINK", 16, -1, 64, 40, 44, 48));
        add(new ClassicTableFormat("Nekopunch", "PAK", ".pak", "PACK", 4, 16, 76, 64, 72, 68, unpackedAt: 64));
        add(new ClassicTableFormat("AdvSys", "GR2", ".gr2", "PACK", 4, 16, 24, 16, 20, 16));
        add(new ClassicTableFormat("Succubus", "ARC1", ".arc", "ARC1", 4, -1, 24, 16, 20, 16));
        add(new ClassicTableFormat("MicroVision", "GSD", ".gsd", "GSD\0", 28, 52, 32, 0, 0, 4, baseAt: 8));
        add(new ClassicTableFormat("Tanaka", "ARC0", ".arc", "ARC0", 8, 16, 32, 20, 0, 4, nameAt: 12));
        add(new ClassicTableFormat("Tanaka", "WVX", ".wrc", "WVX0", 8, 16, 32, 28, 28, -1));
        add(new ClassicTableFormat("Tail", "PKG", ".pkg", "PKG ", 4, 8, 8, 0, 0, 4));
        add(new ClassicTableFormat("EntExec", "CAB", ".cab", "PackDat3", 8, 12, 268, 256, 256, 260));
        add(new ClassicTableFormat("Ipac", "IPAC", ".ipac", "IPAC", 4, 8, 44, 32, 36, 40, shortCount: true));
        add(new ClassicTableFormat("SoftwareHouseParsley", "PAC", ".pac", "PAC0", 4, 8, 40, 32, 32, 36));
        add(new ClassicTableFormat("Taskforce", "DAT", ".dat", "tskforce", 8, 12, 268, 256, 256, 264, unpackedAt: 260));
        add(new ClassicTableFormat("CDPA", "PACK", "", "PACK", 4, 8, 40, 32, 36, 32));
        add(new ClassicTableFormat("Ucom", "UK", "", "UK", 2, 4, 24, 16, 16, 20, shortCount: true));
        add(new ClassicTableFormat("AdvSys", "FPK", ".fpk", "MFWY", 4, 16, 32, 24, 28, 24));
    }

    internal static void RegisterStructural(Action<IArchiveFormat> add)
    {
        add(new ClassicTableFormat("Kaas", "PB", ".pb", "", 0, 16, 8, 0, 0, 4));
        add(new ClassicTableFormat("Valkyria", "AM2", ".am2", "", 4, 12, 12, 0, 0, 4, baseAt: 0));
        add(new ClassicTableFormat("Ankh", "DAT", ".dat", "", 0, 4, 20, 12, 16, 12));
    }

    private (long Table, int Count, long Base, long Minimum) Header(IBinarySource s, ResourceLimits l)
    {
        int count = shortCount ? s.ReadInt16LE(countAt) : s.ReadInt32LE(countAt);
        Require(count > 0 && count <= l.MaxEntryCount && (tag != "PB" || count <= 0xfff));
        if (EngineFamily == "Tanaka") Require(s.ReadUInt32LE(4) == s.Length);
        long table = tableAt < 0 ? s.ReadUInt32LE(tag == "CLS" ? 24 : 8) : tableAt;
        Require(table >= (tableAt < 0 ? (tag == "CLS" ? 28 : 16) : tableAt));
        long end = table + Size((long)count * stride, l.MaxIndexBytes);
        Require(end <= s.Length);
        long relative = baseAt < 0 ? 0 : s.ReadUInt32LE(baseAt) + (tag == "AM2" ? 12L : 0L);
        if (baseAt >= 0) Require(relative >= end && relative <= s.Length);
        long floor = tag is "FPK" or "GR2" ? s.ReadUInt32LE(8) : end;
        Require(floor >= end && floor <= s.Length);
        return (table, count, relative, floor);
    }

    public override FormatProbeHints ProbeHints => magic.Length == 0 ? FormatProbeHints.ByExtension
        : tag == "ARC0" ? new(MagicDwordsLE: [U32(magic, 0), U32("TFA0"u8, 0)])
        : FormatProbeHints.FromMagic(magic);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < Math.Max(countAt + 4, magic.Length) || s.Length < countAt + (shortCount ? 2 : 4)) return false;
        if (tag == "GR2" && !Extension(name) && !name.EndsWith(".vic", StringComparison.OrdinalIgnoreCase) &&
            !name.EndsWith(".pac", StringComparison.OrdinalIgnoreCase)) return false;
        if (tag == "PAK" && !Extension(name)) return false;
        if (magic.Length == 0 ? !Extension(name) : !Magic(s, magic) &&
            !(tag == "ARC0" && Magic(s, "TFA0"u8))) return false;
        var (table, count, relative, floor) = Header(s, l);
        if (l.MaxProbeBytes < stride) return false;
        byte[] first = s.ReadBytesAt(table, stride);
        long offset = relative + U32(first, offsetAt);
        if (EngineFamily == "Ankh" && offset != floor) return false;
        if (nameBytes != 0 && !Clean(Name(first.AsSpan(nameAt, nameBytes)))) return false;
        long size = sizeAt >= 0 ? U32(first, sizeAt) : (count == 1 ? s.Length : s.ReadUInt32LE(table + stride + offsetAt)) - offset;
        return ValidRange(offset, size, table, floor, s.Length);
    }

    private static bool Clean(string value) => !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    private bool ValidRange(long offset, long size, long table, long floor, long length) =>
        size >= 0 && offset <= length - size && (offset >= floor || (tableAt < 0 && offset >= 16 && offset + size <= table));

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        var (table, count, relative, floor) = Header(s, c.Limits);
        string stem = Path.GetFileNameWithoutExtension(name);
        byte[] record = new byte[stride];
        for (int i = 0; i < count; i++, table += stride)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            s.ReadExactlyAt(table, record);
            string path = nameBytes > 0 ? Name(record.AsSpan(nameAt, nameBytes)) : tag switch
            {
                "GSD" => $"{i:D5}.wav",
                "PB" => stem.Equals("voice", StringComparison.OrdinalIgnoreCase) ? $"{i:D4}.pb" : $"{i:D4}",
                "AM2" => $"{stem}#{i:D4}.mg2",
                _ => $"{stem}#{i:D4}"
            };
            Require(Clean(path));
            long offset = relative + U32(record, offsetAt);
            long size = sizeAt >= 0 ? U32(record, sizeAt)
                : (i + 1 == count ? s.Length : s.ReadUInt32LE(table + stride + offsetAt)) - offset;
            Require(ValidRange(offset, size, table - (long)i * stride, floor, s.Length));
            if (tag == "GR2" && size >= 4 && Magic(s, "LL5\0"u8, offset))
                yield return new Item(path, offset, size, Decode: ctx => DecodeLl5(s, offset + 4, size - 4, ctx));
            else if (tag == "IPAC" && size >= 4 && Magic(s, "IEL1"u8, offset))
            {
                Require(size >= 8);
                yield return LzEntry(s, path, offset + 8, size - 8, s.ReadUInt32LE(offset + 4));
            }
            else if (unpackedAt >= 0 && (tag == "PAK" ? s.ReadUInt32LE(8) != 0 : U32(record, unpackedAt) != size))
                yield return LzEntry(s, path, offset, size, U32(record, unpackedAt));
            else yield return new Item(path, offset, size);
        }
    }

    private static byte[] DecodeLl5(IBinarySource s, long offset, long size, OperationContext c)
    {
        long max = Math.Min(c.Limits.MaxMemoryCacheBytes, c.Limits.MaxExtractionBytes);
        byte[] data = Bytes(s, offset, size, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        using var output = new MemoryStream();
        for (int p = 0; p < data.Length;)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int code = unchecked((sbyte)data[p++]);
            Size(output.Length + Math.Abs(code), max);
            if (code < 0)
            {
                Bounds(p, -code, data.Length);
                output.Write(data, p, -code);
                p -= code;
            }
            else
            {
                byte b = data[p++];
                for (int i = 0; i < code; i++) output.WriteByte(b);
            }
        }
        return output.ToArray();
    }

    internal static Item LzEntry(IBinarySource s, string path, long offset, long size, long length) =>
        new(path, offset, size, length, ctx =>
        {
            int expected = Size(length, Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes));
            byte[] data = Bytes(s, offset, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
            return Wave2.Lzss(data, expected, 0, 0xFEE, ctx.CancellationToken);
        });
}
