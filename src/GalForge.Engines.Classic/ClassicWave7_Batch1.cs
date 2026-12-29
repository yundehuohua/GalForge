// Clean-room Wave 7 Batch 1 engine-format ports for GalForge.
// References (MIT): GARbro / GARbro-Mod ArcFormats (AdvDx, BeF, Edoire, KScript,
// Kitsunemimi, Nejii, Risa, TechnoBrain, elf).
using System.Globalization;
using System.Text.RegularExpressions;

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

// ---------------------------------------------------------------------------
// 1. AdvDx PKD archive (MAGIC: 'PACK')
// ---------------------------------------------------------------------------
public sealed class AdvDxPkdArchiveFormat()
    : ClassicArchive("archive.advdx.pkd", "AdvDX PKD", "AdvDX", ".pkd")
{
    private const int EntrySize = 0x88;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 8 + EntrySize || l.MaxProbeBytes < 8 + EntrySize) return false;
        if (!Magic(s, "PACK"u8)) return false;
        int count = s.ReadInt32LE(4);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexEnd = 8L + (long)count * EntrySize;
        if (indexEnd > s.Length) return false;

        byte key = s.ReadUInt8(0x87);
        byte[] first = s.ReadBytesAt(8, EntrySize);
        for (int i = 0; i < first.Length; i++) first[i] ^= key;
        string firstName = Wave7Batch1Helper.DecodeSjisOrLenient(first.AsSpan(0, 0x80));
        if (!Wave7Batch1Helper.IsCleanName(firstName)) return false;
        uint size = U32(first, 0x80);
        uint offset = U32(first, 0x84);
        return (long)offset + size <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        long indexSize = checked((long)count * EntrySize);
        Bounds(8, indexSize, s.Length);
        byte key = s.ReadUInt8(0x87);
        byte[] table = Bytes(s, 8, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        if (key != 0)
            for (int i = 0; i < table.Length; i++) table[i] ^= key;

        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int pos = i * EntrySize;
            string entryName = Wave7Batch1Helper.DecodeSjisOrLenient(table.AsSpan(pos, 0x80));
            Require(Wave7Batch1Helper.IsCleanName(entryName), "Invalid PKD entry name.");
            uint size = U32(table, pos + 0x80);
            uint offset = U32(table, pos + 0x84);
            Bounds(offset, size, s.Length);
            items.Add(key == 0
                ? new Item(entryName, offset, size)
                : new Item(entryName, offset, size, Decode: ctx =>
                {
                    byte[] raw = Bytes(s, offset, size, ctx.Limits.MaxExtractionBytes, ctx.CancellationToken);
                    for (int k = 0; k < raw.Length; k++) raw[k] ^= key;
                    return raw;
                }));
        }
        return items;
    }
}

// ---------------------------------------------------------------------------
// 2. BeF VZY obfuscated WAVE audio (STRUCTURAL)
// ---------------------------------------------------------------------------
public sealed class BeFVzyAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.bef.vzy";
    public string DisplayName => "BeF VZY Audio";
    public string EngineFamily => "BeF";
    public IReadOnlyList<string> KnownExtensions => [".vzy"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length < 0x2C || limits.MaxProbeBytes < 0x12)
                return FormatProbeResult.NoMatch(FormatId);
            byte[] h = source.ReadBytesAt(0, 0x12);
            if (h[0] != 0 || h[1] != 0 || h[2] != 0 || h[3] != 0)
                return FormatProbeResult.NoMatch(FormatId);
            int riffLen = I32(h, 4);
            if (riffLen < 0x20 || source.Length != riffLen + 8L)
                return FormatProbeResult.NoMatch(FormatId);
            for (int i = 8; i < 16; i++)
                if (h[i] != 0) return FormatProbeResult.NoMatch(FormatId);
            int fmtLen = U16(h, 0x10);
            if (fmtLen < 0x10 || fmtLen > riffLen)
                return FormatProbeResult.NoMatch(FormatId);
            long dataTagPos = 0x14L + fmtLen;
            if (dataTagPos + 4 > source.Length || dataTagPos + 4 > limits.MaxProbeBytes)
                return FormatProbeResult.NoMatch(FormatId);
            if (!Magic(source, "data"u8, dataTagPos))
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.95, ["BeF VZY obfuscated WAVE"]);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return FormatProbeResult.NoMatch(FormatId);
        }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (!Probe(virtualName, source, context.Limits).IsMatch)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid VZY header.", virtualName);
            int total = Size(source.Length, context.Limits.MaxMemoryCacheBytes);
            byte[] wav = new byte[total];
            await source.ReadExactlyAtAsync(0, wav, context.CancellationToken).ConfigureAwait(false);
            "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
            "WAVEfmt "u8.CopyTo(wav.AsSpan(8, 8));
            return Result<DecodedAudio>.Ok(new DecodedAudio(wav, "wav", SuggestedExtension: ".wav"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<DecodedAudio>(ex, virtualName);
        }
    }
}

