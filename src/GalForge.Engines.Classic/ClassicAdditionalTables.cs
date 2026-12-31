using Item = GalForge.Engines.Classic.ClassicArchive.Item;

namespace GalForge.Engines.Classic;

internal sealed class ScoopApgArchive() : ClassicArchive("archive.scoop.apg", "Scoop APG", "Scoop", ".apg", ".wax", ".six")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 9 || l.MaxProbeBytes < 9) return false;
        int n = s.ReadUInt8(0);
        long start = n * 4 + 5;
        return n > 0 && n <= l.MaxEntryCount && start <= l.MaxIndexBytes && start <= s.Length &&
            s.ReadUInt32LE(1) == start && s.ReadUInt32LE(start - 4) == s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        string ext = Path.GetExtension(name).ToLowerInvariant() switch { ".apg" => "apx", ".wax" => "wav", _ => "mds" };
        long last = s.ReadUInt32LE(1);
        int count = s.ReadUInt8(0);
        for (int i = 0; i < count; i++)
        {
            long next = s.ReadUInt32LE(i * 4 + 5);
            yield return new Item($"{Path.GetFileNameWithoutExtension(name)}#{i:D3}.{ext}", last, next - last);
            last = next;
        }
    }
}

internal sealed class ScoopGxArchive() : ClassicArchive("archive.scoop.gx", "Scoop PARROT", "Scoop", ".gx", ".fx", ".vx")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("PARROT1.0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 16 || !Magic(s, "PARROT1.0"u8)) return false;
        int count = s.ReadInt16LE(10);
        long end = s.ReadUInt32LE(12);
        return count > 0 && count <= l.MaxEntryCount && 16 + count * 18 < end && end <= Math.Min(s.Length, l.MaxIndexBytes);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = s.ReadInt16LE(10);
        byte[] index = Bytes(s, 0, s.ReadUInt32LE(12), c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0; i < count; i++)
        {
            int p = 16 + i * 18, text = I32(index, p + 2);
            Require(text >= 16 + 18 * count && text < index.Length);
            string path = Name(index.AsSpan(text, Math.Min(4096, index.Length - text)));
            long offset = U32(index, p + 6), size = U32(index, p + 10), unpacked = U32(index, p + 14);
            Require(offset >= index.Length);
            if (U16(index, p) <= 1) yield return new Item(path, offset, size);
            else yield return new Item(path, offset, size, unpacked, ctx =>
                Inflate(Bytes(s, offset, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken),
                    unpacked, Math.Min(ctx.Limits.MaxExtractionBytes, ctx.Limits.MaxMemoryCacheBytes)));
        }
    }
}

internal sealed class TanakaVpkArchive() : ClassicArchive("archive.tanaka.vpk", "Tanaka VPK", "Tanaka", ".vpk")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("VPK"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 16 || !Magic(s, "VPK"u8) || s.ReadUInt8(3) is not (48 or 49)) return false;
        int count = s.ReadInt32LE(8);
        long length = s.ReadUInt32LE(12);
        return count > 0 && count <= l.MaxEntryCount && length <= l.MaxIndexBytes &&
            count * (s.ReadUInt8(3) == 48 ? 16L : 20L) <= length && length + 32 < s.Length &&
            length + s.ReadUInt32LE(4) == s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        bool v1 = s.ReadUInt8(3) == 49;
        int count = s.ReadInt32LE(8), stride = v1 ? 20 : 16;
        long start = 32L + s.ReadUInt32LE(12);
        for (int i = 0; i < count; i++)
        {
            byte[] row = s.ReadBytesAt(32 + (long)i * stride, stride);
            string stem = Name(row.AsSpan(0, v1 ? 4 : 2));
            Require(stem.Length > 0);
            string path = v1 ? $"{stem}_{U16(row, 4):D2}_{U16(row, 6)}_{U32(row, 8):D3}.wav"
                : $"{stem}_{U16(row, 2):D2}_{U32(row, 4):D3}.wav";
            long offset = U32(row, stride - 8);
            Require(offset >= start);
            yield return new Item(path, offset, U32(row, stride - 4));
        }
    }
}

