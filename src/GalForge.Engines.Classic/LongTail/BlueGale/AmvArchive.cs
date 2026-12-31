// Format reference (MIT): GARbro-Mod ArcFormats/BlueGale/VideoAMV.cs & ImageZBM.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class BlueGaleAmvArchive()
    : ClassicArchive("archive.bluegale.amv", "BlueGale AMV Animation", "BlueGale", ".amv")
{
    private const int HeaderSize = 0x32;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("ampV"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < HeaderSize + 4 || l.MaxProbeBytes < HeaderSize)
            return false;
        if (!Magic(s, "ampV"u8) || s.ReadInt16LE(4) != 1)
            return false;
        uint unpackedSize = s.ReadUInt32LE(0x16);
        int count = s.ReadInt32LE(0x2A);
        if (unpackedSize == 0 || count <= 0 || count > l.MaxEntryCount)
            return false;

        long offset = HeaderSize;
        for (int i = 0; i < count; i++)
        {
            if (offset + 4 > s.Length) return false;
            long size = s.ReadUInt32LE(offset);
            offset += 4;
            if (offset > s.Length - size) return false;
            offset += size;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint unpackedSize = s.ReadUInt32LE(0x16);
        int count = Size(s.ReadInt32LE(0x2A), c.Limits.MaxEntryCount);
        Require(unpackedSize > 0 && count > 0, "Invalid AMV header.");
        long bmpSize = checked((long)unpackedSize + 0x36);
        string baseName = Path.GetFileNameWithoutExtension(Wave7Batch1Helper.BaseFileName(name));
        long offset = HeaderSize;

        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(offset, 4, s.Length);
            long size = s.ReadUInt32LE(offset);
            offset += 4;
            Bounds(offset, size, s.Length);
            long frameOff = offset;
            offset += size;

            yield return new Item($"{baseName}#{i:D4}.bmp", frameOff, size, bmpSize, ctx =>
            {
                long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                int outLen = Size(bmpSize, max);
                byte[] packed = Bytes(s, frameOff, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                byte[] output = new byte[outLen];
                UnpackZbm(packed, output, 0x0E, ctx.CancellationToken);
                output[0] = (byte)'B';
                output[1] = (byte)'M';
                BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(2, 4), (uint)outLen);
                int dibHeaderSize = I32(output, 0x0E);
                BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(0x0A, 4), checked((uint)(dibHeaderSize + 0x0E)));
                return output;
            });
        }
    }

    internal static void UnpackZbm(byte[] source, byte[] output, int dst, CancellationToken ct)
    {
        long bit = 1; // skip initial bit
        long totalBits = (long)source.Length * 8;

        int ReadBits(int count)
        {
            if (bit + count > totalBits) return -1;
            int value = 0;
            for (int i = 0; i < count; i++, bit++)
                value = (value << 1) | ((source[(int)(bit >> 3)] >> (7 - (int)(bit & 7))) & 1);
            return value;
        }

        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int code = ReadBits(8);
            if (code < 0) break;
            if (code > 0x7F)
            {
                int offset = ReadBits(10);
                Require(offset > 0, "Invalid AMV back-reference offset.");
                int count = Math.Min(code & 0x7F, output.Length - dst);
                Wave7Batch1Helper.CopyOverlapped(output, dst - offset, dst, count);
                dst += count;
            }
            else
            {
                if (code == 0) break;
                for (int i = 0; i < code && dst < output.Length; i++)
                {
                    int v = ReadBits(8);
                    Require(v >= 0, "Truncated AMV literal run.");
                    output[dst++] = (byte)v;
                }
            }
        }
    }
}
