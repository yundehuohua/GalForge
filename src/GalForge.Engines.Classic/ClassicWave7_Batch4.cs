// Clean-room Wave 7 Batch 4 engine-format ports for GalForge.
// References (MIT): GARbro / GARbro-Mod ArcFormats (Carriere, Cherry, ClickTeam, Foster,
// HCSystem, HSP, OneUp, Strikes, StudioEgo, SysD).
using System.Globalization;
using System.IO.Compression;
using System.Numerics;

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

// ============================================================================
// Carriere
// ============================================================================

// 1. Carriere/ArcARC.cs::ArcOpener (ARC/CARRIERE, MAGIC)
public sealed class CarriereArcArchiveFormat()
    : ClassicArchive("archive.carriere.arc", "Carriere Archive", "Carriere", ".arc")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 12 + 0x110 || l.MaxProbeBytes < 12) return false;
        if (s.ReadUInt32LE(0) != 0x8F949B87u || s.ReadUInt32LE(4) != 0x869E919Au) return false;
        int count = s.ReadInt32LE(8);
        return count > 0 && count <= l.MaxEntryCount && 12L + (long)count * 0x110L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        long indexBytes = Size((long)count * 0x110L, c.Limits.MaxIndexBytes);
        byte[] table = Bytes(s, 12, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x110;
            string entryName = Wave7Batch4Helper.ReadCString(table.AsSpan(p, 0x104));
            Require(Wave7Batch4Helper.IsCleanName(entryName), "Invalid Carriere ARC entry name.");
            long offset = U32(table, p + 0x104);
            uint unpacked = U32(table, p + 0x108);
            uint size = U32(table, p + 0x10C);
            Bounds(offset, size, s.Length);
            bool packed = unpacked != size;
            Func<OperationContext, byte[]>? decode = packed
                ? ctx =>
                {
                    int outLen = Size(unpacked, ctx.Limits.MaxMemoryCacheBytes);
                    byte[] raw = Bytes(s, offset, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return Wave2.Lzss(raw, outLen, 0, 0xFEE, ctx.CancellationToken);
                }
                : null;
            items.Add(new Item(entryName, offset, size, unpacked, decode));
        }
        return items;
    }
}

// 2. Carriere/ArcARC.cs::ScenarioArcOpener (ARC/~ARCHIVE, MAGIC)
public sealed class CarriereScenarioArcArchiveFormat()
    : ClassicArchive("archive.carriere.scenario", "Carriere Scenario Archive", "Carriere", ".arc")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 20 || l.MaxProbeBytes < 20) return false;
        if (s.ReadUInt32LE(0) != 0xB7BCADBEu || s.ReadUInt32LE(4) != 0xFFBAA9B6u) return false;
        uint indexLen = s.ReadUInt32LE(8);
        int unpacked = s.ReadInt32LE(16);
        return indexLen >= 12 && 8L + indexLen <= s.Length && unpacked >= 4 && unpacked <= l.MaxMemoryCacheBytes;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint indexLen = s.ReadUInt32LE(8);
        long dataOffset = checked(8L + indexLen);
        byte[] indexData = DecodeChunk(s, 8, c);
        Require(indexData.Length >= 4, "Truncated Carriere scenario index.");
        int count = Size(I32(indexData, 0), c.Limits.MaxEntryCount);
        Require(4L + (long)count * 0x10CL <= indexData.Length, "Truncated Carriere scenario index entries.");

        var items = new List<Item>(count);
        int pos = 4;
        for (int i = 0; i < count; i++, pos += 0x10C)
        {
            string entryName = Wave7Batch4Helper.ReadCString(indexData.AsSpan(pos, 0x104));
            Require(Wave7Batch4Helper.IsCleanName(entryName), "Invalid Carriere scenario entry name.");
            long offset = checked(dataOffset + U32(indexData, pos + 0x104));
            uint size = U32(indexData, pos + 0x108);
            Bounds(offset, size, s.Length);
            long? unpacked = null;
            if (size >= 12)
            {
                uint chunkUnpacked = s.ReadUInt32LE(offset + 8);
                if (chunkUnpacked <= c.Limits.MaxMemoryCacheBytes) unpacked = chunkUnpacked;
            }
            items.Add(new Item(entryName, offset, size, unpacked, ctx => DecodeChunk(s, offset, ctx)));
        }
        return items;
    }

    private static byte[] DecodeChunk(IBinarySource s, long offset, OperationContext c)
    {
        Bounds(offset, 12, s.Length);
        uint packedSize = s.ReadUInt32LE(offset);
        int flags = s.ReadInt32LE(offset + 4);
        int unpackedSize = Size(s.ReadInt32LE(offset + 8), c.Limits.MaxMemoryCacheBytes);
        Require(packedSize >= 12, "Invalid Carriere chunk size.");
        Bounds(offset, packedSize, s.Length);
        byte[] data = Bytes(s, offset + 12, packedSize - 12, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        if ((flags & 1) != 0)
        {
            for (int i = 0; i < data.Length; i++)
                data[i] ^= 0xFF;
        }
        if ((flags & 2) != 0)
            data = Wave2.Lzss(data, unpackedSize, 0, 0xFEE, c.CancellationToken);
        return data;
    }
}

// 3. Carriere/ImageCGD.cs::CgdFormat (CGD/CARRIERE, IMAGE)
public sealed class CarriereCgdImageDecoder()
    : ClassicImage("image.carriere.cgd", "Carriere CGD Image", "Carriere", ".cgd")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x14 || l.MaxProbeBytes < 0x14) return false;
        if (s.ReadUInt32LE(0) != 0x00646763u) return false; // "cgd\0"
        uint w = s.ReadUInt32LE(12);
        uint h = s.ReadUInt32LE(16);
        if (w == 0 || h == 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        long need = 0x14L + (long)w * h * 4L;
        return (long)w * h * 4L <= l.MaxDecodedImageBytes && need <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = Size(s.ReadUInt32LE(12), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(16), c.Limits.MaxImageDimension);
        int len = Pixels(w, h, c.Limits);
        byte[] raw = Bytes(s, 0x14, len, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba = Wave7Batch4Helper.PixelsToRgba(raw, w, h, 32, checked(w * 4), hasAlpha: true, flipped: false);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

// ============================================================================
// Cherry
// ============================================================================

// 4. Cherry/ArcCherry.cs::PakOpener (PAK/CHERRY, STRUCTURAL)
public sealed class CherryPakArchiveFormat()
    : ClassicArchive("archive.cherry.pak", "Cherry Soft PACK v1", "Cherry", ".pak")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 8 + 0x18 || l.MaxProbeBytes < 8 + 0x18) return false;
        int count = s.ReadInt32LE(0);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long baseOffset = s.ReadUInt32LE(4);
        long expectedBase = 8L + (long)count * 0x18L;
        if (baseOffset != expectedBase || baseOffset >= s.Length || expectedBase - 8 > l.MaxIndexBytes)
            return false;

        byte[] table = Bytes(s, 8, expectedBase - 8, l.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x18;
            string entryName = Wave7Batch4Helper.ReadCString(table.AsSpan(p, 0x10));
            if (!Wave7Batch4Helper.IsCleanName(entryName)) return false;
            long off = baseOffset + U32(table, p + 0x10);
            long size = U32(table, p + 0x14);
            if (off < baseOffset || off + size > s.Length) return false;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0), c.Limits.MaxEntryCount);
        long baseOffset = s.ReadUInt32LE(4);
        long indexBytes = Size((long)count * 0x18L, c.Limits.MaxIndexBytes);
        byte[] table = Bytes(s, 8, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        return ReadCherryIndex(name, s, table, count, baseOffset, encryptedEntries: false);
    }

    internal static IEnumerable<Item> ReadCherryIndex(
        string arcName,
        IBinarySource s,
        byte[] table,
        int count,
        long baseOffset,
        bool encryptedEntries)
    {
        string stem = Path.GetFileNameWithoutExtension(arcName);
        bool isGrp = stem.EndsWith("GRP", StringComparison.OrdinalIgnoreCase);
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x18;
            string rawName = Wave7Batch4Helper.ReadCString(table.AsSpan(p, 0x10));
            Require(Wave7Batch4Helper.IsCleanName(rawName), "Invalid Cherry PACK entry name.");
            string entryName = isGrp ? Path.ChangeExtension(rawName, "grp") : rawName;
            long off = checked(baseOffset + U32(table, p + 0x10));
            uint size = U32(table, p + 0x14);
            Bounds(off, size, s.Length);
            bool hasGsWinSig = !encryptedEntries && size >= 0x68 && Magic(s, "GsWIN SC File"u8, off);
            Func<OperationContext, byte[]>? decode = encryptedEntries && size >= 0x18
                ? ctx =>
                {
                    byte[] data = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), U32(data, 0) ^ 0xA53CC35Au);
                    BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), U32(data, 4) ^ 0x35421005u);
                    BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16, 4), U32(data, 16) ^ 0xCF42355Du);
                    Wave7Batch4Helper.CherryDecrypt(data, 0x18, data.Length - 0x18);
                    return data;
                }
                : hasGsWinSig
                    ? ctx =>
                    {
                        byte[] data = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                        Wave7Batch4Helper.CherryDecryptGsWinScript(data);
                        return data;
                    }
                    : null;
            items.Add(new Item(entryName, off, size, size, decode));
        }
        return items;
    }
}

