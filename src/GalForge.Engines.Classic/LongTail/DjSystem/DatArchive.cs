// Format references (MIT): GARbro-Mod ArcFormats/DjSystem/ArcDAT.cs (morkt).
using System.Text.RegularExpressions;

namespace GalForge.Engines.Classic;

internal sealed partial class DjSystemDatArchive()
    : ClassicArchive("archive.djsystem.dat", "DJSYSTEM DAT", "DjSystem", ".dat")
{
    private static ReadOnlySpan<byte> HeaderMagic => "FILECMB-DATA-LIST-IN\n"u8;

    [GeneratedRegex(@"^(\S+)\t(\d+)\s*\t(\d+)\s*$")]
    private static partial Regex IndexEntryRegex();

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(HeaderMagic);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 32 || l.MaxProbeBytes < HeaderMagic.Length || !Magic(s, HeaderMagic))
            return false;
        return TryReadIndex(s, l, CancellationToken.None, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadIndex(s, c.Limits, c.CancellationToken, out var items), "Invalid DJSYSTEM DAT index.");
        return items;
    }

    private static bool TryReadIndex(IBinarySource s, ResourceLimits limits, CancellationToken ct, out List<Item> items)
    {
        items = [];
        long maxScan = Math.Min(s.Length, limits.MaxIndexBytes);
        if (maxScan <= HeaderMagic.Length) return false;

        long pos = HeaderMagic.Length;
        var list = new List<Item>();
        while (pos < maxScan)
        {
            ct.ThrowIfCancellationRequested();
            if (!TryReadRawLine(s, ref pos, maxScan, out byte[] lineBytes))
                return false;

            string line;
            try { line = Sjis.GetString(lineBytes).TrimEnd('\r'); }
            catch (DecoderFallbackException) { return false; }

            if (line == "LIST-END")
                break;

            var match = IndexEntryRegex().Match(line);
            if (!match.Success)
                return false;

            if (!Wave6Batch4Helper.TryNormalizeRelativePath(match.Groups[1].Value, out string entryName))
                return false;
            if (!uint.TryParse(match.Groups[2].Value, out uint start) ||
                !uint.TryParse(match.Groups[3].Value, out uint end) ||
                end < start || end > s.Length)
                return false;

            if (list.Count >= limits.MaxEntryCount)
                return false;

            long offset = start;
            long size = end - start;
            Func<OperationContext, byte[]>? decode = null;
            if (size >= 20 && Magic(s, "DJCODE NLINE-ENCODE\n"u8, offset))
            {
                decode = ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] data = Bytes(s, offset + 20, size - 20, max, ctx.CancellationToken);
                    for (int i = 0; i < data.Length; i++)
                    {
                        if ((i & 0xFFFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                        data[i] ^= 0xFF;
                    }
                    return data;
                };
            }
            else if (size >= 23 && Magic(s, "DJCODE NLINE-NO-ENCODE\n"u8, offset))
            {
                decode = ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] data = Bytes(s, offset + 23, size - 23, max, ctx.CancellationToken);
                    for (int i = 0; i < data.Length; i++)
                    {
                        if ((i & 0xFFFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                        if (data[i] == '\r' && i + 1 < data.Length && data[i + 1] == '\n')
                            i++;
                        else
                            data[i] ^= 0xFF;
                    }
                    return data;
                };
            }

            long? unpacked = decode is null ? size : null;
            list.Add(new Item(entryName, offset, size, unpacked, decode));
        }

        if (list.Count == 0) return false;
        items = list;
        return true;
    }

    private static bool TryReadRawLine(IBinarySource s, ref long pos, long maxScan, out byte[] line)
    {
        line = [];
        long start = pos;
        const int maxLineBytes = 4096;
        using var ms = new MemoryStream();
        byte[] chunk = new byte[256];
        while (pos < maxScan)
        {
            int want = (int)Math.Min(chunk.Length, Math.Min(maxScan - pos, maxLineBytes - ms.Length));
            if (want <= 0) return false;
            int read = s.ReadAt(pos, chunk.AsSpan(0, want));
            if (read <= 0) return false;
            int nl = Array.IndexOf(chunk, (byte)'\n', 0, read);
            if (nl >= 0)
            {
                ms.Write(chunk, 0, nl);
                pos += nl + 1;
                line = ms.ToArray();
                return true;
            }
            ms.Write(chunk, 0, read);
            pos += read;
        }
        if (pos > start)
        {
            line = ms.ToArray();
            return true;
        }
        return false;
    }
}