// ---------------------------------------------------------------------------
// 3. BeF ALO obfuscated BMP image (STRUCTURAL)
// ---------------------------------------------------------------------------
public sealed class BeFAloImageDecoder()
    : ClassicImage("image.bef.alo", "BeF ALO Bitmap", "BeF", ".alo")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 54 || l.MaxProbeBytes < 54) return false;
        byte[] head = s.ReadBytesAt(0, 54);
        if (head[0] != 0 || head[1] != 0) return false;
        head[0] = (byte)'B';
        head[1] = (byte)'M';
        return Wave7Batch1Helper.IsValidBmpHeader(head, s.Length, l);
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

// ---------------------------------------------------------------------------
// 4. Edoire ARC archive (MAGIC: '@ARCH000')
// ---------------------------------------------------------------------------
public sealed class EdoireArcArchiveFormat()
    : ClassicArchive("archive.edoire.arc", "Edoire ARC", "Edoire", ".arc")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 20 || l.MaxProbeBytes < 8 || !Magic(s, "@ARCH000"u8)) return false;
        long indexOffset = s.ReadInt64LE(s.Length - 8);
        if (indexOffset < 8 || indexOffset > s.Length - 12) return false;
        int count = s.ReadInt32LE(indexOffset);
        return count > 0 && count <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long indexOffset = s.ReadInt64LE(s.Length - 8);
        long indexLimit = s.Length - 8;
        Size(indexLimit - indexOffset, c.Limits.MaxIndexBytes);
        Require(indexOffset >= 8 && indexOffset + 4 <= indexLimit, "Invalid Edoire ARC index offset.");
        int count = Size(s.ReadInt32LE(indexOffset), c.Limits.MaxEntryCount);
        long pos = indexOffset + 4;
        Require(count * 20L <= indexLimit - pos);
        var items = new List<Item>(count);

        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(pos + 1 <= indexLimit, "Truncated Edoire ARC index.");
            int nameLen = s.ReadUInt8(pos++);
            Require(pos + nameLen + 18 <= indexLimit, "Truncated Edoire ARC entry.");
            string entryName = Utf8.GetString(s.ReadBytesAt(pos, nameLen));
            pos += nameLen;
            long offset = s.ReadInt64LE(pos);
            pos += 8;
            long size = s.ReadInt64LE(pos);
            pos += 9; // 8-byte size + 1-byte flag
            int pathLen = s.ReadUInt8(pos++);
            Require(pos + pathLen <= indexLimit, "Truncated Edoire ARC entry path.");
            string path = pathLen > 0 ? Utf8.GetString(s.ReadBytesAt(pos, pathLen)) : string.Empty;
            pos += pathLen;
            if (path.StartsWith('/')) path = path[1..];
            if (!string.IsNullOrEmpty(path) && !path.EndsWith('/')) path += "/";
            string fullName = path + entryName;
            Require(Wave7Batch1Helper.IsCleanName(fullName), "Invalid Edoire ARC entry name.");
            Bounds(offset, size, s.Length);
            items.Add(new Item(fullName, offset, size));
        }
        return items;
    }
}

// ---------------------------------------------------------------------------
// 5. KScript KPC archive (MAGIC: 'SCRPACK1')
// ---------------------------------------------------------------------------
public sealed class KScriptKpcArchiveFormat()
    : ClassicArchive("archive.kscript.kpc", "KScript KPC", "KScript", ".kpc")
{
    private const int EntrySize = 0x20;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x10 || !Magic(s, "SCRPACK1"u8)) return false;
        int count = s.ReadInt32LE(8);
        uint indexSize = s.ReadUInt32LE(0xC);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        if (indexSize < (long)count * EntrySize || indexSize > l.MaxIndexBytes) return false;
        return 0x20L + indexSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        int indexSize = Size(s.ReadUInt32LE(0xC), c.Limits.MaxIndexBytes);
        Require(indexSize >= checked((long)count * EntrySize), "Invalid KPC index size.");
        byte[] index = Bytes(s, 0x20, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0; i < index.Length; i++) index[i] ^= 0x45;

        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int pos = i * EntrySize;
            string entryName = Wave7Batch1Helper.DecodeSjisOrLenient(index.AsSpan(pos, 0x18));
            Require(Wave7Batch1Helper.IsCleanName(entryName), "Invalid KPC entry name.");
            uint offset = U32(index, pos + 0x18);
            uint size = U32(index, pos + 0x1C);
            Bounds(offset, size, s.Length);
            items.Add(new Item(entryName, offset, size));
        }
        return items;
    }
}

