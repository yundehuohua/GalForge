// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// G2/ImageBGRA.cs
namespace GalForge.Engines.Classic;

// G2 GCEX (ref ArcFormats/G2/ArcGCEX.cs)
public sealed class G2GcexArchiveFormat()
    : ClassicArchive("archive.g2.gcex", "G2 GCEX", "G2", ".pak")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("GCEX"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 0x30 || !Magic(s, "GCEX"u8) || s.ReadUInt32LE(4) != 0) return false;
        long indexOff = Wave2.I64At(s, 8);
        if (indexOff < 0x10 || indexOff + 0x20 > s.Length || !Magic(s, "GCE3"u8, indexOff)) return false;
        long count = s.ReadUInt32LE(indexOff + 0x18);
        return count > 0 && count <= limits.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long indexOff = Wave2.I64At(s, 8);
        bool indexPacked = s.ReadUInt32LE(indexOff + 4) == 0x11;
        long indexSize = s.ReadUInt32LE(indexOff + 8);
        int count = Size(s.ReadUInt32LE(indexOff + 0x18), c.Limits.MaxEntryCount);
        byte[] index;
        if (indexPacked)
        {
            Require(indexSize >= 0x28);
            int unpacked = Size(s.ReadUInt32LE(indexOff + 0x20), c.Limits.MaxIndexBytes);
            byte[] packed = Bytes(s, indexOff + 0x28, indexSize - 0x28, c.Limits.MaxIndexBytes);
            index = UnpackGce(packed, unpacked, c.CancellationToken);
        }
        else
        {
            Require(indexSize >= 0x20);
            index = Bytes(s, indexOff + 0x20, indexSize - 0x20, c.Limits.MaxIndexBytes);
        }
        int pIdx = 0, pName = checked(0x20 * count);
        long cur = 0x10;
        for (int i = 0; i < count; i++)
        {
            Require(pIdx + 0x20 <= index.Length && pName + 2 <= index.Length);
            int nameLen = U16(index, pName);
            Require(nameLen > 0 && pName + 2 + nameLen <= index.Length);
            long size = U32(index, pIdx + 0x18);
            long unpacked = U32(index, pIdx + 0x10);
            if (size != 0)
            {
                string entryName = Sjis.GetString(index, pName + 2, nameLen);
                long off = cur;
                Bounds(off, size, s.Length);
                bool packed = size != unpacked && size >= 8 && Magic(s, "GCE"u8, off);
                yield return packed
                    ? new(entryName, off, size, unpacked, ctx =>
                    {
                        long budget = ctx.Limits.MaxMemoryCacheBytes;
                        Size(checked(size + unpacked), budget);
                        return UnpackGce(Bytes(s, off, size, budget), (int)unpacked, ctx.CancellationToken);
                    })
                    : new(entryName, off, size);
                cur = checked(cur + size);
            }
            pIdx += 0x20;
            pName += 2 + nameLen;
        }
    }

    internal static byte[] UnpackGce(byte[] src, int unpackedSize, CancellationToken ct)
    {
        Require(unpackedSize >= 0);
        var output = new byte[unpackedSize];
        var frame = new int[0x10000];
        int pos = 0, dst = 0;
        while (src.Length - pos >= 8 && dst < output.Length)
        {
            ct.ThrowIfCancellationRequested();
            uint tag = U32(src, pos);
            int segLen = Size(U32(src, pos + 4), output.Length - dst);
            pos = checked(pos + 8);
            if (tag == 0x30454347u) // "GCE0"
            {
                Require(segLen <= src.Length - pos, "Truncated GCE0 segment.");
                src.AsSpan(pos, segLen).CopyTo(output.AsSpan(dst));
                pos = checked(pos + segLen);
                dst = checked(dst + segLen);
            }
            else if (tag == 0x31454347u) // "GCE1"
            {
                Require(src.Length - pos >= 16, "Truncated GCE1 header.");
                int dataLen = Size(U32(src, pos + 4), src.Length - pos - 16);
                int cmdLen = Size(U32(src, pos + 12), src.Length - pos - 16 - dataLen);
                int dp = checked(pos + 16), cmdBase = checked(dp + dataLen), cmdEnd = checked(cmdBase + cmdLen);
                int cpos = cmdBase, bitPos = 8;
                int GetBit()
                {
                    if (bitPos-- == 0)
                    {
                        cpos++;
                        bitPos = 7;
                        Require(cpos < cmdEnd, "Truncated GCE1 control stream.");
                    }
                    Require(cpos < cmdEnd, "Truncated GCE1 control stream.");
                    return (src[cpos] >> bitPos) & 1;
                }
                int GetLen()
                {
                    if (GetBit() != 0) return 0;
                    int digits = 0;
                    while (GetBit() == 0) { digits++; Require(digits < 31); }
                    int v = 1 << digits;
                    while (digits-- > 0) v |= GetBit() << digits;
                    return v;
                }
                int dstEnd = checked(dst + segLen), framePos = 0;
                while (dst < dstEnd)
                {
                    int n = GetLen();
                    Require(n >= 0 && n <= cmdBase - dp && n <= dstEnd - dst, "GCE1 literal overflow.");
                    for (int k = 0; k < n; k++)
                    {
                        frame[framePos] = dst;
                        byte b = src[dp++];
                        framePos = ((framePos << 8) | b) & 0xFFFF;
                        output[dst++] = b;
                    }
                    if (dst >= dstEnd) break;
                    n = checked(GetLen() + 1);
                    int match = frame[framePos];
                    Require(match >= 0 && match < dst && n > 0 && n <= dstEnd - dst, "GCE1 match overflow.");
                    for (int k = 0; k < n; k++)
                    {
                        frame[framePos] = dst;
                        byte b = output[match++];
                        framePos = ((framePos << 8) | b) & 0xFFFF;
                        output[dst++] = b;
                    }
                }
                pos = cmdEnd;
            }
            else
            {
                throw new InvalidDataException("Unknown GCE compression chunk.");
            }
        }
        Require(dst == output.Length, "Truncated GCE stream.");
        return output;
    }
}

public sealed class G2BgraImageDecoder() : ClassicImage("image.g2.bgra", "G2 BGRA", "G2", ".bgra", ".argb", ".arg")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("BGRA"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 0x10 && s.Length >= 0x10 && Magic(s, "BGRA"u8)
        && s.ReadUInt32LE(4) == 0x08080808u && s.ReadUInt32LE(8) > 0 && s.ReadUInt32LE(12) > 0;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = (int)s.ReadUInt32LE(8), h = (int)s.ReadUInt32LE(12);
        byte[] bgra = Bytes(s, 0x10, Pixels(w, h, c.Limits), c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        ClassicWave4Helper.BgraToRgbaInPlace(bgra);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, bgra)]));
    }
}