internal sealed class TanakaMbfArchive() : ClassicArchive("archive.tanaka.mbf", "Tanaka MBF", "Tanaka", ".mbf")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [U32("MBF0"u8, 0), U32("MBF1"u8, 0)]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 13 || (!Magic(s, "MBF0"u8) && !Magic(s, "MBF1"u8))) return false;
        long count = s.ReadInt32LE(4) - 1L, data = s.ReadUInt32LE(8);
        return count > 0 && count <= l.MaxEntryCount && data >= 32 + count * 3 && data <= l.MaxIndexBytes && data < s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long pos = 32, data = s.ReadUInt32LE(8), end = data;
        int count = s.ReadInt32LE(4) - 1;
        if ((s.ReadUInt8(12) & 1) != 0) pos += s.ReadUInt16LE(pos);
        for (int i = 0; i < count; i++)
        {
            int n = s.ReadUInt16LE(pos);
            Require(n >= 3 && pos + n <= end);
            string path = Name(s.ReadBytesAt(pos + 2, n - 2));
            bool image = Magic(s, "BC"u8, data);
            Require(image || Magic(s, "$SEQ"u8, data));
            uint size = s.ReadUInt32LE(data + (image ? 2 : 4));
            Require(size >= (image ? 6 : 8));
            yield return new Item(path, data, size);
            data += size;
            pos += n;
        }
    }
}

internal sealed class IndexedOffsetArchive(bool hypatia) : ClassicArchive(
    hypatia ? "archive.hypatia.lpk" : "archive.mugi.bin", hypatia ? "Hypatia LPK" : "Mugi BIN",
    hypatia ? "Hypatia" : "Mugi", hypatia ? ".lpk" : ".bin")
{
    private readonly int offsets = hypatia ? 0x2000 : 0x8000;
    private readonly int header = hypatia ? 0x2800 : 0xc000;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length <= header || l.MaxProbeBytes < 24 || header > l.MaxIndexBytes) return false;
        long start = s.ReadUInt32LE(offsets), end = s.ReadUInt32LE(offsets + 4);
        if (start != (hypatia ? 0 : header) || end < start || end + (hypatia ? header : 0) > s.Length) return false;
        string path = Name(s.ReadBytesAt(0, 16));
        return !string.IsNullOrWhiteSpace(path) && !path.Any(char.IsControl);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long pos = header;
        for (int i = 0; i < offsets / 16 - 1 && pos < s.Length; i++)
        {
            string path = Name(s.ReadBytesAt(i * 16, 16));
            if (path.Length == 0 && hypatia) yield break;
            long next = (hypatia ? (long)header : 0) + s.ReadUInt32LE(offsets + 4 * (i + 1));
            Require(next >= pos && next <= s.Length);
            long size = next - pos, unpacked = hypatia ? size : s.ReadUInt32LE(0xa000 + 4 * i);
            yield return size == unpacked ? new Item(path, pos, size) : ClassicTableFormat.LzEntry(s, path, pos, size, unpacked);
            pos = next;
        }
        Require(pos == s.Length);
    }
}

internal sealed class ParsleyScenarioArchive() : ClassicArchive("archive.parsley.scn", "Parsley SCN", "SoftwareHouseParsley", ".dat")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        Path.GetFileName(name).Equals("scn.dat", StringComparison.OrdinalIgnoreCase) && l.MaxProbeBytes >= 40 &&
        l.MaxIndexBytes >= 0x1400 && s.Length > 0x1400 && s.ReadUInt8(0) != 0 &&
        0x1400L + s.ReadUInt32LE(32) + s.ReadUInt32LE(36) <= s.Length;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        for (int p = 0; p < 0x1400 && s.ReadUInt8(p) != 0; p += 40)
            yield return new Item(Name(s.ReadBytesAt(p, 32)), 0x1400L + s.ReadUInt32LE(p + 32), s.ReadUInt32LE(p + 36));
    }
}

