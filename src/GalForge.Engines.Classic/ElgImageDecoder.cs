namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room MIT decoder for Lucifen Easy Game System ELG images (types 0/1/2, 8/24/32 bpp).
/// Outputs straight-alpha RGBA8888 pixels with signed sprite offsets preserved.
/// </summary>
public sealed class ElgImageDecoder()
    : ClassicImage("image.lucifen.elg", "Lucifen ELG Image", "Lucifen", ".elg")
{
    private readonly record struct ElgHeader(int Type, int Bpp, int Width, int Height, int OffsetX, int OffsetY, int HeaderSize);

    private ref struct ByteReader(byte[] data)
    {
        private readonly byte[] _data = data;
        private int _pos;

        public readonly int Remaining => _data.Length - _pos;

        public byte ReadUInt8()
        {
            Require(_pos < _data.Length, "Unexpected EOF in ELG image stream.");
            return _data[_pos++];
        }

        public int ReadInt32LE()
        {
            Require(_data.Length - _pos >= 4, "Unexpected EOF in ELG metadata block.");
            int value = BinaryPrimitives.ReadInt32LittleEndian(_data.AsSpan(_pos, 4));
            _pos += 4;
            return value;
        }

        public void Skip(int count)
        {
            Require(count >= 0 && count <= _data.Length - _pos, "ELG skip range outside stream.");
            _pos += count;
        }
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
        => Extension(name) && TryReadHeader(source, out _);

    private static bool TryReadHeader(IBinarySource s, out ElgHeader header)
    {
        header = default;
        if (s.Length < 8 || !Magic(s, "ELG"u8)) return false;

        int type = s.ReadUInt8(3);
        int bpp, w, h, x = 0, y = 0, headerSize;
        if (type == 2)
        {
            if (s.Length < 13) return false;
            bpp = s.ReadUInt8(4);
            w = s.ReadUInt16LE(5);
            h = s.ReadUInt16LE(7);
            x = s.ReadInt16LE(9);
            y = s.ReadInt16LE(11);
            headerSize = 13;
        }
        else if (type == 1)
        {
            if (s.Length < 13) return false;
            bpp = s.ReadUInt8(4);
            x = s.ReadInt16LE(5);
            y = s.ReadInt16LE(7);
            w = s.ReadUInt16LE(9);
            h = s.ReadUInt16LE(11);
            headerSize = 13;
        }
        else if (type is 8 or 24 or 32)
        {
            bpp = type;
            type = 0;
            w = s.ReadUInt16LE(4);
            h = s.ReadUInt16LE(6);
            headerSize = 8;
        }
        else
        {
            return false;
        }

        if (bpp is not (8 or 24 or 32) || w <= 0 || h <= 0) return false;
        header = new ElgHeader(type, bpp, w, h, x, y, headerSize);
        return true;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadHeader(s, out var h), "Invalid ELG image header.");
        int rgbaSize = Pixels(h.Width, h.Height, c.Limits);
        byte[] encoded = Bytes(s, h.HeaderSize, s.Length - h.HeaderSize, c.Limits.MaxMemoryCacheBytes);
        var reader = new ByteReader(encoded);

        if (h.Type == 2)
        {
            while (reader.ReadUInt8() != 0)
            {
                int blockSize = reader.ReadInt32LE();
                Require(blockSize >= 4 && blockSize - 4 <= reader.Remaining, "Invalid ELG type-2 metadata block.");
                reader.Skip(blockSize - 4);
            }
        }

        byte[] rgba;
        if (h.Bpp == 8)
        {
            var palette = new byte[1024];
            UnpackPlane(ref reader, palette, startOffset: 0, stride: 1, c.CancellationToken);

            var indices = new byte[checked(h.Width * h.Height)];
            UnpackPlane(ref reader, indices, startOffset: 0, stride: 1, c.CancellationToken);

            rgba = new byte[rgbaSize];
            for (int i = 0; i < indices.Length; i++)
            {
                Bgra(palette.AsSpan(indices[i] * 4, 4), rgba.AsSpan(i * 4, 4), 3);
            }
        }
        else if (h.Bpp == 24)
        {
            var bgr = new byte[checked(h.Width * h.Height * 3)];
            UnpackTrueColor(ref reader, bgr, h.Width, step: 3, c.CancellationToken);

            rgba = new byte[rgbaSize];
            int pixelCount = h.Width * h.Height;
            for (int i = 0; i < pixelCount; i++)
            {
                Bgra(bgr.AsSpan(i * 3, 3), rgba.AsSpan(i * 4, 4), 3);
            }
        }
        else
        {
            rgba = new byte[rgbaSize];
            UnpackTrueColor(ref reader, rgba, h.Width, step: 4, c.CancellationToken);
            UnpackPlane(ref reader, rgba, startOffset: 3, stride: 4, c.CancellationToken);

            // Convert unpacked BGRA to straight-alpha RGBA8888.
            for (int i = 0; i < rgba.Length; i += 4)
            {
                (rgba[i], rgba[i + 2]) = (rgba[i + 2], rgba[i]);
            }
        }

        var image = new DecodedImage(h.Width, h.Height, rgba)
        {
            OffsetX = h.OffsetX,
            OffsetY = h.OffsetY
        };
        return ValueTask.FromResult(new DecodedImageSet([image]));
    }

    private static void UnpackPlane(ref ByteReader r, byte[] output, int startOffset, int stride, CancellationToken ct)
    {
        int dst = startOffset;
        int iter = 0;
        while (true)
        {
            if ((++iter & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
            byte flags = r.ReadUInt8();
            if (flags == 0xFF || dst >= output.Length) break;

            int count, pos;
            if ((flags & 0xC0) == 0)
            {
                count = (flags & 0x20) != 0 ? (((flags & 0x1F) << 8) + r.ReadUInt8() + 33) : ((flags & 0x1F) + 1);
                Require(count > 0 && (long)(count - 1) * stride < output.Length - dst, "ELG literal run overflow.");
                for (int i = 0; i < count; i++)
                {
                    output[dst] = r.ReadUInt8();
                    dst += stride;
                }
            }
            else if ((flags & 0xC0) == 0x40)
            {
                count = (flags & 0x20) != 0 ? (((flags & 0x1F) << 8) + r.ReadUInt8() + 35) : ((flags & 0x1F) + 3);
                byte value = r.ReadUInt8();
                Require(count > 0 && (long)(count - 1) * stride < output.Length - dst, "ELG fill run overflow.");
                for (int i = 0; i < count; i++)
                {
                    output[dst] = value;
                    dst += stride;
                }
            }
            else
            {
                if ((flags & 0xC0) == 0x80)
                {
                    if ((flags & 0x30) == 0)
                    {
                        count = (flags & 0x0F) + 2;
                        pos = r.ReadUInt8() + 2;
                    }
                    else if ((flags & 0x30) == 0x10)
                    {
                        pos = ((flags & 0x0F) << 8) + r.ReadUInt8() + 3;
                        count = r.ReadUInt8() + 4;
                    }
                    else if ((flags & 0x30) == 0x20)
                    {
                        pos = ((flags & 0x0F) << 8) + r.ReadUInt8() + 3;
                        count = 3;
                    }
                    else
                    {
                        pos = ((flags & 0x0F) << 8) + r.ReadUInt8() + 3;
                        count = 4;
                    }
                }
                else if ((flags & 0x20) != 0)
                {
                    pos = (flags & 0x1F) + 2;
                    count = 2;
                }
                else
                {
                    pos = (flags & 0x1F) + 1;
                    count = 1;
                }

                long src = dst - (long)stride * pos;
                Require(src >= startOffset && count > 0 && (long)(count - 1) * stride < output.Length - dst,
                    "ELG back-reference out of range.");
                int srcPos = (int)src;
                for (int i = 0; i < count; i++)
                {
                    output[dst] = output[srcPos];
                    srcPos += stride;
                    dst += stride;
                }
            }
        }
    }

    private static void UnpackTrueColor(ref ByteReader r, byte[] output, int width, int step, CancellationToken ct)
    {
        int dst = 0;
        int iter = 0;
        while (true)
        {
            if ((++iter & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
            byte flags = r.ReadUInt8();
            if (flags == 0xFF || dst >= output.Length) break;

            if ((flags & 0xC0) == 0)
            {
                int count = (flags & 0x20) != 0 ? (((flags & 0x1F) << 8) + r.ReadUInt8() + 33) : ((flags & 0x1F) + 1);
                Require(count > 0 && (long)count * step <= output.Length - dst, "ELG true-color literal overflow.");
                for (int i = 0; i < count; i++)
                {
                    output[dst++] = r.ReadUInt8();
                    output[dst++] = r.ReadUInt8();
                    output[dst++] = r.ReadUInt8();
                    if (step == 4) output[dst++] = 0xFF;
                }
            }
            else if ((flags & 0xC0) == 0x40)
            {
                int count = (flags & 0x20) != 0 ? (((flags & 0x1F) << 8) + r.ReadUInt8() + 34) : ((flags & 0x1F) + 2);
                Require(count > 0 && (long)count * step <= output.Length - dst, "ELG true-color fill overflow.");
                byte b = r.ReadUInt8();
                byte g = r.ReadUInt8();
                byte red = r.ReadUInt8();
                for (int i = 0; i < count; i++)
                {
                    output[dst++] = b;
                    output[dst++] = g;
                    output[dst++] = red;
                    if (step == 4) output[dst++] = 0xFF;
                }
            }
            else if ((flags & 0xC0) == 0x80)
            {
                int count, pos;
                if ((flags & 0x30) == 0)
                {
                    count = (flags & 0x0F) + 1;
                    pos = r.ReadUInt8() + 2;
                }
                else if ((flags & 0x30) == 0x10)
                {
                    pos = ((flags & 0x0F) << 8) + r.ReadUInt8() + 2;
                    count = r.ReadUInt8() + 1;
                }
                else if ((flags & 0x30) == 0x20)
                {
                    byte tmp = r.ReadUInt8();
                    pos = ((((flags & 0x0F) << 8) + tmp) << 8) + r.ReadUInt8() + 4098;
                    count = r.ReadUInt8() + 1;
                }
                else
                {
                    pos = (flags & 8) != 0 ? (((flags & 7) << 8) + r.ReadUInt8() + 10) : ((flags & 7) + 2);
                    count = 1;
                }

                long byteCount = (long)count * step;
                long src = dst - (long)step * pos;
                Require(src >= 0 && byteCount > 0 && byteCount <= output.Length - dst,
                    "ELG true-color back-reference out of range.");
                int srcPos = (int)src;
                for (int i = 0; i < byteCount; i++)
                {
                    output[dst++] = output[srcPos++];
                }
            }
            else
            {
                long src;
                if ((flags & 0x30) == 0 && (flags & 0x0C) == 0x0C)
                {
                    int pos = ((flags & 3) << 8) + r.ReadUInt8() + 2058;
                    src = dst - (long)step * pos;
                }
                else
                {
                    int y, x;
                    if ((flags & 0x30) == 0)
                    {
                        y = ((flags & 3) << 8) + r.ReadUInt8() + 16;
                        x = (flags & 0x0C) switch
                        {
                            0x04 => -1,
                            0x08 => 1,
                            _ => 0
                        };
                    }
                    else
                    {
                        y = (flags & 0x0F) + 1;
                        x = (flags & 0x30) switch
                        {
                            0x20 => -1,
                            0x30 => 1,
                            _ => 0
                        };
                    }

                    src = dst + ((long)x - (long)width * y) * step;
                }

                Require(src >= 0 && src <= dst - step && step <= output.Length - dst,
                    "ELG 2D back-reference out of range.");
                int srcPos = (int)src;
                for (int i = 0; i < step; i++)
                {
                    output[dst++] = output[srcPos++];
                }
            }
        }
    }
}
