namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room decoder for lossy Entis ERI images using 8x8 DCT (CVTYPE_DCT_ERI = 0x00000001)
/// and Lapped Orthogonal Transform (CVTYPE_LOT_ERI = 0x00000005 / 0x00000105) with YUV 4:4:4
/// and YUV 4:1:1 chroma subsampling, supporting 8-bit grayscale, 24-bit RGB, and 32-bit RGB/RGBA.
/// </summary>
internal static class EntisEriLossy
{
    internal const int TransformDct = 0x00000001;
    internal const int TransformLot = 0x00000005;
    internal const int TransformLotMss = 0x00000105;

    internal const int SamplingYuv444 = 0x00040404;
    internal const int SamplingYuv411 = 0x00040101;

    private const int BlockSize = 8;
    private const int BlockArea = 64;
    private static readonly float CosPi4 = (float)Math.Cos(Math.PI / 4.0);
    private static readonly float TwoCosPi4 = 2.0f * CosPi4;
    private static readonly float[] DctK2 = [(float)Math.Cos(Math.PI / 8.0), (float)Math.Cos(3.0 * Math.PI / 8.0)];
    private static readonly float[] DctK4 =
    [
        (float)Math.Cos(Math.PI / 16.0),
        (float)Math.Cos(3.0 * Math.PI / 16.0),
        (float)Math.Cos(5.0 * Math.PI / 16.0),
        (float)Math.Cos(7.0 * Math.PI / 16.0)
    ];

    private static readonly (float Sin, float Cos)[] LotRev =
    [
        (0.734510f, 0.678598f),
        (0.887443f, 0.460917f),
        (0.970269f, 0.242030f)
    ];

    private static readonly int[] ZigZag8x8 = BuildZigZag8x8();

    internal static bool IsLossyTransform(int transform) =>
        transform is TransformDct or TransformLot or TransformLotMss;

    internal static bool IsSupportedSampling(int sampling) =>
        sampling is SamplingYuv444 or SamplingYuv411;

    internal static int GetBlocksetCount(int channels, int sampling)
    {
        if (sampling == SamplingYuv444)
            return channels * 4;
        if (sampling == SamplingYuv411)
        {
            return channels switch
            {
                1 => 4,
                3 => 6,
                4 => 10,
                _ => 0
            };
        }
        return 0;
    }

    internal static long EstimateWorkingMemoryBytes(int width, int height, int channels, int transform, int coding, int sampling)
    {
        int blocksetCount = GetBlocksetCount(channels, sampling);
        bool isLot = transform is TransformLot or TransformLotMss;
        int widthBlocks = ((width + 15) >> 4) + (isLot ? 1 : 0);
        int heightBlocks = ((height + 15) >> 4) + (isLot ? 1 : 0);
        int yuvPixelBytes = channels == 3 ? 4 : channels;
        long yuvLineBytes = checked(((long)yuvPixelBytes * widthBlocks * 16 + 0xFL) & ~0xFL);
        long yuvImageBytes = checked(yuvLineBytes * heightBlocks * 16);
        long lotBytes = isLot ? checked((long)BlockArea * channels * 2 * (widthBlocks + 1) * sizeof(float)) : 0L;
        long rowBytes = checked((long)widthBlocks * BlockArea * Math.Max(1, blocksetCount));
        long opsBytes = checked((long)widthBlocks * heightBlocks * 2);
        long modelBytes = coding switch
        {
            -16 => 258L * 3072,
            -4 => 258L * 5376,
            _ => 16384L
        };
        return checked(yuvImageBytes + lotBytes + rowBytes + opsBytes + modelBytes);
    }

