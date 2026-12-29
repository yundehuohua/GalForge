// Clean-room Wave 6 Batch 1 engine-format ports for GalForge.
// References (MIT): GARbro / GARbro-Mod ArcFormats (AST, AVC, IKS, PACKDAT, SPack, AIFF, VOC,
// EGN, KTX, SZDD BM_, LZS, MB BMP, PIC, PNX, PSM, PTI, AZSys encrypted/ISAAC, Adobe AIR,
// Artemis MJA, Bishop PK/GSA, CatSystem BinV1/CsPack/PidaV1, Circus DAT/VC PAK/VC PAC,
// PVNS PBZ, CRI SPC/GXT/XTX).
using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Text.RegularExpressions;

namespace GalForge.Engines.Classic;

internal static class Wave6Batch1Helper
{
    private static readonly uint[] Crc32Table = Wave2.MakeCrc32Table();

    internal static uint UpdateCrc32(uint initCrc, ReadOnlySpan<byte> data)
    {
        uint crc = initCrc;
        foreach (byte b in data)
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    internal static void CopyOverlapped(byte[] output, int src, int dst, int count)
    {
        Require(src >= 0 && dst >= 0 && count >= 0 && (long)dst + count <= output.Length,
            "Invalid LZ back-reference range.");
        for (int i = 0; i < count; i++)
            output[dst + i] = output[src + i];
    }

    internal static bool IsCleanName(string name) =>
        !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl) && !name.Contains('\0');

    internal static string DecodeSjisOrLenient(ReadOnlySpan<byte> raw)
    {
        int end = raw.IndexOf((byte)0);
        if (end >= 0) raw = raw[..end];
        if (raw.IsEmpty) return string.Empty;
        try { return Sjis.GetString(raw); }
        catch (DecoderFallbackException) { return NameLenient(raw); }
    }

    internal static bool IsValidBmpHeader(ReadOnlySpan<byte> buf, long fileLength, ResourceLimits limits,
        bool checkReservedZero = true)
    {
        if (buf.Length < 26 || buf[0] != (byte)'B' || buf[1] != (byte)'M') return false;
        if (checkReservedZero && (buf[6] != 0 || buf[7] != 0 || buf[8] != 0 || buf[9] != 0)) return false;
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

    internal static bool TryParseOptionalUInt(string? value, out uint result)
    {
        result = 0;
        if (string.IsNullOrWhiteSpace(value)) return false;
        string trimmed = value.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(trimmed.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out result);
        return uint.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
    }

    internal static bool TryParseOptionalByte(string? value, out byte result)
    {
        result = 0;
        if (!TryParseOptionalUInt(value, out uint u) || u > 0xFF) return false;
        result = (byte)u;
        return true;
    }

    internal static byte[] ReadDeflateBounded(byte[] packed, int offset, int length, long maxBytes, CancellationToken ct)
    {
        Require(offset >= 0 && length >= 0 && (long)offset + length <= packed.Length, "Truncated deflate stream.");
        using var input = new MemoryStream(packed, offset, length, writable: false);
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        byte[] buffer = new byte[16384];
        long total = 0;
        int read;
        while ((read = deflate.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            total += read;
            if (total > maxBytes || total > Array.MaxLength)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Deflate output exceeds limit.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    internal static byte[] UnpackZlibAutoBounded(byte[] packed, int offset, int length, long maxBytes, CancellationToken ct)
    {
        Require(offset >= 0 && length >= 0 && (long)offset + length <= packed.Length, "Truncated zlib stream.");
        using var input = new MemoryStream(packed, offset, length, writable: false);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        byte[] buffer = new byte[16384];
        long total = 0;
        int read;
        while ((read = zlib.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            total += read;
            if (total > maxBytes || total > Array.MaxLength)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Zlib output exceeds limit.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    internal static byte[] UnpackLzssPrefix(
        ReadOnlySpan<byte> input,
        int maxOutput,
        byte frameFill = 0,
        int initPos = 0xFEE)
    {
        byte[] frame = new byte[4096];
        if (frameFill != 0) Array.Fill(frame, frameFill);
        byte[] output = new byte[maxOutput];
        int src = 0, dst = 0, framePos = initPos & 0xFFF;
        while (src < input.Length && dst < maxOutput)
        {
            int ctl = input[src++];
            for (int bit = 1; bit != 0x100 && src < input.Length && dst < maxOutput; bit <<= 1)
            {
                if ((ctl & bit) != 0)
                {
                    byte b = input[src++];
                    frame[framePos] = b;
                    framePos = (framePos + 1) & 0xFFF;
                    output[dst++] = b;
                }
                else
                {
                    if (input.Length - src < 2) return output[..dst];
                    int lo = input[src++], hi = input[src++];
                    int off = ((hi & 0xF0) << 4) | lo;
                    int count = (hi & 0x0F) + 3;
                    for (int k = 0; k < count && dst < maxOutput; k++)
                    {
                        byte v = frame[off];
                        off = (off + 1) & 0xFFF;
                        frame[framePos] = v;
                        framePos = (framePos + 1) & 0xFFF;
                        output[dst++] = v;
                    }
                }
            }
        }
        return output[..dst];
    }

    internal static byte[] UnpackLzssFlexible(byte[] input, int unpacked, byte fill, int initPos, CancellationToken ct)
    {
        int outLen = Size(unpacked, Array.MaxLength);
        byte[] frame = new byte[4096];
        if (fill != 0) Array.Fill(frame, fill);
        byte[] output = new byte[outLen];
        int src = 0, dst = 0, framePos = initPos & 0xFFF;
        while (src < input.Length && dst < outLen)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int ctl = input[src++];
            for (int bit = 1; bit != 0x100 && src < input.Length && dst < outLen; bit <<= 1)
            {
                if ((ctl & bit) != 0)
                {
                    byte b = input[src++];
                    frame[framePos] = b;
                    framePos = (framePos + 1) & 0xFFF;
                    output[dst++] = b;
                }
                else
                {
                    Require(input.Length - src >= 2, "Truncated LZSS stream.");
                    int lo = input[src++], hi = input[src++];
                    int off = ((hi & 0xF0) << 4) | lo;
                    int count = (hi & 0x0F) + 3;
                    for (int k = 0; k < count && dst < outLen; k++)
                    {
                        byte v = frame[off];
                        off = (off + 1) & 0xFFF;
                        frame[framePos] = v;
                        framePos = (framePos + 1) & 0xFFF;
                        output[dst++] = v;
                    }
                }
            }
        }
        Require(dst == outLen, "Truncated LZSS stream.");
        return output;
    }

    internal static string ReadUtf16LengthPrefixed(IBinarySource s, ref long pos, long limit)
    {
        int byteLen = 0;
        int shift = 0;
        while (true)
        {
            Require(pos < limit && shift < 35, "Truncated 7-bit string length.");
            byte b = s.ReadUInt8(pos++);
            byteLen |= (b & 0x7F) << shift;
            if ((b & 0x80) == 0) break;
            shift += 7;
        }
        Require(byteLen >= 0 && (byteLen & 1) == 0 && byteLen <= 4096 && pos + byteLen <= limit,
            "Invalid UTF-16LE string length.");
        if (byteLen == 0) return string.Empty;
        byte[] raw = s.ReadBytesAt(pos, byteLen);
        pos += byteLen;
        return Wide.GetString(raw);
    }
}

// 1. AST script engine ARC1 / ARC2 (MAGIC)
public sealed class AstArcArchiveFormat()
    : ClassicArchive("archive.ast.arc", "AST Engine ARC", "AST")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 17 || l.MaxProbeBytes < 17) return false;
        if (!Magic(s, "ARC1"u8) && !Magic(s, "ARC2"u8)) return false;
        int count = s.ReadInt32LE(4);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        uint firstOffset = s.ReadUInt32LE(8);
        int firstNameLen = s.ReadUInt8(16);
        if (firstNameLen == 0 || 17L + firstNameLen > s.Length) return false;
        return firstOffset == 0 || firstOffset < s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int version = s.ReadUInt8(3) - '0';
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        long indexOffset = 8;
        Bounds(indexOffset, 4, s.Length);
        long nextOffset = s.ReadUInt32LE(indexOffset);
        byte[] nameBuf = new byte[32];
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(indexOffset, 9, s.Length);
            Require(indexOffset + 9 - 8 <= c.Limits.MaxIndexBytes, "AST index exceeds configured limit.");
            long offset = nextOffset;
            uint unpackedSize = s.ReadUInt32LE(indexOffset + 4);
            int nameLen = s.ReadUInt8(indexOffset + 8);
            Bounds(indexOffset + 9, nameLen, s.Length);
            if (nameLen > nameBuf.Length) nameBuf = new byte[nameLen];
            s.ReadExactlyAt(indexOffset + 9, nameBuf.AsSpan(0, nameLen));
            indexOffset += 9 + nameLen;
            if (i + 1 == count)
            {
                nextOffset = s.Length;
            }
            else
            {
                Bounds(indexOffset, 4, s.Length);
                nextOffset = s.ReadUInt32LE(indexOffset);
            }
            if (offset != 0 && offset != s.Length)
            {
                if (version == 2)
                {
                    for (int j = 0; j < nameLen; j++)
                        nameBuf[j] ^= 0xFF;
                }
                long packedSize;
                if (nextOffset == 0)
                    packedSize = unpackedSize;
                else
                {
                    Require(nextOffset >= offset, "Non-monotonic AST entry offset.");
                    packedSize = nextOffset - offset;
                }
                Bounds(offset, packedSize, s.Length);
                string entryName = Wave6Batch1Helper.DecodeSjisOrLenient(nameBuf.AsSpan(0, nameLen));
                Require(Wave6Batch1Helper.IsCleanName(entryName), "Invalid AST entry name.");
                bool isPacked = packedSize != unpackedSize;
                if (version == 2)
                {
                    long capOff = offset, capSize = packedSize;
                    uint capUnpacked = unpackedSize;
                    yield return new(entryName, capOff, capSize, capUnpacked, ctx =>
                    {
                        byte[] data = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                        if (!isPacked)
                        {
                            if (data.Length >= 4 && U32(data, 0) == 0xB8B1AF76u)
                            {
                                for (int j = 0; j < data.Length; j++) data[j] ^= 0xFF;
                            }
                            return data;
                        }
                        int target = Size(capUnpacked, ctx.Limits.MaxMemoryCacheBytes);
                        byte[] output = Wave6Batch1Helper.UnpackLzssFlexible(data, target, 0xFF, 0xFEE, ctx.CancellationToken);
                        for (int j = 0; j < output.Length; j++) output[j] ^= 0xFF;
                        return output;
                    });
                }
                else
                {
                    yield return new(entryName, offset, packedSize, unpackedSize);
                }
            }
        }
    }
}

// 2. AVC engine DAT (STRUCTURAL, scheme tag "AVC")
public sealed class AvcDatArchiveFormat()
    : ClassicArchive("archive.avc.dat", "AVC Engine DAT", "AVC", ".dat")
{
    private readonly record struct Scheme(int KeyOffset, int HeaderOffset);

    private static readonly Lazy<Scheme[]> Schemes = new(LoadSchemes);

    private static Scheme[] LoadSchemes()
    {
        if (!Wave6Schemes.TryGetScheme("AVC", out var el) ||
            !el.TryGetProperty("KnownSchemes", out var arr) ||
            arr.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<Scheme>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.TryGetProperty("KeyOffset", out var ko) &&
                item.TryGetProperty("HeaderOffset", out var ho) &&
                ko.TryGetInt32(out int keyOffset) &&
                ho.TryGetInt32(out int headerOffset))
            {
                list.Add(new(keyOffset, headerOffset));
            }
        }
        return [.. list];
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x80 || l.MaxProbeBytes < 0x80) return false;
        byte[] head = s.ReadBytesAt(0, 0x80);
        return TryMatchScheme(head, s, l, out _, out _, out _, out _);
    }

    private static bool TryMatchScheme(byte[] head, IBinarySource s, ResourceLimits l,
        out Scheme matched, out byte[] key, out int indexOffset, out int count)
    {
        ReadOnlySpan<byte> archiveTag = "ARCHIVE\0"u8;
        byte[] hdr = new byte[0x24];
        byte[] trialKey = new byte[8];
        foreach (var scheme in Schemes.Value)
        {
            if (scheme.KeyOffset < 0 || scheme.HeaderOffset < 0 ||
                scheme.KeyOffset + 8 > head.Length || scheme.HeaderOffset + 0x24 > head.Length)
                continue;
            bool ok = true;
            for (int i = 0; i < 8; i++)
            {
                byte k = (byte)(head[scheme.HeaderOffset + i] ^ archiveTag[i]);
                byte chk = (byte)(head[scheme.KeyOffset + i] ^ k);
                if (chk is < 0x21 or > 0x7E) { ok = false; break; }
                trialKey[i] = k;
            }
            if (!ok) continue;
            for (int i = 0x10; i < 0x24; i++)
                hdr[i] = (byte)(head[scheme.HeaderOffset + i] ^ trialKey[i & 7]);
            int entrySize = I32(hdr, 0x14);
            if (entrySize != 0x114) continue;
            int idxOff = I32(hdr, 0x10);
            int cnt = I32(hdr, 0x20);
            if (idxOff < 0x24 || cnt <= 0 || cnt > Math.Min(0xFFFF, l.MaxEntryCount)) continue;
            long idxSize = (long)entrySize * cnt;
            long absIdx = (long)scheme.HeaderOffset + idxOff;
            if (idxSize > l.MaxIndexBytes || absIdx + idxSize > s.Length) continue;
            // Verify first entry marker byte is 0 after decryption.
            if ((s.ReadUInt8(absIdx) ^ trialKey[idxOff & 7]) != 0) continue;
            matched = scheme;
            key = (byte[])trialKey.Clone();
            indexOffset = idxOff;
            count = cnt;
            return true;
        }
        matched = default;
        key = [];
        indexOffset = 0;
        count = 0;
        return false;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        byte[] head = Bytes(s, 0, 0x80, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        Require(TryMatchScheme(head, s, c.Limits, out var scheme, out var key, out int indexOffset, out int count),
            "No matching AVC scheme.");
        int indexSize = Size(checked((long)count * 0x114), c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, (long)scheme.HeaderOffset + indexOffset, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0; i < index.Length; i++)
            index[i] ^= key[(indexOffset + i) & 7];

        int p = 0;
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(index[p++] == 0, "Invalid AVC index entry marker.");
            int nameLen = 0;
            while (nameLen < 0x100 && index[p + nameLen] != 0)
                nameLen++;
            if (nameLen == 0)
            {
                p += 0x113;
                continue;
            }
            string entryName = Wave6Batch1Helper.DecodeSjisOrLenient(index.AsSpan(p, nameLen));
            Require(Wave6Batch1Helper.IsCleanName(entryName), "Invalid AVC entry name.");
            p += 0x107;
            long off = checked((long)scheme.HeaderOffset + U32(index, p));
            long size = U32(index, p + 4);
            p += 0x0C;
            Bounds(off, size, s.Length);
            long capOff = off, capSize = size;
            int headerOff = scheme.HeaderOffset;
            yield return new(entryName, capOff, capSize, capSize, ctx =>
            {
                byte[] data = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                long baseOff = capOff - headerOff;
                for (int j = 0; j < data.Length; j++)
                    data[j] ^= key[(baseOff + j) & 7];
                return data;
            });
        }
    }
}