// 5. Cherry/ArcCherry.cs::Pak2Opener (PAK/CHERRY2, MAGIC)
public sealed class CherryPak2ArchiveFormat()
    : ClassicArchive("archive.cherry.pak2", "Cherry Soft PACK v2/v3", "Cherry", ".pak")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x1C || l.MaxProbeBytes < 0x1C) return false;
        if (!Magic(s, "CHERRY PACK 2.0\0"u8) && !Magic(s, "CHERRY PACK 3.0\0"u8)) return false;
        return TryParseHeader(s, l, out _, out _, out _, out _);
    }

    private static bool TryParseHeader(
        IBinarySource s,
        ResourceLimits l,
        out bool isCompressed,
        out bool isEncrypted,
        out int count,
        out long baseOffset)
    {
        int version = s.ReadUInt8(0xC) - '0';
        isCompressed = s.ReadInt32LE(0x10) != 0;
        count = s.ReadInt32LE(0x14);
        baseOffset = s.ReadUInt32LE(0x18);
        isEncrypted = false;
        while (count <= 0 || count > l.MaxEntryCount || baseOffset < 0x1C || baseOffset >= s.Length ||
               (version == 2 && !isCompressed && baseOffset != 0x1CL + (long)count * 0x18L))
        {
            if (isEncrypted) return false;
            count ^= unchecked((int)0xBC138744);
            baseOffset ^= 0x64E0BA23;
            isEncrypted = true;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryParseHeader(s, c.Limits, out bool isCompressed, out bool isEncrypted, out int count, out long baseOffset),
            "Invalid Cherry PACK v2/v3 header.");
        long indexBytes = Size((long)count * 0x18L, c.Limits.MaxIndexBytes);
        byte[] table;
        if (isCompressed)
        {
            byte[] packed = Bytes(s, 0x1C, baseOffset - 0x1C, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            Wave7Batch4Helper.CherryDecrypt(packed, 0, packed.Length);
            table = Wave2.Lzss(packed, (int)indexBytes, 0, 0xFEE, c.CancellationToken);
        }
        else
        {
            table = Bytes(s, 0x1C, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        }
        return CherryPakArchiveFormat.ReadCherryIndex(name, s, table, count, baseOffset, isEncrypted && isCompressed);
    }
}

// 6. Cherry/ArcMyk.cs::DatOpener (DAT/CHERRY, MAGIC)
public sealed class CherryDatMykArchiveFormat()
    : ClassicArchive("archive.cherry.dat", "Cherry Soft MYK/CHE Archive", "Cherry", ".dat")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x10) return false;
        uint sig = s.ReadUInt32LE(0);
        if (sig is not (0x304B594Du or 0x30454843u)) return false; // "MYK0", "CHE0"
        if (s.ReadUInt16LE(4) != 0x1A30) return false;
        int count = s.ReadUInt16LE(8);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexOff = s.ReadUInt32LE(0xA);
        long indexBytes = (long)count * 0x10L;
        return indexOff >= 0x10 && indexBytes <= l.MaxIndexBytes && indexOff + indexBytes <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt16LE(8), c.Limits.MaxEntryCount);
        long indexOff = s.ReadUInt32LE(0xA);
        long indexBytes = Size((long)count * 0x10L, c.Limits.MaxIndexBytes);
        byte[] table = Bytes(s, indexOff, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        long dataOff = 0x10;
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x10;
            string entryName = Wave7Batch4Helper.ReadCString(table.AsSpan(p, 0xC));
            Require(Wave7Batch4Helper.IsCleanName(entryName), "Invalid MYK entry name.");
            uint size = U32(table, p + 0xC);
            Bounds(dataOff, size, s.Length);
            items.Add(new Item(entryName, dataOff, size));
            dataOff += size;
        }
        return items;
    }
}

// 7. Cherry/ImageGRP.cs::GrpFormat (GRP/CHERRY, IMAGE)
public sealed class CherryGrpImageDecoder()
    : ClassicImage("image.cherry.grp", "Cherry Soft GRP Image", "Cherry", ".grp")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x19 || l.MaxProbeBytes < 0x18) return false;
        byte[] hdr = s.ReadBytesAt(0, 0x18);
        if (!Wave7Batch4Helper.TryParseGrpHeader(hdr, l, out int w, out int h, out int bpp, out int packed, out int unpacked, out int off))
            return false;
        long expectedPixels = (long)w * h * (bpp / 8);
        if (off == 0x0F0F0F0F && 0x18L + (packed != 0 ? packed : unpacked) == s.Length) return true;
        if (bpp == 8 && off == 0x418 && 0x418L + packed == s.Length && unpacked == expectedPixels) return true;
        if (bpp == 24 && off == 0x018 && 0x018L + packed == s.Length && unpacked == expectedPixels) return true;
        return Extension(name) && packed > 0 && 0x18L + packed <= s.Length && unpacked >= expectedPixels;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 0, 0x18, 0x18);
        Require(Wave7Batch4Helper.TryParseGrpHeader(hdr, c.Limits, out int w, out int h, out int bpp, out int packed, out int unpacked, out int off),
            "Invalid Cherry GRP header.");
        return ValueTask.FromResult(Wave7Batch4Helper.DecodeGrp(s, c, 0x18, w, h, bpp, packed, unpacked, off, hasAlpha: false, isEncrypted: false));
    }
}

