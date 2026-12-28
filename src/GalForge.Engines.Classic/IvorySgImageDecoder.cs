using System.Numerics;

namespace GalForge.Engines.Classic;

/// <summary>
/// Ivory "fSG " image decoder supporting cRGB (modes 0/1/2/2-alpha/3, 24/32-bit)
/// and cJPG (bit-pair-swapped XOR-encrypted JPEG payload).
/// Reference: GARbro ArcFormats/Ivory/ImageSG.cs and ArcPK.cs (MIT).
/// </summary>
public sealed class IvorySgImageDecoder()
    : ClassicImage("image.ivory.sg", "Ivory SG", "Ivory", ".sg")
{
    private const int MinHeaderBytes = 44;
    private const int PaletteBytes = 256 * 4;

    private enum SgChunkKind
    {
        Crgb,
        Cjpg
    }

    private readonly record struct SgHeader(
        SgChunkKind Kind,
        int DataOffset,
        int DataSize,
        int RgbMode,
        int CanvasWidth,
        int CanvasHeight,
        int OffsetX,
        int OffsetY,
        int Width,
        int Height,
        int Bpp,
        uint JpegKey);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        TryParseHeader(s, limits, out _);

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryParseHeader(s, c.Limits, out SgHeader header), "Invalid Ivory SG header.");
        return ValueTask.FromResult(header.Kind == SgChunkKind.Cjpg
            ? DecodeCjpg(name, s, header, c)
            : DecodeCrgb(name, s, header, c));
    }

    private static bool TryParseHeader(IBinarySource s, ResourceLimits limits, out SgHeader header)
    {
        header = default;
        if (limits.MaxProbeBytes < MinHeaderBytes || s.Length < MinHeaderBytes)
            return false;

        Span<byte> head = stackalloc byte[MinHeaderBytes];
        s.ReadExactlyAt(0, head);
        if (!head[..4].SequenceEqual("fSG "u8))
            return false;

        ReadOnlySpan<byte> tag = head.Slice(8, 4);
        int headerSize = I32(head, 0x10);
        int dataSize = I32(head, 0x14);
        if (headerSize < 36 || dataSize <= 0)
            return false;

        long dataOffset = 8L + headerSize;
        if (dataOffset > int.MaxValue || checked(dataOffset + dataSize) > s.Length)
            return false;

        if (tag.SequenceEqual("cRGB"u8))
        {
            int rgbMode = U16(head, 0x18);
            if (rgbMode is not (0 or 1 or 2 or 3))
                return false;

            int canvasWidth = U16(head, 0x1C);
            int canvasHeight = U16(head, 0x1E);
            int offsetX = BinaryPrimitives.ReadInt16LittleEndian(head.Slice(0x20, 2));
            int offsetY = BinaryPrimitives.ReadInt16LittleEndian(head.Slice(0x22, 2));
            int width = U16(head, 0x24);
            int height = U16(head, 0x26);
            int bpp = U16(head, 0x2A);
            if (width <= 0 || height <= 0 || bpp is not (24 or 32))
                return false;

            header = new SgHeader(
                SgChunkKind.Crgb,
                (int)dataOffset,
                dataSize,
                rgbMode,
                canvasWidth,
                canvasHeight,
                offsetX,
                offsetY,
                width,
                height,
                bpp,
                0);
            return true;
        }

        if (tag.SequenceEqual("cJPG"u8))
        {
            if (dataSize < 3)
                return false;

            int canvasWidth = U16(head, 0x18);
            int canvasHeight = U16(head, 0x1A);
            int offsetX = BinaryPrimitives.ReadInt16LittleEndian(head.Slice(0x1C, 2));
            int offsetY = BinaryPrimitives.ReadInt16LittleEndian(head.Slice(0x1E, 2));
            int width = U16(head, 0x20);
            int height = U16(head, 0x22);
            uint jpegKey = U32(head, 0x28);
            if (width <= 0 || height <= 0)
                return false;

            header = new SgHeader(
                SgChunkKind.Cjpg,
                (int)dataOffset,
                dataSize,
                0,
                canvasWidth,
                canvasHeight,
                offsetX,
                offsetY,
                width,
                height,
                24,
                jpegKey);
            return true;
        }

        return false;
    }

    private static DecodedImageSet DecodeCjpg(string name, IBinarySource s, SgHeader header, OperationContext c)
    {
        byte[] payload = Bytes(s, header.DataOffset, header.DataSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        DecryptPayload(payload, header.JpegKey, c.CancellationToken);
        Require(payload.Length >= 3 && payload[0] == 0xFF && payload[1] == 0xD8 && payload[2] == 0xFF,
            "Decrypted Ivory SG cJPG payload is not a valid JPEG.");

        var (width, height, rgba) = SkiaImageRgba.Decode(payload, c.Limits, c.CancellationToken);
        bool hasCanvas = header.CanvasWidth >= width && header.CanvasHeight >= height;
        var metadata = new Dictionary<string, string>
        {
            ["ivory.sg.chunk"] = "cJPG"
        };
        var image = new DecodedImage(width, height, rgba, metadata: metadata)
        {
            Name = name,
            OffsetX = header.OffsetX,
            OffsetY = header.OffsetY,
            CanvasWidth = hasCanvas ? header.CanvasWidth : null,
            CanvasHeight = hasCanvas ? header.CanvasHeight : null
        };
        return new DecodedImageSet([image])
        {
            CanvasWidth = hasCanvas ? header.CanvasWidth : null,
            CanvasHeight = hasCanvas ? header.CanvasHeight : null
        };
    }

    private static DecodedImageSet DecodeCrgb(string name, IBinarySource s, SgHeader header, OperationContext c)
    {
        int pixelBytes = Pixels(header.Width, header.Height, c.Limits);
        byte[] data = Bytes(s, header.DataOffset, header.DataSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var rgba = new byte[pixelBytes];
        int channels = header.Bpp / 8;

        switch (header.RgbMode)
        {
            case 0:
                UnpackV0(data, header.Width, header.Height, channels, rgba, c.CancellationToken);
                break;
            case 1:
                UnpackV1(data, header.Width, header.Height, channels, rgba, c.CancellationToken);
                break;
            case 2 when channels == 3:
                UnpackV2Indexed(data, header.Width, header.Height, rgba, c.CancellationToken);
                break;
            case 2 when channels == 4:
                UnpackV2Alpha(data, header.Width, header.Height, rgba, c.CancellationToken);
                break;
            case 3:
                UnpackV3(data, header.Width, header.Height, channels, rgba, c.CancellationToken);
                break;
            default:
                throw new FormatFailure(DiagnosticCode.UnsupportedVariant,
                    $"Unsupported Ivory SG cRGB mode {header.RgbMode} ({header.Bpp} bpp).");
        }

        bool hasCanvas = header.CanvasWidth >= header.Width && header.CanvasHeight >= header.Height;
        var metadata = new Dictionary<string, string>
        {
            ["ivory.sg.chunk"] = "cRGB",
            ["ivory.sg.mode"] = header.RgbMode.ToString(),
            ["ivory.sg.bpp"] = header.Bpp.ToString()
        };
        var image = new DecodedImage(header.Width, header.Height, rgba, metadata: metadata)
        {
            Name = name,
            OffsetX = header.OffsetX,
            OffsetY = header.OffsetY,
            CanvasWidth = hasCanvas ? header.CanvasWidth : null,
            CanvasHeight = hasCanvas ? header.CanvasHeight : null
        };
        return new DecodedImageSet([image])
        {
            CanvasWidth = hasCanvas ? header.CanvasWidth : null,
            CanvasHeight = hasCanvas ? header.CanvasHeight : null
        };
    }

    private static void UnpackV0(
        ReadOnlySpan<byte> data, int width, int height, int channels, byte[] rgba, CancellationToken ct)
    {
        long required = checked((long)width * height * channels);
        Require(required <= data.Length, "Ivory SG v0 image data is truncated.");

        int pixelCount = checked(width * height);
        int src = 0;
        int dst = 0;
        for (int i = 0; i < pixelCount; i++)
        {
            if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            rgba[dst++] = data[src + 2];
            rgba[dst++] = data[src + 1];
            rgba[dst++] = data[src];
            rgba[dst++] = channels == 4 ? data[src + 3] : (byte)255;
            src += channels;
        }
    }

    private static void UnpackV1(
        ReadOnlySpan<byte> data, int width, int height, int channels, byte[] rgba, CancellationToken ct)
    {
        var line = new byte[checked(width * channels)];
        int pos = 0;
        int dst = 0;

        for (int y = 0; y < height; y++)
        {
            if ((y & 0x3F) == 0) ct.ThrowIfCancellationRequested();
            for (int ch = 0; ch < channels; ch++)
            {
                int planeBase = ch * width;
                int x = 0;
                while (x < width)
                {
                    Require(pos < data.Length, "Ivory SG v1 RLE stream is truncated.");
                    byte ctl = data[pos++];
                    int count = ctl & 0x3F;
                    if ((ctl & 0x40) != 0)
                    {
                        Require(pos < data.Length, "Ivory SG v1 RLE count is truncated.");
                        count = (count << 8) | data[pos++];
                    }

                    Require(count <= width - x, "Ivory SG v1 RLE run exceeds image width.");
                    if ((ctl & 0x80) != 0)
                    {
                        Require(pos < data.Length, "Ivory SG v1 RLE value is truncated.");
                        byte value = data[pos++];
                        line.AsSpan(planeBase + x, count).Fill(value);
                    }
                    else
                    {
                        Require(count <= data.Length - pos, "Ivory SG v1 literal run is truncated.");
                        data.Slice(pos, count).CopyTo(line.AsSpan(planeBase + x, count));
                        pos += count;
                    }

                    x += count;
                }
            }

            int greenBase = width;
            int redBase = width * 2;
            int alphaBase = width * 3;
            for (int x = 0; x < width; x++)
            {
                rgba[dst++] = line[redBase + x];
                rgba[dst++] = line[greenBase + x];
                rgba[dst++] = line[x];
                rgba[dst++] = channels == 4 ? line[alphaBase + x] : (byte)255;
            }
        }
    }

    private static void UnpackV2Indexed(
        ReadOnlySpan<byte> data, int width, int height, byte[] rgba, CancellationToken ct)
    {
        long dataStartLong = checked((long)PaletteBytes + (long)height * 4);
        Require(dataStartLong <= data.Length, "Ivory SG v2 palette or row table is truncated.");
        int dataStart = (int)dataStartLong;

        for (int y = 0; y < height; y++)
        {
            if ((y & 0x3F) == 0) ct.ThrowIfCancellationRequested();
            int rowOffset = I32(data, PaletteBytes + y * 4);
            Require(rowOffset >= 0 && (long)dataStart + rowOffset <= data.Length,
                "Ivory SG v2 row offset is out of range.");

            int pos = dataStart + rowOffset;
            int x = 0;
            int dst = y * width * 4;
            while (x < width)
            {
                Require(pos < data.Length, "Ivory SG v2 RLE stream is truncated.");
                int ctl = data[pos++];
                int count = ctl >> 2;
                if ((ctl & 2) != 0)
                {
                    Require(pos < data.Length, "Ivory SG v2 RLE count is truncated.");
                    count |= data[pos++] << 6;
                }

                count = Math.Min(count, width - x);
                if ((ctl & 1) != 0)
                {
                    Require(pos < data.Length, "Ivory SG v2 palette index is truncated.");
                    int palOff = data[pos++] * 4;
                    byte b = data[palOff];
                    byte g = data[palOff + 1];
                    byte r = data[palOff + 2];
                    for (int i = 0; i < count; i++)
                    {
                        rgba[dst++] = r;
                        rgba[dst++] = g;
                        rgba[dst++] = b;
                        rgba[dst++] = 255;
                    }
                }
                else
                {
                    Require(count <= data.Length - pos, "Ivory SG v2 literal run is truncated.");
                    for (int i = 0; i < count; i++)
                    {
                        int palOff = data[pos++] * 4;
                        rgba[dst++] = data[palOff + 2];
                        rgba[dst++] = data[palOff + 1];
                        rgba[dst++] = data[palOff];
                        rgba[dst++] = 255;
                    }
                }

                x += count;
            }
        }
    }

    private static void UnpackV2Alpha(
        ReadOnlySpan<byte> data, int width, int height, byte[] rgba, CancellationToken ct)
    {
        long dataStartLong = checked((long)PaletteBytes + (long)height * 4);
        Require(dataStartLong <= data.Length, "Ivory SG v2 alpha palette or row table is truncated.");
        int dataStart = (int)dataStartLong;

        for (int y = 0; y < height; y++)
        {
            if ((y & 0x3F) == 0) ct.ThrowIfCancellationRequested();
            int rowOffset = I32(data, PaletteBytes + y * 4);
            Require(rowOffset >= 0 && (long)dataStart + rowOffset <= data.Length,
                "Ivory SG v2 alpha row offset is out of range.");

            var bits = new LsbBitReader(data, dataStart + rowOffset);
            int x = 0;
            int dst = y * width * 4;
            while (x < width)
            {
                int ctl = bits.ReadBits(2);
                int count = (ctl & 2) != 0 ? bits.ReadBits(10) : bits.ReadBits(2);
                // Real encoders emit ctl == 0, count == 0 padding tokens; EOF checks guarantee termination.
                count = Math.Min(count, width - x);
                if ((ctl & 1) != 0)
                {
                    int a4 = bits.ReadBits(4);
                    byte alpha = a4 == 0 ? (byte)0 : (byte)((a4 << 4) | 0x0F);
                    int palOff = bits.ReadBits(8) * 4;
                    byte b = data[palOff];
                    byte g = data[palOff + 1];
                    byte r = data[palOff + 2];
                    for (int i = 0; i < count; i++)
                    {
                        rgba[dst++] = r;
                        rgba[dst++] = g;
                        rgba[dst++] = b;
                        rgba[dst++] = alpha;
                    }
                }
                else
                {
                    for (int i = 0; i < count; i++)
                    {
                        int a4 = bits.ReadBits(4);
                        byte alpha = a4 == 0 ? (byte)0 : (byte)((a4 << 4) | 0x0F);
                        int palOff = bits.ReadBits(8) * 4;
                        rgba[dst++] = data[palOff + 2];
                        rgba[dst++] = data[palOff + 1];
                        rgba[dst++] = data[palOff];
                        rgba[dst++] = alpha;
                    }
                }

                x += count;
            }
        }
    }

    private static void UnpackV3(
        ReadOnlySpan<byte> data, int width, int height, int channels, byte[] rgba, CancellationToken ct)
    {
        long dataStartLong = (long)height * 4;
        Require(dataStartLong <= data.Length, "Ivory SG v3 row table is truncated.");
        int dataStart = (int)dataStartLong;

        for (int y = 0; y < height; y++)
        {
            if ((y & 0x3F) == 0) ct.ThrowIfCancellationRequested();
            int rowOffset = I32(data, y * 4);
            Require(rowOffset >= 0 && (long)dataStart + rowOffset <= data.Length,
                "Ivory SG v3 row offset is out of range.");

            int pos = dataStart + rowOffset;
            int x = 0;
            int dst = y * width * 4;
            while (x < width)
            {
                Require(pos < data.Length, "Ivory SG v3 RLE stream is truncated.");
                byte ctl = data[pos++];
                int count = ctl & 0x3F;
                if ((ctl & 0x40) != 0)
                {
                    Require(pos < data.Length, "Ivory SG v3 RLE count is truncated.");
                    count = (count << 8) | data[pos++];
                }

                Require(count <= width - x, "Ivory SG v3 RLE run exceeds image width.");
                if ((ctl & 0x80) != 0)
                {
                    Require(channels <= data.Length - pos, "Ivory SG v3 repeat pixel is truncated.");
                    byte b = data[pos];
                    byte g = data[pos + 1];
                    byte r = data[pos + 2];
                    byte a = channels == 4 ? data[pos + 3] : (byte)255;
                    pos += channels;
                    for (int i = 0; i < count; i++)
                    {
                        rgba[dst++] = r;
                        rgba[dst++] = g;
                        rgba[dst++] = b;
                        rgba[dst++] = a;
                    }
                }
                else
                {
                    int byteCount = checked(count * channels);
                    Require(byteCount <= data.Length - pos, "Ivory SG v3 literal run is truncated.");
                    for (int i = 0; i < count; i++)
                    {
                        rgba[dst++] = data[pos + 2];
                        rgba[dst++] = data[pos + 1];
                        rgba[dst++] = data[pos];
                        rgba[dst++] = channels == 4 ? data[pos + 3] : (byte)255;
                        pos += channels;
                    }
                }

                x += count;
            }
        }
    }

    internal static void DecryptPayload(byte[] payload, uint seed, CancellationToken ct = default)
    {
        if (seed == 0 || payload.Length < 4)
            return;

        Span<uint> key = stackalloc uint[32];
        Span<uint> keep = stackalloc uint[32];
        Span<uint> swapLo = stackalloc uint[32];
        Span<uint> swapHi = stackalloc uint[32];

        uint current = seed;
        for (int i = 0; i < 32; i++)
        {
            uint code = 0;
            uint k = current;
            for (int j = 0; j < 16; j++)
            {
                code = (((k ^ (k >> 1)) << 15) | ((code & 0xFFFFu) >> 1)) & 0xFFFFu;
                k >>= 2;
            }

            key[i] = current;
            uint sl = 0;
            for (int j = 0; j < 16; j++)
            {
                if (((code >> j) & 1u) != 0)
                    sl |= 1u << (2 * j);
            }

            swapLo[i] = sl;
            swapHi[i] = sl << 1;
            keep[i] = ~(sl | (sl << 1));
            current = BitOperations.RotateLeft(current, 1);
        }

        int words = payload.Length / 4;
        for (int i = 0; i < words; i++)
        {
            if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int off = i * 4;
            int idx = i & 0x1F;
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(off, 4));
            uint d = (v & keep[idx]) | ((v & swapLo[idx]) << 1) | ((v & swapHi[idx]) >> 1);
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(off, 4), d ^ key[idx]);
        }
    }

    private ref struct LsbBitReader(ReadOnlySpan<byte> data, int pos)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _pos = pos;
        private uint _bits;
        private int _bitCount;

        public int ReadBits(int count)
        {
            while (_bitCount < count)
            {
                if (_pos >= _data.Length)
                    throw new InvalidDataException("Unexpected end of Ivory SG v2 bitstream.");
                _bits |= (uint)_data[_pos++] << _bitCount;
                _bitCount += 8;
            }

            int value = (int)(_bits & ((1u << count) - 1u));
            _bits >>= count;
            _bitCount -= count;
            return value;
        }
    }
}