    internal static byte[] DecodeFrame(
        byte[] encoded,
        int width,
        int signedHeight,
        int channels,
        int transform,
        int coding,
        int sampling,
        int outputLength,
        ResourceLimits limits,
        CancellationToken ct)
    {
        int height = Math.Abs(signedHeight);
        Require(encoded.Length >= 5, "Truncated lossy ERI frame.");

        byte eriVersion = encoded[0];
        byte opTable = encoded[1];
        byte encodeType = encoded[2];
        byte bitCount = encoded[3];

        if (eriVersion != 0x28 || (opTable & 0x0D) != 0 || bitCount is not (0 or 8))
        {
            throw new FormatFailure(
                DiagnosticCode.UnsupportedVariant,
                $"Unsupported lossy ERI frame header (ver=0x{eriVersion:X2}, op=0x{opTable:X2}, type={encodeType}, bits={bitCount}).");
        }

        int effectiveTransform = encodeType == 1 ? TransformDct : (transform == TransformLotMss ? TransformLot : transform);
        bool isLot = effectiveTransform == TransformLot;
        int blocksetCount = GetBlocksetCount(channels, sampling);
        Require(blocksetCount > 0, "Unsupported lossy ERI channel/sampling combination.");

        int widthBlocks = (width + 15) >> 4;
        int heightBlocks = (height + 15) >> 4;
        if (isLot)
        {
            widthBlocks++;
            heightBlocks++;
        }

        int totalBlocks = checked(widthBlocks * heightBlocks);
        int lineBlockSamples = checked(widthBlocks * BlockArea * blocksetCount);
        int yuvPixelBytes = channels == 3 ? 4 : channels;
        int yuvLineBytes = checked(((yuvPixelBytes * widthBlocks * 16) + 0xF) & ~0xF);
        long yuvImageBytes = checked((long)yuvLineBytes * heightBlocks * 16);
        Size(yuvImageBytes, limits.MaxDecodedImageBytes);

        var bits = new EntisEriImageDecoder.GammaRuns(encoded, 32L);
        Require(bits.Bit() == 0, "Invalid lossy ERI frame marker.");

        // 1. Decode 128-byte inverse quantization parameter table using Order-0 ERINA Huffman tree.
        bool order0 = coding == -1;
        var iqTree = new ErinaTree(freezeAtMax: order0);
        byte[] iqTable = new byte[BlockArea * 2];
        for (int i = 0; i < iqTable.Length; i++)
            iqTable[i] = (byte)iqTree.Read(bits);

        // 2. Decode per-macroblock scale ops (2 signed bytes per macroblock) using gamma run-length coding.
        sbyte[] lossyOps = new sbyte[checked(totalBlocks * 2)];
        bits.Start();
        ReadGammaSBytes(bits, lossyOps);
        Require(bits.Finished, "Lossy ERI scale-operation gamma run exceeds macroblock count.");

        // 3. Prepare coefficient stream decoder (ERINA Order-0 for coding -1, Order-1 for -4, ERISA arithmetic for -16).
        Func<bool> isRunExhausted;
        Func<sbyte[], int, int> decodeRow = coding switch
        {
            -1 => CreateErinaRowDecoder(bits, order0: true, out isRunExhausted),
            -4 => CreateErinaRowDecoder(bits, order0: false, out isRunExhausted),
            -16 => CreateArithmeticRowDecoder(encoded, bits.BitPosition, out isRunExhausted),
            _ => throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported lossy ERI coding mode {coding}.")
        };

        // 4. Allocate working buffers.
        int blockSamples = BlockArea * channels;
        float[] vertBufLot = isLot ? new float[checked(blockSamples * 2 * widthBlocks)] : [];
        float[] horzBufLot = isLot ? new float[checked(blockSamples * 2)] : [];
        float[][] blocksets = new float[blocksetCount][];
        for (int i = 0; i < blocksetCount; i++) blocksets[i] = new float[BlockArea];
        float[] iqParamBuf = new float[BlockArea * 2];
        float[] matrixBuf = new float[BlockArea];
        sbyte[] rowSamples = new sbyte[lineBlockSamples];
        sbyte[] yuvImage = new sbyte[yuvImageBytes];
        sbyte[] decodeBuf = new sbyte[BlockArea];

        int opIdx = 0;
        for (int by = 0; by < heightBlocks; by++)
        {
            ct.ThrowIfCancellationRequested();
            if (isLot) Array.Clear(horzBufLot);

            int decodedCount = decodeRow(rowSamples, lineBlockSamples);
            Require(decodedCount == lineBlockSamples, "Truncated lossy ERI coefficient row.");

            int srcOffset = 0;
            int vertOffset = 0;

            for (int bx = 0; bx < widthBlocks; bx++)
            {
                ct.ThrowIfCancellationRequested();

                ArrangeAndIQuantumize(
                    rowSamples,
                    srcOffset,
                    lossyOps,
                    opIdx,
                    iqTable,
                    iqParamBuf,
                    matrixBuf,
                    blocksets,
                    effectiveTransform,
                    sampling,
                    channels,
                    blocksetCount);

                srcOffset += BlockArea * blocksetCount;
                opIdx += 2;

                if (isLot)
                {
                    MatrixILot8x8(blocksets, horzBufLot, vertBufLot, vertOffset, channels, sampling);
                    vertOffset += BlockArea * 2 * channels;
                }
                else
                {
                    for (int i = 0; i < blocksetCount; i++)
                        FastIdct8x8(blocksets[i]);
                }

                if (sampling == SamplingYuv411)
                    BlockScaling411(bx, by, isLot, channels, blocksets, decodeBuf, yuvImage, yuvPixelBytes, yuvLineBytes);
                else
                    BlockScaling444(bx, by, isLot, channels, blocksets, decodeBuf, yuvImage, yuvPixelBytes, yuvLineBytes);
            }
        }

        Require(isRunExhausted(), "Lossy ERI coefficient zero-run extends beyond final macroblock row.");

        if (channels >= 3)
            ConvertYuvToRgbInPlace(yuvImage, width, height, yuvPixelBytes, yuvLineBytes, ct);

        byte[] output = new byte[outputLength];
        for (int y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            int dstRow = signedHeight > 0 ? height - 1 - y : y;
            int srcLine = y * yuvLineBytes;
            int dst = dstRow * width * 4;

            for (int x = 0; x < width; x++, dst += 4)
            {
                int src = srcLine + x * yuvPixelBytes;
                if (channels == 1)
                {
                    byte g = unchecked((byte)yuvImage[src]);
                    output[dst] = g;
                    output[dst + 1] = g;
                    output[dst + 2] = g;
                    output[dst + 3] = 255;
                }
                else
                {
                    // YUV->RGB stored as B, G, R (, A)
                    output[dst] = unchecked((byte)yuvImage[src + 2]);
                    output[dst + 1] = unchecked((byte)yuvImage[src + 1]);
                    output[dst + 2] = unchecked((byte)yuvImage[src]);
                    output[dst + 3] = channels == 4 ? unchecked((byte)yuvImage[src + 3]) : (byte)255;
                }
            }
        }

        return output;
    }

