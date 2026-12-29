// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
using System.Globalization;
using System.IO.Compression;

namespace GalForge.Engines.Classic;

internal static class Wave7Batch4Helper
{
    internal sealed record PeSection(string Name, long RawOffset, long RawSize);

    internal static bool IsCleanName(string name) =>
        !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl) && !name.Contains('\0');

    internal static string ReadCString(ReadOnlySpan<byte> raw)
    {
        int end = raw.IndexOf((byte)0);
        if (end >= 0) raw = raw[..end];
        return raw.IsEmpty ? string.Empty : NameLenient(raw);
    }

    internal static string ReadUtf16CString(ReadOnlySpan<byte> raw)
    {
        int len = 0;
        for (; len + 1 < raw.Length; len += 2)
        {
            if (raw[len] == 0 && raw[len + 1] == 0)
                break;
        }
        return len == 0 ? string.Empty : Wide.GetString(raw[..len]);
    }

    internal static bool TryReadPeInfo(IBinarySource s, out long overlayOffset, out List<PeSection> sections)
    {
        overlayOffset = 0;
        sections = [];
        if (s.Length < 0x40 || s.ReadUInt16LE(0) != 0x5A4D)
            return false;
        uint peOff = s.ReadUInt32LE(0x3C);
        if (peOff < 0x40 || peOff + 24L > s.Length)
            return false;
        if (s.ReadUInt32LE(peOff) != 0x00004550u) // "PE\0\0"
            return false;

        int numSections = s.ReadUInt16LE(peOff + 6);
        int optSize = s.ReadUInt16LE(peOff + 20);
        if (numSections <= 0 || numSections > 96 || optSize < 0x40)
            return false;

        long secTable = peOff + 24L + optSize;
        if (secTable + numSections * 40L > s.Length)
            return false;

        long optHeadersSize = peOff + 24L + 0x3C <= s.Length ? s.ReadUInt32LE(peOff + 24L + 0x3C) : secTable;
        long maxEnd = Math.Max(optHeadersSize, secTable + numSections * 40L);
        byte[] buf = Bytes(s, secTable, numSections * 40L, 4096);
        for (int i = 0; i < numSections; i++)
        {
            int p = i * 40;
            string name = ReadCString(buf.AsSpan(p, 8));
            uint rawSize = U32(buf, p + 16);
            uint rawPtr = U32(buf, p + 20);
            if (rawSize > 0 && rawPtr > 0)
            {
                long end = (long)rawPtr + rawSize;
                if (end <= s.Length)
                {
                    sections.Add(new PeSection(name, rawPtr, rawSize));
                    if (end > maxEnd) maxEnd = end;
                }
            }
        }
        overlayOffset = maxEnd;
        return maxEnd <= s.Length;
    }

    internal static byte[] UnpackLzssBounded(
        ReadOnlySpan<byte> input,
        long maxBytes,
        CancellationToken ct,
        byte frameFill = 0,
        int initPos = 0xFEE)
    {
        byte[] frame = new byte[4096];
        if (frameFill != 0) Array.Fill(frame, frameFill);
        using var output = new MemoryStream();
        int src = 0, framePos = initPos & 0xFFF;
        long written = 0;
        while (src < input.Length)
        {
            if ((written & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int ctl = input[src++];
            for (int bit = 1; bit != 0x100 && src < input.Length; bit <<= 1)
            {
                if ((ctl & bit) != 0)
                {
                    byte b = input[src++];
                    frame[framePos] = b;
                    framePos = (framePos + 1) & 0xFFF;
                    if (++written > maxBytes || written > Array.MaxLength)
                        throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "LZSS output exceeds limit.");
                    output.WriteByte(b);
                }
                else
                {
                    if (src + 2 > input.Length) return output.ToArray();
                    int lo = input[src++], hi = input[src++];
                    int off = ((hi & 0xF0) << 4) | lo;
                    int count = (hi & 0x0F) + 3;
                    for (int k = 0; k < count; k++)
                    {
                        byte b = frame[off];
                        off = (off + 1) & 0xFFF;
                        frame[framePos] = b;
                        framePos = (framePos + 1) & 0xFFF;
                        if (++written > maxBytes || written > Array.MaxLength)
                            throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "LZSS output exceeds limit.");
                        output.WriteByte(b);
                    }
                }
            }
        }
        return output.ToArray();
    }

    internal static int UnpackLzssInto(ReadOnlySpan<byte> input, byte[] output, CancellationToken ct)
    {
        byte[] frame = new byte[4096];
        int framePos = 0xFEE;
        int src = 0, dst = 0;
        while (src < input.Length && dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int ctl = input[src++];
            for (int bit = 1; bit != 0x100 && src < input.Length && dst < output.Length; bit <<= 1)
            {
                if ((ctl & bit) != 0)
                {
                    byte b = input[src++];
                    frame[framePos] = b;
                    framePos = (framePos + 1) & 0xFFF;
                    output[dst++] = b;
                }
                else
                {
                    if (src + 2 > input.Length) return dst;
                    int lo = input[src++], hi = input[src++];
                    int off = ((hi & 0xF0) << 4) | lo;
                    int count = Math.Min(3 + (hi & 0xF), output.Length - dst);
                    for (int k = 0; k < count; k++)
                    {
                        byte b = frame[off];
                        off = (off + 1) & 0xFFF;
                        frame[framePos] = b;
                        framePos = (framePos + 1) & 0xFFF;
                        output[dst++] = b;
                    }
                }
            }
        }
        return dst;
    }

    internal static byte[] UnpackZlibBounded(ReadOnlySpan<byte> packed, long maxBytes, CancellationToken ct)
    {
        using var input = new MemoryStream(packed.ToArray(), writable: false);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        byte[] buf = new byte[16384];
        long total = 0;
        int read;
        while ((read = zlib.Read(buf, 0, buf.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            total += read;
            if (total > maxBytes || total > Array.MaxLength)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Zlib output exceeds limit.");
            output.Write(buf, 0, read);
        }
        return output.ToArray();
    }

    internal static void CherryDecrypt(byte[] data, int index, int length)
    {
        int end = index + length;
        for (int i = index; i + 1 < end; i += 2)
        {
            byte lo = (byte)(data[i] ^ 0x33);
            byte hi = (byte)(data[i + 1] ^ 0xCC);
            data[i] = hi;
            data[i + 1] = lo;
        }
    }

    internal static void CherryDecryptGsWinScript(byte[] data)
    {
        if (data.Length < 0x68 || !data.AsSpan(0, 13).SequenceEqual("GsWIN SC File"u8))
            return;
        long textOffset = 0x68L + U32(data, 0x5C);
        uint textSize = U32(data, 0x60);
        if (textSize == 0 || textOffset + textSize > data.Length)
            return;
        for (uint i = 0; i < textSize; i++)
            data[textOffset + i] ^= (byte)i;
    }

    internal static byte[] PixelsToRgba(
        ReadOnlySpan<byte> raw,
        int width,
        int height,
        int bpp,
        int stride,
        bool hasAlpha,
        bool flipped,
        ReadOnlySpan<byte> paletteBgrx = default)
    {
        byte[] rgba = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
        {
            int srcRow = (flipped ? height - 1 - y : y) * stride;
            int dstRow = y * width * 4;
            switch (bpp)
            {
                case 8:
                    for (int x = 0; x < width; x++)
                    {
                        int p = raw[srcRow + x] * 4;
                        int dp = dstRow + x * 4;
                        rgba[dp] = paletteBgrx[p + 2];
                        rgba[dp + 1] = paletteBgrx[p + 1];
                        rgba[dp + 2] = paletteBgrx[p];
                        rgba[dp + 3] = 255;
                    }
                    break;
                case 24:
                    for (int x = 0; x < width; x++)
                    {
                        int sp = srcRow + x * 3;
                        int dp = dstRow + x * 4;
                        rgba[dp] = raw[sp + 2];
                        rgba[dp + 1] = raw[sp + 1];
                        rgba[dp + 2] = raw[sp];
                        rgba[dp + 3] = 255;
                    }
                    break;
                case 32:
                    for (int x = 0; x < width; x++)
                    {
                        int sp = srcRow + x * 4;
                        int dp = dstRow + x * 4;
                        rgba[dp] = raw[sp + 2];
                        rgba[dp + 1] = raw[sp + 1];
                        rgba[dp + 2] = raw[sp];
                        rgba[dp + 3] = hasAlpha ? raw[sp + 3] : (byte)255;
                    }
                    break;
                default:
                    throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported color depth: {bpp} bpp.");
            }
        }
        return rgba;
    }

    internal static bool TryParseGrpHeader(
        ReadOnlySpan<byte> header,
        ResourceLimits limits,
        out int width,
        out int height,
        out int bpp,
        out int packedSize,
        out int unpackedSize,
        out int offset)
    {
        width = height = bpp = packedSize = unpackedSize = offset = 0;
        if (header.Length < 0x18) return false;
        uint w = U32(header, 0);
        uint h = U32(header, 4);
        bpp = I32(header, 8);
        packedSize = I32(header, 0x0C);
        unpackedSize = I32(header, 0x10);
        offset = I32(header, 0x14);
        uint maxDim = (uint)Math.Min(0x7FFF, limits.MaxImageDimension);
        if (w == 0 || h == 0 || w > maxDim || h > maxDim) return false;
        if (bpp is not (8 or 24)) return false;
        if (unpackedSize <= 0 || packedSize < 0) return false;
        if ((long)w * h * 4 > limits.MaxDecodedImageBytes) return false;
        width = (int)w;
        height = (int)h;
        return true;
    }

    internal static DecodedImageSet DecodeGrp(
        IBinarySource s,
        OperationContext c,
        int headerSize,
        int width,
        int height,
        int bpp,
        int packedSize,
        int unpackedSize,
        int offset,
        bool hasAlpha,
        bool isEncrypted)
    {
        int bytesPerPixel = bpp / 8;
        int stride = checked(width * bytesPerPixel);
        long pixelBytes = checked((long)stride * height);
        int paletteBytes = bpp == 8 ? 1024 : 0;
        long neededStreamBytes = checked(paletteBytes + pixelBytes);
        Pixels(width, height, c.Limits);

        bool isV2 = offset == 0x0F0F0F0F && headerSize + (long)(packedSize != 0 ? packedSize : unpackedSize) == s.Length;
        bool isV1 = !isV2 && ((bpp == 8 && offset == 0x418) || (bpp == 24 && offset == 0x018));

        if (isV2)
        {
            byte[] payload = Bytes(s, headerSize, s.Length - headerSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            byte[] data = packedSize != 0
                ? UnpackLzssBounded(payload, Math.Min(c.Limits.MaxMemoryCacheBytes, neededStreamBytes), c.CancellationToken)
                : payload;
            return BuildGrpImage(data, width, height, bpp, stride, hasAlpha, flipped: true);
        }

        if (isV1)
        {
            long pos = headerSize;
            byte[] palette = bpp == 8 ? Bytes(s, pos, 1024, 1024) : [];
            pos += paletteBytes;
            byte[] packed = Bytes(s, pos, packedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            for (int i = 0; i < packed.Length; i++)
                packed[i] ^= (byte)i;
            int outLen = Size(unpackedSize, c.Limits.MaxMemoryCacheBytes);
            Require(outLen >= pixelBytes, "GRP unpacked size is smaller than image dimensions.");
            byte[] pixels = Wave2.Lzss(packed, outLen, 0, 0xFEE, c.CancellationToken);
            // Upstream reads scanlines top-to-bottom into bottom-to-top destination buffer (equivalent to flipped).
            byte[] rgba = PixelsToRgba(pixels, width, height, bpp, stride, hasAlpha, flipped: true, palette);
            return new DecodedImageSet([new DecodedImage(width, height, rgba)]);
        }

        if (isEncrypted)
        {
            byte[] packed = Bytes(s, headerSize, s.Length - headerSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            CherryDecrypt(packed, 0, packed.Length);
            byte[] data = UnpackLzssBounded(packed, Math.Min(c.Limits.MaxMemoryCacheBytes, neededStreamBytes), c.CancellationToken);
            return BuildGrpImage(data, width, height, bpp, stride, hasAlpha, flipped: true);
        }

        {
            byte[] packed = Bytes(s, headerSize, s.Length - headerSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            byte[] data = UnpackLzssBounded(packed, Math.Min(c.Limits.MaxMemoryCacheBytes, neededStreamBytes), c.CancellationToken);
            return BuildGrpImage(data, width, height, bpp, stride, hasAlpha, flipped: offset != 0xFFFF);
        }
    }

    private static DecodedImageSet BuildGrpImage(byte[] data, int width, int height, int bpp, int stride, bool hasAlpha, bool flipped)
    {
        int palSize = bpp == 8 ? 1024 : 0;
        long pixelBytes = checked((long)stride * height);
        Require(data.Length >= palSize + pixelBytes, "GRP image pixel data is truncated.");
        ReadOnlySpan<byte> palette = palSize > 0 ? data.AsSpan(0, palSize) : default;
        ReadOnlySpan<byte> pixels = data.AsSpan(palSize, (int)pixelBytes);
        byte[] rgba = PixelsToRgba(pixels, width, height, bpp, stride, hasAlpha, flipped, palette);
        return new DecodedImageSet([new DecodedImage(width, height, rgba)]);
    }

    internal static byte[] BuildSingleFrameFoster(IBinarySource s, uint magic, long frameOffset, long frameEnd, OperationContext context)
    {
        var ct = context.CancellationToken;
        Bounds(frameOffset, 16, frameEnd);
        uint w = s.ReadUInt32LE(frameOffset);
        uint h = s.ReadUInt32LE(frameOffset + 4);
        int ox = s.ReadInt32LE(frameOffset + 8);
        int oy = s.ReadInt32LE(frameOffset + 12);
        long rowTableOff = checked(frameOffset + 16);
        Bounds(rowTableOff, checked((long)h * 4), s.Length);
        Pixels(checked((int)w), checked((int)h), context.Limits);
        Bounds(rowTableOff, (long)h * 4, frameEnd);
        uint[] rows = new uint[h];
        for (int i = 0; i < h; i++)
            rows[i] = s.ReadUInt32LE(rowTableOff + i * 4L);

        long minRow = frameEnd;
        foreach (uint r in rows)
        {
            Require(r >= rowTableOff + h * 4L && r < frameEnd);
            if (r < minRow) minRow = r;
        }
        long dataLen = Math.Max(0, frameEnd - minRow);
        long newHeaderLen = 12L + 16L + (long)h * 4L;
        byte[] outBuf = new byte[Size(checked(newHeaderLen + dataLen), context.Limits.MaxMemoryCacheBytes)];
        BinaryPrimitives.WriteUInt32LittleEndian(outBuf.AsSpan(0, 4), magic);
        BinaryPrimitives.WriteUInt32LittleEndian(outBuf.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(outBuf.AsSpan(8, 4), 12);
        BinaryPrimitives.WriteUInt32LittleEndian(outBuf.AsSpan(12, 4), w);
        BinaryPrimitives.WriteUInt32LittleEndian(outBuf.AsSpan(16, 4), h);
        BinaryPrimitives.WriteInt32LittleEndian(outBuf.AsSpan(20, 4), ox);
        BinaryPrimitives.WriteInt32LittleEndian(outBuf.AsSpan(24, 4), oy);
        for (int i = 0; i < h; i++)
        {
            uint adj = checked((uint)(newHeaderLen + (rows[i] - minRow)));
            BinaryPrimitives.WriteUInt32LittleEndian(outBuf.AsSpan(28 + i * 4, 4), adj);
        }
        if (dataLen > 0)
        {
            ct.ThrowIfCancellationRequested();
            s.ReadExactlyAt(minRow, outBuf.AsSpan((int)newHeaderLen, (int)dataLen));
        }
        return outBuf;
    }

    internal static DecodedImageSet DecodeFosterFrame(IBinarySource s, long frameOffset, int bpp, OperationContext c)
    {
        Bounds(frameOffset, 16, s.Length);
        int width = Size(s.ReadUInt32LE(frameOffset), c.Limits.MaxImageDimension);
        int height = Size(s.ReadUInt32LE(frameOffset + 4), c.Limits.MaxImageDimension);
        int ox = s.ReadInt32LE(frameOffset + 8);
        int oy = s.ReadInt32LE(frameOffset + 12);
        int rgbaLen = Pixels(width, height, c.Limits);
        long rowTableOff = checked(frameOffset + 16);
        Bounds(rowTableOff, checked((long)height * 4), s.Length);

        byte[] rowBytes = Bytes(s, rowTableOff, (long)height * 4, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba = new byte[rgbaLen];
        byte[] scratch = new byte[4];
        for (int y = 0; y < height; y++)
        {
            if ((y & 0x3F) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            long pos = U32(rowBytes, y * 4);
            Require(pos >= rowTableOff + 4L * height && pos < s.Length, "Invalid Foster row offset.");
            int dst = y * width * 4;
            if (bpp == 24)
            {
                bool rle = false;
                for (int x = 0; x < width;)
                {
                    Require(pos < s.Length, "Unexpected end of C24 row stream.");
                    int count = s.ReadUInt8(pos++);
                    if (!rle)
                    {
                        if (count == 0xFF)
                        {
                            Bounds(pos, 2, s.Length);
                            count = s.ReadUInt16LE(pos);
                            pos += 2;
                        }
                        Require(x + count <= width, "C24 row overflow.");
                        for (int i = 0; i < count; i++, dst += 4)
                        {
                            rgba[dst] = 255;
                            rgba[dst + 1] = 255;
                            rgba[dst + 2] = 255;
                            rgba[dst + 3] = 255;
                        }
                    }
                    else
                    {
                        if (count == 0)
                        {
                            Bounds(pos, 2, s.Length);
                            count = s.ReadUInt16LE(pos);
                            pos += 2;
                        }
                        Require(count > 0 && x + count <= width, "Invalid C24 literal length.");
                        int byteCount = checked(count * 3);
                        Bounds(pos, byteCount, s.Length);
                        byte[] lit = Bytes(s, pos, byteCount, c.Limits.MaxMemoryCacheBytes);
                        pos += byteCount;
                        for (int i = 0; i < count; i++, dst += 4)
                        {
                            rgba[dst] = lit[i * 3 + 2];
                            rgba[dst + 1] = lit[i * 3 + 1];
                            rgba[dst + 2] = lit[i * 3];
                            rgba[dst + 3] = 255;
                        }
                    }
                    x += count;
                    rle = !rle;
                }
            }
            else
            {
                for (int x = 0; x < width;)
                {
                    Require(pos < s.Length, "Unexpected end of C25 row stream.");
                    int count = s.ReadUInt8(pos++);
                    if (count > 0x7F)
                    {
                        int pxBytes = 3;
                        count -= 0x80;
                        if (count >= 0x70)
                        {
                            pxBytes = 4;
                            count -= 0x70;
                        }
                        if (count == 0)
                        {
                            Bounds(pos, 2, s.Length);
                            count = s.ReadUInt16LE(pos);
                            pos += 2;
                        }
                        Require(count > 0 && x + count <= width, "Invalid C25 row length.");
                        Bounds(pos, checked((long)count * pxBytes), s.Length);
                        for (int i = 0; i < count; i++, dst += 4)
                        {
                            s.ReadExactlyAt(pos, scratch.AsSpan(0, pxBytes));
                            pos += pxBytes;
                            rgba[dst] = scratch[2];
                            rgba[dst + 1] = scratch[1];
                            rgba[dst + 2] = scratch[0];
                            rgba[dst + 3] = pxBytes == 4 ? scratch[3] : (byte)255;
                        }
                    }
                    else
                    {
                        if (count == 0)
                        {
                            Bounds(pos, 2, s.Length);
                            count = s.ReadUInt16LE(pos);
                            pos += 2;
                        }
                        Require(count > 0 && x + count <= width, "Invalid C25 row length.");
                        dst += count * 4;
                    }
                    x += count;
                }
            }
        }
        return new DecodedImageSet([new DecodedImage(width, height, rgba) { OffsetX = ox, OffsetY = oy }]);
    }

    internal static byte[] Fa2Unpack(byte[] input, int unpackedSize, CancellationToken ct)
    {
        byte[] output = new byte[unpackedSize];
        int src = 0, dst = 0;
        uint bits = 0;
        int bitCount = 0;

        byte ReadByte()
        {
            Require(src < input.Length, "Truncated FA2 compressed stream.");
            return input[src++];
        }

        void FetchBits()
        {
            Bounds(src, 4, input.Length);
            bits = U32(input, src);
            src += 4;
            bitCount = 32;
        }

        int GetNextBit()
        {
            if (bitCount == 0) FetchBits();
            int bit = (int)((bits >> 31) & 1);
            bits <<= 1;
            bitCount--;
            return bit;
        }

        int GetBits(int count)
        {
            uint res = 0;
            int avail = Math.Min(count, bitCount);
            if (avail > 0)
            {
                res = bits >> (32 - avail);
                bits <<= avail;
                bitCount -= avail;
                count -= avail;
            }
            if (count > 0)
            {
                FetchBits();
                res = (res << count) | (bits >> (32 - count));
                bits <<= count;
                bitCount -= count;
            }
            return (int)res;
        }

        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (GetNextBit() != 0)
            {
                output[dst++] = ReadByte();
                continue;
            }
            int offset;
            if (GetNextBit() != 0)
            {
                if (GetNextBit() != 0)
                {
                    offset = (ReadByte() << 3) | GetBits(3);
                    offset += 0x100;
                    Require(offset < 0x8FF, "Premature end of FA2 data.");
                }
                else
                {
                    offset = ReadByte();
                }
                int back = dst - offset - 1;
                Require(back >= 0 && dst + 2 <= output.Length, "Invalid FA2 back-reference.");
                output[dst] = output[back];
                output[dst + 1] = output[back + 1];
                dst += 2;
            }
            else
            {
                if (GetNextBit() != 0)
                {
                    offset = (ReadByte() << 1) | GetNextBit();
                }
                else
                {
                    offset = 0x100;
                    if (GetNextBit() != 0)
                    {
                        offset = ((offset | ReadByte()) << 1) | GetNextBit();
                    }
                    else if (GetNextBit() != 0)
                    {
                        offset = ((offset | ReadByte()) << 2) | GetBits(2);
                    }
                    else if (GetNextBit() != 0)
                    {
                        offset = ((offset | ReadByte()) << 3) | GetBits(3);
                    }
                    else
                    {
                        offset = ((offset | ReadByte()) << 4) | GetBits(4);
                    }
                }
                int count;
                if (GetNextBit() != 0) count = 3;
                else if (GetNextBit() != 0) count = 4;
                else if (GetNextBit() != 0) count = 5 + GetNextBit();
                else if (GetNextBit() != 0) count = 7 + GetBits(2);
                else if (GetNextBit() != 0) count = 11 + GetBits(4);
                else count = 27 + ReadByte();

                int back = dst - offset - 1;
                Require(back >= 0 && dst + count <= output.Length, "Invalid FA2 match range.");
                for (int i = 0; i < count; i++)
                    output[dst + i] = output[back + i];
                dst += count;
            }
        }
        return output;
    }

    internal static bool TryParseOptionalUInt(string? value, out uint result)
    {
        result = 0;
        if (string.IsNullOrWhiteSpace(value)) return false;
        string trimmed = value.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(trimmed.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out result);
        return uint.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
    }

    internal static long IndexOfBytes(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle) =>
        haystack.IndexOf(needle);

    internal static int ReadInt24BE(ReadOnlySpan<byte> b, int p) =>
        (b[p] << 16) | (b[p + 1] << 8) | b[p + 2];

    internal static uint ReadUInt32BE(IBinarySource s, long offset)
    {
        Span<byte> buf = stackalloc byte[4];
        s.ReadExactlyAt(offset, buf);
        return BinaryPrimitives.ReadUInt32BigEndian(buf);
    }

    internal static int ReadInt32BE(IBinarySource s, long offset)
    {
        Span<byte> buf = stackalloc byte[4];
        s.ReadExactlyAt(offset, buf);
        return BinaryPrimitives.ReadInt32BigEndian(buf);
    }

    internal static ushort ReadUInt16BE(IBinarySource s, long offset)
    {
        Span<byte> buf = stackalloc byte[2];
        s.ReadExactlyAt(offset, buf);
        return BinaryPrimitives.ReadUInt16BigEndian(buf);
    }
}
