// Format references (MIT): GARbro-Mod ArcFormats/Mnp/ArcMMA.cs (morkt).
using System.Numerics;

namespace GalForge.Engines.Classic;

internal sealed class MnpMmaArchive()
    : ClassicArchive("archive.mnp.mma", "MNP MMA", "Mnp", ".mma")
{
    private static readonly byte[] DefaultKey =
    [
        0x77, 0x2C, 0x6F, 0x7A, 0x71, 0x4F, 0x25, 0x74, 0x6C, 0x28, 0x7A, 0x81, 0x4C, 0x31, 0x81, 0x5B,
        0x77, 0x81, 0x4D, 0x79, 0x29, 0x69, 0x45, 0x6B, 0x79, 0x7A, 0x68, 0x2D, 0x69, 0x66, 0x29, 0x39
    ];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("ARC!"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x28 || l.MaxProbeBytes < 0x14 || !Magic(s, "ARC!"u8)) return false;
        if (s.ReadInt32LE(0x0C) != 1) return false;
        int count = s.ReadInt32LE(0x10);
        uint indexOff = s.ReadUInt32LE(4);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * 0x14L;
        return indexBytes <= l.MaxIndexBytes && indexOff >= 0x14 && indexOff + indexBytes <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0x10), c.Limits.MaxEntryCount);
        long indexOff = s.ReadUInt32LE(4);
        long indexBytes = Size((long)count * 0x14L, c.Limits.MaxIndexBytes);
        byte[] table = Bytes(s, indexOff, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);

        byte[] key = ResolveKey(c);
        string stem = Path.GetFileNameWithoutExtension(name);
        var entries = new (string Name, long Off, uint Unpacked, uint Size, uint HdrSize, uint Flags)[count];

        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * 0x14;
            long off = U32(table, p);
            uint unp = U32(table, p + 4);
            uint size = U32(table, p + 8);
            uint hdrSize = U32(table, p + 0x0C);
            uint flags = U32(table, p + 0x10);
            Bounds(off, size, s.Length);
            entries[i] = ($"{stem}#{i:D5}", off, unp, size, hdrSize, flags);
        }

        if (entries[0].Flags == 0x2F)
        {
            try
            {
                byte[] listBytes = UnpackEntry(s, entries[0].Off, entries[0].Size, entries[0].Unpacked, entries[0].HdrSize, entries[0].Flags, key, c);
                using var reader = new StreamReader(new MemoryStream(listBytes, false), Sjis);
                for (int i = 0; i < entries.Length; i++)
                {
                    string? line = reader.ReadLine();
                    if (line is null) break;
                    string fileName = Wave7Batch1Helper.BaseFileName(line);
                    if (Wave6Batch4Helper.TryNormalizeRelativePath(fileName, out string safe))
                        entries[i] = entries[i] with { Name = safe };
                }
            }
            catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
            {
            }
        }

        var items = new List<Item>(count);
        foreach (var e in entries)
        {
            uint imgType = e.Flags & 0x38;
            if (imgType is 8 or 0x10 or 0x18)
            {
                string pngName = Path.ChangeExtension(e.Name, ".png");
                items.Add(new Item(pngName, e.Off, e.Size, null,
                    ctx => DecodeImagePng(s, e.Off, e.Size, e.Unpacked, e.HdrSize, e.Flags, imgType == 8, key, ctx)));
            }
            else if ((e.Flags & 6) == 6 && e.HdrSize == 0 || (e.Flags & 6) == 4)
            {
                items.Add(new Item(e.Name, e.Off, e.Size, e.Unpacked,
                    ctx => UnpackEntry(s, e.Off, e.Size, e.Unpacked, e.HdrSize, e.Flags, key, ctx)));
            }
            else
            {
                items.Add(new Item(e.Name, e.Off, e.Size, e.Size));
            }
        }
        return items;
    }

    private byte[] ResolveKey(OperationContext c)
    {
        string? explicitKey = Key(c, "mma_key");
        if (!string.IsNullOrWhiteSpace(explicitKey))
        {
            if (Wave6Batch4Helper.TryParseHexBytes(explicitKey, out byte[] hex) && hex.Length > 0)
                return hex;
            byte[] sjis = Sjis.GetBytes(explicitKey);
            if (sjis.Length > 0) return sjis;
        }
        return DefaultKey;
    }

    private static byte[] UnpackEntry(
        IBinarySource s, long off, uint size, uint unpacked, uint hdrSize, uint flags, byte[] key, OperationContext ctx)
    {
        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
        uint mode = flags & 6;
        if (mode == 6 && hdrSize == 0)
        {
            byte[] src = Bytes(s, off, size, max, ctx.CancellationToken);
            byte[] dst = new byte[Size(unpacked, max)];
            UnpackLz(src, dst, key, ctx.CancellationToken);
            return dst;
        }
        if (mode == 4)
        {
            Require(hdrSize <= size, "Invalid MMA header size.");
            int outLen = Size(unpacked, max);
            byte[] data = Bytes(s, off + hdrSize, outLen, max, ctx.CancellationToken);
            Decrypt(data, key);
            return data;
        }
        return Bytes(s, off, size, max, ctx.CancellationToken);
    }

    private static byte[] DecodeImagePng(
        IBinarySource s, long off, uint size, uint unpacked, uint hdrSize, uint flags,
        bool isColor, byte[] key, OperationContext ctx)
    {
        int w, h, bpp, stride;
        if (isColor)
        {
            Require(size >= 16, "Truncated MMA image header.");
            w = s.ReadInt32LE(off);
            h = s.ReadInt32LE(off + 4);
            bpp = s.ReadInt32LE(off + 8);
            stride = s.ReadInt32LE(off + 12);
            Require(bpp is 24 or 32, $"Unsupported MMA image bpp {bpp}.");
        }
        else
        {
            Require(size >= 8, "Truncated MMA mask header.");
            w = s.ReadInt32LE(off);
            h = s.ReadInt32LE(off + 4);
            bpp = 8;
            stride = w;
        }
        Pixels(w, h, ctx.Limits);
        Require(hdrSize <= size && stride > 0, "Invalid MMA image layout.");

        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
        byte[] output = new byte[Size(unpacked, max)];
        byte[] src = Bytes(s, off + hdrSize, size - hdrSize, max, ctx.CancellationToken);
        switch (flags & 6)
        {
            case 2:
                Require(src.Length >= output.Length, "Truncated raw MMA image.");
                Buffer.BlockCopy(src, 0, output, 0, output.Length);
                break;
            case 4:
                Require(src.Length >= output.Length, "Truncated encrypted MMA image.");
                Buffer.BlockCopy(src, 0, output, 0, output.Length);
                Decrypt(output, key);
                break;
            case 6:
                UnpackLz(src, output, key, ctx.CancellationToken);
                break;
            default:
                throw new InvalidDataException($"Unsupported MMA image flags {flags}.");
        }

        byte[] rgba;
        if (bpp == 8)
        {
            rgba = new byte[checked(w * h * 4)];
            for (int y = 0; y < h; y++)
            {
                int sr = y * stride;
                int dr = y * w * 4;
                for (int x = 0; x < w; x++)
                {
                    byte g = output[sr + x];
                    rgba[dr++] = g;
                    rgba[dr++] = g;
                    rgba[dr++] = g;
                    rgba[dr++] = 255;
                }
            }
        }
        else
        {
            rgba = Wave7Batch4Helper.PixelsToRgba(output, w, h, bpp, stride, hasAlpha: false, flipped: false);
        }
        return Wave6Batch4Helper.EncodeRgbaPng(rgba, w, h, ctx.CancellationToken);
    }

    private static void Decrypt(byte[] data, byte[] key)
    {
        for (int i = 0; i < data.Length; i++)
        {
            byte x = (byte)(data[i] ^ key[i % key.Length]);
            data[i] = Wave2.RotR8(x, 3);
        }
    }

    private static void UnpackLz(byte[] src, byte[] output, byte[] key, CancellationToken ct)
    {
        Require(src.Length >= 1, "Empty MMA LZ stream.");
        byte id = src[0];
        bool encrypted = false;
        if (id != 0xC0)
        {
            if ((byte)(id ^ key[0]) == 0xC0)
                encrypted = true;
            else if (id == 0)
            {
                int copy = Math.Min(src.Length - 1, output.Length);
                Buffer.BlockCopy(src, 1, output, 0, copy);
                return;
            }
            else
                throw new InvalidDataException($"Unknown MMA LZ header byte 0x{id:X2}.");
        }

        int pos = 1;
        byte NextByte()
        {
            Require(pos < src.Length, "Truncated MMA LZ stream.");
            byte b = src[pos];
            if (encrypted) b ^= key[pos % key.Length];
            pos++;
            return b;
        }

        int dst = 0, ctl = 0, mask = 0;
        while (dst < output.Length)
        {
            if ((dst & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            if (mask == 0)
            {
                if (pos >= src.Length) break;
                ctl = NextByte();
                mask = 0x80;
            }
            if ((ctl & mask) != 0)
            {
                int v = (NextByte() << 8) | NextByte();
                int count = Math.Min((v & 0x1F) + 3, output.Length - dst);
                int offset = (v >> 5) + 1;
                Wave7Batch1Helper.CopyOverlapped(output, dst - offset, dst, count);
                dst += count;
            }
            else
            {
                output[dst++] = Wave2.RotL8(NextByte(), 5);
            }
            mask >>= 1;
        }
    }
}
