using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Parameters;

namespace GalForge.Engines.Classic;

internal static class Wave1Schemes
{
    internal sealed record PazKeyPair(byte[] IndexKey, byte[]? DataKey);

    internal sealed record PazSchemeData(
        int Id,
        string[] Titles,
        int Version,
        bool MovKeyIs2D,
        Dictionary<string, PazKeyPair> ArcKeys,
        Dictionary<string, string> TypeKeys)
    {
        internal string GetTypePassword(string name, bool isAudio)
        {
            string? password = null;
            if (name.Contains('.'))
            {
                if (name.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                    TypeKeys.TryGetValue("png", out password);
                else if (name.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase) || isAudio)
                    TypeKeys.TryGetValue("ogg", out password);
                else if (name.EndsWith(".sc", StringComparison.OrdinalIgnoreCase))
                    TypeKeys.TryGetValue("sc", out password);
                else if (name.EndsWith(".avi", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".mpg", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".mpeg", StringComparison.OrdinalIgnoreCase))
                    TypeKeys.TryGetValue("avi", out password);
            }
            else if (isAudio)
            {
                TypeKeys.TryGetValue("ogg", out password);
            }
            return password ?? string.Empty;
        }
    }

    internal sealed record PazCatalog(
        HashSet<string> Prefixes,
        Dictionary<uint, int> KnownSchemes,
        PazSchemeData[] Schemes);

    internal sealed record LibpSchemeData(
        string Title,
        bool IsCfi,
        int Align,
        byte[] Key,
        uint[]? RotateKey);

    internal sealed record LibpCatalog(
        HashSet<string> Prefixes,
        LibpSchemeData[] KnownSchemes);

    internal sealed record NonColorSchemeData(
        string Key,
        string Title,
        bool IsCrc32,
        ulong Hash,
        bool LowCaseNames,
        bool IgnoreScriptKey,
        bool AllowSmallerUnpacked = false);

    private static readonly Lazy<JsonElement> Catalog = new(() =>
    {
        using var stream = typeof(MinoriPazArchiveFormat).Assembly.GetManifestResourceStream("GalForge.Wave1Schemes.json");
        if (stream is null) return default;
        using var document = JsonDocument.Parse(stream);
        return document.RootElement.Clone();
    });

    internal static readonly Lazy<PazCatalog> Paz = new(LoadPaz);
    internal static readonly Lazy<LibpCatalog> Libp = new(LoadLibp);
    internal static readonly Lazy<Dictionary<string, byte[]>> QlieKnownKeys = new(LoadQlieKeys);
    internal static readonly Lazy<NonColorSchemeData[]> NonColorSchemes = new(LoadNonColorSchemes);

    private static HashSet<string> ReadPrefixes(JsonElement node)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (node.TryGetProperty("prefixes", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var value in arr.EnumerateArray())
                if (value.GetString() is { Length: > 0 } prefix)
                    result.Add(prefix);
        return result;
    }