internal sealed class DigitalWorksPackage(bool single) : ClassicArchive(
    single ? "archive.digitalworks.lzs" : "archive.digitalworks.ps2", single ? "DigitalWorks LZS" : "DigitalWorks PS2 PAC",
    "DigitalWorks", single ? ".lzs" : ".pac")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(single ? "LZS\0"u8 : "PAC\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 13 || s.Length < 13) return false;
        if (single) return Magic(s, "LZS\0"u8) && s.ReadUInt32LE(4) >= 4 &&
            (s.ReadUInt8(8) & 15) == 15 && Magic(s, "TIM2"u8, 9);
        if (!Magic(s, "PAC\0"u8)) return false;
        int count = s.ReadInt32LE(8);
        long names = s.ReadUInt32LE(4);
        if (count <= 0 || count > l.MaxEntryCount || count * 72L > l.MaxIndexBytes) return false;
        if (names < 12 + count * 8L || names + 64L * count > s.Length || s.ReadUInt8(names) == 0) return false;
        long firstOffset = s.ReadUInt32LE(12), firstSize = s.ReadUInt32LE(16);
        if (firstOffset < 12 + count * 8L || firstOffset + firstSize > s.Length) return false;
        if (firstOffset + firstSize > names && firstOffset < names + 64L * count) return false;
        try
        {
            string firstName = Name(s.ReadBytesAt(names, 64));
            if (string.IsNullOrWhiteSpace(firstName)) return false;
            foreach (char ch in firstName)
                if (char.IsControl(ch)) return false;
        }
        catch (DecoderFallbackException) { return false; }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        if (single)
        {
            yield return Entry(s, Path.GetFileNameWithoutExtension(name) + ".tm2", 0, s.Length, 0);
            yield break;
        }
        int count = s.ReadInt32LE(8);
        long names = s.ReadUInt32LE(4);
        for (int i = 0; i < count; i++)
        {
            long pos = 12 + 8L * i;
            string path = Name(s.ReadBytesAt(names + i * 64L, 64));
            long offset = s.ReadUInt32LE(pos), size = s.ReadUInt32LE(pos + 4);
            Require(offset >= 12L + count * 8L && (offset + size <= names || offset >= names + 64L * count));
            yield return Entry(s, path, offset, size, 32);
        }
    }

    internal static Item Entry(IBinarySource s, string path, long offset, long size, byte fill)
    {
        Bounds(offset, size, s.Length);
        if (size < 4 || !Magic(s, "LZS\0"u8, offset)) return new Item(path, offset, size);
        Require(size >= 8);
        long unpacked = s.ReadUInt32LE(offset + 4);
        return new Item(path, offset, size, Decode: ctx =>
        {
            long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
            byte[] input = Bytes(s, offset + 8, size - 8, max, ctx.CancellationToken);
            byte[] data = Wave2.Lzss(input, Size(unpacked, max), fill, cancellationToken: ctx.CancellationToken);
            if (!data.AsSpan().StartsWith("LZS\0"u8)) return data;
            Require(data.Length >= 8);
            return Wave2.Lzss(data[8..], Size(U32(data, 4), max), fill, cancellationToken: ctx.CancellationToken);
        });
    }
}

