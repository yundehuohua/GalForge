// Format references (MIT): GARbro-Mod ArcFormats/Ail/ArcAil.cs & ArcLNK2.cs (morkt).
namespace GalForge.Engines.Classic;

internal static class AilIndexHelper
{
    internal static bool TryReadIndex(
        string arcName,
        IBinarySource s,
        ResourceLimits limits,
        long tableStart,
        int count,
        bool strictDat,
        CancellationToken ct,
        out List<ClassicArchive.Item> items)
    {
        items = [];
        if (count <= 0 || count > limits.MaxEntryCount) return false;
        long indexBytes = (long)count * 4L;
        if (indexBytes > limits.MaxIndexBytes || tableStart + indexBytes >= s.Length) return false;

        byte[] table = Bytes(s, tableStart, indexBytes, limits.MaxIndexBytes, ct);
        string stem = Path.GetFileNameWithoutExtension(arcName);
        long offset = tableStart + indexBytes;
        var raw = new List<(int Index, long Offset, uint Size)>(Math.Min(count, 256));
        bool allActiveAtLeast6 = true;
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            uint size = U32(table, i * 4);
            if (size is 0 or uint.MaxValue) continue;
            if (offset + size > s.Length) return false;
            if (size < 6) allActiveAtLeast6 = false;
            raw.Add((i, offset, size));
            offset += size;
        }
        if (raw.Count == 0 || s.Length - offset > 0x80000) return false;