    private static void ReadGammaSBytes(EntisEriImageDecoder.GammaRuns bits, sbyte[] dst)
    {
        Span<byte> bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(dst.AsSpan());
        bits.Fill(bytes);
    }

    private static Func<sbyte[], int, int> CreateErinaRowDecoder(
        EntisEriImageDecoder.GammaRuns bits,
        bool order0,
        out Func<bool> isExhausted)
    {
        var runs = new ErinaTree(freezeAtMax: order0);
        ErinaTree? shared = order0 ? new ErinaTree(freezeAtMax: true) : null;
        ErinaTree?[] models = order0 ? [] : new ErinaTree?[256];
        int lastSymbol = 0;
        int zeroRemaining = 0;
        isExhausted = () => zeroRemaining == 0;

        return (dst, count) =>
        {
            int written = 0;
            while (zeroRemaining > 0 && written < count)
            {
                dst[written++] = 0;
                zeroRemaining--;
            }

            while (written < count)
            {
                var tree = order0 ? shared! : (models[lastSymbol] ??= new ErinaTree());
                int sym = tree.Read(bits);
                dst[written++] = unchecked((sbyte)sym);
                lastSymbol = sym & 0xFF;

                if (sym == 0)
                {
                    int len = runs.Read(bits, length: true) - 1;
                    Require(len >= 0, "Invalid lossy ERINA zero run.");
                    if (len > 0)
                    {
                        int take = Math.Min(len, count - written);
                        dst.AsSpan(written, take).Clear();
                        written += take;
                        zeroRemaining = len - take;
                    }
                }
            }
            return written;
        };
    }

