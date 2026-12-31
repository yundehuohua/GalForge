// Format reference (MIT): GARbro-Mod ArcFormats/Irrlicht/ArcARK.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class IrrlichtArkArchive()
    : LongTailArchive("Irrlicht", "ARK", ".ark")
{
    private const int NameFieldLen = 0x104;
    private const int RecordSize = 0x10C;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!LongTailProbe.Possible(s, l, 4 + RecordSize)) return false;
        int count = s.ReadInt32LE(0);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * RecordSize;
        if (indexBytes > l.MaxIndexBytes) return false;
        long firstOffset = 4L + indexBytes;
        if (firstOffset > s.Length) return false;
        if (s.ReadUInt32LE(4 + NameFieldLen) != firstOffset) return false;

        byte[] nameBuf = new byte[NameFieldLen];
        long pos = 4;
        for (int i = 0; i < count; i++, pos += RecordSize)
        {
            s.ReadExactlyAt(pos, nameBuf);
            if (!TryDecodeInvertedName(nameBuf, out string path) ||
                !Wave6Batch4Helper.TryNormalizeRelativePath(path, out _))
                return false;
            long off = s.ReadUInt32LE(pos + NameFieldLen);
            long size = s.ReadUInt32LE(pos + NameFieldLen + 4);
            if (off < firstOffset || off > s.Length - size)
                return false;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = s.ReadInt32LE(0);
        long firstOffset = Table(s, c.Limits, 4, count, RecordSize);
        byte[] nameBuf = new byte[NameFieldLen];
        long pos = 4;
        for (int i = 0; i < count; i++, pos += RecordSize)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            s.ReadExactlyAt(pos, nameBuf);
            string path = string.Empty;
            Require(TryDecodeInvertedName(nameBuf, out string rawPath) &&
                    Wave6Batch4Helper.TryNormalizeRelativePath(rawPath, out path),
                "Invalid ARK entry name.");
            long off = s.ReadUInt32LE(pos + NameFieldLen);
            long size = s.ReadUInt32LE(pos + NameFieldLen + 4);
            Require(off >= firstOffset, "Invalid ARK entry offset.");
            Bounds(off, size, s.Length);
            yield return new Item(path, off, size, size, ctx =>
            {
                long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                byte[] data = Bytes(s, off, size, max, ctx.CancellationToken);
                for (int j = 0; j < data.Length; j++)
                {
                    if ((j & 0xFFFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                    data[j] ^= 0xFF;
                }
                return data;
            });
        }
    }

    private static bool TryDecodeInvertedName(byte[] buffer, out string result)
    {
        result = string.Empty;
        int len = 0;
        for (; len < buffer.Length && buffer[len] != 0xFF; len++)
            buffer[len] ^= 0xFF;
        if (len == 0) return false;
        try
        {
            result = Sjis.GetString(buffer.AsSpan(0, len));
            return Wave7Batch1Helper.IsCleanName(result);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }
}