// 8. Cherry/ImageGRP.cs::Grp3Format (GRP/CHERRY3, IMAGE)
public sealed class CherryGrp3ImageDecoder()
    : ClassicImage("image.cherry.grp3", "Cherry Soft GRP3 Image", "Cherry", ".grp")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x29 || l.MaxProbeBytes < 0x28) return false;
        byte[] hdr = s.ReadBytesAt(0, 0x28);
        if (I32(hdr, 8) != 0xFFFF) return false;
        int packed = I32(hdr, 0);
        int unpacked = I32(hdr, 4);
        uint w = U32(hdr, 0x10);
        uint h = U32(hdr, 0x14);
        int bpp = I32(hdr, 0x18);
        uint maxDim = (uint)Math.Min(0x7FFF, l.MaxImageDimension);
        if (w == 0 || h == 0 || w > maxDim || h > maxDim) return false;
        if (bpp is not (8 or 24 or 32)) return false;
        if (unpacked <= 0 || packed < 0) return false;
        long pixelBytes = (long)w * h * (bpp / 8);
        if (pixelBytes > l.MaxDecodedImageBytes || (long)w * h * 4 > l.MaxDecodedImageBytes) return false;
        if (packed > 0 && 0x28L + packed > s.Length) return false;
        return Extension(name) || (packed > 0 && 0x28L + packed == s.Length && unpacked >= pixelBytes);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 0, 0x28, 0x28);
        Require(I32(hdr, 8) == 0xFFFF, "Invalid Cherry GRP3 header.");
        int packed = I32(hdr, 0);
        int unpacked = I32(hdr, 4);
        int w = (int)U32(hdr, 0x10);
        int h = (int)U32(hdr, 0x14);
        int bpp = I32(hdr, 0x18);
        bool hasAlpha = I32(hdr, 0x24) != 0;
        return ValueTask.FromResult(Wave7Batch4Helper.DecodeGrp(s, c, 0x28, w, h, bpp, packed, unpacked, 0xFFFF, hasAlpha, isEncrypted: false));
    }
}

// 9. Cherry/ImageGRP.cs::GrpEncFormat (GRP/ENC, IMAGE)
public sealed class CherryGrpEncImageDecoder()
    : ClassicImage("image.cherry.grpenc", "Cherry Soft Encrypted GRP Image", "Cherry", ".grp")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x19 || l.MaxProbeBytes < 0x18) return false;
        byte[]? hdr = DecryptHeader(s.ReadBytesAt(0, 0x18));
        return hdr is not null && Wave7Batch4Helper.TryParseGrpHeader(hdr, l, out _, out _, out _, out _, out _, out _);
    }

    private static byte[]? DecryptHeader(byte[] hdr)
    {
        if (hdr.Length < 0x18 || hdr[3] != 0xA5 || hdr[7] != 0x35) return null;
        hdr[0] ^= 0x5A; hdr[1] ^= 0xC3; hdr[2] ^= 0x3C; hdr[3] ^= 0xA5;
        hdr[4] ^= 0x05; hdr[5] ^= 0x10; hdr[6] ^= 0x42; hdr[7] ^= 0x35;
        hdr[0x10] ^= 0x5D; hdr[0x11] ^= 0x35; hdr[0x12] ^= 0x42; hdr[0x13] ^= 0xCF;
        return hdr;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[]? hdr = DecryptHeader(Bytes(s, 0, 0x18, 0x18));
        Require(hdr is not null);
        Require(Wave7Batch4Helper.TryParseGrpHeader(hdr, c.Limits, out int w, out int h, out int bpp, out int packed, out int unpacked, out int off),
            "Invalid Cherry encrypted GRP header.");
        return ValueTask.FromResult(Wave7Batch4Helper.DecodeGrp(s, c, 0x18, w, h, bpp, packed, unpacked, off, hasAlpha: false, isEncrypted: true));
    }
}

// ============================================================================
// ClickTeam
// ============================================================================

// 10. ClickTeam/ArcMF.cs::MfOpener (MFS, MAGIC / PE overlay)
public sealed class ClickTeamMfArchiveFormat()
    : ClassicArchive("archive.clickteam.mfs", "Multimedia Fusion Archive", "ClickTeam", ".exe", "")
{
    private static ReadOnlySpan<byte> MfsMagic => [(byte)'w', (byte)'w', (byte)'w', (byte)'w', 0x49, 0x87, 0x47, 0x12];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 8) return false;
        long baseOff = 0;
        if (s.ReadUInt16LE(0) == 0x5A4D)
        {
            if (!Wave7Batch4Helper.TryReadPeInfo(s, out baseOff, out _)) return false;
        }
        if (baseOff + 0x20 > s.Length || !Magic(s, MfsMagic, baseOff)) return false;
        int count = s.ReadInt32LE(baseOff + 0x1C);
        return count > 0 && count <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long baseOff = 0;
        if (s.ReadUInt16LE(0) == 0x5A4D)
            Require(Wave7Batch4Helper.TryReadPeInfo(s, out baseOff, out _), "Invalid PE executable.");
        Require(baseOff + 0x20 <= s.Length && Magic(s, MfsMagic, baseOff), "Invalid MFS header.");
        int count = Size(s.ReadInt32LE(baseOff + 0x1C), c.Limits.MaxEntryCount);
        long pos = baseOff + 0x20;
        Require(count * 12L <= s.Length - pos);
        byte[] nameBuf = new byte[520];
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(pos, 2, s.Length);
            int byteLen = s.ReadUInt16LE(pos) * 2;
            Require(byteLen > 0 && byteLen <= nameBuf.Length, "Invalid MFS entry name length.");
            pos += 2;
            Bounds(pos, byteLen + 8L, s.Length);
            s.ReadExactlyAt(pos, nameBuf.AsSpan(0, byteLen));
            string entryName = Wide.GetString(nameBuf.AsSpan(0, byteLen));
            Require(Wave7Batch4Helper.IsCleanName(entryName), "Invalid MFS entry name.");
            pos += byteLen;
            uint size = s.ReadUInt32LE(pos + 4);
            long dataOff = pos + 8;
            Bounds(dataOff, size, s.Length);
            bool packed = !string.Equals(entryName, "mmfs2.dll", StringComparison.Ordinal);
            Func<OperationContext, byte[]>? decode = packed
                ? ctx =>
                {
                    byte[] raw = Bytes(s, dataOff, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return Wave7Batch4Helper.UnpackZlibBounded(raw, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                }
                : null;
            items.Add(new Item(entryName, dataOff, size, packed ? null : size, decode));
            pos = dataOff + size;
        }
        return items;
    }
}

// ============================================================================
// Foster
// ============================================================================

