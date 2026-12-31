// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// Silky's IFLS
public sealed class SilkysIflArchiveFormat() : ClassicArchive("archive.silkys.ifl", "Silky's IFLS", "Silky's", ".ifl")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("IFLS"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 36 || l.MaxProbeBytes < 12 || !Magic(s, "IFLS"u8)) return false;
        long dataOff = s.ReadUInt32LE(4);
        int count = s.ReadInt32LE(8);
        return count > 0 && count <= l.MaxEntryCount && dataOff > 12 && dataOff < s.Length && 12L + (long)count * 0x18 <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 12, (long)count * 0x18, c.Limits.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x18;
            string entryName = NameLenient(table.AsSpan(p, 0x10));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid IFLS entry name.");
            long off = U32(table, p + 0x10), size = U32(table, p + 0x14);
            Bounds(off, size, s.Length);
            if (!entryName.EndsWith(".grd", StringComparison.OrdinalIgnoreCase) && size > 12 && Magic(s, "CMP_"u8, off))
            {
                long unpacked = s.ReadUInt32LE(off + 4);
                long capturedOff = off + 12, capturedSize = size - 12;
                yield return new(entryName, off, size, unpacked, ctx =>
                {
                    byte[] raw = Bytes(s, capturedOff, capturedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return ClassicWave4Helper.UnpackLzss(raw, (int)unpacked, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken, frameFill: 0x20);
                });
            }
            else
            {
                yield return new(entryName, off, size);
            }
        }
    }
}

// Silky's AI6WIN
public sealed class SilkysAi6WinArchiveFormat() : ClassicArchive("archive.silkys.ai6win", "Silky's AI6WIN", "Silky's", ".arc")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 4 + 0x110 || l.MaxProbeBytes < 0x114) return false;
        int count = s.ReadInt32LE(0);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexSize = (long)count * 0x110;
        if (4 + indexSize > s.Length || indexSize > l.MaxIndexBytes) return false;
        byte[] first = Bytes(s, 4, 0x110, 0x110);
        if (!TryDecryptName(first.AsSpan(0, 0x104), out _)) return false;
        uint packed = BinaryPrimitives.ReadUInt32BigEndian(first.AsSpan(0x104, 4));
        uint unpacked = BinaryPrimitives.ReadUInt32BigEndian(first.AsSpan(0x108, 4));
        uint off = BinaryPrimitives.ReadUInt32BigEndian(first.AsSpan(0x10C, 4));
        return off >= 4 + indexSize && (long)off + packed <= s.Length && unpacked <= l.MaxExtractionBytes;
    }

    private static bool TryDecryptName(ReadOnlySpan<byte> raw, out string entryName)
    {
        entryName = string.Empty;
        int len = raw.IndexOf((byte)0);
        if (len == 0) return false;
        if (len < 0) len = raw.Length;
        byte[] buf = raw[..len].ToArray();
        byte key = unchecked((byte)(len + 1));
        for (int j = 0; j < len; j++)
        {
            buf[j] = unchecked((byte)(buf[j] - key--));
            if (buf[j] < 0x20 || buf[j] == 0x7F) return false;
        }
        entryName = NameLenient(buf);
        return Wave5Shared.IsCleanRelativeName(entryName);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0), c.Limits.MaxEntryCount);
        long indexSize = checked((long)count * 0x110);
        byte[] table = Bytes(s, 4, indexSize, c.Limits.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x110;
            Require(TryDecryptName(table.AsSpan(p, 0x104), out string entryName), "Invalid AI6WIN entry name.");
            long packed = BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(p + 0x104, 4));
            long unpacked = BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(p + 0x108, 4));
            long off = BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(p + 0x10C, 4));
            Require(off >= 4 + indexSize, "AI6WIN entry overlaps index.");
            Bounds(off, packed, s.Length);
            if (packed != unpacked)
            {
                long capturedOff = off, capturedPacked = packed, capturedUnpacked = unpacked;
                yield return new(entryName, capturedOff, capturedPacked, capturedUnpacked, ctx =>
                {
                    byte[] raw = Bytes(s, capturedOff, capturedPacked, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return ClassicWave4Helper.UnpackLzss(raw, (int)capturedUnpacked, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                });
            }
            else
            {
                yield return new(entryName, off, packed);
            }
        }
    }
}

// Silky's AWF
public sealed class SilkysAwfArchiveFormat() : ClassicArchive("archive.silkys.awf", "Silky's AWF", "Silky's", ".awf")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 4 + 0x34 || l.MaxProbeBytes < 0x38) return false;
        int count = s.ReadInt32LE(0);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexSize = (long)count * 0x34;
        if (4 + indexSize > s.Length || indexSize > l.MaxIndexBytes) return false;
        long off = s.ReadUInt32LE(4 + 0x20), size = s.ReadUInt32LE(4 + 0x24);
        return off >= 4 + indexSize && off + size <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0), c.Limits.MaxEntryCount);
        long indexSize = checked((long)count * 0x34);
        byte[] table = Bytes(s, 4, indexSize, c.Limits.MaxIndexBytes);
        bool isMp3 = string.Equals(Path.GetFileName(name), "voice.awf", StringComparison.OrdinalIgnoreCase);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x34;
            string entryName = NameLenient(table.AsSpan(p, 0x20));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid AWF entry name.");
            long off = U32(table, p + 0x20), size = U32(table, p + 0x24);
            Bounds(off, size, s.Length);
            if (isMp3)
            {
                yield return new(Path.ChangeExtension(entryName, ".mp3"), off, size);
            }
            else
            {
                long capturedOff = off, capturedSize = size;
                yield return new(entryName, capturedOff, capturedSize, checked(44 + capturedSize), ctx =>
                {
                    int pcmLen = Size(capturedSize, ctx.Limits.MaxMemoryCacheBytes - 44);
                    byte[] wav = new byte[44 + pcmLen];
                    ClassicWavHelper.WritePcm16WavHeader(wav, 22050, 2, pcmLen);
                    s.ReadExactlyAt(capturedOff, wav.AsSpan(44, pcmLen));
                    return wav;
                });
            }
        }
    }
}
