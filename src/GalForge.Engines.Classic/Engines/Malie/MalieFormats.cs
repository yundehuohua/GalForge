// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// Malie/ImageDZI.cs
namespace GalForge.Engines.Classic;

// Malie LIBU (ref ArcFormats/Malie/ArcLIBU.cs)
public sealed class MalieLibUArchiveFormat()
    : ClassicArchive("archive.malie.libu", "Malie LIBU", "Malie", ".lib")
{
    private const int MaxDepth = 16;
    private const int MaxDirs = 4096;
    private const int RecordSize = 0x50;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("LIBU"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x10 + RecordSize || l.MaxProbeBytes < 16 || !Magic(s, "LIBU"u8)) return false;
        int count = s.ReadInt32LE(8);
        return count > 0 && count <= l.MaxEntryCount &&
               (long)count * RecordSize <= l.MaxIndexBytes &&
               checked(0x10L + (long)count * RecordSize) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        var items = new List<Item>();
        var visited = new HashSet<long>();
        long indexBytesUsed = 0;
        long pathBytes = 0;
        int dirCount = 0;
        ReadDir(s, "", 0, 0, c, items, visited, ref indexBytesUsed, ref pathBytes, ref dirCount);
        return items;
    }

    private static bool ReadDir(
        IBinarySource s,
        string root,
        long baseOff,
        int depth,
        OperationContext c,
        List<Item> items,
        HashSet<long> visited,
        ref long indexBytesUsed,
        ref long pathBytes,
        ref int dirCount)
    {
        if (depth > MaxDepth || baseOff < 0 || baseOff + 0x10 > s.Length) return false;
        if (!Magic(s, "LIBU"u8, baseOff)) return false;
        if (!visited.Add(baseOff)) return false;
        Require(++dirCount <= MaxDirs, "LIBU directory limit exceeded.");

        int count = s.ReadInt32LE(baseOff + 8);
        if (count <= 0 || count > c.Limits.MaxEntryCount) return false;
        long tableBytes = checked((long)count * RecordSize);
        if (checked(baseOff + 0x10L + tableBytes) > s.Length) return false;
        indexBytesUsed = checked(indexBytesUsed + tableBytes);
        Size(indexBytesUsed, c.Limits.MaxIndexBytes);

        byte[] table = Bytes(s, baseOff + 0x10, tableBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * RecordSize;
            int charLen = 0;
            while (charLen < 0x44 && !(table[p + charLen] == 0 && table[p + charLen + 1] == 0))
                charLen += 2;
            Require(charLen > 0, "Empty LIBU entry name.");
            string part = Encoding.Unicode.GetString(table, p, charLen);
            Require(!part.Any(char.IsControl) && part is not ("." or "..") && part.IndexOfAny(['/', '\\', ':']) < 0, "Invalid LIBU entry name.");
            uint size = U32(table, p + 0x44);
            long relOff = Wave2.I64(table, p + 0x48);
            long entryOff = checked(baseOff + relOff);
            string full = string.IsNullOrEmpty(root) ? part : $"{root}/{part}";
            pathBytes = checked(pathBytes + full.Length * 2L);
            Size(pathBytes, c.Limits.MaxMetadataBytes);

            if (!part.Contains('.') && ReadDir(s, full, entryOff, depth + 1, c, items, visited, ref indexBytesUsed, ref pathBytes, ref dirCount))
                continue;

            Bounds(entryOff, size, s.Length);
            Size(items.Count + 1L, c.Limits.MaxEntryCount);
            items.Add(new(full, entryOff, size));
        }
        return true;
    }
}

