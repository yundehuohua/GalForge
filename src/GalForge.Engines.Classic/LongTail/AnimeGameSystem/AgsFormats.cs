// Format references (MIT): GARbro-Mod ArcFormats/AnimeGameSystem/ArcANI.cs, ArcDAT.cs, ImageAinos.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class AnimeGameSystemCgImage()
    : ClassicImage("image.animegamesystem.cg", "AnimeGameSystem CG Image", "AnimeGameSystem", ".cg")
{
    private static readonly short[] ShiftX = [0, -1, -3, -2, -1, 0, 1, 2];
    private static readonly short[] ShiftY = [0, 0, -1, -1, -1, -1, -1, -1];

    internal readonly record struct CgMeta(int Type, int Width, int Height, int Left, int Top, int Right, int Bottom, int DataOffset);

    internal static bool TryReadMeta(ReadOnlySpan<byte> hdr, ResourceLimits limits, out CgMeta meta)
    {
        meta = default;
        if (hdr.Length < 5) return false;
        int sig = hdr[0];
        if (sig >= 0x20) return false;
        int w = (short)U16(hdr, 1);
        int h = (short)U16(hdr, 3);
        if (w <= 0 || h <= 0 || w > 4096 || h > 4096) return false;
        if (w > limits.MaxImageDimension || h > limits.MaxImageDimension) return false;
        if ((long)w * h * 4 > limits.MaxDecodedImageBytes) return false;

        int left = 0, top = 0, right = w, bottom = h, dataOff = 5;
        if ((sig & 7) != 0)
        {
            if (hdr.Length < 13) return false;
            left = (short)U16(hdr, 5);
            top = (short)U16(hdr, 7);
            right = (short)U16(hdr, 9);
            bottom = (short)U16(hdr, 11);
            if (left < 0 || top < 0 || left > right || top > bottom || right > w || bottom > h)
                return false;
            dataOff = 13;
        }
        meta = new CgMeta(sig, w, h, left, top, right == 0 ? w : right, bottom == 0 ? h : bottom, dataOff);
        return true;
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 6) || Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l))
            return false;
        int take = (int)Math.Min(13, Math.Min(s.Length, l.MaxProbeBytes));
        byte[] hdr = s.ReadBytesAt(0, take);
        if (!TryReadMeta(hdr, l, out var meta)) return false;
        long minLen = (meta.Type & 0x10) != 0 ? meta.DataOffset + 1L : meta.DataOffset + 0x180L;
        return s.Length >= minLen;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int take = (int)Math.Min(13, s.Length);
        byte[] hdr = Bytes(s, 0, take, 13);
        Require(TryReadMeta(hdr, c.Limits, out var meta), "Invalid AnimeGameSystem CG header.");
        byte[] bgr = DecodeBgr(s, 0, s.Length, meta, null, c);
        byte[] rgba = Wave6Batch4Helper.Bgr24ToRgba(bgr, meta.Width, meta.Height);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(meta.Width, meta.Height, rgba)
            { OffsetX = meta.Left, OffsetY = meta.Top }]));
    }

    internal static byte[] DecodeBgr(
        IBinarySource s, long offset, long size, CgMeta meta, byte[]? baseBgr, OperationContext c)
    {
        Pixels(meta.Width, meta.Height, c.Limits);
        int bgrLen = Size(checked((long)meta.Width * meta.Height * 3), c.Limits.MaxMemoryCacheBytes);
        byte[] output;
        if (baseBgr is not null && baseBgr.Length == bgrLen)
        {
            output = baseBgr;
        }
        else
        {
            output = new byte[bgrLen];
            for (int i = 1; i < output.Length; i += 3)
                output[i] = 0xFF;
        }

        int[] shiftTable = new int[8];
        for (int i = 0; i < 8; i++)
            shiftTable[i] = 3 * (ShiftX[i] + ShiftY[i] * meta.Width);

        Bounds(offset + meta.DataOffset, size - meta.DataOffset, s.Length);
        byte[] data = Bytes(s, offset + meta.DataOffset, size - meta.DataOffset,
            c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        int src = 0;
        byte[]? palette = null;
        if ((meta.Type & 0x10) == 0)
        {
            Require(data.Length >= 0x180, "Truncated AnimeGameSystem CG palette.");
            palette = data[..0x180];
            src = 0x180;
        }

        int stride = checked(meta.Width * 3);
        int left = 3 * (meta.Width * meta.Top + meta.Left);
        int right = 3 * (meta.Width * meta.Top + meta.Right);
        for (int y = meta.Top; y < meta.Bottom; y++)
        {
            if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int dst = left;
            while (dst < right)
            {
                Require(src < data.Length, "Truncated AnimeGameSystem CG scanline.");
                byte ctl = data[src++];
                if ((ctl & 0x80) != 0)
                {
                    if (palette is not null)
                    {
                        int col = 3 * (ctl & 0x7F);
                        output[dst] = palette[col];
                        output[dst + 1] = palette[col + 1];
                        output[dst + 2] = palette[col + 2];
                    }
                    else if ((ctl & 0x40) != 0)
                    {
                        Require(dst >= 3, "Invalid AnimeGameSystem CG delta pixel.");
                        output[dst] = unchecked((byte)(output[dst - 3] + ((ctl >> 3) & 6) - 2));
                        output[dst + 1] = unchecked((byte)(output[dst - 2] + ((ctl >> 1) & 6) - 2));
                        output[dst + 2] = unchecked((byte)(output[dst - 1] + ((ctl & 3) + 127) * 2));
                    }
                    else
                    {
                        Require(src + 2 <= data.Length, "Truncated AnimeGameSystem CG RGB pixel.");
                        byte b1 = data[src++];
                        output[dst] = unchecked((byte)(((ctl << 1) + (b1 & 1)) << 1));
                        output[dst + 1] = (byte)(b1 & 0xFE);
                        output[dst + 2] = data[src++];
                    }
                    dst += 3;
                }
                else
                {
                    int shift = ctl >> 4;
                    int count = ctl & 0xF;
                    if (count == 0)
                    {
                        Require(src < data.Length, "Truncated AnimeGameSystem CG run length.");
                        count = data[src++] + 15;
                        if (count == 270)
                        {
                            int extra;
                            do
                            {
                                Require(src < data.Length, "Truncated AnimeGameSystem CG extended run.");
                                extra = data[src++];
                                count += extra;
                            }
                            while (extra == 0xFF);
                        }
                    }
                    int copyBytes = checked(count * 3);
                    Require(dst + copyBytes <= right, "AnimeGameSystem CG run overflows scanline.");
                    if (shift != 0)
                        Wave7Batch1Helper.CopyOverlapped(output, dst + shiftTable[shift], dst, copyBytes);
                    dst += copyBytes;
                }
            }
            left += stride;
            right += stride;
        }
        return output;
    }
}

