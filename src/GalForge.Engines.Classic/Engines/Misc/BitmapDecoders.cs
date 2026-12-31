// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// EGN LZSS-compressed BMP (STRUCTURAL - bitwise-inverted header)
public sealed class EgnImageDecoder()
    : ClassicImage("image.unknown.egn", "EGN Compressed BMP", "Generic", ".egn")
{
    private static readonly byte[] ShiftTable =
    [
        0x0C, 0x03, 0x0B, 0x03, 0x0A, 0x03, 0x09, 0x03, 0x06, 0x03, 0x05, 0x03, 0x06, 0x02, 0x05, 0x02,
        0x08, 0x04, 0x07, 0x04, 0x80, 0x40, 0x20, 0x10, 0x08, 0x04, 0x02, 0x01, 0x00, 0x00, 0x00, 0x00
    ];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 12 || l.MaxProbeBytes < 8) return false;
        if (!TryParseHeader(s, l, out int mode, out int flag, out int dataOffset, out int unpackedSize))
            return false;
        if (mode != 0 || flag >= 10) return false;
        try
        {
            byte[] packed = s.ReadBytesAt(dataOffset, (int)Math.Min(s.Length - dataOffset, 256));
            byte[] head = UnpackV0(packed, 0x36, flag, allowTruncated: false, default);
            return Wave6Batch1Helper.IsValidBmpHeader(head, unpackedSize, l);
        }
        catch (Exception ex) when (BadInput(ex)) { return false; }
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryParseHeader(s, c.Limits, out int mode, out int flag, out int dataOffset, out int unpackedSize),
            "Invalid EGN header.");
        if (mode != 0)
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported EGN compression mode {mode}.");
        Require(flag < 10, "Invalid EGN shift table index.");
        int outLen = Size(unpackedSize, c.Limits.MaxMemoryCacheBytes);
        byte[] packed = Bytes(s, dataOffset, s.Length - dataOffset, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] bmp = UnpackV0(packed, outLen, flag, allowTruncated: false, c.CancellationToken);
        var (w, h, rgba) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private static bool TryParseHeader(IBinarySource s, ResourceLimits l,
        out int mode, out int flag, out int dataOffset, out int unpackedSize)
    {
        mode = 0; flag = 0; dataOffset = 0; unpackedSize = 0;
        int sig = ~s.ReadInt32LE(0);
        mode = (sig & 0x70) >> 4;
        if ((mode & 4) != 0) return false;
        flag = sig & 0x0F;
        if ((sig & 0x80) != 0)
        {
            dataOffset = 4;
            unpackedSize = BinaryPrimitives.ReverseEndianness(sig) & 0xFFFFFF;
        }
        else
        {
            dataOffset = 8;
            unpackedSize = BinaryPrimitives.ReverseEndianness(s.ReadInt32LE(4));
        }
        return unpackedSize >= 0x36 && unpackedSize <= Math.Min(0xFFFFFF, l.MaxMemoryCacheBytes) && dataOffset < s.Length;
    }

    private static byte[] UnpackV0(byte[] input, int outLen, int flag, bool allowTruncated, CancellationToken ct)
    {
        int countShift = ShiftTable[2 * flag];
        int offsetMask = (1 << countShift) - 1;
        int baseOffset = ShiftTable[2 * flag + 1];
        byte[] output = new byte[outLen];
        int src = 0, dst = 0;
        byte ctl = 0, mask = 0;
        while (dst < outLen)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            mask >>= 1;
            if (mask == 0)
            {
                if (src >= input.Length) { Require(allowTruncated, "Truncated EGN stream."); break; }
                ctl = input[src++];
                mask = 0x80;
            }
            if ((mask & ctl) != 0)
            {
                if (src >= input.Length) { Require(allowTruncated, "Truncated EGN literal."); break; }
                output[dst++] = input[src++];
            }
            else
            {
                if (src + 2 > input.Length) { Require(allowTruncated, "Truncated EGN back-reference."); break; }
                ushort pair = BinaryPrimitives.ReadUInt16BigEndian(input.AsSpan(src, 2));
                src += 2;
                int count = baseOffset + (pair >> countShift);
                int copyFrom = dst - (pair & offsetMask);
                while (count-- > 0 && dst < outLen)
                {
                    output[dst++] = copyFrom >= 0 ? output[copyFrom] : (byte)0;
                    copyFrom++;
                }
            }
        }
        return output;
    }
}

