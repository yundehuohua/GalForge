namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room decoder for Purple Software / CMVS <c>PB3B</c> images (versions 1, 2, 3, 5, 6, 8).
/// Cleanly rejects plain PNG files carrying a <c>.pb3</c> extension so PNG fallback handles them.
/// </summary>
public sealed class PurplePb3ImageDecoder() : ClassicImage("image.purple.pb3", "Purple PB3", "Purple Software", ".pb3")
{
    private const int HeaderSize = 0x34;
    private const int TailKeySize = 0x2F;
    private const int BaseRecursionLimit = 8;

    private static ReadOnlySpan<byte> Pb3Magic => "PB3B"u8;
    private static ReadOnlySpan<byte> PngMagic => [0x89, 0x50, 0x4E, 0x47];
    private static ReadOnlySpan<byte> NameKeyV6 =>
        [0xA6, 0x75, 0xF3, 0x9C, 0xC5, 0x69, 0x78, 0xA3, 0x3E, 0xA5, 0x4F, 0x79, 0x59, 0xFE, 0x3A, 0xC7];

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        Extension(name) && limits.MaxProbeBytes >= 4 && s.Length >= HeaderSize && Magic(s, Pb3Magic);

    private sealed class Pb3DecodeState(string rootName, ResourceLimits limits)
    {
        private long _liveBytes;

        public HashSet<string> Visited { get; } = new(StringComparer.OrdinalIgnoreCase)
        {
            Path.GetFileName(rootName)
        };

        public int MaxDepth { get; } = limits.MaxNestingDepth > 0
            ? Math.Min(BaseRecursionLimit, limits.MaxNestingDepth)
            : BaseRecursionLimit;

        public void Reserve(long bytes)
        {
            Require(bytes >= 0, "Invalid PB3B memory reservation.");
            long next = checked(_liveBytes + bytes);
            Size(next, limits.MaxMemoryCacheBytes);
            _liveBytes = next;
        }

        public void Release(long bytes) => _liveBytes = Math.Max(0, _liveBytes - bytes);

        public void CheckAdditional(long bytes)
        {
            Require(bytes >= 0, "Invalid PB3B memory reservation.");
            Size(checked(_liveBytes + bytes), limits.MaxMemoryCacheBytes);
        }
    }