// 11. Foster/ArcC24.cs::C24Opener (C24, MAGIC)
public sealed class FosterC24ArchiveFormat()
    : ClassicArchive("archive.foster.c24", "Foster C24 Multi-Image", "Foster", ".c24")
{
    private const uint C24Magic = 0x00343243u; // "C24\0"

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 12 || l.MaxProbeBytes < 12) return false;
        if (s.ReadUInt32LE(0) != C24Magic) return false;
        int count = s.ReadInt32LE(4);
        return count > 1 && count <= l.MaxEntryCount && 8L + (long)count * 4L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c) =>
        IndexFrames(name, s, C24Magic, ".c24", c);

    internal static IEnumerable<Item> IndexFrames(string name, IBinarySource s, uint magic, string ext, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        long tableBytes = Size((long)count * 4L, c.Limits.MaxIndexBytes);
        byte[] table = Bytes(s, 8, tableBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        string baseName = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "frame";
        var entries = new List<(string Name, long Offset)>(count);
        for (int i = 0; i < count; i++)
        {
            uint off = U32(table, i * 4);
            if (off == 0) continue;
            Require(off >= 8 + tableBytes && off + 16L <= s.Length);
            entries.Add(($"{baseName}@{i:D4}{ext}", off));
        }
        Require(entries.Count > 0, "Foster container has no valid frames.");
        entries.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        var items = new List<Item>(entries.Count);
        for (int i = 0; i < entries.Count; i++)
        {
            long off = entries[i].Offset;
            long end = i + 1 < entries.Count ? entries[i + 1].Offset : s.Length;
            Require(end - off >= 16);
            long size = end - off;
            long capEnd = end;
            items.Add(new Item(entries[i].Name, off, size, null,
                ctx => Wave7Batch4Helper.BuildSingleFrameFoster(s, magic, off, capEnd, ctx)));
        }
        return items;
    }
}

// 12. Foster/ArcC24.cs::C25Opener (C25, MAGIC)
public sealed class FosterC25ArchiveFormat()
    : ClassicArchive("archive.foster.c25", "Foster C25 Multi-Image", "Foster", ".c25")
{
    private const uint C25Magic = 0x00353243u; // "C25\0"

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 12 || l.MaxProbeBytes < 12) return false;
        if (s.ReadUInt32LE(0) != C25Magic) return false;
        int count = s.ReadInt32LE(4);
        return count > 1 && count <= l.MaxEntryCount && 8L + (long)count * 4L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c) =>
        FosterC24ArchiveFormat.IndexFrames(name, s, C25Magic, ".c25", c);
}

// 13. Foster/ArcFA2.cs::Fa2Opener (FA2, MAGIC)
public sealed class FosterFa2ArchiveFormat()
    : ClassicArchive("archive.foster.fa2", "Foster FA2 Archive", "Foster", ".fa2")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x10 || l.MaxProbeBytes < 0x10) return false;
        if (s.ReadUInt32LE(0) != 0x00324146u) return false; // "FA2\0"
        uint indexOff = s.ReadUInt32LE(8);
        int count = s.ReadInt32LE(0xC);
        return count > 0 && count <= l.MaxEntryCount && indexOff >= 0x10 && indexOff < s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        bool isPacked = (s.ReadUInt8(4) & 1) != 0;
        uint indexOff = s.ReadUInt32LE(8);
        int count = Size(s.ReadInt32LE(0xC), c.Limits.MaxEntryCount);
        int indexLen = Size((long)count * 0x20L, c.Limits.MaxIndexBytes);
        byte[] index;
        if (isPacked)
        {
            byte[] packed = Bytes(s, indexOff, s.Length - indexOff, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            index = Wave7Batch4Helper.Fa2Unpack(packed, indexLen, c.CancellationToken);
        }
        else
        {
            index = Bytes(s, indexOff, indexLen, c.Limits.MaxIndexBytes, c.CancellationToken);
        }

        long dataOff = 0x10;
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x20;
            string entryName = Wave7Batch4Helper.ReadCString(index.AsSpan(p, 0x0F));
            Require(Wave7Batch4Helper.IsCleanName(entryName), "Invalid FA2 entry name.");
            bool packed = (index[p + 0x0F] & 2) != 0;
            uint unpacked = U32(index, p + 0x18);
            uint size = U32(index, p + 0x1C);
            Bounds(dataOff, size, indexOff);
            long entryOff = dataOff;
            Func<OperationContext, byte[]>? decode = packed
                ? ctx =>
                {
                    int outLen = Size(unpacked, ctx.Limits.MaxMemoryCacheBytes);
                    byte[] raw = Bytes(s, entryOff, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return Wave7Batch4Helper.Fa2Unpack(raw, outLen, ctx.CancellationToken);
                }
                : null;
            items.Add(new Item(entryName, entryOff, size, unpacked, decode));
            dataOff += (size + 0xFL) & ~0xFL;
        }
        return items;
    }
}

// 14. Foster/ImageC24.cs::C24Format (C24, IMAGE)
public sealed class FosterC24ImageDecoder()
    : ClassicImage("image.foster.c24", "Foster C24 Image", "Foster", ".c24")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 12 || l.MaxProbeBytes < 12) return false;
        if (s.ReadUInt32LE(0) != 0x00343243u) return false;
        int count = s.ReadInt32LE(4);
        uint frameOff = s.ReadUInt32LE(8);
        return count > 0 && count <= l.MaxEntryCount && frameOff >= 8 + count * 4L && frameOff + 16L <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c) =>
        ValueTask.FromResult(Wave7Batch4Helper.DecodeFosterFrame(s, s.ReadUInt32LE(8), 24, c));
}

// 15. Foster/ImageC25.cs::C25Format (C25, IMAGE)
public sealed class FosterC25ImageDecoder()
    : ClassicImage("image.foster.c25", "Foster C25 Image", "Foster", ".c25")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 12 || l.MaxProbeBytes < 12) return false;
        if (s.ReadUInt32LE(0) != 0x00353243u) return false;
        int count = s.ReadInt32LE(4);
        uint frameOff = s.ReadUInt32LE(8);
        return count > 0 && count <= l.MaxEntryCount && frameOff >= 8 + count * 4L && frameOff + 16L <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c) =>
        ValueTask.FromResult(Wave7Batch4Helper.DecodeFosterFrame(s, s.ReadUInt32LE(8), 32, c));
}

// ============================================================================
// HCSystem
// ============================================================================

// 16. HCSystem/ArcPAK.cs::PakOpener (PAK/HCSYSTEM, MAGIC)
public sealed class HcSystemPakArchiveFormat()
    : ClassicArchive("archive.hcsystem.pak", "hcsystem PACK Archive", "HCSystem", ".pak")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0xC + 0x2C || l.MaxProbeBytes < 0xC) return false;
        if (s.ReadUInt32LE(0) != 0x4B434150u) return false; // "PACK"
        int count = s.ReadInt32LE(4);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        if (s.ReadUInt8(8) != 0) return false;
        return CheckFirstOffset(s, count, 0x2C, l) || CheckFirstOffset(s, count, 0x4C, l);
    }

    private static bool CheckFirstOffset(IBinarySource s, int count, uint entrySize, ResourceLimits l)
    {
        long indexBytes = (long)entrySize * count;
        if (indexBytes > l.MaxIndexBytes) return false;
        long dataOffset = 0xCL + indexBytes;
        if (dataOffset > s.Length) return false;
        uint firstOffset = s.ReadUInt32LE(0xCL + entrySize - 4);
        return firstOffset == (uint)dataOffset;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        Require(s.ReadUInt8(8) == 0);
        bool isUnicode = false;
        uint entrySize = 0x2C;
        if (!CheckFirstOffset(s, count, entrySize, c.Limits))
        {
            entrySize = 0x4C;
            Require(CheckFirstOffset(s, count, entrySize, c.Limits), "Invalid hcsystem PACK index.");
            isUnicode = true;
        }
        byte[] table = Bytes(s, 0xC, Size((long)entrySize * count, c.Limits.MaxIndexBytes), c.Limits.MaxIndexBytes, c.CancellationToken);

        int nameLen = isUnicode ? 0x40 : 0x20;
        var items = new List<Item>(count);
        int pos = 0;
        for (int i = 0; i < count; i++, pos += (int)entrySize)
        {
            ReadOnlySpan<byte> nameSpan = table.AsSpan(pos, nameLen);
            string entryName = isUnicode
                ? Wave7Batch4Helper.ReadUtf16CString(nameSpan)
                : Wave7Batch4Helper.ReadCString(nameSpan);
            Require(Wave7Batch4Helper.IsCleanName(entryName), "Invalid hcsystem PACK entry name.");
            uint unpacked = U32(table, pos + nameLen);
            uint packed = U32(table, pos + nameLen + 4);
            long offset = U32(table, pos + nameLen + 8);
            bool isPacked = packed != 0;
            uint size = isPacked ? packed : unpacked;
            Bounds(offset, size, s.Length);
            Func<OperationContext, byte[]>? decode = isPacked
                ? ctx =>
                {
                    int outLen = Size(unpacked, ctx.Limits.MaxMemoryCacheBytes);
                    byte[] raw = Bytes(s, offset, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return Wave2.Lzss(raw, outLen, 0, 0xFEE, ctx.CancellationToken);
                }
                : null;
            items.Add(new Item(entryName, offset, size, unpacked, decode));
        }
        return items;
    }
}