// ---------------------------------------------------------------------------
// 6. KScript KGP image (MAGIC: 'GRPH')
// ---------------------------------------------------------------------------
public sealed class KScriptKgpImageDecoder()
    : ClassicImage("image.kscript.kgp", "KScript KGP", "KScript", ".kgp")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x1C + 24 || l.MaxProbeBytes < 0x1C || !Magic(s, "GRPH"u8)) return false;
        byte[] h = s.ReadBytesAt(0, 0x1C);
        byte key = (byte)(h[4] ^ h[5]);
        long dataOffset = 0x14;
        if (h[0xC] != 0)
        {
            int blk = I32(h, 0x10) / 0x10;
            if (blk < 0) return false;
            dataOffset += (long)blk * 0x18;
        }
        if (dataOffset < 0 || dataOffset + 24 > s.Length) return false;
        byte[] pngHead = s.ReadBytesAt(dataOffset, 24);
        for (int i = 0; i < pngHead.Length; i++) pngHead[i] ^= key;
        return Wave7Batch1Helper.IsValidPngHeader(pngHead, l);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, 0x1C, c.Limits.MaxMetadataBytes, c.CancellationToken);
        byte key = (byte)(h[4] ^ h[5]);
        long dataOffset = 0x14;
        int ox = 0, oy = 0;
        if (h[0xC] != 0)
        {
            int blk = I32(h, 0x10) / 0x10;
            Require(blk >= 0, "Invalid KGP offset table.");
            dataOffset += checked((long)blk * 0x18);
            ox = I32(h, 0x14);
            oy = I32(h, 0x18);
        }
        Bounds(dataOffset, 24, s.Length);
        byte[] data = Bytes(s, dataOffset, s.Length - dataOffset, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        for (int i = 0; i < data.Length; i++) data[i] ^= key;
        var (w, ht, rgba) = SkiaImageRgba.Decode(data, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, ht, rgba) { OffsetX = ox, OffsetY = oy }]));
    }
}

// ---------------------------------------------------------------------------
// 7. KScript KSL grayscale image (MAGIC: 'KSLM')
// ---------------------------------------------------------------------------
public sealed class KScriptKslImageDecoder()
    : ClassicImage("image.kscript.ksl", "KScript KSL", "KScript", ".ksl")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x14 || l.MaxProbeBytes < 0x14 || !Magic(s, "KSLM"u8)) return false;
        int dataLen = s.ReadInt32LE(8);
        uint w = s.ReadUInt32LE(0xC);
        uint h = s.ReadUInt32LE(0x10);
        if (w == 0 || h == 0 || w > (uint)l.MaxImageDimension || h > (uint)l.MaxImageDimension) return false;
        long pixels = (long)w * h;
        if (pixels * 4 > l.MaxDecodedImageBytes) return false;
        return dataLen >= pixels && 0x14L + dataLen <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, 0x14, c.Limits.MaxMetadataBytes, c.CancellationToken);
        byte key = (byte)(h[4] ^ h[5]);
        int dataLen = Size(I32(h, 8), c.Limits.MaxMemoryCacheBytes);
        int w = Size(U32(h, 0xC), c.Limits.MaxImageDimension);
        int ht = Size(U32(h, 0x10), c.Limits.MaxImageDimension);
        Pixels(w, ht, c.Limits);
        Require(dataLen >= checked((long)w * ht), "KSL payload smaller than image dimensions.");
        byte[] pixels = Bytes(s, 0x14, dataLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        for (int i = 0; i < pixels.Length; i++) pixels[i] ^= key;
        byte[] rgba = ClassicWave4Helper.Gray8ToRgba(pixels, w, ht, w);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, ht, rgba)]));
    }
}

// ---------------------------------------------------------------------------
// 8. Kitsunemimi PAK archive (MAGIC: 'FOXPAK_0' / 'FOXPAK00')
// ---------------------------------------------------------------------------
public sealed class KitsunemimiPakArchiveFormat()
    : ClassicArchive("archive.kitsunemimi.pak", "Kitsunemimi PAK", "Kitsunemimi", ".pak")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0xC || l.MaxProbeBytes < 0xC) return false;
        if (!Magic(s, "FOXPAK_0"u8) && !Magic(s, "FOXPAK00"u8)) return false;
        int count = s.ReadInt32LE(8);
        return count > 0 && count <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        long pos = 0xC;
        Require(count * 14L <= Math.Min(s.Length - pos, c.Limits.MaxIndexBytes));
        long firstData = s.Length;
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(pos + 0xD <= s.Length, "Truncated Kitsunemimi PAK index.");
            // byte priority = s.ReadUInt8(pos);
            uint offset = s.ReadUInt32LE(pos + 1);
            uint size = s.ReadUInt32LE(pos + 5);
            int nameLen = Size(s.ReadUInt32LE(pos + 9), 4096);
            pos += 0xD;
            firstData = Math.Min(firstData, offset);
            Size(pos + nameLen - 12, c.Limits.MaxIndexBytes);
            Require(pos + nameLen <= firstData);
            Require(nameLen > 0 && pos + nameLen <= s.Length, "Invalid Kitsunemimi PAK entry name length.");
            string entryName = Utf8.GetString(s.ReadBytesAt(pos, nameLen));
            pos += nameLen;
            Require(Wave7Batch1Helper.IsCleanName(entryName), "Invalid Kitsunemimi PAK entry name.");
            Bounds(offset, size, s.Length);
            items.Add(new Item(entryName, offset, size));
        }
        return items;
    }
}