    private readonly record struct Pb3Decoded(byte[] Bgra, int Width, int Height, int Bpp, int Type);

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        var state = new Pb3DecodeState(name, c.Limits);
        Pb3Decoded decoded = await DecodeBgraAsync(name, s, c, state, depth: 0).ConfigureAwait(false);
        byte[] rgba = ToRgbaInPlace(decoded.Bgra, decoded.Width, decoded.Height, decoded.Bpp == 32 ? 4 : 3, c.CancellationToken);
        return new([new DecodedImage(decoded.Width, decoded.Height, rgba, metadata: new Dictionary<string, string>
        {
            ["pb3.type"] = decoded.Type.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["pb3.bpp"] = decoded.Bpp.ToString(System.Globalization.CultureInfo.InvariantCulture)
        })]);
    }

    private static async ValueTask<Pb3Decoded> DecodeBgraAsync(
        string name,
        IBinarySource s,
        OperationContext c,
        Pb3DecodeState state,
        int depth)
    {
        Require(s.Length >= HeaderSize, "Truncated PB3B header.");
        byte[] header = Bytes(s, 0, HeaderSize, c.Limits.MaxMetadataBytes, c.CancellationToken);
        Require(header.AsSpan(0, 4).SequenceEqual(Pb3Magic), "Invalid PB3B signature.");

        if (!IsPlausibleHeader(header) && s.Length > 0x40)
        {
            byte[] tail = Bytes(s, s.Length - TailKeySize, TailKeySize, c.Limits.MaxMetadataBytes, c.CancellationToken);
            byte[] candidate = (byte[])header.Clone();
            DecryptPb3Header(candidate, tail);
            if (IsPlausibleHeader(candidate))
            {
                header = candidate;
            }
        }

        uint inputSize = U32(header, 4);
        int subType = I32(header, 0x18);
        int type = U16(header, 0x1C);
        int width = Size(U16(header, 0x1E), c.Limits.MaxImageDimension);
        int height = Size(U16(header, 0x20), c.Limits.MaxImageDimension);
        int bpp = U16(header, 0x22);

        Require(width > 0 && height > 0, "Invalid PB3B dimensions.");
        Require(bpp is 24 or 32, $"Unsupported PB3B bit depth {bpp}.");
        int rgbaSize = Pixels(width, height, c.Limits);

        if (type is 4 or 7)
        {
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"PB3 v{type} images are not supported.");
        }

        Require(type is 1 or 2 or 3 or 5 or 6 or 8, $"Unsupported PB3B image type {type}.");
        if (type == 1)
        {
            Require(subType == 0x10, $"Unsupported PB3B v1 subtype 0x{subType:X}.");
        }

        long rawLength = type is 2 or 3 ? s.Length : inputSize;
        Require(rawLength >= HeaderSize && rawLength <= s.Length, "Truncated or invalid PB3B payload size.");

        long workBytes = type switch
        {
            1 => checked((long)width * height + rgbaSize),
            5 => rgbaSize,
            6 or 8 => Size(subType, c.Limits.MaxMemoryCacheBytes),
            _ => rgbaSize
        };
        long reservedBytes = checked(rawLength + workBytes);
        state.Reserve(reservedBytes);
        try
        {
            byte[] input = Bytes(s, 0, rawLength, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            header.AsSpan(0, HeaderSize).CopyTo(input.AsSpan(0, HeaderSize));

            byte[] bgra = type switch
            {
                1 => UnpackV1(input, width, height, bpp / 8, rgbaSize, c.CancellationToken),
                2 or 3 => UnpackJbp(input, width, height, bpp, rgbaSize, state, c),
                5 => UnpackV5(input, rgbaSize, c.CancellationToken),
                6 or 8 => await UnpackV6Async(name, input, width, height, rgbaSize, c, state, depth).ConfigureAwait(false),
                _ => throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported PB3B image type {type}.")
            };
            return new Pb3Decoded(bgra, width, height, bpp, type);
        }
        finally
        {
            state.Release(reservedBytes);
        }
    }

    private static bool IsPlausibleHeader(ReadOnlySpan<byte> h)
    {
        if (h.Length < HeaderSize)
            return false;
        int subType = I32(h, 0x18);
        int type = U16(h, 0x1C);
        int width = U16(h, 0x1E);
        int height = U16(h, 0x20);
        int bpp = U16(h, 0x22);
        return type is >= 1 and <= 8
               && width > 0
               && height > 0
               && bpp is 24 or 32
               && (type != 1 || subType == 0x10);
    }

    private static void DecryptPb3Header(Span<byte> header, ReadOnlySpan<byte> tail)
    {
        byte key1 = tail[0x2C];
        byte key2 = tail[0x2D];
        int src = 0;
        for (int i = 8; i < HeaderSize; i += 2)
        {
            header[i] = unchecked((byte)((header[i] ^ key1) - tail[src++]));
            header[i + 1] = unchecked((byte)((header[i + 1] ^ key2) - tail[src++]));
        }
    }

    private static byte[] UnpackV1(
        byte[] input,
        int width,
        int height,
        int channels,
        int outputSize,
        CancellationToken ct)
    {
        byte[] output = new byte[outputSize];
        int stride = checked(width * 4);
        int xBlocks = (width + 15) >> 4;
        int yBlocks = (height + 15) >> 4;
        int planeCapacity = checked(width * height);
        byte[] plane = new byte[planeCapacity];
        byte[] frame = new byte[0x800];

        int data1 = I32(input, 0x2C);
        int data2 = I32(input, 0x30);
        Bounds(data1, checked(4L * channels), input.Length);
        Bounds(data2, checked(4L * channels), input.Length);

        Span<int> lens1 = stackalloc int[channels];
        Span<int> lens2 = stackalloc int[channels];
        long validateOffset1 = 4L * channels;
        long validateOffset2 = 4L * channels;
        for (int i = 0; i < channels; i++)
        {
            int len1 = I32(input, checked(data1 + 4 * i));
            int len2 = I32(input, checked(data2 + 4 * i));
            Require(len1 >= 0 && len1 <= input.Length - data1 - validateOffset1,
                "Invalid PB3B v1 component length.");
            Require(len2 >= 0 && len2 <= input.Length - data2 - validateOffset2,
                "Invalid PB3B v1 component length.");
            lens1[i] = len1;
            lens2[i] = len2;
            validateOffset1 += len1;
            validateOffset2 += len2;
        }

        long channelOffset1 = 4L * channels;
        long channelOffset2 = 4L * channels;
        for (int channel = 0; channel < channels; channel++)
        {
            ct.ThrowIfCancellationRequested();
            long v21Long = checked(data1 + channelOffset1);
            Bounds(v21Long, 12, input.Length);
            int v21 = (int)v21Long;
            int blockBitLen = I32(input, v21);
            int blockDataLen = I32(input, v21 + 4);
            int channelSize = I32(input, v21 + 8);
            Require(blockBitLen >= 0 && blockDataLen >= 0 && channelSize >= 0 && channelSize <= planeCapacity,
                "Invalid PB3B v1 channel header.");

            long blockBitSrcLong = checked((long)v21 + 12);
            long blockDataSrcLong = checked(blockBitSrcLong + blockBitLen);
            Bounds(blockBitSrcLong, blockBitLen, input.Length);
            Bounds(blockDataSrcLong, blockDataLen, input.Length);

            long bitSrcLong = checked(blockDataSrcLong + blockDataLen);
            long dataSrcLong = checked(data2 + channelOffset2);
            Require(bitSrcLong >= 0 && bitSrcLong <= input.Length, "Invalid PB3B v1 bit stream offset.");
            Require(dataSrcLong >= 0 && dataSrcLong <= input.Length, "Invalid PB3B v1 data stream offset.");

            if (channelSize > 0)
            {
                LzssUnpack(input, (int)bitSrcLong, (int)dataSrcLong, plane, channelSize, frame, ct);
            }

            int planeSrc = 0;
            int blockBitSrc = (int)blockBitSrcLong;
            int blockDataSrc = (int)blockDataSrcLong;
            int blockBitEnd = checked(blockBitSrc + blockBitLen);
            int blockDataEnd = checked(blockDataSrc + blockDataLen);
            int bitMask = 0x80;
            channelOffset1 += lens1[channel];
            channelOffset2 += lens2[channel];

            for (int y = 0; y < yBlocks; y++)
            {
                ct.ThrowIfCancellationRequested();
                int row = y * 16;
                int blockHeight = Math.Min(16, height - row);
                int dstOrigin = checked(stride * row + channel);
                for (int x = 0; x < xBlocks; x++)
                {
                    int blockWidth = Math.Min(16, width - x * 16);
                    if (bitMask == 0)
                    {
                        blockBitSrc++;
                        bitMask = 0x80;
                    }

                    Require(blockBitSrc < blockBitEnd, "Truncated PB3B v1 block flag stream.");
                    int dst = dstOrigin;
                    if ((bitMask & input[blockBitSrc]) != 0)
                    {
                        Require(blockDataSrc < blockDataEnd, "Truncated PB3B v1 solid block stream.");
                        byte fill = input[blockDataSrc++];
                        for (int j = 0; j < blockHeight; j++)
                        {
                            int p = dst;
                            for (int i = 0; i < blockWidth; i++)
                            {
                                output[p] = fill;
                                p += 4;
                            }
                            dst += stride;
                        }
                    }
                    else
                    {
                        for (int j = 0; j < blockHeight; j++)
                        {
                            int p = dst;
                            for (int i = 0; i < blockWidth; i++)
                            {
                                Require(planeSrc < channelSize, "PB3B v1 plane stream exhausted.");
                                output[p] = plane[planeSrc++];
                                p += 4;
                            }
                            dst += stride;
                        }
                    }

                    bitMask >>= 1;
                    dstOrigin += 64;
                }
            }

            Require(planeSrc == channelSize, "PB3B v1 channel size mismatch.");
        }

        return output;
    }

    private static byte[] UnpackV5(byte[] input, int outputSize, CancellationToken ct)
    {
        Bounds(0x34, 32, input.Length);
        byte[] output = new byte[outputSize];
        byte[] frame = new byte[0x800];

        for (int channel = 0; channel < 4; channel++)
        {
            ct.ThrowIfCancellationRequested();
            int bitSrc = checked(0x54 + I32(input, 8 * channel + 0x34));
            int dataSrc = checked(0x54 + I32(input, 8 * channel + 0x38));
            Require(bitSrc >= 0 && bitSrc <= input.Length && dataSrc >= 0 && dataSrc <= input.Length,
                "Invalid PB3B v5 stream offset.");

            Array.Clear(frame, 0, 0x7DE);
            int frameOffset = 0x7DE;
            byte accum = 0;
            int bitMask = 0x80;
            int dst = channel;
            int iter = 0;

            while (dst < output.Length)
            {
                if ((++iter & 0x3FFF) == 0)
                    ct.ThrowIfCancellationRequested();
                if (bitMask == 0)
                {
                    bitMask = 0x80;
                    bitSrc++;
                }

                Require(bitSrc >= 0 && bitSrc < input.Length, "Truncated PB3B v5 bit stream.");
                if ((bitMask & input[bitSrc]) != 0)
                {
                    Bounds(dataSrc, 2, input.Length);
                    int v = U16(input, dataSrc);
                    dataSrc += 2;
                    int count = (v & 0x1F) + 3;
                    int offset = v >> 5;
                    for (int k = 0; k < count; k++)
                    {
                        Require(dst < output.Length, "PB3B v5 match overflows output buffer.");
                        byte b = frame[(k + offset) & 0x7FF];
                        frame[frameOffset++] = b;
                        frameOffset &= 0x7FF;
                        accum = unchecked((byte)(accum + b));
                        output[dst] = accum;
                        dst += 4;
                    }
                }
                else
                {
                    Require(dataSrc >= 0 && dataSrc < input.Length, "Truncated PB3B v5 literal stream.");
                    byte b = input[dataSrc++];
                    frame[frameOffset++] = b;
                    frameOffset &= 0x7FF;
                    accum = unchecked((byte)(accum + b));
                    output[dst] = accum;
                    dst += 4;
                }

                bitMask >>= 1;
            }
        }

        return output;
    }

    private static async ValueTask<byte[]> UnpackV6Async(
        string name,
        byte[] input,
        int width,
        int height,
        int outputSize,
        OperationContext c,
        Pb3DecodeState state,
        int depth)
    {
        if (depth >= state.MaxDepth)
        {
            throw new FormatFailure(DiagnosticCode.MalformedData, "PB3B v6/v8 base recursion limit exceeded.");
        }

        Bounds(0x34, 0x20, input.Length);
        Span<byte> nameBytes = stackalloc byte[0x20];
        int nameLen = 0;
        for (; nameLen < 0x20; nameLen++)
        {
            byte ch = (byte)(input[0x34 + nameLen] ^ NameKeyV6[nameLen & 0xF]);
            if (ch == 0)
                break;
            nameBytes[nameLen] = ch;
        }

        string baseStem = Sjis.GetString(nameBytes[..nameLen]);
        Require(IsSafeFileName(baseStem), "Unsafe PB3B base image name.");
        string baseFileName = baseStem + ".pb3";
        if (!state.Visited.Add(baseFileName))
        {
            throw new FormatFailure(DiagnosticCode.MalformedData,
                $"PB3B base image cycle detected involving '{baseFileName}'.");
        }

        byte[] output;
        try
        {
            if (c.CompanionResolver is null)
            {
                throw new FormatFailure(DiagnosticCode.MissingCompanion,
                    $"PB3B differential image requires base companion '{baseFileName}'.");
            }

            var companion = await c.CompanionResolver.TryOpenCompanionAsync(baseFileName, c).ConfigureAwait(false);
            if (!companion.IsSuccess)
            {
                throw new FormatFailure(DiagnosticCode.MissingCompanion,
                    $"Missing PB3B base companion '{baseFileName}'.");
            }

            using (IBinarySource baseSource = companion.Value)
            {
                if (baseSource.Length >= 4 && Magic(baseSource, PngMagic))
                {
                    throw new FormatFailure(DiagnosticCode.UnsupportedVariant,
                        $"PB3B v6/v8 PNG base companion '{baseFileName}' is not supported by this decoder.");
                }

                Pb3Decoded baseDecoded = await DecodeBgraAsync(baseFileName, baseSource, c, state, depth + 1)
                    .ConfigureAwait(false);
                output = baseDecoded.Bgra;
                Require(baseDecoded.Width == width && baseDecoded.Height == height && output.Length == outputSize,
                    "PB3B base companion dimensions do not match overlay.");
            }
        }
        finally
        {
            state.Visited.Remove(baseFileName);
        }

        int bitSrc = checked(0x20 + I32(input, 0x0C));
        int dataSrc = checked(bitSrc + I32(input, 0x2C));
        int overlaySize = Size(I32(input, 0x18), c.Limits.MaxMemoryCacheBytes);
        Require(overlaySize >= 8 && bitSrc >= 0 && bitSrc <= input.Length && dataSrc >= 0 && dataSrc <= input.Length,
            "Invalid PB3B v6/v8 overlay header.");
        state.CheckAdditional(output.Length);

        byte[] overlay = new byte[overlaySize];
        byte[] frame = new byte[0x800];
        LzssUnpack(input, bitSrc, dataSrc, overlay, overlaySize, frame, c.CancellationToken);

        int oBitSrc = 8;
        int oFlagLen = I32(overlay, 0);
        Require(oFlagLen >= 0, "Invalid PB3B v6/v8 overlay flag length.");
        int oDataSrc = checked(8 + oFlagLen);
        Bounds(oBitSrc, oFlagLen, overlay.Length);
        Require(oDataSrc <= overlay.Length, "PB3B v6/v8 overlay data offset out of range.");

        int bitMask = 0x80;
        int xBlocks = (width + 7) >> 3;
        int yBlocks = (height + 7) >> 3;
        int stride = checked(width * 4);

        for (int yBlock = 0; yBlock < yBlocks; yBlock++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int y = yBlock * 8;
            int yCount = Math.Min(8, height - y);
            for (int xBlock = 0; xBlock < xBlocks; xBlock++)
            {
                int x = xBlock * 8;
                if (bitMask == 0)
                {
                    oBitSrc++;
                    bitMask = 0x80;
                }

                Require(oBitSrc < oDataSrc, "Truncated PB3B v6/v8 overlay flags.");
                if ((bitMask & overlay[oBitSrc]) == 0)
                {
                    int xCount = Math.Min(8, width - x);
                    int byteCount = xCount * 4;
                    int dst = checked((y * width + x) * 4);
                    for (int row = 0; row < yCount; row++)
                    {
                        Bounds(oDataSrc, byteCount, overlay.Length);
                        Bounds(dst, byteCount, output.Length);
                        overlay.AsSpan(oDataSrc, byteCount).CopyTo(output.AsSpan(dst, byteCount));
                        oDataSrc += byteCount;
                        dst += stride;
                    }
                }

                bitMask >>= 1;
            }
        }

        return output;
    }

    internal static byte[] UnpackJbpAt(
        byte[] input,
        int jbpOffset,
        int alphaPos,
        int width,
        int height,
        int bpp,
        int outputSize,
        ResourceLimits limits,
        CancellationToken ct)
    {
        var state = new Pb3DecodeState(string.Empty, limits);
        return UnpackJbpCore(input, jbpOffset, alphaPos, width, height, bpp, outputSize, state, limits, ct);
    }

    internal static void LzssUnpackInternal(
        byte[] input,
        int bitSrc,
        int dataSrc,
        byte[] output,
        int outputSize,
        byte[] frame,
        CancellationToken ct) =>
        LzssUnpack(input, bitSrc, dataSrc, output, outputSize, frame, ct);

    private static byte[] UnpackJbp(
        byte[] input,
        int width,
        int height,
        int bpp,
        int outputSize,
        Pb3DecodeState state,
        OperationContext c)
    {
        Bounds(0x2C, 8, input.Length);
        int alphaPos = I32(input, 0x2C);
        return UnpackJbpCore(input, HeaderSize, alphaPos, width, height, bpp, outputSize, state, c.Limits, c.CancellationToken);
    }

    private static byte[] UnpackJbpCore(
        byte[] input,
        int jbpOffset,
        int alphaPos,
        int width,
        int height,
        int bpp,
        int outputSize,
        Pb3DecodeState state,
        ResourceLimits limits,
        CancellationToken ct)
    {
        var jbp = new JbpReader(input, jbpOffset, width, height, outputSize, state, limits, ct);
        int stride = checked(width * 4);
        Require(jbp.Width >= width && jbp.Height >= height && jbp.Stride >= stride,
            "Embedded JBP1 dimensions are smaller than PB3B header.");
        byte[] decoded = jbp.Unpack();

        byte[] output;
        if (stride == jbp.Stride && decoded.Length == outputSize)
        {
            output = decoded;
        }
        else
        {
            state.CheckAdditional(outputSize);
            output = new byte[outputSize];
            for (int y = 0; y < height; y++)
            {
                if ((y & 0x3F) == 0 && y > 0)
                    ct.ThrowIfCancellationRequested();
                Bounds(checked(y * jbp.Stride), stride, decoded.Length);
                Bounds(checked(y * stride), stride, output.Length);
                decoded.AsSpan(y * jbp.Stride, stride).CopyTo(output.AsSpan(y * stride, stride));
            }
        }

        if (bpp == 32 && alphaPos > 0)
        {
            int dst = 3;
            int src = alphaPos;
            int iter = 0;
            Require(src <= input.Length, "Invalid PB3B JBP alpha offset.");
            while (dst < output.Length)
            {
                if ((++iter & 0x3FFF) == 0)
                    ct.ThrowIfCancellationRequested();
                Require(src < input.Length, "Truncated PB3B JBP alpha stream.");
                byte alpha = input[src++];
                if (alpha is not 0 and not 0xFF)
                {
                    output[dst] = alpha;
                    dst += 4;
                }
                else
                {
                    Require(src < input.Length, "Truncated PB3B JBP alpha run length.");
                    int count = input[src++];
                    for (int i = 0; i < count; i++)
                    {
                        Require(dst < output.Length, "PB3B JBP alpha run overflows image.");
                        output[dst] = alpha;
                        dst += 4;
                    }
                }
            }

            Require(dst == output.Length + 3, "PB3B JBP alpha stream did not fill image.");
        }
        else
        {
            for (int i = 3; i < output.Length; i += 4)
            {
                output[i] = 255;
            }
        }

        return output;
    }

    private static void LzssUnpack(
        byte[] input,
        int bitSrc,
        int dataSrc,
        byte[] output,
        int outputSize,
        byte[] frame,
        CancellationToken ct)
    {
        Require(outputSize >= 0 && outputSize <= output.Length);
        Require(bitSrc >= 0 && bitSrc <= input.Length, "Invalid PB3B LZSS bit stream offset.");
        Require(dataSrc >= 0 && dataSrc <= input.Length, "Invalid PB3B LZSS data stream offset.");
        Array.Clear(frame, 0, 0x7DE);
        int dst = 0;
        int bitMask = 0x80;
        int frameOffset = 0x7DE;
        int iter = 0;

        while (dst < outputSize)
        {
            if ((++iter & 0x3FFF) == 0)
                ct.ThrowIfCancellationRequested();
            if (bitMask == 0)
            {
                bitMask = 0x80;
                bitSrc++;
            }

            Require(bitSrc >= 0 && bitSrc < input.Length, "Truncated PB3B LZSS bit stream.");
            if ((bitMask & input[bitSrc]) != 0)
            {
                Bounds(dataSrc, 2, input.Length);
                int v = U16(input, dataSrc);
                dataSrc += 2;
                int count = (v & 0x1F) + 3;
                int offset = v >> 5;
                Require(count <= outputSize - dst, "PB3B LZSS match overflows output buffer.");
                for (int i = 0; i < count; i++)
                {
                    byte b = frame[(i + offset) & 0x7FF];
                    output[dst++] = b;
                    frame[frameOffset++] = b;
                    frameOffset &= 0x7FF;
                }
            }
            else
            {
                Require(dataSrc >= 0 && dataSrc < input.Length, "Truncated PB3B LZSS literal stream.");
                byte b = input[dataSrc++];
                output[dst++] = b;
                frame[frameOffset++] = b;
                frameOffset &= 0x7FF;
            }

            bitMask >>= 1;
        }

        Require(dst == outputSize, "Truncated PB3B LZSS output stream.");
    }

    private static byte[] ToRgbaInPlace(byte[] bgra, int width, int height, int channels, CancellationToken ct)
    {
        int pixelCount = checked(width * height);
        Require(bgra.Length == checked(pixelCount * 4), "Invalid PB3B pixel buffer length.");
        for (int i = 0; i < pixelCount; i++)
        {
            if ((i & 0xFFFF) == 0 && i > 0)
                ct.ThrowIfCancellationRequested();
            int off = i * 4;
            (bgra[off], bgra[off + 2]) = (bgra[off + 2], bgra[off]);
            if (channels != 4)
            {
                bgra[off + 3] = 255;
            }
        }

        return bgra;
    }

    private static bool IsSafeFileName(string name) =>
        !string.IsNullOrWhiteSpace(name)
        && name is not "." and not ".."
        && !Path.IsPathRooted(name)
        && name.IndexOfAny(['/', '\\', ':']) < 0
        && !name.Any(char.IsControl);

    private sealed class JbpReader
    {
        private static ReadOnlySpan<byte> ZigzagOrder =>
        [
             1,  8, 16,  9,  2,  3, 10, 17,
            24, 32, 25, 18, 11,  4,  5, 12,
            19, 26, 33, 40, 48, 41, 34, 27,
            20, 13,  6,  7, 14, 21, 28, 35,
            42, 49, 56, 57, 50, 43, 36, 29,
            22, 15, 23, 30, 37, 44, 51, 58,
            59, 52, 45, 38, 31, 39, 46, 53,
            60, 61, 54, 47, 55, 62, 63,  0
        ];

        private readonly byte[] _input;
        private readonly byte[] _output;
        private readonly int _dataPos;
        private readonly uint _format;
        private readonly int _alignedWidth;
        private readonly int _alignedHeight;
        private readonly int _stride;
        private readonly int _blocksX;
        private readonly int _blocksY;
        private readonly int _dcBits;
        private readonly int _acBits;
        private readonly CancellationToken _ct;

        public int Width { get; }
        public int Height { get; }
        public int Stride => _stride;

        public JbpReader(
            byte[] input,
            int offset,
            int expectedWidth,
            int expectedHeight,
            int reservedOutputBytes,
            Pb3DecodeState state,
            ResourceLimits limits,
            CancellationToken ct)
        {
            _input = input;
            _ct = ct;
            Bounds(offset, 0x24, input.Length);
            _dataPos = checked(offset + I32(input, offset + 4));
            _format = U32(input, offset + 8);
            int width = U16(input, offset + 0x10);
            int height = U16(input, offset + 0x12);
            _dcBits = I32(input, offset + 0x1C);
            _acBits = I32(input, offset + 0x20);
            Require(width > 0 && height > 0 && _dcBits >= 0 && _acBits >= 0, "Invalid JBP1 header.");
            Require(width >= expectedWidth && height >= expectedHeight,
                "Embedded JBP1 dimensions are smaller than PB3B header.");
            Width = width;
            Height = height;

            switch ((_format >> 28) & 3)
            {
                case 0:
                    _alignedWidth = (width + 7) & ~7;
                    _alignedHeight = (height + 7) & ~7;
                    if ((_alignedWidth & 0xF) != 0 || (_alignedHeight & 0xF) != 0)
                    {
                        throw new FormatFailure(DiagnosticCode.UnsupportedVariant,
                            "JBP1 8-pixel alignment with non-multiple-of-16 dimensions is not supported.");
                    }
                    break;
                case 1:
                    _alignedWidth = (width + 0xF) & ~0xF;
                    _alignedHeight = (height + 0xF) & ~0xF;
                    break;
                case 2:
                    _alignedWidth = (width + 0x1F) & ~0x1F;
                    _alignedHeight = (height + 0xF) & ~0xF;
                    break;
                default:
                    throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "Unsupported JBP1 alignment mode.");
            }

            _alignedWidth = Size(_alignedWidth, limits.MaxImageDimension);
            _alignedHeight = Size(_alignedHeight, limits.MaxImageDimension);
            _blocksX = _alignedWidth >> 4;
            _blocksY = _alignedHeight >> 4;
            int outputBytes = Pixels(_alignedWidth, _alignedHeight, limits);
            state.CheckAdditional(Math.Max(0L, outputBytes - reservedOutputBytes));
            _stride = checked(4 * _alignedWidth);
            Require(_stride >= checked(expectedWidth * 4),
                "Embedded JBP1 stride is smaller than PB3B header.");
            _output = new byte[outputBytes];
        }

        public byte[] Unpack()
        {
            Bounds(_dataPos, 0x110, _input.Length);
            var treeData = new byte[0x10];
            int treePos = _dataPos + 0x80;
            for (int i = 0; i < 0x10; i++)
            {
                treeData[i] = unchecked((byte)(_input[treePos + i] + 1));
            }

            var freq = new uint[0x20];
            ReadFreqTable(_dataPos, freq);
            var treeDc = new HuffmanTree(treeData, freq);
            ReadFreqTable(_dataPos + 0x40, freq);
            var treeAc = new HuffmanTree(treeData, freq);

            var quantY = new short[0x40];
            var quantC = new short[0x40];
            int quantPos = treePos + 0x10;
            if ((_format & 0x08000000u) != 0)
            {
                for (int i = 0; i < 0x40; i++)
                {
                    quantY[i] = _input[quantPos + i];
                    quantC[i] = _input[quantPos + i + 0x40];
                }
            }

            int bitsOffset = quantPos + 0x80;
            Bounds(bitsOffset, _dcBits, _input.Length);
            Bounds(checked(bitsOffset + _dcBits), _acBits, _input.Length);
            var bitsDc = new JBitStream(_input, bitsOffset, _dcBits);
            var bitsAc = new JBitStream(_input, bitsOffset + _dcBits, _acBits);

            Decode(treeDc, treeAc, bitsDc, bitsAc, quantY, quantC);
            return _output;
        }

        private void ReadFreqTable(int offset, uint[] freq)
        {
            Array.Clear(freq);
            for (int i = 0; i < 0x10; i++)
            {
                freq[i] = U32(_input, offset + i * 4);
            }
        }

        private void Decode(
            HuffmanTree treeDc,
            HuffmanTree treeAc,
            JBitStream bitsDc,
            JBitStream bitsAc,
            short[] quantY,
            short[] quantC)
        {
            int totalBlocks = checked(_blocksX * _blocksY);
            var blocks = new short[totalBlocks, 6];
            uint prevV = 0;
            for (int i = 0; i < totalBlocks; i++)
            {
                if ((i & 0x3FF) == 0)
                    _ct.ThrowIfCancellationRequested();
                for (int j = 0; j < 6; j++)
                {
                    int bitCount = treeDc.Read(bitsDc);
                    Require(bitCount is >= 0 and <= 16, "Invalid JBP1 DC bit count.");
                    uint v = (uint)bitsDc.GetBits(bitCount);
                    if (bitCount > 0 && v < (1u << (bitCount - 1)))
                    {
                        v -= (1u << bitCount) - 1;
                    }

                    prevV = unchecked(prevV + v);
                    blocks[i, j] = unchecked((short)prevV);
                }
            }

            var dctTable = new short[6][];
            for (int i = 0; i < 6; i++)
                dctTable[i] = new short[64];

            ReadOnlySpan<byte> zigzag = ZigzagOrder;
            for (int y = 0; y < _blocksY; y++)
            {
                _ct.ThrowIfCancellationRequested();
                int dst1 = checked(y * _stride * 16);
                int dst2 = checked(dst1 + _stride * 9);

                for (int x = 0; x < _blocksX; x++)
                {
                    for (int j = 0; j < 6; j++)
                        Array.Clear(dctTable[j]);

                    for (int n = 0; n < 6; n++)
                    {
                        dctTable[n][0] = blocks[y * _blocksX + x, n];
                        for (int i = 0; i < 63;)
                        {
                            int bitCount = treeAc.Read(bitsAc);
                            if (bitCount == 15)
                                break;

                            if (bitCount == 0)
                            {
                                int nodeIdx = 0;
                                while (bitsAc.GetNextBit() != 0)
                                {
                                    nodeIdx++;
                                    Require(nodeIdx < treeAc.Base.Length, "Invalid JBP1 AC zero-run index.");
                                }

                                i += treeAc.Base[nodeIdx];
                            }
                            else
                            {
                                Require(bitCount is > 0 and < 15, "Invalid JBP1 AC bit count.");
                                uint v = (uint)bitsAc.GetBits(bitCount);
                                if (v < (1u << (bitCount - 1)))
                                {
                                    v -= (1u << bitCount) - 1;
                                }

                                dctTable[n][zigzag[i]] = unchecked((short)v);
                                i++;
                            }
                        }
                    }

                    Dct(dctTable[0], quantY);
                    Dct(dctTable[1], quantY);
                    Dct(dctTable[2], quantY);
                    Dct(dctTable[3], quantY);
                    Dct(dctTable[4], quantC);
                    Dct(dctTable[5], quantC);

                    Ycc2Rgb(dst1, dst1 + _stride, dctTable[0], dctTable[4], dctTable[5], 0);
                    Ycc2Rgb(dst1 + 32, dst1 + _stride + 32, dctTable[1], dctTable[4], dctTable[5], 4);
                    Ycc2Rgb(dst2 - _stride, dst2, dctTable[2], dctTable[4], dctTable[5], 32);
                    Ycc2Rgb(dst2 - _stride + 32, dst2 + 32, dctTable[3], dctTable[4], dctTable[5], 36);

                    dst1 += 64;
                    dst2 += 64;
                }
            }
        }

        private static void Dct(short[] dctTable, short[] quant)
        {
            int p = 0, q = 0;
            for (int i = 0; i < 8; i++)
            {
                if (dctTable[p + 0x08] == 0 && dctTable[p + 0x10] == 0 &&
                    dctTable[p + 0x18] == 0 && dctTable[p + 0x20] == 0 &&
                    dctTable[p + 0x28] == 0 && dctTable[p + 0x30] == 0 &&
                    dctTable[p + 0x38] == 0)
                {
                    short dc = unchecked((short)(dctTable[p] * quant[q]));
                    dctTable[p] = dctTable[p + 0x08] = dctTable[p + 0x10] = dctTable[p + 0x18] =
                        dctTable[p + 0x20] = dctTable[p + 0x28] = dctTable[p + 0x30] = dctTable[p + 0x38] = dc;
                }
                else
                {
                    int c = quant[q + 0x10] * dctTable[p + 0x10];
                    int d = quant[q + 0x30] * dctTable[p + 0x30];
                    int x = ((c + d) * 35467) >> 16;
                    c = ((c * 50159) >> 16) + x;
                    d = ((d * -121094) >> 16) + x;
                    int a = dctTable[p] * quant[q];
                    int b = dctTable[p + 0x20] * quant[q + 0x20];
                    int w = a + b + c;
                    x = a + b - c;
                    int y = a - b + d;
                    int z = a - b - d;

                    c = dctTable[p + 0x38] * quant[q + 0x38];
                    d = dctTable[p + 0x28] * quant[q + 0x28];
                    a = dctTable[p + 0x18] * quant[q + 0x18];
                    b = dctTable[p + 0x08] * quant[q + 0x08];
                    int n = ((a + b + c + d) * 77062) >> 16;

                    int u = n + ((c * 19571) >> 16) + (((c + a) * -128553) >> 16) + (((c + b) * -58980) >> 16);
                    int v = n + ((d * 134553) >> 16) + (((d + b) * -25570) >> 16) + (((d + a) * -167963) >> 16);
                    int t = n + ((b * 98390) >> 16) + (((d + b) * -25570) >> 16) + (((c + b) * -58980) >> 16);
                    int s = n + ((a * 201373) >> 16) + (((c + a) * -128553) >> 16) + (((d + a) * -167963) >> 16);

                    dctTable[p] = unchecked((short)(w + t));
                    dctTable[p + 0x38] = unchecked((short)(w - t));
                    dctTable[p + 0x08] = unchecked((short)(y + s));
                    dctTable[p + 0x30] = unchecked((short)(y - s));
                    dctTable[p + 0x10] = unchecked((short)(z + v));
                    dctTable[p + 0x28] = unchecked((short)(z - v));
                    dctTable[p + 0x18] = unchecked((short)(x + u));
                    dctTable[p + 0x20] = unchecked((short)(x - u));
                }

                p++;
                q++;
            }

            p = 0;
            for (int i = 0; i < 8; i++)
            {
                int a = dctTable[p];
                int c = dctTable[p + 2];
                int b = dctTable[p + 4];
                int d = dctTable[p + 6];
                int x = ((c + d) * 35467) >> 16;
                c = ((c * 50159) >> 16) + x;
                d = ((d * -121094) >> 16) + x;
                int w = a + b + c;
                x = a + b - c;
                int y = a - b + d;
                int z = a - b - d;

                d = dctTable[p + 5];
                b = dctTable[p + 1];
                c = dctTable[p + 7];
                a = dctTable[p + 3];
                int n = ((a + b + c + d) * 77062) >> 16;

                int s = n + ((a * 201373) >> 16) + (((a + c) * -128553) >> 16) + (((a + d) * -167963) >> 16);
                int t = n + ((b * 98390) >> 16) + (((b + c) * -58980) >> 16) + (((b + d) * -25570) >> 16);
                int u = n + ((c * 19571) >> 16) + (((b + c) * -58980) >> 16) + (((a + c) * -128553) >> 16);
                int v = n + ((d * 134553) >> 16) + (((b + d) * -25570) >> 16) + (((a + d) * -167963) >> 16);

                dctTable[p] = unchecked((short)((w + t) >> 3));
                dctTable[p + 7] = unchecked((short)((w - t) >> 3));
                dctTable[p + 1] = unchecked((short)((y + s) >> 3));
                dctTable[p + 6] = unchecked((short)((y - s) >> 3));
                dctTable[p + 2] = unchecked((short)((z + v) >> 3));
                dctTable[p + 5] = unchecked((short)((z - v) >> 3));
                dctTable[p + 3] = unchecked((short)((x + u) >> 3));
                dctTable[p + 4] = unchecked((short)((x - u) >> 3));

                p += 8;
            }
        }

        private void Ycc2Rgb(int dc, int ac, short[] dctY, short[] dctCb, short[] dctCr, int cbcrSrc)
        {
            int ySrc = 0;
            for (int y = 0; y < 4; y++)
            {
                for (int x = 0; x < 4; x++)
                {
                    int cb = dctCb[cbcrSrc];
                    int cr = dctCr[cbcrSrc];
                    int r = (cr * 0x166F0) >> 16;
                    int g = ((cb * 0x5810) >> 16) + ((cr * 0xB6C0) >> 16);
                    int b = (cb * 0x1C590) >> 16;
                    int c0 = dctY[ySrc] + 0x180;
                    int c1 = dctY[ySrc + 1] + 0x180;
                    int c8 = dctY[ySrc + 8] + 0x180;
                    int c9 = dctY[ySrc + 9] + 0x180;

                    _output[dc] = Clamp(c0 + b);
                    _output[ac + 1 - _stride] = Clamp(c0 - g);
                    _output[ac + 2 - _stride] = Clamp(c0 + r);
                    _output[ac + 4 - _stride] = Clamp(c1 + b);
                    _output[ac + 5 - _stride] = Clamp(c1 - g);
                    _output[ac + 6 - _stride] = Clamp(c1 + r);
                    _output[ac] = Clamp(c8 + b);
                    _output[ac + 1] = Clamp(c8 - g);
                    _output[ac + 2] = Clamp(c8 + r);
                    _output[ac + 4] = Clamp(c9 + b);
                    _output[ac + 5] = Clamp(c9 - g);
                    _output[ac + 6] = Clamp(c9 + r);
                    ySrc += 2;
                    dc += 8;
                    ac += 8;
                    cbcrSrc++;
                }

                dc += _stride * 2 - 32;
                ac += _stride * 2 - 32;
                ySrc += 8;
                cbcrSrc += 4;
            }
        }

        private static byte Clamp(int c) => (byte)Math.Clamp(c - 0x100, 0, 255);

        private sealed class HuffmanTree
        {
            private const uint MaxFreq = 2_100_000_000u;
            private readonly int[] _nodes = new int[0x400];
            private readonly int _root;
            public byte[] Base { get; }

            public HuffmanTree(byte[] input, uint[] freq)
            {
                Base = input;
                int depth = Base.Length;
                while (true)
                {
                    int l = -1;
                    uint min = MaxFreq - 1;
                    for (int i = 0; i < depth; i++)
                    {
                        if (freq[i] < min)
                        {
                            min = freq[i];
                            l = i;
                        }
                    }

                    int r = -1;
                    min = MaxFreq - 1;
                    for (int i = 0; i < depth; i++)
                    {
                        if (i != l && freq[i] < min)
                        {
                            min = freq[i];
                            r = i;
                        }
                    }

                    if (l < 0 || r < 0)
                        break;
                    Require(depth < 0x200 && depth < freq.Length, "JBP1 Huffman tree overflow.");
                    _nodes[depth] = l;
                    _nodes[depth + 0x200] = r;
                    freq[depth++] = freq[l] + freq[r];
                    freq[l] = MaxFreq;
                    freq[r] = MaxFreq;
                }

                _root = depth - 1;
                Require(_root >= 0, "Empty JBP1 Huffman tree.");
            }

            public int Read(JBitStream bits)
            {
                int v = _root;
                int steps = 0;
                while (v >= Base.Length)
                {
                    Require(++steps <= 0x200, "Corrupt JBP1 Huffman tree cycle.");
                    v = _nodes[v + (bits.GetNextBit() << 9)];
                }

                return v;
            }
        }

        private sealed class JBitStream(byte[] input, int offset, int length)
        {
            private int _pos = offset;
            private readonly int _end = checked(offset + length);
            private int _bits;
            private int _cachedBits;

            public int GetBits(int count)
            {
                while (_cachedBits < count)
                {
                    if (_pos >= _end)
                        throw new EndOfStreamException("Truncated JBP1 bitstream.");
                    _bits = (_bits << 8) | ReverseByteBits(input[_pos++]);
                    _cachedBits += 8;
                }

                int mask = count == 0 ? 0 : (1 << count) - 1;
                _cachedBits -= count;
                return (_bits >> _cachedBits) & mask;
            }

            public int GetNextBit() => GetBits(1);

            private static int ReverseByteBits(int x)
            {
                x = ((x & 0xAA) >> 1) | ((x & 0x55) << 1);
                x = ((x & 0xCC) >> 2) | ((x & 0x33) << 2);
                return ((x >> 4) | (x << 4)) & 0xFF;
            }
        }
    }
}