// 3. IKS NPSR archive (MAGIC)
public sealed class IksNpsrArchiveFormat()
    : ClassicArchive("archive.iks.npsr", "IKS NPSR", "IKS")
{
    private const byte DefaultKey = 0x66;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x38 || l.MaxProbeBytes < 0x10 || !Magic(s, "NPSR"u8)) return false;
        int count = s.ReadInt32LE(4);
        if (count <= 0 || count > Math.Min(0xFFFFF, l.MaxEntryCount)) return false;
        long indexSize = (long)count * 0x28;
        return indexSize <= l.MaxIndexBytes && 0x10L + indexSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        byte key = Wave6Batch1Helper.TryParseOptionalByte(Key(c, "iks_key"), out byte k) ? k : DefaultKey;
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        int indexSize = Size(checked((long)count * 0x28), c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, 0x10, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        long dataOffset = 0x10L + indexSize;
        for (int i = 0, p = 0; i < count; i++, p += 0x28)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int nameLen = Math.Min(0x17, (int)index[p]);
            string entryName = Wave6Batch1Helper.DecodeSjisOrLenient(index.AsSpan(p + 1, nameLen));
            Require(Wave6Batch1Helper.IsCleanName(entryName), "Invalid IKS entry name.");
            long size = U32(index, p + 0x1C);
            long off = U32(index, p + 0x20);
            Require(off >= dataOffset, "IKS entry overlaps index.");
            Bounds(off, size, s.Length);
            long capOff = off, capSize = size;
            yield return new(entryName, capOff, capSize, capSize, ctx =>
            {
                byte[] data = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                for (int j = 0; j < data.Length; j++) data[j] ^= key;
                return data;
            });
        }
    }
}

// 4. SYSTEM-epsilon PACKDAT (MAGIC)
public sealed class SystemEpsilonPackDatArchiveFormat()
    : ClassicArchive("archive.systemepsilon.packdat", "SYSTEM-epsilon PACKDAT", "SystemEpsilon", ".pak", ".dat")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x40 || l.MaxProbeBytes < 0x10 || !Magic(s, "PACKDAT."u8)) return false;
        int count = s.ReadInt32LE(8);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexSize = (long)count * 0x30;
        return indexSize <= l.MaxIndexBytes && 0x10L + indexSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        int indexSize = Size(checked((long)count * 0x30), c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, 0x10, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0, p = 0; i < count; i++, p += 0x30)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            string entryName = Wave6Batch1Helper.DecodeSjisOrLenient(index.AsSpan(p, 0x20));
            Require(Wave6Batch1Helper.IsCleanName(entryName), "Invalid PACKDAT entry name.");
            long off = U32(index, p + 0x20);
            uint flags = U32(index, p + 0x24);
            long size = U32(index, p + 0x28);
            long unpacked = U32(index, p + 0x2C);
            Bounds(off, size, s.Length);
            bool isScript = entryName.EndsWith(".s", StringComparison.OrdinalIgnoreCase);
            bool encrypted = (flags & 0x10000u) != 0;
            if (size >= 4 && (encrypted || isScript))
            {
                long capOff = off, capSize = size;
                yield return new(entryName, capOff, capSize, unpacked, ctx =>
                {
                    byte[] data = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    if (encrypted)
                    {
                        uint key = (uint)capSize >> 2;
                        key ^= key << (((int)key & 7) + 8);
                        for (int j = 0; j + 4 <= data.Length; j += 4)
                        {
                            uint val = U32(data, j) ^ key;
                            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(j, 4), val);
                            key = BitOperations.RotateLeft(key, (int)(val % 24));
                        }
                    }
                    if (isScript)
                    {
                        for (int j = 0; j < data.Length; j++) data[j] ^= 0xFF;
                    }
                    return data;
                });
            }
            else
            {
                yield return new(entryName, off, size, unpacked);
            }
        }
    }
}

// 5. SPack DAT (MAGIC)
public sealed class SPackArchiveFormat()
    : ClassicArchive("archive.spack.dat", "SPack DAT", "SPack", ".dat")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x50 || l.MaxProbeBytes < 0x18 || !Magic(s, "SPack\0"u8)) return false;
        if (s.ReadUInt16LE(6) != 1) return false;
        long dataSize = s.ReadUInt32LE(8);
        int count = s.ReadInt32LE(0x10);
        if (count <= 0 || count > Math.Min(0xFFFFF, l.MaxEntryCount)) return false;
        long indexOffset = 0x18L + dataSize;
        long indexSize = (long)count * 0x38;
        return indexSize <= l.MaxIndexBytes && indexOffset + indexSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long baseOffset = 0x18;
        long indexOffset = baseOffset + s.ReadUInt32LE(8);
        int count = Size(s.ReadInt32LE(0x10), c.Limits.MaxEntryCount);
        int indexSize = Size(checked((long)count * 0x38), c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, indexOffset, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0, p = 0; i < count; i++, p += 0x38)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            string entryName = Wave6Batch1Helper.DecodeSjisOrLenient(index.AsSpan(p, 0x20));
            Require(Wave6Batch1Helper.IsCleanName(entryName), "Invalid SPack entry name.");
            long off = checked(baseOffset + U32(index, p + 0x20));
            long unpacked = U32(index, p + 0x24);
            long size = U32(index, p + 0x28);
            byte method = index[p + 0x2C];
            Bounds(off, size, s.Length);
            if (method == 0)
            {
                yield return new(entryName, off, size, unpacked);
            }
            else if (method == 1)
            {
                long capOff = off, capSize = size;
                yield return new(entryName, capOff, capSize, unpacked, ctx =>
                {
                    byte[] data = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    for (int j = 0; j < data.Length; j++) data[j] = (byte)~data[j];
                    return data;
                });
            }
            else if (method == 2)
            {
                long capOff = off, capSize = size, capUnpacked = unpacked;
                yield return new(entryName, capOff, capSize, capUnpacked, ctx =>
                {
                    byte[] data = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    int outLen = Size(capUnpacked, ctx.Limits.MaxMemoryCacheBytes);
                    return UnpackMethod2(data, outLen, ctx.CancellationToken);
                });
            }
            else
            {
                yield return new(entryName, off, size, unpacked);
            }
        }
    }

    private static byte[] UnpackMethod2(byte[] input, int outLen, CancellationToken ct)
    {
        byte[] output = new byte[outLen];
        int src = 0, dst = 0;
        uint ctl = 0, mask = 0;
        while (dst < outLen && src < input.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (mask == 0)
            {
                Require(src + 4 <= input.Length, "Truncated SPack control word.");
                ctl = U32(input, src);
                src += 4;
                mask = 0x80000000u;
            }
            if ((ctl & mask) != 0)
            {
                Require(src < input.Length, "Truncated SPack back-reference.");
                int code = input[src++];
                int copyCount = code >> 4;
                int offset = code & 0x0F;
                if (copyCount == 15)
                {
                    Require(src + 2 <= input.Length, "Truncated SPack length.");
                    copyCount = U16(input, src);
                    src += 2;
                }
                else if (copyCount == 14)
                {
                    Require(src < input.Length, "Truncated SPack length.");
                    copyCount = input[src++];
                }
                else
                {
                    copyCount++;
                }

                if (offset < 10)
                    offset++;
                else
                {
                    Require(src < input.Length, "Truncated SPack offset.");
                    offset = ((offset - 10) << 8) | input[src++];
                }
                Require(offset > 0 && dst >= offset, "Invalid SPack offset.");
                if (dst + copyCount > outLen) copyCount = outLen - dst;
                Wave6Batch1Helper.CopyOverlapped(output, dst - offset, dst, copyCount);
                dst += copyCount;
            }
            else
            {
                output[dst++] = input[src++];
            }
            mask >>= 1;
        }
        return output;
    }
}

// Shared helper for AZ System encrypted archives (scheme + SFMT + ASB decrypt).
internal static class AzSysEncryptedShared
{
    private const int SfmtMexp = 19937;
    private const int SfmtN = SfmtMexp / 128 + 1;
    private const int SfmtN32 = SfmtN * 4;
    private const int SfmtPos1 = 122;
    private const uint Msk1 = 0xDFFFFFEFu, Msk2 = 0xDDFECB7Fu, Msk3 = 0xBFFAFFFFu, Msk4 = 0xBFFFFFF6u;
    private static readonly uint[] Parity = [0x00000001u, 0x00000000u, 0x00000000u, 0x13C9E684u];

    internal static uint GenerateKey(uint[] seed)
    {
        Require(seed.Length >= 4, "Invalid AZSys seed.");
        byte[] seedBytes = new byte[16];
        for (int i = 0; i < 4; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(seedBytes.AsSpan(i * 4, 4), seed[i]);
        uint key = Wave6Batch1Helper.UpdateCrc32(~seed[0], seedBytes)
                 ^ Wave6Batch1Helper.UpdateCrc32(~(seed[1] & 0xFFFFu), seedBytes)
                 ^ Wave6Batch1Helper.UpdateCrc32(~(seed[1] >> 16), seedBytes)
                 ^ Wave6Batch1Helper.UpdateCrc32(~seed[2], seedBytes)
                 ^ Wave6Batch1Helper.UpdateCrc32(~seed[3], seedBytes);
        return seed[0] ^ ~key;
    }

    internal static uint GenerateContentKey(ReadOnlySpan<byte> envBytes)
    {
        Require(envBytes.Length >= 16, "Invalid sysenv seed.");
        uint crc = Wave2.Crc32(envBytes[..16]);
        var sfmt = new Sfmt(crc);
        uint[] seed = new uint[4];
        seed[0] = sfmt.NextUInt32();
        seed[1] = (sfmt.NextUInt32() & 0xFFFFu) | (sfmt.NextUInt32() << 16);
        seed[2] = sfmt.NextUInt32();
        seed[3] = sfmt.NextUInt32();
        return GenerateKey(seed);
    }

    internal static void DecryptStream(byte[] data, long offset, uint key)
    {
        ulong hash = unchecked((ulong)key * 0x9E370001UL);
        if ((offset & 0x3F) != 0)
            hash = BitOperations.RotateLeft(hash, (int)offset);
        for (int i = 0; i < data.Length; i++)
        {
            data[i] ^= (byte)hash;
            hash = BitOperations.RotateLeft(hash, 1);
        }
    }

    internal static byte[] DecodeAsbIfPresent(byte[] data, long maxBytes, CancellationToken ct)
    {
        if (data.Length <= 0x14 || !data.AsSpan(0, 4).SequenceEqual("ASB\0"u8))
            return data;
        int packedSize = I32(data, 4);
        if (packedSize <= 4 || packedSize > data.Length - 0x10)
            return data;
        uint unpackedSize = U32(data, 8);
        uint key = unpackedSize ^ 0x9E370001u;
        int words = packedSize / 4;
        for (int i = 0, p = 0x10; i < words; i++, p += 4)
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(p, 4), unchecked(U32(data, p) - key));
        if (U32(data, 0x10) != Adler(data.AsSpan(0x14)))
            return data;
        byte[] inflated = Wave6Batch1Helper.UnpackZlibAutoBounded(data, 0x14, data.Length - 0x14, maxBytes, ct);
        byte[] result = new byte[checked(0x10 + inflated.Length)];
        data.AsSpan(0, 0x10).CopyTo(result);
        inflated.CopyTo(result.AsSpan(0x10));
        return result;
    }

    internal static bool TryParseIndexEntries(byte[] indexRaw, int count, long baseOffset, long fileLength,
        out List<(string Name, long Offset, long Size)> entries)
    {
        entries = [];
        int expected = count * 0x30;
        if (indexRaw.Length < expected) return false;
        entries = new List<(string, long, long)>(count);
        for (int i = 0, p = 0; i < count; i++, p += 0x30)
        {
            long off = checked(baseOffset + U32(indexRaw, p));
            long size = U32(indexRaw, p + 4);
            string entryName = Wave6Batch1Helper.DecodeSjisOrLenient(indexRaw.AsSpan(p + 0x10, 0x20));
            if (!Wave6Batch1Helper.IsCleanName(entryName) || off < 0 || size < 0 || off + size > fileLength)
                return false;
            entries.Add((entryName, off, size));
        }
        return true;
    }

    private sealed class Sfmt
    {
        private readonly uint[,] _state = new uint[SfmtN, 4];
        private int _idx;

        internal Sfmt(uint seed)
        {
            uint prev = _state[0, 0] = seed;
            for (int i = 1; i < SfmtN32; i++)
            {
                prev = unchecked(1812433253u * (prev ^ (prev >> 30)) + (uint)i);
                _state[i >> 2, i & 3] = prev;
            }
            _idx = SfmtN32;
            CertifyPeriod();
        }

        internal uint NextUInt32()
        {
            if (_idx >= SfmtN32)
            {
                GenerateAll();
                _idx = 0;
            }
            uint r = _state[_idx >> 2, _idx & 3];
            _idx++;
            return r;
        }

        private void GenerateAll()
        {
            int i;
            int r1 = SfmtN - 2;
            int r2 = SfmtN - 1;
            for (i = 0; i < SfmtN - SfmtPos1; i++)
            {
                Recurse(i, i, i + SfmtPos1, r1, r2);
                r1 = r2;
                r2 = i;
            }
            for (; i < SfmtN; i++)
            {
                Recurse(i, i, i + SfmtPos1 - SfmtN, r1, r2);
                r1 = r2;
                r2 = i;
            }
        }

        private void Recurse(int r, int a, int b, int c, int d)
        {
            uint[] x = new uint[4];
            uint[] y = new uint[4];
            LShift128(x, a, 1);
            RShift128(y, c, 1);
            _state[r, 0] = _state[a, 0] ^ x[0] ^ ((_state[b, 0] >> 11) & Msk1) ^ y[0] ^ (_state[d, 0] << 18);
            _state[r, 1] = _state[a, 1] ^ x[1] ^ ((_state[b, 1] >> 11) & Msk2) ^ y[1] ^ (_state[d, 1] << 18);
            _state[r, 2] = _state[a, 2] ^ x[2] ^ ((_state[b, 2] >> 11) & Msk3) ^ y[2] ^ (_state[d, 2] << 18);
            _state[r, 3] = _state[a, 3] ^ x[3] ^ ((_state[b, 3] >> 11) & Msk4) ^ y[3] ^ (_state[d, 3] << 18);
        }

        private void LShift128(uint[] result, int idx, int shift)
        {
            ulong th = ((ulong)_state[idx, 3] << 32) | _state[idx, 2];
            ulong tl = ((ulong)_state[idx, 1] << 32) | _state[idx, 0];
            ulong oh = (th << (shift * 8)) | (tl >> (64 - shift * 8));
            ulong ol = tl << (shift * 8);
            result[0] = (uint)ol;
            result[1] = (uint)(ol >> 32);
            result[2] = (uint)oh;
            result[3] = (uint)(oh >> 32);
        }

        private void RShift128(uint[] result, int idx, int shift)
        {
            ulong th = ((ulong)_state[idx, 3] << 32) | _state[idx, 2];
            ulong tl = ((ulong)_state[idx, 1] << 32) | _state[idx, 0];
            ulong oh = th >> (shift * 8);
            ulong ol = (tl >> (shift * 8)) | (th << (64 - shift * 8));
            result[0] = (uint)ol;
            result[1] = (uint)(ol >> 32);
            result[2] = (uint)oh;
            result[3] = (uint)(oh >> 32);
        }

        private void CertifyPeriod()
        {
            uint inner = 0;
            for (int i = 0; i < 4; i++) inner ^= _state[0, i] & Parity[i];
            for (int i = 16; i > 0; i >>= 1) inner ^= inner >> i;
            if ((inner & 1) == 1) return;
            for (int i = 0; i < 4; i++)
            {
                for (int j = 0; j < 32; j++)
                {
                    uint work = 1u << j;
                    if ((work & Parity[i]) != 0)
                    {
                        _state[0, i] ^= work;
                        return;
                    }
                }
            }
        }
    }
}