// ---------------------------------------------------------------------------
// 9. NEJII CDT archive (STRUCTURAL: footer 'RK1\0')
// ---------------------------------------------------------------------------
public sealed class NejiiCdtArchiveFormat()
    : ClassicArchive("archive.nejii.cdt", "NEJII CDT", "NEJII", ".cdt", ".pdt", ".vdt", ".ovd")
{
    private const int EntrySize = 0x20;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length <= 12 || l.MaxProbeBytes < 12) return false;
        if (!Magic(s, "RK1\0"u8, s.Length - 12)) return false;
        int count = s.ReadInt32LE(s.Length - 8);
        uint indexOffset = s.ReadUInt32LE(s.Length - 4);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        return indexOffset < s.Length - 12 && (long)indexOffset + (long)count * EntrySize <= s.Length - 12;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(s.Length - 8), c.Limits.MaxEntryCount);
        long indexOffset = s.ReadUInt32LE(s.Length - 4);
        long indexSize = checked((long)count * EntrySize);
        Bounds(indexOffset, indexSize, s.Length - 12);
        byte[] table = Bytes(s, indexOffset, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);

        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int pos = i * EntrySize;
            string entryName = Wave7Batch1Helper.DecodeSjisOrLenient(table.AsSpan(pos, 0x10));
            Require(Wave7Batch1Helper.IsCleanName(entryName), "Invalid CDT entry name.");
            uint size = U32(table, pos + 0x10);
            uint unpackedSize = U32(table, pos + 0x14);
            bool isPacked = I32(table, pos + 0x18) != 0;
            uint offset = U32(table, pos + 0x1C);
            Bounds(offset, size, s.Length);
            items.Add(isPacked
                ? new Item(entryName, offset, size, unpackedSize, ctx =>
                {
                    byte[] packed = Bytes(s, offset, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return ClassicWave4Helper.UnpackLzss(packed, Size(unpackedSize, ctx.Limits.MaxMemoryCacheBytes),
                        ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken, frameFill: 0, initPos: 0xFEE);
                })
                : new Item(entryName, offset, size, unpackedSize));
        }
        return items;
    }
}

// ---------------------------------------------------------------------------
// 10. NEJII PCD audio archive (STRUCTURAL)
// ---------------------------------------------------------------------------
public sealed class NejiiPcdArchiveFormat()
    : ClassicArchive("archive.nejii.pcd", "NEJII PCD Audio", "NEJII", ".pcd")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x30 || l.MaxProbeBytes < 0x24) return false;
        if (Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l)) return false;
        byte[] h = s.ReadBytesAt(0, 0x24);
        string firstName = Wave7Batch1Helper.DecodeSjisOrLenient(h.AsSpan(0, 0x10));
        if (!Wave7Batch1Helper.IsCleanName(firstName)) return false;
        int channels = U16(h, 0x12);
        if (channels is not (1 or 2)) return false;
        uint rate = U32(h, 0x14);
        uint avgBps = U32(h, 0x18);
        uint blockAlign = (uint)U16(h, 0x1C);
        int bitsPerSample = U16(h, 0x1E);
        if (rate is 0 or > 384000) return false;
        if (bitsPerSample is not (8 or 16)) return false;
        if (blockAlign == 0 || blockAlign != (uint)(channels * (bitsPerSample / 8))) return false;
        if ((ulong)blockAlign * rate != avgBps) return false;
        uint dataLen = U32(h, 0x20);
        return 0x24L + dataLen <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        var items = new List<Item>();
        long offset = 0;
        while (offset < s.Length)
        {
            Size(items.Count + 1L, c.Limits.MaxEntryCount);
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(offset + 0x24 <= s.Length, "Truncated PCD entry header.");
            byte[] entryHdr = s.ReadBytesAt(offset, 0x20);
            string entryName = Wave7Batch1Helper.DecodeSjisOrLenient(entryHdr.AsSpan(0, 0x10));
            Require(Wave7Batch1Helper.IsCleanName(entryName), "Invalid PCD entry name.");
            byte[] waveFmt = entryHdr.AsSpan(0x10, 0x10).ToArray();
            long dataOffset = offset + 0x20;
            uint rawLen = s.ReadUInt32LE(dataOffset);
            long entrySize = checked((long)rawLen + 4);
            Bounds(dataOffset, entrySize, s.Length);
            long unpackedSize = checked(40L + entrySize);
            items.Add(new Item(entryName, dataOffset, entrySize, unpackedSize, ctx =>
            {
                int total = Size(unpackedSize, Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes));
                byte[] wav = new byte[total];
                "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4, 4), checked((uint)(entrySize + 0x20)));
                "WAVEfmt "u8.CopyTo(wav.AsSpan(8, 8));
                BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(16, 4), 0x10);
                waveFmt.CopyTo(wav.AsSpan(20, 0x10));
                "data"u8.CopyTo(wav.AsSpan(36, 4));
                byte[] pcm = Bytes(s, dataOffset, entrySize, ctx.Limits.MaxExtractionBytes, ctx.CancellationToken);
                pcm.CopyTo(wav.AsSpan(40));
                return wav;
            }));
            offset = dataOffset + entrySize;
        }
        return items;
    }
}

