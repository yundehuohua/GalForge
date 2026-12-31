// Format references (MIT): GARbro-Mod ArcFormats/WildBug/AudioWWA.cs & ImageWBM.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed record WpxSection(int DataFormat, int Offset, int UnpackedSize, int PackedSize)
{
    internal static WpxSection? Find(ReadOnlySpan<byte> header, byte id, int count, int dirSize)
    {
        int ptr = 0;
        for (int n = 0; n < count && ptr + 16 <= header.Length; n++, ptr += dirSize)
        {
            if (header[ptr] == id)
            {
                return new WpxSection(
                    header[ptr + 1],
                    I32(header, ptr + 4),
                    I32(header, ptr + 8),
                    I32(header, ptr + 12));
            }
        }
        return null;
    }
}

internal abstract class WpxDecoderBase
{
    private readonly IBinarySource _source;
    private readonly int _startPos;
    private readonly int _packedSize;
    protected readonly byte[] Output;
    protected readonly byte[] Buffer = new byte[0x8000];
    protected int Current;
    protected int Available;
    protected int Remaining;
    protected byte Bits;
    protected int BitCount;
    protected readonly CancellationToken Ct;

    protected int PackedSize => _packedSize;

    protected WpxDecoderBase(IBinarySource source, WpxSection section, long maxBytes, CancellationToken ct)
    {
        Require(section.Offset >= 0 && section.UnpackedSize > 0 && section.PackedSize >= 0,
            "Invalid WPX section bounds.");
        Bounds(section.Offset, section.PackedSize, source.Length);
        int outLen = Size(section.UnpackedSize, maxBytes);
        _source = source;
        _startPos = section.Offset;
        _packedSize = section.PackedSize;
        Output = new byte[outLen];
        Ct = ct;
        ResetInput();
    }

    protected void ResetInput()
    {
        _pos = _startPos;
        Remaining = _packedSize;
        Current = 0;
        Available = 0;
        Bits = 0;
        BitCount = 0;
    }

    private long _pos;

    protected int FillBuffer()
    {
        if (Remaining <= 0) return 0;
        int size = (int)Math.Min(Remaining, Math.Min(Buffer.Length, _source.Length - _pos));
        if (size <= 0) return 0;
        Remaining -= size;
        _source.ReadExactlyAt(_pos, Buffer.AsSpan(0, size));
        _pos += size;
        return size;
    }

    protected byte[] ReadUncompressed()
    {
        Bounds(_startPos, Output.Length, _source.Length);
        _source.ReadExactlyAt(_startPos, Output);
        return Output;
    }

    protected static byte[] BuildTable()
    {
        byte[] table = new byte[0x100 * 0x100];
        for (int i = 0; i < 0x100; i++)
        {
            byte v = unchecked((byte)(-1 - i));
            int row = i * 0x100;
            for (int j = 0; j < 0x100; j++)
                table[row + j] = v--;
        }
        return table;
    }

    protected bool FillRefTable(byte[] table, int src)
    {
        if (Current >= Available || src + 128 > Available) return false;
        Bits = Buffer[Current++];
        BitCount = 8;
        for (int n = 0; n < 0x100;)
        {
            byte packed = Buffer[src++];
            for (int half = 0; half < 2; half++)
            {
                byte len = (byte)(packed & 0xF);
                if (len != 0)
                {
                    int code = 0;
                    for (int i = len; i != 0; i--)
                    {
                        if (BitCount == 0)
                        {
                            if (Current >= Available)
                                return false;
                            Bits = Buffer[Current++];
                            BitCount = 8;
                        }
                        int bit = Bits >> 7;
                        Bits <<= 1;
                        BitCount--;
                        code = (code << 1) | bit;
                    }
                    if (len != 15) code <<= 15 - len;
                    if ((uint)code >= 0x8000u) return false;
                    table[2 * code] = len;
                    table[2 * code + 1] = (byte)n;
                }
                n++;
                packed >>= 4;
            }
        }
        return true;
    }

