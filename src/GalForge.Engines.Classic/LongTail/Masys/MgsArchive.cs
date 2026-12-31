// Format reference (MIT): GARbro-Mod ArcFormats/Masys/ArcMGS.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class MasysMgsArchive()
    : ClassicArchive("archive.masys.mgs", "Masys MGS", "Masys", ".mgs")
{
    private static readonly ushort[] QuantizeTable =
    [
        0x0007, 0x0008, 0x0009, 0x000A, 0x000B, 0x000C, 0x000D, 0x000E,
        0x0010, 0x0011, 0x0013, 0x0015, 0x0017, 0x0019, 0x001C, 0x001F,
        0x0022, 0x0025, 0x0029, 0x002D, 0x0032, 0x0037, 0x003C, 0x0042,
        0x0049, 0x0050, 0x0058, 0x0061, 0x006B, 0x0076, 0x0082, 0x008F,
        0x009D, 0x00AD, 0x00BE, 0x00D1, 0x00E6, 0x00FD, 0x0117, 0x0133,
        0x0151, 0x0173, 0x0198, 0x01C1, 0x01EE, 0x0220, 0x0256, 0x0292,
        0x02D4, 0x031C, 0x036C, 0x03C3, 0x0424, 0x048E, 0x0502, 0x0583,
        0x0610, 0x06AB, 0x0756, 0x0812, 0x08E0, 0x09C3, 0x0ABD, 0x0BD0,
        0x0CFF, 0x0E4C, 0x0FBA, 0x114C, 0x1307, 0x14EE, 0x1706, 0x1954,
        0x1BDC, 0x1EA5, 0x21B6, 0x2515, 0x28CA, 0x2CDF, 0x315B, 0x364B,
        0x3BB9, 0x41B2, 0x4844, 0x4F7E, 0x5771, 0x602F, 0x69CE, 0x7462,
        0x7FFF,
    ];

    private static readonly int[] IncrementTable =
        [-1, -1, -1, -1, 2, 4, 6, 8, -1, -1, -1, -1, 2, 4, 6, 8];

    private readonly record struct MgsRecord(
        string Path,
        long Offset,
        long Size,
        byte Format,
        ushort Channels,
        uint SampleRate,
        ushort BitsOrChunk);

    private static bool TryReadEntries(IBinarySource s, ResourceLimits l, CancellationToken ct, out List<MgsRecord> records)
    {
        records = [];
        if (s.Length < 0x34 || l.MaxProbeBytes < 0x24 || !Magic(s, "MGS"u8))
            return false;
        int count = s.ReadInt16LE(0x20);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        int flag = s.ReadUInt16LE(3);

        var parsed = new List<MgsRecord>(count);
        long pos = 0x22;
        byte[] nameBuf = new byte[64];
        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (pos + 10 > s.Length || pos - 0x22 > l.MaxIndexBytes) return false;
            byte format = s.ReadUInt8(pos);
            ushort channels = s.ReadUInt16LE(pos + 1);
            uint sampleRate = s.ReadUInt32LE(pos + 3);
            ushort bits = s.ReadUInt16LE(pos + 7);
            int nameSize = s.ReadUInt8(pos + 9);
            if (nameSize == 0 || pos + 10 + nameSize + 8 > s.Length) return false;
            if (nameSize > nameBuf.Length) nameBuf = new byte[nameSize];
            s.ReadExactlyAt(pos + 10, nameBuf.AsSpan(0, nameSize));
            if (flag == 100) MasysMgdArchive.DecryptName(nameBuf.AsSpan(0, nameSize));
            string rawName;
            try { rawName = Sjis.GetString(nameBuf.AsSpan(0, nameSize)); }
            catch (DecoderFallbackException) { return false; }

            string? newExt = format switch { 0 => ".wav", 1 => ".mid", _ => null };
            if (newExt is not null) rawName = Path.ChangeExtension(rawName, newExt);
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string cleanName))
                return false;

            if (format == 0)
            {
                int ch = channels & 0x7FFF;
                if (ch is not (1 or 2) || sampleRate is 0 or > 768000) return false;
                if ((channels & 0x8000) != 0)
                {
                    int minChunk = ch == 1 ? 5 : 16;
                    if (bits < minChunk || (ch == 2 && (bits - 8) % 8 != 0)) return false;
                }
                else if (bits is not (8 or 16 or 24 or 32))
                {
                    return false;
                }
            }

            pos += 10 + nameSize;
            long size = s.ReadUInt32LE(pos);
            long offset = s.ReadUInt32LE(pos + 4);
            pos += 8;
            if (pos - 0x22 > l.MaxIndexBytes || offset > s.Length - size) return false;
            parsed.Add(new MgsRecord(cleanName, offset, size, format, channels, sampleRate, bits));
        }

        foreach (var rec in parsed)
        {
            if (rec.Offset < pos) return false;
        }
        records = parsed;
        return records.Count > 0;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        TryReadEntries(s, l, CancellationToken.None, out _);

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadEntries(s, c.Limits, c.CancellationToken, out var records), "Invalid MGS index.");
        foreach (var rec in records)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            if (rec.Format != 0)
            {
                yield return new Item(rec.Path, rec.Offset, rec.Size, rec.Size);
                continue;
            }

            int ch = rec.Channels & 0x7FFF;
            bool isAdpcm = (rec.Channels & 0x8000) != 0;
            long pcmSize;
            if (isAdpcm)
            {
                int chunk = rec.BitsOrChunk;
                long chunks = rec.Size / chunk;
                long perChunk = ch == 1 ? (chunk - 4L) * 4 + 2 : (chunk - 8L) * 4 + 4;
                pcmSize = checked(chunks * perChunk);
            }
            else
            {
                pcmSize = rec.Size;
            }

            yield return new Item(rec.Path, rec.Offset, rec.Size, checked(pcmSize + 44), ctx =>
            {
                long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                byte[] raw = Bytes(s, rec.Offset, rec.Size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                if (!isAdpcm)
                    return ClassicWavHelper.CreatePcmWav(raw, rec.SampleRate, ch, rec.BitsOrChunk, max);

                byte[] pcm = DecodeAdpcm(raw, ch, rec.BitsOrChunk, max - 44, ctx.CancellationToken);
                return ClassicWavHelper.CreatePcmWav(pcm, rec.SampleRate, ch, 16, max);
            });
        }
    }

    private static byte[] DecodeAdpcm(byte[] input, int channels, int bytesPerChunk, long maxPcmBytes, CancellationToken ct)
    {
        int chunkCount = input.Length / bytesPerChunk;
        long perChunk = channels == 1 ? (bytesPerChunk - 4L) * 4 + 2 : (bytesPerChunk - 8L) * 4 + 4;
        int outSize = Size(checked(chunkCount * perChunk), maxPcmBytes);
        byte[] output = new byte[outSize];
        int src = 0;
        int dst = 0;

        static void PutSample(byte[] buf, ref int pos, short sample)
        {
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(pos, 2), sample);
            pos += 2;
        }

        if (channels == 1)
        {
            var adp = new AdpState();
            for (int c = 0; c < chunkCount; c++)
            {
                if ((c & 0xFF) == 0) ct.ThrowIfCancellationRequested();
                short init = BinaryPrimitives.ReadInt16LittleEndian(input.AsSpan(src, 2));
                int qIdx = BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(src + 2, 2)) & 0xFF;
                src += 4;
                PutSample(output, ref dst, init);
                adp.Reset(init, qIdx);
                for (int j = 0; j < bytesPerChunk - 4; j++)
                {
                    byte octet = input[src++];
                    PutSample(output, ref dst, adp.Decode(octet));
                    PutSample(output, ref dst, adp.Decode(octet >> 4));
                }
            }
        }
        else
        {
            var first = new AdpState();
            var second = new AdpState();
            int groups = (bytesPerChunk - 8) / 8;
            for (int c = 0; c < chunkCount; c++)
            {
                if ((c & 0xFF) == 0) ct.ThrowIfCancellationRequested();
                short initL = BinaryPrimitives.ReadInt16LittleEndian(input.AsSpan(src, 2));
                int qL = BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(src + 2, 2)) & 0xFF;
                short initR = BinaryPrimitives.ReadInt16LittleEndian(input.AsSpan(src + 4, 2));
                int qR = BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(src + 6, 2)) & 0xFF;
                src += 8;
                PutSample(output, ref dst, initL);
                first.Reset(initL, qL);
                PutSample(output, ref dst, initR);
                second.Reset(initR, qR);
                for (int j = 0; j < groups; j++)
                {
                    uint codeL = U32(input, src);
                    uint codeR = U32(input, src + 4);
                    src += 8;
                    for (int i = 0; i < 8; i++)
                    {
                        PutSample(output, ref dst, first.Decode((int)codeL));
                        PutSample(output, ref dst, second.Decode((int)codeR));
                        codeL >>= 4;
                        codeR >>= 4;
                    }
                }
            }
        }
        return output;
    }

    private sealed class AdpState
    {
        private int _prev;
        private int _quantIdx;

        public void Reset(short sample, int quantIdx)
        {
            _prev = sample;
            _quantIdx = Math.Clamp(quantIdx, 0, 0x58);
        }

        public short Decode(int sample)
        {
            sample &= 0x0F;
            int quant = QuantizeTable[_quantIdx];
            _quantIdx = Math.Clamp(_quantIdx + IncrementTable[sample], 0, 0x58);
            int step = ((2 * (sample & 7) + 1) * quant) >> 3;
            _prev = sample < 8
                ? Math.Min(0x7FFF, _prev + step)
                : Math.Max(-32768, _prev - step);
            return (short)_prev;
        }
    }
}
