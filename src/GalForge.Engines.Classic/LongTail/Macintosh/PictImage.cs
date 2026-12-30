// Format references (MIT): GARbro-Mod ArcFormats/Macintosh/ImagePICT.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class MacintoshPictImage()
    : ClassicImage("image.macintosh.pict", "Macintosh QuickDraw PICT", "Macintosh", ".pict", ".pct", ".pic")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 20 || l.MaxProbeBytes < 20) return false;
        return TryReadHeader(name, s, l, out _, out _, out _, out _, out _);
    }

    private static bool HasDisallowedStandardMagic(IBinarySource s, ResourceLimits l)
    {
        int len = (int)Math.Min(16, Math.Min(s.Length, l.MaxProbeBytes));
        Span<byte> buf = stackalloc byte[len];
        s.ReadExactlyAt(0, buf);
        return Wave6Batch5Helper.StartsWithStandardMagic(buf);
    }

    private static bool TryReadHeader(
        string name,
        IBinarySource s,
        ResourceLimits l,
        out int width,
        out int height,
        out int version,
        out int dataOffset,
        out (int X, int Y) origin)
    {
        width = height = version = dataOffset = 0;
        origin = (0, 0);

        int headerPos;
        if (Magic(s, "PICT"u8))
        {
            headerPos = 4;
        }
        else
        {
            string ext = Path.GetExtension(name);
            if (!ext.Equals(".pict", StringComparison.OrdinalIgnoreCase) &&
                !ext.Equals(".pct", StringComparison.OrdinalIgnoreCase) &&
                !ext.Equals(".pic", StringComparison.OrdinalIgnoreCase))
                return false;
            // A 512-byte QuickDraw PICT file header is legitimately all zeros; only reject standard non-PICT magics.
            if (HasDisallowedStandardMagic(s, l)) return false;
            headerPos = 0x200;
        }

        if (headerPos + 14 > s.Length || headerPos + 14 > l.MaxProbeBytes) return false;
        byte[] hdr = s.ReadBytesAt(headerPos, 14);
        short top = BinaryPrimitives.ReadInt16BigEndian(hdr.AsSpan(2, 2));
        short left = BinaryPrimitives.ReadInt16BigEndian(hdr.AsSpan(4, 2));
        short bottom = BinaryPrimitives.ReadInt16BigEndian(hdr.AsSpan(6, 2));
        short right = BinaryPrimitives.ReadInt16BigEndian(hdr.AsSpan(8, 2));
        width = right - left;
        height = bottom - top;
        origin = (left, top);
        if (width <= 0 || height <= 0 || width > l.MaxImageDimension || height > l.MaxImageDimension)
            return false;
        if ((long)width * height * 4 > l.MaxDecodedImageBytes) return false;

        if (BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(10, 2)) == 0x0011 &&
            BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(12, 2)) == 0x02FF)
        {
            version = 2;
            dataOffset = headerPos + 14;
            return true;
        }
        if (hdr[10] == 0x11 && hdr[11] == 0x01)
        {
            version = 1;
            dataOffset = headerPos + 12;
            return true;
        }
        return false;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadHeader(name, s, c.Limits, out int w, out int h, out int version, out int dataOffset, out var origin),
            "Invalid QuickDraw PICT header.");
        byte[] data = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var reader = new PictReader(data, dataOffset, version, w, h, c.Limits, c.CancellationToken);
        var (outW, outH, rgba, ox, oy) = reader.Unpack(origin.X, origin.Y);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(outW, outH, rgba) { OffsetX = ox, OffsetY = oy }]));
    }

    private sealed class PictReader(
        byte[] input,
        int startPos,
        int version,
        int initialW,
        int initialH,
        ResourceLimits limits,
        CancellationToken ct)
    {
        private int _pos = startPos;
        private int _width = initialW;
        private int _height = initialH;
        private int _ox;
        private int _oy;
        private int _bpp = 8;
        private int _compCount = 1;
        private bool _hasAlpha;
        private byte[]? _paletteRgb;
        private byte[]? _pixels;
        private int _packedRowBytes;

        private ushort ReadU16BE()
        {
            Bounds(_pos, 2, input.Length);
            ushort v = BinaryPrimitives.ReadUInt16BigEndian(input.AsSpan(_pos, 2));
            _pos += 2;
            return v;
        }

        private short ReadI16BE() => unchecked((short)ReadU16BE());

        private int ReadI32BE()
        {
            Bounds(_pos, 4, input.Length);
            int v = BinaryPrimitives.ReadInt32BigEndian(input.AsSpan(_pos, 4));
            _pos += 4;
            return v;
        }

        private byte ReadU8()
        {
            Require(_pos < input.Length, "Truncated PICT stream.");
            return input[_pos++];
        }

        private void Skip(int count)
        {
            Require(count >= 0, "Invalid PICT skip.");
            Bounds(_pos, count, input.Length);
            _pos += count;
        }

        public (int W, int H, byte[] Rgba, int Ox, int Oy) Unpack(int ox, int oy)
        {
            _ox = ox;
            _oy = oy;

            while (_pos < input.Length)
            {
                ct.ThrowIfCancellationRequested();
                if (version == 2 && (_pos & 1) != 0) Skip(1);
                if (_pos >= input.Length) break;

                int code = version == 2 ? ReadU16BE() : ReadU8();
                if (code is 0x00FF or 0xFFFF) break;

                switch (code)
                {
                    case 0x0000:
                        continue;
                    case 0x0001:
                    {
                        int length = ReadU16BE();
                        Require(length >= 2, "Invalid PICT Clip region length.");
                        Skip(length - 2);
                        break;
                    }
                    case 0x001E:
                        break;
                    case 0x0090:
                    case 0x0091:
                    case 0x0098:
                    case 0x0099:
                    case 0x009A:
                    case 0x009B:
                        DecodeBitsOpcode(code);
                        break;
                    case 0x00A1:
                        Skip(2);
                        Skip(ReadU16BE());
                        break;
                    case 0x0C00 when version == 2:
                        Skip(0x18);
                        break;
                    default:
                        throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported PICT opcode 0x{code:X4}.");
                }
            }

            Require(_pixels is not null, "PICT stream contains no bitmap data.");
            byte[] rgba = ConvertToRgba();
            return (_width, _height, rgba, _ox, _oy);
        }

        private void DecodeBitsOpcode(int code)
        {
            bool direct = code is 0x009A or 0x009B;
            int rowBytes = 0;
            if (!direct) rowBytes = ReadU16BE();
            else Skip(6);

            bool hasPixmap = direct || (rowBytes & 0x8000) != 0;
            _oy = ReadI16BE();
            _ox = ReadI16BE();
            _height = ReadI16BE() - _oy;
            _width = ReadI16BE() - _ox;
            Pixels(_width, _height, limits);

            int packType = 0;
            if (hasPixmap)
            {
                _ = ReadI16BE(); // version
                packType = ReadI16BE();
                _ = ReadI32BE(); // packSize
                Skip(8); // horizRes + vertRes
                _ = ReadI16BE(); // pixelType
                _bpp = ReadI16BE();
                _compCount = ReadI16BE();
                int compSize = ReadI16BE();
                Skip(12); // planeBytes + pmTable + pmReserved
                Require(_bpp is 1 or 8 or 16 or 24 or 32 && _compCount is >= 1 and <= 4 && compSize > 0,
                    "Invalid PICT PixMap header.");
                _hasAlpha = _bpp == 32 && _compCount == 4;
            }
            else
            {
                _bpp = 1;
                _compCount = 1;
                _hasAlpha = false;
            }

            if (!direct)
            {
                if ((rowBytes & 0x8000) != 0)
                {
                    Skip(4); // ctSeed
                    int flags = ReadU16BE();
                    int colors = ReadU16BE() + 1;
                    Require(colors is > 0 and <= 256, "Invalid PICT color table count.");
                    byte[] pal = new byte[256 * 3];
                    for (int i = 0; i < colors; i++)
                    {
                        int idx = ReadU16BE() % colors;
                        if ((flags & 0x8000) != 0) idx = i;
                        pal[idx * 3] = (byte)(ReadU16BE() / 0x101);
                        pal[idx * 3 + 1] = (byte)(ReadU16BE() / 0x101);
                        pal[idx * 3 + 2] = (byte)(ReadU16BE() / 0x101);
                    }
                    _paletteRgb = pal;
                }
                else
                {
                    _paletteRgb = [0xFF, 0xFF, 0xFF, 0x00, 0x00, 0x00];
                }
            }

            Skip(18); // srcRect(8) + dstRect(8) + transferMode(2)
            if (code is 0x0091 or 0x0099 or 0x009B)
            {
                int rgnLen = ReadU16BE();
                if (rgnLen > 2) Skip(rgnLen - 2);
            }

            int stride = rowBytes & 0x7FFF;
            int logicalRowBytes = _bpp switch
            {
                1 => (_width + 7) / 8,
                8 => _width,
                16 => checked(_width * 2),
                24 => checked(_width * 3),
                32 => checked(_width * (_hasAlpha ? 4 : 3)),
                _ => throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported PICT depth {_bpp}.")
            };
            if (stride == 0) stride = logicalRowBytes;
            _packedRowBytes = stride;

            int bytesPerUnit = _bpp == 16 ? 2 : 1;
            int bufRowBytes = Math.Max(stride, logicalRowBytes);
            int total = Size(checked((long)bufRowBytes * _height), limits.MaxMemoryCacheBytes);
            _pixels = new byte[total];
            _packedRowBytes = bufRowBytes;

            bool compressed = code is 0x0098 or 0x0099 or 0x009A or 0x009B &&
                              packType != 1 &&
                              stride >= 8;

            if (!compressed)
            {
                for (int y = 0; y < _height; y++)
                {
                    if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
                    int readBytes = Math.Min(stride, bufRowBytes);
                    Bounds(_pos, stride, input.Length);
                    Buffer.BlockCopy(input, _pos, _pixels, y * bufRowBytes, readBytes);
                    _pos += stride;
                }
                return;
            }

            byte[] scan = new byte[Size(checked((long)bufRowBytes * 2 + 256), limits.MaxMemoryCacheBytes)];
            for (int y = 0; y < _height; y++)
            {
                if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
                int lineLen = stride > 250 ? ReadU16BE() : ReadU8();
                Require(lineLen > 0 && lineLen <= scan.Length, "Invalid PICT PackBits scanline length.");
                Bounds(_pos, lineLen, input.Length);
                Buffer.BlockCopy(input, _pos, scan, 0, lineLen);
                _pos += lineLen;

                int dst = y * bufRowBytes;
                int rowEnd = dst + bufRowBytes;
                int j = 0;
                while (j < lineLen && dst < rowEnd)
                {
                    byte ctl = scan[j++];
                    if ((ctl & 0x80) == 0)
                    {
                        int count = (ctl + 1) * bytesPerUnit;
                        Bounds(j, count, lineLen);
                        int copy = Math.Min(count, rowEnd - dst);
                        Buffer.BlockCopy(scan, j, _pixels, dst, copy);
                        dst += copy;
                        j += count;
                    }
                    else if (ctl != 0x80)
                    {
                        int run = (ctl ^ 0xFF) + 2;
                        Bounds(j, bytesPerUnit, lineLen);
                        for (int k = 0; k < run && dst + bytesPerUnit <= rowEnd; k++)
                        {
                            Buffer.BlockCopy(scan, j, _pixels, dst, bytesPerUnit);
                            dst += bytesPerUnit;
                        }
                        j += bytesPerUnit;
                    }
                }
            }
        }

        private byte[] ConvertToRgba()
        {
            byte[] src = _pixels!;
            int rowStride = _packedRowBytes;
            byte[] rgba = new byte[Pixels(_width, _height, limits)];

            for (int y = 0; y < _height; y++)
            {
                if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
                int sr = y * rowStride;
                int dr = y * _width * 4;

                switch (_bpp)
                {
                    case 1:
                        for (int x = 0; x < _width; x++)
                        {
                            int idx = (src[sr + (x >> 3)] >> (7 - (x & 7))) & 1;
                            int p = idx * 3;
                            rgba[dr++] = _paletteRgb is not null ? _paletteRgb[p] : (byte)(idx == 0 ? 255 : 0);
                            rgba[dr++] = _paletteRgb is not null ? _paletteRgb[p + 1] : (byte)(idx == 0 ? 255 : 0);
                            rgba[dr++] = _paletteRgb is not null ? _paletteRgb[p + 2] : (byte)(idx == 0 ? 255 : 0);
                            rgba[dr++] = 255;
                        }
                        break;
                    case 8:
                        for (int x = 0; x < _width; x++)
                        {
                            byte idx = src[sr + x];
                            if (_paletteRgb is not null)
                            {
                                int p = idx * 3;
                                rgba[dr++] = _paletteRgb[p];
                                rgba[dr++] = _paletteRgb[p + 1];
                                rgba[dr++] = _paletteRgb[p + 2];
                            }
                            else
                            {
                                rgba[dr++] = idx;
                                rgba[dr++] = idx;
                                rgba[dr++] = idx;
                            }
                            rgba[dr++] = 255;
                        }
                        break;
                    case 16:
                        for (int x = 0; x < _width; x++)
                        {
                            ushort v = BinaryPrimitives.ReadUInt16BigEndian(src.AsSpan(sr + x * 2, 2));
                            rgba[dr++] = (byte)(((v >> 10) & 0x1F) * 255 / 31);
                            rgba[dr++] = (byte)(((v >> 5) & 0x1F) * 255 / 31);
                            rgba[dr++] = (byte)((v & 0x1F) * 255 / 31);
                            rgba[dr++] = 255;
                        }
                        break;
                    case 24:
                    case 32:
                        if (_compCount == 4 && _hasAlpha)
                        {
                            for (int x = 0; x < _width; x++)
                            {
                                rgba[dr++] = src[sr + _width + x];
                                rgba[dr++] = src[sr + _width * 2 + x];
                                rgba[dr++] = src[sr + _width * 3 + x];
                                rgba[dr++] = src[sr + x];
                            }
                        }
                        else
                        {
                            for (int x = 0; x < _width; x++)
                            {
                                rgba[dr++] = src[sr + x];
                                rgba[dr++] = src[sr + _width + x];
                                rgba[dr++] = src[sr + _width * 2 + x];
                                rgba[dr++] = 255;
                            }
                        }
                        break;
                }
            }
            return rgba;
        }
    }
}
