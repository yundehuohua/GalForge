// Format reference (MIT): GARbro-Mod ArcFormats/Ads/ArcPAC.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class AdsPacArchive()
    : ClassicArchive("archive.ads.pac", "Ads PAC", "Ads", ".pac")
{
    private const int NameFieldLen = 0x104;
    private const int MaxDepth = 64;

    private static bool TryReadItems(IBinarySource s, ResourceLimits l, CancellationToken ct, out List<Item> items)
    {
        items = [];
        if (!LongTailProbe.Possible(s, l, 0x110)) return false;
        long indexSize = s.ReadUInt32LE(0);
        if (indexSize < 0x110 || indexSize >= s.Length || indexSize > l.MaxIndexBytes)
            return false;

        byte[] index = s.ReadBytesAt(0, (int)indexSize);
        var visited = new HashSet<uint>();
        var list = new List<Item>();
        if (!ReadDir(s, index, indexSize, 4, string.Empty, 0, visited, list, l, ct))
            return false;
        if (list.Count == 0) return false;
        items = list;
        return true;
    }

    private static bool ReadDir(
        IBinarySource s, byte[] index, long indexSize, uint dirOffset, string dirName, int depth,
        HashSet<uint> visited, List<Item> items, ResourceLimits l, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (depth > MaxDepth || !visited.Add(dirOffset)) return false;
        long pos = dirOffset;
        if (pos + 8 > index.Length) return false;
        int dirCount = I32(index, (int)pos);
        int fileCount = I32(index, (int)pos + 4);
        pos += 8;
        if (dirCount is < 0 or > 0x200 || fileCount is < 0 or > 0x40000)
            return false;

        if (dirName.Length == 0)
        {
            if (!TryReadXorName(index, ref pos, out string rootName) || string.IsNullOrWhiteSpace(rootName))
                return false;
        }

        if (items.Count + (long)fileCount > l.MaxEntryCount) return false;
        for (int i = 0; i < fileCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (!TryReadXorName(index, ref pos, out string rawName))
                return false;
            string combined = dirName.Length > 0 ? $"{dirName}/{rawName}" : rawName;
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(combined, out string path))
                return false;
            if (pos + 12 > index.Length) return false;
            long size = U32(index, (int)pos);
            long offset = U32(index, (int)pos + 4);
            int method = I32(index, (int)pos + 8);
            pos += 12;
            if (offset < indexSize || offset > s.Length - size || method is not (0 or 1))
                return false;

            if (method == 0)
            {
                items.Add(new Item(path, offset, size, size));
            }
            else
            {
                items.Add(new Item(path, offset, size, size, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] packed = Bytes(s, offset, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return UnpackRle(packed, max, ctx.CancellationToken);
                }, SkipOpenIntegrityCheck: true));
            }
        }

        for (int i = 0; i < dirCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (pos + 4 > index.Length) return false;
            uint subOffset = U32(index, (int)pos);
            pos += 4;
            if (subOffset >= index.Length) return false;
            if (!TryReadXorName(index, ref pos, out string subName) || string.IsNullOrWhiteSpace(subName))
                return false;
            string nextDir = dirName.Length > 0 ? $"{dirName}/{subName}" : subName;
            if (!ReadDir(s, index, indexSize, subOffset, nextDir, depth + 1, visited, items, l, ct))
                return false;
        }
        return true;
    }

    private static bool TryReadXorName(byte[] index, ref long pos, out string result)
    {
        result = string.Empty;
        if (pos + NameFieldLen > index.Length) return false;
        Span<byte> buf = stackalloc byte[NameFieldLen];
        index.AsSpan((int)pos, NameFieldLen).CopyTo(buf);
        pos += NameFieldLen;
        int end = 0;
        while (end < NameFieldLen && buf[end] != 0)
        {
            buf[end] ^= 0xFF;
            end++;
        }
        if (end == 0) return false;
        try
        {
            result = Sjis.GetString(buf[..end]);
            return Wave7Batch1Helper.IsCleanName(result);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static byte[] UnpackRle(ReadOnlySpan<byte> input, long maxBytes, CancellationToken ct)
    {
        Span<byte> chunk = stackalloc byte[3];
        int chunkSize = 3;
        using var output = new MemoryStream();
        int src = 0;
        long total = 0;

        while (src < input.Length)
        {
            if ((total & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            byte ctl = input[src++];
            if (ctl != 0)
            {
                Require(src + 4 <= input.Length, "Truncated Ads RLE repeat count.");
                int count = I32(input, src) - 1;
                src += 4;
                Require(count >= 0, "Invalid Ads RLE repeat count.");
                long add = checked((long)count * chunkSize);
                total = checked(total + add);
                if (total > maxBytes || total > Array.MaxLength)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Ads RLE output exceeds limit.");
                for (int i = 0; i < count; i++)
                    output.Write(chunk[..chunkSize]);
            }
            else
            {
                int avail = Math.Min(3, input.Length - src);
                if (avail == 0) break;
                chunkSize = avail;
                input.Slice(src, chunkSize).CopyTo(chunk);
                src += chunkSize;
                total = checked(total + chunkSize);
                if (total > maxBytes || total > Array.MaxLength)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Ads RLE output exceeds limit.");
                output.Write(chunk[..chunkSize]);
            }
        }
        return output.ToArray();
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        Extension(name) && TryReadItems(s, l, CancellationToken.None, out _);

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadItems(s, c.Limits, c.CancellationToken, out var items), "Invalid Ads PAC archive.");
        return items;
    }
}