// 6. AZ System encrypted ARC (STRUCTURAL, scheme tag "ARC/AZ/encrypted")
public sealed class AzSysEncryptedArchiveFormat()
    : ClassicArchive("archive.azsys.encrypted", "AZ System Encrypted ARC", "AZ System", ".arc")
{
    private readonly record struct Scheme(uint IndexKey, uint? ContentKey);

    private static readonly Lazy<Scheme[]> Schemes = new(LoadSchemes);

    private static Scheme[] LoadSchemes()
    {
        if (!Wave6Schemes.TryGetScheme("ARC/AZ/encrypted", out var el) ||
            !el.TryGetProperty("KnownSchemes", out var map) ||
            map.ValueKind != JsonValueKind.Object)
            return [];
        var list = new List<Scheme>();
        foreach (var prop in map.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object ||
                !prop.Value.TryGetProperty("IndexKey", out var ik))
                continue;
            uint indexKey = ik.TryGetUInt32(out uint u) ? u : unchecked((uint)ik.GetInt64());
            uint? contentKey = null;
            if (prop.Value.TryGetProperty("ContentKey", out var ck) && ck.ValueKind == JsonValueKind.Number)
                contentKey = ck.TryGetUInt32(out uint cu) ? cu : unchecked((uint)ck.GetInt64());
            list.Add(new(indexKey, contentKey));
        }
        return [.. list];
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x45 || l.MaxProbeBytes < 0x30) return false;
        byte[] enc = s.ReadBytesAt(0, 0x30);
        byte[] hdr = new byte[0x30];
        foreach (var scheme in Schemes.Value)
        {
            Buffer.BlockCopy(enc, 0, hdr, 0, 0x30);
            AzSysEncryptedShared.DecryptStream(hdr, 0, scheme.IndexKey);
            if (!hdr.AsSpan(0, 4).SequenceEqual("ARC\0"u8)) continue;
            int extCount = I32(hdr, 4);
            int count = I32(hdr, 8);
            uint indexLen = U32(hdr, 12);
            if (extCount is >= 1 and <= 8 && count > 0 && count <= l.MaxEntryCount &&
                indexLen > 4 && indexLen <= l.MaxIndexBytes && 0x30L + indexLen <= s.Length)
                return true;
        }
        return false;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        byte[] encHeader = Bytes(s, 0, 0x30, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var candidates = new List<Scheme>();
        if (Wave6Batch1Helper.TryParseOptionalUInt(Key(c, "az_index_key"), out uint customIdx))
        {
            uint? customContent = Wave6Batch1Helper.TryParseOptionalUInt(Key(c, "az_content_key"), out uint cc) ? cc : null;
            candidates.Add(new(customIdx, customContent));
        }
        candidates.AddRange(Schemes.Value);

        Scheme matched = default;
        byte[]? header = null;
        bool found = false;
        foreach (var scheme in candidates)
        {
            byte[] trial = (byte[])encHeader.Clone();
            AzSysEncryptedShared.DecryptStream(trial, 0, scheme.IndexKey);
            if (!trial.AsSpan(0, 4).SequenceEqual("ARC\0"u8)) continue;
            int extCount = I32(trial, 4);
            int count = I32(trial, 8);
            uint indexLen = U32(trial, 12);
            if (extCount is >= 1 and <= 8 && count > 0 && count <= c.Limits.MaxEntryCount &&
                indexLen > 4 && indexLen <= c.Limits.MaxIndexBytes && 0x30L + indexLen <= s.Length)
            {
                matched = scheme;
                header = trial;
                found = true;
                break;
            }
        }
        Require(found && header is not null, "No matching AZ System encryption scheme.");
        int entryCount = Size(I32(header!, 8), c.Limits.MaxEntryCount);
        int packedIndexLen = Size(U32(header!, 12), c.Limits.MaxIndexBytes);
        byte[] packedIndex = Bytes(s, 0x30, packedIndexLen, c.Limits.MaxIndexBytes, c.CancellationToken);
        AzSysEncryptedShared.DecryptStream(packedIndex, 0x30, matched.IndexKey);
        uint checksum = U32(packedIndex, 0);
        Require(checksum == Adler(packedIndex.AsSpan(4)) || checksum == Wave2.Crc32(packedIndex.AsSpan(4)),
            "AZ System encrypted index checksum mismatch.");
        int rawIndexExpected = Size(checked((long)entryCount * 0x30), c.Limits.MaxIndexBytes);
        byte[] indexRaw = Wave6Batch1Helper.UnpackZlibAutoBounded(packedIndex, 4, packedIndex.Length - 4,
            rawIndexExpected, c.CancellationToken);
        Require(AzSysEncryptedShared.TryParseIndexEntries(indexRaw, entryCount, 0x30L + packedIndexLen, s.Length,
            out var entries), "Invalid AZ System encrypted index.");

        uint? contentKey = matched.ContentKey;
        if (!contentKey.HasValue)
        {
            var sysenv = entries.Find(e => e.Name.Equals("sysenv.tbl", StringComparison.OrdinalIgnoreCase));
            if (sysenv.Name is not null)
                contentKey = TryDeriveContentKey(s, sysenv.Offset, sysenv.Size, matched.IndexKey, c);
            else if (c.CompanionResolver is not null)
                contentKey = TryDeriveFromCompanionSystemArc(matched.IndexKey, c);
        }

        uint sysKey = matched.IndexKey;
        foreach (var e in entries)
        {
            string entryName = e.Name;
            long capOff = e.Offset, capSize = e.Size;
            if (entryName.Equals("sysenv.tbl", StringComparison.OrdinalIgnoreCase))
            {
                yield return new(entryName, capOff, capSize, null, ctx =>
                {
                    byte[] data = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    AzSysEncryptedShared.DecryptStream(data, capOff, sysKey);
                    if (data.Length > 4 && U32(data, 0) == Adler(data.AsSpan(4)))
                        return Wave6Batch1Helper.UnpackZlibAutoBounded(data, 4, data.Length - 4,
                            ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return data;
                });
            }
            else if (contentKey.HasValue)
            {
                uint ck = contentKey.Value;
                yield return new(entryName, capOff, capSize, null, ctx =>
                {
                    byte[] data = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    AzSysEncryptedShared.DecryptStream(data, capOff, ck);
                    return AzSysEncryptedShared.DecodeAsbIfPresent(data, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                });
            }
            else
            {
                yield return new(entryName, capOff, capSize,
                    UnavailableReason: "Companion system.arc with sysenv.tbl or az_content_key is required.");
            }
        }
    }

    private static uint? TryDeriveContentKey(IBinarySource s, long off, long size, uint indexKey, OperationContext c)
    {
        if (size <= 4) return null;
        byte[] data = Bytes(s, off, size, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        AzSysEncryptedShared.DecryptStream(data, off, indexKey);
        if (U32(data, 0) != Adler(data.AsSpan(4))) return null;
        byte[] env = Wave6Batch1Helper.UnpackZlibAutoBounded(data, 4, data.Length - 4, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        return env.Length >= 16 ? AzSysEncryptedShared.GenerateContentKey(env) : null;
    }

    private static uint? TryDeriveFromCompanionSystemArc(uint indexKey, OperationContext c)
    {
        try
        {
            var open = c.CompanionResolver!.TryOpenCompanionAsync("system.arc", c).GetAwaiter().GetResult();
            if (!open.IsSuccess) return null;
            using var sysArc = open.Value;
            if (sysArc.Length < 0x45) return null;
            byte[] hdr = Bytes(sysArc, 0, 0x30, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            AzSysEncryptedShared.DecryptStream(hdr, 0, indexKey);
            if (!hdr.AsSpan(0, 4).SequenceEqual("ARC\0"u8)) return null;
            int count = I32(hdr, 8);
            int idxLen = Size(U32(hdr, 12), c.Limits.MaxIndexBytes);
            if (count <= 0 || count > c.Limits.MaxEntryCount || 0x30L + idxLen > sysArc.Length) return null;
            byte[] packed = Bytes(sysArc, 0x30, idxLen, c.Limits.MaxIndexBytes, c.CancellationToken);
            AzSysEncryptedShared.DecryptStream(packed, 0x30, indexKey);
            if (U32(packed, 0) != Adler(packed.AsSpan(4)) && U32(packed, 0) != Wave2.Crc32(packed.AsSpan(4)))
                return null;
            byte[] raw = Wave6Batch1Helper.UnpackZlibAutoBounded(packed, 4, packed.Length - 4,
                Size(checked((long)count * 0x30), c.Limits.MaxIndexBytes), c.CancellationToken);
            if (!AzSysEncryptedShared.TryParseIndexEntries(raw, count, 0x30L + idxLen, sysArc.Length, out var entries))
                return null;
            var sysenv = entries.Find(e => e.Name.Equals("sysenv.tbl", StringComparison.OrdinalIgnoreCase));
            return sysenv.Name is not null ? TryDeriveContentKey(sysArc, sysenv.Offset, sysenv.Size, indexKey, c) : null;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return null;
        }
    }
}

// 7. AZ System ISAAC-encrypted ARC (STRUCTURAL)
public sealed class AzSysIsaacArchiveFormat()
    : ClassicArchive("archive.azsys.isaac", "AZ System ISAAC ARC", "AZ System", ".arc")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x45 || l.MaxProbeBytes < 0x30) return false;
        byte[] header = s.ReadBytesAt(0, 0x30);
        new AzIsaacCipher((uint)s.Length).Decrypt(header, 0, header.Length, 0);
        if (!header.AsSpan(0, 4).SequenceEqual("ARC\0"u8)) return false;
        int extCount = I32(header, 4);
        int count = I32(header, 8);
        uint indexLen = U32(header, 12);
        return extCount is >= 1 and <= 8 && count > 0 && count <= l.MaxEntryCount &&
               indexLen > 0 && indexLen <= l.MaxIndexBytes && 0x30L + indexLen <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        byte[] header = Bytes(s, 0, 0x30, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var cipher = new AzIsaacCipher((uint)s.Length);
        cipher.Decrypt(header, 0, header.Length, 0);
        Require(header.AsSpan(0, 4).SequenceEqual("ARC\0"u8), "Invalid AZ System ISAAC header.");
        int count = Size(I32(header, 8), c.Limits.MaxEntryCount);
        int packedIndexLen = Size(U32(header, 12), c.Limits.MaxIndexBytes);
        byte[] packedIndex = Bytes(s, 0x30, packedIndexLen, c.Limits.MaxIndexBytes, c.CancellationToken);
        cipher.Decrypt(packedIndex, 0, packedIndex.Length, 0x30);
        int rawIndexExpected = Size(checked((long)count * 0x30), c.Limits.MaxIndexBytes);
        byte[] indexRaw = Wave6Batch1Helper.UnpackZlibAutoBounded(packedIndex, 0, packedIndex.Length,
            rawIndexExpected, c.CancellationToken);
        Require(AzSysEncryptedShared.TryParseIndexEntries(indexRaw, count, 0x30L + packedIndexLen, s.Length,
            out var entries), "Invalid AZ System ISAAC index.");
        foreach (var e in entries)
        {
            long capOff = e.Offset, capSize = e.Size;
            yield return new(e.Name, capOff, capSize, null, ctx =>
            {
                byte[] data = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                new AzIsaacCipher((uint)capSize).Decrypt(data, 0, data.Length, 0);
                return AzSysEncryptedShared.DecodeAsbIfPresent(data, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
            });
        }
    }

    internal sealed class AzIsaacCipher
    {
        private readonly uint[] _key = new uint[0x100];

        internal AzIsaacCipher(uint seed)
        {
            var isaac = new Isaac64Cipher(seed);
            for (int i = 0; i < _key.Length; i++)
                _key[i] = isaac.NextUInt32();
        }

        internal void Decrypt(byte[] data, int index, int length, ushort offset)
        {
            for (int i = 0; i < length; i++)
            {
                data[index + i] ^= (byte)BitOperations.RotateLeft(_key[offset & 0xFF] ^ 0x1000193u, offset >> 8);
                offset++;
            }
        }
    }

    private sealed class Isaac64Cipher
    {
        private int _count;
        private readonly ulong[] _entropy = new ulong[0x100];
        private readonly ulong[] _state = new ulong[0x100];
        private ulong _aa, _bb, _cc;
        private ulong _a, _b, _c, _d, _e, _f, _g, _h;

        internal Isaac64Cipher(uint seed)
        {
            uint[] e32 = new uint[0x200];
            e32[0] = seed ^ 0x9E370001u;
            for (uint i = 1; i < 0x200u; i++)
                e32[i] = unchecked(i - 0x61C88647u * (e32[i - 1] ^ (e32[i - 1] >> 30)));
            for (int i = 0; i < 0x100; i++)
                _entropy[i] = e32[i * 2] | ((ulong)e32[i * 2 + 1] << 32);
            Init();
        }

        private void Mix()
        {
            _a -= _e; _f ^= _h >> 9;  _h += _a;
            _b -= _f; _g ^= _a << 9;  _a += _b;
            _c -= _g; _h ^= _b >> 23; _b += _c;
            _d -= _h; _a ^= _c << 15; _c += _d;
            _e -= _a; _b ^= _d >> 14; _d += _e;
            _f -= _b; _c ^= _e << 20; _e += _f;
            _g -= _c; _d ^= _f >> 17; _f += _g;
            _h -= _d; _e ^= _g << 14; _g += _h;
        }

        private void Init()
        {
            _aa = _bb = _cc = 0;
            _a = _b = _c = _d = _e = _f = _g = _h = 0x9E3779B97F4A7C13UL;
            for (int i = 0; i < 4; i++) Mix();
            for (int i = 0; i < 0x100; i += 8)
            {
                _a += _entropy[i];     _b += _entropy[i + 1]; _c += _entropy[i + 2]; _d += _entropy[i + 3];
                _e += _entropy[i + 4]; _f += _entropy[i + 5]; _g += _entropy[i + 6]; _h += _entropy[i + 7];
                Mix();
                _state[i] = _a;     _state[i + 1] = _b; _state[i + 2] = _c; _state[i + 3] = _d;
                _state[i + 4] = _e; _state[i + 5] = _f; _state[i + 6] = _g; _state[i + 7] = _h;
            }
            for (int i = 0; i < 0x100; i += 8)
            {
                _a += _state[i];     _b += _state[i + 1]; _c += _state[i + 2]; _d += _state[i + 3];
                _e += _state[i + 4]; _f += _state[i + 5]; _g += _state[i + 6]; _h += _state[i + 7];
                Mix();
                _state[i] = _a;     _state[i + 1] = _b; _state[i + 2] = _c; _state[i + 3] = _d;
                _state[i + 4] = _e; _state[i + 5] = _f; _state[i + 6] = _g; _state[i + 7] = _h;
            }
            Shuffle();
            _count = 0x100;
        }

        private void RngStep(ulong mix, ref int m, ref int m2, ref int r)
        {
            ulong x = _state[m];
            _aa = mix + _state[m2++];
            ulong y = _state[(x >> 3) & 0xFF] + _aa + _bb;
            _state[m++] = y;
            _entropy[r++] = _bb = _state[(y >> 11) & 0xFF] + x;
        }

        private void Shuffle()
        {
            int m1 = 0, r = 0, mend = 0x80, m2 = 0x80;
            _bb += ++_cc;
            while (m1 < mend)
            {
                RngStep(~(_aa ^ (_aa << 21)), ref m1, ref m2, ref r);
                RngStep(_aa ^ (_aa >> 5), ref m1, ref m2, ref r);
                RngStep(_aa ^ (_aa << 12), ref m1, ref m2, ref r);
                RngStep(_aa ^ (_aa >> 33), ref m1, ref m2, ref r);
            }
            m2 = 0;
            while (m2 < mend)
            {
                RngStep(~(_aa ^ (_aa << 21)), ref m1, ref m2, ref r);
                RngStep(_aa ^ (_aa >> 5), ref m1, ref m2, ref r);
                RngStep(_aa ^ (_aa << 12), ref m1, ref m2, ref r);
                RngStep(_aa ^ (_aa >> 33), ref m1, ref m2, ref r);
            }
        }

        internal uint NextUInt32()
        {
            if (_count-- == 0)
            {
                Shuffle();
                _count = 0xFF;
            }
            ulong num = _entropy[_count];
            return (uint)num ^ (uint)(num >> 32);
        }
    }
}

// 8. Adobe AIR DAT (STRUCTURAL)
public sealed class AdobeAirArchiveFormat()
    : ClassicArchive("archive.adobe.air", "Adobe AIR Archive", "Adobe", ".dat")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length is < 10 or > 0x40000000 || l.MaxProbeBytes < 4) return false;
        byte[] head = s.ReadBytesAt(0, 4);
        uint indexPos = BinaryPrimitives.ReadUInt32BigEndian(head);
        if (indexPos < 4 || indexPos >= s.Length) return false;
        long indexSize = s.Length - indexPos;
        if (indexSize is < 2 or > 0x100000 || indexSize > l.MaxIndexBytes) return false;
        byte[] packed = s.ReadBytesAt(indexPos, (int)indexSize);
        byte[] raw;
        try { raw = Wave6Batch1Helper.ReadDeflateBounded(packed, 0, packed.Length, l.MaxIndexBytes, default); }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure) { return false; }
        return TryParseAmf3Index(raw, indexPos, s.Length, l.MaxEntryCount, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint indexPos = BinaryPrimitives.ReadUInt32BigEndian(Bytes(s, 0, 4, 4, c.CancellationToken));
        Require(indexPos >= 4 && indexPos < s.Length, "Invalid Adobe AIR index offset.");
        int indexSize = Size(s.Length - indexPos, Math.Min(0x100000L, c.Limits.MaxIndexBytes));
        byte[] packed = Bytes(s, indexPos, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        byte[] raw = Wave6Batch1Helper.ReadDeflateBounded(packed, 0, packed.Length, c.Limits.MaxIndexBytes, c.CancellationToken);
        Require(TryParseAmf3Index(raw, indexPos, s.Length, c.Limits.MaxEntryCount, out var entries),
            "Invalid Adobe AIR AMF3 index.");
        foreach (var e in entries)
        {
            long capOff = e.Offset, capSize = e.Size;
            if (capSize == 0)
            {
                yield return new(e.Name, capOff, 0, 0, _ => []);
            }
            else
            {
                yield return new(e.Name, capOff, capSize, null, ctx =>
                {
                    byte[] data = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return Wave6Batch1Helper.ReadDeflateBounded(data, 0, data.Length,
                        ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                });
            }
        }
    }

    private static bool TryParseAmf3Index(byte[] raw, long indexPos, long fileLength, int maxCount,
        out List<(string Name, long Offset, long Size)> entries)
    {
        entries = [];
        if (raw.Length < 4 || raw[0] != 0x0A || raw[1] != 0x0B || raw[2] != 0x01) return false;
        int pos = 3;
        while (pos < raw.Length)
        {
            int encodedLen = raw[pos++];
            if ((encodedLen & 1) == 0) return false;
            int len = encodedLen >> 1;
            if (len == 0) break;
            if (len > 127 || pos + len + 5 > raw.Length) return false;
            string entryName;
            try { entryName = Utf8.GetString(raw, pos, len); }
            catch (DecoderFallbackException) { return false; }
            pos += len;
            if (!Wave6Batch1Helper.IsCleanName(entryName)) return false;
            if (raw[pos] != 0x09 || raw[pos + 1] != 0x05 || raw[pos + 2] != 0x01 || raw[pos + 3] != 0x04)
                return false;
            pos += 4;
            if (!TryReadAmf3Int(raw, ref pos, out uint offset)) return false;
            if (pos >= raw.Length || raw[pos++] != 0x04) return false;
            if (!TryReadAmf3Int(raw, ref pos, out uint size)) return false;
            if ((long)offset + size > fileLength || (long)offset + size > indexPos && size > 0) return false;
            entries.Add((entryName, offset, size));
            if (entries.Count > maxCount) return false;
        }
        return entries.Count > 0;
    }

    private static bool TryReadAmf3Int(byte[] raw, ref int pos, out uint value)
    {
        value = 0;
        if (pos >= raw.Length) return false;
        uint u = raw[pos++];
        if (u < 0x80) { value = u; return true; }
        if (pos >= raw.Length) return false;
        u = (u & 0x7F) << 7;
        uint b = raw[pos++];
        if (b < 0x80) { value = u | b; return true; }
        if (pos >= raw.Length) return false;
        u = (u | (b & 0x7F)) << 7;
        b = raw[pos++];
        if (b < 0x80) { value = u | b; return true; }
        if (pos >= raw.Length) return false;
        u = (u | (b & 0x7F)) << 8;
        value = u | raw[pos++];
        return true;
    }
}

// 9. Artemis MJA0 animation container (MAGIC)
public sealed class ArtemisMjaArchiveFormat()
    : ClassicArchive("archive.artemis.mja", "Artemis MJA", "Artemis", ".mja")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 12 || l.MaxProbeBytes < 12 || !Magic(s, "MJA0"u8)) return false;
        int count = s.ReadInt32LE(4);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        return 12L + s.ReadUInt32LE(8) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        string baseName = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrEmpty(baseName)) baseName = "frame";
        long offset = 8;
        int i = 0;
        while (offset < s.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Size(i + 1L, c.Limits.MaxEntryCount);
            Bounds(offset, 4, s.Length);
            long size = s.ReadUInt32LE(offset);
            offset += 4;
            Bounds(offset, size, s.Length);
            string ext = size >= 2 ? Wave2.DetectExt(s.ReadBytesAt(offset, (int)Math.Min(12, size))) : ".bin";
            yield return new($"{baseName}#{i++:D4}{ext}", offset, size);
            offset += size;
        }
    }
}

