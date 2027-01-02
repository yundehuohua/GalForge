// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// Qlie/ImageABMP.cs, ImageARGB.cs
namespace GalForge.Engines.Classic;

// QLIE ABMP v10-12 multi-frame archive (ref ArcFormats/Qlie/ArcABMP.cs)
public sealed class QlieAbmpArchiveFormat()
    : ClassicArchive("archive.qlie.abmp", "QLIE ABMP", "QLIE", ".b")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("abmp"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x10 || !Magic(s, "abmp"u8)) return false;
        int d0 = s.ReadUInt8(4), d1 = s.ReadUInt8(5), nul = s.ReadUInt8(6);
        if (nul != 0 || d0 is < (byte)'0' or > (byte)'9' || d1 is < (byte)'0' or > (byte)'9') return false;
        int version = (d0 - '0') * 10 + (d1 - '0');
        if (version is < 10 or > 12) return false;
        if (l.MaxProbeBytes >= 0x20)
        {
            byte[] tag = new byte[16];
            s.ReadExactlyAt(0x10, tag);
            if (!tag.AsSpan().StartsWith("abdata"u8) &&
                !tag.AsSpan().StartsWith("abimage10\0"u8) &&
                !tag.AsSpan().StartsWith("absound10\0"u8))
                return false;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        string baseName = Wave6Batch5Helper.StemOrDefault(name, "abmp");
        var items = new List<Item>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nextSuffix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        long pos = 0x10;
        int n = 0;
        byte[] typeBuf = new byte[0x10];

        while (pos + 0x10 <= s.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            s.ReadExactlyAt(pos, typeBuf);
            pos += 0x10;

            if (typeBuf.AsSpan().StartsWith("abdata"u8))
            {
                Bounds(pos, 4, s.Length);
                uint size = s.ReadUInt32LE(pos);
                pos += 4;
                Bounds(pos, size, s.Length);
                string entryName = Wave6Batch5Helper.Deduplicate($"{baseName}#{n++}.dat", used, nextSuffix);
                items.Add(CreateEntry(s, entryName, pos, size));
                pos = checked(pos + size);
            }
            else if (typeBuf.AsSpan().StartsWith("abimage10\0"u8) ||
                     typeBuf.AsSpan().StartsWith("absound10\0"u8))
            {
                Bounds(pos, 1, s.Length);
                int count = s.ReadUInt8(pos++);
                for (int i = 0; i < count; i++)
                {
                    c.CancellationToken.ThrowIfCancellationRequested();
                    if (pos + 0x10 > s.Length) break;
                    s.ReadExactlyAt(pos, typeBuf);
                    pos += 0x10;
                    int tagEnd = typeBuf.AsSpan().IndexOf((byte)0);
                    string tag = Encoding.ASCII.GetString(typeBuf, 0, tagEnd < 0 ? 0x10 : tagEnd);
                    string? rawName = null;

                    if (tag == "abimgdat15")
                    {
                        Bounds(pos, 6, s.Length);
                        int ver = s.ReadInt32LE(pos);
                        pos += 4;
                        int ulen = s.ReadUInt16LE(pos);
                        pos += 2;
                        if (ulen > 0)
                        {
                            int byteLen = checked(ulen * 2);
                            Bounds(pos, byteLen, s.Length);
                            rawName = Wide.GetString(Bytes(s, pos, byteLen, c.Limits.MaxMetadataBytes, c.CancellationToken));
                            pos += byteLen;
                        }
                        Bounds(pos, 2, s.Length);
                        int alen = s.ReadUInt16LE(pos);
                        pos += 2;
                        if (alen > 0)
                        {
                            Bounds(pos, alen, s.Length);
                            if (string.IsNullOrEmpty(rawName))
                                rawName = NameLenient(Bytes(s, pos, alen, c.Limits.MaxMetadataBytes, c.CancellationToken));
                            pos += alen;
                        }
                        pos = checked(pos + 1 + (ver == 2 ? 0x1D : 0x11));
                    }
                    else if (tag == "absnddat12")
                    {
                        Bounds(pos, 6, s.Length);
                        pos += 4; // version
                        int ulen = s.ReadUInt16LE(pos);
                        pos += 2;
                        if (ulen > 0)
                        {
                            int byteLen = checked(ulen * 2);
                            Bounds(pos, byteLen, s.Length);
                            rawName = Wide.GetString(Bytes(s, pos, byteLen, c.Limits.MaxMetadataBytes, c.CancellationToken));
                            pos += byteLen;
                        }
                        if (s.Length - pos <= 7) break;
                        pos += 7;
                    }
                    else
                    {
                        Bounds(pos, 2, s.Length);
                        int alen = s.ReadUInt16LE(pos);
                        pos += 2;
                        if (alen > 0)
                        {
                            Bounds(pos, alen, s.Length);
                            rawName = NameLenient(Bytes(s, pos, alen, c.Limits.MaxMetadataBytes, c.CancellationToken));
                            pos += alen;
                        }
                        if (tag != "abimgdat10" && tag != "absnddat10")
                        {
                            Bounds(pos, 2, s.Length);
                            int skip = s.ReadUInt16LE(pos);
                            pos = checked(pos + 2 + skip);
                            if (tag == "abimgdat13") pos = checked(pos + 0x0C);
                            else if (tag == "abimgdat14") pos = checked(pos + 0x4C);
                        }
                        Bounds(pos, 1, s.Length);
                        pos += 1;
                    }

                    Bounds(pos, 4, s.Length);
                    uint size = s.ReadUInt32LE(pos);
                    pos += 4;
                    if (size != 0 && pos + size <= s.Length)
                    {
                        string fallback = $"{baseName}#{n++}";
                        string entryName = string.IsNullOrWhiteSpace(rawName)
                            ? fallback
                            : Wave6Batch5Helper.SanitizeName(rawName, fallback);
                        if (!Path.HasExtension(entryName))
                        {
                            byte[] head = s.ReadBytesAt(pos, (int)Math.Min(16, size));
                            string ext = Wave6Batch5Helper.DetectExtWithId3(head);
                            if (ext != ".bin") entryName += ext;
                        }
                        entryName = Wave6Batch5Helper.Deduplicate(entryName, used, nextSuffix);
                        items.Add(CreateEntry(s, entryName, pos, size));
                    }
                    pos = checked(pos + size);
                }
            }
            else
            {
                long remain = s.Length - pos;
                if (remain <= 0) break;
                int tagEnd = typeBuf.AsSpan().IndexOf((byte)0);
                var slice = tagEnd < 0 ? typeBuf.AsSpan() : typeBuf.AsSpan(0, tagEnd);
                bool ascii = true;
                foreach (byte b in slice) { if (b is < 0x20 or > 0x7E) { ascii = false; break; } }
                string typeName = ascii && slice.Length > 0 ? Encoding.ASCII.GetString(slice).Trim() : "unknown";
                string entryName = Wave6Batch5Helper.Deduplicate(
                    Wave6Batch5Helper.SanitizeName($"{baseName}#{n++}#{typeName}", $"{baseName}#{n}.bin"), used, nextSuffix);
                items.Add(CreateEntry(s, entryName, pos, remain));
                break;
            }
        }
        return items;
    }

    internal readonly record struct AbmpImageEntry(string Name, long Offset, long Size, bool Is1Pc);

    internal static IReadOnlyList<AbmpImageEntry> EnumerateImageEntries(string name, IBinarySource s, OperationContext c)
    {
        string baseName = Wave6Batch5Helper.StemOrDefault(name, "abmp");
        var items = new List<AbmpImageEntry>();
        long pos = 0x10;
        int n = 0;
        byte[] typeBuf = new byte[0x10];

        while (pos + 0x10 <= s.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            s.ReadExactlyAt(pos, typeBuf);
            pos += 0x10;

            if (typeBuf.AsSpan().StartsWith("abdata"u8))
            {
                Bounds(pos, 4, s.Length);
                uint size = s.ReadUInt32LE(pos);
                pos += 4;
                Bounds(pos, size, s.Length);
                pos = checked(pos + size);
            }
            else if (typeBuf.AsSpan().StartsWith("abimage10\0"u8) ||
                     typeBuf.AsSpan().StartsWith("absound10\0"u8))
            {
                bool isImage = typeBuf.AsSpan().StartsWith("abimage10\0"u8);
                Bounds(pos, 1, s.Length);
                int count = s.ReadUInt8(pos++);
                for (int i = 0; i < count; i++)
                {
                    c.CancellationToken.ThrowIfCancellationRequested();
                    if (pos + 0x10 > s.Length) break;
                    s.ReadExactlyAt(pos, typeBuf);
                    pos += 0x10;
                    int tagEnd = typeBuf.AsSpan().IndexOf((byte)0);
                    string tag = Encoding.ASCII.GetString(typeBuf, 0, tagEnd < 0 ? 0x10 : tagEnd);
                    string? rawName = null;

                    if (tag == "abimgdat15")
                    {
                        Bounds(pos, 6, s.Length);
                        int ver = s.ReadInt32LE(pos);
                        pos += 4;
                        int ulen = s.ReadUInt16LE(pos);
                        pos += 2;
                        if (ulen > 0)
                        {
                            int byteLen = checked(ulen * 2);
                            Bounds(pos, byteLen, s.Length);
                            rawName = Wide.GetString(Bytes(s, pos, byteLen, c.Limits.MaxMetadataBytes, c.CancellationToken));
                            pos += byteLen;
                        }
                        Bounds(pos, 2, s.Length);
                        int alen = s.ReadUInt16LE(pos);
                        pos += 2;
                        if (alen > 0)
                        {
                            Bounds(pos, alen, s.Length);
                            if (string.IsNullOrEmpty(rawName))
                                rawName = NameLenient(Bytes(s, pos, alen, c.Limits.MaxMetadataBytes, c.CancellationToken));
                            pos += alen;
                        }
                        pos = checked(pos + 1 + (ver == 2 ? 0x1D : 0x11));
                    }
                    else if (tag == "absnddat12")
                    {
                        Bounds(pos, 6, s.Length);
                        pos += 4;
                        int ulen = s.ReadUInt16LE(pos);
                        pos += 2;
                        if (ulen > 0) pos = checked(pos + checked(ulen * 2));
                        if (s.Length - pos <= 7) break;
                        pos += 7;
                    }
                    else
                    {
                        Bounds(pos, 2, s.Length);
                        int alen = s.ReadUInt16LE(pos);
                        pos += 2;
                        if (alen > 0)
                        {
                            Bounds(pos, alen, s.Length);
                            rawName = NameLenient(Bytes(s, pos, alen, c.Limits.MaxMetadataBytes, c.CancellationToken));
                            pos += alen;
                        }
                        if (tag != "abimgdat10" && tag != "absnddat10")
                        {
                            Bounds(pos, 2, s.Length);
                            int skip = s.ReadUInt16LE(pos);
                            pos = checked(pos + 2 + skip);
                            if (tag == "abimgdat13") pos = checked(pos + 0x0C);
                            else if (tag == "abimgdat14") pos = checked(pos + 0x4C);
                        }
                        Bounds(pos, 1, s.Length);
                        pos += 1;
                    }

                    Bounds(pos, 4, s.Length);
                    uint size = s.ReadUInt32LE(pos);
                    pos += 4;
                    if (isImage && size != 0 && pos + size <= s.Length)
                    {
                        string fallback = $"{baseName}#{n++}";
                        string entryName = string.IsNullOrWhiteSpace(rawName)
                            ? fallback
                            : Wave6Batch5Helper.SanitizeName(rawName, fallback);
                        bool is1Pc = size >= 12 && s.ReadUInt32LE(pos) == 0xFF435031u;
                        items.Add(new(entryName, pos, size, is1Pc));
                    }
                    pos = checked(pos + size);
                }
            }
            else
            {
                break;
            }
        }
        return items;
    }

    internal static Item CreateEntry(IBinarySource s, string name, long off, long size)
    {
        if (size >= 12 && s.ReadUInt32LE(off) == 0xFF435031u)
        {
            long unpacked = s.ReadUInt32LE(off + 8);
            return new(name, off, size, unpacked, ctx =>
            {
                byte[] packed = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                return Wave6Batch5Helper.Unpack1Pc(packed, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
            });
        }
        return new(name, off, size);
    }
}