    protected byte ReadNext()
    {
        if (Current >= Available)
        {
            Available = FillBuffer();
            Require(Available > 0, "Unexpected end of WPX stream.");
            Current = 0;
        }
        return Buffer[Current++];
    }

    protected int GetNextBit()
    {
        if (BitCount == 0)
        {
            Bits = ReadNext();
            BitCount = 8;
        }
        int bit = Bits >> 7;
        Bits <<= 1;
        BitCount--;
        return bit;
    }

    protected int ReadCount()
    {
        int n = 1;
        while (GetNextBit() == 0)
        {
            n++;
            Require(n <= 24, "WPX length code overflow.");
        }
        int count = 1;
        for (int i = 0; i < n; i++)
            count = (count << 1) | GetNextBit();
        return count - 1;
    }
}

internal sealed class WildBugWwaAudio()
    : ClassicFormat("audio.wildbug.wwa", "WildBug WWA", "WildBug", ".wwa"), IAudioDecoder
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("WPX\x1A"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x10 || !Magic(s, [0x57, 0x50, 0x58, 0x1A, (byte)'W', (byte)'A', (byte)'V']))
            return false;
        int ver = s.ReadUInt8(0x0C);
        int count = s.ReadUInt8(0x0E);
        int dirSize = s.ReadUInt8(0x0F);
        return ver == 1 && count > 0 && dirSize >= 16 &&
               0x10L + (long)count * dirSize <= s.Length;
    }

    public ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource s, OperationContext c)
    {
        try
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, s, c.Limits), "Invalid WildBug WWA header.");
            int count = s.ReadUInt8(0x0E);
            int dirSize = s.ReadUInt8(0x0F);
            byte[] index = Bytes(s, 0x10, checked((long)count * dirSize), c.Limits.MaxIndexBytes);

            var fmtSec = WpxSection.Find(index, 0x20, count, dirSize);
            Require(fmtSec is not null && fmtSec.UnpackedSize >= 0x10 && fmtSec.DataFormat == 0x80,
                "Invalid WWA fmt section.");
            long max = Math.Min(c.Limits.MaxMemoryCacheBytes, c.Limits.MaxExtractionBytes);
            byte[] fmt = Bytes(s, fmtSec!.Offset, fmtSec.UnpackedSize, Math.Min(max, c.Limits.MaxMetadataBytes));

            var dataSec = WpxSection.Find(index, 0x21, count, dirSize);
            Require(dataSec is not null, "Missing WWA data section.");
            var reader = new WwaReader(s, dataSec!, max, c.CancellationToken);
            byte[] data = reader.Unpack(dataSec!.DataFormat);

            int totalSize = Size(20L + fmt.Length + data.Length + 8L, max);
            byte[] wav = new byte[totalSize];
            "RIFF"u8.CopyTo(wav);
            BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4, 4), totalSize - 8);
            "WAVEfmt "u8.CopyTo(wav.AsSpan(8, 8));
            BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16, 4), fmt.Length);
            System.Buffer.BlockCopy(fmt, 0, wav, 20, fmt.Length);
            int dataOff = 20 + fmt.Length;
            "data"u8.CopyTo(wav.AsSpan(dataOff, 4));
            BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(dataOff + 4, 4), data.Length);
            System.Buffer.BlockCopy(data, 0, wav, dataOff + 8, data.Length);

            int channels = U16(fmt, 2);
            int sampleRate = I32(fmt, 4);
            int bits = U16(fmt, 14);
            return ValueTask.FromResult(Result<DecodedAudio>.Ok(
                new DecodedAudio(wav, "wav", sampleRate, channels, bits, ".wav")));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<DecodedAudio>(ex, virtualName));
        }
    }

    private sealed class WwaReader(IBinarySource source, WpxSection section, long maxBytes, CancellationToken ct)
        : WpxDecoderBase(source, section, maxBytes, ct)
    {
        internal byte[] Unpack(int flags)
        {
            if ((flags & 0x80) == 0 && PackedSize != 0)
            {
                if ((flags & 8) != 0)
                {
                    if ((flags & 4) == 0 && (flags & 2) != 0)
                        return UnpackVb();
                    throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported WWA flags 0x{flags:X2}.");
                }
                if ((flags & 4) == 0 && (flags & 2) != 0)
                    return UnpackV2();
                throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported WWA flags 0x{flags:X2}.");
            }
            return ReadUncompressed();
        }

        private byte[] UnpackV2() => UnpackHuffLz(allowWordOffset: true);
        private byte[] UnpackVb() => UnpackHuffLz(allowWordOffset: false);

        private byte[] UnpackHuffLz(bool allowWordOffset)
        {
            Available = FillBuffer();
            Require(Available >= 4 + 0x80, "Truncated WWA Huffman header.");
            Output[0] = Buffer[0];
            int dst = 1;
            int remaining = Output.Length - 1;
            Current = 4 + 128;

            byte[] refTable = new byte[0x10000];
            Require(FillRefTable(refTable, 4), "Invalid WWA Huffman table.");
            while (remaining > 0)
            {
                if ((dst & 0xFFFF) == 0) Ct.ThrowIfCancellationRequested();
                while (GetNextBit() != 0)
                {
                    int len = 0;
                    int code = 0;
                    int mask = 16384;
                    while (true)
                    {
                        len++;
                        if (GetNextBit() != 0) code |= mask;
                        if (refTable[2 * code] == len) break;
                        mask >>= 1;
                        Require(mask != 0, "Invalid WWA Huffman code.");
                    }
                    Output[dst++] = refTable[2 * code + 1];
                    if (--remaining == 0) return Output;
                }
                int offset;
                int count = 2;
                if (allowWordOffset)
                {
                    if (GetNextBit() != 0)
                    {
                        offset = ReadNext();
                    }
                    else
                    {
                        offset = ReadNext() | (ReadNext() << 8);
                        count = 3;
                    }
                }
                else
                {
                    offset = ReadNext();
                }
                if (GetNextBit() == 0) count += ReadCount();
                Require(remaining >= count, "WWA output overflow.");
                Wave7Batch1Helper.CopyOverlapped(Output, dst - offset - 1, dst, count);
                dst += count;
                remaining -= count;
            }
            return Output;
        }
    }
}

