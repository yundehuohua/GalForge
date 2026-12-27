using GalForge.Core.Media;

namespace GalForge.Engines.Classic;

/// <summary>
/// Decoder for raw old-style rUGP/AGES image records (dword 0x45 header) that are stored
/// directly in the RIO stream without an ICI directory entry (Muv-Luv Win7 and similar).
/// kind 2 is a Cr6Ti LSB-first bitstream, kind 3 is a CRip008 MSB-first bitstream.
/// Bitstream layouts follow the public AgeReVerse (MIT) documentation.
/// </summary>
public sealed class RugpAgesImageDecoder()
    : ClassicImage("image.rugp.ages", "rUGP AGES Image (Cr6Ti/CRip008)", "rUGP", ".rip")
{
    private const int HeaderProbeBytes = 48;

    internal readonly record struct AgesHeader(
        int Width,
        int Height,
        int X,
        int Y,
        int DrawWidth,
        int DrawHeight,
        int Kind,
        int Depth,
        int Flags,
        int BBits,
        int GBits,
        int RBits,
        int HeaderBytes,
        int PayloadLength);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < HeaderProbeBytes || limits.MaxProbeBytes < HeaderProbeBytes) return false;
        byte[] head = s.ReadBytesAt(0, HeaderProbeBytes);
        return TryParseHeader(head, limits, out _);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        c.CancellationToken.ThrowIfCancellationRequested();
        Require(s.Length >= HeaderProbeBytes, "rUGP AGES image is truncated.");
        byte[] head = s.ReadBytesAt(0, HeaderProbeBytes);
        Require(TryParseHeader(head, c.Limits, out var hdr), "Not a raw rUGP AGES image record.");

        int total = hdr.HeaderBytes + hdr.PayloadLength;
        Require(total <= s.Length, "rUGP AGES image payload is truncated.");
        byte[] record = Bytes(s, 0, total, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba = hdr.Kind == 2
            ? DecodeCr6TiKind2(record, hdr, c.Limits, c.CancellationToken)
            : DecodeCrip008Kind3(record, hdr, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(hdr.Width, hdr.Height, rgba)]));
    }

    internal static bool TryParseHeader(ReadOnlySpan<byte> header, ResourceLimits limits, out AgesHeader parsed)
    {
        parsed = default;
        if (header.Length < HeaderProbeBytes) return false;
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != 0x45) return false;

        int w = BinaryPrimitives.ReadUInt16LittleEndian(header[4..]);
        int h = BinaryPrimitives.ReadUInt16LittleEndian(header[6..]);
        int x = BinaryPrimitives.ReadUInt16LittleEndian(header[8..]);
        int y = BinaryPrimitives.ReadUInt16LittleEndian(header[10..]);
        int dw = BinaryPrimitives.ReadUInt16LittleEndian(header[12..]);
        int dh = BinaryPrimitives.ReadUInt16LittleEndian(header[14..]);
        int kind = header[16];
        int depth = header[17];
        int version = BinaryPrimitives.ReadUInt16LittleEndian(header[18..]);
        int flags = header[20];
        int bBits = header[21];
        int gBits = header[22];
        int rBits = header[23];

        if (version is not (0x81 or 0)) return false;
        if (bBits is < 1 or > 8 || gBits is < 1 or > 8 || rBits is < 1 or > 8) return false;
        if (w <= 0 || h <= 0) return false;
        if (w > limits.MaxImageDimension || h > limits.MaxImageDimension) return false;
        if ((long)w * h * 4 > limits.MaxDecodedImageBytes) return false;
        if (dw == 0) dw = w;
        if (dh == 0) dh = h;
        if (dw > w || dh > h || x + dw > w || y + dh > h) return false;

        int payload;
        int headerBytes;
        if (kind == 2)
        {
            if (depth is not (3 or 6)) return false;
            if (header[34] != 0 || header[35] != 0 || header[36] != 0 || header[37] != 0 ||
                header[38] != 0 || header[39] != 0 || header[40] != 0 || header[41] != 0)
                return false;
            payload = BinaryPrimitives.ReadInt32LittleEndian(header[30..]);
            headerBytes = 42;
        }
        else if (kind == 3)
        {
            if (depth != 3) return false;
            if (header[31] != 0 || header[32] != 0 || header[33] != 0 || header[34] != 0)
                return false;
            payload = BinaryPrimitives.ReadInt32LittleEndian(header[27..]);
            headerBytes = 35;
        }
        else
        {
            return false;
        }

        if (payload <= 0 || payload > 8 * 1024 * 1024) return false;
        parsed = new AgesHeader(w, h, x, y, dw, dh, kind, depth, flags, bBits, gBits, rBits, headerBytes, payload);
        return true;
    }

    // ------------------------------------------------------------------
    // kind 2: Cr6Ti LSB-first bitstream (opaque delta codec)
    // ------------------------------------------------------------------

    private static byte[] DecodeCr6TiKind2(byte[] record, AgesHeader hdr, ResourceLimits limits, CancellationToken ct)
    {
        int width = hdr.DrawWidth;
        int height = hdr.DrawHeight;
        Pixels(hdr.Width, hdr.Height, limits);
        var bits = new LsbBitReader(record.AsMemory(hdr.HeaderBytes, hdr.PayloadLength));
        byte[] canvas = new byte[checked(hdr.Width * hdr.Height * 4)];

        int[] prevR = new int[width];
        int[] prevG = new int[width];
        int[] prevB = new int[width];

        for (int y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            int r = 0, g = 0, b = 0;
            int dr = 0, dg = 0, db = 0;
            int x = 0;
            int canvasRow = (hdr.Y + y) * hdr.Width + hdr.X;
            while (x < width)
            {
                int literalCount = bits.Unsigned() + 1;
                Require(literalCount <= width - x, "Cr6Ti literal run exceeds row width.");
                for (int i = 0; i < literalCount; i++, x++)
                {
                    if (bits.Bit() != 0)
                    {
                        r = prevR[x];
                        g = prevG[x];
                        b = prevB[x];
                        dr = dg = db = 0;
                    }
                    else
                    {
                        int prediction = Clamp8(g + dg * 2) - g;
                        dg = bits.Signed();
                        dg = Math.Clamp(dg + prediction / 2, -128, 127);
                        dr = db = dg;
                        r = Clamp8(r + dr * 2);
                        g = Clamp8(g + dg * 2);
                        b = Clamp8(b + db * 2);
                        r = Clamp8(r + bits.Signed() * 2);
                        b = Clamp8(b + bits.Signed() * 2);
                    }

                    prevR[x] = r;
                    prevG[x] = g;
                    prevB[x] = b;
                    PutRgba(canvas, canvasRow + x, r, g, b, 255);
                }

                if (x >= width) continue;
                int repeatCount = bits.Unsigned() + 1;
                Require(repeatCount <= width - x, "Cr6Ti repeat run exceeds row width.");
                for (int i = 0; i < repeatCount; i++, x++)
                {
                    prevR[x] = r;
                    prevG[x] = g;
                    prevB[x] = b;
                    PutRgba(canvas, canvasRow + x, r, g, b, 255);
                }
                dr = dg = db = 0;
            }
        }

        bits.ValidateZeroPadding(16);
        return canvas;
    }

    private static void PutRgba(byte[] canvas, int pixelIndex, int r, int g, int b, int alpha)
    {
        int p = pixelIndex * 4;
        canvas[p] = (byte)b;
        canvas[p + 1] = (byte)g;
        canvas[p + 2] = (byte)r;
        canvas[p + 3] = (byte)alpha;
    }

    private static int Clamp8(int value) => value < 0 ? 0 : value > 255 ? 255 : value;

    // ------------------------------------------------------------------
    // kind 3: CRip008 MSB-first bitstream with draw rectangle + alpha codes
    // ------------------------------------------------------------------

    private static readonly byte[] Crip008CodeTable = BuildCrip008CodeTable();

    private static byte[] BuildCrip008CodeTable()
    {
        var table = new byte[0x1000 * 2];
        for (int index = 0; index < 0x1000; index++)
        {
            int value = 1;
            int bitCount = 1;
            int bit = 12;
            while (true)
            {
                bitCount += 2;
                bit -= 1;
                value = ((index >> (bit & 0x1F)) & 1) + value * 2;
                bit -= 1;
                if (((index >> (bit & 0x1F)) & 1) == 0) break;
            }
            if (bitCount >= 0x0E) value >>= 1;
            table[index * 2] = (byte)(value & 0xFF);
            table[index * 2 + 1] = (byte)(bitCount & 0xFF);
        }
        return table;
    }

    private static byte[] DecodeCrip008Kind3(byte[] record, AgesHeader hdr, ResourceLimits limits, CancellationToken ct)
    {
        int width = hdr.Width;
        int height = hdr.Height;
        int decodeWidth = hdr.DrawWidth;
        int decodeHeight = hdr.DrawHeight;
        Pixels(width, height, limits);
        byte[] canvas = new byte[checked(width * height * 4)];
        int[] lineBuf = new int[decodeWidth];
        var bits = new Crip008BitReader(record.AsMemory(hdr.HeaderBytes, hdr.PayloadLength), Crip008CodeTable);

        int bShift = 8 - hdr.BBits;
        int gShift = 16 - hdr.GBits;
        int rShift = 24 - hdr.RBits;
        int baseline = ((0xFF >> hdr.RBits) << 16) | ((0xFF >> hdr.GBits) << 8) | (0xFF >> hdr.BBits);
        int maxB = 0xFF >> bShift;
        int maxG = 0xFF >> (8 - hdr.GBits);
        int maxR = 0xFF >> (8 - hdr.RBits);

        for (int y = 0; y < decodeHeight; y++)
        {
            ct.ThrowIfCancellationRequested();
            int alpha = 0;
            int rgb = 0;
            int greenAcc = 0;
            int repeatCount = 0;
            bool repeat = true;
            int chunkSize = 0;
            int x = 0;
            while (x < decodeWidth)
            {
                if (chunkSize == 0)
                {
                    alpha += bits.ReadSignedInt();
                    Require(alpha is >= 0 and <= 32, "CRip008 alpha out of range.");
                    if (alpha == 0 || alpha == 32)
                    {
                        chunkSize = bits.ReadInt();
                        Require(chunkSize >= 0 && chunkSize <= decodeWidth - x, "CRip008 alpha chunk exceeds row.");
                    }
                }

                if (alpha != 0)
                {
                    if (alpha == 32) chunkSize--;
                    if (repeatCount == 0)
                    {
                        repeatCount = bits.ReadInt();
                        repeat = !repeat;
                        greenAcc = 0;
                        Require(repeatCount >= 0 && repeatCount <= decodeWidth - x, "CRip008 repeat segment exceeds row.");
                    }
                    repeatCount--;

                    if (!repeat)
                    {
                        if (bits.Bit() != 0)
                        {
                            rgb = lineBuf[x];
                            greenAcc = 0;
                        }
                        else
                        {
                            int rawG = bits.ReadSignedInt();
                            int bInc = bits.ReadSignedInt();
                            int rInc = bits.ReadSignedInt();
                            (rgb, greenAcc) = ApplyRgbDelta(rgb, greenAcc, rawG, bInc, rInc,
                                bShift, gShift, rShift, maxB, maxG, maxR);
                        }
                    }

                    int pixel = unchecked(baseline + rgb) & 0x00FFFFFF;
                    if (alpha == 32) pixel |= unchecked((int)0x80000000);
                    else pixel |= (alpha << 26) & unchecked((int)0xFF000000);

                    int canvasIndex = (hdr.Y + y) * width + hdr.X + x;
                    WriteNativePixel(canvas, canvasIndex, pixel);
                    lineBuf[x] = rgb;
                    x++;
                }
                else
                {
                    x += chunkSize;
                    chunkSize = 0;
                }
            }
        }

        bits.ValidateZeroPadding();

        // Convert the native BGRA/alpha-code buffer into straight RGBA like the documented
        // review conversion: alpha 0..127 -> 0..255 scaled, >= 0x80 -> fully opaque.
        byte[] rgba = new byte[canvas.Length];
        for (int i = 0; i < canvas.Length; i += 4)
        {
            int c0 = canvas[i], c1 = canvas[i + 1], c2 = canvas[i + 2];
            int alpha = canvas[i + 3];
            if (alpha != 0)
            {
                alpha = alpha >= 0x80
                    ? 0xFF
                    : (int)Math.Min(0xFF, Math.Round((alpha + 3) * 255.0 / 0x80, MidpointRounding.ToEven));
            }
            rgba[i] = (byte)c2;
            rgba[i + 1] = (byte)c0;
            rgba[i + 2] = (byte)c1;
            rgba[i + 3] = (byte)alpha;
        }
        return rgba;
    }

    private static void WriteNativePixel(byte[] canvas, int pixelIndex, int pixel)
    {
        int p = pixelIndex * 4;
        canvas[p] = (byte)pixel;
        canvas[p + 1] = (byte)(pixel >> 8);
        canvas[p + 2] = (byte)(pixel >> 16);
        canvas[p + 3] = (byte)(pixel >> 24);
    }

    private static (int Rgb, int GreenAcc) ApplyRgbDelta(
        int rgb,
        int greenAcc,
        int rawG,
        int bInc,
        int rInc,
        int bShift,
        int gShift,
        int rShift,
        int maxB,
        int maxG,
        int maxR)
    {
        int currentG = (int)(((uint)rgb & 0x0000FF00) >> gShift);
        int greenBase = ClampRelative(greenAcc, currentG, maxG);
        int green = rawG + greenBase;

        int currentB = (rgb & 0x000000FF) >> bShift;
        int bBase = ClampRelative(green, currentB, maxB);
        int currentR = (rgb & 0x00FF0000) >> rShift;
        int rBase = ClampRelative(green, currentR, maxR);

        rgb = unchecked(rgb
            + ((bBase + bInc) << bShift)
            + (green << gShift)
            + ((rBase + rInc) << rShift));
        return (rgb, green);
    }

    private static int ClampRelative(int value, int current, int maximum)
    {
        int low = -current;
        int high = maximum - current;
        if (value < low) return low;
        if (value > high) return high;
        return value;
    }

    private sealed class LsbBitReader(ReadOnlyMemory<byte> data)
    {
        private readonly ReadOnlyMemory<byte> _data = data;
        private int _bitPosition;

        public int Bit()
        {
            if (_bitPosition >= _data.Length * 8)
                throw new InvalidDataException("Cr6Ti bitstream ended unexpectedly.");
            int value = (_data.Span[_bitPosition >> 3] >> (_bitPosition & 7)) & 1;
            _bitPosition++;
            return value;
        }

        public int Signed()
        {
            if (Bit() == 0) return 0;
            int sign = Bit() != 0 ? -1 : 1;
            int value = 1;
            for (int i = 0; i < 6; i++)
            {
                if (Bit() == 0) return sign * value;
                value = (value << 1) | Bit();
            }
            return sign * value;
        }

        public int Unsigned()
        {
            if (Bit() == 0) return 0;
            int value = 1;
            for (int i = 0; i < 31; i++)
            {
                value = (value << 1) | Bit();
                if (Bit() == 0) return value - 1;
            }
            throw new InvalidDataException("Cr6Ti unsigned code is too long.");
        }

        public void ValidateZeroPadding(int maxPaddingBits)
        {
            int totalBits = _data.Length * 8;
            int remaining = totalBits - _bitPosition;
            if (remaining < 0 || remaining > maxPaddingBits)
                throw new InvalidDataException("Cr6Ti payload has invalid trailing padding.");
            for (int pos = _bitPosition; pos < totalBits; pos++)
            {
                if (((_data.Span[pos >> 3] >> (pos & 7)) & 1) != 0)
                    throw new InvalidDataException("Cr6Ti padding contains a set bit.");
            }
        }
    }

    private sealed class Crip008BitReader
    {
        private readonly ReadOnlyMemory<byte> _data;
        private readonly byte[] _table;
        private int _pos;
        private int _bitPosition;
        private readonly int _totalBits;
        private int _bitsLeft = 32;
        private uint _bits;

        public Crip008BitReader(ReadOnlyMemory<byte> data, byte[] table)
        {
            _data = data;
            _table = table;
            _totalBits = data.Length * 8;
            for (int shift = 24; shift >= 0; shift -= 8)
            {
                uint value = _pos < _data.Length ? _data.Span[_pos] : 0u;
                if (_pos < _data.Length) _pos++;
                _bits |= value << shift;
            }
        }

        public int Bit()
        {
            int value = (_bits & 0x80000000u) != 0 ? 1 : 0;
            Consume(1);
            return value;
        }

        public int ReadInt()
        {
            if ((_bits & 0x80000000u) == 0)
            {
                Consume(1);
                return 1;
            }
            int index = (int)((_bits >> 19) & 0xFFF);
            int value = _table[index * 2];
            int bitCount = _table[index * 2 + 1];
            if (bitCount < 0x0E)
            {
                Consume(bitCount);
                return value;
            }
            Consume(13);
            index = (int)((_bits >> 20) & 0xFFF);
            int lowValue = _table[index * 2];
            int extraBits = _table[index * 2 + 1] - 1;
            int shift = extraBits >> 1;
            value = (value << shift) | (lowValue - (1 << shift));
            Consume(extraBits);
            return value;
        }

        public int ReadSignedInt()
        {
            if ((_bits & 0x80000000u) == 0)
            {
                Consume(1);
                return 0;
            }
            int sign = (_bits & 0x40000000u) != 0 ? 1 : 0;
            Consume(2);
            int value = ReadInt();
            return sign != 0 ? -value : value;
        }

        public void ValidateZeroPadding()
        {
            int remaining = _totalBits - _bitPosition;
            if (remaining is < 0 or > 7)
                throw new InvalidDataException("CRip008 payload has invalid trailing padding.");
            for (int position = _bitPosition; position < _totalBits; position++)
            {
                int byteIndex = position >> 3;
                int bitIndex = position & 7;
                if ((_data.Span[byteIndex] & (1 << (7 - bitIndex))) != 0)
                    throw new InvalidDataException("CRip008 padding contains a set bit.");
            }
        }

        private void Consume(int bitCount)
        {
            if (bitCount < 0 || bitCount > _totalBits - _bitPosition)
                throw new InvalidDataException("CRip008 bitstream ended unexpectedly.");
            _bitPosition += bitCount;
            _bits <<= bitCount & 31;
            _bitsLeft -= bitCount;
            Refill();
        }

        private void Refill()
        {
            if (_bitsLeft > 24) return;
            int shift = 24 - _bitsLeft;
            int count = (shift >> 3) + 1;
            _bitsLeft += count * 8;
            while (count > 0)
            {
                if (_pos < _data.Length)
                {
                    _bits |= (uint)_data.Span[_pos] << (shift & 31);
                    _pos++;
                }
                shift -= 8;
                count--;
            }
        }
    }
}