// 17. HCSystem/ImageOPF.cs::OpfFormat (OPF, IMAGE)
public sealed class HcSystemOpfImageDecoder()
    : ClassicImage("image.hcsystem.opf", "hcsystem OPF Image", "HCSystem", ".opf")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x20) return false;
        if (s.ReadUInt32LE(0) != 0x2046504Fu) return false; // "OPF "
        uint w = s.ReadUInt32LE(4);
        uint h = s.ReadUInt32LE(8);
        int bpp = s.ReadInt32LE(0xC);
        int stride = s.ReadInt32LE(0x10);
        int dataOff = s.ReadInt32LE(0x14);
        int dataLen = s.ReadInt32LE(0x18);
        if (w == 0 || h == 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        if (bpp is not (24 or 32) || dataOff < 0x20 || dataLen < 0) return false;
        if (stride < (long)w * (bpp / 8) || dataLen < (long)stride * h) return false;
        return (long)w * h * 4 <= l.MaxDecodedImageBytes && (long)dataOff + dataLen <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = Size(s.ReadUInt32LE(4), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(8), c.Limits.MaxImageDimension);
        int bpp = s.ReadInt32LE(0xC);
        int stride = s.ReadInt32LE(0x10);
        int dataOff = s.ReadInt32LE(0x14);
        int dataLen = s.ReadInt32LE(0x18);
        Pixels(w, h, c.Limits);
        Require(bpp is 24 or 32 && dataOff >= 0x20 && stride >= w * (bpp / 8) && dataLen >= (long)stride * h,
            "Invalid OPF image parameters.");
        byte[] raw = Bytes(s, dataOff, dataLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba = Wave7Batch4Helper.PixelsToRgba(raw, w, h, bpp, stride, hasAlpha: bpp == 32, flipped: false);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

// ============================================================================
// HSP
// ============================================================================

// 18. HSP/ArcDPM.cs::DpmOpener (DPM, MAGIC / PE overlay, SCH: DPM)
public sealed class HspDpmArchiveFormat()
    : ClassicArchive("archive.hsp.dpm", "Hot Soup Processor DPMX Archive", "HSP", ".dpm", ".bin", ".dat", ".exe")
{
    private const uint DpmxMagic = 0x584D5044u; // "DPMX"
    private const uint DefaultExeKey = 0xAC52AE58u;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x10 || l.MaxProbeBytes < 4) return false;
        long baseOff = 0;
        if (s.ReadUInt16LE(0) == 0x5A4D)
        {
            if (!Wave7Batch4Helper.TryReadPeInfo(s, out baseOff, out _) || baseOff + 0x10 > s.Length)
                return false;
        }
        if (s.ReadUInt32LE(baseOff) != DpmxMagic) return false;
        int count = s.ReadInt32LE(baseOff + 8);
        return count > 0 && count <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long baseOff = 0;
        bool isInsideExe = false;
        uint arcKey = 0;
        List<Wave7Batch4Helper.PeSection>? sections = null;
        if (s.ReadUInt16LE(0) == 0x5A4D)
        {
            Require(Wave7Batch4Helper.TryReadPeInfo(s, out baseOff, out sections), "Invalid PE executable.");
            isInsideExe = true;
            arcKey = ResolveExeKey(name, s, baseOff, sections, c);
        }
        Require(baseOff + 0x10 <= s.Length && s.ReadUInt32LE(baseOff) == DpmxMagic, "Invalid DPMX signature.");
        int count = Size(s.ReadInt32LE(baseOff + 8), c.Limits.MaxEntryCount);
        long indexOff = checked(baseOff + 0x10 + s.ReadUInt32LE(baseOff + 0xC));
        long indexBytes = Size((long)count * 32L, c.Limits.MaxIndexBytes);
        Bounds(indexOff, indexBytes, s.Length);
        uint dpmSize = unchecked((uint)(s.Length - (indexOff + indexBytes)));
        long dataBase = checked(baseOff + s.ReadUInt32LE(baseOff + 4));

        byte seed1, seed2;
        if (isInsideExe)
        {
            seed1 = (byte)((((arcKey >> 16) & 0xFF) * (arcKey & 0xFF) / 3) ^ dpmSize);
            seed2 = (byte)((((arcKey >> 8) & 0xFF) * ((arcKey >> 24) & 0xFF) / 5) ^ dpmSize ^ 0xAA);
        }
        else
        {
            seed1 = 0xAA;
            seed2 = 0x55;
        }

        byte[] table = Bytes(s, indexOff, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            int p = i * 32;
            string entryName = Wave7Batch4Helper.ReadCString(table.AsSpan(p, 0x10));
            Require(Wave7Batch4Helper.IsCleanName(entryName), "Invalid DPMX entry name.");
            uint entryKey = U32(table, p + 0x14);
            long entryOff = checked(dataBase + U32(table, p + 0x18));
            uint entrySize = U32(table, p + 0x1C);
            Bounds(entryOff, entrySize, s.Length);
            Func<OperationContext, byte[]>? decode = entryKey != 0
                ? ctx =>
                {
                    byte[] data = Bytes(s, entryOff, entrySize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    byte s1 = (byte)(seed1 + ((entryKey >> 16) ^ (entryKey + 0x5A)));
                    byte s2 = (byte)(seed2 + ((entryKey >> 24) ^ ((entryKey >> 8) + 0xA5)));
                    byte val = 0;
                    for (int j = 0; j < data.Length; j++)
                    {
                        val += (byte)((s1 ^ data[j]) - s2);
                        data[j] = val;
                    }
                    return data;
                }
                : null;
            items.Add(new Item(entryName, entryOff, entrySize, entrySize, decode));
        }
        return items;
    }

    private uint ResolveExeKey(
        string name,
        IBinarySource s,
        long dpmOffset,
        List<Wave7Batch4Helper.PeSection> sections,
        OperationContext c)
    {
        if (Wave7Batch4Helper.TryParseOptionalUInt(Key(c, "dpm_key"), out uint explicitKey))
            return explicitKey;

        // Check Wave6Schemes "DPM" KnownKeys map if populated.
        if (Wave6Schemes.TryGetScheme("DPM", out var scheme) &&
            scheme.TryGetProperty("KnownKeys", out var known) &&
            known.ValueKind == JsonValueKind.Object)
        {
            string fileName = Path.GetFileName(name);
            foreach (var prop in known.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Number &&
                    prop.Value.TryGetUInt32(out uint k) &&
                    string.Equals(prop.Name, fileName, StringComparison.OrdinalIgnoreCase))
                    return k;
            }
        }

        uint relOffset = unchecked((uint)(dpmOffset - 0x10000));
        byte[] needle = Encoding.ASCII.GetBytes(relOffset.ToString(CultureInfo.InvariantCulture) + '\0');
        foreach (string secName in new[] { ".rdata", ".data" })
        {
            var sec = sections.FirstOrDefault(x => string.Equals(x.Name, secName, StringComparison.Ordinal));
            if (sec is null || sec.RawSize > c.Limits.MaxMemoryCacheBytes) continue;
            byte[] secData = Bytes(s, sec.RawOffset, sec.RawSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            int idx = secData.AsSpan().IndexOf(needle);
            if (idx >= 0 && idx + 0x17 + 4 <= secData.Length)
                return U32(secData, idx + 0x17);
        }
        return DefaultExeKey;
    }
}

// ============================================================================
// OneUp
// ============================================================================

// 19. OneUp/ArcARC.cs::ArcOpener (ARC/ONE-UP, MAGIC)
public sealed class OneUpArcArchiveFormat()
    : ClassicArchive("archive.oneup.arc", "One-up Archive", "OneUp", ".arc")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x10 || l.MaxProbeBytes < 0xC) return false;
        if (s.ReadUInt32LE(0) != 0x43524100u) return false; // "\0ARC"
        uint dataOff = s.ReadUInt32LE(4);
        int count = s.ReadInt32LE(8);
        return count > 0 && count <= l.MaxEntryCount && dataOff >= 0xC && dataOff < s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long dataOff = s.ReadUInt32LE(4);
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        long indexEnd = dataOff;
        Size(indexEnd - 12, c.Limits.MaxIndexBytes);
        Require(count * 10L <= indexEnd - 12);
        long pos = 0xC;
        byte[] nameBuf = new byte[0x100];
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(pos, 4, s.Length);
            uint nameLen = s.ReadUInt32LE(pos);
            pos += 4;
            Require(nameLen > 0 && nameLen <= 0x400 && (nameLen & 1) == 0, "Invalid One-up entry name length.");
            if (nameLen > nameBuf.Length) nameBuf = new byte[nameLen];
            Bounds(pos, nameLen + 4L, indexEnd);
            s.ReadExactlyAt(pos, nameBuf.AsSpan(0, (int)nameLen));
            string entryName = Wide.GetString(nameBuf.AsSpan(0, (int)nameLen));
            Require(Wave7Batch4Helper.IsCleanName(entryName), "Invalid One-up entry name.");
            pos += nameLen;
            uint size = s.ReadUInt32LE(pos);
            pos += 4;
            Bounds(dataOff, size, s.Length);
            items.Add(new Item(entryName, dataOff, size));
            dataOff += size;
        }
        return items;
    }
}