// 10. Bishop PK archive (MAGIC)
public sealed class BishopPkArchiveFormat()
    : ClassicArchive("archive.bishop.pk", "Bishop PK", "Bishop", ".pk")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x23C || l.MaxProbeBytes < 8 || s.ReadUInt32LE(0) != 0x4B508E8Cu) return false;
        int count = s.ReadInt32LE(4);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexSize = (long)count * 0x230;
        return indexSize <= l.MaxIndexBytes && 0xCL + indexSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        int indexSize = Size(checked((long)count * 0x230), c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, 0xC, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0, p = 0; i < count; i++, p += 0x230)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            string entryName = Wave6Batch1Helper.DecodeSjisOrLenient(index.AsSpan(p, 0x200));
            Require(Wave6Batch1Helper.IsCleanName(entryName), "Invalid Bishop PK entry name.");
            long off = U32(index, p + 0x204);
            long size = U32(index, p + 0x208);
            Bounds(off, size, s.Length);
            yield return new(entryName, off, size);
        }
    }
}

// 11. CatSystem BinV1 archive (MAGIC)
public sealed class CatSystemBinV1ArchiveFormat()
    : ClassicArchive("archive.catsystem.binv1", "CatSystem BinV1", "CatSystem", ".bin")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 10 || s.ReadUInt32LE(0) != 0x40674461u) return false;
        long pos = 8;
        try
        {
            string first = Wave6Batch1Helper.ReadUtf16LengthPrefixed(s, ref pos, Math.Min(s.Length, 8L + l.MaxIndexBytes));
            return first.Length > 0 && Wave6Batch1Helper.IsCleanName(first) && pos + 4 <= s.Length;
        }
        catch (Exception ex) when (BadInput(ex)) { return false; }
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long pos = 8;
        long indexLimit = Math.Min(s.Length, 8L + c.Limits.MaxIndexBytes);
        var entries = new List<(string Name, long Offset)>();
        while (true)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            string entryName = Wave6Batch1Helper.ReadUtf16LengthPrefixed(s, ref pos, indexLimit);
            if (entryName.Length == 0) break;
            Require(Wave6Batch1Helper.IsCleanName(entryName), "Invalid BinV1 entry name.");
            Bounds(pos, 4, indexLimit);
            long off = s.ReadUInt32LE(pos);
            pos += 4;
            entries.Add((entryName, off));
            Size(entries.Count, c.Limits.MaxEntryCount);
        }
        for (int i = 0; i < entries.Count; i++)
        {
            long off = entries[i].Offset;
            long next = i + 1 < entries.Count ? entries[i + 1].Offset : s.Length;
            Require(next >= off, "Non-monotonic BinV1 entry offset.");
            long size = next - off;
            Bounds(off, size, s.Length);
            long capOff = off, capSize = size;
            yield return new(entries[i].Name, capOff, capSize, capSize, ctx =>
            {
                byte[] data = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                for (int j = 0; j < data.Length; j++)
                {
                    byte key = unchecked((byte)((capOff + j) * 0x9D + j * 0x773));
                    data[j] = unchecked((byte)(data[j] - key));
                }
                return data;
            });
        }
    }
}

// 12. CatSystem CsPack1 / CsPack2 DAT (MAGIC)
public sealed class CatSystemDatArchiveFormat()
    : ClassicArchive("archive.catsystem.dat", "CatSystem CsPack", "CatSystem", ".dat")
{
    private const string Alphabet = "_0123456789abcdefghijklmnopqrstuvwxyz_";

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 24 || l.MaxProbeBytes < 12 || !Magic(s, "CsPack"u8)) return false;
        int version = s.ReadUInt8(6) - '0';
        if (version is not (1 or 2)) return false;
        long dataOffset = s.ReadUInt32LE(8);
        int entrySize = 12 * version;
        if (dataOffset < 12 + entrySize || dataOffset > s.Length || dataOffset - 12 > l.MaxIndexBytes) return false;
        long count = (dataOffset - 12) / entrySize;
        return count > 0 && count <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int version = s.ReadUInt8(6) - '0';
        long dataOffset = s.ReadUInt32LE(8);
        int entrySize = 12 * version;
        int nameLength = version == 1 ? 0x0C : 0x1E;
        int extPos = version == 1 ? 0x08 : 0x10;
        int count = Size((dataOffset - 12) / entrySize, c.Limits.MaxEntryCount);
        int indexSize = Size(checked((long)count * entrySize), c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, 12, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        byte[] decoded = new byte[nameLength];
        long nextOffset = dataOffset;
        for (int i = 0, p = 0; i < count; i++, p += entrySize)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            string entryName = DecryptName(index.AsSpan(p, entrySize), nameLength, extPos, decoded);
            Require(Wave6Batch1Helper.IsCleanName(entryName), "Invalid CsPack entry name.");
            long off = nextOffset;
            nextOffset = U32(index, p) ^ U32(index, p + 4) ^ U32(index, p + entrySize - 4);
            Require(nextOffset >= off, "Non-monotonic CsPack entry offset.");
            long size = nextOffset - off;
            Bounds(off, size, s.Length);
            yield return new(entryName, off, size);
        }
    }

    private static string DecryptName(ReadOnlySpan<byte> entry, int nameLength, int extPos, byte[] buf)
    {
        int length = nameLength / 6 * 4;
        int dst = 0;
        for (int pos = 0; pos < length; pos += 4)
        {
            uint num = U32(entry, pos);
            for (int i = 5; i >= 0; i--)
            {
                uint val = num % 40;
                num /= 40;
                buf[dst + i] = (byte)val;
            }
            dst += 6;
        }
        var sb = new StringBuilder(nameLength);
        AppendChars(sb, buf, 0, nameLength - 4);
        if (buf[extPos] != 0)
        {
            sb.Append('.');
            AppendChars(sb, buf, extPos, 3);
        }
        return sb.ToString();
    }

    private static void AppendChars(StringBuilder sb, byte[] buf, int pos, int length)
    {
        for (int i = 0; i < length; i++)
        {
            byte idx = buf[pos + i];
            if (idx == 0) break;
            Require(idx < Alphabet.Length, "Invalid CsPack name character index.");
            sb.Append(Alphabet[idx]);
        }
    }
}

// 13. CatSystem PidaV1 multi-image container (MAGIC)
public sealed class CatSystemPidaV1ArchiveFormat()
    : ClassicArchive("archive.catsystem.pidav1", "CatSystem PidaV1", "CatSystem")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 24 || l.MaxProbeBytes < 10 || s.ReadUInt32LE(0) != 0x6DF22373u) return false;
        long pos = 8;
        try
        {
            string first = Wave6Batch1Helper.ReadUtf16LengthPrefixed(s, ref pos, Math.Min(s.Length, 8L + l.MaxIndexBytes));
            return first.Length > 0 && Wave6Batch1Helper.IsCleanName(first) && pos + 12 <= s.Length;
        }
        catch (Exception ex) when (BadInput(ex)) { return false; }
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long pos = 8;
        long indexLimit = Math.Min(s.Length, 8L + c.Limits.MaxIndexBytes);
        var entries = new List<(string Name, long RelOffset, ushort W, ushort H, short Ox, short Oy)>();
        while (true)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            string entryName = Wave6Batch1Helper.ReadUtf16LengthPrefixed(s, ref pos, indexLimit);
            if (entryName.Length == 0) break;
            Require(Wave6Batch1Helper.IsCleanName(entryName), "Invalid PidaV1 entry name.");
            Bounds(pos, 12, indexLimit);
            byte[] rec = s.ReadBytesAt(pos, 12);
            pos += 12;
            entries.Add((entryName, U32(rec, 0), (ushort)U16(rec, 4), (ushort)U16(rec, 6),
                BinaryPrimitives.ReadInt16LittleEndian(rec.AsSpan(8, 2)),
                BinaryPrimitives.ReadInt16LittleEndian(rec.AsSpan(10, 2))));
            Size(entries.Count, c.Limits.MaxEntryCount);
        }
        long dataBase = pos;
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            long off = checked(dataBase + e.RelOffset);
            long next = i + 1 < entries.Count ? checked(dataBase + entries[i + 1].RelOffset) : s.Length;
            Require(next >= off, "Non-monotonic PidaV1 entry offset.");
            long size = next - off;
            Bounds(off, size, s.Length);
            var meta = new Dictionary<string, string>
            {
                ["width"] = e.W.ToString(CultureInfo.InvariantCulture),
                ["height"] = e.H.ToString(CultureInfo.InvariantCulture),
                ["offsetX"] = e.Ox.ToString(CultureInfo.InvariantCulture),
                ["offsetY"] = e.Oy.ToString(CultureInfo.InvariantCulture)
            };
            yield return new(e.Name, off, size, Metadata: meta);
        }
    }
}

// 14. Circus DAT archive (STRUCTURAL)
public sealed class CircusDatArchiveFormat()
    : ClassicArchive("archive.circus.dat", "Circus DAT", "Circus", ".dat")
{
    private static readonly int[] V1NameLengths = [0x24, 0x30, 0x3C];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 16 || l.MaxProbeBytes < 16) return false;
        if (TryReadV1(s, l, default, out _)) return true;
        return TryReadV2(s, l, default, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        if (TryReadV1(s, c.Limits, c.CancellationToken, out var v1))
            return v1;
        Require(TryReadV2(s, c.Limits, c.CancellationToken, out var v2), "Invalid Circus DAT index.");
        return v2;
    }

    private static bool TryReadV1(IBinarySource s, ResourceLimits l, CancellationToken ct, out List<Item> result)
    {
        result = [];
        int rawCount = s.ReadInt32LE(0);
        if (rawCount <= 1 || rawCount > Math.Min(0xFFFFF, l.MaxEntryCount)) return false;
        foreach (int nameLen in V1NameLengths)
        {
            long indexSize = (long)(nameLen + 4) * rawCount;
            if (indexSize > l.MaxIndexBytes || 4L + indexSize > s.Length) continue;
            int count = rawCount - 1;
            byte[] index = s.ReadBytesAt(4, (int)indexSize);
            long nextOffset = U32(index, nameLen);
            if (nextOffset < 4L + indexSize || nextOffset > s.Length) continue;
            uint firstSize = U32(index, nameLen - 4);
            long secondOffset = U32(index, nameLen * 2 + 4);
            if (secondOffset - nextOffset == firstSize) continue;
            var list = new List<Item>(count);
            bool ok = true;
            for (int i = 0, p = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                string entryName = Wave6Batch1Helper.DecodeSjisOrLenient(index.AsSpan(p, nameLen));
                if (!Wave6Batch1Helper.IsCleanName(entryName)) { ok = false; break; }
                p += nameLen;
                long off = nextOffset;
                nextOffset = (i + 1 == count) ? s.Length : U32(index, p + 4 + nameLen);
                if (nextOffset < off || off < indexSize || nextOffset > s.Length) { ok = false; break; }
                list.Add(new(entryName, off, nextOffset - off));
                p += 4;
            }
            if (ok && list.Count > 0)
            {
                result = list;
                return true;
            }
        }
        return false;
    }

    private static bool TryReadV2(IBinarySource s, ResourceLimits l, CancellationToken ct, out List<Item> result)
    {
        result = [];
        if (s.Length < 16) return false;
        int count = s.ReadInt32LE(s.Length - 4);
        long startOffset = s.ReadInt32LE(s.Length - 8);
        if (count <= 1 || count > Math.Min(0xFFFFF, l.MaxEntryCount)) return false;
        long footerEnd = s.Length - 8;
        if (startOffset < 0 || startOffset >= footerEnd || footerEnd - startOffset > l.MaxIndexBytes) return false;
        byte[] index = s.ReadBytesAt(startOffset, (int)(footerEnd - startOffset));
        int p = 0;
        var list = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (p + 1 > index.Length) return false;
            int nameLen = index[p++];
            if (nameLen == 0 || nameLen > 0x40 || p + nameLen + 12 > index.Length) return false;
            string entryName = Wave6Batch1Helper.DecodeSjisOrLenient(index.AsSpan(p, nameLen));
            if (!Wave6Batch1Helper.IsCleanName(entryName)) return false;
            p += nameLen;
            long size = U32(index, p);
            p += 8;
            long off = I32(index, p);
            p += 4;
            if (off < 0 || off + size > startOffset) return false;
            list.Add(new(entryName, off, size));
        }
        if (p != index.Length || list.Count == 0) return false;
        result = list;
        return true;
    }
}