    private static PazCatalog LoadPaz()
    {
        var prefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var known = new Dictionary<uint, int>();
        var schemes = new List<PazSchemeData>();
        if (Catalog.Value.ValueKind != JsonValueKind.Object || !Catalog.Value.TryGetProperty("PAZ", out var paz))
            return new(prefixes, known, []);

        prefixes = ReadPrefixes(paz);
        if (paz.TryGetProperty("knownSchemes", out var ks) && ks.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in ks.EnumerateObject())
            {
                if (prop.Name.Length == 8 && prop.Value.TryGetInt32(out int id))
                {
                    byte[] raw = Convert.FromHexString(prop.Name);
                    known[BinaryPrimitives.ReadUInt32LittleEndian(raw)] = id;
                }
            }
        }
        if (paz.TryGetProperty("schemes", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                int id = item.GetProperty("id").GetInt32();
                int version = item.GetProperty("version").GetInt32();
                bool mov2d = item.TryGetProperty("movKeyIs2D", out var m) && m.GetBoolean();
                var titles = new List<string>();
                if (item.TryGetProperty("titles", out var ts) && ts.ValueKind == JsonValueKind.Array)
                    foreach (var t in ts.EnumerateArray())
                        if (t.GetString() is { Length: > 0 } s) titles.Add(s);

                var arcKeys = new Dictionary<string, PazKeyPair>(StringComparer.OrdinalIgnoreCase);
                if (item.TryGetProperty("arcKeys", out var aks) && aks.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in aks.EnumerateObject())
                    {
                        if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                        string? idxHex = prop.Value.TryGetProperty("index", out var ix) ? ix.GetString() : null;
                        if (string.IsNullOrEmpty(idxHex)) continue;
                        string? dataHex = prop.Value.TryGetProperty("data", out var dx) && dx.ValueKind == JsonValueKind.String
                            ? dx.GetString() : null;
                        arcKeys[prop.Name.ToLowerInvariant()] = new(
                            Convert.FromHexString(idxHex),
                            string.IsNullOrEmpty(dataHex) ? null : Convert.FromHexString(dataHex));
                    }
                }

                var typeKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (item.TryGetProperty("typeKeys", out var tks) && tks.ValueKind == JsonValueKind.Object)
                    foreach (var prop in tks.EnumerateObject())
                        if (prop.Value.GetString() is { Length: > 0 } pw)
                            typeKeys[prop.Name.ToLowerInvariant()] = pw;

                schemes.Add(new(id, [.. titles], version, mov2d, arcKeys, typeKeys));
            }
        }
        return new(prefixes, known, [.. schemes]);
    }

    private static LibpCatalog LoadLibp()
    {
        var prefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var schemes = new List<LibpSchemeData>();
        if (Catalog.Value.ValueKind != JsonValueKind.Object || !Catalog.Value.TryGetProperty("LIBP", out var libp))
            return new(prefixes, []);

        prefixes = ReadPrefixes(libp);
        if (libp.TryGetProperty("knownSchemes", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                string title = item.GetProperty("title").GetString() ?? string.Empty;
                string type = item.GetProperty("type").GetString() ?? string.Empty;
                int align = item.TryGetProperty("align", out var al) ? al.GetInt32() : 0x1000;
                if (align <= 0) align = 0x1000;
                string? keyHex = item.GetProperty("key").GetString();
                if (string.IsNullOrEmpty(keyHex)) continue;
                byte[] key = Convert.FromHexString(keyHex);
                if (string.Equals(type, "cfi", StringComparison.OrdinalIgnoreCase))
                {
                    if (key.Length != 32 || !item.TryGetProperty("rotateKey", out var rk) || rk.GetArrayLength() != 4)
                        continue;
                    uint[] rot = new uint[4];
                    int i = 0;
                    foreach (var v in rk.EnumerateArray()) rot[i++] = v.GetUInt32();
                    schemes.Add(new(title, true, align, key, rot));
                }
                else if (string.Equals(type, "camellia", StringComparison.OrdinalIgnoreCase) && key.Length == 16)
                {
                    schemes.Add(new(title, false, align, key, null));
                }
            }
        }
        return new(prefixes, [.. schemes]);
    }

    private static Dictionary<string, byte[]> LoadQlieKeys()
    {
        var dict = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        if (Catalog.Value.ValueKind != JsonValueKind.Object
            || !Catalog.Value.TryGetProperty("PACK/QLIE", out var node)
            || !node.TryGetProperty("knownKeys", out var keys)
            || keys.ValueKind != JsonValueKind.Object)
            return dict;
        foreach (var prop in keys.EnumerateObject())
            if (prop.Value.GetString() is { Length: > 0 } hex)
                dict[prop.Name] = Convert.FromHexString(hex);
        return dict;
    }

    private static NonColorSchemeData[] LoadNonColorSchemes()
    {
        var result = new List<NonColorSchemeData>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Catalog.Value.ValueKind != JsonValueKind.Object) return [];
        foreach (string tag in new[] { "ACV", "ARC/noncolor", "DAT/MINATO" })
        {
            if (!Catalog.Value.TryGetProperty(tag, out var node)
                || !node.TryGetProperty("knownSchemes", out var ks)
                || ks.ValueKind != JsonValueKind.Object)
                continue;
            foreach (var prop in ks.EnumerateObject())
            {
                if (!seen.Add(prop.Name) || prop.Value.ValueKind != JsonValueKind.Object) continue;
                string type = prop.Value.TryGetProperty("type", out var tp) ? tp.GetString() ?? "crc64" : "crc64";
                string title = prop.Value.TryGetProperty("title", out var tt) ? tt.GetString() ?? string.Empty : string.Empty;
                string? hashHex = prop.Value.TryGetProperty("hash", out var hh) ? hh.GetString() : null;
                if (string.IsNullOrEmpty(hashHex) || !ulong.TryParse(hashHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong hash))
                    continue;
                bool low = prop.Value.TryGetProperty("lowCaseNames", out var lc) && lc.GetBoolean();
                bool ign = prop.Value.TryGetProperty("ignoreScriptKey", out var ig) && ig.GetBoolean();
                bool smaller = prop.Value.TryGetProperty("allowSmallerUnpacked", out var su) && su.GetBoolean();
                result.Add(new(prop.Name, title, string.Equals(type, "crc32", StringComparison.OrdinalIgnoreCase), hash, low, ign, smaller));
            }
        }
        return [.. result];
    }

    internal static bool IsProtectedPaz(IBinarySource source)
    {
        if (source.Length < 4) return false;
        var prefix = source.ReadBytesAt(0, 4);
        if (Paz.Value.Prefixes.Contains(Convert.ToHexString(prefix))) return true;
        return Paz.Value.KnownSchemes.ContainsKey(BinaryPrimitives.ReadUInt32LittleEndian(prefix));
    }

    internal static bool IsProtectedLibp(IBinarySource source) =>
        source.Length >= 5 && Libp.Value.Prefixes.Contains(Convert.ToHexString(source.ReadBytesAt(0, 5)));
}