// ============================================================================
// Strikes
// ============================================================================

// 20. Strikes/ArcPCK.cs::PckOpener (PCK/AVG, STRUCTURAL)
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

// 21. Strikes/ImageLAG.cs::LagFormat (LAG, IMAGE)
public sealed class StrikesLagImageDecoder()
    : ClassicImage("image.strikes.lag", "Strikes LAG Image", "Strikes", ".lag")
{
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

// ============================================================================
// StudioEgo
// ============================================================================

// 22. StudioEgo/ArcEGO.cs::DatOpener (DAT/EGO/1, STRUCTURAL)
public sealed class StudioEgoDatArchiveFormat()
    : ClassicArchive("archive.ego.dat1", "Studio e.go! DAT Archive v1", "StudioEgo", ".dat")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x18 || l.MaxProbeBytes < 0x18) return false;
        long dataOffset = 4L + s.ReadUInt32LE(0);
        if (dataOffset <= 0x14 || dataOffset >= s.Length || dataOffset - 4 > l.MaxIndexBytes) return false;
        long pos = 4;
        int count = 0;
        while (pos < dataOffset)
        {
            if (pos + 0x10 > dataOffset) return false;
            uint entryLen = s.ReadUInt32LE(pos);
            if (entryLen <= 0x10 || entryLen > 0x100 || pos + entryLen > dataOffset) return false;
            // Reserved field at +4 is 0 in DAT/EGO/1 (distinguishes from DAT/EGO/0 where +4 is offset >= dataOffset).
            if (s.ReadUInt32LE(pos + 4) != 0) return false;
            long off = s.ReadUInt32LE(pos + 8);
            long size = s.ReadUInt32LE(pos + 12);
            if (off < dataOffset || off + size > s.Length) return false;
            byte[] nameBytes = Bytes(s, pos + 0x10, entryLen - 0x10, 0x100);
            if (nameBytes[^1] != 0 || !Wave7Batch4Helper.IsCleanName(Wave7Batch4Helper.ReadCString(nameBytes)))
                return false;
            pos += entryLen;
            if (++count > l.MaxEntryCount) return false;
        }
        return pos == dataOffset && count > 0;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long dataOffset = 4L + s.ReadUInt32LE(0);
        Require(dataOffset > 0x14 && dataOffset < s.Length, "Invalid Studio e.go! DAT v1 header.");
        byte[] index = Bytes(s, 4, dataOffset - 4, c.Limits.MaxIndexBytes, c.CancellationToken);
        var items = new List<Item>();
        int pos = 0;
        while (pos < index.Length)
        {
            Require(pos + 0x10 <= index.Length, "Truncated DAT v1 index.");
            uint entryLen = U32(index, pos);
            Require(entryLen > 0x10 && entryLen <= 0x100 && pos + entryLen <= index.Length, "Invalid DAT v1 entry length.");
            long off = U32(index, pos + 8);
            uint size = U32(index, pos + 12);
            string entryName = Wave7Batch4Helper.ReadCString(index.AsSpan(pos + 0x10, (int)entryLen - 0x10));
            Require(Wave7Batch4Helper.IsCleanName(entryName) && off >= dataOffset, "Invalid DAT v1 entry.");
            Bounds(off, size, s.Length);
            items.Add(new Item(entryName, off, size));
            Size(items.Count, c.Limits.MaxEntryCount);
            pos += (int)entryLen;
        }
        return items;
    }
}