// 15. Circus VC PAK archive (MAGIC, CP932 fullwidth VC trial/retail header)
public sealed class CircusVcPakArchiveFormat()
    : ClassicArchive("archive.circus.vcpak", "Circus VC PAK", "Circus", ".pak")
{
    private static readonly byte[] TrialSignature = [0x82, 0x75, 0x82, 0x62, 0x91, 0xCC, 0x8C, 0xB1, 0x94, 0xC5];
    private static readonly byte[] RetailSignature = [0x82, 0x75, 0x82, 0x62, 0x90, 0xBB, 0x95, 0x69, 0x94, 0xC5];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x20) return false;
        bool isTrial = Magic(s, TrialSignature);
        if (!isTrial && !Magic(s, RetailSignature)) return false;
        uint key = isTrial ? 0x38u : 0x58u;
        uint ukey = key | (key << 8) | (key << 16) | (key << 24);
        long count = s.ReadUInt32LE(0x18) ^ ukey;
        long indexSize = s.ReadUInt32LE(0x1C) ^ ukey;
        return count > 0 && count <= l.MaxEntryCount &&
               indexSize >= count * 0x10 && indexSize <= l.MaxIndexBytes &&
               0x20L + indexSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        bool isTrial = Magic(s, TrialSignature);
        byte indexKey = (byte)(isTrial ? 0x38 : 0x58);
        byte dataKey = (byte)(isTrial ? 0x25 : 0x24);
        uint ukey = (uint)(indexKey | (indexKey << 8) | (indexKey << 16) | (indexKey << 24));
        int count = Size(s.ReadUInt32LE(0x18) ^ ukey, c.Limits.MaxEntryCount);
        int indexSize = Size(s.ReadUInt32LE(0x1C) ^ ukey, c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, 0x20, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0; i < index.Length; i++) index[i] ^= indexKey;

        int indexPos = 4;
        int namesPos = checked(count * 0x10);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(indexPos + 12 <= index.Length, "Truncated VC PAK index entry.");
            int nameLen = I32(index, indexPos);
            Require(nameLen > 0 && namesPos + nameLen <= index.Length, "Invalid VC PAK name length.");
            string entryName = Wave6Batch1Helper.DecodeSjisOrLenient(index.AsSpan(namesPos, nameLen));
            Require(Wave6Batch1Helper.IsCleanName(entryName), "Invalid VC PAK entry name.");
            long off = U32(index, indexPos + 4);
            long size = U32(index, indexPos + 8);
            Bounds(off, size, s.Length);
            indexPos += 0x10;
            namesPos += nameLen + 1;

            long capOff = off, capSize = size;
            bool isCs = entryName.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
            bool isCps = entryName.EndsWith(".cps", StringComparison.OrdinalIgnoreCase);
            yield return new(entryName, capOff, capSize, null, ctx =>
            {
                byte[] data = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                for (int j = 0; j < data.Length; j++) data[j] ^= dataKey;
                if (isCs)
                {
                    for (int j = 0; j < data.Length; j++) data[j]--;
                }
                else if (isCps && data.Length >= 4)
                {
                    data = UnpackCps(data, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                }
                return data;
            });
        }
    }

    private static byte[] UnpackCps(byte[] input, long maxBytes, CancellationToken ct)
    {
        uint unpackedSize = (U32(input, 0) ^ 0x0A415FCFu) & 0x0FFFFFFFu;
        int type = input[3] >> 4;
        if (type > 3) return input;
        DecryptCps(input);
        int outLen = Size(unpackedSize, maxBytes);
        byte[] output = new byte[outLen];
        switch (type)
        {
            case 0:
                Require(4 + outLen <= input.Length, "Truncated CPS v0 stream.");
                Buffer.BlockCopy(input, 4, output, 0, outLen);
                break;
            case 1:
                UnpackCpsV1(input, output, ct);
                break;
            case 2:
                UnpackCpsV2(input, output, ct);
                break;
            case 3:
                UnpackCpsV3(input, output, ct);
                break;
        }
        return output;
    }

    private static void DecryptCps(byte[] input)
    {
        int length = input.Length;
        if (length < 0x308) return;
        input[4] ^= input[length - 1];
        const int key = 0xFF;
        length -= 8;
        int a = 8 + length - key;
        int b = 8 + length / 0x200 + key;
        (input[a], input[b]) = (input[b], input[a]);
        a = 8 + key + 2 * (length / 0x200);
        b = 8 + length - 2 * key;
        (input[a], input[b]) = (input[b], input[a]);
    }

    private static void UnpackCpsV1(byte[] input, byte[] output, CancellationToken ct)
    {
        var bits = new ReverseBitReader(input, 4);
        int dst = 0;
        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int count = bits.ReadBits(4);
            Require(count >= 0, "Truncated CPS v1 stream.");
            int flag = bits.ReadBits(1);
            Require(flag >= 0, "Truncated CPS v1 flag.");
            if (flag != 0)
            {
                for (int i = 0; i <= count && dst < output.Length; i++)
                {
                    int b = bits.ReadBits(8);
                    Require(b >= 0, "Truncated CPS v1 literal.");
                    output[dst++] = (byte)b;
                }
            }
            else
            {
                int b = bits.ReadBits(8);
                Require(b >= 0, "Truncated CPS v1 fill.");
                for (int i = 0; i < count && dst < output.Length; i++)
                    output[dst++] = (byte)b;
            }
        }
    }

    private static void UnpackCpsV2(byte[] input, byte[] output, CancellationToken ct)
    {
        Require(input.Length >= 38 && output.Length > 0, "Truncated CPS v2 header.");
        output[^1] = input[36];
        var bits = new ReverseBitReader(input, 38);
        for (int dst = 0; dst + 1 < output.Length; dst += 2)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int flag = bits.ReadBits(1);
            Require(flag >= 0, "Truncated CPS v2 flag.");
            if (flag != 0)
            {
                int hi = bits.ReadBits(8);
                int lo = bits.ReadBits(8);
                Require(hi >= 0 && lo >= 0, "Truncated CPS v2 literal.");
                output[dst + 1] = (byte)hi;
                output[dst] = (byte)lo;
            }
            else
            {
                int j = 0;
                for (; j < 30; j += 2)
                {
                    int bit = bits.ReadBits(1);
                    Require(bit >= 0, "Truncated CPS v2 palette bit.");
                    if (bit != 0) break;
                }
                output[dst] = input[4 + j];
                output[dst + 1] = input[5 + j];
            }
        }
    }

    private static void UnpackCpsV3(byte[] input, byte[] output, CancellationToken ct)
    {
        if (output.Length <= 128)
        {
            Require(4 + output.Length <= input.Length, "Truncated CPS v3 stream.");
            Buffer.BlockCopy(input, 4, output, 0, output.Length);
            return;
        }
        Require(132 <= input.Length, "Truncated CPS v3 prefix.");
        Buffer.BlockCopy(input, 4, output, 0, 128);
        int dst = 128;
        var bits = new ReverseBitReader(input, 132);
        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int flag = bits.ReadBits(1);
            Require(flag >= 0, "Truncated CPS v3 flag.");
            if (flag != 0)
            {
                int offset = bits.ReadBits(7) + 1;
                int count = bits.ReadBits(4) + 2;
                Require(offset > 0 && count > 0, "Truncated CPS v3 match.");
                if (dst + count > output.Length) count = output.Length - dst;
                Wave6Batch1Helper.CopyOverlapped(output, dst - offset, dst, count);
                dst += count;
            }
            else
            {
                int b = bits.ReadBits(8);
                Require(b >= 0, "Truncated CPS v3 literal.");
                output[dst++] = (byte)b;
            }
        }
    }

    private struct ReverseBitReader(byte[] data, int pos)
    {
        private int _pos = pos;
        private int _bits;
        private int _cached;

        internal int ReadBits(int count)
        {
            while (_cached < count)
            {
                if (_pos >= data.Length) return -1;
                _bits |= data[_pos++] << _cached;
                _cached += 8;
            }
            int value = 0;
            _cached -= count;
            while (count-- > 0)
            {
                value |= (_bits & 1) << count;
                _bits >>= 1;
            }
            return value;
        }
    }
}

// 16. Circus VC PAC archive (STRUCTURAL)
public sealed class CircusVcPacArchiveFormat()
    : ClassicArchive("archive.circus.vcpac", "Circus VC PAC", "Circus", ".pac")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x58 || l.MaxProbeBytes < 0x58) return false;
        if (s.ReadUInt32LE(0) != 1) return false;
        int count = s.ReadInt32LE(4);
        long baseOffset = s.ReadUInt32LE(8);
        long fileSize = s.ReadUInt32LE(0xC);
        if (count <= 0 || count > l.MaxEntryCount || fileSize != s.Length) return false;
        long indexSize = (long)count * 0x38;
        if (indexSize > l.MaxIndexBytes || 0x20L + indexSize > baseOffset || baseOffset >= s.Length) return false;
        byte[] first = s.ReadBytesAt(0x20, 0x28);
        string firstName = Wave6Batch1Helper.DecodeSjisOrLenient(first.AsSpan(0, 0x20));
        if (!Wave6Batch1Helper.IsCleanName(firstName)) return false;
        long size = U32(first, 0x20), off = baseOffset + U32(first, 0x24);
        return off + size <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        long baseOffset = s.ReadUInt32LE(8);
        int indexSize = Size(checked((long)count * 0x38), c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, 0x20, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0, p = 0; i < count; i++, p += 0x38)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            string entryName = Wave6Batch1Helper.DecodeSjisOrLenient(index.AsSpan(p, 0x20));
            Require(Wave6Batch1Helper.IsCleanName(entryName), "Invalid VC PAC entry name.");
            long size = U32(index, p + 0x20);
            long off = checked(baseOffset + U32(index, p + 0x24));
            Bounds(off, size, s.Length);
            yield return new(entryName, off, size);
        }
    }
}

// 17. PVNS PBZ1 archive (MAGIC, scheme tag "PBZ")
public sealed class PvnsPbzArchiveFormat()
    : ClassicArchive("archive.cmvs.pbz", "PVNS PBZ1", "CMVS", ".pbz")
{
    private readonly record struct Scheme(byte[] ArcKey, byte[] ScriptKey);

    private static readonly Lazy<Scheme[]> Schemes = new(LoadSchemes);

    private static Scheme[] LoadSchemes()
    {
        if (!Wave6Schemes.TryGetScheme("PBZ", out var el) ||
            !el.TryGetProperty("KnownSchemes", out var map) ||
            map.ValueKind != JsonValueKind.Object)
            return [];
        var list = new List<Scheme>();
        foreach (var prop in map.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object) continue;
            byte[]? arcKey = prop.Value.TryGetProperty("ArcKey", out var ak) ? Wave6Schemes.DecodeBase64(ak) : null;
            byte[]? scrKey = prop.Value.TryGetProperty("ScriptKey", out var sk) ? Wave6Schemes.DecodeBase64(sk) : null;
            if (arcKey is { Length: > 0 } && scrKey is { Length: > 0 })
                list.Add(new(arcKey, scrKey));
        }
        return [.. list];
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x29 || l.MaxProbeBytes < 0x10 || !Magic(s, "PBZ1"u8)) return false;
        int count = s.ReadInt32LE(4);
        long indexSize = s.ReadUInt32LE(8);
        return count > 0 && count <= l.MaxEntryCount &&
               indexSize >= (long)count * 0x19 && indexSize <= l.MaxIndexBytes &&
               0x10L + indexSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        int indexSize = Size(s.ReadUInt32LE(8), c.Limits.MaxIndexBytes);
        byte[] encIndex = Bytes(s, 0x10, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        long baseOffset = 0x10L + indexSize;

        var candidates = new List<Scheme>();
        string? customArcHex = Key(c, "pbz_arc_key");
        string? customScrHex = Key(c, "pbz_script_key");
        if (!string.IsNullOrWhiteSpace(customArcHex))
        {
            byte[] ak = Convert.FromHexString(customArcHex.Trim());
            byte[] sk = !string.IsNullOrWhiteSpace(customScrHex) ? Convert.FromHexString(customScrHex.Trim()) : [];
            if (ak.Length > 0) candidates.Add(new(ak, sk));
        }
        candidates.AddRange(Schemes.Value);
        if (candidates.Count == 0)
            throw Protected(true, "pbz_arc_key", "pbz_script_key");

        foreach (var scheme in candidates)
        {
            byte[] index = (byte[])encIndex.Clone();
            Decrypt(index, scheme.ArcKey);
            if (TryParseIndex(index, count, baseOffset, s.Length, out var entries))
            {
                var list = new List<Item>(entries.Count);
                foreach (var e in entries)
                {
                    string entryName = e.Name;
                    long capOff = e.Offset, capSize = e.Size;
                    bool isScript = entryName.EndsWith(".scr", StringComparison.OrdinalIgnoreCase);
                    byte[] arcKey = scheme.ArcKey, scrKey = scheme.ScriptKey;
                    list.Add(new(entryName, capOff, capSize, null, ctx =>
                    {
                        byte[] data = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                        Decrypt(data, arcKey);
                        if (isScript && data.Length > 20 && data.AsSpan(0, 4).SequenceEqual("PSRA"u8))
                        {
                            Require(scrKey.Length > 0, "Missing PBZ script key.");
                            data = DecryptScript(data, scrKey, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                        }
                        return data;
                    }));
                }
                return list;
            }
        }
        throw Protected(false, "pbz_arc_key", "pbz_script_key");
    }

    private static bool TryParseIndex(byte[] index, int count, long baseOffset, long fileLength,
        out List<(string Name, long Offset, long Size)> entries)
    {
        entries = new List<(string, long, long)>(count);
        int p = 0;
        for (int i = 0; i < count; i++)
        {
            if (p + 0x18 > index.Length) return false;
            int entrySize = I32(index, p);
            if (entrySize <= 0x18 || p + entrySize > index.Length) return false;
            string entryName = Wave6Batch1Helper.DecodeSjisOrLenient(index.AsSpan(p + 0x18, entrySize - 0x18));
            if (!Wave6Batch1Helper.IsCleanName(entryName)) return false;
            long size = U32(index, p + 4);
            long off = checked(baseOffset + U32(index, p + 8));
            if (off < 0 || size < 0 || off + size > fileLength) return false;
            entries.Add((entryName, off, size));
            p += entrySize;
        }
        return p == index.Length && entries.Count > 0;
    }

    private static void Decrypt(byte[] data, byte[] key)
    {
        if (key.Length == 0) return;
        for (int i = 0; i < data.Length; i++)
            data[i] = unchecked((byte)((data[i] ^ key[i % key.Length]) + 0x80));
    }

    private static byte[] DecryptScript(byte[] data, byte[] key, long maxBytes, CancellationToken ct)
    {
        for (int i = 4; i < 0x14; i++)
            data[i] = unchecked((byte)((data[i] ^ 0xF5) - 0x10));
        uint m = 0x817543u;
        for (int p = 0x14; p + 4 <= data.Length; p += 4)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(p, 4), U32(data, p) ^ m);
            m = unchecked(m + 0x1352467u);
        }
        uint checksum = U32(data, 4);
        for (int i = 0x14; i < data.Length; i++)
            checksum = unchecked(checksum - data[i]);
        Require(checksum == 0, "PBZ script checksum mismatch.");
        for (int i = 0x14; i < data.Length; i++)
            data[i] = Wave2.RotR8(data[i], 3);
        for (int p = 0x14; p + 1 < data.Length; p += 2)
            (data[p], data[p + 1]) = (data[p + 1], data[p]);
        for (int i = 0x14, k = 0; i < data.Length; i++)
        {
            data[i] = unchecked((byte)((data[i] ^ key[k++]) + 0x35));
            if (k >= key.Length) k = 0;
        }
        int unpackedSize = Size(I32(data, 0x10), maxBytes);
        byte[] output = new byte[unpackedSize];
        int src = checked(0x14 + I32(data, 8));
        Require(src >= 0x14 && src <= data.Length, "Invalid PBZ script stream offset.");
        int dst = 0, bitMask = 0x80, bits = 0x14;
        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (bitMask == 0)
            {
                bitMask = 0x80;
                bits++;
                Require(bits < data.Length, "Truncated PBZ script bitmap.");
            }
            if ((bitMask & data[bits]) != 0)
            {
                Require(src + 2 <= data.Length, "Truncated PBZ script match.");
                int u = U16(data, src);
                src += 2;
                int offset = (u >> 5) + 1;
                int count = (u & 0x1F) + 3;
                if (dst + count > output.Length) count = output.Length - dst;
                Wave6Batch1Helper.CopyOverlapped(output, dst - offset, dst, count);
                dst += count;
            }
            else
            {
                Require(src < data.Length, "Truncated PBZ script literal.");
                output[dst++] = data[src++];
            }
            bitMask >>= 1;
        }
        for (int i = 0; i < output.Length; i++) output[i] ^= 0x7E;
        return output;
    }
}

