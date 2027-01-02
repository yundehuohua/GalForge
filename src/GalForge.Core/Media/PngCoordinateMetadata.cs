using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using GalForge.Core.IO;
using GalForge.Core.Operations;

namespace GalForge.Core.Media;

public readonly record struct PngCoordinateInfo(
    int Width,
    int Height,
    int OffsetX,
    int OffsetY,
    bool HasOffset,
    bool IsArtemisPos = false,
    int? FrameWidth = null,
    int? FrameHeight = null,
    int FrameCount = 1,
    string? CommentMode = null);

/// <summary>
/// Reads PNG header dimensions and placement coordinates (<c>tEXt comment=pos,...</c> or <c>oFFs</c>)
/// without decoding pixel data. Stops at <c>IEND</c> or truncated probe prefixes safely.
/// </summary>
public static class PngCoordinateMetadata
{
    private const int MaxChunks = 4096;
    private const int MaxTextPayloadBytes = 65536;
    private static ReadOnlySpan<byte> PngSignature => [137, 80, 78, 71, 13, 10, 26, 10];

    public static bool TryRead(ReadOnlySpan<byte> pngBytes, out PngCoordinateInfo info, int maxDimension = 30_000)
    {
        info = default;
        if (pngBytes.Length < 33 || !pngBytes[..8].SequenceEqual(PngSignature))
            return false;

        int pos = 8;
        int width = 0, height = 0;
        bool seenIhdr = false;
        int ox = 0, oy = 0;
        bool hasOffset = false, isArtemisPos = false;
        int? frameW = null, frameH = null;
        int frameCount = 1;
        string? commentMode = null;

        for (int chunk = 0; chunk < MaxChunks && pos + 8 <= pngBytes.Length; chunk++)
        {
            uint lenU = BinaryPrimitives.ReadUInt32BigEndian(pngBytes.Slice(pos, 4));
            if (lenU > int.MaxValue) break;
            int len = (int)lenU;
            ReadOnlySpan<byte> tag = pngBytes.Slice(pos + 4, 4);
            long payloadStart = pos + 8L;
            long nextPos = payloadStart + len + 4L;

            if (tag.SequenceEqual("IHDR"u8))
            {
                if (chunk != 0 || len != 13 || payloadStart + 13 > pngBytes.Length) return false;
                uint wU = BinaryPrimitives.ReadUInt32BigEndian(pngBytes.Slice((int)payloadStart, 4));
                uint hU = BinaryPrimitives.ReadUInt32BigEndian(pngBytes.Slice((int)payloadStart + 4, 4));
                if (wU == 0 || hU == 0 || wU > (uint)maxDimension || hU > (uint)maxDimension) return false;
                width = (int)wU;
                height = (int)hU;
                seenIhdr = true;
            }
            else if (seenIhdr && tag.SequenceEqual("tEXt"u8))
            {
                if (len is > 0 and <= MaxTextPayloadBytes && payloadStart + len <= pngBytes.Length)
                {
                    if (TryParseTextChunk(pngBytes.Slice((int)payloadStart, len), width, height,
                            out int px, out int py, out int? fw, out int? fh, out int fc, out string? mode))
                    {
                        ox = px;
                        oy = py;
                        hasOffset = true;
                        isArtemisPos = true;
                        frameW = fw;
                        frameH = fh;
                        frameCount = fc;
                        commentMode = mode;
                    }
                }
            }
            else if (seenIhdr && !isArtemisPos && tag.SequenceEqual("oFFs"u8))
            {
                if (len == 9 && payloadStart + 9 <= pngBytes.Length && pngBytes[(int)payloadStart + 8] == 0)
                {
                    ox = BinaryPrimitives.ReadInt32BigEndian(pngBytes.Slice((int)payloadStart, 4));
                    oy = BinaryPrimitives.ReadInt32BigEndian(pngBytes.Slice((int)payloadStart + 4, 4));
                    hasOffset = true;
                }
            }
            else if (tag.SequenceEqual("IEND"u8))
            {
                break;
            }

            if (nextPos > pngBytes.Length || nextPos <= pos) break;
            pos = (int)nextPos;
        }

        if (!seenIhdr || !hasOffset) return false;
        info = new PngCoordinateInfo(width, height, ox, oy, true, isArtemisPos, frameW, frameH, frameCount, commentMode);
        return true;
    }

