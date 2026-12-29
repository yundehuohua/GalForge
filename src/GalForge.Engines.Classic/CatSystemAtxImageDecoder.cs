using System.Globalization;
using System.IO.Compression;

namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room CatSystem2 Unity ATX atlas texture decoder.
/// Reconstructs multi-block images from an unencrypted ZIP containing atlas.json
/// and tex{N}.png/.webp/.jpg atlas sheets, preserving block offsets and canvas metadata.
/// </summary>
public sealed class CatSystemAtxImageDecoder()
    : ClassicImage("image.catsystem.atx", "CatSystem2 ATX Atlas", "CatSystem2", ".atx")
{
    private const int LocalHeaderSize = 30;
    private const int MaxFirstEntryNameBytes = 256;
    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
        => MatchesAtxHeader(name, s, limits);

    internal static bool MatchesAtxHeader(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Path.GetExtension(name).Equals(".atx", StringComparison.OrdinalIgnoreCase))
            return false;
        if (s.Length < LocalHeaderSize || limits.MaxProbeBytes < LocalHeaderSize)
            return false;
        if (s.ReadUInt32LE(0) != 0x04034b50)
            return false;

        Span<byte> header = stackalloc byte[LocalHeaderSize];
        s.ReadExactlyAt(0, header);
        int nameLen = U16(header, 26);
        if (nameLen > 0 && nameLen <= MaxFirstEntryNameBytes &&
            LocalHeaderSize + nameLen <= s.Length &&
            LocalHeaderSize + nameLen <= limits.MaxProbeBytes)
        {
            Span<byte> nameBytes = stackalloc byte[nameLen];
            s.ReadExactlyAt(LocalHeaderSize, nameBytes);
            string firstEntry = DecodeEntryName(nameBytes);
            string leaf = LeafName(firstEntry);
            if (IsKnownAtxLeaf(leaf))
                return true;
        }

        // Fallback: inspect EOCD/central directory when first ZIP entry has an unexpected name.
        if (s.Length > limits.MaxMemoryCacheBytes)
            return false;
        try
        {
            return CentralDirectoryHasAtlasJson(s, limits);
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or IOException or ArgumentException)
        {
            return false;
        }
    }

    private static bool IsKnownAtxLeaf(string leaf) =>
        leaf.Equals("atlas.json", StringComparison.OrdinalIgnoreCase) ||
        leaf.Equals("atlas.pb", StringComparison.OrdinalIgnoreCase) ||
        leaf.Equals("layout.json", StringComparison.OrdinalIgnoreCase) ||
        IsTextureName(leaf, out _);

    private static bool IsTextureName(string leaf, out int texNo)
    {
        texNo = 0;
        if (!leaf.StartsWith("tex", StringComparison.OrdinalIgnoreCase))
            return false;
        string ext = Path.GetExtension(leaf);
        if (!ext.Equals(".png", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".webp", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".gif", StringComparison.OrdinalIgnoreCase))
            return false;

        ReadOnlySpan<char> stem = leaf.AsSpan(3, leaf.Length - 3 - ext.Length);
        if (stem.IsEmpty)
            return false;
        foreach (char ch in stem)
        {
            if (ch is < '0' or > '9')
                return false;
        }
        return int.TryParse(stem, NumberStyles.None, CultureInfo.InvariantCulture, out texNo);
    }

    private static bool CentralDirectoryHasAtlasJson(IBinarySource s, ResourceLimits limits)
    {
        int tailLen = (int)Math.Min(65557, s.Length);
        if (tailLen < 22)
            return false;
        byte[] tail = Bytes(s, s.Length - tailLen, tailLen, limits.MaxMemoryCacheBytes);
        for (int i = tailLen - 22; i >= 0; i--)
        {
            if (tail[i] != 0x50 || U32(tail, i) != 0x06054b50)
                continue;
            if (i + 22 + U16(tail, i + 20) != tailLen)
                continue;
            int count = U16(tail, i + 10);
            long cdSize = U32(tail, i + 12);
            long cdOffset = U32(tail, i + 16);
            if (count <= 0 || cdSize <= 0 || cdOffset < 0 || cdOffset + cdSize > s.Length - tailLen + i)
                continue;
            byte[] cd = Bytes(s, cdOffset, cdSize, limits.MaxIndexBytes);
            int p = 0;
            int checkedCount = Math.Min(count, limits.MaxEntryCount);
            for (int e = 0; e < checkedCount && p + 46 <= cd.Length; e++)
            {
                if (U32(cd, p) != 0x02014b50)
                    return false;
                int n = U16(cd, p + 28);
                int extra = U16(cd, p + 30);
                int comment = U16(cd, p + 32);
                int next = p + 46 + n + extra + comment;
                if (next > cd.Length)
                    return false;
                if (n > 0)
                {
                    string entryName = DecodeEntryName(cd.AsSpan(p + 46, n));
                    if (LeafName(entryName).Equals("atlas.json", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                p = next;
            }
            return false;
        }
        return false;
    }

    private static string DecodeEntryName(ReadOnlySpan<byte> bytes)
    {
        try { return Utf8.GetString(bytes); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(bytes); }
    }

    private static string LeafName(string entryPath)
    {
        int slash = entryPath.LastIndexOfAny(['/', '\\']);
        return slash >= 0 ? entryPath[(slash + 1)..] : entryPath;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] zipBytes = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        using var ms = new MemoryStream(zipBytes, writable: false);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        Size(zip.Entries.Count, c.Limits.MaxEntryCount);

        ZipArchiveEntry? atlasEntry = null;
        var texEntries = new Dictionary<int, ZipArchiveEntry>();
        foreach (var entry in zip.Entries)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                continue;
            string leaf = LeafName(entry.FullName);
            if (entry.FullName.Equals("atlas.json", StringComparison.OrdinalIgnoreCase))
            {
                atlasEntry = entry;
            }
            else if (atlasEntry is null && leaf.Equals("atlas.json", StringComparison.OrdinalIgnoreCase))
            {
                atlasEntry = entry;
            }
            else if (IsTextureName(leaf, out int texNo))
            {
                texEntries.TryAdd(texNo, entry);
            }
        }

        Require(atlasEntry is not null, "ATX archive does not contain atlas.json.");

        long jsonBudget = Math.Min(c.Limits.MaxMetadataBytes, c.Limits.MaxMemoryCacheBytes);
        byte[] jsonBytes = ReadBoundedEntry(atlasEntry!, jsonBudget, c.CancellationToken);
        ReadOnlyMemory<byte> jsonMemory = jsonBytes.Length >= 3 && jsonBytes.AsSpan(0, 3).SequenceEqual(Utf8Bom)
            ? jsonBytes.AsMemory(3)
            : jsonBytes.AsMemory();

        using var doc = JsonDocument.Parse(jsonMemory);
        var root = doc.RootElement;
        Require(root.ValueKind == JsonValueKind.Object, "ATX atlas.json root must be an object.");

        int? canvasWidth = null;
        int? canvasHeight = null;
        if (root.TryGetProperty("Canvas", out var canvasElem) && canvasElem.ValueKind == JsonValueKind.Object)
        {
            int cw = RoundInt(canvasElem, "Width", 0);
            int ch = RoundInt(canvasElem, "Height", 0);
            if (cw > 0 && ch > 0)
            {
                Size(Math.Max(cw, ch), c.Limits.MaxImageDimension);
                canvasWidth = cw;
                canvasHeight = ch;
            }
        }

        Require(root.TryGetProperty("Block", out var blocksElem) && blocksElem.ValueKind == JsonValueKind.Array,
            "ATX atlas.json does not contain a Block array.");
        int blockCount = blocksElem.GetArrayLength();
        Require(blockCount > 0, "ATX atlas.json contains no blocks.");
        Size(blockCount, c.Limits.MaxEntryCount);

        var filenameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var filenameIdCounts = new Dictionary<(string Name, string Id), int>(FilenameIdComparer.Instance);
        foreach (var block in blocksElem.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object)
                continue;
            string? fn = ReadString(block, "filename");
            if (!string.IsNullOrWhiteSpace(fn))
            {
                filenameCounts[fn] = filenameCounts.GetValueOrDefault(fn) + 1;
                string? idStr = ReadIdString(block);
                if (idStr is not null)
                {
                    var key = (fn, idStr);
                    filenameIdCounts[key] = filenameIdCounts.GetValueOrDefault(key) + 1;
                }
            }
        }

        var decodedTextures = new Dictionary<int, (int Width, int Height, byte[] Rgba)>();
        long textureBudget = Math.Max(c.Limits.MaxMemoryCacheBytes, c.Limits.MaxDecodedImageBytes);
        long usedTextureBytes = 0;

        (int Width, int Height, byte[] Rgba) GetTexture(int texNo)
        {
            if (decodedTextures.TryGetValue(texNo, out var cached))
                return cached;
            Require(texEntries.TryGetValue(texNo, out var texEntry), $"Missing ATX texture tex{texNo}.");
            byte[] texBytes = ReadBoundedEntry(texEntry!, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            var decoded = SkiaImageRgba.Decode(texBytes, c.Limits, c.CancellationToken);
            usedTextureBytes = checked(usedTextureBytes + decoded.Rgba.Length);
            if (usedTextureBytes > textureBudget)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "ATX texture cache exceeds memory budget.");
            decodedTextures[texNo] = decoded;
            return decoded;
        }

        var images = new List<DecodedImage>(blockCount);
        try
        {
            long usedDecodedBytes = 0;
            int blockIndex = 0;
            foreach (var block in blocksElem.EnumerateArray())
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                Require(block.ValueKind == JsonValueKind.Object, "ATX block entry must be an object.");

                int width = RoundInt(block, "width", 0);
                int height = RoundInt(block, "height", 0);
                bool hasMesh = block.TryGetProperty("Mesh", out var meshElem) && meshElem.ValueKind == JsonValueKind.Array;
                int meshCount = hasMesh ? meshElem.GetArrayLength() : 0;

                if (width <= 0 || height <= 0)
                {
                    Require(meshCount == 0, "Invalid ATX block dimensions.");
                    blockIndex++;
                    continue;
                }

                int byteLen = Pixels(width, height, c.Limits, usedDecodedBytes);
                byte[] dst = new byte[byteLen];

                if (hasMesh)
                {
                    int dstStride = checked(width * 4);
                    foreach (var mesh in meshElem.EnumerateArray())
                    {
                        c.CancellationToken.ThrowIfCancellationRequested();
                        Require(mesh.ValueKind == JsonValueKind.Object, "ATX mesh entry must be an object.");

                        int mw = RoundInt(mesh, "width", 0);
                        int mh = RoundInt(mesh, "height", 0);
                        if (mw <= 0 || mh <= 0)
                            continue;

                        int texNo = RoundInt(mesh, "texNo", 0);
                        int vx = RoundInt(mesh, "viewX", 0);
                        int vy = RoundInt(mesh, "viewY", 0);
                        int dx = RoundInt(mesh, "srcOffsetX", 0);
                        int dy = RoundInt(mesh, "srcOffsetY", 0);

                        var tex = GetTexture(texNo);
                        Require(vx >= 0 && vy >= 0 && dx >= 0 && dy >= 0 &&
                                (long)vx + mw <= tex.Width && (long)vy + mh <= tex.Height &&
                                (long)dx + mw <= width && (long)dy + mh <= height,
                            "ATX mesh coordinates exceed texture or block bounds.");

                        int rowBytes = checked(mw * 4);
                        int srcStride = checked(tex.Width * 4);
                        int srcBase = vx * 4;
                        int dstBase = dx * 4;
                        for (int row = 0; row < mh; row++)
                        {
                            Buffer.BlockCopy(
                                tex.Rgba, (vy + row) * srcStride + srcBase,
                                dst, (dy + row) * dstStride + dstBase,
                                rowBytes);
                        }
                    }
                }

                string? filename = ReadString(block, "filename");
                string? filenameOld = ReadString(block, "filenameOld");
                string? idStr = ReadIdString(block);
                string layerName = ResolveLayerName(name, blockCount, blockIndex, filename, filenameOld, idStr,
                    filenameCounts, filenameIdCounts);

                var meta = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["atx.block"] = blockIndex.ToString(CultureInfo.InvariantCulture)
                };
                if (!string.IsNullOrWhiteSpace(filename)) meta["atx.filename"] = filename;
                if (!string.IsNullOrWhiteSpace(filenameOld)) meta["atx.filenameOld"] = filenameOld;
                if (ReadString(block, "blend") is { Length: > 0 } blend) meta["atx.blend"] = blend;
                if (idStr is not null) meta["atx.id"] = idStr;
                if (TryReadNumberString(block, "priority", out string? priority)) meta["atx.priority"] = priority;
                if (TryReadNumberString(block, "anchorX", out string? anchorX)) meta["atx.anchorX"] = anchorX;
                if (TryReadNumberString(block, "anchorY", out string? anchorY)) meta["atx.anchorY"] = anchorY;

                int offsetX = RoundInt(block, "offsetX", 0);
                int offsetY = RoundInt(block, "offsetY", 0);
                images.Add(new DecodedImage(width, height, dst, metadata: meta)
                {
                    Name = layerName,
                    OffsetX = offsetX,
                    OffsetY = offsetY,
                    CanvasWidth = canvasWidth,
                    CanvasHeight = canvasHeight
                });
                usedDecodedBytes = checked(usedDecodedBytes + dst.Length);
                blockIndex++;
            }

            Require(images.Count > 0, "ATX atlas contains no decodable image blocks.");
            var setMeta = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["atx.blockCount"] = images.Count.ToString(CultureInfo.InvariantCulture)
            };
            return ValueTask.FromResult(new DecodedImageSet(images, setMeta)
            {
                CanvasWidth = canvasWidth,
                CanvasHeight = canvasHeight
            });
        }
        catch
        {
            foreach (var img in images)
                img.Dispose();
            throw;
        }
    }

    private static string ResolveLayerName(
        string virtualName,
        int blockCount,
        int blockIndex,
        string? filename,
        string? filenameOld,
        string? idStr,
        Dictionary<string, int> filenameCounts,
        Dictionary<(string Name, string Id), int> filenameIdCounts)
    {
        if (blockCount == 1)
        {
            if (!string.IsNullOrWhiteSpace(filename)) return filename;
            if (!string.IsNullOrWhiteSpace(filenameOld)) return filenameOld;
            string stem = Path.GetFileNameWithoutExtension(virtualName);
            return string.IsNullOrWhiteSpace(stem) ? $"block-{blockIndex}" : stem;
        }

        if (!string.IsNullOrWhiteSpace(filename))
        {
            if (filenameCounts.GetValueOrDefault(filename) == 1)
                return filename;
            if (idStr is not null && filenameIdCounts.GetValueOrDefault((filename, idStr)) == 1)
                return $"{filename}_{idStr}";
            return $"{filename}_{blockIndex}";
        }

        if (!string.IsNullOrWhiteSpace(filenameOld))
            return $"{filenameOld}_{blockIndex}";

        return $"block-{blockIndex}";
    }

    private static byte[] ReadBoundedEntry(ZipArchiveEntry entry, long maxBytes, CancellationToken ct)
    {
        if (entry.Length > maxBytes)
            throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, $"ATX entry '{entry.FullName}' exceeds size budget.");

        using var input = entry.Open();
        using var ms = new MemoryStream(entry.Length > 0 && entry.Length <= int.MaxValue ? (int)entry.Length : 0);
        byte[] buffer = new byte[65536];
        long total = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int read = input.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            total += read;
            if (total > maxBytes)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, $"ATX entry '{entry.FullName}' exceeds size budget.");
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    private static int RoundInt(JsonElement obj, string property, int defaultValue)
    {
        if (!obj.TryGetProperty(property, out var elem))
            return defaultValue;
        Require(elem.ValueKind == JsonValueKind.Number, $"ATX field '{property}' must be numeric.");
        double val = elem.GetDouble();
        Require(double.IsFinite(val) && val is >= int.MinValue and <= int.MaxValue,
            $"ATX field '{property}' is out of range.");
        return (int)Math.Round(val, MidpointRounding.AwayFromZero);
    }

    private static string? ReadString(JsonElement obj, string property) =>
        obj.TryGetProperty(property, out var elem) && elem.ValueKind == JsonValueKind.String
            ? elem.GetString()
            : null;

    private static string? ReadIdString(JsonElement obj)
    {
        if (!obj.TryGetProperty("id", out var elem))
            return null;
        return elem.ValueKind switch
        {
            JsonValueKind.Number when elem.TryGetInt64(out long l) => l.ToString(CultureInfo.InvariantCulture),
            JsonValueKind.Number => elem.GetDouble().ToString("G", CultureInfo.InvariantCulture),
            JsonValueKind.String => elem.GetString(),
            _ => null
        };
    }

    private static bool TryReadNumberString(JsonElement obj, string property, out string text)
    {
        text = string.Empty;
        if (!obj.TryGetProperty(property, out var elem) || elem.ValueKind != JsonValueKind.Number)
            return false;
        text = elem.TryGetInt64(out long l)
            ? l.ToString(CultureInfo.InvariantCulture)
            : elem.GetDouble().ToString("G", CultureInfo.InvariantCulture);
        return true;
    }

    private sealed class FilenameIdComparer : IEqualityComparer<(string Name, string Id)>
    {
        public static readonly FilenameIdComparer Instance = new();

        public bool Equals((string Name, string Id) x, (string Name, string Id) y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.Name, y.Name) &&
            StringComparer.OrdinalIgnoreCase.Equals(x.Id, y.Id);

        public int GetHashCode((string Name, string Id) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Id));
    }
}