    private static Func<sbyte[], int, int> CreateArithmeticRowDecoder(
        byte[] encoded,
        long startBit,
        out Func<bool> isExhausted)
    {
        var reader = new ErisaRangeReader(encoded, checked((int)startBit));
        var runs = new ErisaRangeReader.Model();
        var models = new ErisaRangeReader.Model?[256];
        int lastSymbol = 0;
        int zeroRemaining = 0;
        isExhausted = () => zeroRemaining == 0;

        return (dst, count) =>
        {
            int written = 0;
            while (zeroRemaining > 0 && written < count)
            {
                dst[written++] = 0;
                zeroRemaining--;
            }

            while (written < count)
            {
                var model = models[lastSymbol] ??= new ErisaRangeReader.Model();
                int sym = reader.Symbol(model);
                Require(sym < 256);
                dst[written++] = unchecked((sbyte)sym);
                lastSymbol = sym;

                if (sym == 0)
                {
                    int len = reader.Symbol(runs);
                    Require(len < 256);
                    if (len > 0)
                    {
                        int take = Math.Min(len, count - written);
                        dst.AsSpan(written, take).Clear();
                        written += take;
                        zeroRemaining = len - take;
                    }
                }
            }
            return written;
        };
    }

    private static void ArrangeAndIQuantumize(
        sbyte[] rowSamples,
        int srcOffset,
        sbyte[] lossyOps,
        int opIdx,
        byte[] iqTable,
        float[] iqParamBuf,
        float[] matrixBuf,
        float[][] blocksets,
        int transform,
        int sampling,
        int channels,
        int blocksetCount)
    {
        const float matrixScale = 512.0f / BlockSize;
        for (int i = 0; i < 2; i++)
        {
            sbyte coeff = lossyOps[opIdx + i];
            float scale = (coeff & 1) != 0 ? 1.5f : 1.0f;
            scale *= (float)Math.Pow(2.0, coeff / 2);
            scale *= matrixScale;

            int baseIdx = i * BlockArea;
            for (int j = 0; j < BlockArea; j++)
                iqParamBuf[baseIdx + j] = scale * (iqTable[baseIdx + j] + 1);
        }

        if (transform == TransformDct)
        {
            rowSamples[srcOffset + BlockArea] = unchecked((sbyte)(rowSamples[srcOffset + BlockArea] + rowSamples[srcOffset]));
            rowSamples[srcOffset + BlockArea * 2] = unchecked((sbyte)(rowSamples[srcOffset + BlockArea * 2] + rowSamples[srcOffset]));
            rowSamples[srcOffset + BlockArea * 3] = unchecked((sbyte)(rowSamples[srcOffset + BlockArea * 3] + rowSamples[srcOffset]));

            int k = sampling == SamplingYuv444 ? BlockArea * 4 : BlockArea * 6;
            int startCh = sampling == SamplingYuv444 ? 1 : 3;
            for (int ch = startCh; ch < channels; ch++)
            {
                rowSamples[srcOffset + k + BlockArea] = unchecked((sbyte)(rowSamples[srcOffset + k + BlockArea] + rowSamples[srcOffset + k]));
                rowSamples[srcOffset + k + BlockArea * 2] = unchecked((sbyte)(rowSamples[srcOffset + k + BlockArea * 2] + rowSamples[srcOffset + k]));
                rowSamples[srcOffset + k + BlockArea * 3] = unchecked((sbyte)(rowSamples[srcOffset + k + BlockArea * 3] + rowSamples[srcOffset + k]));
                k += BlockArea * 4;
            }
        }

        Span<int> iqParamOffset = stackalloc int[16];
        iqParamOffset[0] = iqParamOffset[1] = iqParamOffset[2] = iqParamOffset[3] = 0;
        if (sampling == SamplingYuv444)
        {
            for (int i = 4; i < 12; i++) iqParamOffset[i] = BlockArea;
            for (int i = 12; i < blocksetCount; i++) iqParamOffset[i] = 0;
        }
        else
        {
            iqParamOffset[4] = iqParamOffset[5] = BlockArea;
            for (int i = 6; i < blocksetCount; i++) iqParamOffset[i] = 0;
        }

        for (int i = 0; i < blocksetCount; i++)
        {
            float[] dst = blocksets[i];
            int qOff = iqParamOffset[i];
            for (int j = 0; j < BlockArea; j++)
                matrixBuf[j] = rowSamples[srcOffset + j] * iqParamBuf[qOff + j];
            srcOffset += BlockArea;

            for (int j = 0; j < BlockArea; j++)
                dst[ZigZag8x8[j]] = matrixBuf[j];
        }
    }