// QLIE ABMP7 multi-frame image archive (ref ArcFormats/Qlie/ArcABMP.cs)
public sealed class QlieAbmp7ArchiveFormat()
    : ClassicArchive("archive.qlie.abmp7", "QLIE ABMP7", "QLIE", ".b")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("ABMP"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x14 || l.MaxProbeBytes < 0x10 || !Magic(s, "ABMP"u8)) return false;
        if (s.ReadUInt16LE(4) != '7') return false;
        uint firstSize = s.ReadUInt32LE(0x0C);
        return firstSize > 0 && 0x10L + firstSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        string baseName = Wave6Batch5Helper.StemOrDefault(name, "abmp7");
        var items = new List<Item>();
        long offset = 0x0C;
        uint size = s.ReadUInt32LE(offset);
        offset += 4;
        Bounds(offset, size, s.Length);
        items.Add(QlieAbmpArchiveFormat.CreateEntry(s, $"{baseName}#0.dat", offset, size));
        offset = checked(offset + size);

        int n = 1;
        while (offset + 4 <= s.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            size = s.ReadUInt32LE(offset);
            if (size == 0) break;
            offset += 4;
            if (offset + size > s.Length) break;
            byte[] head = s.ReadBytesAt(offset, (int)Math.Min(16, size));
            string ext = Wave6Batch5Helper.DetectExtWithId3(head);
            items.Add(QlieAbmpArchiveFormat.CreateEntry(s, $"{baseName}#{n++}{ext}", offset, size));
            offset = checked(offset + size);
        }
        return items;
    }
}

