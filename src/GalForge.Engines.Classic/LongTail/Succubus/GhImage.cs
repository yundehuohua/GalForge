// Format reference (MIT): GARbro-Mod ArcFormats/Succubus/ImageGH.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class SuccubusGhImage()
    : ClassicImage("image.succubus.gh", "Succubus GHP Image", "Succubus", ".gh", ".ghp")
{
    private static readonly int[] BitTable =
        [0, 0, 2, 0, 4, 4, 6, 0x14, 8, 0x54, 0x0C, 0x154, 0x10, 0x1154, 0x12, 0x11154];

    private static readonly int[] Count3Bits = [0, 2, 4, 6, 8, 12, 16, 18];
    private static readonly int[] Count3Base = [0, 0, 4, 20, 84, 340, 4436, 69972];
    private static readonly int[] Pos3Bits = [2, 4, 6, 8, 12, 16, 18];
    private static readonly int[] Pos3Base = [0, 4, 20, 84, 340, 4436, 69972];

    private readonly record struct GhMeta(
        int Version,
        int Width,
        int Height,
        int Colors,
        long PaletteOffset,
        long DataOffset,
        int ChunkCount,
        int OpaqueCount,
        int IndexBits);

    private static bool TryReadMeta(IBinarySource s, ResourceLimits l, out GhMeta meta)
    {
        meta = default;
        if (s.Length < 0x28 || l.MaxProbeBytes < 0x28) return false;
        if (!Magic(s, "GHP2"u8) && !Magic(s, "GHP3"u8)) return false;
        byte[] hdr = s.ReadBytesAt(0, 0x28);
        int version = hdr[3] - '0';
        int w = U16(hdr, 0x0C);
        int h = U16(hdr, 0x0E);
        int hdrColors = U16(hdr, 0x10);
        if (w <= 0 || h <= 0 || w > l.MaxImageDimension || h > l.MaxImageDimension ||
            (long)w * h * 4 > l.MaxDecodedImageBytes)
            return false;

        if (version == 2)
        {
            long palOff = U32(hdr, 0x14);
            int chunkCount = I32(hdr, 0x18);
            long dataOff = U32(hdr, 0x1C);
            if (hdrColors is < 1 or > 0x1000 || chunkCount <= 0) return false;
            if (palOff < 0x28 || palOff + hdrColors * 3L > s.Length) return false;
            if (dataOff < 0x28 || dataOff >= s.Length) return false;
            meta = new GhMeta(2, w, h, hdrColors, palOff, dataOff, chunkCount, 0, GetColorDepth(hdrColors));
            return true;
        }
        else
        {
            long palOff = U32(hdr, 0x18);
            int opaqueCount = I32(hdr, 0x20);
            long dataOff = U32(hdr, 0x24);
            if (opaqueCount <= 0 || palOff < 0x28 || dataOff < 0x28 || dataOff >= s.Length)
                return false;
            long palSize = dataOff - palOff;
            int colors = palSize > 0 ? (int)(palSize / 3) : 0;
            if (colors is < 1 or > 0x1000)
            {
                uint declared = U32(hdr, 0x1C);
                colors = declared is >= 1 and <= 0x1000 ? (int)declared : hdrColors;
            }
            if (colors is < 1 or > 0x1000 || palOff + colors * 3L > s.Length)
                return false;
            int indexBits = GetColorDepth(hdrColors > 0 ? hdrColors : colors);
            meta = new GhMeta(3, w, h, colors, palOff, dataOff, 0, opaqueCount, indexBits);
            return true;
        }
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        TryReadMeta(s, l, out _);

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadMeta(s, c.Limits, out var meta), "Invalid GHP header.");
        int rgbaLen = Pixels(meta.Width, meta.Height, c.Limits);
        byte[] palette = Bytes(s, meta.PaletteOffset, meta.Colors * 3L, meta.Colors * 3L);
        byte[] data = Bytes(s, meta.DataOffset, s.Length - meta.DataOffset, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);

        var bits = new GhBitReader(data);
        byte[] indices = new byte[checked(meta.Width * meta.Height)];
        uint[] repeat = new uint[(indices.Length + 31) / 32];

        if (meta.Version == 2)
            Unpack2(bits, meta, indices, repeat, c.CancellationToken);
        else
            Unpack3(bits, meta, indices, repeat, c.CancellationToken);

        FillGaps(meta.Width, meta.Height, indices, repeat, c.CancellationToken);

        byte[] rgba = new byte[rgbaLen];
        for (int i = 0; i < indices.Length; i++)
        {
            if ((i & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int idx = indices[i];
            int dp = i * 4;
            if (idx < meta.Colors)
            {
                int p = idx * 3;
                rgba[dp] = palette[p];
                rgba[dp + 1] = palette[p + 1];
                rgba[dp + 2] = palette[p + 2];
            }
            rgba[dp + 3] = 255;
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(meta.Width, meta.Height, rgba)]));
    }

    private static void Unpack2(GhBitReader bits, GhMeta meta, byte[] output, uint[] repeat, CancellationToken ct)
    {
        int width = meta.Width;
        int height = meta.Height;
        int depth = meta.IndexBits;
        long guard = 32L * ((long)width * height + meta.ChunkCount) + 0x1000;
        int count = 0;
        int skip = 5;
        int x = 0, y = 0;
        int nextX = 0, nextY = 0;
        bits.ReadPos2();
        int pix = depth > 0 ? bits.ReadBits(depth) : 0;

        for (int i = 0; i < meta.ChunkCount;)
        {
            if ((guard & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            Require(--guard >= 0, "GHP2 decode loop limit exceeded.");
            if (count <= 0)
            {
                int ctl = bits.ReadBits(2);
                if (ctl > 2)
                    count = bits.ReadCount2() - 1;
                else
                    skip = bits.ReadBits(1) + 2 * ctl;
            }
            else
            {
                count--;
            }

            if ((uint)x < (uint)width && (uint)y < (uint)height)
            {
                int rpos = width * y + x;
                output[rpos] = (byte)pix;
                repeat[rpos >> 5] |= 1u << (rpos & 0x1F);
            }

            if (skip >= 5)
            {
                int pos = bits.ReadPos2() + nextX;
                nextY += Math.DivRem(pos, width, out nextX);
                pix = depth > 0 ? bits.ReadBits(depth) : 0;
                y = nextY;
                x = nextX;
                i++;
            }
            else
            {
                y++;
                x += skip - 2;
            }
        }
    }

    private static void Unpack3(GhBitReader bits, GhMeta meta, byte[] output, uint[] repeat, CancellationToken ct)
    {
        int width = meta.Width;
        int height = meta.Height;
        int depth = meta.IndexBits;
        long guard = 32L * ((long)width * height + meta.OpaqueCount) + 0x1000;
        int rep = 0;
        int step = 5;
        int x = 0, y = 0;
        int nextX = 0, nextY = 0;
        int count = 0;
        int pix = depth > 0 ? bits.ReadBits(depth) : 0;

        while (count < meta.OpaqueCount)
        {
            if ((guard & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            Require(--guard >= 0, "GHP3 decode loop limit exceeded.");
            if (rep <= 0)
            {
                int ctl = bits.ReadBits(2);
                if (ctl > 2)
                    rep = bits.ReadCount3() - 2;
                else
                    step = bits.ReadBits(1) + 2 * ctl;
            }
            else
            {
                rep--;
            }

            if ((uint)x < (uint)width && (uint)y < (uint)height)
            {
                int rpos = width * y + x;
                output[rpos] = (byte)pix;
                repeat[rpos >> 5] |= 1u << (rpos & 0x1F);
            }

            if (step >= 5)
            {
                if (++count == meta.OpaqueCount)
                    break;
                int pos = bits.ReadPos3() + nextX;
                nextY += Math.DivRem(pos, width, out nextX);
                pix = depth > 0 ? bits.ReadBits(depth) : 0;
                y = nextY;
                x = nextX;
            }
            else
            {
                y++;
                x += step - 2;
            }
        }
    }

    private static void FillGaps(int width, int height, byte[] output, uint[] repeat, CancellationToken ct)
    {
        int pix = 0;
        int total = width * height;
        uint bitmap = 0;
        for (int i = 0; i < total; i++)
        {
            if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if ((i & 0x1F) == 0)
                bitmap = repeat[i >> 5];
            if ((bitmap & 1) != 0)
                pix = output[i];
            else
                output[i] = (byte)pix;
            bitmap >>= 1;
        }
    }

    internal static int GetColorDepth(int colors)
    {
        int depth = 0;
        for (int bit = 1; bit < colors && depth < 24; bit <<= 1)
            depth++;
        return depth;
    }

    private sealed class GhBitReader(byte[] data)
    {
        private int _pos;
        private uint _bits;
        private int _cached;

        public int ReadBits(int count)
        {
            if (count <= 0) return 0;
            Require(count <= 24, "Invalid GHP bit width.");
            uint value = 0;
            if (count > _cached)
            {
                if (_cached > 0)
                {
                    count -= _cached;
                    value = (_bits >> (32 - _cached)) << count;
                }
                FillCache();
            }
            value |= _bits >> (32 - count);
            _bits <<= count;
            _cached -= count;
            return (int)value;
        }

        private int ReadBitCount()
        {
            int count = 0;
            while (true)
            {
                if (_cached == 0) FillCache();
                uint bit = _bits >> 31;
                _cached--;
                _bits <<= 1;
                if (bit == 0) break;
                count++;
                Require(count < 16, "Invalid GHP prefix length.");
            }
            return count;
        }

        public int ReadPos2()
        {
            int pos = ReadBitCount();
            if (pos == 0) return ReadBits(2) + 1;
            int idx = 2 * pos + 3;
            Require(idx < BitTable.Length, "GHP2 position code out of range.");
            return BitTable[idx] + ReadBits(BitTable[idx - 1]) + 1;
        }

        public int ReadCount2()
        {
            int count = 0;
            int x = ReadBitCount();
            if (x > 0)
            {
                int idx = 2 * x + 1;
                Require(idx < BitTable.Length, "GHP2 count code out of range.");
                count = BitTable[idx] + ReadBits(BitTable[idx - 1]) + 1;
            }
            return count + 2;
        }

        public int ReadCount3()
        {
            int index = ReadBitCount();
            if (index == 0) return 3;
            Require(index < Count3Bits.Length, "GHP3 count code out of range.");
            return Count3Base[index] + ReadBits(Count3Bits[index]) + 4;
        }

        public int ReadPos3()
        {
            int index = ReadBitCount();
            Require(index < Pos3Bits.Length, "GHP3 position code out of range.");
            return Pos3Base[index] + ReadBits(Pos3Bits[index]) + 1;
        }

        private void FillCache()
        {
            _bits = 0;
            for (int shift = 0; shift < 32; shift += 8)
            {
                if (_pos >= data.Length) break;
                _bits |= (uint)data[_pos++] << shift;
            }
            _cached = 32;
        }
    }
}
