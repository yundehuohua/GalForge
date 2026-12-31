// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
using System.Globalization;

namespace GalForge.Engines.Classic;

// Strikes/ArcPCK.cs::PckOpener (PCK/AVG, STRUCTURAL)
public sealed class StrikesPckArchiveFormat()
    : ClassicArchive("archive.strikes.pck", "Strikes AVG Archive", "Strikes", ".pck")
{
    private sealed class KnuthPrng
    {
        private int _count;
        private readonly int[] _state = new int[56];

        public void Init(int seed)
        {
            int n = 1;
            _state[55] = seed;
            for (int i = 1; i <= 54; i++)
            {
                int pos = 21 * i % 55;
                _state[pos] = n;
                n = seed - n;
                if (n < 0) n += 1000000000;
                seed = _state[pos];
            }
            Shuffle(); Shuffle(); Shuffle();
            _count = 55;
        }

        private uint Next()
        {
            if (++_count > 55)
            {
                Shuffle();
                _count = 1;
            }
            return (uint)_state[_count];
        }

        private void Shuffle()
        {
            for (int i = 1; i <= 24; i++)
            {
                _state[i] -= _state[i + 31];
                if (_state[i] < 0) _state[i] += 1000000000;
            }
            for (int i = 25; i <= 55; i++)
            {
                _state[i] -= _state[i - 24];
                if (_state[i] < 0) _state[i] += 1000000000;
            }
        }

        public void Decrypt(byte[] data, int offset, int length)
        {
            for (int i = offset; i + 3 < length; i += 4)
            {
                uint key = Next();
                data[i] ^= (byte)(key >> 24);
                data[i + 1] ^= (byte)(key >> 16);
                data[i + 2] ^= (byte)(key >> 8);
                data[i + 3] ^= (byte)key;
            }
        }
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 104 || l.MaxProbeBytes < 4) return false;
        return TryReadTrailer(s, out uint idxPos, out uint length) &&
               length > 0 &&
               idxPos + 36L <= s.Length - 104;
    }

    private static bool TryReadTrailer(IBinarySource s, out uint idxPos, out uint length)
    {
        idxPos = 0;
        length = 0;
        int seed = Wave7Batch4Helper.ReadInt32BE(s, s.Length - 104);
        byte[] header = s.ReadBytesAt(s.Length - 100, 100);
        var rnd = new KnuthPrng();
        rnd.Init(seed);
        rnd.Decrypt(header, 0, header.Length);
        uint checksum = (uint)(header[1] | (header[2] << 8) | (header[0] << 16) | (header[3] << 24)) ^ 0xDEFD32D3u;
        length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(24, 4));
        if (checksum != length) return false;
        idxPos = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(28, 4));
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadTrailer(s, out uint idxPos, out _), "Invalid Strikes PCK trailer.");
        uint idxUnpackedSize = Wave7Batch4Helper.ReadUInt32BE(s, idxPos);
        byte[] index = ReadChunk(s, 8, idxPos + 4L, out uint chunkSize, c);
        if ((chunkSize & 0x80000000u) != 0)
        {
            byte[] unpacked = new byte[Size(idxUnpackedSize, c.Limits.MaxMemoryCacheBytes)];
            Wave7Batch4Helper.UnpackLzssInto(index, unpacked, c.CancellationToken);
            index = unpacked;
        }

        var items = new List<Item>();
        int pos = 0, dirCount = 0;
        while (pos + 16 <= index.Length)
        {
            int count = BinaryPrimitives.ReadInt32BigEndian(index.AsSpan(pos + 12, 4));
            pos += 16;
            Require(count >= 0 && count <= c.Limits.MaxEntryCount, "Invalid Strikes PCK directory entry count.");
            string dirName = dirCount.ToString("X4", CultureInfo.InvariantCulture);
            for (int i = 0; i < count; i++)
            {
                Require(pos + 0x38 <= index.Length, "Truncated Strikes PCK index.");
                string fileName = Wave7Batch4Helper.ReadCString(index.AsSpan(pos, 0x28));
                Require(Wave7Batch4Helper.IsCleanName(fileName), "Invalid Strikes PCK entry name.");
                string entryPath = $"{dirName}/{fileName}";
                long off = BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(pos + 0x28, 4));
                uint size = BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(pos + 0x2C, 4));
                bool isEncrypted = I32(index, pos + 0x30) != 0;
                uint unpacked = U32(index, pos + 0x34);
                pos += 0x38;
                Bounds(off, size, s.Length);
                bool isPacked = size != unpacked;
                Func<OperationContext, byte[]>? decode = isEncrypted || isPacked
                    ? ctx => OpenEntryBytes(s, off, size, unpacked, isEncrypted, isPacked, ctx)
                    : null;
                items.Add(new Item(entryPath, off, size, unpacked, decode));
                Size(items.Count, c.Limits.MaxEntryCount);
            }
            dirCount++;
        }
        return items;
    }

    private static byte[] OpenEntryBytes(
        IBinarySource s,
        long offset,
        uint size,
        uint unpacked,
        bool isEncrypted,
        bool isPacked,
        OperationContext c)
    {
        int skipSize = 8;
        while (skipSize > 0)
        {
            long probe = offset + skipSize * 4L;
            if (probe + 4 <= s.Length && Wave7Batch4Helper.ReadUInt32BE(s, probe) + 4 == size)
                break;
            skipSize--;
        }
        byte[] data;
        uint dataSize = size;
        if (skipSize == 0)
        {
            data = Bytes(s, offset, size, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        }
        else
        {
            data = ReadChunk(s, skipSize, offset, out dataSize, c);
            dataSize &= 0x7FFFFFFFu;
        }
        if (isEncrypted)
        {
            if (dataSize >= 0x10)
                XorKey(data, Math.Min(0x10, data.Length), 0xC53A9A6Cu);
            else
                XorKey(data, data.Length, 0x6C9A3AC5u);
        }
        if (isPacked)
        {
            int outLen = Size(unpacked, c.Limits.MaxMemoryCacheBytes);
            data = Wave2.Lzss(data, outLen, 0, 0xFEE, c.CancellationToken);
        }
        return data;
    }

    private static void XorKey(byte[] data, int length, uint key)
    {
        for (int i = 0; i < length; i++)
            data[i] ^= (byte)(key >> ((i & 3) << 3));
    }

    private static byte[] ReadChunk(IBinarySource s, int skipWords, long offset, out uint chunkSize, OperationContext c)
    {
        int skipBytes = skipWords * 4;
        Bounds(offset, skipBytes + 4L, s.Length);
        uint header = s.ReadUInt32LE(offset);
        chunkSize = Wave7Batch4Helper.ReadUInt32BE(s, offset + skipBytes);
        uint size = chunkSize & 0x7FFFFFFFu;
        byte[] chunk = Bytes(s, offset + 4, size, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        if (skipBytes > 0)
        {
            Require(chunk.Length >= skipBytes, "Strikes chunk is shorter than skip header.");
            Buffer.BlockCopy(chunk, 0, chunk, 4, skipBytes - 4);
            BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(0, 4), header);
        }
        return chunk;
    }
}