// 23. StudioEgo/ArcEGO.cs::OldDatOpener (DAT/EGO/0, STRUCTURAL)
public sealed class StudioEgoOldDatArchiveFormat()
    : ClassicArchive("archive.ego.dat0", "Studio e.go! DAT Archive v0", "StudioEgo", ".dat")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x18 || l.MaxProbeBytes < 0x18) return false;
        long dataOffset = 4L + s.ReadUInt32LE(0);
        if (dataOffset <= 0x14 || dataOffset >= s.Length || dataOffset - 4 > l.MaxIndexBytes) return false;
        long pos = 4;
        int count = 0;
        while (pos < dataOffset)
        {
            if (pos + 0xC > dataOffset) return false;
            uint entryLen = s.ReadUInt32LE(pos);
            if (entryLen <= 0xC || entryLen > 0x100 || pos + entryLen > dataOffset) return false;
            long off = s.ReadUInt32LE(pos + 4);
            long size = s.ReadUInt32LE(pos + 8);
            if (off < dataOffset || off + size > s.Length) return false;
            byte[] nameBytes = Bytes(s, pos + 0xC, entryLen - 0xC, 0x100);
            if (nameBytes[^1] != 0 || !Wave7Batch4Helper.IsCleanName(Wave7Batch4Helper.ReadCString(nameBytes)))
                return false;
            pos += entryLen;
            if (++count > l.MaxEntryCount) return false;
        }
        return pos == dataOffset && count > 0;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long dataOffset = 4L + s.ReadUInt32LE(0);
        Require(dataOffset > 0x14 && dataOffset < s.Length, "Invalid Studio e.go! DAT v0 header.");
        byte[] index = Bytes(s, 4, dataOffset - 4, c.Limits.MaxIndexBytes, c.CancellationToken);
        var items = new List<Item>();
        int pos = 0;
        while (pos < index.Length)
        {
            Require(pos + 0xC <= index.Length, "Truncated DAT v0 index.");
            uint entryLen = U32(index, pos);
            Require(entryLen > 0xC && entryLen <= 0x100 && pos + entryLen <= index.Length, "Invalid DAT v0 entry length.");
            long off = U32(index, pos + 4);
            uint size = U32(index, pos + 8);
            string entryName = Wave7Batch4Helper.ReadCString(index.AsSpan(pos + 0xC, (int)entryLen - 0xC));
            Require(Wave7Batch4Helper.IsCleanName(entryName) && off >= dataOffset, "Invalid DAT v0 entry.");
            Bounds(off, size, s.Length);
            items.Add(new Item(entryName, off, size));
            Size(items.Count, c.Limits.MaxEntryCount);
            pos += (int)entryLen;
        }
        return items;
    }
}

// 24. StudioEgo/ArcPAK0.cs::Pak0Opener (PAK0/EGO, MAGIC)
public sealed class StudioEgoPak0ArchiveFormat()
    : ClassicArchive("archive.ego.pak0", "Studio e.go! PAK0 Archive", "StudioEgo", ".dat", ".pak")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x10) return false;
        if (s.ReadUInt32LE(0) != 0x304B4150u) return false; // "PAK0"
        uint dataOff = s.ReadUInt32LE(4);
        int dirCount = s.ReadInt32LE(8);
        int fileCount = s.ReadInt32LE(0xC);
        if (dataOff <= 0x14 || dataOff >= s.Length || dataOff > l.MaxIndexBytes) return false;
        if (dirCount <= 0 || dirCount > l.MaxEntryCount || fileCount <= 0 || fileCount > l.MaxEntryCount) return false;
        return 0x10L + (long)dirCount * 8L + (long)fileCount * 0x10L <= dataOff;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint dataOff = s.ReadUInt32LE(4);
        int dirCount = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        int fileCount = Size(s.ReadInt32LE(0xC), c.Limits.MaxEntryCount);
        byte[] index = Bytes(s, 0, Size(dataOff, c.Limits.MaxIndexBytes), c.Limits.MaxIndexBytes, c.CancellationToken);

        int tablePos = 0x10;
        int namePos = checked(tablePos + dirCount * 8 + fileCount * 0x10);
        Require(namePos <= index.Length, "Truncated PAK0 index.");

        string ReadNextName()
        {
            Require(namePos < index.Length, "Truncated PAK0 name table.");
            int len = index[namePos++];
            Require(namePos + len <= index.Length, "Truncated PAK0 entry name.");
            string n = Wave7Batch4Helper.ReadCString(index.AsSpan(namePos, len));
            namePos += len;
            return n;
        }

        var parents = new int[dirCount];
        var lastIdx = new int[dirCount];
        var dirNames = new string[dirCount];
        for (int i = 0; i < dirCount; i++)
        {
            parents[i] = I32(index, tablePos);
            lastIdx[i] = I32(index, tablePos + 4);
            Require(parents[i] >= -1 && parents[i] < dirCount && parents[i] != i, "Invalid PAK0 directory parent.");
            dirNames[i] = parents[i] != -1 ? ReadNextName() : string.Empty;
            tablePos += 8;
        }

        string GetDirPath(int idx)
        {
            var parts = new List<string>(2);
            var seen = new HashSet<int>();
            for (int cur = idx; parents[cur] != -1; cur = parents[cur])
            {
                Require(seen.Add(cur), "Cyclic PAK0 directory tree.");
                parts.Add(dirNames[cur]);
            }
            parts.Reverse();
            return string.Join('/', parts);
        }

        var items = new List<Item>(fileCount);
        int current = 0;
        for (int i = 0; i < dirCount; i++)
        {
            string parentDir = GetDirPath(i);
            while (current < lastIdx[i])
            {
                Require(current < fileCount && tablePos + 0x10 <= index.Length, "Invalid PAK0 file entry count.");
                string fileName = ReadNextName();
                string entryPath = string.IsNullOrEmpty(parentDir) ? fileName : $"{parentDir}/{fileName}";
                Require(Wave7Batch4Helper.IsCleanName(entryPath), "Invalid PAK0 entry name.");
                long off = U32(index, tablePos);
                uint size = U32(index, tablePos + 4);
                tablePos += 0x10;
                current++;
                Bounds(off, size, s.Length);
                bool maybeScript = size > 0x1C && Magic(s, "SCR "u8, off);
                Func<OperationContext, byte[]>? decode = maybeScript
                    ? ctx =>
                    {
                        byte[] data = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                        DecryptScript(data);
                        return data;
                    }
                    : null;
                items.Add(new Item(entryPath, off, size, size, decode));
            }
        }
        return items;
    }

    private static void DecryptScript(byte[] script)
    {
        if (script.Length <= 0x1C || !script.AsSpan(0, 4).SequenceEqual("SCR "u8)) return;
        uint version = U32(script, 4);
        uint method = U32(script, 8);
        if (version == 0 || method is not (1 or 2)) return;
        int length = I32(script, 0x10);
        if (length < 4 || 0x14L + length > script.Length) return;
        uint key = U32(script, 0xC);
        int count = length / 4;
        int pos = 0x14;
        for (int i = 0; i < count; i++, pos += 4)
        {
            if ((i & 0xFF) == 0)
                key = method == 1 ? (key == 0 ? 1u : 0u) : ~key;
            key += 0x7654321u;
            BinaryPrimitives.WriteUInt32LittleEndian(script.AsSpan(pos, 4), U32(script, pos) ^ key);
        }
    }
}