    internal static void FastDct(float[] dst, int dstOff, int dstStep, float[] src, int srcOff, float[] work, int workOff, int degree)
    {
        if (degree == 2)
        {
            float b0 = src[srcOff] + src[srcOff + 3];
            float b2 = src[srcOff] - src[srcOff + 3];
            float b1 = src[srcOff + 1] + src[srcOff + 2];
            float b3 = src[srcOff + 1] - src[srcOff + 2];

            dst[dstOff] = 0.5f * (b0 + b1);
            dst[dstOff + dstStep * 2] = CosPi4 * (b0 - b1);

            b2 *= DctK2[0];
            b3 *= DctK2[1];
            float t0 = b2 + b3;
            float t1 = TwoCosPi4 * (b2 - b3) - t0;
            dst[dstOff + dstStep] = t0;
            dst[dstOff + dstStep * 3] = t1;
            return;
        }

        int n = 1 << degree;
        int half = n >> 1;
        for (int i = 0; i < half; i++)
        {
            work[workOff + i] = src[srcOff + i] + src[srcOff + n - 1 - i];
            work[workOff + half + i] = src[srcOff + i] - src[srcOff + n - 1 - i];
        }

        int step2 = dstStep << 1;
        FastDct(dst, dstOff, step2, work, workOff, src, srcOff, degree - 1);

        float[] kTable = degree == 3 ? DctK4 : DctK2;
        int oddSrc = workOff + half;
        int oddDst = dstOff + dstStep;
        for (int i = 0; i < half; i++)
            work[oddSrc + i] *= kTable[i];

        FastDct(dst, oddDst, step2, work, oddSrc, work, workOff, degree - 1);

        for (int i = 0, p = oddDst; i < half; i++, p += step2)
            dst[p] += dst[p];
        for (int i = 1, p = oddDst; i < half; i++, p += step2)
            dst[p + step2] -= dst[p];
    }