internal sealed class ExternalIndexArchive(string engine, string tag, string indexExtension)
    : ClassicFormat($"archive.{engine.ToLowerInvariant()}.{tag.ToLowerInvariant()}", $"{engine} {tag}", engine, "." + tag.ToLowerInvariant()), IArchiveFormat
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 16 || !Extension(name)) return false;
        return tag switch
        {
            "PAC" => Magic(s, "PPAC-PAC"u8) || Magic(s, "FANA_V1.0.0.0"u8),
            "QPK" => Magic(s, "QPK\0"u8),
            "SPD" => Magic(s, "SFP\0"u8),
            _ => false
        };
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string name, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(name, source, context.Limits));
            string file = Path.ChangeExtension(Path.GetFileName(name), indexExtension);
            using var index = context.CompanionResolver is { } resolver
                ? await Wave7Batch1Helper.TryOpenCompanionCaseAsync(resolver, file, context).ConfigureAwait(false)
                : null;
            if (index == null) return Result<IArchiveSession>.Fail(DiagnosticCode.MissingCompanion, $"Missing index: {file}", name);
            // ClassicArchive consumes the entire index before returning the session.
            var bound = new BoundArchive(this, ReadIndex(name, source, context, index));
            return await bound.OpenAsync(name, source, context).ConfigureAwait(false);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(ex, name);
        }
    }

    private sealed class BoundArchive(ExternalIndexArchive owner, IEnumerable<Item> items)
        : ClassicArchive(owner.FormatId, owner.DisplayName, owner.EngineFamily)
    {
        protected override bool Matches(string name, IBinarySource s, ResourceLimits l) => true;
        protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c) => items;
    }

    private IEnumerable<Item> ReadIndex(string name, IBinarySource s, OperationContext c, IBinarySource index)
    {
        Size(index.Length, c.Limits.MaxIndexBytes);
        if (tag == "PAC")
        {
            Require(Magic(index, "PPAC-HED"u8) || Magic(index, "FANA_V1.0.0.0"u8));
            Require(index.Length >= 48 && (index.Length - 16) % 32 == 0);
            for (long p = 16; p < index.Length; p += 32)
            {
                string path = Name(index.ReadBytesAt(p, 16));
                yield return DigitalWorksPackage.Entry(s, path, index.ReadUInt32LE(p + 16) + 16L, index.ReadUInt32LE(p + 20), 0);
            }
        }
        else if (tag == "SPD")
        {
            Require(Magic(index, "SFP\0"u8));
            long alignment = index.ReadUInt32LE(12), names = index.ReadUInt32LE(32);
            Require(alignment > 0 && names > 32 && names % 16 == 0 && names < index.Length);
            for (long p = 32; p < names; p += 16)
            {
                long text = index.ReadUInt32LE(p);
                Require(text >= names && text < index.Length);
                string path = Name(index.ReadBytesAt(text, (int)Math.Min(index.Length - text, 4096)));
                yield return new Item(path, checked(alignment * index.ReadUInt32LE(p + 8)), index.ReadUInt32LE(p + 4));
            }
        }
        else
        {
            Require(Magic(index, "QPI\0"u8));
            int count = Size(index.ReadInt32LE(4), c.Limits.MaxEntryCount);
            Bounds(28, count * 8L, index.Length);
            string stem = Path.GetFileNameWithoutExtension(name);
            string ext = stem.Equals("TGA", StringComparison.OrdinalIgnoreCase) ? ".tga" : "";
            var items = new List<Item>();
            long end = s.Length;
            for (int i = count - 1; i >= 0; i--)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                long p = 28 + i * 8L, offset = index.ReadUInt32LE(p);
                int flags = index.ReadInt32LE(p + 4);
                if (flags <= 0) continue;
                Require(offset >= 4 && offset < end);
                string path = $"{stem}#{i:D5}{ext}";
                long length = end - offset;
                if ((flags & 0x40000000) != 0 && length >= 12 && Magic(s, "CZL\0"u8, offset))
                {
                    long packed = s.ReadUInt32LE(offset + 4), raw = flags & 0x3fffffff;
                    Require(packed <= length - 12);
                    items.Add(new Item(path, offset, length, raw, ctx =>
                        Inflate(Bytes(s, offset + 12, packed, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken),
                            raw, Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes))));
                }
                else items.Add(new Item(path, offset, length));
                end = offset;
            }
            items.Reverse();
            foreach (var item in items) yield return item;
        }
    }
}

internal sealed class HypatiaLpgImage() : ClassicImage("image.hypatia.lpg", "Hypatia LPG", "Hypatia", ".lpg")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length <= 1052 || l.MaxProbeBytes < 24 || s.ReadUInt32LE(0) != 1) return false;
        int depth = s.ReadInt32LE(4);
        if (depth is not (24 or 32)) return false;
        int pixels = Pixels(s.ReadInt32LE(16), s.ReadInt32LE(20), l) / 4;
        return 1052 + (depth == 24 ? 1L : 2L) * pixels == s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = s.ReadInt32LE(16), h = s.ReadInt32LE(20);
        bool alpha = s.ReadInt32LE(4) == 32;
        byte[] palette = Bytes(s, 28, 1024, c.Limits.MaxMetadataBytes);
        byte[] src = Bytes(s, 1052, s.Length - 1052, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba = new byte[Pixels(w, h, c.Limits)];
        int p = 0;
        for (int y = h - 1; y >= 0; y--)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            for (int x = 0; x < w; x++)
            {
                int index = src[p++] * 4, dst = 4 * (y * w + x);
                rgba[dst] = palette[index + 2];
                rgba[dst + 1] = palette[index + 1];
                rgba[dst + 2] = palette[index];
                rgba[dst + 3] = alpha ? src[p++] : (byte)255;
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