internal sealed class AnimeGameSystemAniArchive()
    : ClassicArchive("archive.animegamesystem.ani", "AnimeGameSystem ANI", "AnimeGameSystem", ".ani")
{
    private sealed record AniFrame(string Name, long Offset, long Size, int KeyFrameIdx, int FrameIdx);

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 12) || Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l))
            return false;
        return TryReadFrames(s, l, CancellationToken.None, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadFrames(s, c.Limits, c.CancellationToken, out var frames), "Invalid AnimeGameSystem ANI archive.");
        var items = new List<Item>(frames.Count);
        foreach (var frame in frames)
        {
            items.Add(new Item(frame.Name, frame.Offset, frame.Size, Decode: ctx =>
            {
                byte[]? bgr = null;
                int w = 0, h = 0;
                for (int i = frame.KeyFrameIdx; i <= frame.FrameIdx; i++)
                {
                    var cur = frames[i];
                    int take = (int)Math.Min(13, cur.Size);
                    byte[] hdr = Bytes(s, cur.Offset, take, 13);
                    Require(AnimeGameSystemCgImage.TryReadMeta(hdr, ctx.Limits, out var meta),
                        "Invalid ANI embedded CG frame.");
                    bgr = AnimeGameSystemCgImage.DecodeBgr(s, cur.Offset, cur.Size, meta, bgr, ctx);
                    w = meta.Width;
                    h = meta.Height;
                }
                Require(bgr is not null && w > 0 && h > 0, "ANI frame decode produced no pixels.");
                byte[] rgba = Wave6Batch4Helper.Bgr24ToRgba(bgr!, w, h);
                return Wave6Batch4Helper.EncodeRgbaPng(rgba, w, h, ctx.CancellationToken);
            }));
        }
        return items;
    }

    private static bool TryReadFrames(IBinarySource s, ResourceLimits limits, CancellationToken ct, out List<AniFrame> result)
    {
        result = [];
        if (s.Length > int.MaxValue || s.Length < 12) return false;
        uint firstOffset = s.ReadUInt32LE(0);
        if (firstOffset < 4 || (firstOffset & 3) != 0 || firstOffset >= s.Length)
            return false;
        int frameCount = (int)(firstOffset / 4);
        if (frameCount <= 0 || frameCount > 10000 || frameCount > limits.MaxEntryCount)
            return false;
        if (firstOffset > limits.MaxIndexBytes) return false;

        byte[] table = Bytes(s, 0, firstOffset, limits.MaxIndexBytes, ct);
        uint[] offsets = new uint[frameCount];
        offsets[0] = firstOffset;
        for (int i = 1; i < frameCount; i++)
        {
            uint off = U32(table, i * 4);
            if (off < firstOffset || off >= s.Length) return false;
            offsets[i] = off;
        }

        var typeMap = new Dictionary<uint, byte>();
        foreach (uint off in offsets)
        {
            if (!typeMap.ContainsKey(off))
            {
                byte frameType = s.ReadUInt8(off);
                if (frameType >= 0x20) return false;
                typeMap[off] = frameType;
            }
        }

        var raw = new List<(int OrigIdx, long Offset, int KeyIdx, int FrameIdx)>();
        int lastKey = 0;
        for (int i = 0; i < frameCount; i++)
        {
            uint off = offsets[i];
            int ft = typeMap[off];
            if (ft == 1) continue;
            ft &= 0xF;
            if (ft is 0 or 0xA) lastKey = raw.Count;
            raw.Add((i, off, lastKey, raw.Count));
        }
        if (raw.Count == 0) return false;

        var ordered = raw.OrderBy(r => r.Offset).ToList();
        var sizeMap = new Dictionary<long, long>();
        for (int i = 0; i < ordered.Count; i++)
        {
            long off = ordered[i].Offset;
            if (sizeMap.ContainsKey(off)) continue;
            long nextOff = s.Length;
            for (int j = i + 1; j < ordered.Count; j++)
            {
                if (ordered[j].Offset != off)
                {
                    nextOff = ordered[j].Offset;
                    break;
                }
            }
            if (nextOff <= off) return false;
            sizeMap[off] = nextOff - off;
        }

        var list = new List<AniFrame>(raw.Count);
        foreach (var r in raw)
            list.Add(new AniFrame($"{r.OrigIdx:D4}.png", r.Offset, sizeMap[r.Offset], r.KeyIdx, r.FrameIdx));
        result = list;
        return true;
    }
}