// ---------------------------------------------------------------------------
// 11. Risa SYG image (MAGIC: '$SYG')
// ---------------------------------------------------------------------------
public sealed class RisaSygImageDecoder()
    : ClassicImage("image.risa.syg", "Risa SYG", "Risa", ".syg")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x20 || !Magic(s, "$SYG"u8)) return false;
        uint w = s.ReadUInt32LE(0x10);
        uint h = s.ReadUInt32LE(0x14);
        if (w == 0 || h == 0 || w > (uint)l.MaxImageDimension || h > (uint)l.MaxImageDimension) return false;
        long pixels = (long)w * h;
        return pixels * 4 <= l.MaxDecodedImageBytes && 0x20L + pixels * 3 <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 0, 0x20, c.Limits.MaxMetadataBytes, c.CancellationToken);
        int w = Size(U32(hdr, 0x10), c.Limits.MaxImageDimension);
        int h = Size(U32(hdr, 0x14), c.Limits.MaxImageDimension);
        uint alphaOffset = U32(hdr, 0x1C);
        int rgbaSize = Pixels(w, h, c.Limits);
        int pixelCount = checked(w * h);
        byte[] bgr = Bytes(s, 0x20, checked((long)pixelCount * 3), c.Limits.MaxDecodedImageBytes, c.CancellationToken);

        byte[] rgba;
        if (alphaOffset != 0)
        {
            Require(alphaOffset >= pixelCount * 3L && 0x20L + alphaOffset + pixelCount <= s.Length);
            byte[] alpha = Bytes(s, 0x20L + alphaOffset, pixelCount, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
            rgba = new byte[rgbaSize];
            int src = 0, dst = 0;
            for (int i = 0; i < pixelCount; i++)
            {
                byte b = bgr[src++];
                byte g = bgr[src++];
                byte r = bgr[src++];
                rgba[dst++] = r;
                rgba[dst++] = g;
                rgba[dst++] = b;
                rgba[dst++] = alpha[i];
            }
        }
        else
        {
            rgba = ClassicWave4Helper.Bgr24ToRgba(bgr, w, h, w * 3);
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

// ---------------------------------------------------------------------------
// 12. TechnoBrain IPQ animation archive (STRUCTURAL: RIFF / 'IPQ fmt ')
// ---------------------------------------------------------------------------
public sealed class TechnoBrainIpqArchiveFormat()
    : ClassicArchive("archive.technobrain.ipq", "TechnoBrain IPQ", "TechnoBrain", ".ipq")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x38 || l.MaxProbeBytes < 0x14) return false;
        if (!Magic(s, "RIFF"u8) || !Magic(s, "IPQ fmt "u8, 8)) return false;
        if (!Wave7Batch1Helper.TryReadIpfHeader(s, l, out string fmt, out _, out _, out _, out _, out _, out _, out long dataOff))
            return false;
        if (fmt != "IPQ fmt " || dataOff + 12 > s.Length) return false;
        if (!Magic(s, "anim"u8, dataOff)) return false;
        int count = s.ReadInt32LE(dataOff + 8);
        return count > 0 && count <= l.MaxEntryCount && dataOff + 12L + count * 4L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(Wave7Batch1Helper.TryReadIpfHeader(s, c.Limits, out string fmt, out bool hasPal, out _, out _,
            out int fmtSize, out long palOffset, out int palSize, out long dataOffset) && fmt == "IPQ fmt ",
            "Invalid IPQ header.");
        Require(Magic(s, "anim"u8, dataOffset), "Missing IPQ 'anim' section.");
        int count = Size(s.ReadInt32LE(dataOffset + 8), c.Limits.MaxEntryCount);
        Bounds(dataOffset + 12, Size(count * 4L, c.Limits.MaxIndexBytes), s.Length);

        byte[] headerPrefix = Bytes(s, 0, dataOffset, c.Limits.MaxMetadataBytes, c.CancellationToken);
        // Rewrite standalone frame header as "IPF fmt " with hasBitmap = 1.
        byte[] ipfPrefix = (byte[])headerPrefix.Clone();
        "IPF fmt "u8.CopyTo(ipfPrefix.AsSpan(8, 8));
        BinaryPrimitives.WriteInt32LittleEndian(ipfPrefix.AsSpan(0x28, 4), 1);

        var offsets = new uint[count];
        for (int i = 0; i < count; i++)
            offsets[i] = s.ReadUInt32LE(dataOffset + 12L + i * 4L);

        string baseName = Path.GetFileNameWithoutExtension(Wave7Batch1Helper.BaseFileName(name));
        var items = new List<Item>(count);
        long lastOffset = s.Length;
        var sizes = new long[count];
        for (int i = count - 1; i >= 0; i--)
        {
            Require(offsets[i] >= dataOffset + 12L + count * 4L && offsets[i] < lastOffset && Magic(s, "bmp "u8, offsets[i]), "Invalid IPQ frame offset ordering.");
            sizes[i] = lastOffset - offsets[i];
            lastOffset = offsets[i];
        }

        for (int i = 0; i < count; i++)
        {
            long frameOff = offsets[i];
            long frameSize = sizes[i];
            Bounds(frameOff, frameSize, s.Length);
            long unpacked = checked(ipfPrefix.Length + frameSize);
            items.Add(new Item($"{baseName}#{i:D3}.ipf", frameOff, frameSize, unpacked, ctx =>
            {
                int total = Size(unpacked, Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes));
                byte[] ipf = new byte[total];
                ipfPrefix.CopyTo(ipf.AsSpan(0));
                BinaryPrimitives.WriteUInt32LittleEndian(ipf.AsSpan(4, 4), checked((uint)(total - 8)));
                byte[] bmp = Bytes(s, frameOff, frameSize, ctx.Limits.MaxExtractionBytes, ctx.CancellationToken);
                bmp.CopyTo(ipf.AsSpan(ipfPrefix.Length));
                return ipf;
            }));
        }
        return items;
    }
}