internal sealed class WildBugWbmImage()
    : ClassicImage("image.wildbug.wbm", "WildBug WBM Image", "WildBug", ".wbm")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("WPX\x1A"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x10 || !Magic(s, [0x57, 0x50, 0x58, 0x1A, (byte)'B', (byte)'M', (byte)'P']))
            return false;
        int ver = s.ReadUInt8(0x0C);
        int count = s.ReadUInt8(0x0E);
        int dirSize = s.ReadUInt8(0x0F);
        if (ver != 1 || count == 0 || dirSize < 16) return false;
        long dirBytes = (long)count * dirSize;
        if (0x10L + dirBytes > s.Length) return false;
        if (0x10L + dirBytes > l.MaxProbeBytes) return true;
        byte[] dir = s.ReadBytesAt(0x10, (int)dirBytes);
        var infoSec = WpxSection.Find(dir, 0x10, count, dirSize);
        if (infoSec is null || infoSec.Offset < 0 || infoSec.UnpackedSize < 0x10 ||
            infoSec.Offset + (long)infoSec.UnpackedSize > s.Length)
            return false;
        if (infoSec.Offset + 16L <= l.MaxProbeBytes)
        {
            byte[] data = s.ReadBytesAt(infoSec.Offset, 0x10);
            int w = U16(data, 4);
            int h = U16(data, 6);
            int bpp = data[0x0C];
            if (w <= 0 || h <= 0 || bpp is not (8 or 16 or 24 or 32)) return false;
            return w <= l.MaxImageDimension && h <= l.MaxImageDimension &&
                   (long)w * h * 4 <= l.MaxDecodedImageBytes;
        }
        return true;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int count = s.ReadUInt8(0x0E);
        int dirSize = s.ReadUInt8(0x0F);
        byte[] dir = Bytes(s, 0x10, checked((long)count * dirSize), c.Limits.MaxIndexBytes);

        var infoSec = WpxSection.Find(dir, 0x10, count, dirSize);
        Require(infoSec is not null && infoSec.UnpackedSize >= 0x10, "Missing WBM info section.");
        byte[] info = Bytes(s, infoSec!.Offset, infoSec.UnpackedSize, c.Limits.MaxMetadataBytes);
        int w = U16(info, 4);
        int h = U16(info, 6);
        int bpp = info[0x0C];
        int rgbaLen = Pixels(w, h, c.Limits);
        int pixelSize = bpp switch
        {
            8 => 1,
            16 => 2,
            24 => 3,
            32 => 4,
            _ => throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported WBM bit depth {bpp}.")
        };

        var pixSec = WpxSection.Find(dir, 0x11, count, dirSize);
        Require(pixSec is not null, "Missing WBM pixel section.");
        int stride = (checked(w * pixelSize) + 3) & ~3;
        long max = Math.Min(c.Limits.MaxMemoryCacheBytes, c.Limits.MaxExtractionBytes);
        byte[] pixels = new WbmReader(s, pixSec!, max, c.CancellationToken).Unpack(stride, pixelSize, pixSec!.DataFormat);
        Require(pixels.Length >= checked((long)stride * h), "Truncated WBM pixel buffer.");

        if (bpp == 8)
        {
            var palSec = WpxSection.Find(dir, 0x12, count, dirSize);
            if (palSec is null)
                return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h,
                    ClassicWave4Helper.Gray8ToRgba(pixels, w, h, stride))]));
            byte[] palData = new WbmReader(s, palSec, max, c.CancellationToken).Unpack(48, 3, palSec.DataFormat);
            int colors = Math.Min(palData.Length / 3, 256);
            byte[] rgba8 = new byte[rgbaLen];
            for (int y = 0; y < h; y++)
            {
                if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                int sr = y * stride;
                int dr = y * w * 4;
                for (int x = 0; x < w; x++)
                {
                    int idx = pixels[sr + x];
                    int dp = dr + x * 4;
                    if (idx < colors)
                    {
                        int pp = idx * 3;
                        rgba8[dp] = palData[pp];
                        rgba8[dp + 1] = palData[pp + 1];
                        rgba8[dp + 2] = palData[pp + 2];
                    }
                    rgba8[dp + 3] = 255;
                }
            }
            return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba8)]));
        }

        if (bpp == 16)
        {
            return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h,
                Wave7Batch1Helper.Bgr555ToRgba(pixels, w, h, stride))]));
        }

        byte[]? alpha = null;
        int alphaStride = (w + 3) & ~3;
        var alphaSec = WpxSection.Find(dir, 0x13, count, dirSize);
        if (alphaSec is not null)
        {
            try
            {
                alpha = new WbmReader(s, alphaSec, max, c.CancellationToken).Unpack(alphaStride, 1, alphaSec.DataFormat);
            }
            catch (OperationCanceledException) { throw; }
            catch { alpha = null; }
        }

        byte[] rgba = new byte[rgbaLen];
        for (int y = 0; y < h; y++)
        {
            if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int sr = y * stride;
            int ar = y * alphaStride;
            int dr = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int sp = sr + x * pixelSize;
                int dp = dr + x * 4;
                rgba[dp] = pixels[sp + 2];
                rgba[dp + 1] = pixels[sp + 1];
                rgba[dp + 2] = pixels[sp];
                rgba[dp + 3] = alpha is not null && ar + x < alpha.Length ? alpha[ar + x] : (byte)255;
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private sealed class WbmReader(IBinarySource source, WpxSection section, long maxBytes, CancellationToken ct)
        : WpxDecoderBase(source, section, maxBytes, ct)
    {
        private int _version;
        private int _condition;

        private static void GenerateOffsetTableV1(int[] table, int stride, int pixelSize)
        {
            table[4] = pixelSize;
            table[2] = 2 * pixelSize;
            table[5] = 3 * pixelSize;
            if (5 * pixelSize < stride)
            {
                table[6] = stride - pixelSize;
                table[0] = stride;
                table[7] = pixelSize + stride;
                table[3] = 2 * pixelSize + stride;
                table[1] = 2 * stride;
            }
            else
            {
                table[6] = 4 * pixelSize;
                table[0] = 5 * pixelSize;
                table[7] = 6 * pixelSize;
                table[3] = 7 * pixelSize;
                table[1] = 8 * pixelSize;
            }
        }

        private static void GenerateOffsetTableV2(int[] table, int stride, int pixelSize)
        {
            table[0] = pixelSize;
            table[1] = 2 * pixelSize;
            table[2] = 3 * pixelSize;
            if (5 * pixelSize < stride)
            {
                table[3] = stride - pixelSize;
                table[4] = stride;
                table[5] = pixelSize + stride;
                table[6] = 2 * pixelSize + stride;
                table[7] = 2 * stride;
            }
            else
            {
                table[3] = 4 * pixelSize;
                table[4] = 5 * pixelSize;
                table[5] = 6 * pixelSize;
                table[6] = 7 * pixelSize;
                table[7] = 8 * pixelSize;
            }
        }

        internal byte[] Unpack(int stride, int pixelSize, int flags)
        {
            if ((flags & 0x80) != 0 || PackedSize == 0)
                return ReadUncompressed();

            int[] offsets = new int[8];
            GenerateOffsetTableV2(offsets, stride, pixelSize);
            byte[] refTable = new byte[0x10000];
            for (_version = 2; _version >= 0; _version--)
            {
                _condition = _version > 0 ? 1 : 0;
                try
                {
                    ResetInput();
                    byte[] result = (flags & 1) != 0
                        ? (flags & 8) != 0
                            ? (flags & 4) != 0 ? UnpackCore(refTable, offsets, pixelSize, useHuff: true, useMtf: true, allowBack: true, forceShortBack: true)
                            : (flags & 2) != 0 ? UnpackCore(refTable, offsets, pixelSize, useHuff: true, useMtf: false, allowBack: true, forceShortBack: true)
                            : UnpackCore(refTable, offsets, pixelSize, useHuff: false, useMtf: false, allowBack: true, forceShortBack: true)
                        : (flags & 4) != 0 ? UnpackCore(refTable, offsets, pixelSize, useHuff: true, useMtf: true, allowBack: true, forceShortBack: false)
                        : (flags & 2) != 0 ? UnpackCore(refTable, offsets, pixelSize, useHuff: true, useMtf: false, allowBack: true, forceShortBack: false)
                        : UnpackCore(refTable, offsets, pixelSize, useHuff: false, useMtf: false, allowBack: true, forceShortBack: false)
                        : (flags & 4) != 0 ? UnpackCore(refTable, offsets, pixelSize, useHuff: true, useMtf: true, allowBack: false, forceShortBack: false)
                        : (flags & 2) != 0 ? UnpackCore(refTable, offsets, pixelSize, useHuff: true, useMtf: false, allowBack: false, forceShortBack: false)
                        : UnpackCore(refTable, offsets, pixelSize, useHuff: false, useMtf: false, allowBack: false, forceShortBack: false);
                    return result;
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    if (_version == 0) throw;
                }
                if (_version == 1)
                    GenerateOffsetTableV1(offsets, stride, pixelSize);
            }
            throw new InvalidDataException("Failed to decode WBM stream.");
        }

        private byte[] UnpackCore(
            byte[] refTable, int[] offsetTable, int pixelSize,
            bool useHuff, bool useMtf, bool allowBack, bool forceShortBack)
        {
            byte[]? mtfTable = useMtf ? BuildTable() : null;
            int minCount = pixelSize == 1 ? 2 : 1;
            Available = FillBuffer();
            Require(Available > 0, "Empty WBM compressed stream.");

            int alignPad = -pixelSize & 3;
            int step = useHuff && useMtf && !allowBack
                ? (pixelSize + 4) & -4
                : (pixelSize + 3) & -4;
            int minAvail = useHuff ? step + 0x80 : step;
            Require(Available >= minAvail && Output.Length >= pixelSize, "Truncated WBM stream header.");

            System.Buffer.BlockCopy(Buffer, 0, Output, 0, pixelSize);
            int dst = pixelSize;
            int remaining = Output.Length - pixelSize;
            if (useHuff)
            {
                Array.Clear(refTable);
                Current = pixelSize + alignPad + 128;
                Require(FillRefTable(refTable, pixelSize + alignPad), "Invalid WBM Huffman table.");
            }
            else
            {
                Current = pixelSize + alignPad;
                Require(Current < Available, "Truncated WBM bit header.");
                Bits = Buffer[Current++];
                BitCount = 8;
            }

            int mtfBase = 16384;
            while (remaining > 0)
            {
                if ((dst & 0xFFFF) == 0) Ct.ThrowIfCancellationRequested();
                while ((GetNextBit() ^ _condition) == 0)
                {
                    byte sym;
                    if (!useHuff)
                    {
                        sym = ReadNext();
                    }
                    else
                    {
                        int len = 0;
                        int code = 0;
                        if (useMtf)
                            mtfBase = (mtfBase & ~0xFF00) | (Output[dst - pixelSize] << 8);
                        int mask = 16384;
                        while (true)
                        {
                            len = (len + 1) & 0xFF;
                            if (GetNextBit() != 0) code |= mask;
                            if (refTable[2 * code] == len) break;
                            mask >>= 1;
                            Require(mask != 0, "Invalid WBM Huffman code.");
                        }
                        byte rawSym = refTable[2 * code + 1];
                        if (useMtf)
                        {
                            sym = mtfTable![mtfBase + rawSym];
                            if (rawSym != 0)
                            {
                                System.Buffer.BlockCopy(mtfTable, mtfBase, mtfTable, mtfBase + 1, rawSym);
                                mtfTable[mtfBase] = sym;
                            }
                        }
                        else
                        {
                            sym = rawSym;
                        }
                    }
                    Output[dst++] = sym;
                    if (--remaining == 0) return Output;
                }

                int count;
                int srcOffset;
                if (!allowBack)
                {
                    int idx = (GetNextBit() << 2) | (GetNextBit() << 1) | GetNextBit();
                    srcOffset = dst - offsetTable[idx];
                    count = GetNextBit() != 0 ? minCount : minCount + ReadCount();
                }
                else
                {
                    if (forceShortBack)
                    {
                        if (GetNextBit() != 0)
                        {
                            srcOffset = dst - 1 - ReadNext();
                            count = 2;
                        }
                        else
                        {
                            int idx = (GetNextBit() << 2) | (GetNextBit() << 1) | GetNextBit();
                            srcOffset = dst - offsetTable[idx];
                            count = minCount;
                        }
                    }
                    else if (_version > 1)
                    {
                        if (GetNextBit() != 0)
                        {
                            int off;
                            if (GetNextBit() != 0)
                            {
                                off = ReadNext();
                                count = 2;
                            }
                            else
                            {
                                off = ReadNext() | (ReadNext() << 8);
                                count = 3;
                            }
                            srcOffset = dst - 1 - off;
                        }
                        else
                        {
                            int idx = (GetNextBit() << 2) | (GetNextBit() << 1) | GetNextBit();
                            srcOffset = dst - offsetTable[idx];
                            count = minCount;
                        }
                    }
                    else
                    {
                        if (GetNextBit() != 0)
                        {
                            int idx = (GetNextBit() << 2) | (GetNextBit() << 1) | GetNextBit();
                            srcOffset = dst - offsetTable[idx];
                            count = minCount;
                        }
                        else
                        {
                            srcOffset = dst - 1 - ReadNext();
                            count = 2;
                        }
                    }
                    if (GetNextBit() == 0)
                        count += ReadCount();
                }

                Require(remaining >= count, "WBM output overflow.");
                Wave7Batch1Helper.CopyOverlapped(Output, srcOffset, dst, count);
                dst += count;
                remaining -= count;
            }
            return Output;
        }
    }
}