    internal static void FastIdct(float[] dst, int dstOff, float[] src, int srcOff, int srcStep, float[] work, int degree)
    {
        if (degree == 2)
        {
            float a0 = src[srcOff];
            float a1 = CosPi4 * src[srcOff + srcStep * 2];
            float b0 = a0 + a1;
            float b1 = a0 - a1;

            float c0 = DctK2[0] * src[srcOff + srcStep];
            float c1 = DctK2[1] * src[srcOff + srcStep * 3];
            float b2 = c0 + c1;
            float b3 = TwoCosPi4 * (c0 - c1) - b2;

            dst[dstOff] = b0 + b2;
            dst[dstOff + 3] = b0 - b2;
            dst[dstOff + 1] = b1 + b3;
            dst[dstOff + 2] = b1 - b3;
            return;
        }

        int n = 1 << degree;
        int half = n >> 1;
        int step2 = srcStep << 1;
        FastIdct(dst, dstOff, src, srcOff, step2, work, degree - 1);

        float[] kTable = degree == 3 ? DctK4 : DctK2;
        int oddDst = dstOff + half;
        for (int i = 0, p = srcOff + srcStep; i < half; i++, p += step2)
            work[i] = src[p] * kTable[i];

        FastDct(dst, oddDst, 1, work, 0, work, half, degree - 1);

        for (int i = 0; i < half; i++)
            dst[oddDst + i] += dst[oddDst + i];
        for (int i = 1; i < half; i++)
            dst[oddDst + i] -= dst[oddDst + i - 1];

        int quad = half >> 1;
        for (int i = 0; i < quad; i++)
        {
            float r0 = dst[dstOff + i] + dst[dstOff + half + i];
            float r3 = dst[dstOff + i] - dst[dstOff + half + i];
            float r1 = dst[dstOff + half - 1 - i] + dst[dstOff + n - 1 - i];
            float r2 = dst[dstOff + half - 1 - i] - dst[dstOff + n - 1 - i];

            dst[dstOff + i] = r0;
            dst[dstOff + half - 1 - i] = r1;
            dst[dstOff + half + i] = r2;
            dst[dstOff + n - 1 - i] = r3;
        }
    }

    internal static void FastIdct8x8(float[] data)
    {
        float[] work = new float[8];
        float[] temp = new float[64];
        for (int i = 0; i < 8; i++)
            FastIdct(temp, i * 8, data, i, 8, work, 3);
        for (int i = 0; i < 8; i++)
            FastIdct(data, i * 8, temp, i, 8, work, 3);
    }

    internal static void FastILot8x8(float[] data, float[] horz, int horzOff, float[] vert, int vertOff)
    {
        for (int i = 0; i < 8; i++)
        {
            for (int j = 2, k = i + 40; j >= 0; j--, k -= 16)
            {
                float r1 = data[k];
                float r2 = data[k + 16];
                data[k] = r1 * LotRev[j].Cos + r2 * LotRev[j].Sin;
                data[k + 16] = r2 * LotRev[j].Cos - r1 * LotRev[j].Sin;
            }
        }

        for (int i = 0; i < 64; i += 16)
        {
            for (int j = 0; j < 8; j++)
            {
                int k = i + j;
                float s1 = data[k];
                float s2 = data[k + 8];
                float r1 = 0.5f * (s1 + s2);
                float r2 = 0.5f * (s1 - s2);

                float r3 = vert[vertOff + k];
                vert[vertOff + k] = r1;
                vert[vertOff + k + 8] = r2;
                data[k] = r3 + r2;
                data[k + 8] = r3 - r2;
            }
        }

        for (int i = 0; i < 64; i += 8)
        {
            for (int j = 2, k = i + 5; j >= 0; j--, k -= 2)
            {
                float r1 = data[k];
                float r2 = data[k + 2];
                data[k] = r1 * LotRev[j].Cos + r2 * LotRev[j].Sin;
                data[k + 2] = r2 * LotRev[j].Cos - r1 * LotRev[j].Sin;
            }

            for (int j = 0; j < 8; j += 2)
            {
                int k = i + j;
                float s1 = data[k];
                float s2 = data[k + 1];
                float r1 = 0.5f * (s1 + s2);
                float r2 = 0.5f * (s1 - s2);
                float r3 = horz[horzOff + k];
                horz[horzOff + k] = r1;
                horz[horzOff + k + 1] = r2;
                data[k] = r3 + r2;
                data[k + 1] = r3 - r2;
            }
        }

        FastIdct8x8(data);
    }

