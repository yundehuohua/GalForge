// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// SAS5 IAR image archive (ref ArcFormats/Sas5/ArcIAR.cs)
public sealed class Sas5IarArchiveFormat()
    : ClassicArchive("archive.sas5.iar", "SAS5 IAR", "SAS5", ".iar")
{
    // A v4 writer counts one extra slot, but the first payload starts immediately
    // after the real table. Only accept that exact layout. Validate all offsets in Index.
    private static int EntryCount(IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 36 || limits.MaxProbeBytes < 36 || !Magic(s, "iar "u8)) return 0;
        int ver = s.ReadUInt16LE(4);
        int stride = ver < 3 ? 4 : 8;
        if (ver is < 1 or > 4 || s.Length < 32 + stride || limits.MaxProbeBytes < 32 + stride) return 0;
        long count = s.ReadUInt32LE(0x1C);
        if (count == 0 || count < s.ReadUInt32LE(0x18) || count > limits.MaxEntryCount) return 0;
        long first = stride == 4 ? s.ReadUInt32LE(32) : Wave2.I64At(s, 32);
        if (first >= s.Length) return 0;
        if (ver == 4 && count > 1 && first == 32 + (count - 1) * stride) count--;
        return first >= 32 + count * stride ? checked((int)count) : 0;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) => EntryCount(s, limits) > 0;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int ver = s.ReadUInt16LE(4);
        int count = EntryCount(s, c.Limits);
        Require(count > 0, "Invalid SAS5 IAR offset table.");
        int stride = ver < 3 ? 4 : 8;
        byte[] table = Bytes(s, 0x20, (long)count * stride, c.Limits.MaxIndexBytes);
        string baseName = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrEmpty(baseName)) baseName = "iar";
        long readOff(int i) => stride == 4 ? U32(table, i * 4) : Wave2.I64(table, i * 8);
        long cur = readOff(0);
        Require(cur >= 0x20L + table.Length && cur <= s.Length);
        for (int i = 0; i < count; i++)
        {
            long next = i + 1 == count ? s.Length : readOff(i + 1);
            Require(next >= cur && next <= s.Length);
            // Empty slots share the following offset. Keep the original IDs for delta references.
            if (next > cur) yield return new($"{baseName}#{i:D5}.iarbin", cur, next - cur);
            cur = next;
        }
    }
}

// SAS5 WAR audio archive (ref ArcFormats/Sas5/ArcWAR.cs)
public sealed class Sas5WarArchiveFormat()
    : ClassicArchive("archive.sas5.war", "SAS5 WAR", "SAS5", ".war")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("war "u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 0x28 || !Magic(s, "war "u8)) return false;
        long count = s.ReadUInt32LE(8), stride = s.ReadUInt32LE(12);
        if (count <= 0 || count > limits.MaxEntryCount || stride < 0x18 || 0x10 + count * stride > s.Length)
            return false;
        long off = s.ReadUInt32LE(0x10), size = s.ReadUInt32LE(0x14);
        return off >= 0x10 + count * stride && checked(off + size) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(8), c.Limits.MaxEntryCount);
        int stride = Size(s.ReadUInt32LE(12), 4096);
        Require(stride >= 0x18);
        byte[] table = Bytes(s, 0x10, (long)count * stride, c.Limits.MaxIndexBytes);
        string baseName = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrEmpty(baseName)) baseName = "war";
        for (int i = 0, p = 0; i < count; i++, p += stride)
        {
            long off = U32(table, p), size = U32(table, p + 4);
            int fmt = table[p + 0x14];
            Require(off >= 0x10L + table.Length);
            Bounds(off, size, s.Length);
            yield return fmt switch
            {
                0 => new($"{baseName}#{i:D5}.wav", off, size, size + 20,
                    ctx => Wave2.BuildWav(Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes))),
                2 => new($"{baseName}#{i:D5}.ogg", off, size),
                _ => new($"{baseName}#{i:D5}.bin", off, size)
            };
        }
    }
}