public sealed class FuyinPakArchiveFormat() : ClassicArchive("archive.fuyin.pak", "FUYINPAK", "Fuyin", ".paz")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("FUYINPAK"u8);

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 8 && source.Length >= 24 && Magic(source, "FUYINPAK"u8);

    protected override IEnumerable<Item> Index(string name, IBinarySource source, OperationContext context)
    {
        long data = source.ReadInt64LE(8);
        long table = source.ReadUInt32LE(16);
        long length = source.ReadUInt32LE(20);
        Require(data >= 24 && table > data && length > 0 && length % 20 == 0 && table + length == source.Length);
        int count = Size(length / 20, context.Limits.MaxEntryCount);
        var records = Bytes(source, table, length, context.Limits.MaxIndexBytes);
        long firstName = U32(records, 0);
        Require(firstName >= data && firstName < table);
        Size(length + table - firstName, context.Limits.MaxIndexBytes);
        var names = Bytes(source, firstName, table - firstName, context.Limits.MaxMetadataBytes);
        long remaining = context.Limits.MaxMetadataBytes;
        for (int i = 0; i < count; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            int p = i * 20;
            long start = U32(records, p) - firstName;
            int n = Size(U32(records, p + 4), remaining);
            Bounds(start, n, names.Length);
            Require(n > 1 && names.AsSpan((int)start, n).IndexOf((byte)0) == n - 1);
            string path = Sjis.GetString(names, (int)start, n - 1);
            remaining -= n;
            long offset = U32(records, p + 8);
            uint stored = U32(records, p + 12);
            uint original = U32(records, p + 16);
            Require(offset >= data);
            Bounds(offset, stored, firstName);
            yield return new(path, offset, stored, original,
                UnavailableReason: stored == original ? null : "Unsupported compressed FUYINPAK entry.");
        }
    }
}