// SZDD LZ-compressed bitmap (MAGIC)
public sealed class SzddBitmapImageDecoder()
    : ClassicImage("image.lz.szdd", "SZDD Compressed BMP", "Generic", ".bm_", ".gpp", ".meh", ".gr_")
{
    private static ReadOnlySpan<byte> SzddMagic => [0x53, 0x5A, 0x44, 0x44, 0x88, 0xF0, 0x27, 0x33];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(SzddMagic);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x14 || l.MaxProbeBytes < 14 || !Magic(s, SzddMagic)) return false;
        if (s.ReadUInt8(8) != (byte)'A') return false;
        long unpacked = s.ReadUInt32LE(10);
        if (unpacked < 54 || unpacked > l.MaxMemoryCacheBytes) return false;
        byte[] packed = s.ReadBytesAt(14, (int)Math.Min(s.Length - 14, 256));
        byte[] head = Wave6Batch1Helper.UnpackLzssPrefix(packed, 54, 0x20, 0xFF0);
        return Wave6Batch1Helper.IsValidBmpHeader(head, unpacked, l);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int unpacked = Size(s.ReadUInt32LE(10), c.Limits.MaxMemoryCacheBytes);
        byte[] packed = Bytes(s, 14, s.Length - 14, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] bmp = Wave6Batch1Helper.UnpackLzssFlexible(packed, unpacked, 0x20, 0xFF0, c.CancellationToken);
        var (w, h, rgba) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

// LZSS-compressed BMP (MAGIC)
public sealed class LzsBitmapImageDecoder()
    : ClassicImage("image.misc.lzs", "LZS Compressed BMP", "Generic", ".lzs")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("LZSS"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x46 || l.MaxProbeBytes < 0x10 || !Magic(s, "LZSS"u8)) return false;
        bool compressed = (s.ReadUInt8(12) & 7) != 0;
        int unpacked = s.ReadInt32LE(8);
        if (unpacked < 0x42 || unpacked > l.MaxMemoryCacheBytes) return false;
        try
        {
            byte[] bmpHead;
            if (compressed)
            {
                byte[] packed = s.ReadBytesAt(0x10, (int)Math.Min(s.Length - 0x10, 256));
                byte[] unpackedHead = Decompress(packed, 0x42, default);
                bmpHead = unpackedHead[12..];
            }
            else
            {
                if (s.Length < 0x1C + 54) return false;
                bmpHead = s.ReadBytesAt(0x1C, 54);
            }
            return Wave6Batch1Helper.IsValidBmpHeader(bmpHead, unpacked - 12, l);
        }
        catch (Exception ex) when (BadInput(ex)) { return false; }
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        bool compressed = (s.ReadUInt8(12) & 7) != 0;
        byte[] bmp;
        if (compressed)
        {
            int unpacked = Size(s.ReadInt32LE(8), c.Limits.MaxMemoryCacheBytes);
            Require(unpacked > 12, "Invalid LZS unpacked size.");
            byte[] packed = Bytes(s, 0x10, s.Length - 0x10, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            byte[] raw = Decompress(packed, unpacked, c.CancellationToken);
            bmp = raw[12..];
        }
        else
        {
            Require(s.Length > 0x1C, "Truncated uncompressed LZS bitmap.");
            bmp = Bytes(s, 0x1C, s.Length - 0x1C, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        }
        var (w, h, rgba) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private static byte[] Decompress(byte[] input, int outLen, CancellationToken ct)
    {
        byte[] output = new byte[outLen];
        int src = 0, dst = 0, bitMask = 0;
        byte ctl = 0;
        while (dst < outLen)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            bitMask >>= 1;
            if (bitMask == 0)
            {
                Require(src < input.Length, "Truncated LZS control byte.");
                ctl = input[src++];
                bitMask = 0x80;
            }
            if ((bitMask & ctl) != 0)
            {
                Require(src < input.Length, "Truncated LZS literal byte.");
                output[dst++] = input[src++];
            }
            else
            {
                Require(src + 2 <= input.Length, "Truncated LZS token.");
                int next = U16(input, src);
                src += 2;
                int offset = next >> 4;
                int count = next & 0x0F;
                if (offset == 0)
                {
                    if (count == 0x0F)
                    {
                        Require(src < input.Length, "Truncated LZS literal run length.");
                        count = input[src++] + 0x1F;
                    }
                    else
                    {
                        count += 0x10;
                    }
                    count = Math.Min(count, outLen - dst);
                    Require(src + count <= input.Length, "Truncated LZS literal run.");
                    Buffer.BlockCopy(input, src, output, dst, count);
                    src += count;
                }
                else
                {
                    if (count == 0x0F)
                    {
                        Require(src < input.Length, "Truncated LZS match length.");
                        count = input[src++] + 0x12;
                    }
                    else
                    {
                        count += 3;
                    }
                    count = Math.Min(count, outLen - dst);
                    Wave6Batch1Helper.CopyOverlapped(output, dst - offset, dst, count);
                }
                dst += count;
            }
        }
        return output;
    }
}

