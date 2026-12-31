namespace GalForge.Engines.Classic;

/// <summary>Clean-room decoder for rUGP serialized CS5i 32-bit BGRA image objects.</summary>
public sealed class RugpS5iImageDecoder()
    : ClassicImage("image.rugp.s5i", "rUGP CS5i Image", "rUGP", ".s5i")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 24 && s.Length >= 32 &&
        s.ReadUInt32LE(0) == RugpRioArchiveFormat.ObjectSignature &&
        TryReadObjectClass(s, limits, out string cls, out _, out _, out _) &&
        cls == "CS5i";

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        c.CancellationToken.ThrowIfCancellationRequested();
        Require(TryReadObjectClass(s, c.Limits, out string cls, out int objectPos, out _, out int objectSchema) && cls == "CS5i",
            "Not a CS5i object.");

        long pos = objectPos + 8;
        Bounds(pos, 12, s.Length);
        int width = s.ReadUInt16LE(pos);
        int height = s.ReadUInt16LE(pos + 2);
        int outputBytes = Pixels(width, height, c.Limits);

        long pixelOffset = objectPos + 0x14;
        int rawSize;
        if (objectSchema != 0)
        {
            Bounds(pixelOffset, 4, s.Length);
            rawSize = s.ReadInt32LE(pixelOffset);
            pixelOffset += 4;
            Require(rawSize >= outputBytes, "CS5i pixel buffer shorter than image dimensions.");
        }
        else
        {
            rawSize = outputBytes;
        }

        byte[] bgra = Bytes(s, pixelOffset, rawSize, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        byte[] rgba = new byte[outputBytes];
        for (int i = 0; i < outputBytes; i += 4)
            Bgra(bgra.AsSpan(i, 4), rgba.AsSpan(i, 4), 4);

        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
    }

    internal static bool TryReadObjectClass(
        IBinarySource s,
        ResourceLimits limits,
        out string className,
        out int objectPos,
        out int streamVersion,
        out int objectSchema)
    {
        className = string.Empty;
        objectPos = 0;
        streamVersion = 0;
        objectSchema = 0;

        int probeLen = (int)Math.Min(s.Length, Math.Min(limits.MaxProbeBytes, 128));
        if (probeLen < 12) return false;
        byte[] buf = s.ReadBytesAt(0, probeLen);
        if (U32(buf, 0) != RugpRioArchiveFormat.ObjectSignature) return false;

        int pos = 4;
        int ver = U16(buf, pos);
        pos += 2;
        if (ver is >= 0x10 and <= 0x3FFF)
        {
            streamVersion = ver;
            if (ver >= 0x11)
            {
                if (pos + 2 > buf.Length) return false;
                pos += 2;
            }
        }
        else
        {
            pos -= 2;
        }

        if (pos + 6 > buf.Length) return false;
        int wTag = U16(buf, pos);
        pos += 2;
        if (wTag != 0xFFFF) return false;

        objectSchema = U16(buf, pos);
        pos += 2;
        int len = U16(buf, pos);
        pos += 2;
        if (len is <= 0 or >= 0x40 || pos + len > buf.Length) return false;

        className = Encoding.ASCII.GetString(buf, pos, len);
        objectPos = pos + len;
        return true;
    }
}

