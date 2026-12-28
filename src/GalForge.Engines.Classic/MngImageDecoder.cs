using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room multi-layer MNG (Multiple-image Network Graphics) decoder.
/// Extracts embedded PNG frames (IHDR..IEND) with MHDR canvas dimensions,
/// DEFI/oFFs offsets, MNG-LC global PLTE/tRNS substitution, and tEXt layer metadata.
/// </summary>
public sealed class MngImageDecoder()
    : ClassicImage("image.mng", "MNG (Multiple-image Network Graphics)", "MNG", ".mng")
{
    private const int MinHeaderBytes = 24;
    private const int MinFileBytes = 48;
    private const int MhdrPayloadLength = 28;

    private static ReadOnlySpan<byte> MngSignature => [0x8A, 0x4D, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private readonly record struct ChunkSlice(int Offset, int Length);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < MinHeaderBytes || s.Length < MinFileBytes)
            return false;

        Span<byte> head = stackalloc byte[MinHeaderBytes];
        s.ReadExactlyAt(0, head);
        if (!head[..8].SequenceEqual(MngSignature))
            return false;
        if (BinaryPrimitives.ReadUInt32BigEndian(head.Slice(8, 4)) != MhdrPayloadLength ||
            !head.Slice(12, 4).SequenceEqual("MHDR"u8))
            return false;

        uint frameWidth = BinaryPrimitives.ReadUInt32BigEndian(head.Slice(16, 4));
        uint frameHeight = BinaryPrimitives.ReadUInt32BigEndian(head.Slice(20, 4));
        return frameWidth <= (uint)limits.MaxImageDimension && frameHeight <= (uint)limits.MaxImageDimension;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] data = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        Require(data.Length >= MinFileBytes &&
                data.AsSpan(0, 8).SequenceEqual(MngSignature) &&
                BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(8, 4)) == MhdrPayloadLength &&
                data.AsSpan(12, 4).SequenceEqual("MHDR"u8),
            "Invalid MNG header.");

        int mhdrWidth = checked((int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(16, 4)));
        int mhdrHeight = checked((int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(20, 4)));
        int? canvasWidth = mhdrWidth > 0 ? mhdrWidth : null;
        int? canvasHeight = mhdrHeight > 0 ? mhdrHeight : null;

        var images = new List<DecodedImage>();
        try
        {
            long usedDecodedBytes = 0;
            ChunkSlice? globalPlte = null;
            ChunkSlice? globalTrns = null;
            (int X, int Y)? pendingDefi = null;

            bool inPng = false;
            bool inJng = false;
            int ihdrPos = -1;
            int frameWidth = 0;
            int frameHeight = 0;
            bool needsGlobalSubstitution = false;
            (int X, int Y)? offsOffset = null;
            string? frameTitle = null;
            var frameMeta = new Dictionary<string, string>(StringComparer.Ordinal);

            int pos = MinFileBytes;
            while (pos + 12 <= data.Length)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                uint chunkLenU = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4));
                Require(chunkLenU <= int.MaxValue && pos + 12L + chunkLenU <= data.Length,
                    "Truncated MNG chunk.");

                int chunkLen = (int)chunkLenU;
                int payloadPos = pos + 8;
                int totalChunkLen = 12 + chunkLen;
                ReadOnlySpan<byte> tag = data.AsSpan(pos + 4, 4);

                if (tag.SequenceEqual("MEND"u8))
                {
                    Require(!inPng && !inJng, "Unterminated embedded image before MEND.");
                    break;
                }

                if (!inPng && !inJng)
                {
                    if (tag.SequenceEqual("DEFI"u8))
                    {
                        if (chunkLen >= 12)
                        {
                            int ox = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(payloadPos + 4, 4));
                            int oy = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(payloadPos + 8, 4));
                            pendingDefi = (ox, oy);
                        }
                    }
                    else if (tag.SequenceEqual("PLTE"u8))
                    {
                        if (chunkLen > 0)
                            globalPlte = new ChunkSlice(pos, totalChunkLen);
                    }
                    else if (tag.SequenceEqual("tRNS"u8))
                    {
                        if (chunkLen > 0)
                            globalTrns = new ChunkSlice(pos, totalChunkLen);
                    }
                    else if (tag.SequenceEqual("JHDR"u8))
                    {
                        inJng = true;
                        pendingDefi = null;
                    }
                    else if (tag.SequenceEqual("IHDR"u8))
                    {
                        Require(chunkLen == 13, "Invalid embedded PNG IHDR length in MNG.");
                        uint wU = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(payloadPos, 4));
                        uint hU = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(payloadPos + 4, 4));
                        Require(wU > 0 && hU > 0 && wU <= int.MaxValue && hU <= int.MaxValue,
                            "Invalid embedded PNG dimensions in MNG.");

                        frameWidth = (int)wU;
                        frameHeight = (int)hU;
                        inPng = true;
                        ihdrPos = pos;
                        needsGlobalSubstitution = false;
                        offsOffset = null;
                        frameTitle = null;
                        frameMeta.Clear();
                    }
                }
                else if (inJng)
                {
                    if (tag.SequenceEqual("IEND"u8))
                        inJng = false;
                }
                else
                {
                    Require(!tag.SequenceEqual("IHDR"u8), "Nested IHDR chunk without IEND in MNG.");

                    if (tag.SequenceEqual("PLTE"u8) && chunkLen == 0 && globalPlte is not null)
                    {
                        needsGlobalSubstitution = true;
                    }
                    else if (tag.SequenceEqual("tRNS"u8) && chunkLen == 0 && globalTrns is not null)
                    {
                        needsGlobalSubstitution = true;
                    }
                    else if (tag.SequenceEqual("oFFs"u8) && chunkLen == 9 && data[payloadPos + 8] == 0)
                    {
                        int ox = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(payloadPos, 4));
                        int oy = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(payloadPos + 4, 4));
                        offsOffset = (ox, oy);
                    }
                    else if (tag.SequenceEqual("tEXt"u8) && chunkLen > 0)
                    {
                        ParseLayerText(data.AsSpan(payloadPos, chunkLen), ref frameTitle, frameMeta);
                    }
                    else if (tag.SequenceEqual("IEND"u8))
                    {
                        Require(chunkLen == 0, "Invalid embedded PNG IEND length in MNG.");
                        Size(images.Count + 1L, c.Limits.MaxEntryCount);
                        Pixels(frameWidth, frameHeight, c.Limits, usedDecodedBytes);

                        int iendEnd = pos + totalChunkLen;
                        byte[] pngBytes = needsGlobalSubstitution
                            ? BuildSubstitutedPng(data, ihdrPos, iendEnd, globalPlte, globalTrns)
                            : BuildStandalonePng(data, ihdrPos, iendEnd);

                        var (decW, decH, rgba) = SkiaImageRgba.Decode(pngBytes, c.Limits, c.CancellationToken);
                        Require(decW == frameWidth && decH == frameHeight,
                            "Embedded PNG decoded dimensions do not match IHDR.");
                        usedDecodedBytes = checked(usedDecodedBytes + rgba.Length);

                        (int X, int Y) offset = pendingDefi ?? offsOffset ?? (0, 0);
                        int frameIndex = images.Count;
                        var metadata = new Dictionary<string, string>(frameMeta, StringComparer.Ordinal)
                        {
                            ["mng.frame"] = frameIndex.ToString(CultureInfo.InvariantCulture)
                        };
                        images.Add(new DecodedImage(decW, decH, rgba, metadata: metadata)
                        {
                            Name = !string.IsNullOrWhiteSpace(frameTitle)
                                ? frameTitle
                                : $"frame-{frameIndex}",
                            OffsetX = offset.X,
                            OffsetY = offset.Y,
                            CanvasWidth = canvasWidth,
                            CanvasHeight = canvasHeight
                        });

                        inPng = false;
                        ihdrPos = -1;
                        pendingDefi = null;
                    }
                }

                pos += totalChunkLen;
            }

            Require(!inPng && !inJng, "Truncated embedded image in MNG.");
            if (images.Count == 0)
                throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "MNG contains no decodable PNG frames.");

            return ValueTask.FromResult(new DecodedImageSet(images)
            {
                CanvasWidth = canvasWidth,
                CanvasHeight = canvasHeight
            });
        }
        catch
        {
            foreach (var image in images)
                image.Dispose();
            throw;
        }
    }

    private static void ParseLayerText(
        ReadOnlySpan<byte> payload, ref string? frameTitle, Dictionary<string, string> frameMeta)
    {
        int nul = payload.IndexOf((byte)0);
        if (nul <= 0)
            return;

        string key = Encoding.Latin1.GetString(payload[..nul]);
        string val = NameLenient(payload[(nul + 1)..]).Trim();
        if (key.Equals("Title", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(val))
            {
                frameTitle = val;
                frameMeta["mng.title"] = val;
            }
        }
        else if (key.Equals("Group", StringComparison.OrdinalIgnoreCase))
        {
            frameMeta["mng.group"] = val;
        }
        else if (key.Equals("Mode", StringComparison.OrdinalIgnoreCase))
        {
            frameMeta["mng.mode"] = val;
        }
        else if (key.Equals("Opacity", StringComparison.OrdinalIgnoreCase))
        {
            frameMeta["mng.opacity"] = val;
        }
        else if (key.Equals("Visible", StringComparison.OrdinalIgnoreCase))
        {
            frameMeta["mng.visible"] = val;
        }
    }

    private static byte[] BuildStandalonePng(byte[] data, int ihdrPos, int iendEnd)
    {
        int bodyLen = iendEnd - ihdrPos;
        var png = new byte[PngSignature.Length + bodyLen];
        PngSignature.CopyTo(png);
        data.AsSpan(ihdrPos, bodyLen).CopyTo(png.AsSpan(PngSignature.Length));
        return png;
    }

    private static byte[] BuildSubstitutedPng(
        byte[] data, int ihdrPos, int iendEnd, ChunkSlice? globalPlte, ChunkSlice? globalTrns)
    {
        int estimated = PngSignature.Length + (iendEnd - ihdrPos) +
                        (globalPlte?.Length ?? 0) + (globalTrns?.Length ?? 0);
        using var ms = new MemoryStream(estimated);
        ms.Write(PngSignature);

        int pos = ihdrPos;
        while (pos < iendEnd)
        {
            int chunkLen = checked((int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4)));
            int totalChunkLen = 12 + chunkLen;
            ReadOnlySpan<byte> tag = data.AsSpan(pos + 4, 4);

            if (chunkLen == 0 && tag.SequenceEqual("PLTE"u8) && globalPlte is { } gp)
                ms.Write(data, gp.Offset, gp.Length);
            else if (chunkLen == 0 && tag.SequenceEqual("tRNS"u8) && globalTrns is { } gt)
                ms.Write(data, gt.Offset, gt.Length);
            else
                ms.Write(data, pos, totalChunkLen);

            pos += totalChunkLen;
        }

        return ms.ToArray();
    }
}