// SAS5 GAR video/resource archive (ref ArcFormats/Sas5/ArcGAR.cs)
public sealed class Sas5GarArchiveFormat()
    : ClassicArchive("archive.sas5.gar", "SAS5 GAR", "SAS5", ".gar")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("GAR "u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 0x40 || !Magic(s, "GAR "u8) || s.ReadUInt32LE(4) != 1) return false;
        long indexOff = s.ReadUInt32LE(8);
        if (indexOff < 0x18 || indexOff + 0x20 > s.Length) return false;
        long count = (long)s.ReadUInt32LE(indexOff) - 1;
        return count > 0 && count <= limits.MaxEntryCount && checked(indexOff + 0x20 + count * 0x14) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long indexOff = s.ReadUInt32LE(8);
        int blockStart = unchecked((int)s.ReadUInt32LE(0x14));
        int count = Size((long)s.ReadUInt32LE(indexOff) - 1, c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, indexOff + 0x20, count * 0x14L, c.Limits.MaxIndexBytes);
        string baseName = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrEmpty(baseName)) baseName = "gar";
        for (int i = 0, p = 0; i < count; i++, p += 0x14)
        {
            int block = I32(table, p);
            if (block == blockStart) continue;
            long off = U32(table, p + 4), size = U32(table, p + 12);
            Bounds(off, size, s.Length);
            string ext = block > blockStart ? ".bin" : ".meta";
            yield return new($"{baseName}#{i:D5}{ext}", off, size);
        }
    }
}