// ---------------------------------------------------------------------------
// 13. TechnoBrain WAPE compressed audio (STRUCTURAL: RIFF / 'WAPEfmt ')
// ---------------------------------------------------------------------------
public sealed class TechnoBrainWapeAudioDecoder : IAudioDecoder
{
    private static readonly byte[] MaskTable = [1, 2, 4, 8, 0x10, 0x20, 0x40, 0x80];

    public string FormatId => "audio.technobrain.wape";
    public string DisplayName => "TechnoBrain WAPE Audio";
    public string EngineFamily => "TechnoBrain";
    public IReadOnlyList<string> KnownExtensions => [".wav"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length < 0x30 || limits.MaxProbeBytes < 0x2C)
                return FormatProbeResult.NoMatch(FormatId);
            byte[] h = source.ReadBytesAt(0, 0x2C);
            if (!h.AsSpan(0, 4).SequenceEqual("RIFF"u8) ||
                !h.AsSpan(8, 8).SequenceEqual("WAPEfmt "u8) ||
                !h.AsSpan(0x24, 4).SequenceEqual("data"u8))
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.96, ["TechnoBrain WAPE audio"]);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return FormatProbeResult.NoMatch(FormatId);
        }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (!Probe(virtualName, source, context.Limits).IsMatch)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid WAPE header.", virtualName);
            byte[] h = new byte[0x30];
            await source.ReadExactlyAtAsync(0, h, context.CancellationToken).ConfigureAwait(false);
            int pcmSize = Size(I32(h, 0x2C), Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes) - 44);
            int compLen = Size(source.Length - 0x30, context.Limits.MaxMemoryCacheBytes);
            byte[] comp = new byte[compLen];
            await source.ReadExactlyAtAsync(0x30, comp, context.CancellationToken).ConfigureAwait(false);

            byte[] pcm = DecodeWape(comp, pcmSize, context.CancellationToken);
            int wavLen = Size(checked(44L + pcm.Length), context.Limits.MaxExtractionBytes);
            byte[] wav = new byte[wavLen];
            "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4, 4), checked((uint)(pcm.Length + 36)));
            "WAVEfmt "u8.CopyTo(wav.AsSpan(8, 8));
            BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(16, 4), 16);
            h.AsSpan(0x14, 16).CopyTo(wav.AsSpan(20, 16));
            "data"u8.CopyTo(wav.AsSpan(36, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(40, 4), checked((uint)pcm.Length));
            pcm.CopyTo(wav.AsSpan(44));
            return Result<DecodedAudio>.Ok(new DecodedAudio(wav, "wav", SuggestedExtension: ".wav"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<DecodedAudio>(ex, virtualName);
        }
    }

    private static byte[] DecodeWape(byte[] input, int pcmSize, CancellationToken ct)
    {
        byte[] pcm = new byte[pcmSize];
        int src = 0, curBit = 0;
        byte curByte = 0;

        int GetBits(int count)
        {
            int v = 0;
            for (int i = 0; i < count; i++)
            {
                if (--curBit < 0)
                {
                    Require(src < input.Length, "Unexpected end of WAPE bitstream.");
                    curByte = input[src++];
                    curBit = 7;
                }
                if ((curByte & MaskTable[curBit]) != 0)
                    v |= MaskTable[7 - i];
            }
            return v;
        }

        int dst = 0;
        while (dst < pcmSize)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (GetBits(1) == 0)
            {
                pcm[dst++] = (byte)GetBits(7);
            }
            else if (GetBits(1) == 0)
            {
                Require(dst > 0, "Invalid WAPE delta at start of stream.");
                int code = GetBits(2);
                int sample = code switch
                {
                    0xC0 => pcm[dst - 1] + 4,
                    0x80 => pcm[dst - 1] + 2,
                    0x40 => pcm[dst - 1] - 2,
                    _ => pcm[dst - 1] - 4
                };
                pcm[dst++] = (byte)sample;
            }
            else if (GetBits(1) == 0)
            {
                Require(dst > 0, "Invalid WAPE delta at start of stream.");
                int code = GetBits(2);
                int sample = code switch
                {
                    0xC0 => pcm[dst - 1] + 8,
                    0x80 => pcm[dst - 1] + 6,
                    0x40 => pcm[dst - 1] - 6,
                    _ => pcm[dst - 1] - 8
                };
                pcm[dst++] = (byte)sample;
            }
            else
            {
                Require(dst > 0, "Invalid WAPE repeat at start of stream.");
                int count = GetBits(5) >> 3;
                if (count == 0x1F)
                    count = GetBits(8) + 0x1F;
                count++;
                Require((long)dst + count <= pcmSize, "WAPE repeat overflows PCM buffer.");
                Wave7Batch1Helper.CopyOverlapped(pcm, dst - 1, dst, count);
                dst += count;
            }
            if (pcm[dst - 1] == 0xFE)
                pcm[dst - 1] = 0xFF;
        }
        return pcm;
    }
}