/// <summary>QLIE <c>ABMP6\0</c> wrapper image decoder (embedded PNG/JPEG/BMP).</summary>
public sealed class QlieAbmpImageDecoder() : ClassicImage("image.qlie.abmp", "QLIE ABMP6", "QLIE", ".b")
{
    private static ReadOnlySpan<byte> AbmpMagic => "ABMP6\0"u8;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(AbmpMagic);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x10 || s.Length < 0x18 || !Magic(s, AbmpMagic))
            return false;
        long dataOff = s.ReadUInt32LE(0x0C) + 0x10L;
        if (dataOff + 8 > s.Length || dataOff + 8 > limits.MaxProbeBytes)
            return false;
        Span<byte> sig = stackalloc byte[4];
        s.ReadExactlyAt(dataOff + 4, sig);
        return (sig[0] == 0x89 && sig[1] == 0x50 && sig[2] == 0x4E && sig[3] == 0x47)
               || (sig[0] == 0xFF && sig[1] == 0xD8 && sig[2] == 0xFF)
               || (sig[0] == (byte)'B' && sig[1] == (byte)'M');
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(s.Length >= 0x18 && Magic(s, AbmpMagic), "Invalid ABMP6 header.");
        long dataOff = checked(s.ReadUInt32LE(0x0C) + 0x10L);
        Bounds(dataOff, 8, s.Length);
        uint dataSize = s.ReadUInt32LE(dataOff);
        long imgStart = dataOff + 4;
        Span<byte> sig = stackalloc byte[2];
        s.ReadExactlyAt(imgStart, sig);
        if (sig[0] == (byte)'B' && sig[1] == (byte)'M')
        {
            Bounds(imgStart, 6, s.Length);
            dataSize = s.ReadUInt32LE(imgStart + 2);
        }
        byte[] payload = Bytes(s, imgStart, dataSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var (w, h, rgba) = SkiaImageRgba.Decode(payload, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

public sealed class QlieArgbImageDecoder() : ClassicImage("image.qlie.argb", "QLIE ARGB", "QLIE", ".argb")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("ARGBSaveData1\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x19 || s.Length < 0x19 || !Magic(s, "ARGBSaveData1\0"u8)) return false;
        if (s.ReadUInt8(0x10) != 3) return false;
        uint imgLen = s.ReadUInt32LE(0x11), maskLen = s.ReadUInt32LE(0x15);
        return imgLen > 0 && maskLen > 0 && 0x19L + imgLen + maskLen <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, 0x19, c.Limits.MaxMetadataBytes, c.CancellationToken);
        int imgLen = Size(U32(h, 0x11), c.Limits.MaxMemoryCacheBytes);
        int maskLen = Size(U32(h, 0x15), c.Limits.MaxMemoryCacheBytes);
        byte[] jpeg = Bytes(s, 0x19, imgLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] png = Bytes(s, 0x19L + imgLen, maskLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var (w, ht, rgba) = SkiaImageRgba.Decode(jpeg, c.Limits, c.CancellationToken);
        var (mw, mh, mask) = SkiaImageRgba.Decode(png, c.Limits, c.CancellationToken);
        Require(w == mw && ht == mh, "ARGB bitmap and mask dimensions mismatch.");
        byte[] outPx = rgba;
        for (int i = 0; i < w * ht; i++)
            outPx[i * 4 + 3] = mask[i * 4];
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, ht, outPx)]));
    }
}