// 18. CRI MiddleWare SPC/BIP XTX container (STRUCTURAL)
public sealed class CriSpcArchiveFormat()
    : ClassicArchive("archive.cri.spc", "CRI SPC Texture Pack", "CRIWARE", ".spc", ".bip")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 16 || l.MaxProbeBytes < 8) return false;
        long unpackedSize = s.ReadUInt32LE(0);
        if (unpackedSize <= 0x20 || unpackedSize > Math.Min(0x5000000L, l.MaxMemoryCacheBytes)) return false;
        // Require valid LZSS-packed XTX index tree (rejects arbitrary .spc/.bip files).
        try
        {
            int packedRead = (int)Math.Min(s.Length - 4, Math.Min(l.MaxMemoryCacheBytes, 1024 * 1024));
            byte[] packed = s.ReadBytesAt(4, packedRead);
            byte[] unpacked = Wave6Batch1Helper.UnpackLzssPrefix(packed, (int)unpackedSize);
            if (unpacked.Length < 0x30) return false;
            var entries = new List<Item>();
            var visited = new HashSet<long>();
            BuildXtxIndex(unpacked, 0, "", "probe", l.MaxEntryCount, entries, visited, 0, out _, default);
            return entries.Count > 0;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure) { return false; }
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int unpackedSize = Size(s.ReadUInt32LE(0), Math.Min(0x5000000L, c.Limits.MaxMemoryCacheBytes));
        byte[] packed = Bytes(s, 4, s.Length - 4, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] unpacked = Wave6Batch1Helper.UnpackLzssFlexible(packed, unpackedSize, 0, 0xFEE, c.CancellationToken);
        string baseName = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrEmpty(baseName)) baseName = "tex";
        var rawEntries = new List<Item>();
        var visited = new HashSet<long>();
        BuildXtxIndex(unpacked, 0, "", baseName, c.Limits.MaxEntryCount, rawEntries, visited, 0, out _, c.CancellationToken);
        Require(rawEntries.Count > 0, "Empty CRI SPC XTX index.");
        var result = new List<Item>(rawEntries.Count);
        foreach (var e in rawEntries)
        {
            int off = (int)e.Offset, size = (int)e.Size;
            result.Add(new(e.Path, 0, 0, size, _ =>
            {
                byte[] slice = new byte[size];
                Buffer.BlockCopy(unpacked, off, slice, 0, size);
                return slice;
            }));
        }
        return result;
    }

    private static void BuildXtxIndex(byte[] data, long baseOffset, string dirName, string baseName, int maxEntries,
        List<Item> dir, HashSet<long> visited, int depth, out int subDirCounter, CancellationToken ct)
    {
        subDirCounter = 0;
        Require(depth <= 16 && visited.Add(baseOffset), "Cyclic or overly deep SPC index.");
        Bounds(baseOffset, 16, data.Length);
        uint firstOffset = U32(data, (int)baseOffset);
        Require(firstOffset >= 16 && (firstOffset & 0xF) == 0 && baseOffset + firstOffset <= data.Length,
            "Invalid SPC index offset.");
        int count = (int)(firstOffset / 16u);
        var children = new List<(long Offset, long Size)>(count);
        for (int i = 0; i < count; i++)
        {
            int p = (int)(baseOffset + i * 16L);
            uint relOff = U32(data, p);
            uint size = U32(data, p + 4);
            Require(relOff >= firstOffset && size >= 0x20, "Invalid SPC entry range.");
            long absOff = checked(baseOffset + relOff);
            Bounds(absOff, size, data.Length);
            children.Add((absOff, size));
        }
        int localSub = 0;
        foreach (var (off, size) in children)
        {
            ct.ThrowIfCancellationRequested();
            if (U32(data, (int)off) == 0x00787478u) // "xtx\0"
            {
                Size(dir.Count + 1L, maxEntries);
                string fileName = $"{baseName}#{dir.Count:D4}.xtx";
                string fullPath = string.IsNullOrEmpty(dirName) ? fileName : $"{dirName}/{fileName}";
                dir.Add(new(fullPath, off, size));
            }
            else
            {
                string subName = localSub++.ToString("D4", CultureInfo.InvariantCulture);
                string nextDir = string.IsNullOrEmpty(dirName) ? subName : $"{dirName}/{subName}";
                BuildXtxIndex(data, off, nextDir, baseName, maxEntries, dir, visited, depth + 1, out _, ct);
            }
        }
        subDirCounter = localSub;
    }
}

// 19. Standard AIFF / AIFC audio (MAGIC, decodes PCM/float to 16-bit PCM WAV)
public sealed class AiffAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.standard.aiff";
    public string DisplayName => "AIFF Audio";
    public string EngineFamily => "Standard";
    public IReadOnlyList<string> KnownExtensions => [".aif", ".aiff"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length < 12 || limits.MaxProbeBytes < 12) return FormatProbeResult.NoMatch(FormatId);
            byte[] head = source.ReadBytesAt(0, 12);
            if (!head.AsSpan(0, 4).SequenceEqual("FORM"u8)) return FormatProbeResult.NoMatch(FormatId);
            var form = head.AsSpan(8, 4);
            if (!form.SequenceEqual("AIFF"u8) && !form.SequenceEqual("AIFC"u8)) return FormatProbeResult.NoMatch(FormatId);
            uint formSize = BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(4, 4));
            if (formSize < 4) return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.95, ["AIFF audio container"]);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return FormatProbeResult.NoMatch(FormatId);
        }
    }

    public ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            int len = Size(source.Length, context.Limits.MaxMemoryCacheBytes);
            Require(len >= 12, "Truncated AIFF header.");
            byte[] data = Bytes(source, 0, len, context.Limits.MaxMemoryCacheBytes, context.CancellationToken);
            Require(data.AsSpan(0, 4).SequenceEqual("FORM"u8), "Invalid AIFF FORM header.");
            bool isAifc = data.AsSpan(8, 4).SequenceEqual("AIFC"u8);
            Require(isAifc || data.AsSpan(8, 4).SequenceEqual("AIFF"u8), "Invalid AIFF form type.");

            int channels = 0, sampleSize = 0;
            uint sampleRate = 0, numFrames = 0;
            uint compType = 0x4E4F4E45u; // 'NONE'
            int ssndOffset = -1, ssndLength = 0;
            bool hasComm = false;

            int pos = 12;
            while (pos + 8 <= data.Length)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                uint chunkId = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4));
                uint chunkSize = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos + 4, 4));
                pos += 8;
                Require(pos + (long)chunkSize <= data.Length, "Truncated AIFF chunk.");
                if (chunkId == 0x434F4D4Du) // 'COMM'
                {
                    Require(chunkSize >= 18, "Truncated AIFF COMM chunk.");
                    channels = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos, 2));
                    numFrames = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos + 2, 4));
                    sampleSize = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos + 6, 2));
                    double rate = DecodeIeee80(data.AsSpan(pos + 8, 10));
                    Require(channels is >= 1 and <= 8, "Invalid AIFF channel count.");
                    Require(sampleSize is 8 or 16 or 24 or 32, "Unsupported AIFF bit depth.");
                    Require(rate is >= 1.0 and <= 384000.0, "Invalid AIFF sample rate.");
                    sampleRate = (uint)Math.Round(rate);
                    if (isAifc && chunkSize >= 22)
                        compType = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos + 18, 4));
                    hasComm = true;
                }
                else if (chunkId == 0x53534E44u) // 'SSND'
                {
                    Require(chunkSize >= 8, "Truncated AIFF SSND chunk.");
                    uint dataOff = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4));
                    long relStart = 8L + dataOff;
                    Require(relStart <= chunkSize, "Invalid AIFF SSND offset.");
                    ssndOffset = checked(pos + (int)relStart);
                    ssndLength = (int)(chunkSize - relStart);
                }
                pos = checked(pos + (int)chunkSize + (int)(chunkSize & 1));
            }

            Require(hasComm && ssndOffset >= 0, "AIFF missing COMM or SSND chunk.");
            bool littleEndianPcm = compType == 0x736F7774u; // 'sowt'
            bool float32 = compType is 0x666C3332u or 0x464C3332u; // 'fl32'/'FL32'
            if (compType != 0x4E4F4E45u && !littleEndianPcm && !float32)
                throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported AIFC codec 0x{compType:X8}.");
            if (float32) Require(sampleSize == 32, "Invalid AIFF float32 bit depth.");

            int bytesPerSample = sampleSize / 8;
            long totalSamples = Math.Min((long)ssndLength / bytesPerSample, checked((long)numFrames * channels));
            if (numFrames == 0) totalSamples = ssndLength / bytesPerSample;
            Require(totalSamples > 0, "AIFF contains no audio samples.");
            int pcmBytes = Size(checked(totalSamples * 2), context.Limits.MaxMemoryCacheBytes);
            byte[] pcm16 = new byte[pcmBytes];
            int src = ssndOffset;
            for (long i = 0; i < totalSamples; i++, src += bytesPerSample)
            {
                if ((i & 0xFFFF) == 0) context.CancellationToken.ThrowIfCancellationRequested();
                short sample;
                if (float32)
                {
                    float f = BinaryPrimitives.ReadSingleBigEndian(data.AsSpan(src, 4));
                    sample = (short)Math.Clamp(Math.Round(f * 32767.0f), short.MinValue, short.MaxValue);
                }
                else if (bytesPerSample == 1)
                {
                    sample = (short)((sbyte)data[src] << 8);
                }
                else if (bytesPerSample == 2)
                {
                    sample = littleEndianPcm
                        ? BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(src, 2))
                        : BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(src, 2));
                }
                else if (bytesPerSample == 3)
                {
                    sample = littleEndianPcm
                        ? BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(src + 1, 2))
                        : BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(src, 2));
                }
                else
                {
                    int v = littleEndianPcm
                        ? BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(src, 4))
                        : BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(src, 4));
                    sample = (short)(v >> 16);
                }
                BinaryPrimitives.WriteInt16LittleEndian(pcm16.AsSpan((int)(i * 2), 2), sample);
            }

            byte[] wav = ClassicWavHelper.CreatePcmWav(pcm16, sampleRate, channels, 16, context.Limits.MaxMemoryCacheBytes);
            return ValueTask.FromResult(Result<DecodedAudio>.Ok(
                new DecodedAudio(wav, "wav", (int)sampleRate, channels, 16, ".wav")));
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<DecodedAudio>(ex, virtualName));
        }
    }

    private static double DecodeIeee80(ReadOnlySpan<byte> b)
    {
        int exp = ((b[0] & 0x7F) << 8) | b[1];
        ulong mant = BinaryPrimitives.ReadUInt64BigEndian(b.Slice(2, 8));
        if (exp == 0 && mant == 0) return 0;
        if (exp == 0x7FFF) return 0;
        exp -= 16383;
        double value = mant * Math.Pow(2.0, exp - 63);
        return (b[0] & 0x80) != 0 ? -value : value;
    }
}

// 20. Creative Voice VOC audio (MAGIC, decodes U8/S16/mu-law to 16-bit PCM WAV)
public sealed class VocAudioDecoder : IAudioDecoder
{
    private static ReadOnlySpan<byte> VocMagic => "Creative Voice File\x1A"u8;

    public string FormatId => "audio.creative.voc";
    public string DisplayName => "Creative Voice VOC";
    public string EngineFamily => "Creative";
    public IReadOnlyList<string> KnownExtensions => [".voc"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length < 0x1A || limits.MaxProbeBytes < 0x1A) return FormatProbeResult.NoMatch(FormatId);
            byte[] header = source.ReadBytesAt(0, 0x1A);
            if (!header.AsSpan(0, 20).SequenceEqual(VocMagic)) return FormatProbeResult.NoMatch(FormatId);
            int headerSize = U16(header, 0x14);
            if (headerSize < 0x1A || headerSize >= source.Length) return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.95, ["Creative Voice File header"]);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return FormatProbeResult.NoMatch(FormatId);
        }
    }

    public ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(source.Length >= 0x1A, "Truncated VOC header.");
            byte[] header = Bytes(source, 0, 0x1A, 0x1A, context.CancellationToken);
            Require(header.AsSpan(0, 20).SequenceEqual(VocMagic), "Invalid VOC signature.");
            int headerSize = U16(header, 0x14);
            Require(headerSize >= 0x1A && headerSize < source.Length, "Invalid VOC data offset.");

            uint sampleRate = 0;
            int channels = 0, bitsPerSample = 0, codec = -1;
            bool formatRead = false;
            using var rawPcm = new MemoryStream();
            long pos = headerSize;
            long maxBytes = context.Limits.MaxMemoryCacheBytes;

            while (pos < source.Length)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                int blockType = source.ReadUInt8(pos++);
                if (blockType == 0) break;
                Bounds(pos, 3, source.Length);
                byte[] szBuf = source.ReadBytesAt(pos, 3);
                pos += 3;
                int blockSize = szBuf[0] | (szBuf[1] << 8) | (szBuf[2] << 16);
                Bounds(pos, blockSize, source.Length);

                switch (blockType)
                {
                    case 1:
                        Require(blockSize >= 2, "Truncated VOC type 1 block.");
                        uint freq1 = source.ReadUInt8(pos);
                        codec = source.ReadUInt8(pos + 1);
                        Require(freq1 < 256, "Invalid VOC frequency divisor.");
                        channels = 1;
                        sampleRate = 1000000u / (256u - freq1);
                        bitsPerSample = 8;
                        formatRead = true;
                        AppendBytes(source, pos + 2, blockSize - 2, rawPcm, maxBytes, context.CancellationToken);
                        break;
                    case 2:
                        AppendBytes(source, pos, blockSize, rawPcm, maxBytes, context.CancellationToken);
                        break;
                    case 8:
                        Require(blockSize >= 4, "Truncated VOC type 8 block.");
                        uint freq8 = source.ReadUInt16LE(pos);
                        codec = source.ReadUInt8(pos + 2);
                        channels = source.ReadUInt8(pos + 3) + 1;
                        Require(freq8 < 65536 && channels > 0, "Invalid VOC type 8 format.");
                        sampleRate = 256000000u / ((uint)channels * (65536u - freq8));
                        bitsPerSample = 8;
                        formatRead = true;
                        break;
                    case 9:
                        Require(blockSize >= 12, "Truncated VOC type 9 block.");
                        sampleRate = source.ReadUInt32LE(pos);
                        bitsPerSample = source.ReadUInt8(pos + 4);
                        channels = source.ReadUInt8(pos + 5) + 1;
                        codec = source.ReadUInt16LE(pos + 6);
                        formatRead = true;
                        AppendBytes(source, pos + 12, blockSize - 12, rawPcm, maxBytes, context.CancellationToken);
                        break;
                }
                if (codec is not (-1 or 0 or 4 or 7))
                    throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported VOC codec {codec}.");
                if (codec == 4) bitsPerSample = 16;
                pos += blockSize;
            }

            Require(formatRead && channels > 0 && sampleRate > 0 && rawPcm.Length > 0, "VOC contains no audio data.");
            byte[] raw = rawPcm.ToArray();
            byte[] pcm16;
            if (codec == 4 || bitsPerSample == 16)
            {
                Require((raw.Length & 1) == 0, "Truncated 16-bit VOC PCM.");
                pcm16 = raw;
            }
            else if (codec == 7)
            {
                int outLen = Size(checked((long)raw.Length * 2), maxBytes);
                pcm16 = new byte[outLen];
                for (int i = 0; i < raw.Length; i++)
                    BinaryPrimitives.WriteInt16LittleEndian(pcm16.AsSpan(i * 2, 2), DecodeMuLaw(raw[i]));
            }
            else
            {
                int outLen = Size(checked((long)raw.Length * 2), maxBytes);
                pcm16 = new byte[outLen];
                for (int i = 0; i < raw.Length; i++)
                    BinaryPrimitives.WriteInt16LittleEndian(pcm16.AsSpan(i * 2, 2), (short)((raw[i] - 128) << 8));
            }

            byte[] wav = ClassicWavHelper.CreatePcmWav(pcm16, sampleRate, channels, 16, maxBytes);
            return ValueTask.FromResult(Result<DecodedAudio>.Ok(
                new DecodedAudio(wav, "wav", (int)sampleRate, channels, 16, ".wav")));
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<DecodedAudio>(ex, virtualName));
        }
    }

    private static void AppendBytes(IBinarySource s, long offset, int size, MemoryStream dst, long maxBytes, CancellationToken ct)
    {
        if (size <= 0) return;
        Require(dst.Length + size <= maxBytes, "VOC audio exceeds memory limit.");
        dst.Write(Bytes(s, offset, size, maxBytes, ct));
    }

    private static short DecodeMuLaw(byte value)
    {
        byte u = (byte)~value;
        int sign = u & 0x80;
        int exponent = (u >> 4) & 0x07;
        int mantissa = u & 0x0F;
        int sample = ((mantissa << 3) + 0x84) << exponent;
        sample -= 0x84;
        return (short)(sign != 0 ? -sample : sample);
    }
}