    private static void MatrixILot8x8(
        float[][] blocksets,
        float[] horz,
        float[] vert,
        int vertOff,
        int channels,
        int sampling)
    {
        int l = 0;
        int horzOff = 0;
        for (int i = 0; i < 2; i++)
        {
            for (int j = 0; j < 2; j++)
            {
                FastILot8x8(blocksets[l++], horz, horzOff, vert, vertOff + j * BlockArea);
            }
            horzOff += BlockArea;
        }
        vertOff += BlockArea * 2;
        if (channels < 3) return;

        if (sampling == SamplingYuv444)
        {
            for (int k = 0; k < 2; k++)
            {
                for (int i = 0; i < 2; i++)
                {
                    for (int j = 0; j < 2; j++)
                    {
                        FastILot8x8(blocksets[l++], horz, horzOff, vert, vertOff + j * BlockArea);
                    }
                    horzOff += BlockArea;
                }
                vertOff += BlockArea * 2;
            }
        }
        else if (sampling == SamplingYuv411)
        {
            for (int k = 0; k < 2; k++)
            {
                FastILot8x8(blocksets[l++], horz, horzOff, vert, vertOff);
                horzOff += BlockArea;
                vertOff += BlockArea;
            }
        }

        if (channels < 4) return;
        for (int i = 0; i < 2; i++)
        {
            for (int j = 0; j < 2; j++)
            {
                FastILot8x8(blocksets[l++], horz, horzOff, vert, vertOff + j * BlockArea);
            }
            horzOff += BlockArea;
        }
    }

    private static void BlockScaling444(
        int x,
        int y,
        bool isLot,
        int channels,
        float[][] blocksets,
        sbyte[] scratch,
        sbyte[] yuvImage,
        int yuvPixelBytes,
        int yuvLineBytes)
    {
        int blockOffset = isLot ? 1 : 0;
        for (int i = 0; i < 2; i++)
        {
            int yPos = y * 2 + i - blockOffset;
            if (yPos < 0) continue;
            for (int j = 0; j < 2; j++)
            {
                int xPos = x * 2 + j - blockOffset;
                if (xPos < 0) continue;
                int k = i * 2 + j;

                FloatToUnsignedSByte(blocksets[k], scratch);
                StoreChannel(xPos, yPos, 0, scratch, yuvImage, yuvPixelBytes, yuvLineBytes);
                if (channels < 3) continue;

                FloatToSignedSByte(blocksets[k + 4], scratch);
                StoreChannel(xPos, yPos, 1, scratch, yuvImage, yuvPixelBytes, yuvLineBytes);

                FloatToSignedSByte(blocksets[k + 8], scratch);
                StoreChannel(xPos, yPos, 2, scratch, yuvImage, yuvPixelBytes, yuvLineBytes);

                if (channels < 4) continue;
                FloatToUnsignedSByte(blocksets[k + 12], scratch);
                StoreChannel(xPos, yPos, 3, scratch, yuvImage, yuvPixelBytes, yuvLineBytes);
            }
        }
    }

    private static void BlockScaling411(
        int x,
        int y,
        bool isLot,
        int channels,
        float[][] blocksets,
        sbyte[] scratch,
        sbyte[] yuvImage,
        int yuvPixelBytes,
        int yuvLineBytes)
    {
        int blockOffset = isLot ? 1 : 0;
        for (int i = 0; i < 2; i++)
        {
            int yPos = y * 2 + i - blockOffset * 2;
            if (yPos < 0) continue;
            for (int j = 0; j < 2; j++)
            {
                int xPos = x * 2 + j - blockOffset * 2;
                if (xPos < 0) continue;
                int k = i * 2 + j;

                FloatToUnsignedSByte(blocksets[k], scratch);
                StoreChannel(xPos, yPos, 0, scratch, yuvImage, yuvPixelBytes, yuvLineBytes);

                if (channels < 4) continue;
                FloatToUnsignedSByte(blocksets[k + 6], scratch);
                StoreChannel(xPos, yPos, 3, scratch, yuvImage, yuvPixelBytes, yuvLineBytes);
            }
        }

        if (channels < 3) return;
        int cy = y - blockOffset;
        int cx = x - blockOffset;
        if (cy < 0 || cx < 0) return;

        FloatToSignedSByte(blocksets[4], scratch);
        StoreChannelX2(cx, cy, 1, scratch, yuvImage, yuvPixelBytes, yuvLineBytes);

        FloatToSignedSByte(blocksets[5], scratch);
        StoreChannelX2(cx, cy, 2, scratch, yuvImage, yuvPixelBytes, yuvLineBytes);
    }