    public static bool TryRead(IBinarySource source, ResourceLimits limits, out PngCoordinateInfo info)
    {
        info = default;
        long totalLen = source.Length;
        if (totalLen < 33 || limits.MaxProbeBytes < 33) return false;

        Span<byte> hdr = stackalloc byte[12];
        if (source.ReadAt(0, hdr) < 12 || !hdr[..8].SequenceEqual(PngSignature))
            return false;

        long pos = 8;
        int width = 0, height = 0;
        bool seenIhdr = false;
        int ox = 0, oy = 0;
        bool hasOffset = false, isArtemisPos = false;
        int? frameW = null, frameH = null;
        int frameCount = 1;
        string? commentMode = null;

        Span<byte> chunkHdr = stackalloc byte[8];
        Span<byte> ihdr = stackalloc byte[13];
        Span<byte> offs = stackalloc byte[9];
        byte[]? textBuf = null;

        for (int chunk = 0; chunk < MaxChunks && pos + 8 <= totalLen; chunk++)
        {
            if (source.ReadAt(pos, chunkHdr) < 8) break;
            uint lenU = BinaryPrimitives.ReadUInt32BigEndian(chunkHdr[..4]);
            if (lenU > int.MaxValue) break;
            int len = (int)lenU;
            ReadOnlySpan<byte> tag = chunkHdr[4..8];
            long payloadStart = pos + 8L;
            long nextPos = payloadStart + len + 4L;
            if (nextPos > totalLen || nextPos <= pos) break;

            if (tag.SequenceEqual("IHDR"u8))
            {
                if (chunk != 0 || len != 13) return false;
                if (source.ReadAt(payloadStart, ihdr) < 13) return false;
                uint wU = BinaryPrimitives.ReadUInt32BigEndian(ihdr[..4]);
                uint hU = BinaryPrimitives.ReadUInt32BigEndian(ihdr[4..8]);
                if (wU == 0 || hU == 0 || wU > (uint)limits.MaxImageDimension || hU > (uint)limits.MaxImageDimension)
                    return false;
                width = (int)wU;
                height = (int)hU;
                seenIhdr = true;
            }
            else if (seenIhdr && tag.SequenceEqual("tEXt"u8))
            {
                if (len is > 0 and <= MaxTextPayloadBytes)
                {
                    if (textBuf is null || textBuf.Length < len) textBuf = new byte[Math.Max(len, 256)];
                    int read = source.ReadAt(payloadStart, textBuf.AsSpan(0, len));
                    if (read == len && TryParseTextChunk(textBuf.AsSpan(0, len), width, height,
                            out int px, out int py, out int? fw, out int? fh, out int fc, out string? mode))
                    {
                        ox = px;
                        oy = py;
                        hasOffset = true;
                        isArtemisPos = true;
                        frameW = fw;
                        frameH = fh;
                        frameCount = fc;
                        commentMode = mode;
                    }
                }
            }
            else if (seenIhdr && !isArtemisPos && tag.SequenceEqual("oFFs"u8))
            {
                if (len == 9)
                {
                    if (source.ReadAt(payloadStart, offs) == 9 && offs[8] == 0)
                    {
                        ox = BinaryPrimitives.ReadInt32BigEndian(offs[..4]);
                        oy = BinaryPrimitives.ReadInt32BigEndian(offs[4..8]);
                        hasOffset = true;
                    }
                }
            }
            else if (tag.SequenceEqual("IDAT"u8))
            {
                // Pre-IDAT metadata was already inspected; avoid seeking past megabytes of IDAT
                // during listing probes. Full reads after IDAT are still possible if small.
                if (isArtemisPos || hasOffset) break;
                if (totalLen > limits.MaxProbeBytes && nextPos >= limits.MaxProbeBytes) break;
            }
            else if (tag.SequenceEqual("IEND"u8))
            {
                break;
            }

            pos = nextPos;
        }

        if (!seenIhdr || !hasOffset) return false;
        info = new PngCoordinateInfo(width, height, ox, oy, true, isArtemisPos, frameW, frameH, frameCount, commentMode);
        return true;
    }

    private static bool TryParseTextChunk(
        ReadOnlySpan<byte> payload,
        int imgWidth,
        int imgHeight,
        out int offsetX,
        out int offsetY,
        out int? frameWidth,
        out int? frameHeight,
        out int frameCount,
        out string? commentMode)
    {
        offsetX = 0;
        offsetY = 0;
        frameWidth = null;
        frameHeight = null;
        frameCount = 1;
        commentMode = null;

        int sep = payload.IndexOf((byte)0);
        if (sep <= 0 || sep >= payload.Length - 1) return false;
        if (!payload[..sep].SequenceEqual("comment"u8) &&
            !Encoding.Latin1.GetString(payload[..sep]).Equals("comment", StringComparison.OrdinalIgnoreCase))
            return false;

        string value = Encoding.Latin1.GetString(payload[(sep + 1)..]).Trim();
        if (!value.StartsWith("pos,", StringComparison.OrdinalIgnoreCase)) return false;

        string[] parts = value.Split(',');
        if (parts.Length < 3) return false;
        if (!int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out offsetX) ||
            !int.TryParse(parts[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out offsetY))
            return false;

        if (parts.Length >= 6 &&
            int.TryParse(parts[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int w) &&
            int.TryParse(parts[4].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int h) &&
            int.TryParse(parts[5].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int count) &&
            count > 1 && w > 0 && h > 0 && w <= imgWidth && h <= imgHeight)
        {
            frameWidth = w;
            frameHeight = h;
            frameCount = count;
            if (parts.Length >= 7 && parts[6].Trim() is { Length: > 0 } mode)
                commentMode = mode;
        }

        return true;
    }
}
