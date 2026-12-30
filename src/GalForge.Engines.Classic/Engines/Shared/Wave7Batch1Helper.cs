// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

internal static class Wave7Batch1Helper
{
    internal static bool IsAllZeroOrStandardMagic(IBinarySource s, ResourceLimits l)
    {
        if (s.Length <= 0 || l.MaxProbeBytes <= 0) return true;
        int probeLen = (int)Math.Min(32, Math.Min(s.Length, l.MaxProbeBytes));
        byte[] buf = new byte[probeLen];
        s.ReadExactlyAt(0, buf);
        bool allZero = true;
        for (int i = 0; i < buf.Length; i++)
        {
            if (buf[i] != 0) { allZero = false; break; }
        }
        if (allZero) return true;
        if (buf.Length >= 8 && buf[0] == 0x89 && buf.AsSpan(1, 7).SequenceEqual("PNG\r\n\x1A\n"u8)) return true;
        if (buf.Length >= 6 && (buf.AsSpan(0, 6).SequenceEqual("GIF87a"u8) || buf.AsSpan(0, 6).SequenceEqual("GIF89a"u8))) return true;
        if (buf.Length >= 4 && buf.AsSpan(0, 4).SequenceEqual("OggS"u8)) return true;
        if (buf.Length >= 4 && buf.AsSpan(0, 4).SequenceEqual("RIFF"u8)) return true;
        if (buf.Length >= 4 && (buf.AsSpan(0, 4).SequenceEqual("PK\x03\x04"u8) || buf.AsSpan(0, 4).SequenceEqual("PK\x05\x06"u8))) return true;
        if (buf.Length >= 3 && buf[0] == 0xFF && buf[1] == 0xD8 && buf[2] == 0xFF) return true;
        if (buf.Length >= 3 && buf.AsSpan(0, 3).SequenceEqual("ID3"u8)) return true;
        if (buf.Length >= 2 && buf[0] == (byte)'B' && buf[1] == (byte)'M') return true;
        if (buf.Length >= 2 && buf[0] == (byte)'M' && buf[1] == (byte)'Z') return true;
        if (buf.Length >= 4 && buf.AsSpan(0, 4).SequenceEqual("\x7fELF"u8)) return true;
        if (buf.Length >= 2 && buf[0] == 0xFF && (buf[1] & 0xE0) == 0xE0 && (buf[1] & 0x06) != 0) return true;
        if (buf.Length >= 8 && buf.AsSpan(4, 4).SequenceEqual("ftyp"u8)) return true;
        return false;
    }

    internal static bool IsValidBmpHeader(ReadOnlySpan<byte> buf, long fileLength, ResourceLimits limits)
    {
        if (buf.Length < 26 || buf[0] != (byte)'B' || buf[1] != (byte)'M') return false;
        if (buf[6] != 0 || buf[7] != 0 || buf[8] != 0 || buf[9] != 0) return false;
        uint dataOffset = U32(buf, 10);
        uint dibSize = U32(buf, 14);
        if (dibSize is not (12 or 40 or 52 or 56 or 108 or 124)) return false;
        if (dataOffset < 14 + dibSize || (fileLength > 0 && dataOffset >= fileLength)) return false;
        int w, h, planes, bpp;
        if (dibSize == 12)
        {
            w = U16(buf, 18);
            h = U16(buf, 20);
            planes = U16(buf, 22);
            bpp = U16(buf, 24);
        }
        else
        {
            if (buf.Length < 30) return false;
            w = I32(buf, 18);
            h = I32(buf, 22);
            if (h == int.MinValue) return false;
            h = Math.Abs(h);
            planes = U16(buf, 26);
            bpp = U16(buf, 28);
        }
        if (planes != 1 || bpp is not (1 or 4 or 8 or 16 or 24 or 32)) return false;
        if (w <= 0 || h <= 0 || w > limits.MaxImageDimension || h > limits.MaxImageDimension) return false;
        return (long)w * h * 4 <= limits.MaxDecodedImageBytes;
    }