        bool sawMarker = false;
        var list = new List<ClassicArchive.Item>(raw.Count);
        byte[] preview = new byte[22];
        byte[] unpackedHead = new byte[4];
        foreach (var (idx, entOff, entSize) in raw)
        {
            if ((list.Count & 255) == 0) ct.ThrowIfCancellationRequested();
            long dataOff = entOff;
            long dataSize = entSize;
            long unpackedSize = entSize;
            bool isPacked = false;
            string ext = ".bin";

            if (entSize > 6)
            {
                uint sig = s.ReadUInt32LE(entOff);
                int extra = 6;
                if ((sig & 0xFFFF) == 1)
                {
                    uint unp = s.ReadUInt32LE(entOff + 2);
                    if (strictDat && unp > limits.MaxExtractionBytes * 2L)
                        return false;
                    isPacked = true;
                    unpackedSize = unp;
                    if (unp > 0) sawMarker = true;
                }
                else if (sig == 0 || Magic(s, "OggS"u8, entOff + 4))
                {
                    extra = 4;
                    sawMarker = true;
                }

                dataOff = entOff + extra;
                dataSize = entSize - extra;
                if (isPacked)
                {
                    int grab = (int)Math.Min(preview.Length, dataSize);
                    if (grab > 0)
                    {
                        s.ReadExactlyAt(dataOff, preview.AsSpan(0, grab));
                        Array.Clear(unpackedHead);
                        int got = LzssUnpackPrefix(preview.AsSpan(0, grab), unpackedHead);
                        if (got >= 4)
                        {
                            uint headSig = U32(unpackedHead, 0);
                            ext = DetectExt(unpackedHead, headSig);
                            if (ext != ".bin") sawMarker = true;
                        }
                    }
                }
                else if (dataSize >= 4)
                {
                    int grab = (int)Math.Min(12, dataSize);
                    s.ReadExactlyAt(dataOff, preview.AsSpan(0, grab));
                    uint headSig = U32(preview, 0);
                    if (headSig != 0)
                    {
                        ext = DetectExt(preview.AsSpan(0, grab), headSig);
                        if (ext != ".bin") sawMarker = true;
                    }
                }
            }

            string entryName = $"{stem}#{idx:D5}{ext}";
            if (isPacked)
            {
                long capOff = dataOff;
                long capSize = dataSize;
                long capUnpacked = unpackedSize;
                list.Add(new ClassicArchive.Item(entryName, capOff, capSize, capUnpacked, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    int outLen = Size(capUnpacked, max);
                    byte[] src = Bytes(s, capOff, capSize, max, ctx.CancellationToken);
                    byte[] output = new byte[outLen];
                    LzssUnpack(src, output, ctx.CancellationToken);
                    return output;
                }));
            }
            else
            {
                list.Add(new ClassicArchive.Item(entryName, dataOff, dataSize, dataSize));
            }
        }

        if (strictDat && !sawMarker && !(offset == s.Length && count >= 2 && allActiveAtLeast6))
            return false;

        items = list;
        return true;
    }

    private static string DetectExt(ReadOnlySpan<byte> head, uint sig) =>
        sig == 0xBA010000u ? ".mpg" : Wave2.DetectExt(head);

    internal static void LzssUnpack(ReadOnlySpan<byte> input, byte[] output, CancellationToken ct)
    {
        byte[] frame = new byte[0x1000];
        frame.AsSpan(0, 0xFEE).Fill(0x20);
        int framePos = 0xFEE;
        int src = 0;
        int dst = 0;
        int ctl = 0;
        while (dst < output.Length)
        {
            if ((dst & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            ctl >>= 1;
            if ((ctl & 0x100) == 0)
            {
                if (src >= input.Length) break;
                ctl = input[src++] | 0xFF00;
            }
            if ((ctl & 1) == 0)
            {
                if (src >= input.Length) break;
                byte v = input[src++];
                output[dst++] = v;
                frame[framePos] = v;
                framePos = (framePos + 1) & 0xFFF;
            }
            else
            {
                if (src + 1 >= input.Length) break;
                int offset = input[src++];
                int count = input[src++];
                offset |= (count & 0xF0) << 4;
                count = (count & 0x0F) + 3;
                for (int i = 0; i < count && dst < output.Length; i++)
                {
                    byte v = frame[offset & 0xFFF];
                    offset++;
                    frame[framePos] = v;
                    framePos = (framePos + 1) & 0xFFF;
                    output[dst++] = v;
                }
            }
        }
    }

    private static int LzssUnpackPrefix(ReadOnlySpan<byte> input, byte[] output)
    {
        byte[] frame = new byte[0x1000];
        frame.AsSpan(0, 0xFEE).Fill(0x20);
        int framePos = 0xFEE;
        int src = 0;
        int dst = 0;
        int ctl = 0;
        while (dst < output.Length)
        {
            ctl >>= 1;
            if ((ctl & 0x100) == 0)
            {
                if (src >= input.Length) break;
                ctl = input[src++] | 0xFF00;
            }
            if ((ctl & 1) == 0)
            {
                if (src >= input.Length) break;
                byte v = input[src++];
                output[dst++] = v;
                frame[framePos] = v;
                framePos = (framePos + 1) & 0xFFF;
            }
            else
            {
                if (src + 1 >= input.Length) break;
                int offset = input[src++];
                int count = input[src++];
                offset |= (count & 0xF0) << 4;
                count = (count & 0x0F) + 3;
                for (int i = 0; i < count && dst < output.Length; i++)
                {
                    byte v = frame[offset & 0xFFF];
                    offset++;
                    frame[framePos] = v;
                    framePos = (framePos + 1) & 0xFFF;
                    output[dst++] = v;
                }
            }
        }
        return dst;
    }
}

internal sealed class AilLnk2Archive()
    : ClassicArchive("archive.ail.lnk2", "Ail LNK2", "Ail", ".dat", ".lnk")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("LNK2"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 12 || l.MaxProbeBytes < 8 || !Magic(s, "LNK2"u8)) return false;
        long doubled = (long)s.ReadInt32LE(4) * 2;
        if (doubled <= 0 || doubled > l.MaxEntryCount) return false;
        return AilIndexHelper.TryReadIndex(name, s, l, 8, (int)doubled, strictDat: false, CancellationToken.None, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long doubled = (long)s.ReadInt32LE(4) * 2;
        int count = Size(doubled, c.Limits.MaxEntryCount);
        Require(AilIndexHelper.TryReadIndex(name, s, c.Limits, 8, count, strictDat: false, c.CancellationToken, out var items),
            "Invalid Ail LNK2 index.");
        return items;
    }
}

internal sealed class AilDatArchive()
    : ClassicArchive("archive.ail.dat", "Ail DAT", "Ail", ".dat", ".snl")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 12)) return false;
        int count = s.ReadInt32LE(0);
        return AilIndexHelper.TryReadIndex(name, s, l, 4, count, strictDat: true, CancellationToken.None, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0), c.Limits.MaxEntryCount);
        Require(AilIndexHelper.TryReadIndex(name, s, c.Limits, 4, count, strictDat: true, c.CancellationToken, out var items),
            "Invalid Ail DAT index.");
        return items;
    }
}
