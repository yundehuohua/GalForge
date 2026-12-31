// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
using System.Globalization;

namespace GalForge.Engines.Classic;

// SoftPal PAC v1
public sealed class SoftPalPacV1ArchiveFormat() : ClassicArchive("archive.softpal.pac1", "SoftPal PAC v1", "SoftPal", ".pac")
{
    private const int IndexOffset = 0x3FE;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < IndexOffset + 24 || l.MaxProbeBytes < IndexOffset + 40) return false;
        return TryDetectNameLength(s, l, out _, out _);
    }

    private static bool TryDetectNameLength(IBinarySource s, ResourceLimits l, out int count, out int nameLen)
    {
        count = 0;
        nameLen = 0;
        int c = s.ReadInt32LE(0);
        if (c <= 0 || c > l.MaxEntryCount) return false;
        foreach (int candidateLen in (ReadOnlySpan<int>)[0x20, 0x10])
        {
            long tableSize = (long)c * (candidateLen + 8);
            long firstOffPos = IndexOffset + candidateLen + 4;
            if (firstOffPos + 4 > s.Length || tableSize > l.MaxIndexBytes) continue;
            long expectedFirst = IndexOffset + tableSize;
            if (expectedFirst < s.Length && s.ReadUInt32LE(firstOffPos) == expectedFirst)
            {
                count = c;
                nameLen = candidateLen;
                return true;
            }
        }
        return false;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryDetectNameLength(s, c.Limits, out int count, out int nameLen), "Invalid SoftPal PAC v1 header.");
        int stride = nameLen + 8;
        byte[] table = Bytes(s, IndexOffset, (long)count * stride, c.Limits.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            int p = i * stride;
            string entryName = NameLenient(table.AsSpan(p, nameLen));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid SoftPal PAC v1 entry name.");
            long size = U32(table, p + nameLen);
            long off = U32(table, p + nameLen + 4);
            Bounds(off, size, s.Length);
            if (SoftPalPacArchiveFormat.ShouldDecryptScript(entryName, size, s, off))
            {
                yield return new(entryName, off, size, size, ctx =>
                    SoftPalPacArchiveFormat.DecryptSoftpalScript(
                        Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken)));
            }
            else
            {
                yield return new(entryName, off, size);
            }
        }
    }
}