public sealed class MalieDziImageDecoder() : ClassicImage("image.malie.dzi", "Malie DZI", "Malie", ".dzi")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 10 || s.Length < 10) return false;
        int take = (int)Math.Min(s.Length, Math.Min(limits.MaxProbeBytes, 64));
        byte[] head = new byte[take];
        s.ReadExactlyAt(0, head);
        if (!head.AsSpan(0, 4).SequenceEqual("DZI\r"u8) && !head.AsSpan(0, 4).SequenceEqual("DZI\n"u8))
            return false;
        string text = Encoding.ASCII.GetString(head);
        string[] lines = text.Replace("\r\n", "\n").Split('\n');
        return lines.Length >= 2 && TryParsePair(lines[1], out int w, out int h) && w > 0 && h > 0;
    }

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] raw = Bytes(s, 0, Size(s.Length, c.Limits.MaxMetadataBytes), c.Limits.MaxMetadataBytes, c.CancellationToken);
        string[] lines = Encoding.UTF8.GetString(raw).Replace("\r\n", "\n").Split('\n');
        Require(lines.Length >= 4 && lines[0].Trim() == "DZI", "Invalid DZI header.");
        Require(TryParsePair(lines[1], out int width, out int height) && width > 0 && height > 0, "Invalid DZI dimensions.");
        Require(int.TryParse(lines[2].Trim(), out int groupCount) && groupCount > 0, "Invalid DZI group count.");
        Size(groupCount, c.Limits.MaxEntryCount);
        if (c.CompanionResolver is null)
            throw new FormatFailure(DiagnosticCode.MissingCompanion, "DZI descriptor requires companion tile images in 'tex/'.");

        int cursor = 3;
        long used = 0, tiles = 0;
        List<DecodedImage> groups = [];
        try
        {
            for (int group = 0; group < groupCount; group++)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                Require(cursor < lines.Length, "Missing DZI group.");
                Require(TryParsePair(lines[cursor++], out int blockW, out int blockH) && blockW > 0 && blockH > 0,
                    "Invalid DZI block dimensions.");
                Require(blockH <= lines.Length - cursor, "Truncated DZI tile grid.");
                tiles += (long)blockW * blockH;
                Size(tiles, c.Limits.MaxEntryCount);
                // Only the primary group has an explicit canvas. Cap auxiliary
                // groups at their own grid extent, preserving transparent cells.
                int w = group == 0 ? width : (int)Math.Min(width, 256L * blockW);
                int h = group == 0 ? height : (int)Math.Min(height, 256L * blockH);
                int length = Pixels(w, h, c.Limits, used);
                used += length;
                var canvas = new byte[length];
                await DrawGroup(lines, cursor, blockW, blockH, w, h, canvas, c).ConfigureAwait(false);
                groups.Add(new(w, h, canvas) { Name = groupCount == 1 ? null : $"group_{group:D3}" });
                cursor += blockH;
            }
            return new(groups);
        }
        catch
        {
            foreach (var group in groups) group.Dispose();
            throw;
        }
    }

    private static async ValueTask DrawGroup(string[] lines, int start, int blockW, int blockH,
        int width, int height, byte[] canvas, OperationContext c)
    {
        bool foundTile = false;
        for (int j = 0; j < blockH; j++)
        {
            string[] cols = lines[start + j].TrimEnd().Split(',');
            Require(cols.Length <= blockW || (cols.Length == blockW + 1L && cols[^1].Length == 0));
            for (int i = 0; i < Math.Min(cols.Length, blockW); i++)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                string tileName = cols[i].Trim();
                if (tileName.Length == 0) continue;
                Require(tileName.IndexOfAny(['/', '\\', ':', '\0']) < 0 && tileName is not ("." or ".."), "Invalid DZI tile name.");
                IBinarySource? tileSrc = null;
                string tileExt = "";
                foreach (string ext in (string[])[".png", ".mgf", ".bmp", ".jpg", ".webp", ".tga"])
                {
                    var r = await c.CompanionResolver!.TryOpenCompanionAsync($"tex/{tileName}{ext}", c).ConfigureAwait(false);
                    if (r.IsSuccess) { tileSrc = r.Value; tileExt = ext; break; }
                }
                if (tileSrc is null)
                    throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing DZI tile 'tex/{tileName}'.");
                using (tileSrc)
                {
                    using var tile = await ReadTile(tileName + tileExt, tileSrc, c).ConfigureAwait(false);
                    var image = tile.Images[0];
                    int tw = image.Width, th = image.Height;
                    var rgba = image.Pixels;
                    int tx = i * 256, ty = j * 256;
                    int cw = Math.Min(tw, width - tx);
                    int ch = Math.Min(th, height - ty);
                    if (cw <= 0 || ch <= 0) continue;
                    for (int y = 0; y < ch; y++)
                        Buffer.BlockCopy(rgba, y * tw * 4, canvas, ((ty + y) * width + tx) * 4, cw * 4);
                    foundTile = true;
                }
            }
        }
        Require(foundTile, "DZI group produced no pixels.");
    }

    private static async ValueTask<DecodedImageSet> ReadTile(string name, IBinarySource src, OperationContext c)
    {
        IImageDecoder? decoder = Path.GetExtension(name) switch
        {
            ".mgf" => new MgfImageDecoder(),
            ".tga" => new TgaImageDecoder(),
            _ => null
        };
        if (decoder is not null)
        {
            var tile = await decoder.DecodeAsync(name, src, c).ConfigureAwait(false);
            if (!tile.IsSuccess) throw new FormatFailure(tile.Error!.Code, tile.Error.Message);
            return tile.Value;
        }
        var bytes = Bytes(src, 0, src.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var (w, h, rgba) = SkiaImageRgba.Decode(bytes, c.Limits, c.CancellationToken);
        return new([new DecodedImage(w, h, rgba)]);
    }

    private static bool TryParsePair(string line, out int a, out int b)
    {
        a = 0; b = 0;
        string[] parts = line.Trim().Split(',');
        return parts.Length >= 2 && int.TryParse(parts[0], out a) && int.TryParse(parts[1], out b);
    }
}