// 21. EGN LZSS-compressed BMP (STRUCTURAL - bitwise-inverted header)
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

// 22. Khronos KTX1 texture (MAGIC, supports BC1/BC2/BC3 + uncompressed 8-bit formats)
public sealed class KtxImageDecoder()
    : ClassicImage("image.khronos.ktx", "Khronos KTX1 Texture", "Khronos", ".ktx")
{
    private static ReadOnlySpan<byte> Ktx1Magic =>
        [0xAB, 0x4B, 0x54, 0x58, 0x20, 0x31, 0x31, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 68 || l.MaxProbeBytes < 64 || !Magic(s, Ktx1Magic)) return false;
        if (!TryParseHeader(s, l, out var h)) return false;
        return IsSupportedFormat(h.GlType, h.GlFormat, h.GlInternalFormat, out _, out _);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(s.Length >= 68 && Magic(s, Ktx1Magic), "Invalid KTX1 signature.");
        Require(TryParseHeader(s, c.Limits, out var h), "Invalid KTX1 header.");
        if (!IsSupportedFormat(h.GlType, h.GlFormat, h.GlInternalFormat, out uint dxtFourCc, out int bpp))
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant,
                $"Unsupported KTX1 format (glType=0x{h.GlType:X}, glInternal=0x{h.GlInternalFormat:X}).");

        long mipOffset = checked(64L + h.BytesOfKeyValueData);
        Bounds(mipOffset, 4, s.Length);
        uint imageSize = ReadU32(s, mipOffset, h.BigEndian);
        long dataOffset = mipOffset + 4;
        Bounds(dataOffset, imageSize, s.Length);
        int width = (int)h.Width, height = (int)h.Height;
        int rgbaLen = Pixels(width, height, c.Limits);
        byte[] rgba = new byte[rgbaLen];
        byte[] tex = Bytes(s, dataOffset, imageSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);

        if (dxtFourCc != 0)
        {
            DdsImageDecoder.DecodeDxtBlocksInternal(tex, 0, width, height, dxtFourCc, rgba, c.CancellationToken);
        }
        else
        {
            int stride = (checked(width * bpp) + 3) & ~3;
            Require((long)stride * height <= tex.Length, "KTX1 pixel data is truncated.");
            bool swapRb = h.GlFormat is 0x80E0 or 0x80E1;
            for (int y = 0; y < height; y++)
            {
                if ((y & 0x3F) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                int srcRow = y * stride;
                int dstRow = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    int sp = srcRow + x * bpp;
                    int dp = dstRow + x * 4;
                    switch (bpp)
                    {
                        case 1:
                            rgba[dp] = rgba[dp + 1] = rgba[dp + 2] = tex[sp];
                            rgba[dp + 3] = 255;
                            break;
                        case 2:
                            if (h.GlFormat == 0x190A)
                            {
                                rgba[dp] = rgba[dp + 1] = rgba[dp + 2] = tex[sp];
                                rgba[dp + 3] = tex[sp + 1];
                            }
                            else
                            {
                                rgba[dp] = tex[sp];
                                rgba[dp + 1] = tex[sp + 1];
                                rgba[dp + 2] = 0;
                                rgba[dp + 3] = 255;
                            }
                            break;
                        case 3:
                            rgba[dp] = swapRb ? tex[sp + 2] : tex[sp];
                            rgba[dp + 1] = tex[sp + 1];
                            rgba[dp + 2] = swapRb ? tex[sp] : tex[sp + 2];
                            rgba[dp + 3] = 255;
                            break;
                        case 4:
                            rgba[dp] = swapRb ? tex[sp + 2] : tex[sp];
                            rgba[dp + 1] = tex[sp + 1];
                            rgba[dp + 2] = swapRb ? tex[sp] : tex[sp + 2];
                            rgba[dp + 3] = tex[sp + 3];
                            break;
                    }
                }
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
    }

    private readonly record struct KtxHeader(bool BigEndian, uint GlType, uint GlFormat, uint GlInternalFormat,
        uint Width, uint Height, uint BytesOfKeyValueData);

    private static bool TryParseHeader(IBinarySource s, ResourceLimits l, out KtxHeader h)
    {
        h = default;
        byte[] hdr = s.ReadBytesAt(0, 64);
        uint endian = U32(hdr, 12);
        bool be;
        if (endian == 0x04030201u) be = false;
        else if (endian == 0x01020304u) be = true;
        else return false;
        uint ReadField(int off) => be
            ? BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(off, 4))
            : U32(hdr, off);
        uint glType = ReadField(16);
        uint glFormat = ReadField(24);
        uint glInternal = ReadField(28);
        uint width = ReadField(36);
        uint height = ReadField(40);
        uint kvBytes = ReadField(60);
        if (width == 0 || height == 0 || width > l.MaxImageDimension || height > l.MaxImageDimension) return false;
        if ((ulong)width * height * 4UL > (ulong)l.MaxDecodedImageBytes) return false;
        if (64L + kvBytes + 4L > s.Length) return false;
        h = new(be, glType, glFormat, glInternal, width, height, kvBytes);
        return true;
    }

    private static uint ReadU32(IBinarySource s, long offset, bool bigEndian)
    {
        byte[] buf = s.ReadBytesAt(offset, 4);
        return bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(buf) : U32(buf, 0);
    }

    private static bool IsSupportedFormat(uint glType, uint glFormat, uint glInternal, out uint dxtFourCc, out int bpp)
    {
        dxtFourCc = 0;
        bpp = 0;
        if (glType == 0)
        {
            dxtFourCc = glInternal switch
            {
                0x83F0 or 0x83F1 or 0x8C4C or 0x8C4D => 0x31545844u, // DXT1 / BC1
                0x83F2 or 0x8C4E => 0x33545844u,                     // DXT3 / BC2
                0x83F3 or 0x8C4F => 0x35545844u,                     // DXT5 / BC3
                _ => 0u
            };
            return dxtFourCc != 0;
        }
        if (glType != 0x1401) return false; // GL_UNSIGNED_BYTE
        bpp = glFormat switch
        {
            0x1903 or 0x1909 => 1,
            0x8227 or 0x190A => 2,
            0x1907 or 0x80E0 => 3,
            0x1908 or 0x80E1 => 4,
            _ => 0
        };
        return bpp > 0;
    }
}