// Softpal VAFS archive with ADPCM audio decoding (ref ArcFormats/Softpal/ArcVAFS.cs)
public sealed class SoftpalVafsArchiveFormat()
    : ClassicArchive("archive.softpal.vafs", "Softpal VAFS", "Softpal", ".052", ".054", ".055", ".056", ".058")
{
    private const string WaveTable1DeltaZlibB64 =
        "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";

    private static readonly sbyte[] WaveTable2Units =
    [
        -17,-14,-12,-10,-8,-7,-5,-4,-3,-2,-2,-1,-1,0,0,0,1,1,1,1,1,1,1,2,2,2,2,2,3,3,3,3,
        4,4,4,5,5,6,6,7,7,8,8,9,9,10,10,11,12,12,13,14,14,15,16,17,17,18,19,20,21,22,23,24,
        25,26,27,28,29,30,31,32,33,34,35,36,38,39,40,41,43,44,45,47,48,49,51,52,54,55,57,58,60,61,63,63,
        63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63,63
    ];

    private static readonly Lazy<short[]> WaveTable1 = new(LoadWaveTable1);
    private static readonly Lazy<short[]> WaveTable2 = new(LoadWaveTable2);

    private static short[] LoadWaveTable1()
    {
        byte[] comp = Convert.FromBase64String(WaveTable1DeltaZlibB64);
        byte[] delta = Wave6Batch5Helper.ReadZlibExact(comp, 0, comp.Length, 64 * 128, 64 * 128, CancellationToken.None);
        short[] table = new short[64 * 256];
        for (int r = 0; r < 64; r++)
        {
            for (int c = 0; c < 128; c++)
            {
                int left = c > 0 ? table[r * 256 + c - 1] : 0;
                int up = r > 0 ? table[(r - 1) * 256 + c] : 0;
                int ul = (r > 0 && c > 0) ? table[(r - 1) * 256 + c - 1] : 0;
                short val = (short)((sbyte)delta[r * 128 + c] + left + up - ul);
                table[r * 256 + c] = val;
                table[r * 256 + 128 + c] = (short)-val;
            }
        }
        return table;
    }

    private static short[] LoadWaveTable2()
    {
        short[] table = new short[256];
        for (int i = 0; i < 128; i++)
        {
            short v = (short)(WaveTable2Units[i] * 256);
            table[i] = v;
            table[128 + i] = v;
        }
        return table;
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("VAFSH"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x18 || l.MaxProbeBytes < 0x14 || !Magic(s, "VAFSH"u8)) return false;
        uint dataOff = s.ReadUInt32LE(0x10);
        if (dataOff == 0)
            return string.Equals(Path.GetFileNameWithoutExtension(name), "TP", StringComparison.OrdinalIgnoreCase) && s.Length >= 0x28;
        if (dataOff < 0x14 || dataOff >= s.Length) return false;
        long count = (dataOff - 0x10L) / 4L;
        return count > 0 && count <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        string baseName = Wave6Batch5Helper.StemOrDefault(name, "vafs").ToUpperInvariant();
        uint dataOff = s.ReadUInt32LE(0x10);
        if (dataOff == 0 && baseName == "TP")
        {
            string ext = Path.GetExtension(name).TrimStart('.');
            bool isV055 = int.TryParse(ext, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ver) && ver >= 54;
            return isV055 ? IndexTp055(s, c) : IndexTp(s, c);
        }

        Require(dataOff >= 0x14 && dataOff < s.Length, "Invalid VAFS data offset.");
        int count = Size((dataOff - 0x10L) / 4L, c.Limits.MaxEntryCount);
        bool isBgm = baseName == "BGM";
        bool isPic = baseName == "PIC";
        var items = new List<Item>(count);
        long indexOff = 0x10;
        long nextOff = dataOff;

        for (int i = 0; nextOff != s.Length && i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            indexOff += 4;
            long off = nextOff;
            nextOff = indexOff == dataOff ? s.Length : s.ReadUInt32LE(indexOff);
            if (nextOff == uint.MaxValue || nextOff < off) break;
            if (nextOff == 0) nextOff = s.Length;
            long size = nextOff - off;
            if (size < 4) continue;
            Bounds(off, size, s.Length);

            string entryName = $"{baseName}#{i:D5}";
            if (isBgm)
            {
                entryName += ".wav";
                if (Magic(s, "RIFF"u8, off))
                {
                    items.Add(new(entryName, off, size));
                }
                else
                {
                    long capturedOff = off, capturedSize = size;
                    items.Add(new(entryName, capturedOff, capturedSize, null,
                        ctx => DecodeBgmAdpcm(s, capturedOff, capturedSize, ctx)));
                }
            }
            else if (isPic)
            {
                items.Add(new($"{entryName}.pic", off, size));
            }
            else
            {
                byte[] head = s.ReadBytesAt(off, (int)Math.Min(16, size));
                uint sig = head.Length >= 4 ? U32(head, 0) : 0;
                uint s16 = sig & 0xFFFF;
                string ext = s16 is 1 or 3 or 4 ? ".pic"
                    : size > 0x200 && (size >> 9) == (sig >> 9) ? ".wav"
                    : Wave6Batch5Helper.DetectExtWithId3(head);
                items.Add(new($"{entryName}{ext}", off, size));
            }
        }
        return items;
    }

    private static List<Item> IndexTp(IBinarySource s, OperationContext c)
    {
        long idx = 0x20;
        uint dataOff = 0;
        while (idx + 8 <= s.Length && idx < 0xA010)
        {
            dataOff = s.ReadUInt32LE(idx);
            if (dataOff != 0) break;
            idx += 0x10;
        }
        Require(dataOff > 0 && dataOff < s.Length, "Invalid VAFS TP index.");
        var items = new List<Item>();
        while (idx + 8 <= dataOff && idx < dataOff)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            uint off = s.ReadUInt32LE(idx);
            if (off != 0)
            {
                long size = checked(0x402L * s.ReadUInt32LE(idx + 4));
                Bounds(off, size, s.Length);
                long capturedOff = off, capturedSize = size;
                items.Add(new($"TP#{idx / 0x10 - 1:D5}.wav", capturedOff, capturedSize,
                    checked(ClassicWavHelper.PcmHeaderSize + (capturedSize / 0x402L) * 0x800L),
                    ctx => DecodeTpAdpcm(s, capturedOff, capturedSize, ctx)));
            }
            idx += 0x10;
        }
        return items;
    }

    private static List<Item> IndexTp055(IBinarySource s, OperationContext c)
    {
        long idx = 0x20;
        uint dataOff = 0;
        while (idx + 8 <= s.Length && idx < 0xA010)
        {
            dataOff = s.ReadUInt32LE(idx);
            if (dataOff != 0) break;
            idx += 0x10;
        }
        Require(dataOff > 0 && dataOff < s.Length, "Invalid VAFS TP055 index.");
        var rawEntries = new List<(string Name, long Offset, int Chunks)>();
        while (idx + 8 <= dataOff && idx < dataOff)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            uint off = s.ReadUInt32LE(idx);
            if (off != 0)
            {
                Require(off < s.Length, "VAFS TP055 offset out of range.");
                int chunks = s.ReadInt32LE(idx + 4);
                Require(chunks >= 0, "Invalid VAFS TP055 chunk count.");
                rawEntries.Add(($"TP#{idx / 0x10 - 1:D6}.wav", off, chunks));
            }
            idx += 0x10;
        }
        var items = new List<Item>(rawEntries.Count);
        for (int i = 0; i < rawEntries.Count; i++)
        {
            var e = rawEntries[i];
            long next = i + 1 < rawEntries.Count ? rawEntries[i + 1].Offset : s.Length;
            Require(next >= e.Offset, "Non-monotonic VAFS TP055 offsets.");
            long size = next - e.Offset;
            long pcmSize = checked((long)e.Chunks * 0x800L);
            long capturedOff = e.Offset, capturedSize = size;
            int capturedChunks = e.Chunks;
            items.Add(new(e.Name, capturedOff, capturedSize, checked(ClassicWavHelper.PcmHeaderSize + pcmSize),
                ctx => DecodeTp055Adpcm(s, capturedOff, capturedSize, capturedChunks, ctx)));
        }
        return items;
    }

    private static byte[] DecodeBgmAdpcm(IBinarySource s, long off, long size, OperationContext ctx)
    {
        Bounds(off, 4, s.Length);
        int encodedSize = s.ReadInt32LE(off);
        Require(encodedSize >= 0, "Invalid VAFS BGM size.");
        int chunks = encodedSize >> 9;
        int pcmSize = Size(checked((long)chunks * 0x400L), ctx.Limits.MaxMemoryCacheBytes - ClassicWavHelper.PcmHeaderSize);
        long needed = checked(4L + (long)chunks * 0x204L);
        Require(needed <= size, "Truncated VAFS BGM ADPCM payload.");
        byte[] wav = new byte[ClassicWavHelper.PcmHeaderSize + pcmSize];
        ClassicWavHelper.WritePcm16WavHeader(wav, 22050, 2, pcmSize);
        byte[] buf = new byte[0x204];
        short[] wt1 = WaveTable1.Value;
        short[] wt2 = WaveTable2.Value;
        long pos = off + 4;
        int dstBase = ClassicWavHelper.PcmHeaderSize;
        for (int ch = 0; ch < chunks; ch++)
        {
            if ((ch & 63) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
            s.ReadExactlyAt(pos, buf);
            pos += 0x204;
            int src = 0;
            for (int c = 0; c < 2; c++)
            {
                int addend = buf[src++] << 8;
                int pcm = (short)U16(buf, src);
                src += 2;
                int dst = dstBase + ch * 0x400 + c * 2;
                BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(dst, 2), (short)pcm);
                for (int i = 0; i < 255; i++)
                {
                    byte v = buf[src++];
                    pcm += wt1[v + addend];
                    pcm = Math.Clamp(pcm, -32767, 32767);
                    dst += 4;
                    BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(dst, 2), (short)pcm);
                    addend = Math.Clamp(addend + wt2[v], 0, 16128);
                }
            }
        }
        return wav;
    }

    private static byte[] DecodeTpAdpcm(IBinarySource s, long off, long size, OperationContext ctx)
    {
        int chunks = Size(size / 0x402L, int.MaxValue);
        int pcmSize = Size(checked((long)chunks * 0x800L), ctx.Limits.MaxMemoryCacheBytes - ClassicWavHelper.PcmHeaderSize);
        byte[] wav = new byte[ClassicWavHelper.PcmHeaderSize + pcmSize];
        ClassicWavHelper.WritePcm16WavHeader(wav, 22050, 1, pcmSize);
        byte[] buf = new byte[0x402];
        short[] wt1 = WaveTable1.Value;
        short[] wt2 = WaveTable2.Value;
        long pos = off;
        int dst = ClassicWavHelper.PcmHeaderSize;
        for (int ch = 0; ch < chunks; ch++)
        {
            if ((ch & 63) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
            s.ReadExactlyAt(pos, buf);
            pos += 0x402;
            int addend = buf[0] << 8;
            int pcm = (short)U16(buf, 1);
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(dst, 2), (short)pcm);
            dst += 2;
            for (int src = 3; src < buf.Length; src++)
            {
                byte v = buf[src];
                pcm = Math.Clamp(pcm + wt1[v + addend], -32767, 32767);
                BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(dst, 2), (short)pcm);
                dst += 2;
                addend = Math.Clamp(addend + wt2[v], 0, 16128);
            }
        }
        return wav;
    }

    private static byte[] DecodeTp055Adpcm(IBinarySource s, long off, long size, int chunks, OperationContext ctx)
    {
        int pcmSize = Size(checked((long)chunks * 0x800L), ctx.Limits.MaxMemoryCacheBytes - ClassicWavHelper.PcmHeaderSize);
        byte[] wav = new byte[ClassicWavHelper.PcmHeaderSize + pcmSize];
        ClassicWavHelper.WritePcm16WavHeader(wav, 22050, 1, pcmSize);
        byte[] buf = new byte[0x402];
        int[] mix = new int[0x400];
        short[] wt1 = WaveTable1.Value;
        short[] wt2 = WaveTable2.Value;
        long pos = off;
        long end = checked(off + size);
        int dst = ClassicWavHelper.PcmHeaderSize;
        for (int i = 0; i < chunks; i++)
        {
            if ((i & 63) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
            Require(pos < end, "Truncated VAFS TP055 chunk.");
            int ctl = s.ReadUInt8(pos++) & 0x3F;
            Array.Clear(mix);
            for (; ctl != 0; ctl >>= 1)
            {
                if ((ctl & 1) == 0) continue;
                Require(pos + 0x402 <= end, "Truncated VAFS TP055 voice layer.");
                s.ReadExactlyAt(pos, buf);
                pos += 0x402;
                int addend = buf[0] << 8;
                int pcm = (short)U16(buf, 1);
                mix[0] += pcm;
                for (int src = 3, j = 1; src < buf.Length; src++, j++)
                {
                    byte v = buf[src];
                    pcm += wt1[v + addend];
                    mix[j] += (short)pcm;
                    addend = Math.Clamp(addend + wt2[v], 0, 16128);
                }
            }
            for (int j = 0; j < mix.Length; j++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(dst, 2), (short)Math.Clamp(mix[j], -32767, 32767));
                dst += 2;
            }
        }
        return wav;
    }
}
