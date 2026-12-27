namespace GalForge.Engines.Classic;

// Contiguous file tables with either absolute offsets or offsets relative to the end of the table.
public abstract class FixedRecordArchive(string id, string display, string family, string signature,
    int countAt, int start, int stride, params string[] extensions)
    : ClassicArchive(id, display, family, extensions)
{
    private readonly byte[] _signature = Encoding.ASCII.GetBytes(signature);
    protected virtual long RecordCount(IBinarySource s) => s.ReadUInt32LE(countAt);
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        s.Length >= start + stride && Magic(s, _signature) &&
        RecordCount(s) is > 0 and var count && count <= limits.MaxEntryCount &&
        start + (long)count * stride <= s.Length;

    protected abstract Item Record(byte[] table, int p, long data, IBinarySource s);

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        var table = Bytes(s, start, RecordCount(s) * stride, c.Limits.MaxIndexBytes);
        long data = start + (long)table.Length;
        for (int p = 0; p < table.Length; p += stride)
        {
            var item = Record(table, p, data, s);
            Require(item.Offset >= data, "Entry overlaps the file table.");
            yield return item;
        }
    }
}

public sealed class HunexHfaArchiveFormat() : FixedRecordArchive(
    "archive.hunex.hfa", "HuneX HFA", "HuneX", "HUNEXGGEFA10", 12, 16, 128, ".hfa")
{
    protected override Item Record(byte[] t, int p, long data, IBinarySource s) =>
        new(Name(t.AsSpan(p, 96)), data + U32(t, p + 96), U32(t, p + 100));
}

public sealed class SoftPalPacArchiveFormat() : FixedRecordArchive(
    "archive.softpal.pac", "SoftPal PAC", "SoftPal", "PAC \0\0\0\0", 8, 0x804, 40, ".pac")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        base.Matches(name, s, limits) && Magic(s, "EOF "u8, s.Length - 4);

    protected override Item Record(byte[] t, int p, long data, IBinarySource s)
    {
        long pos = U32(t, p + 36), len = U32(t, p + 32);
        Bounds(pos, len, s.Length - 4);
        return new(Name(t.AsSpan(p, 32)), pos, len);
    }
}

public sealed class KidLnkArchiveFormat() : FixedRecordArchive(
    "archive.kid.lnk", "KID LNK", "KID", "LNK\0", 4, 16, 32, ".dat", ".lnk")
{
    protected override Item Record(byte[] t, int p, long data, IBinarySource s)
    {
        uint size = U32(t, p + 4);
        return new(Name(t.AsSpan(p + 8, 24)), data + U32(t, p), size >> 1,
            UnavailableReason: (size & 1) == 0 ? null : "Compressed LNK entries are unsupported.");
    }
}

public sealed class RealLiveNwkArchiveFormat() : FixedRecordArchive(
    "archive.reallive.nwk", "RealLive NWK", "RealLive", "", 0, 4, 12, ".nwk")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || !base.Matches(name, s, limits)) return false;
        long pos = s.ReadUInt32LE(8), size = s.ReadUInt32LE(4);
        return pos >= 4 + 12L * s.ReadUInt32LE(0) && size >= 44 && pos + size <= s.Length &&
            s.ReadUInt16LE(pos) is 1 or 2 && s.ReadUInt16LE(pos + 2) is 8 or 16;
    }

    protected override Item Record(byte[] t, int p, long data, IBinarySource s) =>
        new($"{U32(t, p + 8):D5}.nwa", U32(t, p + 4), U32(t, p));
}

public sealed class MagesMpkArchiveFormat() : FixedRecordArchive(
    "archive.mages.mpk", "MAGES MPK", "MAGES / 5pb.", "MPK\0\0\0\x02\0", 8, 64, 256, ".mpk")
{
    protected override long RecordCount(IBinarySource s)
    {
        long count = base.RecordCount(s);
        if (count <= 1) return count;
        long last = 64L + (count - 1) * 256;
        if (last + 256 > s.Length) return count;
        for (int offset = 0; offset < 256; offset++)
        {
            if (s.ReadUInt8(last + offset) != 0) return count;
        }
        return count - 1;
    }

    protected override Item Record(byte[] t, int p, long data, IBinarySource s)
    {
        long pos = BinaryPrimitives.ReadInt64LittleEndian(t.AsSpan(p + 8));
        long len = BinaryPrimitives.ReadInt64LittleEndian(t.AsSpan(p + 16));
        long unpacked = BinaryPrimitives.ReadInt64LittleEndian(t.AsSpan(p + 24));
        string path = Name(t.AsSpan(p + 32, 224));
        Require(unpacked >= 0);
        return U32(t, p) switch
        {
            0 when len == unpacked => new(path, pos, len),
            1 => new(path, pos, len, unpacked, ctx =>
            {
                long budget = ctx.Limits.MaxMemoryCacheBytes;
                Size(checked(len + unpacked), budget);
                return Inflate(Bytes(s, pos, len, budget), unpacked, budget);
            }),
            _ => throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "Unsupported MPK compression mode.")
        };
    }
}

public sealed class AosArchiveFormat() : FixedRecordArchive(
    "archive.aos", "AOS", "AOS", "\0\0\0\0", 8, 273, 40, ".aos")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || !base.Matches(name, s, limits)) return false;
        long size = s.ReadUInt32LE(8);
        return size % 40 == 0 && size + 273 == s.ReadUInt32LE(4);
    }

    protected override long RecordCount(IBinarySource s) => s.ReadUInt32LE(8) / 40;

    protected override Item Record(byte[] t, int p, long data, IBinarySource s) =>
        new(Name(t.AsSpan(p, 32)), data + U32(t, p + 32), U32(t, p + 36));
}