// ---------------------------------------------------------------------------
// 14. TechnoBrain IPF image (STRUCTURAL: RIFF / 'IPF fmt ')
// ---------------------------------------------------------------------------
public sealed class TechnoBrainIpfImageDecoder()
    : ClassicImage("image.technobrain.ipf", "TechnoBrain IPF", "TechnoBrain", ".ipf")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Wave7Batch1Helper.TryReadIpfHeader(s, l, out string fmt, out _, out bool hasBmp, out _, out _, out _, out _, out long dataOff))
            return false;
        if (fmt != "IPF fmt " || !hasBmp) return false;
        return Wave7Batch1Helper.TryReadIpfBmpInfo(s, dataOff, l, out _, out _, out _, out _, out _, out _, out _);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(Wave7Batch1Helper.TryReadIpfHeader(s, c.Limits, out string fmt, out bool hasPal, out bool hasBmp,
            out _, out _, out long palOffset, out int palSize, out long dataOffset) && fmt == "IPF fmt " && hasBmp,
            "Invalid IPF header.");
        Require(Wave7Batch1Helper.TryReadIpfBmpInfo(s, dataOffset, c.Limits, out int w, out int h,
            out int ox, out int oy, out bool isCompressed, out long bmpOffset, out _),
            "Invalid IPF 'bmp ' section.");
        Pixels(w, h, c.Limits);

        byte[]? paletteBgrx = null;
        if (hasPal)
        {
            byte[] mask = Bytes(s, palOffset + 4, 0x20, c.Limits.MaxMetadataBytes, c.CancellationToken);
            byte[] palData = Bytes(s, palOffset + 0x24, palSize - 0x24, c.Limits.MaxMetadataBytes, c.CancellationToken);
            paletteBgrx = new byte[0x400];
            int src = 0;
            const int minIdx = 0x0A, maxIdx = 0xF6;
            for (int i = 0; i < 0x20; i++)
            {
                byte bits = mask[i];
                for (int j = 0; j < 8; j++)
                {
                    int dst = (i << 3) + j;
                    if (dst >= minIdx && (bits & 0x80) != 0)
                    {
                        Require(src + 3 <= palData.Length, "Truncated IPF palette data.");
                        if (dst <= maxIdx)
                        {
                            int p = dst * 4;
                            paletteBgrx[p] = palData[src + 2];     // B
                            paletteBgrx[p + 1] = palData[src + 1]; // G
                            paletteBgrx[p + 2] = palData[src];     // R
                            paletteBgrx[p + 3] = 255;
                        }
                        src += 3;
                    }
                    bits <<= 1;
                }
            }
        }

        int total = checked(w * h);
        byte[] indices;
        if (isCompressed)
        {
            byte[] comp = Bytes(s, bmpOffset, s.Length - bmpOffset, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            indices = UnpackIpf12(comp, total, c.CancellationToken);
        }
        else
        {
            indices = Bytes(s, bmpOffset, total, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        }

        byte[] rgba = hasPal
            ? ClassicWave4Helper.Indexed8ToRgba(indices, paletteBgrx!, w, h, w)
            : ClassicWave4Helper.Gray8ToRgba(indices, w, h, w);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba) { OffsetX = ox, OffsetY = oy }]));
    }

    private static byte[] UnpackIpf12(byte[] comp, int outLen, CancellationToken ct)
    {
        byte[] output = new byte[outLen];
        int src = 0, dst = 0;
        while (dst < outLen)
        {
            Require(src < comp.Length, "Truncated IPF pixel stream.");
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            byte ctl = comp[src++];
            if (ctl == 0x0F)
                break;
            if (ctl == 0x0E)
            {
                output[dst++] = ctl;
            }
            else if (ctl < 0x10)
            {
                Require(src + 2 <= comp.Length, "Truncated IPF RLE token.");
                int count = ((ctl << 8) | comp[src++]) + 1;
                byte val = comp[src++];
                Require((long)dst + count <= outLen, "IPF RLE overflows image buffer.");
                output.AsSpan(dst, count).Fill(val);
                dst += count;
            }
            else if (ctl < 0x20)
            {
                Require(src + 2 <= comp.Length, "Truncated IPF LZ token.");
                int offset = (((ctl - 0x10) << 8) | comp[src++]) + 1;
                int count = comp[src++] + 1;
                Require(dst - offset >= 0 && (long)dst + count <= outLen, "Invalid IPF LZ back-reference.");
                Wave7Batch1Helper.CopyOverlapped(output, dst - offset, dst, count);
                dst += count;
            }
            else
            {
                output[dst++] = (byte)(ctl - 0x10);
            }
        }
        return output;
    }
}

