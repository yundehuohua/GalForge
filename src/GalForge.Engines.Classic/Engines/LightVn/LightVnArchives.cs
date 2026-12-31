// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
using System.IO.Compression;

namespace GalForge.Engines.Classic;

// LightVN MCDAT
public sealed class LightVnMcdatArchiveFormat() : ClassicArchive("archive.lightvn.mcdat", "LightVN MCDAT", "LightVN", ".mcdat")
{
    internal static readonly byte[] DefaultKey =
        "d6c5fKI3GgBWpZF3Tz6ia3kF0"u8.ToArray();

    internal static void Decrypt(byte[] data, byte[] key, int length)
    {
        if (data.Length == 0 || key.Length == 0) return;
        int decLen = length < 0 ? data.Length : Math.Min(data.Length, length);
        for (int i = 1; i < decLen; i++)
            data[data.Length - i] ^= key[i % key.Length];
        for (int i = 0; i < decLen; i++)
            data[i] ^= key[i % key.Length];
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 2 || s.Length > l.MaxIndexBytes) return false;
        try
        {
            byte[] raw = Bytes(s, 0, Math.Min(s.Length, l.MaxIndexBytes), l.MaxIndexBytes);
            Decrypt(raw, DefaultKey, -1);
            if (raw[0] != (byte)'{' || raw[^1] != (byte)'}') return false;
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch { return false; }
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        byte[] key = ParseKey(Key(c, "lightvn_key")) ?? DefaultKey;
        byte[] raw = Bytes(s, 0, s.Length, c.Limits.MaxIndexBytes, c.CancellationToken);
        Decrypt(raw, key, -1);
        var map = JsonSerializer.Deserialize<Dictionary<string, string>>(raw)
            ?? throw new InvalidDataException("Invalid MCDAT JSON index.");
        Require(map.Count > 0 && map.Count <= c.Limits.MaxEntryCount, "Invalid MCDAT entry count.");
        foreach (var (entryName, relPath) in map)
        {
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid MCDAT entry name.");
            if (c.CompanionResolver is null)
            {
                yield return new(entryName, 0, 0, UnavailableReason: "Companion resolver required for MCDAT external file.");
                continue;
            }
            string capturedRel = relPath;
            byte[] capturedKey = key;
            yield return new(entryName, 0, 0, Decode: ctx =>
            {
                var resolver = ctx.CompanionResolver ?? throw new InvalidDataException("Companion resolver unavailable.");
                var open = resolver.TryOpenCompanionAsync(capturedRel, ctx).GetAwaiter().GetResult();
                if (!open.IsSuccess) throw new FileNotFoundException($"Missing MCDAT companion: {capturedRel}");
                using var companion = open.Value;
                byte[] data = Bytes(companion, 0, companion.Length, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                Decrypt(data, capturedKey, 100);
                return data;
            });
        }
    }

    private static byte[]? ParseKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return Encoding.UTF8.GetBytes(value.Trim());
    }
}

// LightVN VNDAT (ZIP + head/tail XOR)
public sealed class LightVnVndatArchiveFormat() : ClassicArchive("archive.lightvn.vndat", "LightVN VNDAT", "LightVN", ".vndat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 22 || l.MaxProbeBytes < 4) return false;
        return Magic(s, [0x50, 0x4B, 0x03, 0x04]) || Magic(s, [0x50, 0x4B, 0x05, 0x06]);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        byte[] zipBytes = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        using var ms = new MemoryStream(zipBytes, false);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);
        var items = new List<Item>();
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name) || entry.FullName.EndsWith('/')) continue;
            Require(!entry.IsEncrypted, "Encrypted VNDAT ZIP entries are unsupported.");
            string entryName = entry.FullName.Replace('\\', '/');
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid VNDAT entry name.");
            long unpacked = entry.Length;
            string capturedFull = entry.FullName;
            items.Add(new(entryName, 0, 0, unpacked, ctx =>
            {
                using var ms2 = new MemoryStream(zipBytes, false);
                using var zip2 = new ZipArchive(ms2, ZipArchiveMode.Read, leaveOpen: false);
                ZipArchiveEntry? target = zip2.GetEntry(capturedFull);
                Require(target is not null, "VNDAT entry missing.");
                using Stream stream = target!.Open();
                int len = Size(target.Length, ctx.Limits.MaxMemoryCacheBytes);
                byte[] data = new byte[len];
                stream.ReadExactly(data);
                LightVnMcdatArchiveFormat.Decrypt(data, LightVnMcdatArchiveFormat.DefaultKey, 100);
                return data;
            }));
            Size(items.Count, c.Limits.MaxEntryCount);
        }
        return items;
    }
}
