// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
using System.Security.Cryptography;

namespace GalForge.Engines.Classic;

// NSystem FJSYS
public sealed class NSystemFjsysArchiveFormat() : ClassicArchive("archive.nsystem.fjsys", "NSystem FJSYS", "NSystem", ".bin", ".dat", ".fjsys")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("FJSYS"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x64 || l.MaxProbeBytes < 0x14 || !Magic(s, "FJSYS"u8)) return false;
        long namesSize = s.ReadUInt32LE(0xC);
        int count = s.ReadInt32LE(0x10);
        return count > 0 && count <= l.MaxEntryCount &&
               namesSize <= l.MaxIndexBytes &&
               0x54L + (long)count * 0x10L + namesSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int namesSize = Size(s.ReadUInt32LE(0xC), c.Limits.MaxIndexBytes);
        int count = Size(s.ReadInt32LE(0x10), c.Limits.MaxEntryCount);
        long tableSize = checked((long)count * 0x10);
        byte[] table = Bytes(s, 0x54, tableSize, c.Limits.MaxIndexBytes);
        byte[] names = Bytes(s, 0x54 + tableSize, namesSize, c.Limits.MaxIndexBytes);
        string? password = Key(c, "fjsys_password");
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x10;
            int nameOff = I32(table, p);
            Require(nameOff >= 0 && nameOff < names.Length, "Invalid FJSYS name offset.");
            string entryName = NameLenient(names.AsSpan(nameOff));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid FJSYS entry name.");
            long size = U32(table, p + 4);
            long off = Wave2.I64(table, p + 8);
            Bounds(off, size, s.Length);
            bool isEncryptedMsd = entryName.EndsWith(".msd", StringComparison.OrdinalIgnoreCase) &&
                                  size >= 16 && !Magic(s, "MSCENARIO FILE  "u8, off);
            if (isEncryptedMsd)
            {
                if (string.IsNullOrEmpty(password))
                {
                    yield return new(entryName, off, size,
                        UnavailableReason: "Encrypted FJSYS .msd script requires caller-supplied fjsys_password.");
                }
                else
                {
                    string capturedPwd = password;
                    long capturedOff = off, capturedSize = size;
                    yield return new(entryName, capturedOff, capturedSize, capturedSize, ctx =>
                    {
                        byte[] data = Bytes(s, capturedOff, capturedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                        DecryptMsd(data, capturedPwd, ctx.CancellationToken);
                        return data;
                    });
                }
            }
            else
            {
                yield return new(entryName, off, size);
            }
        }
    }

    private static void DecryptMsd(byte[] data, string password, CancellationToken ct)
    {
        for (int block = 0, pos = 0; pos < data.Length; block++, pos += 32)
        {
            if ((block & 0xFF) == 0) ct.ThrowIfCancellationRequested();
            byte[] keyBytes = Sjis.GetBytes(password + block.ToString(System.Globalization.CultureInfo.InvariantCulture));
            byte[] hash = MD5.HashData(keyBytes);
            string hex = Convert.ToHexStringLower(hash);
            int take = Math.Min(hex.Length, data.Length - pos);
            for (int k = 0; k < take; k++)
                data[pos + k] ^= (byte)hex[k];
        }
    }
}