// Minori Musica PAZ archive (plain & Blowfish/RC4 encrypted, multi-volume .pazA..Z).
// Reference: MIT GARbro-Mod (ArcFormats/Musica/ArcPAZ.cs, Blowfish.cs, RC4.cs).
public sealed class MinoriPazArchiveFormat() : ClassicFormat("archive.minori.paz", "Minori PAZ", "Minori", ".paz"),
    IArchiveFormat
{
    private static readonly HashSet<string> AudioPazNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "bgm", "se", "voice", "pmbgm", "pmse", "pmvoice"
    };

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private sealed record Entry(string Path, long Offset, uint Size, uint Original, uint Aligned, bool Packed, byte[]? Key);

    private sealed record ParsedDirectory(
        Entry[] Entries,
        long RequiredLength,
        byte XorKey,
        int Version,
        byte[]? DataKey,
        bool IsVideo,
        bool MovKeyIs2D,
        byte[]? VideoKey,
        string? SchemeTitle);

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
    {
        if (!Extension(name) || source.Length < 36 || limits.MaxProbeBytes < 8 || Magic(source, "FUYINPAK"u8))
            return false;
        if (HasProtection(name, source)) return source.Length > 36;
        uint length = source.ReadUInt32LE(0);
        uint count = source.ReadUInt32LE(4);
        if (length >= 32 && length % 8 == 0 && length + 4L <= source.Length
            && count > 0 && count * 26L + 4 <= length)
            return true;
        // Also match encrypted PAZ archives whose 4-byte game signature is not in Prefixes
        // (e.g. localized/unlisted titles) when the v1/v2 index header at +0x20 is well-formed.
        return TryReadEncryptedIndexHeader(source, 0x20, out uint encSize, out _)
            && encSize >= 32 && 0x24L + encSize <= source.Length;
    }

    protected override bool HasProtection(string name, IBinarySource source)
    {
        if (Wave1Schemes.IsProtectedPaz(source)) return true;
        if (source.Length < 36) return false;
        uint length = source.ReadUInt32LE(0);
        uint count = source.ReadUInt32LE(4);
        bool isPlain = length >= 32 && length % 8 == 0 && length + 4L <= source.Length
            && count > 0 && count * 26L + 4 <= length;
        return !isPlain && TryReadEncryptedIndexHeader(source, 0x20, out uint encSize, out _)
            && encSize >= 32 && 0x24L + encSize <= source.Length;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        var volumes = new List<IBinarySource> { source };
        bool transferred = false;
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits));
            string file = Path.GetFileName(virtualName.Replace('\\', '/'));
            string arcName = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
            string? explicitSchemeJson = Key(context, "paz_scheme");

            ParsedDirectory? parsed;
            if (!string.IsNullOrWhiteSpace(explicitSchemeJson))
            {
                var custom = ParseCustomScheme(explicitSchemeJson, arcName);
                parsed = TryReadEncryptedDirectory(source, arcName, custom, context, strictLimits: true)
                    ?? throw Protected(false, "paz_scheme");
            }
            else if (TryReadPlainDirectory(source, context, out var plainEntries, out long plainRequired))
            {
                parsed = new(plainEntries, plainRequired, 0, -1, null, false, false, null, "plain");
            }
            else
            {
                parsed = FindMatchingScheme(source, arcName, context)
                    ?? throw ProtectedVariant(
                        true,
                        "Protected Minori PAZ directory did not match any built-in scheme; supply paz_scheme JSON.",
                        "paz_scheme");
            }

            long available = source.Length;
            for (char suffix = 'A'; available < parsed.RequiredLength; suffix++)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (suffix > 'Z' || context.CompanionResolver is not { } resolver)
                    throw new FormatFailure(DiagnosticCode.MissingCompanion, "Incomplete PAZ volume set.");
                var next = await resolver.TryOpenCompanionAsync(file + suffix, context).ConfigureAwait(false);
                if (!next.IsSuccess) return next.MapFailure<IArchiveSession>();
                volumes.Add(next.Value);
                Require(next.Value.Length > 0);
                available = checked(available + next.Value.Length);
            }
            foreach (var entry in parsed.Entries)
                Require(checked(entry.Offset + entry.Aligned) <= available);

            context.CancellationToken.ThrowIfCancellationRequested();
            var session = new Session(this, virtualName, volumes, parsed);
            transferred = true;
            return Result<IArchiveSession>.Ok(session);
        }
        catch (UnauthorizedAccessException e)
        { return Result<IArchiveSession>.Fail(DiagnosticCode.IoError, e.Message, virtualName); }
        catch (Exception e) when (BadInput(e) || e is IOException or FormatFailure)
        { return Failure<IArchiveSession>(e, virtualName); }
        finally
        {
            if (!transferred) await Release(volumes, 1).ConfigureAwait(false);
        }
    }

    private static bool TryReadPlainDirectory(IBinarySource source, OperationContext context, out Entry[] entries, out long required)
    {
        entries = [];
        required = 0;
        if (Wave1Schemes.IsProtectedPaz(source)) return false;
        uint length = source.ReadUInt32LE(0);
        uint countRaw = source.ReadUInt32LE(4);
        if (length < 32 || length % 8 != 0 || length + 4L > source.Length
            || countRaw == 0 || countRaw * 26L + 4 > length)
            return false;
        int count = Size(countRaw, context.Limits.MaxEntryCount);
        var table = Bytes(source, 4, length, context.Limits.MaxIndexBytes);
        entries = ParseEntries(table, 4, 4L + table.Length, count, version: -1, isAudio: false, isVideo: false,
            typeKeys: null, context, strict: true, out required);
        return true;
    }

    private static ParsedDirectory? FindMatchingScheme(IBinarySource source, string arcName, OperationContext context)
    {
        var catalog = Wave1Schemes.Paz.Value;
        uint sig = source.ReadUInt32LE(0);
        var tried = new HashSet<int>();
        string[] keyCandidates = ArchiveKeyCandidates(arcName);
        if (catalog.KnownSchemes.TryGetValue(sig, out int sigId))
        {
            foreach (var sc in catalog.Schemes)
            {
                if (sc.Id != sigId) continue;
                tried.Add(sc.Id);
                foreach (string keyCandidate in keyCandidates)
                {
                    var hit = TryReadEncryptedDirectory(source, keyCandidate, sc, context, strictLimits: false);
                    if (hit is not null) return hit;
                }
                // Localized/patched archives (e.g. cnscr.paz / cnsys.paz) keep the game's signature
                // while prefixing the original stem key (scr / sys).
                if (!sc.ArcKeys.ContainsKey(arcName))
                {
                    foreach (string keyName in sc.ArcKeys.Keys
                        .Where(k => k.Length >= 2 && keyCandidates.Any(
                            n => n.EndsWith(k, StringComparison.OrdinalIgnoreCase)))
                        .OrderByDescending(k => k.Length))
                    {
                        context.CancellationToken.ThrowIfCancellationRequested();
                        var hit = TryReadEncryptedDirectory(source, keyName, sc, context, strictLimits: false);
                        if (hit is not null) return hit;
                    }
                }
                break;
            }
        }
        foreach (var sc in catalog.Schemes)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (tried.Contains(sc.Id)) continue;
            foreach (string keyCandidate in keyCandidates)
            {
                var hit = TryReadEncryptedDirectory(source, keyCandidate, sc, context, strictLimits: false);
                if (hit is not null) return hit;
            }
        }
        // Localized/patched PAZ archives (e.g. cnscr.paz / cnsys.paz) may prefix the stem key
        // even when the 4-byte signature is not listed in KnownSchemes.
        foreach (var sc in catalog.Schemes)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (tried.Contains(sc.Id) || sc.ArcKeys.ContainsKey(arcName)) continue;
            string[] fallbackNames = keyCandidates;
            foreach (string keyName in sc.ArcKeys.Keys
                .Where(k => k.Length >= 2 && fallbackNames.Any(
                    n => n.EndsWith(k, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(k => k.Length))
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var hit = TryReadEncryptedDirectory(source, keyName, sc, context, strictLimits: false);
                if (hit is not null) return hit;
            }
        }
        return null;
    }

    private static string[] ArchiveKeyCandidates(string arcName)
    {
        var result = new List<string> { arcName };
        string normalized = arcName;
        foreach (string suffix in new[] { "_chs", "_cht", "_cn" })
        {
            if (normalized.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                normalized = normalized[..^suffix.Length];
                break;
            }
        }
        if (normalized.Length > 0 && normalized != arcName)
            result.Add(normalized);

        int end = normalized.Length;
        while (end > 0 && char.IsAsciiDigit(normalized[end - 1]))
            end--;
        if (end > 0 && end < normalized.Length)
        {
            normalized = normalized[..end];
            result.Add(normalized);
        }

        return [.. result.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private static Wave1Schemes.PazSchemeData ParseCustomScheme(string json, string arcName)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        int version = root.TryGetProperty("version", out var v) ? v.GetInt32() : 2;
        bool mov2d = root.TryGetProperty("movKeyIs2D", out var m) && m.GetBoolean();
        var arcKeys = new Dictionary<string, Wave1Schemes.PazKeyPair>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("arcKeys", out var aks) && aks.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in aks.EnumerateObject())
            {
                string? ix = prop.Value.TryGetProperty("index", out var ip) ? ip.GetString()
                    : prop.Value.TryGetProperty("indexKey", out var ikp) ? ikp.GetString() : null;
                if (string.IsNullOrEmpty(ix)) continue;
                string? dx = prop.Value.TryGetProperty("data", out var dp) && dp.ValueKind == JsonValueKind.String ? dp.GetString()
                    : prop.Value.TryGetProperty("dataKey", out var dkp) && dkp.ValueKind == JsonValueKind.String ? dkp.GetString() : null;
                arcKeys[prop.Name.ToLowerInvariant()] = new(Convert.FromHexString(ix), string.IsNullOrEmpty(dx) ? null : Convert.FromHexString(dx));
            }
        }
        else if (root.TryGetProperty("indexKey", out var ik) && ik.GetString() is { Length: > 0 } idxHex)
        {
            string? dataHex = root.TryGetProperty("dataKey", out var dk) && dk.ValueKind == JsonValueKind.String ? dk.GetString() : null;
            arcKeys[arcName] = new(Convert.FromHexString(idxHex), string.IsNullOrEmpty(dataHex) ? null : Convert.FromHexString(dataHex));
        }
        var typeKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("typeKeys", out var tks) && tks.ValueKind == JsonValueKind.Object)
            foreach (var prop in tks.EnumerateObject())
                if (prop.Value.GetString() is { Length: > 0 } pw)
                    typeKeys[prop.Name.ToLowerInvariant()] = pw;
        return new(-1, ["custom"], version, mov2d, arcKeys, typeKeys);
    }

    private static bool TryReadEncryptedIndexHeader(IBinarySource source, long offset, out uint indexSize, out byte xorKey)
    {
        indexSize = 0;
        xorKey = 0;
        if (offset < 0 || offset + 4 > source.Length) return false;
        uint raw = source.ReadUInt32LE(offset);
        xorKey = (byte)(raw >> 24);
        indexSize = xorKey != 0
            ? raw ^ (((uint)xorKey << 24) | ((uint)xorKey << 16) | ((uint)xorKey << 8) | xorKey)
            : raw;
        return indexSize >= 8 && (indexSize & 7) == 0 && offset + 4L + indexSize <= source.Length;
    }

    private static ParsedDirectory? TryReadEncryptedDirectory(
        IBinarySource source,
        string arcName,
        Wave1Schemes.PazSchemeData scheme,
        OperationContext context,
        bool strictLimits)
    {
        if (!scheme.ArcKeys.TryGetValue(arcName, out var keys)) return null;
        if (keys.IndexKey.Length is 0 or > 56) return null;
        bool isAudio = AudioPazNames.Contains(arcName);
        bool isVideo = string.Equals(arcName, "mov", StringComparison.OrdinalIgnoreCase);
        if (!isVideo && (keys.DataKey is null || keys.DataKey.Length is 0 or > 56)) return null;

        long startOffset = scheme.Version > 0 ? 0x20L : 0L;
        if (!TryReadEncryptedIndexHeader(source, startOffset, out uint indexSize, out byte xorKey))
            return null;
        if (indexSize > context.Limits.MaxIndexBytes)
        {
            if (strictLimits)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "PAZ directory exceeds MaxIndexBytes.");
            return null;
        }
        startOffset += 4;
        long dataMinOffset = startOffset + indexSize;

        // Fast-reject wrong schemes by decrypting only the first 8-byte Blowfish block.
        var bf = CreateLittleEndianBlowfish(keys.IndexKey, forEncryption: false);
        byte[] firstBlock = source.ReadBytesAt(startOffset, 8);
        if (xorKey != 0) XorInPlace(firstBlock, xorKey);
        DecryptBlowfishLe(bf, firstBlock);
        int count = I32(firstBlock, 0);
        if (count <= 0 || count > context.Limits.MaxEntryCount)
            return null;
        int videoKeyLen = isVideo ? (scheme.MovKeyIs2D ? 0x10000 : 0x100) : 0;
        if (4L + videoKeyLen + count * 26L > indexSize)
            return null;

        byte[] table = source.ReadBytesAt(startOffset, (int)indexSize);
        if (xorKey != 0) XorInPlace(table, xorKey);
        DecryptBlowfishLe(bf, table);

        byte[]? videoKey = null;
        int entryStart = 4;
        if (isVideo)
        {
            videoKey = new byte[videoKeyLen];
            Buffer.BlockCopy(table, 4, videoKey, 0, videoKeyLen);
            entryStart += videoKeyLen;
        }

        try
        {
            var entries = ParseEntries(table, entryStart, dataMinOffset, count, scheme.Version, isAudio, isVideo,
                scheme, context, strict: strictLimits, out long required);
            string? title = scheme.Titles.Length > 0 ? scheme.Titles[0] : null;
            return new(entries, required, xorKey, scheme.Version, keys.DataKey, isVideo, scheme.MovKeyIs2D, videoKey, title);
        }
        catch (Exception e) when (!strictLimits && BadInput(e))
        {
            return null;
        }
    }

    private static bool IsSafeRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (path[0] is '/' or '\\') return false;
        if (path.Contains(':', StringComparison.Ordinal) || path.Contains('\0', StringComparison.Ordinal)) return false;
        if (path.Any(char.IsControl)) return false;
        foreach (string seg in path.Split(['/', '\\']))
        {
            if (seg == "..") return false;
        }
        return true;
    }

    private static Entry[] ParseEntries(
        byte[] table,
        int startPos,
        long dataMinOffset,
        int count,
        int version,
        bool isAudio,
        bool isVideo,
        Wave1Schemes.PazSchemeData? typeKeys,
        OperationContext context,
        bool strict,
        out long required)
    {
        required = dataMinOffset;
        var entries = new Entry[count];
        int p = startPos;
        long names = 0;
        for (int i = 0; i < count; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (p >= table.Length)
                throw new InvalidDataException("Truncated PAZ directory.");
            int n = table.AsSpan(p).IndexOf((byte)0);
            Require(n > 0 && n <= 512, "Invalid PAZ entry name.");
            names += n;
            if (strict) Size(names, context.Limits.MaxMetadataBytes);
            else if (names > context.Limits.MaxMetadataBytes) throw new InvalidDataException("Metadata budget exceeded.");
            string path = Sjis.GetString(table, p, n);
            Require(IsSafeRelativePath(path), "Invalid PAZ entry name characters.");
            p += n + 1;
            Bounds(p, 24, table.Length);
            long offset = BinaryPrimitives.ReadInt64LittleEndian(table.AsSpan(p));
            uint original = U32(table, p + 8);
            uint stored = U32(table, p + 12);
            uint aligned = U32(table, p + 16);
            int packed = I32(table, p + 20);
            Require(offset >= dataMinOffset && stored <= aligned && packed is 0 or 1, "Invalid PAZ entry bounds.");
            Require(packed != 0 || original == stored, "Uncompressed PAZ size mismatch.");
            required = Math.Max(required, checked(offset + aligned));

            byte[]? entryKey = null;
            if (version > 0 && typeKeys is not null)
            {
                string password = string.Empty;
                if (packed == 0 && typeKeys.TypeKeys.Count > 0)
                    password = typeKeys.GetTypePassword(path, isAudio);
                if (password.Length > 0 || isVideo)
                {
                    string keyText = string.Create(CultureInfo.InvariantCulture,
                        $"{path.ToLowerInvariant()} {original:X08} {password}");
                    entryKey = Sjis.GetBytes(keyText);
                }
            }
            entries[i] = new(path, offset, stored, original, aligned, packed != 0, entryKey);
            p += 24;
        }
        // Some v2 archives (e.g. Trinoline R18) pad the decrypted index beyond the last entry.
        return entries;
    }

    internal static BlowfishEngine CreateLittleEndianBlowfish(byte[] key, bool forEncryption)
    {
        var engine = new BlowfishEngine();
        engine.Init(forEncryption, new KeyParameter(key));
        return engine;
    }

    internal static void DecryptBlowfishLe(BlowfishEngine engine, byte[] buffer) =>
        TransformBlowfishLe(engine, buffer);

    internal static void TransformBlowfishLe(BlowfishEngine engine, byte[] buffer)
    {
        byte[] tmpIn = new byte[8];
        byte[] tmpOut = new byte[8];
        int blocks = buffer.Length / 8;
        for (int i = 0; i < blocks; i++)
        {
            int o = i * 8;
            // GARbro Blowfish reads/writes 32-bit words as LE while standard Blowfish uses BE.
            uint xl = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(o));
            uint xr = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(o + 4));
            BinaryPrimitives.WriteUInt32BigEndian(tmpIn.AsSpan(0), xl);
            BinaryPrimitives.WriteUInt32BigEndian(tmpIn.AsSpan(4), xr);
            engine.ProcessBlock(tmpIn, 0, tmpOut, 0);
            xl = BinaryPrimitives.ReadUInt32BigEndian(tmpOut.AsSpan(0));
            xr = BinaryPrimitives.ReadUInt32BigEndian(tmpOut.AsSpan(4));
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(o), xl);
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(o + 4), xr);
        }
    }

    private static void XorInPlace(byte[] data, byte key)
    {
        for (int i = 0; i < data.Length; i++) data[i] ^= key;
    }

    internal static void ApplyRc4(byte[] key, byte[] data, int length, int skipRounds)
    {
        byte[] state = new byte[256];
        for (int i = 0; i < 256; i++) state[i] = (byte)i;
        int j = 0;
        for (int i = 0; i < 256; i++)
        {
            j = (key[i % key.Length] + state[i] + j) & 0xFF;
            (state[i], state[j]) = (state[j], state[i]);
        }
        int x = 0, y = 0;
        for (int i = 0; i < skipRounds; i++)
        {
            x = (x + 1) & 0xFF;
            byte a = state[x];
            y = (y + a) & 0xFF;
            byte b = state[y];
            state[x] = b;
            state[y] = a;
        }
        for (int i = 0; i < length; i++)
        {
            x = (x + 1) & 0xFF;
            byte a = state[x];
            y = (y + a) & 0xFF;
            byte b = state[y];
            state[x] = b;
            state[y] = a;
            data[i] ^= state[(a + b) & 0xFF];
        }
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int b = 0; b < 8; b++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    // A failed open leaves ownership of the primary source with the caller.
    private static async ValueTask Release(List<IBinarySource> volumes, int first)
    {
        List<Exception>? errors = null;
        for (int i = volumes.Count - 1; i >= first; i--)
        {
            try { await volumes[i].DisposeAsync().ConfigureAwait(false); }
            catch (Exception e) { (errors ??= []).Add(e); }
        }
        if (errors is not null) throw new AggregateException(errors);
    }

    private sealed class Session(MinoriPazArchiveFormat format, string name, List<IBinarySource> volumes, ParsedDirectory dir)
        : IArchiveSession
    {
        private int _disposed;
        private readonly byte[]? _mov1DInverse = BuildMov1DInverse(dir);
        private readonly byte[]? _mov2DInverse = BuildMov2DInverse(dir);

        public string SourceName => name;
        public string FormatId => format.FormatId;
        public string EngineFamily => format.EngineFamily;
        public IReadOnlyDictionary<string, string> Metadata { get; } = BuildMetadata(volumes.Count, dir);

        private static Dictionary<string, string> BuildMetadata(int volumeCount, ParsedDirectory dir)
        {
            var meta = new Dictionary<string, string>
            {
                ["volumeCount"] = volumeCount.ToString(CultureInfo.InvariantCulture),
                ["encrypted"] = (dir.Version >= 0).ToString(CultureInfo.InvariantCulture)
            };
            if (dir.Version >= 0) meta["pazVersion"] = dir.Version.ToString(CultureInfo.InvariantCulture);
            if (!string.IsNullOrEmpty(dir.SchemeTitle)) meta["schemeTitle"] = dir.SchemeTitle;
            return meta;
        }

        private static byte[]? BuildMov1DInverse(ParsedDirectory dir)
        {
            if (!dir.IsVideo || dir.MovKeyIs2D || dir.Version >= 1 || dir.VideoKey is null) return null;
            var inv = new byte[0x100];
            for (int i = 0; i < 0x100; i++) inv[dir.VideoKey[i]] = (byte)i;
            return inv;
        }

        private static byte[]? BuildMov2DInverse(ParsedDirectory dir)
        {
            if (!dir.IsVideo || !dir.MovKeyIs2D || dir.VideoKey is null) return null;
            var inv = new byte[0x10000];
            for (int i = 0; i < 0x100; i++)
            {
                int row = i * 0x100;
                for (int j = 0; j < 0x100; j++)
                    inv[row + dir.VideoKey[row + j]] = (byte)j;
            }
            return inv;
        }

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            await Task.CompletedTask;
            var entries = dir.Entries;
            for (int i = 0; i < entries.Length; i++)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                context.CancellationToken.ThrowIfCancellationRequested();
                var entry = entries[i];
                yield return new(new(i), entry.Path, entry.Path.Replace('\\', '/'), entry.Size, entry.Original,
                    ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess);
            }
        }

        public async ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            context.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                Require(entryId.Value >= 0 && entryId.Value < dir.Entries.Length);
                var item = dir.Entries[(int)entryId.Value];
                if (item.Original > context.Limits.MaxExtractionBytes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "PAZ entry exceeds extraction budget.");

                long offset = item.Offset;
                int v = 0;
                while (v + 1 < volumes.Count && offset >= volumes[v].Length)
                    offset -= volumes[v++].Length;

                bool encrypted = dir.Version >= 0;
                if (!encrypted && !item.Packed && item.Size <= volumes[v].Length - offset)
                    return Result<IBinarySource>.Ok(volumes[v].Slice(offset, item.Size));

                long budget = context.Limits.MaxMemoryCacheBytes;
                uint readLen = encrypted ? item.Aligned : item.Size;
                Size((long)readLen + (item.Packed ? item.Original : 0L), budget);
                var bytes = new byte[readLen];
                int done = 0;
                while (done < bytes.Length)
                {
                    var volume = volumes[v++];
                    int n = (int)Math.Min(bytes.Length - done, volume.Length - offset);
                    await volume.ReadExactlyAtAsync(offset, bytes.AsMemory(done, n), context.CancellationToken)
                        .ConfigureAwait(false);
                    done += n;
                    offset = 0;
                }

                if (encrypted) DecryptEntryBytes(bytes, item);
                if (bytes.Length != item.Size)
                    bytes = bytes.AsSpan(0, (int)item.Size).ToArray();
                if (item.Packed)
                    bytes = InflatePaz(bytes, item.Original, budget, context.CancellationToken);
                return Result<IBinarySource>.Ok(new MemoryBinarySource(bytes));
            }
            catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
            { return Failure<IBinarySource>(e, name); }
        }

        private static byte[] InflatePaz(byte[] packed, uint expectedOriginal, long budget, CancellationToken ct)
        {
            Require(packed.Length >= 6, "Invalid zlib length or checksum.");
            int outLen = Size(expectedOriginal, budget);
            using var input = new MemoryStream(packed, false);
            using var z = new ZLibStream(input, CompressionMode.Decompress);
            var output = new byte[outLen];
            uint s1 = 1, s2 = 0;

            static void UpdateAdler(ReadOnlySpan<byte> span, ref uint a, ref uint b)
            {
                const uint mod = 65521;
                for (int i = 0; i < span.Length; i++)
                {
                    a += span[i];
                    if (a >= mod) a -= mod;
                    b += a;
                    if (b >= mod) b -= mod;
                }
            }

            int offset = 0;
            while (offset < outLen)
            {
                ct.ThrowIfCancellationRequested();
                int read = z.Read(output, offset, Math.Min(16384, outLen - offset));
                Require(read > 0, "Invalid zlib length or checksum.");
                UpdateAdler(output.AsSpan(offset, read), ref s1, ref s2);
                offset += read;
            }

            // Minori's packer sometimes appends up to 16 zero bytes before zlib compression (e.g. +8 NUL in 12 no Tsuki no Eve).
            ct.ThrowIfCancellationRequested();
            byte[] tail = new byte[17];
            int extra = 0;
            while (extra < tail.Length)
            {
                int read = z.Read(tail, extra, tail.Length - extra);
                if (read == 0) break;
                extra += read;
            }
            Require(extra <= 16 && tail.AsSpan(0, extra).IndexOfAnyExcept((byte)0) < 0,
                "Invalid zlib length or checksum.");
            if (extra > 0)
                UpdateAdler(tail.AsSpan(0, extra), ref s1, ref s2);

            // Verify trailing Adler-32 over the full inflated stream (guards against .NET ZLibStream silent trailer EOF).
            uint computedAdler = (s2 << 16) | s1;
            Require(BinaryPrimitives.ReadUInt32BigEndian(packed.AsSpan(^4)) == computedAdler,
                "Invalid zlib length or checksum.");
            return output;
        }

        private void DecryptEntryBytes(byte[] bytes, Entry item)
        {
            if (dir.XorKey != 0) XorInPlace(bytes, dir.XorKey);
            if (dir.IsVideo)
            {
                if (_mov2DInverse is not null)
                {
                    for (int i = 0; i < bytes.Length; i++)
                        bytes[i] = _mov2DInverse[(((i >> 16) & 0xFF) << 8) | bytes[i]];
                }
                else if (_mov1DInverse is not null)
                {
                    for (int i = 0; i < bytes.Length; i++)
                        bytes[i] = _mov1DInverse[bytes[i]];
                }
                else if (dir.VideoKey is not null && item.Key is { Length: > 0 } nameKey)
                {
                    byte[] rc4Key = new byte[0x100];
                    for (int i = 0; i < 0x100; i++)
                        rc4Key[i] = (byte)(dir.VideoKey[i] ^ nameKey[i % nameKey.Length]);
                    int blockLen = Math.Min(0x10000, bytes.Length);
                    byte[] block = new byte[blockLen];
                    ApplyRc4(rc4Key, block, blockLen, 0);
                    for (int i = 0; i < bytes.Length; i++)
                        bytes[i] ^= block[i % blockLen];
                }
                return;
            }

            if (dir.DataKey is null)
                throw new FormatFailure(DiagnosticCode.MalformedData, "Missing PAZ data key.");
            var bf = CreateLittleEndianBlowfish(dir.DataKey, forEncryption: false);
            DecryptBlowfishLe(bf, bytes);
            if (item.Key is { Length: > 0 } rc4KeyBytes)
            {
                int skip = dir.Version >= 2 ? (int)((ComputeCrc32(rc4KeyBytes) >> 12) & 0xFF) : 0;
                ApplyRc4(rc4KeyBytes, bytes, bytes.Length, skip);
            }
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var result = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            if (!result.IsSuccess) return result.MapFailure<Stream>();
            using var entry = result.Value;
            return Result<Stream>.Ok(entry.OpenRead());
        }

        public ValueTask DisposeAsync() => Interlocked.Exchange(ref _disposed, 1) == 0
            ? Release(volumes, 0) : ValueTask.CompletedTask;
    }
}