// 23. SZDD LZ-compressed bitmap (MAGIC)
public sealed class SzddBitmapImageDecoder()
    : ClassicImage("image.lz.szdd", "SZDD Compressed BMP", "Generic", ".bm_", ".gpp", ".meh", ".gr_")
{
    private static ReadOnlySpan<byte> SzddMagic => [0x53, 0x5A, 0x44, 0x44, 0x88, 0xF0, 0x27, 0x33];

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

// 24. LZSS-compressed BMP (MAGIC)
public sealed class LzsBitmapImageDecoder()
    : ClassicImage("image.misc.lzs", "LZS Compressed BMP", "Generic", ".lzs")
{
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

// 25. Obfuscated BMP (MB/MC/MK/CL/XX prefix) (STRUCTURAL)
public sealed class MbObfuscatedBitmapImageDecoder()
    : ClassicImage("image.misc.mb", "Obfuscated Bitmap (MB)", "Generic", ".bmp", ".gra", ".xxx")
{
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

// 26. Sprite PIC modified BMP (MAGIC)
public sealed class SpritePicImageDecoder()
    : ClassicImage("image.sprite.pic", "Sprite PIC Bitmap", "Sprite", ".pic")
{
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

// 27. PNX single-byte XORed PNG (STRUCTURAL - rejects unencrypted PNG key == 0)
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

// 28. PSM obfuscated PNG (MAGIC: 0xED 'PNG')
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

// 29. PTI custom BMP (STRUCTURAL - shifted DIB header with 2 zero bytes at 0x0E)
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

// 30. Bishop GSA image (MAGIC, optional .GSA base companion blending for part overlays)
public sealed class BishopGsaImageDecoder()
    : ClassicImage("image.bishop.gsa", "Bishop GSA", "Bishop",
        ".gsa", ".g01", ".g02", ".g03", ".g04", ".g05", ".g06", ".g07", ".g08", ".g09", ".g10", ".g11", ".g12",
        ".gs1", ".gs2", ".gs3", ".gs4", ".gs5", ".gs6", ".gs7", ".gs8", ".gs9")
{
    private static readonly Regex PartFileNameRe = new(@"\.G[01S]\d$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0xD8 || l.MaxProbeBytes < 0xD4 || s.ReadUInt32LE(0) != 0x4D428E8Cu) return false;
        int type = s.ReadInt32LE(0xC0);
        int w = s.ReadInt32LE(0xC4);
        int h = s.ReadInt32LE(0xC8);
        if ((type & 0x7F) is not (3 or 4)) return false;
        return w > 0 && h > 0 && w <= l.MaxImageDimension && h <= l.MaxImageDimension &&
               (long)w * h * 4 <= l.MaxDecodedImageBytes;
    }

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] data = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var overlay = DecodeSingle(data, c.Limits, c.CancellationToken);

        if (PartFileNameRe.IsMatch(name) && c.CompanionResolver is not null)
        {
            string baseName = Path.ChangeExtension(name, ".gsa");
            var opened = await c.CompanionResolver.TryOpenCompanionAsync(baseName, c).ConfigureAwait(false);
            if (opened.IsSuccess)
            {
                using var baseSrc = opened.Value;
                if (Matches(baseName, baseSrc, c.Limits))
                {
                    try
                    {
                        byte[] baseData = Bytes(baseSrc, 0, baseSrc.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                        var baseImg = DecodeSingle(baseData, c.Limits, c.CancellationToken);
                        BlendOnto(baseImg, overlay);
                        return new DecodedImageSet([baseImg]);
                    }
                    catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
                    {
                        // Return overlay standalone if companion blend fails.
                    }
                }
            }
        }
        return new DecodedImageSet([overlay]);
    }

    private static DecodedImage DecodeSingle(byte[] file, ResourceLimits limits, CancellationToken ct)
    {
        Require(file.Length >= 0xD8 && U32(file, 0) == 0x4D428E8Cu, "Invalid GSA header.");
        int type = I32(file, 0xC0);
        int width = Size(I32(file, 0xC4), limits.MaxImageDimension);
        int height = Size(I32(file, 0xC8), limits.MaxImageDimension);
        int offX = I32(file, 0xCC);
        int offY = I32(file, 0xD0);
        int rgbaLen = Pixels(width, height, limits);

        bool isV3 = type is 3 or 0x83;
        int bpp = isV3 ? 3 : 4;
        int stride = isV3 ? ((width * 3 + 3) & ~3) : (width * 4);
        int reservedLines = (height + 1) & ~1;
        byte[] output = new byte[Size(checked((long)stride * reservedLines), limits.MaxDecodedImageBytes)];
        var reader = new LsbBitReader(file, 0xD8);

        if (!isV3) ReadPlane(ref reader, output, 3, width, height, stride, bpp, ct);
        for (int plane = 0; plane < 3; plane++)
            ReadPlane(ref reader, output, plane, width, height, stride, bpp, ct);

        if ((type & 0x80) != 0)
        {
            for (int y = 0; y < height; y++)
            {
                int dst = y * stride;
                for (int x = 0; x < width; x++, dst += bpp)
                {
                    output[dst] <<= 3;
                    output[dst + 1] <<= 2;
                    output[dst + 2] <<= 2;
                }
            }
        }

        // Convert bottom-up BGR/BGRA to top-down straight-alpha RGBA8888.
        byte[] rgba = new byte[rgbaLen];
        for (int y = 0; y < height; y++)
        {
            int srcRow = (height - 1 - y) * stride;
            int dstRow = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int sp = srcRow + x * bpp;
                int dp = dstRow + x * 4;
                rgba[dp] = output[sp + 2];
                rgba[dp + 1] = output[sp + 1];
                rgba[dp + 2] = output[sp];
                rgba[dp + 3] = isV3 ? (byte)255 : output[sp + 3];
            }
        }
        return new DecodedImage(width, height, rgba) { OffsetX = offX, OffsetY = offY };
    }

    private static void BlendOnto(DecodedImage baseImg, DecodedImage ovl)
    {
        int ox = ovl.OffsetX, oy = ovl.OffsetY;
        int ow = ovl.Width, oh = ovl.Height;
        int sx0 = 0, sy0 = 0;
        if (ox < 0) { sx0 = -ox; ow += ox; ox = 0; }
        if (oy < 0) { sy0 = -oy; oh += oy; oy = 0; }
        if (ox + ow > baseImg.Width) ow = baseImg.Width - ox;
        if (oy + oh > baseImg.Height) oh = baseImg.Height - oy;
        if (ow <= 0 || oh <= 0) return;

        for (int y = 0; y < oh; y++)
        {
            int sp = ((sy0 + y) * ovl.Width + sx0) * 4;
            int dp = ((oy + y) * baseImg.Width + ox) * 4;
            for (int x = 0; x < ow; x++, sp += 4, dp += 4)
            {
                int a = ovl.Pixels[sp + 3];
                if (a == 0) continue;
                if (a == 255)
                {
                    baseImg.Pixels[dp] = ovl.Pixels[sp];
                    baseImg.Pixels[dp + 1] = ovl.Pixels[sp + 1];
                    baseImg.Pixels[dp + 2] = ovl.Pixels[sp + 2];
                }
                else
                {
                    int inv = 255 - a;
                    baseImg.Pixels[dp] = (byte)((ovl.Pixels[sp] * a + baseImg.Pixels[dp] * inv) / 255);
                    baseImg.Pixels[dp + 1] = (byte)((ovl.Pixels[sp + 1] * a + baseImg.Pixels[dp + 1] * inv) / 255);
                    baseImg.Pixels[dp + 2] = (byte)((ovl.Pixels[sp + 2] * a + baseImg.Pixels[dp + 2] * inv) / 255);
                }
            }
        }
    }

    private static byte SafeGet(byte[] buf, int idx) => idx >= 0 && idx < buf.Length ? buf[idx] : (byte)0;

    private static void SafeSet(byte[] buf, int idx, byte value)
    {
        if (idx >= 0 && idx < buf.Length) buf[idx] = value;
    }

    private static void ReadPlane(ref LsbBitReader r, byte[] buf, int dstRow, int w, int h, int stride, int bpp,
        CancellationToken ct)
    {
        for (int y = 0; y < h; y += 2)
        {
            if ((y & 0x3E) == 0) ct.ThrowIfCancellationRequested();
            int dst = dstRow;
            dstRow += 2 * stride;
            for (int x = 0; x < w; x += 2)
            {
                int op = r.ReadBits(3);
                Require(op >= 0, "Truncated GSA bitstream.");
                switch (op)
                {
                    case 0:
                        SafeSet(buf, dst, SafeGet(buf, dst - bpp * 2));
                        SafeSet(buf, dst + bpp, SafeGet(buf, dst - bpp));
                        SafeSet(buf, dst + stride, SafeGet(buf, dst + stride - bpp * 2));
                        SafeSet(buf, dst + stride + bpp, SafeGet(buf, dst + stride - bpp));
                        break;
                    case 1: ReadDeltaLeft(ref r, buf, dst, stride, bpp, 1, 0); break;
                    case 2: ReadDeltaLeft(ref r, buf, dst, stride, bpp, 2, 0xFF); break;
                    case 3: ReadDeltaLeft(ref r, buf, dst, stride, bpp, 3, 0xFD); break;
                    case 4: ReadDeltaUp(ref r, buf, dst, stride, bpp, 4, 0xF9); break;
                    case 5: ReadRaw(ref r, buf, dst, stride, bpp, 6); break;
                    case 6: ReadRaw(ref r, buf, dst, stride, bpp, 7); break;
                    case 7: ReadRaw(ref r, buf, dst, stride, bpp, 8); break;
                }
                dst += bpp * 2;
            }
        }
    }

    private static void ReadDeltaLeft(ref LsbBitReader r, byte[] buf, int dst, int stride, int bpp, int count, byte bias)
    {
        int b0 = r.ReadBits(count), b1 = r.ReadBits(count), b2 = r.ReadBits(count), b3 = r.ReadBits(count);
        Require((b0 | b1 | b2 | b3) >= 0, "Truncated GSA delta block.");
        SafeSet(buf, dst, unchecked((byte)(bias + b0 + SafeGet(buf, dst - bpp * 2))));
        SafeSet(buf, dst + bpp, unchecked((byte)(bias + b1 + SafeGet(buf, dst - bpp))));
        SafeSet(buf, dst + stride, unchecked((byte)(bias + b2 + SafeGet(buf, dst + stride - bpp * 2))));
        SafeSet(buf, dst + stride + bpp, unchecked((byte)(bias + b3 + SafeGet(buf, dst + stride - bpp))));
    }

    private static void ReadDeltaUp(ref LsbBitReader r, byte[] buf, int dst, int stride, int bpp, int count, byte bias)
    {
        int b0 = r.ReadBits(count), b1 = r.ReadBits(count), b2 = r.ReadBits(count), b3 = r.ReadBits(count);
        Require((b0 | b1 | b2 | b3) >= 0, "Truncated GSA vertical delta block.");
        int prev = dst - 2 * stride;
        SafeSet(buf, dst, unchecked((byte)(bias + b0 + SafeGet(buf, prev))));
        SafeSet(buf, dst + bpp, unchecked((byte)(bias + b1 + SafeGet(buf, prev + bpp))));
        SafeSet(buf, dst + stride, unchecked((byte)(bias + b2 + SafeGet(buf, dst - stride))));
        SafeSet(buf, dst + stride + bpp, unchecked((byte)(bias + b3 + SafeGet(buf, dst - stride + bpp))));
    }

    private static void ReadRaw(ref LsbBitReader r, byte[] buf, int dst, int stride, int bpp, int count)
    {
        int b0 = r.ReadBits(count), b1 = r.ReadBits(count), b2 = r.ReadBits(count), b3 = r.ReadBits(count);
        Require((b0 | b1 | b2 | b3) >= 0, "Truncated GSA raw block.");
        SafeSet(buf, dst, (byte)b0);
        SafeSet(buf, dst + bpp, (byte)b1);
        SafeSet(buf, dst + stride, (byte)b2);
        SafeSet(buf, dst + stride + bpp, (byte)b3);
    }

    private struct LsbBitReader(byte[] data, int pos)
    {
        private int _pos = pos;
        private int _bits;
        private int _cached;

        internal int ReadBits(int count)
        {
            while (_cached < count)
            {
                if (_pos >= data.Length) return -1;
                _bits |= data[_pos++] << _cached;
                _cached += 8;
            }
            int value = _bits & ((1 << count) - 1);
            _bits >>= count;
            _cached -= count;
            return value;
        }
    }
}

// 31. CRI Middleware GXT texture (MAGIC, supports UBC3 / DXT5 swizzled + linear)
public sealed class CriGxtImageDecoder()
    : ClassicImage("image.cri.gxt", "CRI GXT Texture", "CRIWARE", ".gxt")
{
    private const uint FormatUbc3 = 0x87000000u;
    private const uint TypeLinear = 0x60000000u;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x40 || l.MaxProbeBytes < 0x40) return false;
        if (s.ReadUInt32LE(0) != 0x00545847u || s.ReadInt32LE(4) != 0x10000003) return false;
        uint texFormat = s.ReadUInt32LE(0x34);
        if (texFormat != FormatUbc3) return false;
        int w = s.ReadUInt16LE(0x38), h = s.ReadUInt16LE(0x3A);
        long texOff = s.ReadUInt32LE(0x20), texLen = s.ReadUInt32LE(0x24);
        return w > 0 && h > 0 && w <= l.MaxImageDimension && h <= l.MaxImageDimension &&
               (long)w * h * 4 <= l.MaxDecodedImageBytes &&
               texLen >= 16 && texOff + texLen <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 0, 0x40, 0x40, c.CancellationToken);
        uint texOff = U32(hdr, 0x20);
        int texLen = Size(U32(hdr, 0x24), c.Limits.MaxMemoryCacheBytes);
        uint texType = U32(hdr, 0x30);
        uint texFormat = U32(hdr, 0x34);
        int width = U16(hdr, 0x38);
        int height = U16(hdr, 0x3A);
        if (texFormat != FormatUbc3)
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported GXT format 0x{texFormat:X8}.");
        int rgbaLen = Pixels(width, height, c.Limits);
        byte[] tex = Bytes(s, texOff, texLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        int blocksX = (width + 3) / 4;
        int blocksY = (height + 3) / 4;
        byte[] linearBlocks;
        if (texType == TypeLinear)
        {
            linearBlocks = tex;
        }
        else
        {
            linearBlocks = new byte[checked(blocksX * blocksY * 16)];
            int src = 0;
            for (int by = 0; by < blocksY; by++)
            {
                if ((by & 0x1F) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                for (int bx = 0; bx < blocksX; bx++)
                {
                    Require(src + 16 <= tex.Length, "Truncated GXT swizzled texture.");
                    GetSwizzledCoords(bx, by, blocksX, blocksY, out int px, out int py);
                    if (px < blocksX && py < blocksY)
                        Buffer.BlockCopy(tex, src, linearBlocks, (py * blocksX + px) * 16, 16);
                    src += 16;
                }
            }
        }
        byte[] rgba = new byte[rgbaLen];
        DdsImageDecoder.DecodeDxtBlocksInternal(linearBlocks, 0, width, height, 0x35545844u, rgba, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
    }

    private static void GetSwizzledCoords(int origX, int origY, int width, int height, out int trX, out int trY)
    {
        if (width == 0) width = 16;
        if (height == 0) height = 16;
        int i = origY * width + origX;
        int min = Math.Min(width, height);
        int k = BitOperations.Log2((uint)min);
        if (height < width)
        {
            int j = ((i >> (2 * k)) << (2 * k))
                  | ((Compact1By1(i >> 1) & (min - 1)) << k)
                  | (Compact1By1(i) & (min - 1));
            trX = j / height;
            trY = j % height;
        }
        else
        {
            int j = ((i >> (2 * k)) << (2 * k))
                  | ((Compact1By1(i) & (min - 1)) << k)
                  | (Compact1By1(i >> 1) & (min - 1));
            trX = j % width;
            trY = j / width;
        }
    }

    private static int Compact1By1(int x)
    {
        x &= 0x55555555;
        x = (x ^ (x >> 1)) & 0x33333333;
        x = (x ^ (x >> 2)) & 0x0F0F0F0F;
        x = (x ^ (x >> 4)) & 0x00FF00FF;
        x = (x ^ (x >> 8)) & 0x0000FFFF;
        return x;
    }
}

// 32. CRI / console XTX tiled texture (MAGIC, supports ARGB8888, RGB565, DXT5)
public sealed class CriXtxImageDecoder()
    : ClassicImage("image.cri.xtx", "CRI XTX Texture", "CRIWARE", ".xtx")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x20) return false;
        return TryParseHeader(s, l, out _, out _, out _, out _, out _, out _, out _);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryParseHeader(s, c.Limits, out byte format, out int alignedW, out int alignedH,
            out int width, out int height, out int offX, out int offY), "Invalid XTX header.");
        long dataOff = Magic(s, "xtx\0"u8) ? 0x20L : checked((long)s.ReadUInt32LE(0) + 0x20L);
        int rgbaLen = Pixels(width, height, c.Limits);
        byte[] rgba;

        if (format == 0)
        {
            int total = checked(alignedW * alignedH);
            byte[] tex = Bytes(s, dataOff, checked((long)total * 4), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            rgba = new byte[rgbaLen];
            for (int i = 0, src = 0; i < total; i++, src += 4)
            {
                if ((i & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                int x = GetX(i, alignedW, 4);
                int y = GetY(i, alignedW, 4);
                if (x >= 0 && x < width && y >= 0 && y < height)
                {
                    int dst = (y * width + x) * 4;
                    rgba[dst] = tex[src + 1];
                    rgba[dst + 1] = tex[src + 2];
                    rgba[dst + 2] = tex[src + 3];
                    rgba[dst + 3] = tex[src];
                }
            }
        }
        else if (format == 1)
        {
            int total = checked(alignedW * alignedH);
            byte[] tex = Bytes(s, dataOff, checked((long)total * 2), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            rgba = new byte[rgbaLen];
            for (int i = 0, src = 0; i < total; i++, src += 2)
            {
                if ((i & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                int x = GetX(i, alignedW, 2);
                int y = GetY(i, alignedW, 2);
                if (x >= 0 && x < width && y >= 0 && y < height)
                {
                    int rgb565 = (tex[src] << 8) | tex[src + 1];
                    int r = (rgb565 >> 11) & 0x1F;
                    int g = (rgb565 >> 5) & 0x3F;
                    int b = rgb565 & 0x1F;
                    int dst = (y * width + x) * 4;
                    rgba[dst] = (byte)((r << 3) | (r >> 2));
                    rgba[dst + 1] = (byte)((g << 2) | (g >> 4));
                    rgba[dst + 2] = (byte)((b << 3) | (b >> 2));
                    rgba[dst + 3] = 255;
                }
            }
        }
        else if (format == 2)
        {
            int texW = alignedW >> 2;
            int texH = alignedH >> 2;
            int total = checked(texW * texH);
            int byteLen = checked(total * 16);
            byte[] tex = Bytes(s, dataOff, byteLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            byte[] linear = new byte[byteLen];
            for (int i = 0, src = 0; i < total; i++)
            {
                if ((i & 0x3FFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                int x = GetX(i, texW, 0x10);
                int y = GetY(i, texW, 0x10);
                if (x >= 0 && x < texW && y >= 0 && y < texH)
                {
                    int dst = (y * texW + x) * 16;
                    for (int j = 0; j < 8; j++, src += 2, dst += 2)
                    {
                        linear[dst] = tex[src + 1];
                        linear[dst + 1] = tex[src];
                    }
                }
                else
                {
                    src += 16;
                }
            }
            if (alignedW == width && alignedH == height)
            {
                rgba = new byte[rgbaLen];
                DdsImageDecoder.DecodeDxtBlocksInternal(linear, 0, width, height, 0x35545844u, rgba, c.CancellationToken);
            }
            else
            {
                byte[] fullRgba = new byte[Pixels(alignedW, alignedH, c.Limits)];
                DdsImageDecoder.DecodeDxtBlocksInternal(linear, 0, alignedW, alignedH, 0x35545844u, fullRgba, c.CancellationToken);
                rgba = new byte[rgbaLen];
                for (int y = 0; y < height; y++)
                    Buffer.BlockCopy(fullRgba, y * alignedW * 4, rgba, y * width * 4, width * 4);
            }
        }
        else
        {
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported XTX format {format}.");
        }

        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba) { OffsetX = offX, OffsetY = offY }]));
    }

    private static bool TryParseHeader(IBinarySource s, ResourceLimits l,
        out byte format, out int alignedW, out int alignedH, out int width, out int height, out int offX, out int offY)
    {
        format = 0; alignedW = 0; alignedH = 0; width = 0; height = 0; offX = 0; offY = 0;
        long hdrOff = 0;
        if (!Magic(s, "xtx\0"u8))
        {
            uint prefixLen = s.ReadUInt32LE(0);
            if (prefixLen is < 4 or >= 0x1000 || prefixLen + 0x20L > s.Length) return false;
            hdrOff = prefixLen;
            if (!Magic(s, "xtx\0"u8, hdrOff)) return false;
        }
        byte[] hdr = s.ReadBytesAt(hdrOff, 0x20);
        format = hdr[4];
        if (format > 2) return false;
        alignedW = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(8, 4));
        alignedH = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(12, 4));
        width = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(16, 4));
        height = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(20, 4));
        offX = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(24, 4));
        offY = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(28, 4));
        if (alignedW <= 0 || alignedH <= 0 || width <= 0 || height <= 0 || width > alignedW || height > alignedH)
            return false;
        if (alignedW > l.MaxImageDimension || alignedH > l.MaxImageDimension) return false;
        if ((long)alignedW * alignedH * 4 > l.MaxDecodedImageBytes) return false;
        long needed = format switch
        {
            0 => (long)alignedW * alignedH * 4,
            1 => (long)alignedW * alignedH * 2,
            2 when alignedW >= 4 && alignedH >= 4 && (alignedW & 3) == 0 && (alignedH & 3) == 0 =>
                (long)(alignedW >> 2) * (alignedH >> 2) * 16,
            _ => long.MaxValue
        };
        return hdrOff + 0x20L + needed <= s.Length;
    }

    private static int GetY(int i, int width, byte level)
    {
        int v1 = (level >> 2) + (level >> 1 >> (level >> 2));
        int v2 = i << v1;
        int v3 = (v2 & 0x3F) + ((v2 >> 2) & 0x1C0) + ((v2 >> 3) & 0x1FFFFE00);
        return ((v3 >> 4) & 1)
             + ((((v3 & ((level << 6) - 1) & -0x20)
                  + ((((v2 & 0x3F) + ((v2 >> 2) & 0xC0)) & 0xF) << 1)) >> (v1 + 3)) & -2)
             + ((((v2 >> 10) & 2) + ((v3 >> (v1 + 6)) & 1)
                 + (((v3 >> (v1 + 7)) / ((width + 31) >> 5)) << 2)) << 3);
    }

    private static int GetX(int i, int width, byte level)
    {
        int v1 = (level >> 2) + (level >> 1 >> (level >> 2));
        int v2 = i << v1;
        int v3 = (v2 & 0x3F) + ((v2 >> 2) & 0x1C0) + ((v2 >> 3) & 0x1FFFFE00);
        return ((((level << 3) - 1) & ((v3 >> 1) ^ (v3 ^ (v3 >> 1)) & 0xF)) >> v1)
             + ((((((v2 >> 6) & 0xFF) + ((v3 >> (v1 + 5)) & 0xFE)) & 3)
                 + (((v3 >> (v1 + 7)) % ((width + 31) >> 5)) << 2)) << 3);
    }
}