internal sealed class AnimeGameSystemDatArchive()
    : ClassicArchive("archive.animegamesystem.dat", "AnimeGameSystem DAT", "AnimeGameSystem", ".dat")
{
    private readonly record struct AgsKey(byte Initial, byte Increment);

    private static readonly Wave6Schemes.SchemeCache<(HashSet<string> EncryptedArchives, Dictionary<string, List<AgsKey>> FileKeys)> Schemes =
        Wave6Schemes.CreateCache(LoadSchemes);

    private static (HashSet<string>, Dictionary<string, List<AgsKey>>) LoadSchemes()
    {
        var encNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var byFile = new Dictionary<string, List<AgsKey>>(StringComparer.OrdinalIgnoreCase);
        if (!Wave6Schemes.TryGetScheme("DAT/AGS", out var root))
            return (encNames, byFile);

        if (root.TryGetProperty("EncryptedArchives", out var ea))
        {
            JsonElement arr = ea.ValueKind == JsonValueKind.Object && ea.TryGetProperty("Elements", out var elems)
                ? elems
                : ea;
            if (arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String)
                        encNames.Add(item.GetString()!);
            }
        }

        if (root.TryGetProperty("KnownSchemes", out var ks) && ks.ValueKind == JsonValueKind.Object)
        {
            foreach (var scheme in ks.EnumerateObject())
            {
                if (scheme.Value.ValueKind != JsonValueKind.Object ||
                    !scheme.Value.TryGetProperty("FileMap", out var fm) ||
                    fm.ValueKind != JsonValueKind.Object)
                    continue;
                foreach (var entry in fm.EnumerateObject())
                {
                    if (entry.Value.ValueKind != JsonValueKind.Object ||
                        !entry.Value.TryGetProperty("Initial", out var initEl) ||
                        !entry.Value.TryGetProperty("Increment", out var incEl))
                        continue;
                    var key = new AgsKey((byte)initEl.GetInt32(), (byte)incEl.GetInt32());
                    if (!byFile.TryGetValue(entry.Name, out var list))
                        byFile[entry.Name] = list = [];
                    if (!list.Contains(key))
                        list.Add(key);
                }
            }
        }
        return (encNames, byFile);
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x1E || l.MaxProbeBytes < 6 || !Magic(s, "pack"u8))
            return false;
        int count = s.ReadInt16LE(4);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * 0x18L;
        if (indexBytes > l.MaxIndexBytes || 6L + indexBytes > s.Length) return false;
        if (l.MaxProbeBytes >= 0x1E)
        {
            byte[] first = s.ReadBytesAt(6, 0x18);
            string entryName = Wave7Batch4Helper.ReadCString(first.AsSpan(0, 0x10));
            long off = U32(first, 0x10);
            long size = U32(first, 0x14);
            return Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out _) &&
                   off >= 6L + indexBytes && off + size <= s.Length;
        }
        return true;
    }

    protected override bool HasProtection(string name, IBinarySource s) =>
        Schemes.Value.EncryptedArchives.Contains(Wave7Batch1Helper.BaseFileName(name));

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt16LE(4), c.Limits.MaxEntryCount);
        long indexBytes = Size((long)count * 0x18L, c.Limits.MaxIndexBytes);
        byte[] table = Bytes(s, 6, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);

        var raw = new List<(string Name, long Offset, long Size)>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * 0x18;
            string entryName = Wave7Batch4Helper.ReadCString(table.AsSpan(p, 0x10));
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName),
                "Invalid AnimeGameSystem DAT entry name.");
            long off = U32(table, p + 0x10);
            long size = U32(table, p + 0x14);
            Bounds(off, size, s.Length);
            raw.Add((safeName, off, size));
        }

        string arcName = Wave7Batch1Helper.BaseFileName(name);
        AgsKey? resolvedKey = ResolveKey(arcName, raw, s, c);

        var items = new List<Item>(raw.Count);
        foreach (var (entryName, off, size) in raw)
        {
            if (resolvedKey is null)
            {
                items.Add(new Item(entryName, off, size, size));
            }
            else
            {
                AgsKey k = resolvedKey.Value;
                items.Add(new Item(entryName, off, size, size, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] data = Bytes(s, off, size, max, ctx.CancellationToken);
                    byte cur = k.Initial;
                    for (int i = 0; i < data.Length; i++)
                    {
                        if ((i & 0xFFFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                        data[i] ^= cur;
                        cur = unchecked((byte)(cur + k.Increment));
                    }
                    return data;
                }));
            }
        }
        return items;
    }

    private AgsKey? ResolveKey(string arcName, List<(string Name, long Offset, long Size)> entries, IBinarySource s, OperationContext c)
    {
        string? explicitKey = Key(c, "ags_key");
        if (!string.IsNullOrWhiteSpace(explicitKey))
        {
            string trimmed = explicitKey.Trim();
            if (trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("plain", StringComparison.OrdinalIgnoreCase))
                return null;
            if (TryParseExplicitKey(trimmed, arcName, out AgsKey parsed))
                return parsed;
            throw Protected(missing: false, "ags_key");
        }

        if (!Schemes.Value.EncryptedArchives.Contains(arcName) || entries.Count == 0)
            return null;

        var sample = entries.FirstOrDefault(e => e.Size >= 4);
        if (sample.Size == 0) return null;
        int probeLen = (int)Math.Min(32, sample.Size);
        byte[] head = s.ReadBytesAt(sample.Offset, probeLen);
        if (LooksLikeValidEntry(sample.Name, head))
            return null;

        if (Schemes.Value.FileKeys.TryGetValue(arcName, out var candidates))
        {
            byte[] dec = new byte[probeLen];
            foreach (AgsKey cand in candidates)
            {
                byte cur = cand.Initial;
                for (int i = 0; i < probeLen; i++)
                {
                    dec[i] = (byte)(head[i] ^ cur);
                    cur = unchecked((byte)(cur + cand.Increment));
                }
                if (LooksLikeValidEntry(sample.Name, dec))
                    return cand;
            }
        }

        throw Protected(missing: true, "ags_key");
    }

    private static bool TryParseExplicitKey(string text, string arcName, out AgsKey key)
    {
        key = default;
        if (text.Contains(','))
        {
            string[] parts = text.Split(',', 2);
            if (Wave7Batch4Helper.TryParseOptionalUInt(parts[0], out uint init) &&
                Wave7Batch4Helper.TryParseOptionalUInt(parts[1], out uint inc))
            {
                key = new AgsKey((byte)init, (byte)inc);
                return true;
            }
        }
        if (Wave6Batch4Helper.TryParseHexBytes(text, out byte[] hex) && hex.Length == 2)
        {
            key = new AgsKey(hex[0], hex[1]);
            return true;
        }
        if (Wave6Schemes.TryGetScheme("DAT/AGS", out var root) &&
            root.TryGetProperty("KnownSchemes", out var ks) &&
            ks.ValueKind == JsonValueKind.Object)
        {
            foreach (var scheme in ks.EnumerateObject())
            {
                if (!scheme.Name.Equals(text, StringComparison.OrdinalIgnoreCase)) continue;
                if (scheme.Value.TryGetProperty("FileMap", out var fm) && fm.ValueKind == JsonValueKind.Object)
                {
                    foreach (var entry in fm.EnumerateObject())
                    {
                        if (!entry.Name.Equals(arcName, StringComparison.OrdinalIgnoreCase)) continue;
                        key = new AgsKey((byte)entry.Value.GetProperty("Initial").GetInt32(),
                            (byte)entry.Value.GetProperty("Increment").GetInt32());
                        return true;
                    }
                }
            }
        }
        return false;
    }

    private static bool LooksLikeValidEntry(string entryName, ReadOnlySpan<byte> head)
    {
        if (head.Length < 4) return false;
        if (Wave2.DetectExt(head) != ".bin") return true;
        if (head.StartsWith("WAV"u8) || head.StartsWith("RIFF"u8) || head.StartsWith("OggS"u8) ||
            head.StartsWith("ID3"u8) || head.StartsWith("pack"u8))
            return true;
        string ext = Path.GetExtension(entryName);
        if (ext.Equals(".cg", StringComparison.OrdinalIgnoreCase) && head[0] < 0x20 && head.Length >= 5)
        {
            int w = (short)U16(head, 1);
            int h = (short)U16(head, 3);
            if (w is > 0 and <= 4096 && h is > 0 and <= 4096) return true;
        }
        if (ext is ".txt" or ".scr" or ".ks" or ".dat")
        {
            int printable = 0;
            foreach (byte b in head)
                if (b is (>= 0x20 and <= 0x7E) or (byte)'\r' or (byte)'\n' or (byte)'\t')
                    printable++;
            if (printable == head.Length) return true;
        }
        return false;
    }
}