// Strikes/ImageLAG.cs::LagFormat (LAG, IMAGE)
public sealed class StrikesLagImageDecoder()
    : ClassicImage("image.strikes.lag", "Strikes LAG Image", "Strikes", ".lag")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x414C1001u]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x24 || l.MaxProbeBytes < 0x20) return false;
        if (s.ReadUInt32LE(0) != 0x414C1001u) return false;
        int w = Wave7Batch4Helper.ReadUInt16BE(s, 4);
        int h = Wave7Batch4Helper.ReadUInt16BE(s, 6);
        int bpp = s.ReadUInt8(10) & 0x1F;
        if (w <= 0 || h <= 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        return bpp is 8 or 16 or 24 && (long)w * h * 4 <= l.MaxDecodedImageBytes;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 0, 0x20, 0x20);
        int w = BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(4, 2));
        int h = BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(6, 2));
        int scanLineSize = BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(8, 2));
        byte flagsByte = hdr[10];
        int bpp = flagsByte & 0x1F;
        bool hasPalette = (flagsByte & 0x80) != 0;
        bool hasAlpha = (flagsByte & 0x20) != 0;
        int lastChunkSize = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(0x14, 4));
        int chunkCount = BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(0x18, 2));

        if (bpp != 24)
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported LAG color depth: {bpp} bpp.");
        int rgbaLen = Pixels(w, h, c.Limits);
        Require(scanLineSize > 0 && lastChunkSize >= 0, "Invalid LAG dimensions.");

        long pos = 0x20;
        if (hasPalette) pos += 0x300;
        int totalBufLen = Size(checked(0x10000L * chunkCount + lastChunkSize), c.Limits.MaxMemoryCacheBytes);
        byte[] buffer = new byte[totalBufLen];
        int dst = 0;
        for (int i = 0; i <= chunkCount; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(pos, 4, s.Length);
            int rawLen = Wave7Batch4Helper.ReadInt32BE(s, pos);
            pos += 4;
            bool compressed = rawLen < 0;
            int chunkLen = rawLen & 0x7FFFFFFF;
            Bounds(pos, chunkLen, s.Length);
            byte[] chunkData = Bytes(s, pos, chunkLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            pos += chunkLen;
            if (compressed)
            {
                int maxOut = Math.Min(0x10000, buffer.Length - dst);
                byte[] unpacked = Wave7Batch4Helper.UnpackZlibBounded(chunkData, maxOut, c.CancellationToken);
                Buffer.BlockCopy(unpacked, 0, buffer, dst, unpacked.Length);
                dst += unpacked.Length;
            }
            else
            {
                int copy = chunkData.Length;
                Require(copy <= buffer.Length - dst, "LAG chunk exceeds its output buffer.");
                Buffer.BlockCopy(chunkData, 0, buffer, dst, copy);
                dst += copy;
            }
        }

        byte[] rgba = new byte[rgbaLen];
        int bufPos = 0, outPos = 0;
        int gPos = w, bPos = w * 2, aPos = w * 3;
        byte[] scanline = new byte[Size(checked((long)scanLineSize * 2), c.Limits.MaxMemoryCacheBytes)];
        byte[] unpackBuf = new byte[scanline.Length];
        for (int y = 0; y < h; y++)
        {
            if ((y & 0x3F) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(bufPos, 4, dst);
            int packedSize = Wave7Batch4Helper.ReadInt24BE(buffer, bufPos);
            byte lineFlags = buffer[bufPos + 3];
            bufPos += 4;
            Require(packedSize <= scanline.Length);
            Bounds(bufPos, packedSize, dst);
            Buffer.BlockCopy(buffer, bufPos, scanline, 0, packedSize);
            bufPos += packedSize;
            if ((lineFlags & 4) != 0)
            {
                packedSize = Wave7Batch4Helper.UnpackLzssInto(scanline.AsSpan(0, packedSize), unpackBuf, c.CancellationToken);
                (scanline, unpackBuf) = (unpackBuf, scanline);
            }
            if ((lineFlags & 2) != 0)
            {
                packedSize = RleUnpack(scanline.AsSpan(0, packedSize), unpackBuf);
                (scanline, unpackBuf) = (unpackBuf, scanline);
            }
            if ((lineFlags & 1) != 0)
            {
                for (int i = 1; i < packedSize; i++)
                    scanline[i] += scanline[i - 1];
            }
            int needed = hasAlpha ? w * 4 : w * 3;
            Require(packedSize >= needed, "Truncated LAG scanline.");
            for (int x = 0; x < w; x++, outPos += 4)
            {
                rgba[outPos] = scanline[x];
                rgba[outPos + 1] = scanline[gPos + x];
                rgba[outPos + 2] = scanline[bPos + x];
                rgba[outPos + 3] = hasAlpha ? scanline[aPos + x] : (byte)255;
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private static int RleUnpack(ReadOnlySpan<byte> input, byte[] output)
    {
        int dst = 0, src = 0;
        while (src < input.Length && dst < output.Length)
        {
            byte code = input[src++];
            if (src >= input.Length) break;
            int count = (code & 0x3F) + 1;
            if (dst + count > output.Length) break;
            int i;
            switch ((code & 0xC0) >> 6)
            {
                case 0:
                    for (i = 0; i < count; i++)
                    {
                        if (src >= input.Length) return dst;
                        int n = i & 3;
                        int val = n switch
                        {
                            0 => (input[src] & 0xC0) >> 6,
                            1 => (input[src] & 0x30) >> 4,
                            2 => (input[src] & 0x0C) >> 2,
                            _ => input[src++] & 3
                        };
                        if ((val & 2) != 0) val |= 0xFC;
                        output[dst++] = (byte)val;
                    }
                    if ((i & 3) != 0) src++;
                    break;
                case 1:
                    for (i = 0; i < count; i++)
                    {
                        if (src >= input.Length) return dst;
                        int val = (i & 1) != 0 ? input[src++] & 0xF : (input[src] & 0xF0) >> 4;
                        if ((val & 8) != 0) val |= 0xF0;
                        output[dst++] = (byte)val;
                    }
                    if ((i & 1) != 0) src++;
                    break;
                case 2:
                    for (i = 0; i < count; i++)
                    {
                        if (src >= input.Length) return dst;
                        int val;
                        int n = i & 3;
                        if (n == 0)
                        {
                            val = (input[src] & 0xFC) >> 2;
                        }
                        else if (n == 1)
                        {
                            byte v = input[src++];
                            if (src >= input.Length) return dst;
                            val = ((input[src] & 0xF0) >> 4) | ((v & 3) << 4);
                        }
                        else if (n == 2)
                        {
                            byte v = input[src++];
                            if (src >= input.Length) return dst;
                            val = ((input[src] & 0xC0) >> 6) | ((v & 0xF) << 2);
                        }
                        else
                        {
                            val = input[src++] & 0x3F;
                        }
                        if ((val & 0x20) != 0) val |= 0xC0;
                        output[dst++] = (byte)val;
                    }
                    if ((i & 3) != 0) src++;
                    break;
                case 3:
                    if (src + count > input.Length) return dst;
                    input.Slice(src, count).CopyTo(output.AsSpan(dst, count));
                    src += count;
                    dst += count;
                    break;
            }
        }
        return dst;
    }
}