// SAS5 SEC5 resource index archive (ref ArcFormats/Sas5/ArcSec5.cs)
public sealed class Sas5Sec5ArchiveFormat()
    : ClassicArchive("archive.sas5.sec5", "SAS5 SEC5", "SAS5", ".sec5")
{
    internal static void DecryptCodeSection(byte[] code)
    {
        byte key = 0;
        for (int i = 0; i < code.Length; i++)
        {
            int x = code[i] + 18;
            code[i] ^= key;
            key = unchecked((byte)(key + x));
        }
    }

    internal static Dictionary<string, (long Offset, long Size)> ReadSectionMap(IBinarySource s, CancellationToken ct)
    {
        var map = new Dictionary<string, (long Offset, long Size)>(StringComparer.Ordinal);
        long pos = 8;
        byte[] tag = new byte[4];
        while (pos + 8 <= s.Length)
        {
            ct.ThrowIfCancellationRequested();
            s.ReadExactlyAt(pos, tag);
            if (!Wave6Batch5Helper.IsAsciiTag(tag)) break;
            string secName = Encoding.ASCII.GetString(tag);
            if (secName == "ENDS") break;
            uint size = s.ReadUInt32LE(pos + 4);
            pos += 8;
            Bounds(pos, size, s.Length);
            map[secName] = (pos, size);
            pos = checked(pos + size);
        }
        return map;
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("SEC5"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 16 || !Magic(s, "SEC5"u8)) return false;
        byte[] tag = new byte[4];
        s.ReadExactlyAt(8, tag);
        if (!Wave6Batch5Helper.IsUpperTag(tag)) return false;
        if (tag.AsSpan().SequenceEqual("ENDS"u8)) return false;
        uint size = s.ReadUInt32LE(12);
        return 16L + size <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        var items = new List<Item>();
        long pos = 8;
        byte[] tag = new byte[4];
        while (pos + 8 <= s.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            s.ReadExactlyAt(pos, tag);
            Require(Wave6Batch5Helper.IsAsciiTag(tag), "Invalid SEC5 section tag.");
            string secName = Encoding.ASCII.GetString(tag);
            if (secName == "ENDS") break;
            uint size = s.ReadUInt32LE(pos + 4);
            pos += 8;
            Bounds(pos, size, s.Length);
            long capturedOff = pos, capturedSize = size;
            if (secName == "CODE")
            {
                items.Add(new(secName, capturedOff, capturedSize, capturedSize, ctx =>
                {
                    byte[] data = Bytes(s, capturedOff, capturedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    DecryptCodeSection(data);
                    return data;
                }));
            }
            else
            {
                items.Add(new(secName, capturedOff, capturedSize));
            }
            pos = checked(pos + size);
        }
        return items;
    }
}

// SAS5 SEP5 patched resource index archive (ref ArcFormats/Sas5/ArcSec5.cs)
public sealed class Sas5Sep5ArchiveFormat()
    : ClassicFormat("archive.sas5.sep5", "SAS5 SEP5", "SAS5", ".sep5"), IArchiveFormat
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("SEP5"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 16 || !Magic(s, "SEP5"u8)) return false;
        byte[] tag = new byte[4];
        s.ReadExactlyAt(8, tag);
        if (!Wave6Batch5Helper.IsUpperTag(tag)) return false;
        if (tag.AsSpan().SequenceEqual("ENDS"u8)) return false;
        uint size = s.ReadUInt32LE(12);
        return 16L + size <= s.Length;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        IBinarySource? sec5Source = null;
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid SEP5 signature or header.");

            var sections = new List<(string Name, long Offset, uint Size)>();
            string? oldfName = null;
            long pos = 8;
            byte[] tag = new byte[4];
            while (pos + 8 <= source.Length)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                source.ReadExactlyAt(pos, tag);
                Require(Wave6Batch5Helper.IsAsciiTag(tag), "Invalid SEP5 section tag.");
                string secName = Encoding.ASCII.GetString(tag);
                if (secName == "ENDS") break;
                uint size = source.ReadUInt32LE(pos + 4);
                pos += 8;
                Bounds(pos, size, source.Length);
                if (secName == "OLDF")
                {
                    Require(size > 0x18, "Truncated SEP5 OLDF section.");
                    byte[] rawOld = Bytes(source, pos + 0x18, size - 0x18, context.Limits.MaxMetadataBytes, context.CancellationToken);
                    int nul = rawOld.AsSpan().IndexOf((byte)0);
                    string rawText = Encoding.ASCII.GetString(rawOld, 0, nul < 0 ? rawOld.Length : nul);
                    oldfName = Path.GetFileName(rawText.Replace('\\', '/'));
                }
                else
                {
                    sections.Add((secName, pos, size));
                }
                pos = checked(pos + size);
            }

            if (string.IsNullOrWhiteSpace(oldfName))
                throw new InvalidDataException("SEP5 archive is missing OLDF base reference.");
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"SEP5 requires companion base index '{oldfName}'.");

            var opened = await context.CompanionResolver.TryOpenCompanionAsync(oldfName, context).ConfigureAwait(false);
            if (!opened.IsSuccess)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing SEP5 companion '{oldfName}'.");
            sec5Source = opened.Value;
            Require(Magic(sec5Source, "SEC5"u8), "Invalid companion SEC5 signature.");
            var sec5Map = Sas5Sec5ArchiveFormat.ReadSectionMap(sec5Source, context.CancellationToken);

            var items = new List<Wave6Batch5Helper.SessionItem>(sections.Count);
            foreach (var (secName, off, size) in sections)
            {
                Require(size >= 1, "Empty SEP5 patch section.");
                Require(sec5Map.TryGetValue(secName, out var baseEntry), $"SEP5 section '{secName}' missing from base SEC5.");
                byte ptype = source.ReadUInt8(off);
                long patchOff = off + 1;
                long patchSize = size - 1;
                long unpackedSize;
                switch (ptype)
                {
                    case 0:
                        Require(size == 1, "Invalid SEP5 unchanged section size.");
                        unpackedSize = baseEntry.Size;
                        break;
                    case 1:
                        unpackedSize = patchSize;
                        break;
                    case 2:
                        Require(patchSize >= 0x1D, "Truncated SEP5 delta patch header.");
                        if (secName == "CODE")
                        {
                            byte[] tmp = Bytes(source, patchOff, 0x1D, 0x1D, context.CancellationToken);
                            Sas5Sec5ArchiveFormat.DecryptCodeSection(tmp);
                            unpackedSize = U32(tmp, 0x19);
                        }
                        else
                        {
                            unpackedSize = source.ReadUInt32LE(patchOff + 0x19);
                        }
                        break;
                    default:
                        throw new InvalidDataException($"Unsupported SEP5 patch type {ptype}.");
                }

                string capturedName = secName;
                byte capturedType = ptype;
                long capturedPatchOff = patchOff, capturedPatchSize = patchSize, capturedUnpacked = unpackedSize;
                long capturedBaseOff = baseEntry.Offset, capturedBaseSize = baseEntry.Size;
                var localSec5 = sec5Source;
                items.Add(new(capturedName, capturedPatchOff, capturedPatchSize, capturedUnpacked, ctx =>
                {
                    byte[] result = OpenPatchedSection(
                        source, localSec5, capturedName, capturedType,
                        capturedBaseOff, capturedBaseSize,
                        capturedPatchOff, capturedPatchSize, capturedUnpacked, ctx);
                    return new MemoryBinarySource(result);
                }));
            }

            Require(items.Count > 0, "Empty SEP5 archive.");
            return Result<IArchiveSession>.Ok(new Wave6Batch5Helper.CustomSession(this, virtualName, source, items, sec5Source));
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            if (sec5Source is not null)
                await sec5Source.DisposeAsync().ConfigureAwait(false);
            return Failure<IArchiveSession>(e, virtualName);
        }
    }

    private static byte[] OpenPatchedSection(
        IBinarySource sep5, IBinarySource sec5, string secName, byte ptype,
        long baseOff, long baseSize, long patchOff, long patchSize, long unpackedSize, OperationContext ctx)
    {
        byte[] src = Bytes(sec5, baseOff, baseSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
        if (secName == "CODE") Sas5Sec5ArchiveFormat.DecryptCodeSection(src);
        if (ptype == 0) return src;

        byte[] patch = Bytes(sep5, patchOff, patchSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
        if (secName == "CODE") Sas5Sec5ArchiveFormat.DecryptCodeSection(patch);
        if (ptype == 1) return patch;

        Require(patch.Length >= 0x1D, "Truncated SEP5 delta patch.");
        byte flags = patch[0];
        uint[] psizes = [U32(patch, 1), U32(patch, 5), U32(patch, 9)];
        uint[] usizes = [U32(patch, 13), U32(patch, 17), U32(patch, 21)];
        byte[][] bufs = new byte[3][];
        int p = 0x1D;
        for (int i = 0; i < 3; i++)
        {
            Bounds(p, psizes[i], patch.Length);
            byte[] packed = new byte[psizes[i]];
            Buffer.BlockCopy(patch, p, packed, 0, packed.Length);
            p += packed.Length;
            bufs[i] = (flags & (1 << i)) != 0
                ? Wave6Batch5Helper.UnpackIarLz(packed, Size(usizes[i], ctx.Limits.MaxMemoryCacheBytes), ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken)
                : packed;
        }

        byte[] output = new byte[Size(unpackedSize, ctx.Limits.MaxMemoryCacheBytes)];
        ApplyPatch(src, output, bufs[0], bufs[1], bufs[2]);
        return output;
    }

    private static void ApplyPatch(byte[] original, byte[] output, byte[] control, byte[] basic, byte[] append)
    {
        int origIdx = 0, outIdx = 0, basicIdx = 0, appendIdx = 0;
        int count = control.Length / 12;
        for (int i = 0; i < count; i++)
        {
            int cp = i * 12;
            int baseLen = I32(control, cp);
            int tailLen = I32(control, cp + 4);
            int skipOff = I32(control, cp + 8);
            Require(baseLen >= 0 && tailLen >= 0, "Invalid SEP5 patch control record.");
            Bounds(basicIdx, baseLen, basic.Length);
            Bounds(origIdx, baseLen, original.Length);
            Bounds(appendIdx, tailLen, append.Length);
            Bounds(outIdx, checked(baseLen + tailLen), output.Length);
            for (int j = 0; j < baseLen; j++)
                output[outIdx + j] = unchecked((byte)(basic[basicIdx + j] + original[origIdx + j]));
            Buffer.BlockCopy(append, appendIdx, output, outIdx + baseLen, tailLen);
            basicIdx += baseLen;
            appendIdx += tailLen;
            origIdx = checked(origIdx + baseLen + skipOff);
            outIdx += baseLen + tailLen;
        }
    }
}