// ---------------------------------------------------------------------------
// 15. TechnoBrain IPH image (STRUCTURAL: RIFF / 'IPH ' / 'IPH\0')
// ---------------------------------------------------------------------------
public sealed class TechnoBrainIphImageDecoder()
    : ClassicImage("image.technobrain.iph", "TechnoBrain IPH", "TechnoBrain", ".iph")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x58 || l.MaxProbeBytes < 0x54) return false;
        if (!Magic(s, "RIFF"u8)) return false;
        if (s.ReadInt32LE(4) != 0x38) return false;
        uint sig = s.ReadUInt32LE(8);
        if (sig is not (0x20485049u or 0x00485049u)) return false; // 'IPH ' or 'IPH\0'
        if (!Magic(s, "fmt "u8, 12)) return false;
        if (!Magic(s, "bmp "u8, 0x38)) return false;
        int w = s.ReadUInt16LE(0x40);
        int h = s.ReadUInt16LE(0x42);
        return w > 0 && h > 0 && w <= l.MaxImageDimension && h <= l.MaxImageDimension &&
               (long)w * h * 4 <= l.MaxDecodedImageBytes;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = Size(s.ReadUInt16LE(0x40), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt16LE(0x42), c.Limits.MaxImageDimension);
        int bpp = s.ReadUInt16LE(0x50);
        bool isCompressed = s.ReadInt16LE(0x52) != 0;
        Pixels(w, h, c.Limits);
        if (bpp != 16)
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported IPH color depth {bpp}.");

        int stride = checked(w * 2);
        int outLen = checked(stride * h);
        byte[] output = new byte[outLen];

        if (!isCompressed)
        {
            byte[] raw = Bytes(s, 0x58, outLen, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
            raw.CopyTo(output.AsSpan());
        }
        else
        {
            byte[] comp = Bytes(s, 0x58, s.Length - 0x58, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            UnpackIph(comp, output, w, h, stride, c.CancellationToken);
        }

        byte[] rgba = Wave7Batch1Helper.Bgr555ToRgba(output, w, h, stride);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private static void UnpackIph(byte[] input, byte[] output, int width, int height, int stride, CancellationToken ct)
    {
        int src = 0;
        byte[] extraLine = new byte[Math.Max(stride, (width + 5) / 6 + 1)];
        for (int y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            int row = y * stride;
            Require(src < input.Length, "Truncated IPH scanline control.");
            byte ctl = input[src++];
            if (ctl != 0)
            {
                int dst = row;
                int pixel = 0;
                while (dst < output.Length)
                {
                    Require(src < input.Length, "Truncated IPH pixel stream.");
                    ctl = input[src++];
                    if (ctl == 0xFF) break;
                    if (ctl == 0xFE)
                    {
                        Require(src + 3 <= input.Length, "Truncated IPH RLE token.");
                        int count = input[src++] + 1;
                        pixel = U16(input, src);
                        src += 2;
                        Require((long)dst + count * 2L <= output.Length, "IPH RLE overflows buffer.");
                        for (int j = 0; j < count; j++)
                        {
                            BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(dst, 2), (ushort)pixel);
                            dst += 2;
                        }
                    }
                    else if (ctl < 0x80)
                    {
                        Require(src < input.Length && dst + 2 <= output.Length, "Truncated IPH literal pixel.");
                        byte lo = input[src++];
                        output[dst++] = lo;
                        output[dst++] = ctl;
                        pixel = (ctl << 8) | lo;
                    }
                    else
                    {
                        Require(dst + 2 <= output.Length, "IPH delta overflows buffer.");
                        int code = ctl & 0x7F;
                        int r = (pixel & 0x7C00) >> 10;
                        int g = (pixel & 0x03E0) >> 5;
                        int b = pixel & 0x1F;
                        pixel = (b + code / 25 % 5 - 2)
                              | ((g + code / 5 % 5 - 2) << 5)
                              | ((r + code % 5 - 2) << 10);
                        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(dst, 2), (ushort)pixel);
                        dst += 2;
                    }
                }
            }
            else
            {
                Require(src + stride + 1 <= input.Length, "Truncated IPH raw scanline.");
                input.AsSpan(src, stride).CopyTo(output.AsSpan(row, stride));
                src += stride + 1;
            }

            Require(src < input.Length, "Truncated IPH extra line control.");
            ctl = input[src++];
            if (ctl != 0)
            {
                int dst = 0;
                while (true)
                {
                    Require(src < input.Length, "Truncated IPH extra line stream.");
                    ctl = input[src++];
                    if (ctl == 0xFF) break;
                    if (ctl >= 0x80)
                    {
                        byte b = (byte)(ctl & 0x7F);
                        Require(src < input.Length, "Truncated IPH extra RLE.");
                        int count = input[src++] + 1;
                        Require(dst + count <= extraLine.Length, "IPH extra line overflow.");
                        extraLine.AsSpan(dst, count).Fill(b);
                        dst += count;
                    }
                    else
                    {
                        Require(dst < extraLine.Length, "IPH extra line overflow.");
                        extraLine[dst++] = ctl;
                    }
                }
                int outIdx = row + 1;
                for (int i = 0; i < width; i++)
                {
                    int bits = extraLine[i / 6];
                    if (((32 >> (i % 6)) & bits) != 0)
                        output[outIdx] |= 0x80;
                    outIdx += 2;
                }
            }
            else
            {
                Require(src < input.Length, "Truncated IPH extra terminator.");
                src++;
            }
        }
    }
}
