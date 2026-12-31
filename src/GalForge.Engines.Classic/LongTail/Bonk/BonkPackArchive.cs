// Format references (MIT): GARbro-Mod ArcFormats/Bonk/ArcPACK.cs (morkt).
using System.Globalization;
using System.IO.Compression;

namespace GalForge.Engines.Classic;

internal sealed class BonkPackArchive()
    : LongTailArchive("Bonk", "PACK", ".pack")
{
    private sealed record IndexRecord(string Name, long Offset, uint Size);
    private sealed record ArchiveRecord(long Size, List<IndexRecord> Index);

    private static readonly Lazy<Dictionary<string, ArchiveRecord>> FileListMap = new(LoadFileList);

    private static Dictionary<string, ArchiveRecord> LoadFileList()
    {
        byte[] gz = Convert.FromBase64String(BonkFileListData.CompressedListBase64);
        using var ms = new MemoryStream(gz, writable: false);
        using var gzip = new GZipStream(ms, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);

        var map = new Dictionary<string, ArchiveRecord>(StringComparer.OrdinalIgnoreCase);
        List<IndexRecord>? current = null;
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            string[] parts = line.Split(',');
            if (parts.Length == 2)
            {
                current = [];
                map[parts[0]] = new ArchiveRecord(long.Parse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture), current);
            }
            else if (parts.Length == 3 && current is not null)
            {
                current.Add(new IndexRecord(
                    parts[2].Replace('\\', '/'),
                    long.Parse(parts[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                    uint.Parse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture)));
            }
        }
        return map;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        string baseName = Wave7Batch1Helper.BaseFileName(name).ToLowerInvariant();
        if (!baseName.StartsWith("data_", StringComparison.Ordinal) || !baseName.EndsWith(".pack", StringComparison.Ordinal))
            return false;
        if (!FileListMap.Value.TryGetValue(baseName, out var record))
            return false;
        return s.Length == record.Size && record.Index.Count <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        string baseName = Wave7Batch1Helper.BaseFileName(name).ToLowerInvariant();
        Require(FileListMap.Value.TryGetValue(baseName, out var record) && s.Length == record.Size,
            "Unrecognized Bonk PACK archive.");
        Size(record!.Index.Count, c.Limits.MaxEntryCount);

        var items = new List<Item>(record.Index.Count);
        foreach (var rec in record.Index)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(rec.Offset, rec.Size, s.Length);
            if (rec.Size >= 16 && Magic(s, "SLID"u8, rec.Offset))
            {
                long unpacked = s.ReadUInt32LE(rec.Offset + 4);
                long packed = s.ReadUInt32LE(rec.Offset + 8);
                int frameSize = s.ReadUInt16LE(rec.Offset + 0x0C);
                items.Add(new Item(rec.Name, rec.Offset, rec.Size, unpacked, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    Require(frameSize >= 0x100 && frameSize <= 0x10000 && (frameSize & (frameSize - 1)) == 0,
                        "Invalid Bonk SLID frame size.");
                    Require(16L + packed <= rec.Size, "Invalid Bonk SLID packed size.");
                    int outLen = Size(unpacked, max);
                    byte[] input = Bytes(s, rec.Offset + 16, packed, max, ctx.CancellationToken);
                    return UnpackSlid(input, outLen, frameSize, ctx.CancellationToken);
                }));
            }
            else
            {
                items.Add(new Item(rec.Name, rec.Offset, rec.Size));
            }
        }
        return items;
    }

    private static byte[] UnpackSlid(byte[] input, int unpackedSize, int frameSize, CancellationToken ct)
    {
        byte[] frame = new byte[frameSize];
        byte[] output = new byte[unpackedSize];
        int mask = frameSize - 1;
        int framePos = (frameSize - 0x12) & mask;
        int src = 0, dst = 0;
        while (src < input.Length && dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int ctl = input[src++];
            for (int bit = 1; bit != 0x100 && src < input.Length && dst < output.Length; bit <<= 1)
            {
                if ((ctl & bit) != 0)
                {
                    byte b = input[src++];
                    frame[framePos] = b;
                    framePos = (framePos + 1) & mask;
                    output[dst++] = b;
                }
                else
                {
                    if (src + 1 >= input.Length) return output;
                    int lo = input[src++];
                    int hi = input[src++];
                    int back = ((hi & 0xF0) << 4) | lo;
                    int count = Math.Min((hi & 0x0F) + 3, output.Length - dst);
                    for (int k = 0; k < count; k++)
                    {
                        byte b = frame[back & mask];
                        back++;
                        frame[framePos] = b;
                        framePos = (framePos + 1) & mask;
                        output[dst++] = b;
                    }
                }
            }
        }
        return output;
    }
}
