using System.Buffers.Binary;

namespace GalForge.Core.Media;

/// <summary>Recognize common image containers without decoding their pixels.</summary>
public static class StandardImageSniffer
{
    public static string? Detect(ReadOnlySpan<byte> header)
    {
        if (header.StartsWith<byte>([137, 80, 78, 71, 13, 10, 26, 10])) return "image.png";
        if (header.StartsWith<byte>([0xFF, 0xD8, 0xFF])) return "image.jpeg";
        if (header.StartsWith("GIF87a"u8) || header.StartsWith("GIF89a"u8)) return "image.gif";
        if (header.Length >= 12 && header.StartsWith("RIFF"u8) && header[8..].StartsWith("WEBP"u8))
            return "image.webp";
        if (header.Length >= 18 && header.StartsWith("BM"u8) &&
            BinaryPrimitives.ReadUInt32LittleEndian(header[14..]) is 12 or 40 or 52 or 56 or 64 or 108 or 124)
            return "image.bmp";
        return null;
    }
}