    internal static bool IsValidPngHeader(ReadOnlySpan<byte> buf, ResourceLimits limits)
    {
        if (buf.Length < 24) return false;
        ReadOnlySpan<byte> sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (!buf[..8].SequenceEqual(sig)) return false;
        if (BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(8, 4)) != 13) return false;
        if (!buf.Slice(12, 4).SequenceEqual("IHDR"u8)) return false;
        int w = BinaryPrimitives.ReadInt32BigEndian(buf.Slice(16, 4));
        int h = BinaryPrimitives.ReadInt32BigEndian(buf.Slice(20, 4));
        if (w <= 0 || h <= 0 || w > limits.MaxImageDimension || h > limits.MaxImageDimension) return false;
        return (long)w * h * 4 <= limits.MaxDecodedImageBytes;
    }

    internal static bool IsCleanName(string name) =>
        !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl) && !name.Contains('\0');

    internal static bool IsStrictFileName(string name)
    {
        if (!IsCleanName(name)) return false;
        foreach (char ch in name)
        {
            if (ch is '<' or '>' or ':' or '"' or '|' or '?' or '*')
                return false;
        }
        return true;
    }

    internal static string DecodeSjisOrLenient(ReadOnlySpan<byte> raw)
    {
        int end = raw.IndexOf((byte)0);
        if (end >= 0) raw = raw[..end];
        if (raw.IsEmpty) return string.Empty;
        try { return Sjis.GetString(raw); }
        catch (DecoderFallbackException) { return NameLenient(raw); }
    }

    internal static string ReadUtf8Fixed(ReadOnlySpan<byte> raw)
    {
        int end = raw.IndexOf((byte)0);
        if (end >= 0) raw = raw[..end];
        return raw.IsEmpty ? string.Empty : Utf8.GetString(raw);
    }

    internal static byte[] UnpackLzssToEnd(ReadOnlySpan<byte> src, long maxBytes, CancellationToken ct, byte frameFill = 0, int initPos = 0xFEE)
    {
        byte[] frame = new byte[0x1000];
        if (frameFill != 0) Array.Fill(frame, frameFill);
        using var ms = new MemoryStream();
        int srcPos = 0;
        int framePos = initPos & 0xFFF;
        int flags = 0;
        long total = 0;

        while (srcPos < src.Length)
        {
            if ((total & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            flags >>= 1;
            if ((flags & 0x100) == 0)
            {
                if (srcPos >= src.Length) break;
                flags = src[srcPos++] | 0xFF00;
            }
            if ((flags & 1) != 0)
            {
                if (srcPos >= src.Length) break;
                byte b = src[srcPos++];
                total++;
                if (total > maxBytes || total > Array.MaxLength)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "LZSS output exceeds limit.");
                ms.WriteByte(b);
                frame[framePos] = b;
                framePos = (framePos + 1) & 0xFFF;
            }
            else
            {
                if (srcPos + 1 >= src.Length) break;
                int lo = src[srcPos++];
                int hi = src[srcPos++];
                int offset = lo | ((hi & 0xF0) << 4);
                int count = (hi & 0x0F) + 3;
                for (int i = 0; i < count; i++)
                {
                    byte b = frame[(offset + i) & 0xFFF];
                    total++;
                    if (total > maxBytes || total > Array.MaxLength)
                        throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "LZSS output exceeds limit.");
                    ms.WriteByte(b);
                    frame[framePos] = b;
                    framePos = (framePos + 1) & 0xFFF;
                }
            }
        }
        return ms.ToArray();
    }

    internal static void CopyOverlapped(byte[] output, int src, int dst, int count)
    {
        Require(src >= 0 && dst >= 0 && count >= 0 && src < output.Length && (long)dst + count <= output.Length,
            "Invalid back-reference range.");
        for (int i = 0; i < count; i++)
            output[dst + i] = output[src + i];
    }

    internal static byte[] Bgr555ToRgba(ReadOnlySpan<byte> src, int width, int height, int stride, bool flipVertical = false)
    {
        byte[] rgba = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
        {
            int srcY = flipVertical ? height - 1 - y : y;
            int rowOff = srcY * stride;
            int dstRow = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                ushort v = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(rowOff + x * 2, 2));
                int d = dstRow + x * 4;
                rgba[d] = (byte)(((v >> 10) & 0x1F) * 255 / 31);
                rgba[d + 1] = (byte)(((v >> 5) & 0x1F) * 255 / 31);
                rgba[d + 2] = (byte)((v & 0x1F) * 255 / 31);
                rgba[d + 3] = 255;
            }
        }
        return rgba;
    }

    internal static byte[] Indexed4ToRgba(ReadOnlySpan<byte> src, ReadOnlySpan<byte> paletteRgb, int width, int height, int stride)
    {
        byte[] rgba = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
        {
            int rowOff = y * stride;
            int dstRow = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                byte b = src[rowOff + (x >> 1)];
                int idx = (x & 1) == 0 ? (b >> 4) : (b & 0x0F);
                int p = idx * 3;
                int d = dstRow + x * 4;
                rgba[d] = paletteRgb[p];
                rgba[d + 1] = paletteRgb[p + 1];
                rgba[d + 2] = paletteRgb[p + 2];
                rgba[d + 3] = 255;
            }
        }
        return rgba;
    }

    internal static string BaseFileName(string path) =>
        Path.GetFileName(path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar));

    internal static async ValueTask<IBinarySource?> TryOpenCompanionCaseAsync(
        ICompanionResolver resolver, string fileName, OperationContext context)
    {
        string ext = Path.GetExtension(fileName);
        string[] candidates = [fileName, Path.ChangeExtension(fileName, ext.ToUpperInvariant()),
            Path.ChangeExtension(fileName, ext.ToLowerInvariant()), fileName.ToLowerInvariant(), fileName.ToUpperInvariant()];
        foreach (string candidate in candidates.Distinct(StringComparer.Ordinal))
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var opened = await resolver.TryOpenCompanionAsync(candidate, context).ConfigureAwait(false);
            if (opened.IsSuccess) return opened.Value;
        }
        return null;
    }

    internal static bool TryReadIpfHeader(
        IBinarySource s,
        ResourceLimits limits,
        out string formatString,
        out bool hasPalette,
        out bool hasBitmap,
        out long fmtOffset,
        out int fmtSize,
        out long palOffset,
        out int palSize,
        out long dataOffset)
    {
        formatString = string.Empty;
        hasPalette = false;
        hasBitmap = false;
        fmtOffset = 0x14;
        fmtSize = 0;
        palOffset = 0;
        palSize = 0;
        dataOffset = 0;

        if (s.Length < 0x14 || limits.MaxProbeBytes < 0x14) return false;
        if (!Magic(s, "RIFF"u8) || !Magic(s, "fmt "u8, 0x0C)) return false;
        fmtSize = s.ReadInt32LE(0x10);
        if (fmtSize < 0x24 || fmtSize > limits.MaxMetadataBytes) return false;
        long afterFmt = checked(0x14L + fmtSize);
        if (afterFmt > s.Length) return false;

        if (limits.MaxProbeBytes < 0x2C) return false;
        byte[] fmtHeader = s.ReadBytesAt(0, 0x2C);
        if (afterFmt < 0x2C) return false;
        int end = fmtHeader.AsSpan(8, 8).IndexOf((byte)0);
        formatString = Encoding.ASCII.GetString(fmtHeader.AsSpan(8, end < 0 ? 8 : end));
        hasPalette = I32(fmtHeader, 0x18) != 0;
        hasBitmap = I32(fmtHeader, 0x28) != 0;

        long pos = afterFmt;
        if (hasPalette)
        {
            if (pos + 8 > s.Length) return false;
            if (!Magic(s, "pal "u8, pos)) return false;
            palSize = s.ReadInt32LE(pos + 4);
            if (palSize < 0x24 || palSize > limits.MaxMetadataBytes) return false;
            palOffset = pos + 8;
            pos = checked(palOffset + palSize);
            if (pos > s.Length) return false;
        }
        dataOffset = pos;
        return true;
    }

    internal static bool TryReadIpfBmpInfo(
        IBinarySource s,
        long pos,
        ResourceLimits limits,
        out int width,
        out int height,
        out int offsetX,
        out int offsetY,
        out bool isCompressed,
        out long bmpOffset,
        out int bmpSize)
    {
        width = height = offsetX = offsetY = bmpSize = 0;
        isCompressed = false;
        bmpOffset = 0;
        if (pos < 0 || pos + 0x20 > s.Length) return false;
        if (!Magic(s, "bmp "u8, pos)) return false;
        bmpSize = s.ReadInt32LE(pos + 4);
        if (bmpSize < 0x1C) return false;
        byte[] info = s.ReadBytesAt(pos + 8, 0x18);
        width = U16(info, 0);
        height = U16(info, 2);
        if (width <= 0 || height <= 0 || width > limits.MaxImageDimension || height > limits.MaxImageDimension)
            return false;
        if ((long)width * height * 4 > limits.MaxDecodedImageBytes)
            return false;
        offsetX = (short)U16(info, 8);
        offsetY = (short)U16(info, 10);
        isCompressed = (info[18] & 1) != 0;
        bmpOffset = pos + 0x20;
        return bmpOffset <= s.Length;
    }

    internal static byte[] ReadMskOrG24Payload(IBinarySource s, int expectedBytes, long maxBytes, CancellationToken ct)
    {
        int avail = Size(s.Length - 8, maxBytes);
        byte[] packed = Bytes(s, 8, avail, maxBytes, ct);
        return ClassicWave4Helper.UnpackLzss(packed, expectedBytes, maxBytes, ct, frameFill: 0, initPos: 0xFEE);
    }

    internal static (int NameLength, byte NameKey, uint SizeKey, uint OffsetKey)[] LoadAi5Schemes(string tag)
    {
        if (!Wave6Schemes.TryGetScheme(tag, out var scheme) ||
            !scheme.TryGetProperty("KnownSchemes", out var known) ||
            known.ValueKind != JsonValueKind.Object)
            return [];

        var list = new List<(int, byte, uint, uint)>();
        foreach (var prop in known.EnumerateObject())
        {
            var val = prop.Value;
            if (val.ValueKind != JsonValueKind.Object) continue;
            if (!val.TryGetProperty("NameLength", out var nlEl) ||
                !val.TryGetProperty("NameKey", out var nkEl) ||
                !val.TryGetProperty("SizeKey", out var skEl) ||
                !val.TryGetProperty("OffsetKey", out var okEl))
                continue;
            int nl = nlEl.GetInt32();
            if (nl is <= 0 or > 1024) continue;
            byte nk = (byte)nkEl.GetInt32();
            uint sk = skEl.TryGetUInt32(out uint u1) ? u1 : unchecked((uint)skEl.GetInt64());
            uint ok = okEl.TryGetUInt32(out uint u2) ? u2 : unchecked((uint)okEl.GetInt64());
            list.Add((nl, nk, sk, ok));
        }
        return [.. list];
    }

    internal static string? DecryptAi5Name(ReadOnlySpan<byte> buf, byte nameKey)
    {
        byte[] dec = new byte[buf.Length];
        int n = 0;
        for (; n < buf.Length; n++)
        {
            byte b = (byte)(buf[n] ^ nameKey);
            if (b == 0) break;
            if (b < 0x20) return null;
            dec[n] = b;
        }
        if (n == 0) return null;
        string name;
        try { name = Sjis.GetString(dec.AsSpan(0, n)); }
        catch (DecoderFallbackException) { return null; }
        return IsStrictFileName(name) ? name : null;
    }

    internal static bool IsLikelyFileName(string name)
    {
        if (!IsStrictFileName(name)) return false;
        int dot = name.LastIndexOf('.');
        if (dot > 0 && dot < name.Length - 1 && name.Length - dot - 1 <= 8)
            return true;
        foreach (char ch in name)
        {
            if (ch > 0x7F && !char.IsLetterOrDigit(ch))
                return false;
        }
        return name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or '/' or '\\' || c > 0x7F);
    }
}