// 25. StudioEgo/ImageANT.cs::AntFormat (ANT, IMAGE)
public sealed class StudioEgoAntImageDecoder()
    : ClassicImage("image.ego.ant", "Studio e.go! ANT Bitmap", "StudioEgo", ".ant")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x18 || l.MaxProbeBytes < 0x18) return false;
        if (s.ReadUInt32LE(0) != 0x49544E41u) return false; // "ANTI"
        uint w = s.ReadUInt32LE(0xC);
        uint h = s.ReadUInt32LE(0x10);
        if (w == 0 || h == 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        return (long)w * h * 4 <= l.MaxDecodedImageBytes;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = Size(s.ReadUInt32LE(0xC), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(0x10), c.Limits.MaxImageDimension);
        int rgbaLen = Pixels(w, h, c.Limits);
        byte[] data = Bytes(s, 0x18, s.Length - 0x18, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba = new byte[rgbaLen];
        int src = 0, dst = 0;
        for (int y = 0; y < h; y++)
        {
            while (dst < rgbaLen)
            {
                Require(src < data.Length, "Truncated ANT row.");
                byte a = data[src++];
                if (a == 0)
                {
                    Require(src < data.Length, "Truncated ANT RLE stream.");
                    byte count = data[src++];
                    if (count == 0) break;
                    Require(dst + count * 4 <= rgbaLen);
                    dst += count * 4;
                }
                else
                {
                    Require(src + 3 <= data.Length && dst + 4 <= rgbaLen, "Truncated ANT pixel data.");
                    rgba[dst] = data[src + 2];
                    rgba[dst + 1] = data[src + 1];
                    rgba[dst + 2] = data[src];
                    rgba[dst + 3] = a;
                    src += 3;
                    dst += 4;
                }
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

// ============================================================================
// SysD
// ============================================================================

// 26. SysD/ArcDPK.cs::DpkOpener (DPK/SYSD, STRUCTURAL)
public sealed class SysDDpkArchiveFormat()
    : ClassicArchive("archive.sysd.dpk", "SYSD DPK Archive", "SysD", ".dpk")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 8 + 0x14 || l.MaxProbeBytes < 8) return false;
        if (!Magic(s, "PA"u8)) return false;
        int count = s.ReadInt16LE(2);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        if (s.ReadUInt32LE(4) != (ulong)s.Length) return false;
        long indexBytes = (long)count * 0x14L;
        if (indexBytes > l.MaxIndexBytes || 8L + indexBytes > s.Length) return false;
        if (l.MaxProbeBytes < 28) return false;
        byte[] table = Bytes(s, 8, 20, l.MaxIndexBytes);
        return Wave7Batch4Helper.IsCleanName(Wave7Batch4Helper.ReadCString(table.AsSpan(0, 16))) &&
            8L + indexBytes + U32(table, 16) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt16LE(2), c.Limits.MaxEntryCount);
        long indexBytes = Size((long)count * 0x14L, c.Limits.MaxIndexBytes);
        byte[] table = Bytes(s, 8, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        long dataOff = 8L + indexBytes;
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x14;
            string entryName = Wave7Batch4Helper.ReadCString(table.AsSpan(p, 0x10));
            Require(Wave7Batch4Helper.IsCleanName(entryName), "Invalid SYSD DPK entry name.");
            uint size = U32(table, p + 0x10);
            Bounds(dataOff, size, s.Length);
            items.Add(new Item(entryName, dataOff, size));
            dataOff += size;
        }
        return items;
    }
}

// 27. SysD/AudioDWV.cs::DwvAudio (DWV, AUDIO)
public sealed class SysDDwvAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.sysd.dwv";
    public string DisplayName => "SYSD DWV Audio";
    public string EngineFamily => "SysD";
    public IReadOnlyList<string> KnownExtensions => [".dwv"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length < 0x1C || limits.MaxProbeBytes < 0x1C) return FormatProbeResult.NoMatch(FormatId);
            if (!Magic(source, "DW"u8) || source.ReadUInt32LE(4) != (ulong)source.Length)
                return FormatProbeResult.NoMatch(FormatId);
            int channels = source.ReadUInt16LE(0xA);
            uint sampleRate = source.ReadUInt32LE(0xC);
            uint avgBytes = source.ReadUInt32LE(0x10);
            uint pcmSize = source.ReadUInt32LE(0x18);
            if (channels is < 1 or > 8 || sampleRate == 0 || avgBytes == 0)
                return FormatProbeResult.NoMatch(FormatId);
            if (0x1CL + pcmSize > source.Length)
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.95, ["SYSD DWV audio header"]);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return FormatProbeResult.NoMatch(FormatId);
        }
    }

    public ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(source.Length >= 0x1C && Magic(source, "DW"u8) && source.ReadUInt32LE(4) == (ulong)source.Length,
                "Invalid DWV header.");
            byte[] hdr = Bytes(source, 0, 0x1C, 0x1C);
            int formatTag = U16(hdr, 8);
            int channels = U16(hdr, 0xA);
            uint sampleRate = U32(hdr, 0xC);
            uint avgBytes = U32(hdr, 0x10);
            uint pcmSize = U32(hdr, 0x18);
            if (formatTag != 1)
                throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported DWV format tag: {formatTag}.");
            Require(channels is >= 1 and <= 8 && sampleRate > 0 && avgBytes > 0, "Invalid DWV audio parameters.");
            long bits = (long)avgBytes * 8 / sampleRate / channels;
            Require(bits is 8 or 16 or 24 or 32 && avgBytes == sampleRate * bits * channels / 8 && pcmSize % (bits * channels / 8) == 0, "Invalid DWV PCM stream.");
            byte[] pcm = Bytes(source, 0x1C, pcmSize, context.Limits.MaxMemoryCacheBytes, context.CancellationToken);
            byte[] wav = ClassicWavHelper.CreatePcmWav(pcm, sampleRate, channels, (int)bits, context.Limits.MaxMemoryCacheBytes);
            return ValueTask.FromResult(Result<DecodedAudio>.Ok(
                new DecodedAudio(wav, "wav", (int)sampleRate, channels, (int)bits, ".wav")));
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<DecodedAudio>(ex, virtualName));
        }
    }
}

// 28. SysD/ImageDBM.cs::DbmFormat (DBM, IMAGE)
public sealed class SysDDbmImageDecoder()
    : ClassicImage("image.sysd.dbm", "SYSD DBM Bitmap", "SysD", ".dbm")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x21 || l.MaxProbeBytes < 0x18) return false;
        uint sig = s.ReadUInt32LE(0) & 0x00FFFFFFu;
        if (sig is not (0x004D44u or 0x014D44u or 0x044D44u)) return false;
        if (s.ReadUInt32LE(4) != (ulong)s.Length) return false;
        int w = s.ReadUInt16LE(0xA);
        int h = s.ReadUInt16LE(0xC);
        if (w <= 0 || h <= 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        return (long)w * h * 4 <= l.MaxDecodedImageBytes;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = Size(s.ReadUInt16LE(0xA), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt16LE(0xC), c.Limits.MaxImageDimension);
        Pixels(w, h, c.Limits);
        bool isPacked = s.ReadUInt8(0x18) != 0;
        int packedSize = s.ReadInt32LE(0x19) - 9;
        int unpackedSize = Size(s.ReadInt32LE(0x1D), c.Limits.MaxMemoryCacheBytes);
        int stride = checked(w * 3);
        Require(unpackedSize >= (long)stride * h, "DBM unpacked size is smaller than image dimensions.");
        byte[] pixels;
        if (isPacked)
        {
            Require(packedSize >= 0, "Invalid DBM packed size.");
            byte[] packed = Bytes(s, 0x21, packedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            pixels = Wave2.Lzss(packed, unpackedSize, 0, 0xFEE, c.CancellationToken);
        }
        else
        {
            pixels = Bytes(s, 0x21, unpackedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        }
        byte[] rgba = Wave7Batch4Helper.PixelsToRgba(pixels, w, h, 24, stride, hasAlpha: false, flipped: true);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