// NSystem MGD
public sealed class NSystemMgdImageDecoder() : ClassicImage("image.nsystem.mgd", "NSystem MGD", "NSystem", ".mgd")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("MGD "u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x1C || !Magic(s, "MGD "u8)) return false;
        int w = s.ReadUInt16LE(0xC), h = s.ReadUInt16LE(0xE);
        int mode = s.ReadInt32LE(0x18);
        return mode is >= 0 and <= 2 && w > 0 && h > 0 && w <= l.MaxImageDimension && h <= l.MaxImageDimension;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int headerSize = s.ReadUInt16LE(4);
        int w = Size(s.ReadUInt16LE(0xC), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt16LE(0xE), c.Limits.MaxImageDimension);
        int unpackedSize = Size(s.ReadInt32LE(0x10), c.Limits.MaxDecodedImageBytes);
        int mode = s.ReadInt32LE(0x18);
        Bounds(headerSize, 4, s.Length);
        int dataSize = Size(s.ReadInt32LE(headerSize), c.Limits.MaxMemoryCacheBytes);
        long dataOff = headerSize + 4L;
        Bounds(dataOff, dataSize, s.Length);
        byte[] payload = Bytes(s, dataOff, dataSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);

        if (mode == 2)
        {
            var (pw, ph, pRgba) = SkiaImageRgba.Decode(payload, c.Limits, c.CancellationToken);
            return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(pw, ph, pRgba)]));
        }

        int rgbaLen = Pixels(w, h, c.Limits);
        byte[] bgra;
        bool hasAlpha = false;
        if (mode == 0)
        {
            Require(payload.Length >= rgbaLen, "Truncated MGD raw pixel data.");
            bgra = payload;
            for (int i = 3; i < rgbaLen; i += 4)
            {
                if (bgra[i] != 0) { hasAlpha = true; break; }
            }
        }
        else
        {
            Require(unpackedSize >= rgbaLen, "MGD unpacked size smaller than image.");
            bgra = new byte[unpackedSize];
            int p = 0;
            Require(p + 4 <= payload.Length, "Truncated MGD alpha size.");
            int alphaLen = I32(payload, p);
            p += 4;
            hasAlpha = UnpackAlpha(payload, ref p, alphaLen, bgra, c.CancellationToken);
            Require(p + 4 <= payload.Length, "Truncated MGD color size.");
            int rgbLen = I32(payload, p);
            p += 4;
            UnpackColor(payload, ref p, rgbLen, bgra, c.CancellationToken);
        }

        byte[] rgba = new byte[rgbaLen];
        for (int i = 0; i < rgbaLen; i += 4)
        {
            rgba[i] = bgra[i + 2];
            rgba[i + 1] = bgra[i + 1];
            rgba[i + 2] = bgra[i];
            rgba[i + 3] = hasAlpha ? bgra[i + 3] : (byte)255;
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private static bool UnpackAlpha(byte[] input, ref int p, int len, byte[] output, CancellationToken ct)
    {
        bool hasAlpha = false;
        int end = checked(p + len);
        Require(end <= input.Length, "Truncated MGD alpha stream.");
        int dst = 3;
        while (p < end)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            Require(p + 2 <= end, "Truncated MGD alpha count.");
            short count = BinaryPrimitives.ReadInt16LittleEndian(input.AsSpan(p, 2));
            p += 2;
            if (count < 0)
            {
                int run = (count & 0x7FFF) + 1;
                Require(p < end, "Truncated MGD alpha RLE value.");
                byte a = input[p++];
                hasAlpha |= a != 0;
                for (int i = 0; i < run; i++)
                {
                    Require(dst < output.Length, "MGD alpha output overflow.");
                    output[dst] = a;
                    dst += 4;
                }
            }
            else
            {
                Require(p + count <= end, "Truncated MGD alpha literal.");
                for (int i = 0; i < count; i++)
                {
                    byte a = input[p++];
                    hasAlpha |= a != 0;
                    Require(dst < output.Length, "MGD alpha output overflow.");
                    output[dst] = a;
                    dst += 4;
                }
            }
        }
        return hasAlpha;
    }

    private static void UnpackColor(byte[] input, ref int p, int len, byte[] output, CancellationToken ct)
    {
        int end = checked(p + len);
        Require(end <= input.Length, "Truncated MGD color stream.");
        int dst = 0;
        while (p < end)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int ctl = input[p++];
            int count = ctl & 0x3F;
            switch (ctl & 0xC0)
            {
                case 0x80:
                    Require(dst >= 4, "Invalid MGD delta reference at start.");
                    int b = output[dst - 4], g = output[dst - 3], r = output[dst - 2];
                    for (int i = 0; i < count; i++)
                    {
                        Require(p + 2 <= end && dst + 2 < output.Length, "Truncated MGD delta pixel.");
                        ushort delta = (ushort)U16(input, p);
                        p += 2;
                        if ((delta & 0x8000) != 0)
                        {
                            r += (delta >> 10) & 0x1F;
                            g += (delta >> 5) & 0x1F;
                            b += delta & 0x1F;
                        }
                        else
                        {
                            r += (delta & 0x4000) != 0 ? -((delta >> 10) & 0xF) : ((delta >> 10) & 0xF);
                            g += (delta & 0x0200) != 0 ? -((delta >> 5) & 0xF) : ((delta >> 5) & 0xF);
                            b += (delta & 0x0010) != 0 ? -(delta & 0xF) : (delta & 0xF);
                        }
                        output[dst] = (byte)b;
                        output[dst + 1] = (byte)g;
                        output[dst + 2] = (byte)r;
                        dst += 4;
                    }
                    break;
                case 0x40:
                    Require(p + 3 <= end && dst + 2 < output.Length, "Truncated MGD RLE pixel.");
                    byte rb = input[p++], rg = input[p++], rr = input[p++];
                    for (int i = 0; i <= count; i++)
                    {
                        Require(dst + 2 < output.Length, "MGD RLE output overflow.");
                        output[dst] = rb;
                        output[dst + 1] = rg;
                        output[dst + 2] = rr;
                        dst += 4;
                    }
                    break;
                case 0:
                    for (int i = 0; i < count; i++)
                    {
                        Require(p + 3 <= end && dst + 2 < output.Length, "Truncated MGD literal pixel.");
                        output[dst] = input[p++];
                        output[dst + 1] = input[p++];
                        output[dst + 2] = input[p++];
                        dst += 4;
                    }
                    break;
                default:
                    throw new InvalidDataException($"Invalid MGD control byte 0x{ctl:X2}.");
            }
        }
    }
}
