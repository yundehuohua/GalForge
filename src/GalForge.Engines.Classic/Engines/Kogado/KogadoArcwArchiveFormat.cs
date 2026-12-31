// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// Kogado ARCW
public sealed class KogadoArcwArchiveFormat() : ClassicArchive("archive.kogado.arcw", "Kogado ARCW", "Kogado", ".arc")
{
    private const uint ArcwMagic = 0xA8BCADBEu; // ~"ARCW"

    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [ArcwMagic]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        s.Length >= 0x28 && l.MaxProbeBytes >= 0x10 && s.ReadUInt32LE(0) == ArcwMagic;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long baseOff = s.ReadUInt32LE(0xC);
        long pos = 0x10;
        byte[] filenames = ReadChunk(s, ref pos, c.Limits.MaxIndexBytes, c.CancellationToken);
        byte[] index = ReadChunk(s, ref pos, c.Limits.MaxIndexBytes, c.CancellationToken);
        Require(index.Length >= 4, "Truncated Kogado ARCW index.");
        int sectionCount = Size(I32(index, 0), c.Limits.MaxEntryCount);
        int sp = 4;
        var items = new List<Item>();

        string ReadUtf16Name(int off)
        {
            Require(off >= 0 && off < filenames.Length, "Invalid Kogado ARCW filename offset.");
            int end = off;
            while (end + 1 < filenames.Length && !(filenames[end] == 0 && filenames[end + 1] == 0))
                end += 2;
            return Encoding.Unicode.GetString(filenames, off, end - off);
        }

