// Format references (MIT): GARbro-Mod ArcFormats/AIRNovel/ArcAIR.cs (morkt).
using System.Globalization;
using System.IO.Compression;
using System.Xml;

namespace GalForge.Engines.Classic;

internal sealed class AirNovelAirArchive()
    : ClassicFormat("archive.airnovel.air", "AIRNovel AIR Archive", "AIRNovel", ".air"), IArchiveFormat
{
    private sealed record AirEntryInfo(string ZipName, string DisplayName, long CompressedSize, long UnpackedSize, bool IsEncrypted);

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 30 || l.MaxProbeBytes < 4) return false;
        if (!Magic(s, "PK\x03\x04"u8)) return false;
        return TryInspect(s, l, default, out _, out _);
    }

    private static bool TryInspect(
        IBinarySource s, ResourceLimits l, CancellationToken ct,
        out uint coderLength, out List<AirEntryInfo> entries)
    {
        coderLength = 0;
        entries = [];
        try
        {
            using var stream = new BinarySourceReadStream(s);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            bool hasEncrypted = false;
            ZipArchiveEntry? configEntry = null;
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) continue;
                if (entry.FullName.Equals("config.anprj", StringComparison.OrdinalIgnoreCase))
                    configEntry = entry;
                bool enc = entry.FullName.EndsWith('_');
                hasEncrypted |= enc;
                string display = enc ? entry.FullName[..^1] : entry.FullName;
                if (!Wave6Batch4Helper.TryNormalizeRelativePath(display, out string normalized))
                    return false;
                entries.Add(new AirEntryInfo(entry.FullName, normalized, entry.CompressedLength, entry.Length, enc));
                if (entries.Count > l.MaxEntryCount) return false;
            }
            if (!hasEncrypted || configEntry is null || entries.Count == 0)
                return false;

            if (configEntry.Length <= 0 || configEntry.Length > l.MaxMetadataBytes)
                return false;
            using var cfgStream = configEntry.Open();
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
            };
            using var reader = XmlReader.Create(cfgStream, settings);
            var xml = new XmlDocument { XmlResolver = null };
            xml.Load(reader);
            var node = xml.DocumentElement?.SelectSingleNode("/config/coder[@len]");
            string? lenAttr = node?.Attributes?["len"]?.Value;
            if (string.IsNullOrWhiteSpace(lenAttr)) return false;
            var style = NumberStyles.Integer;
            if (lenAttr.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                lenAttr = lenAttr[2..];
                style = NumberStyles.HexNumber;
            }
            return uint.TryParse(lenAttr, style, CultureInfo.InvariantCulture, out coderLength);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException or XmlException)
        {
            return false;
        }
    }

    public ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Extension(virtualName) && Magic(source, "PK\x03\x04"u8), "Invalid AIRNovel archive.");
            Require(TryInspect(source, context.Limits, context.CancellationToken, out uint coderLength, out var entries),
                "Not a valid AIRNovel encrypted archive.");

            byte[] zipBytes = Bytes(source, 0, source.Length, context.Limits.MaxMemoryCacheBytes, context.CancellationToken);
            byte[] rc4Key = ResolveKey(zipBytes, entries, coderLength, context);

            var sessionEntries = new List<Wave6Batch4Helper.SessionEntry>(entries.Count);
            foreach (var e in entries)
            {
                var cap = e;
                sessionEntries.Add(new Wave6Batch4Helper.SessionEntry(
                    cap.DisplayName, 0, cap.CompressedSize, cap.UnpackedSize,
                    ctx => ExtractEntry(zipBytes, cap, rc4Key, coderLength, ctx)));
            }
            return ValueTask.FromResult(Result<IArchiveSession>.Ok(
                new Wave6Batch4Helper.Batch4Session(this, virtualName, source, sessionEntries)));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<IArchiveSession>(ex, virtualName));
        }
    }

    private byte[] ResolveKey(byte[] zipBytes, List<AirEntryInfo> entries, uint coderLength, OperationContext context)
    {
        string? explicitKey = Key(context, "air_key");
        if (explicitKey is not null)
        {
            if (explicitKey.Length == 0)
                throw Protected(false, "air_key");
            return AirRc4Crypt.GenerateKey(explicitKey);
        }

        var probe = entries.FirstOrDefault(e => e.IsEncrypted && e.UnpackedSize > 0);
        if (probe is null)
            throw Protected(true, "air_key");

        byte[] sampleCipher = ReadRawEntry(zipBytes, probe.ZipName, context);
        int encLen = probe.DisplayName.EndsWith(".an", StringComparison.OrdinalIgnoreCase)
            ? sampleCipher.Length
            : (int)Math.Min(sampleCipher.Length, coderLength);

        foreach (string candidate in Wave6Schemes.GetStringValues("AIR", "KnownKeys"))
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(candidate)) continue;
            byte[] key = AirRc4Crypt.GenerateKey(candidate);
            byte[] test = (byte[])sampleCipher.Clone();
            new AirRc4Crypt(key).Decrypt(test, 0, encLen);
            if (LooksLikeValidPlaintext(probe.DisplayName, test))
                return key;
        }
        throw Protected(true, "air_key");
    }

    private static bool LooksLikeValidPlaintext(string name, byte[] data)
    {
        if (data.Length == 0) return false;
        string ext = Path.GetExtension(name).ToLowerInvariant();
        string detected = Wave2.DetectExt(data.AsSpan(0, Math.Min(16, data.Length)));
        if (ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp" or ".ogg" or ".wav")
            return detected != ".bin";
        if (detected != ".bin") return true;

        int checkLen = Math.Min(data.Length, 256);
        int bad = 0;
        for (int i = 0; i < checkLen; i++)
        {
            byte b = data[i];
            if (b == 0 || (b < 0x20 && b is not (0x09 or 0x0A or 0x0D)) || b == 0x7F)
                bad++;
        }
        return bad == 0;
    }

    private static byte[] ExtractEntry(
        byte[] zipBytes, AirEntryInfo entry, byte[] rc4Key, uint coderLength, OperationContext ctx)
    {
        byte[] data = ReadRawEntry(zipBytes, entry.ZipName, ctx);
        if (!entry.IsEncrypted) return data;
        int encLen = entry.DisplayName.EndsWith(".an", StringComparison.OrdinalIgnoreCase)
            ? data.Length
            : (int)Math.Min(data.Length, coderLength);
        new AirRc4Crypt(rc4Key).Decrypt(data, 0, encLen);
        return data;
    }

    private static byte[] ReadRawEntry(byte[] zipBytes, string entryName, OperationContext ctx)
    {
        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
        using var ms = new MemoryStream(zipBytes, writable: false);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);
        var ze = zip.GetEntry(entryName) ?? throw new InvalidDataException($"Missing AIR entry '{entryName}'.");
        int expected = Size(ze.Length, max);
        byte[] buf = new byte[expected];
        using var s = ze.Open();
        int total = 0;
        while (total < expected)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            int n = s.Read(buf, total, expected - total);
            if (n <= 0) break;
            total += n;
        }
        Require(total == expected, "Truncated AIR ZIP entry.");
        return buf;
    }

    // Intentional 3-XOR swap quirk matching AIRNovel's non-standard RC4 (zeroes when i == j).
    internal sealed class AirRc4Crypt
    {
        private readonly byte[] _state = new byte[256];

        public AirRc4Crypt(byte[] key)
        {
            for (int i = 0; i < 256; i++) _state[i] = (byte)i;
            int j = 0;
            for (int i = 0; i < 256; i++)
            {
                j = (j + _state[i] + key[i]) & 0xFF;
                _state[i] ^= _state[j];
                _state[j] ^= _state[i];
                _state[i] ^= _state[j];
            }
        }

        public static byte[] GenerateKey(string passPhrase)
        {
            Require(!string.IsNullOrEmpty(passPhrase), "Empty AIRNovel key.");
            byte[] key = new byte[256];
            for (int i = 0; i < key.Length; i++)
                key[i] = (byte)passPhrase[i % passPhrase.Length];
            return key;
        }

        public void Decrypt(byte[] data, int pos, int length)
        {
            byte[] s = (byte[])_state.Clone();
            int i = 0, j = 0;
            int last = Math.Min(pos + length, data.Length);
            while (pos < last)
            {
                i = (i + 1) & 0xFF;
                j = (j + s[i]) & 0xFF;
                s[i] ^= s[j];
                s[j] ^= s[i];
                s[i] ^= s[j];
                data[pos++] ^= s[(s[i] + s[j]) & 0xFF];
            }
        }
    }
}