// Obfuscated BMP (MB/MC/MK/CL/XX prefix) (STRUCTURAL)
public sealed class MbObfuscatedBitmapImageDecoder()
    : ClassicImage("image.misc.mb", "Obfuscated Bitmap (MB)", "Generic", ".bmp", ".gra", ".xxx")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 54 || l.MaxProbeBytes < 54) return false;
        byte[] head = s.ReadBytesAt(0, 54);
        bool validPrefix = (head[0], head[1]) is
            ((byte)'M', (byte)'B') or
            ((byte)'M', (byte)'C') or
            ((byte)'M', (byte)'K') or
            ((byte)'C', (byte)'L') or
            ((byte)'X', (byte)'X');
        if (!validPrefix) return false;
        head[0] = (byte)'B';
        head[1] = (byte)'M';
        return Wave6Batch1Helper.IsValidBmpHeader(head, s.Length, l);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] bmp = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        var (w, h, rgba) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

// Sprite PIC modified BMP (MAGIC)
public sealed class SpritePicImageDecoder()
    : ClassicImage("image.sprite.pic", "Sprite PIC Bitmap", "Sprite", ".pic")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("PIC\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 54 || l.MaxProbeBytes < 54 || !Magic(s, "PIC\0"u8)) return false;
        byte[] head = s.ReadBytesAt(0, 54);
        head[0] = (byte)'B';
        head[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(2, 4), (uint)s.Length);
        head[6] = head[7] = head[8] = head[9] = 0;
        return Wave6Batch1Helper.IsValidBmpHeader(head, s.Length, l);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] bmp = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(2, 4), (uint)bmp.Length);
        bmp[6] = bmp[7] = bmp[8] = bmp[9] = 0;
        var (w, h, rgba) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

// PTI custom BMP (STRUCTURAL - shifted DIB header with 2 zero bytes at 0x0E)
public sealed class PtiCustomBitmapImageDecoder()
    : ClassicImage("image.misc.pti", "PTI Custom BMP", "Generic", ".pti")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x38 || l.MaxProbeBytes < 0x38) return false;
        byte[] raw = s.ReadBytesAt(0, 0x38);
        if (raw[0] != (byte)'B' || raw[1] != (byte)'M' || U16(raw, 0x0E) != 0 || U32(raw, 0x10) != 0x28)
            return false;
        byte[] patched = new byte[0x36];
        Buffer.BlockCopy(raw, 0, patched, 0, 0x0E);
        Buffer.BlockCopy(raw, 0x10, patched, 0x0E, 0x28);
        return Wave6Batch1Helper.IsValidBmpHeader(patched, s.Length - 2, l, checkReservedZero: false);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] raw = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        Require(raw.Length >= 0x38 && raw[0] == (byte)'B' && raw[1] == (byte)'M' &&
                U16(raw, 0x0E) == 0 && U32(raw, 0x10) == 0x28, "Invalid PTI header.");
        int w = I32(raw, 0x14);
        int h = Math.Abs(I32(raw, 0x18));
        int bpp = U16(raw, 0x1E);
        int payloadLen = raw.Length - 0x38;
        bool padTwo = bpp == 24 && (long)payloadLen + 2 == (long)w * h * 3;
        int finalPayload = padTwo ? payloadLen + 2 : payloadLen;
        byte[] bmp = new byte[checked(finalPayload + 0x36)];
        Buffer.BlockCopy(raw, 0, bmp, 0, 0x0E);
        Buffer.BlockCopy(raw, 0x10, bmp, 0x0E, 0x28 + payloadLen);
        if (padTwo) { bmp[^2] = 0xFF; bmp[^1] = 0xFF; }
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(2, 4), checked((uint)bmp.Length));
        var (dw, dh, rgba) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(dw, dh, rgba)]));
    }
}

// PNX single-byte XORed PNG (STRUCTURAL - rejects unencrypted PNG key == 0)
public sealed class PnxXorPngImageDecoder()
    : ClassicImage("image.misc.pnx", "PNX XOR PNG", "Generic", ".pnx")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 33 || l.MaxProbeBytes < 24) return false;
        byte[] head = s.ReadBytesAt(0, 24);
        byte key = (byte)(head[0] ^ 0x89);
        if (key == 0) return false;
        for (int i = 0; i < head.Length; i++) head[i] ^= key;
        return Wave6Batch1Helper.IsValidPngHeader(head, l);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] data = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte key = (byte)(data[0] ^ 0x89);
        Require(key != 0, "Unencrypted PNG is not PNX.");
        for (int i = 0; i < data.Length; i++) data[i] ^= key;
        var (w, h, rgba) = SkiaImageRgba.Decode(data, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

// PSM obfuscated PNG (MAGIC: 0xED 'PNG')
public sealed class PsmObfuscatedPngImageDecoder()
    : ClassicImage("image.misc.psm", "PSM Obfuscated PNG", "Generic", ".psm")
{
    private static ReadOnlySpan<byte> PsmMagic => [0xED, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 33 || l.MaxProbeBytes < 24 || !Magic(s, PsmMagic)) return false;
        byte[] head = s.ReadBytesAt(0, 24);
        head[0] = 0x89;
        return Wave6Batch1Helper.IsValidPngHeader(head, l);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] data = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        data[0] = 0x89;
        var (w, h, rgba) = SkiaImageRgba.Decode(data, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
