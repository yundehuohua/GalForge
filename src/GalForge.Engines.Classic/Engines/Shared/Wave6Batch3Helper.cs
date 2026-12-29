// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

internal static class Wave6Batch3Helper
{
    internal static bool HasStandardMediaOrArchiveMagic(IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 4 || l.MaxProbeBytes < 4) return false;
        int probeLen = (int)Math.Min(16, Math.Min(s.Length, l.MaxProbeBytes));
        byte[] h = s.ReadBytesAt(0, probeLen);
        if (h.Length >= 8 && h.AsSpan(0, 8).SequenceEqual("\x89PNG\r\n\x1A\n"u8)) return true;
        if (h.Length >= 6 && (h.AsSpan(0, 6).SequenceEqual("GIF87a"u8) || h.AsSpan(0, 6).SequenceEqual("GIF89a"u8))) return true;
        if (h.Length >= 4 && h.AsSpan(0, 4).SequenceEqual("OggS"u8)) return true;
        if (h.Length >= 4 && h.AsSpan(0, 4).SequenceEqual("RIFF"u8)) return true;
        if (h.Length >= 4 && (h.AsSpan(0, 4).SequenceEqual("PK\x03\x04"u8) || h.AsSpan(0, 4).SequenceEqual("PK\x05\x06"u8))) return true;
        if (h.Length >= 3 && h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF) return true;
        if (h.Length >= 3 && h.AsSpan(0, 3).SequenceEqual("ID3"u8)) return true;
        if (h.Length >= 2 && h[0] == (byte)'B' && h[1] == (byte)'M') return true;
        if (h.Length >= 2 && h[0] == 0xFF && (h[1] & 0xE0) == 0xE0) return true;
        if (h.Length >= 8 && h.AsSpan(4, 4).SequenceEqual("ftyp"u8)) return true;
        return false;
    }

    internal static void CopyOverlapped(byte[] buffer, int src, int dst, int count)
    {
        Require(count >= 0 && src >= 0 && src < dst && dst <= buffer.Length && count <= buffer.Length - dst,
            "Invalid back-reference range.");
        for (int i = 0; i < count; i++)
            buffer[dst + i] = buffer[src + i];
    }

    internal static byte[] ReadCStringBytes(IBinarySource s, ref long pos, int maxLen, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        int available = (int)Math.Min(maxLen, s.Length - pos);
        Require(available > 0, "Unexpected end of stream reading entry name.");
        byte[] buf = new byte[available];
        int read = s.ReadAt(pos, buf);
        int zero = Array.IndexOf(buf, (byte)0, 0, read);
        Require(zero > 0, "Unterminated or empty entry name.");
        pos += zero + 1;
        return buf.AsSpan(0, zero).ToArray();
    }

    internal static byte[] DecodeKaguyaPlanes(byte[] raw, int width, int height, int channels) => channels switch
    {
        1 => ClassicWave4Helper.Gray8ToRgba(raw, width, height, width, flipVertical: true),
        3 => ClassicWave4Helper.Bgr24ToRgba(raw, width, height, width * 3, flipVertical: true),
        _ => ClassicWave4Helper.BgraToRgba(raw, width, height, width * 4, flipVertical: true)
    };
}