/// <summary>Clean-room decoder for rUGP serialized CRip / CRip007 compressed image objects.</summary>
public sealed class RugpRipImageDecoder()
    : ClassicImage("image.rugp.rip", "rUGP CRip Image", "rUGP", ".rip", ".sia")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 24 && s.Length >= 36 &&
        s.ReadUInt32LE(0) == RugpRioArchiveFormat.ObjectSignature &&
        RugpS5iImageDecoder.TryReadObjectClass(s, limits, out string cls, out _, out _, out _) &&
        cls is "CRip" or "CRip007";

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        c.CancellationToken.ThrowIfCancellationRequested();
        Require(RugpS5iImageDecoder.TryReadObjectClass(s, c.Limits, out string cls, out int objectPos, out _, out int objectSchema),
            "Not a rUGP CRip object.");

        byte[] rest = Bytes(s, objectPos, s.Length - objectPos, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var r = new RugpRioArchiveFormat.RioByteReader(rest);

        DecodedImage img = cls == "CRip007"
            ? DecodeCrip007(r, objectSchema, c.Limits, c.CancellationToken)
            : DecodeCrip(r, c.Limits, c.CancellationToken);

        return ValueTask.FromResult(new DecodedImageSet([img]));
    }

    private static DecodedImage DecodeCrip(RugpRioArchiveFormat.RioByteReader r, ResourceLimits limits, CancellationToken ct)
    {
        _ = r.ReadI32(); // version
        int ox = r.ReadU16();
        int oy = r.ReadU16();
        int width = r.ReadU16();
        int height = r.ReadU16();
        int w = r.ReadU16();
        int h = r.ReadU16();
        int flags = r.ReadI32();
        int size = r.ReadI32();
        _ = r.ReadI32();
        byte[] data = r.ReadBytes(size).ToArray();

        int mode = flags & 0xFF;
        if (mode == 1)
        {
            int outBytes = Pixels(width, height, limits);
            byte[] rgba = new byte[outBytes];
            int src = 0;
            for (int y = 0; y < height; y++)
            {
                ct.ThrowIfCancellationRequested();
                byte color = 0;
                int rem = width;
                int dst = y * width * 4;
                while (rem > 0)
                {
                    Require(src < data.Length, "Truncated SIA stream.");
                    int count = data[src++];
                    Require(count <= rem, "SIA run exceeds scanline width.");
                    for (int i = 0; i < count; i++, dst += 4)
                    {
                        rgba[dst] = color;
                        rgba[dst + 1] = color;
                        rgba[dst + 2] = color;
                        rgba[dst + 3] = 255;
                    }
                    rem -= count;
                    if (rem > 0 && src < data.Length)
                        color = data[src++];
                }
            }
            return new DecodedImage(width, height, rgba) { OffsetX = ox, OffsetY = oy };
        }

        if (mode == 2)
        {
            int sub = (flags >> 16) & 0xFF;
            if (sub is not (1 or 3))
                throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported CRip RGB submode {sub}.");

            int outBytes = Pixels(width, height, limits);
            byte[] rgba = new byte[outBytes];
            var bits = new MsbBitReader(data);
            int rgb = 0;
            int stride = width * 4;
            for (int row = height - 1; row >= 0; row--)
            {
                ct.ThrowIfCancellationRequested();
                int dst = row * stride;
                for (int x = 0; x < width; x++, dst += 4)
                {
                    if (bits.Bit() != 0)
                    {
                        int b = sub == 1 ? ReadLong(bits, rgb) : ReadLong(bits, rgb) + 3;
                        int g = sub == 1 ? ReadLong(bits, rgb >> 8) : ReadShort(bits, rgb >> 8) + 1;
                        int red = sub == 1 ? ReadLong(bits, rgb >> 16) : ReadLong(bits, rgb >> 16) + 3;
                        rgb = ((red & 0xFF) << 16) | ((g & 0xFF) << 8) | (b & 0xFF);
                    }
                    rgba[dst] = (byte)(rgb >> 16);
                    rgba[dst + 1] = (byte)(rgb >> 8);
                    rgba[dst + 2] = (byte)rgb;
                    rgba[dst + 3] = 255;
                }
            }
            return new DecodedImage(width, height, rgba) { OffsetX = ox, OffsetY = oy };
        }

        if (mode == 3 && ((flags >> 16) & 0xFF) == 2)
        {
            int outBytes = Pixels(w, h, limits);
            Require(data.Length >= 4);
            int src = I32(data, 0);
            Require(src >= 4 && src <= data.Length);
            var bits = new MsbBitReader(data.AsSpan(4, src - 4).ToArray());
            byte[] rgba = new byte[outBytes];
            int dst = 0;
            for (int y = 0; y < h; y++)
            {
                ct.ThrowIfCancellationRequested();
                int rgb = 0;
                int alpha = 0;
                int x = 0;
                while (x < w)
                {
                    Require(src < data.Length);
                    int len = data[src++];
                    Require(x + len <= w);
                    if (alpha != 0)
                    {
                        for (int i = 0; i < len; i++, dst += 4)
                        {
                            if (bits.Bit() != 0)
                            {
                                int b = ReadABits(bits, rgb) + 3;
                                int g = ReadABits(bits, rgb >> 8) + 3;
                                int red = ReadABits(bits, rgb >> 16) + 3;
                                rgb = ((red & 0xFF) << 16) | ((g & 0xFF) << 8) | (b & 0xFF);
                            }
                            rgba[dst] = (byte)(rgb >> 16);
                            rgba[dst + 1] = (byte)(rgb >> 8);
                            rgba[dst + 2] = (byte)rgb;
                            rgba[dst + 3] = (byte)alpha;
                        }
                    }
                    else
                    {
                        dst += len * 4;
                    }
                    x += len;
                    if (x >= w) break;
                    if (bits.Bit() != 0) alpha = (bits.Bits(7) << 1) + 1;
                    else if (bits.Bit() != 0) alpha = 0xFF;
                    else alpha = 0;
                }
            }
            return new DecodedImage(w, h, rgba) { OffsetX = ox, OffsetY = oy };
        }

        throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported CRip mode {mode} (flags 0x{flags:X8}).");
    }

    private static DecodedImage DecodeCrip007(
        RugpRioArchiveFormat.RioByteReader r,
        int schema,
        ResourceLimits limits,
        CancellationToken ct)
    {
        _ = r.ReadI32(); // version
        int width = r.ReadU16();
        int height = r.ReadU16();
        int ox = r.ReadU16();
        int oy = r.ReadU16();
        int w = r.ReadU16();
        int h = r.ReadU16();
        int flags = r.ReadI32();
        byte[] info = r.ReadBytes(7).ToArray();
        Require(schema < 2, "CRip007 schema >= 2 with embedded CSbm reference is not supported standalone.");
        int size = r.ReadI32();
        _ = r.ReadI32();
        byte[] data = r.ReadBytes(size).ToArray();

        int outBytes = Pixels(width, height, limits);
        bool hasAlpha = ((flags & 0xFF) - 2) == 1;
        int q = info[0];
        Require(q is >= 0 and < 5, "Invalid CRip007 quantization table index.");
        int bBits = info[4], gBits = info[5], rBits = info[6];
        Require(bBits is >= 1 and <= 8 && gBits is >= 1 and <= 8 && rBits is >= 1 and <= 8);

        byte[] bgra = new byte[outBytes];
        var bits = new MsbBitReader(data);

        if (hasAlpha)
        {
            Require(ox + w <= width && oy + h <= height);
            DecodeCrip007Rgba(bits, bgra, width, ox, oy, w, h, q, bBits, gBits, rBits, ct);
        }
        else
        {
            DecodeCrip007Rgb(bits, bgra, width, height, q, info[3] != 0, bBits, gBits, rBits, ct);
        }

        byte[] rgba = new byte[outBytes];
        int ch = hasAlpha ? 4 : 3;
        for (int i = 0; i < outBytes; i += 4)
            Bgra(bgra.AsSpan(i, 4), rgba.AsSpan(i, 4), ch);

        return new DecodedImage(width, height, rgba) { OffsetX = ox, OffsetY = oy };
    }

    private static void DecodeCrip007Rgb(
        MsbBitReader input,
        byte[] output,
        int width,
        int height,
        int q,
        bool clampChannel,
        int bBits,
        int gBits,
        int rBits,
        CancellationToken ct)
    {
        int stride = width * 4;
        bool isBgr676 = bBits == 6 && gBits == 7 && rBits == 6;
        int bShift = 8 - bBits;
        int gShift = 16 - gBits;
        int rShift = 24 - rBits;
        int baseline = (0xFF >> bBits) | (((0xFF >> gBits) | (((0xFF >> rBits) | 0xFF00) << 8)) << 8);

        for (int y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            int rgb = 0, rgbPrev = 0;
            int dst = y * stride;
            int x = 0;
            while (x < width)
            {
                int count = GetGammaInt(input);
                Require(count <= width - x);
                x += count;
                do
                {
                    if (input.Bit() > 0)
                    {
                        Require(dst >= stride);
                        rgb = I32(output, dst - stride);
                        if (rgb != 0) rgb -= baseline;
                        rgbPrev = rgb;
                    }
                    else
                    {
                        int g = input.Bit() > 0 ? GetGammaSigned(input) : 0;
                        int bInc = 0;
                        if (input.Bit() > 0)
                        {
                            bool sign = input.Bit() > 0;
                            int v = GetGammaInt(input);
                            Require(v < 256);
                            bInc = TblQuantTransfer[q, v];
                            if (sign) bInc = -bInc;
                        }
                        int rInc = 0;
                        if (input.Bit() > 0)
                        {
                            bool sign = input.Bit() > 0;
                            int v = GetGammaInt(input);
                            Require(v < 256);
                            rInc = TblQuantTransfer[q, v];
                            if (sign) rInc = -rInc;
                        }
                        int gg = isBgr676 ? g >> 1 : g;
                        int b, red;
                        if (clampChannel)
                        {
                            int c1 = -((0xFF >> bShift) & (int)((uint)rgbPrev >> bShift));
                            if (gg >= c1) c1 = Math.Min((0xFF >> bShift) + c1, gg);
                            b = c1 + bInc;

                            c1 = -((0xFF0000 >> rShift) & (int)((uint)rgbPrev >> rShift));
                            if (gg >= c1) c1 = Math.Min((0xFF0000 >> rShift) + c1, gg);
                            red = c1 + rInc;
                        }
                        else
                        {
                            b = gg + bInc;
                            red = gg + rInc;
                        }
                        rgbPrev += (b << bShift) + (red << rShift) + (g << gShift);
                        rgb = rgbPrev;
                    }
                    if (rgb != 0) rgb += baseline;
                    BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(dst, 4), rgb);
                    dst += 4;
                    count--;
                } while (count > 0);

                if (x >= width) break;
                count = GetGammaInt(input);
                Require(count <= width - x);
                x += count;
                while (count-- > 0)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(dst, 4), rgb);
                    dst += 4;
                }
            }
        }
    }

    private static void DecodeCrip007Rgba(
        MsbBitReader input,
        byte[] output,
        int width,
        int ox,
        int oy,
        int w,
        int h,
        int q,
        int bBits,
        int gBits,
        int rBits,
        CancellationToken ct)
    {
        int stride = width * 4;
        int bShift = 8 - bBits;
        int gShift = 16 - gBits;
        int rShift = 24 - rBits;
        int dstPos = oy * stride + ox * 4;
        int baseline = (0xFF >> bBits) | (((0xFF >> gBits) | ((0xFF >> rBits) << 8)) << 8);
        int[] lineBuf = new int[w];

        for (int y = 0; y < h; y++)
        {
            ct.ThrowIfCancellationRequested();
            int alpha = 0, rgb = 0, repeatCount = 0, chunkSize = 0, x = 0;
            bool repeat = true;
            int dst = dstPos + y * stride;

            while (x < w)
            {
                if (chunkSize == 0)
                {
                    if (input.Bit() > 0) alpha += GetGammaSigned(input);
                    if (alpha is 0 or 31) chunkSize = GetGammaInt(input);
                }

                if (alpha != 0)
                {
                    if (alpha == 31) chunkSize--;
                    if (repeatCount == 0)
                    {
                        repeatCount = GetGammaInt(input);
                        repeat = !repeat;
                    }
                    repeatCount--;
                    if (!repeat)
                    {
                        if (input.Bit() > 0)
                        {
                            rgb = lineBuf[x];
                        }
                        else
                        {
                            int g = input.Bit() > 0 ? GetGammaSigned(input) : 0;
                            int bInc = 0;
                            if (input.Bit() > 0)
                            {
                                bool sign = input.Bit() > 0;
                                int v = GetGammaInt(input);
                                Require(v < 256);
                                bInc = TblQuantTransfer[q, v];
                                if (sign) bInc = -bInc;
                            }
                            int rInc = 0;
                            if (input.Bit() > 0)
                            {
                                bool sign = input.Bit() > 0;
                                int v = GetGammaInt(input);
                                Require(v < 256);
                                rInc = TblQuantTransfer[q, v];
                                if (sign) rInc = -rInc;
                            }
                            int c1 = -((0xFF >> bShift) & (int)((uint)rgb >> bShift));
                            if (g >= c1) c1 = Math.Min((0xFF >> bShift) + c1, g);
                            int b = c1 + bInc;

                            c1 = -((0xFF0000 >> rShift) & (int)((uint)rgb >> rShift));
                            if (g >= c1) c1 = Math.Min((0xFF0000 >> rShift) + c1, g);
                            int red = c1 + rInc;

                            rgb += (b << bShift) + (red << rShift) + (g << gShift);
                        }
                    }

                    uint pixel = unchecked((uint)(baseline + rgb));
                    pixel |= alpha == 31 ? 0xFF000000u : (uint)(alpha << 27);
                    BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(dst, 4), pixel);
                    dst += 4;
                    lineBuf[x++] = rgb;
                }
                else
                {
                    Require(chunkSize <= w - x);
                    dst += chunkSize * 4;
                    x += chunkSize;
                    chunkSize = 0;
                }
            }
        }
    }

    private static int GetGammaInt(MsbBitReader input)
    {
        int n = 1;
        while (input.Bit() > 0)
            n = checked((n << 1) | input.Bit());
        return n;
    }

    private static int GetGammaSigned(MsbBitReader input)
    {
        bool sign = input.Bit() > 0;
        int n = GetGammaInt(input);
        return sign ? -n : n;
    }

    private static int ReadLong(MsbBitReader input, int prev)
    {
        prev &= 0xFC;
        int p2 = prev >> 2;
        if (p2 == 0)
        {
            if (input.Bit() == 0) return prev;
            if (input.Bit() == 0) return input.Bits(6) << 2;
            if (input.Bit() == 0) return 4;
            if (input.Bit() == 0) return 8;
            return 12;
        }
        if (p2 == 1)
        {
            if (input.Bit() == 0) return input.Bit() << 2;
            if (input.Bit() == 0) return input.Bits(6) << 2;
            if (input.Bit() == 0) return 8;
            if (input.Bit() == 0) return 12;
            return 16;
        }
        if (p2 == 0x3F)
        {
            if (input.Bit() == 0) return 0xFC;
            if (input.Bit() == 0) return input.Bits(6) << 2;
            if (input.Bit() != 0) return 0xF4 + (-input.Bit() & 0xFC);
            return 0xF8;
        }
        if (input.Bit() == 0) return input.Bit() == 0 ? prev : input.Bits(6) << 2;
        if (input.Bit() == 0) return input.Bit() != 0 ? prev - 4 : prev + 4;
        if (input.Bit() == 0) return input.Bit() != 0 ? prev - 8 : prev + 8;
        return input.Bits(2) switch
        {
            0 => Math.Min(prev + 16, 0xFC),
            1 => Math.Max(prev - 16, 0),
            2 => Math.Min(prev + 24, 0xFC),
            _ => Math.Max(prev - 24, 0)
        };
    }

    private static int ReadShort(MsbBitReader input, int prev)
    {
        prev &= 0xFE;
        if (input.Bit() == 0) return input.Bit() == 0 ? prev : input.Bits(6) << 2;
        if (input.Bit() == 0) return input.Bit() == 0 ? prev + 2 : prev - 2;
        if (input.Bit() == 0) return input.Bit() == 0 ? prev + 4 : prev - 4;
        return input.Bits(2) switch
        {
            0 => Math.Min(prev + 8, 0xFE),
            1 => Math.Max(prev - 8, 0),
            2 => Math.Min(prev + 12, 0xFE),
            _ => Math.Max(prev - 12, 0)
        };
    }

    private static int ReadABits(MsbBitReader input, int prev)
    {
        prev &= 0xFC;
        if (input.Bit() == 0) return input.Bit() == 0 ? prev : input.Bits(6) << 2;
        if (input.Bit() == 0) return input.Bit() == 0 ? prev + 4 : prev - 4;
        if (input.Bit() == 0) return input.Bit() == 0 ? prev + 8 : prev - 8;
        return input.Bits(2) switch
        {
            0 => Math.Min(prev + 16, 0xFC),
            1 => Math.Max(prev - 16, 0),
            2 => Math.Min(prev + 24, 0xFC),
            _ => Math.Max(prev - 24, 0)
        };
    }

    private sealed class MsbBitReader(byte[] data)
    {
        private long _bit;
        public int Bit()
        {
            if (_bit >= data.LongLength * 8) throw new EndOfStreamException("Truncated CRip bitstream.");
            long b = _bit++;
            return (data[b >> 3] >> (7 - (int)(b & 7))) & 1;
        }
        public int Bits(int count)
        {
            int v = 0;
            for (int i = 0; i < count; i++) v = (v << 1) | Bit();
            return v;
        }
    }

    private static readonly byte[,] TblQuantTransfer =
    {
        {
            0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F,
            0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18, 0x19, 0x1A, 0x1B, 0x1C, 0x1D, 0x1E, 0x1F,
            0x20, 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x29, 0x2A, 0x2B, 0x2C, 0x2D, 0x2E, 0x2F,
            0x30, 0x31, 0x32, 0x33, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3A, 0x3B, 0x3C, 0x3D, 0x3E, 0x3F,
            0x40, 0x41, 0x42, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4A, 0x4B, 0x4C, 0x4D, 0x4E, 0x4F,
            0x50, 0x51, 0x52, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5A, 0x5B, 0x5C, 0x5D, 0x5E, 0x5F,
            0x60, 0x61, 0x62, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6A, 0x6B, 0x6C, 0x6D, 0x6E, 0x6F,
            0x70, 0x71, 0x72, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7A, 0x7B, 0x7C, 0x7D, 0x7E, 0x7F,
            0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F,
            0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18, 0x19, 0x1A, 0x1B, 0x1C, 0x1D, 0x1E, 0x1F,
            0x20, 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x29, 0x2A, 0x2B, 0x2C, 0x2D, 0x2E, 0x2F,
            0x30, 0x31, 0x32, 0x33, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3A, 0x3B, 0x3C, 0x3D, 0x3E, 0x3F,
            0x40, 0x41, 0x42, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4A, 0x4B, 0x4C, 0x4D, 0x4E, 0x4F,
            0x50, 0x51, 0x52, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5A, 0x5B, 0x5C, 0x5D, 0x5E, 0x5F,
            0x60, 0x61, 0x62, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6A, 0x6B, 0x6C, 0x6D, 0x6E, 0x6F,
            0x70, 0x71, 0x72, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7A, 0x7B, 0x7C, 0x7D, 0x7E, 0x7F
        },
        {
            0x00, 0x01, 0x02, 0x04, 0x06, 0x09, 0x0C, 0x0F, 0x13, 0x16, 0x19, 0x1C, 0x1F, 0x23, 0x27, 0x2B,
            0x30, 0x34, 0x38, 0x3C, 0x40, 0x44, 0x48, 0x4C, 0x50, 0x54, 0x58, 0x5C, 0x60, 0x64, 0x68, 0x6C,
            0x70, 0x71, 0x72, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7A, 0x7B, 0x7C, 0x7D, 0x7E, 0x7F,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x01, 0x02, 0x02, 0x03, 0x03, 0x04, 0x04, 0x04, 0x05, 0x05, 0x05, 0x06, 0x06, 0x06, 0x07,
            0x07, 0x07, 0x07, 0x08, 0x08, 0x08, 0x09, 0x09, 0x09, 0x0A, 0x0A, 0x0A, 0x0B, 0x0B, 0x0B, 0x0C,
            0x0C, 0x0C, 0x0C, 0x0D, 0x0D, 0x0D, 0x0D, 0x0E, 0x0E, 0x0E, 0x0E, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F,
            0x10, 0x10, 0x10, 0x10, 0x11, 0x11, 0x11, 0x11, 0x12, 0x12, 0x12, 0x12, 0x13, 0x13, 0x13, 0x13,
            0x14, 0x14, 0x14, 0x14, 0x15, 0x15, 0x15, 0x15, 0x16, 0x16, 0x16, 0x16, 0x17, 0x17, 0x17, 0x17,
            0x18, 0x18, 0x18, 0x18, 0x19, 0x19, 0x19, 0x19, 0x1A, 0x1A, 0x1A, 0x1A, 0x1B, 0x1B, 0x1B, 0x1B,
            0x1C, 0x1C, 0x1C, 0x1C, 0x1D, 0x1D, 0x1D, 0x1D, 0x1E, 0x1E, 0x1E, 0x1E, 0x1F, 0x1F, 0x1F, 0x1F,
            0x20, 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x29, 0x2A, 0x2B, 0x2C, 0x2D, 0x2E, 0x2F
        },
        {
            0x00, 0x01, 0x02, 0x04, 0x08, 0x0C, 0x10, 0x14, 0x18, 0x1B, 0x1E, 0x22, 0x26, 0x2A, 0x2E, 0x32,
            0x36, 0x3A, 0x3E, 0x42, 0x46, 0x4B, 0x50, 0x55, 0x5A, 0x5F, 0x64, 0x69, 0x6E, 0x73, 0x78, 0x7D,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x01, 0x02, 0x02, 0x03, 0x03, 0x03, 0x03, 0x04, 0x04, 0x04, 0x04, 0x05, 0x05, 0x05, 0x05,
            0x06, 0x06, 0x06, 0x06, 0x07, 0x07, 0x07, 0x07, 0x08, 0x08, 0x08, 0x09, 0x09, 0x09, 0x0A, 0x0A,
            0x0A, 0x0A, 0x0B, 0x0B, 0x0B, 0x0B, 0x0C, 0x0C, 0x0C, 0x0C, 0x0D, 0x0D, 0x0D, 0x0D, 0x0E, 0x0E,
            0x0E, 0x0E, 0x0F, 0x0F, 0x0F, 0x0F, 0x10, 0x10, 0x10, 0x10, 0x11, 0x11, 0x11, 0x11, 0x12, 0x12,
            0x12, 0x12, 0x13, 0x13, 0x13, 0x13, 0x14, 0x14, 0x14, 0x14, 0x14, 0x15, 0x15, 0x15, 0x15, 0x15,
            0x16, 0x16, 0x16, 0x16, 0x16, 0x17, 0x17, 0x17, 0x17, 0x17, 0x18, 0x18, 0x18, 0x18, 0x18, 0x19,
            0x19, 0x19, 0x19, 0x19, 0x1A, 0x1A, 0x1A, 0x1A, 0x1A, 0x1B, 0x1B, 0x1B, 0x1B, 0x1B, 0x1C, 0x1C,
            0x1C, 0x1C, 0x1C, 0x1D, 0x1D, 0x1D, 0x1D, 0x1D, 0x1E, 0x1E, 0x1E, 0x1E, 0x1E, 0x1F, 0x1F, 0x1F
        },
        {
            0x00, 0x01, 0x03, 0x07, 0x0C, 0x10, 0x15, 0x1A, 0x20, 0x25, 0x2A, 0x30, 0x36, 0x3C, 0x42, 0x48,
            0x50, 0x54, 0x58, 0x5C, 0x60, 0x64, 0x68, 0x6C, 0x70, 0x74, 0x78, 0x7B, 0x7C, 0x7D, 0x7E, 0x7F,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x01, 0x01, 0x02, 0x02, 0x02, 0x02, 0x03, 0x03, 0x03, 0x03, 0x03, 0x04, 0x04, 0x04, 0x04,
            0x05, 0x05, 0x05, 0x05, 0x05, 0x06, 0x06, 0x06, 0x06, 0x06, 0x07, 0x07, 0x07, 0x07, 0x07, 0x07,
            0x08, 0x08, 0x08, 0x08, 0x08, 0x09, 0x09, 0x09, 0x09, 0x09, 0x0A, 0x0A, 0x0A, 0x0A, 0x0A, 0x0A,
            0x0B, 0x0B, 0x0B, 0x0B, 0x0B, 0x0B, 0x0C, 0x0C, 0x0C, 0x0C, 0x0C, 0x0C, 0x0D, 0x0D, 0x0D, 0x0D,
            0x0D, 0x0D, 0x0E, 0x0E, 0x0E, 0x0E, 0x0E, 0x0E, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F,
            0x10, 0x10, 0x10, 0x10, 0x11, 0x11, 0x11, 0x11, 0x12, 0x12, 0x12, 0x12, 0x13, 0x13, 0x13, 0x13,
            0x14, 0x14, 0x14, 0x14, 0x15, 0x15, 0x15, 0x15, 0x16, 0x16, 0x16, 0x16, 0x17, 0x17, 0x17, 0x17,
            0x18, 0x18, 0x18, 0x18, 0x19, 0x19, 0x19, 0x19, 0x1A, 0x1A, 0x1A, 0x1B, 0x1C, 0x1D, 0x1E, 0x1F
        },
        {
            0x00, 0x01, 0x03, 0x07, 0x0D, 0x13, 0x1A, 0x21, 0x28, 0x2F, 0x36, 0x3E, 0x46, 0x4E, 0x56, 0x5E,
            0x68, 0x6A, 0x6C, 0x6E, 0x70, 0x72, 0x74, 0x76, 0x78, 0x79, 0x7A, 0x7B, 0x7C, 0x7D, 0x7E, 0x7F,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x01, 0x01, 0x02, 0x02, 0x02, 0x02, 0x03, 0x03, 0x03, 0x03, 0x03, 0x03, 0x04, 0x04, 0x04,
            0x04, 0x04, 0x04, 0x05, 0x05, 0x05, 0x05, 0x05, 0x05, 0x05, 0x06, 0x06, 0x06, 0x06, 0x06, 0x06,
            0x06, 0x07, 0x07, 0x07, 0x07, 0x07, 0x07, 0x07, 0x08, 0x08, 0x08, 0x08, 0x08, 0x08, 0x08, 0x09,
            0x09, 0x09, 0x09, 0x09, 0x09, 0x09, 0x0A, 0x0A, 0x0A, 0x0A, 0x0A, 0x0A, 0x0A, 0x0A, 0x0B, 0x0B,
            0x0B, 0x0B, 0x0B, 0x0B, 0x0B, 0x0B, 0x0C, 0x0C, 0x0C, 0x0C, 0x0C, 0x0C, 0x0C, 0x0C, 0x0D, 0x0D,
            0x0D, 0x0D, 0x0D, 0x0D, 0x0D, 0x0D, 0x0E, 0x0E, 0x0E, 0x0E, 0x0E, 0x0E, 0x0E, 0x0E, 0x0F, 0x0F,
            0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x10, 0x10, 0x11, 0x11, 0x12, 0x12, 0x13, 0x13,
            0x14, 0x14, 0x15, 0x15, 0x16, 0x16, 0x17, 0x17, 0x18, 0x19, 0x1A, 0x1B, 0x1C, 0x1D, 0x1E, 0x1F
        }
    };
}