        for (int sec = 0; sec < sectionCount; sec++)
        {
            Require(sp + 0x10 <= index.Length, "Truncated Kogado ARCW section header.");
            var tag = index.AsSpan(sp, 4);
            int count = Size(I32(index, sp + 8), c.Limits.MaxEntryCount);
            int secSize = Size(I32(index, sp + 0xC), c.Limits.MaxIndexBytes);
            Require(sp + 0x10 + secSize <= index.Length, "Truncated Kogado ARCW section payload.");
            int namePos = sp + 0x10;
            int layoutPos = namePos + 4 * count;

            if (tag.SequenceEqual("DDS\0"u8))
            {
                Require(layoutPos + 4 <= index.Length, "Truncated ARCW DDS header table.");
                int hdrCount = Size(I32(index, layoutPos), c.Limits.MaxEntryCount);
                layoutPos += 4;
                var headers = new byte[hdrCount][];
                for (int h = 0; h < hdrCount; h++)
                {
                    Require(layoutPos + 0xC <= index.Length, "Truncated ARCW DDS header.");
                    uint pfFlags = U32(index, layoutPos);
                    uint width = U32(index, layoutPos + 4);
                    uint height = U32(index, layoutPos + 8);
                    headers[h] = BuildDdsHeader(width, height, pfFlags);
                    layoutPos += 0xC;
                }
                for (int j = 0; j < count; j++)
                {
                    Require(namePos + 4 <= index.Length && layoutPos + 0x14 <= index.Length, "Truncated ARCW DDS entry.");
                    string entryName = ReadUtf16Name(I32(index, namePos));
                    long off = baseOff + U32(index, layoutPos);
                    long rawSize = U32(index, layoutPos + 4);
                    long unpacked = U32(index, layoutPos + 0xC);
                    int hdrId = I32(index, layoutPos + 0x10);
                    Require(hdrId >= 0 && hdrId < headers.Length, "Invalid ARCW DDS header id.");
                    Require(off >= 0 && off <= s.Length && rawSize <= (s.Length - off) + 0x14, "Kogado ARCW entry exceeds archive bounds.");
                    long clampedSize = Math.Min(rawSize, Math.Max(0, s.Length - off));
                    Bounds(off, clampedSize, s.Length);
                    byte[] ddsHdr = headers[hdrId];
                    items.Add(new(entryName, off, clampedSize, ddsHdr.Length + unpacked, ctx =>
                    {
                        byte[] raw = Bytes(s, off, clampedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                        Invert(raw);
                        byte[] pixels = ClassicWave4Helper.UnpackLzss(raw, Size(unpacked, ctx.Limits.MaxMemoryCacheBytes),
                            ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                        byte[] dds = new byte[ddsHdr.Length + pixels.Length];
                        ddsHdr.CopyTo(dds, 0);
                        pixels.CopyTo(dds, ddsHdr.Length);
                        return dds;
                    }));
                    namePos += 4;
                    layoutPos += 0x14;
                }
            }
            else if (tag.SequenceEqual("OVA\0"u8))
            {
                Require(layoutPos + 8 <= index.Length, "Truncated ARCW OVA header table.");
                int hdrCount = Size(I32(index, layoutPos + 4), c.Limits.MaxEntryCount);
                layoutPos += 8;
                var headers = new byte[hdrCount][];
                for (int h = 0; h < hdrCount; h++)
                {
                    Require(layoutPos + 12 <= index.Length, "Truncated ARCW OVA header.");
                    int hdrLen = Size(I32(index, layoutPos + 8), c.Limits.MaxIndexBytes);
                    layoutPos += 12;
                    Require(layoutPos + hdrLen <= index.Length, "Truncated ARCW OVA header bytes.");
                    headers[h] = index.AsSpan(layoutPos, hdrLen).ToArray();
                    layoutPos += hdrLen;
                }
                for (int j = 0; j < count; j++)
                {
                    Require(namePos + 4 <= index.Length && layoutPos + 0xC <= index.Length, "Truncated ARCW OVA entry.");
                    string entryName = ReadUtf16Name(I32(index, namePos));
                    long off = baseOff + U32(index, layoutPos);
                    long unpacked = U32(index, layoutPos + 4);
                    int hdrId = I32(index, layoutPos + 8);
                    Require(hdrId >= 0 && hdrId < headers.Length, "Invalid ARCW OVA header id.");
                    byte[] hdr = headers[hdrId];
                    long size = unpacked - hdr.Length;
                    Bounds(off, size, s.Length);
                    items.Add(new(entryName, off, size, unpacked, ctx =>
                    {
                        byte[] raw = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                        Invert(raw);
                        byte[] combined = new byte[hdr.Length + raw.Length];
                        hdr.CopyTo(combined, 0);
                        raw.CopyTo(combined, hdr.Length);
                        return combined;
                    }));
                    namePos += 4;
                    layoutPos += 0xC;
                }
            }
            else
            {
                for (int j = 0; j < count; j++)
                {
                    Require(namePos + 4 <= index.Length && layoutPos + 0x10 <= index.Length, "Truncated ARCW entry.");
                    string entryName = ReadUtf16Name(I32(index, namePos));
                    long off = baseOff + U32(index, layoutPos);
                    long rawSize = U32(index, layoutPos + 4);
                    long unpacked = U32(index, layoutPos + 0xC);
                    Require(off >= 0 && off <= s.Length && rawSize <= (s.Length - off) + 0x14, "Kogado ARCW entry exceeds archive bounds.");
                    long clampedSize = Math.Min(rawSize, Math.Max(0, s.Length - off));
                    Bounds(off, clampedSize, s.Length);
                    items.Add(new(entryName, off, clampedSize, unpacked, ctx =>
                    {
                        byte[] raw = Bytes(s, off, clampedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                        Invert(raw);
                        return ClassicWave4Helper.UnpackLzss(raw, Size(unpacked, ctx.Limits.MaxMemoryCacheBytes),
                            ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    }));
                    namePos += 4;
                    layoutPos += 0x10;
                }
            }
            sp += 0x10 + secSize;
        }
        return items;
    }

    private static byte[] ReadChunk(IBinarySource s, ref long pos, long maxBytes, CancellationToken ct)
    {
        Bounds(pos, 12, s.Length);
        int size = s.ReadInt32LE(pos);
        int unpacked = s.ReadInt32LE(pos + 8);
        Require(size > 12 && unpacked > 0, "Invalid Kogado ARCW chunk header.");
        Bounds(pos, size, s.Length);
        byte[] raw = Bytes(s, pos + 12, size - 12, maxBytes, ct);
        Invert(raw);
        pos += size;
        return ClassicWave4Helper.UnpackLzss(raw, Size(unpacked, maxBytes), maxBytes, ct);
    }

    private static void Invert(byte[] data)
    {
        for (int i = 0; i < data.Length; i++) data[i] ^= 0xFF;
    }

    private static byte[] BuildDdsHeader(uint width, uint height, uint pfFlags)
    {
        byte[] h = new byte[128];
        "DDS "u8.CopyTo(h);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(4), 124);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(8), 0x1 | 0x2 | 0x4 | 0x8 | 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(12), height);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(16), width);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(20), checked(width * 4));
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(76), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(80), (pfFlags & 1u) | 0x40u); // DDPF_RGB (+ optional DDPF_ALPHAPIXELS)
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(88), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(92), 0x00FF0000);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(96), 0x0000FF00);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(100), 0x000000FF);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(104), (pfFlags & 1) != 0 ? 0xFF000000u : 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(108), 0x1000);
        return h;
    }
}