    private static void StoreChannel(int xBlock, int yBlock, int channel, sbyte[] src, sbyte[] dst, int pixelBytes, int lineBytes)
    {
        int dstBase = yBlock * BlockSize * lineBytes + xBlock * BlockSize * pixelBytes + channel;
        int s = 0;
        for (int y = 0; y < BlockSize; y++)
        {
            int d = dstBase;
            for (int x = 0; x < BlockSize; x++)
            {
                dst[d] = src[s++];
                d += pixelBytes;
            }
            dstBase += lineBytes;
        }
    }

    private static void StoreChannelX2(int xBlock, int yBlock, int channel, sbyte[] src, sbyte[] dst, int pixelBytes, int lineBytes)
    {
        int dstBase = yBlock * 16 * lineBytes + xBlock * 16 * pixelBytes + channel;
        int s = 0;
        for (int y = 0; y < BlockSize; y++)
        {
            int d = dstBase;
            for (int x = 0; x < BlockSize; x++)
            {
                sbyte v = src[s++];
                dst[d] = v;
                dst[d + pixelBytes] = v;
                dst[d + lineBytes] = v;
                dst[d + lineBytes + pixelBytes] = v;
                d += pixelBytes * 2;
            }
            dstBase += lineBytes * 2;
        }
    }

    private static void ConvertYuvToRgbInPlace(sbyte[] yuv, int width, int height, int pixelBytes, int lineBytes, CancellationToken ct)
    {
        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            int p = y * lineBytes;
            for (int x = 0; x < width; x++, p += pixelBytes)
            {
                int cy = unchecked((byte)yuv[p]);
                int u = yuv[p + 1];
                int v = yuv[p + 2];

                int b = Math.Clamp(cy + ((u * 7) >> 2), 0, 255);
                int g = Math.Clamp(cy - ((u * 3 + v * 6) >> 3), 0, 255);
                int r = Math.Clamp(cy + ((v * 3) >> 1), 0, 255);

                yuv[p] = unchecked((sbyte)b);
                yuv[p + 1] = unchecked((sbyte)g);
                yuv[p + 2] = unchecked((sbyte)r);
            }
        }
    }

    private static int RoundToInt(float r) =>
        r >= 0.0f ? (int)Math.Floor(r + 0.5) : (int)Math.Ceiling(r - 0.5);

    private static void FloatToUnsignedSByte(float[] src, sbyte[] dst)
    {
        for (int i = 0; i < BlockArea; i++)
            dst[i] = unchecked((sbyte)Math.Clamp(RoundToInt(src[i]), 0, 255));
    }

    private static void FloatToSignedSByte(float[] src, sbyte[] dst)
    {
        for (int i = 0; i < BlockArea; i++)
            dst[i] = (sbyte)Math.Clamp(RoundToInt(src[i]), -128, 127);
    }

    private static int[] BuildZigZag8x8()
    {
        int[] table = new int[BlockArea];
        int i = 0, x = 0, y = 0;
        while (true)
        {
            while (true)
            {
                table[i++] = x + y * BlockSize;
                if (i >= BlockArea) return table;
                x++;
                y--;
                if (x >= BlockSize) { x--; y += 2; break; }
                if (y < 0) { y = 0; break; }
            }
            while (true)
            {
                table[i++] = x + y * BlockSize;
                if (i >= BlockArea) return table;
                y++;
                x--;
                if (y >= BlockSize) { y--; x += 2; break; }
                if (x < 0) { x = 0; break; }
            }
        }
    }
}