/// <summary>Clean-room converter for rUGP RHA (CrelicHicompAudio) compressed audio into standard MP3.</summary>
public sealed class RugpRhaAudioDecoder()
    : ClassicFormat("audio.rugp.rha", "rUGP RHA Audio", "rUGP", ".rha"), IAudioDecoder
{
    private static readonly int[] Mp3Freqs = [44100, 48000, 32000, 22050, 24000, 16000, 11025, 12000, 8000];
    private static readonly short[,] BitRates =
    {
        { 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320 },
        { 0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160 }
    };

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
    {
        if (!Extension(name) || source.Length < 4 || limits.MaxProbeBytes < 4) return false;
        Span<byte> head = stackalloc byte[4];
        source.ReadExactlyAt(0, head);
        ushort schema = BinaryPrimitives.ReadUInt16BigEndian(head);
        if ((schema & 0x10F) == 4)
            return GetFrameLength(0xFFFB0000u | schema) > 0;
        if (schema == 0x010B)
        {
            ushort rhaHeader = BinaryPrimitives.ReadUInt16BigEndian(head[2..]);
            return GetFrameLength(RhaToMp3Header(rhaHeader)) > 0;
        }
        return false;
    }

    public ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            byte[] raw = Bytes(source, 0, source.Length, context.Limits.MaxMemoryCacheBytes, context.CancellationToken);
            Require(raw.Length >= 4, "Truncated RHA audio stream.");

            int pos = 0;
            ushort schema = BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(0, 2));
            if ((schema & 0x10F) == 4)
            {
                schema = 0;
            }
            else if (schema == 0x010B)
            {
                pos = 2;
            }
            else
            {
                throw new InvalidDataException($"Unsupported RHA schema 0x{schema:X4}.");
            }

            long maxMp3Bytes = Math.Min(context.Limits.MaxExtractionBytes, context.Limits.MaxMemoryCacheBytes);
            using var mp3 = new MemoryStream(Math.Min(raw.Length * 2, (int)Math.Min(maxMp3Bytes, 16 * 1024 * 1024)));
            Span<byte> hdrBytes = stackalloc byte[4];

            while (pos < raw.Length)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                Require(pos + 2 <= raw.Length, "Truncated RHA frame header at end of stream.");
                ushort rhaHeader = BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(pos, 2));
                pos += 2;

                uint header;
                int addLen = 0;
                byte addVal = 0;
                if (schema == 0)
                {
                    header = 0xFFFB0000u | rhaHeader;
                }
                else
                {
                    if ((rhaHeader & 0x1000) != 0)
                    {
                        Require(pos + 2 <= raw.Length, "Truncated RHA padding length.");
                        addLen = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(pos, 2));
                        pos += 2;
                        addVal = 0;
                    }
                    else if ((rhaHeader & 0x2000) != 0)
                    {
                        Require(pos + 2 <= raw.Length, "Truncated RHA padding length.");
                        addLen = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(pos, 2));
                        pos += 2;
                        addVal = 0xFF;
                    }
                    header = RhaToMp3Header(rhaHeader);
                }

                int frameLen = GetFrameLength(header);
                Require(frameLen > 0 && addLen <= frameLen, "Invalid RHA MP3 frame header.");
                int readLen = frameLen - addLen;
                Require(pos + readLen <= raw.Length, "Truncated RHA MP3 frame payload.");

                Size(mp3.Length + 4 + frameLen + 2, maxMp3Bytes);
                BinaryPrimitives.WriteUInt32BigEndian(hdrBytes, header);
                mp3.Write(hdrBytes);
                mp3.Write(raw, pos, readLen);
                pos += readLen;
                for (int i = 0; i < addLen; i++) mp3.WriteByte(addVal);

                if ((header & (1u << 16)) == 0)
                {
                    Require(pos + 2 <= raw.Length, "Truncated RHA MP3 CRC field.");
                    mp3.Write(raw, pos, 2);
                    pos += 2;
                }
            }

            Require(mp3.Length > 0, "RHA stream produced no valid MP3 frames.");
            return ValueTask.FromResult(Result<DecodedAudio>.Ok(new DecodedAudio(mp3.ToArray(), "mp3", SuggestedExtension: ".mp3")));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<DecodedAudio>(ex, virtualName));
        }
    }

    internal static uint RhaToMp3Header(uint header) =>
        ((header & 0xFu) << 4) | ((header & 0x7F0u) << 5) | ((header & 0x800u) << 8) | 0xFFF30004u;

    internal static int GetFrameLength(uint header)
    {
        int lsf, freq;
        if ((header & (1u << 20)) == 0)
        {
            lsf = 1;
            freq = (int)((header >> 10) & 3) + 6;
        }
        else
        {
            lsf = (int)(~(header >> 19) & 1u);
            freq = (int)((header >> 10) & 3) + lsf * 3;
        }

        if ((uint)freq >= (uint)Mp3Freqs.Length) return 0;
        int bitrateIndex = (int)((header >> 12) & 0xF);
        if (bitrateIndex is 0 or 0xF) return 0;
        int padding = (int)((header >> 9) & 1);
        int frameLen = BitRates[lsf, bitrateIndex] * 144000 / (Mp3Freqs[freq] << lsf) + padding - 4;
        return frameLen > 0 ? frameLen : 0;
    }
}
