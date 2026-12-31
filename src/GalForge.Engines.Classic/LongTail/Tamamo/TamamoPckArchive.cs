// Format references (MIT): GARbro-Mod ArcFormats/Tamamo/ArcPCK.cs (morkt).
using Org.BouncyCastle.Utilities.Bzip2;

namespace GalForge.Engines.Classic;

internal sealed class TamamoPckArchive()
    : LongTailArchive("Tamamo", "PCK", ".pck")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("PACK_FILE001"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x1C || l.MaxProbeBytes < 0x14 || !Magic(s, "PACK_FILE001"u8)) return false;
        int count = s.ReadInt32LE(0x0C);
        uint indexLen = s.ReadUInt32LE(0x10);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        if (indexLen == 0 || (indexLen & 7) != 0 || indexLen > l.MaxIndexBytes) return false;
        return 0x14L + indexLen <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0x0C), c.Limits.MaxEntryCount);
        int indexLen = Size(s.ReadUInt32LE(0x10), c.Limits.MaxIndexBytes);
        Require(count > 0 && indexLen > 0 && (indexLen & 7) == 0, "Invalid Tamamo PCK header.");
        Bounds(0x14, indexLen, s.Length);
        byte[] rawIndex = Bytes(s, 0x14, indexLen, c.Limits.MaxIndexBytes, c.CancellationToken);

        foreach (byte[] candidate in ResolveKeys(c, out bool explicitKey))
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            byte[] decIndex = (byte[])rawIndex.Clone();
            var bf = MinoriPazArchiveFormat.CreateLittleEndianBlowfish(candidate, forEncryption: false);
            MinoriPazArchiveFormat.DecryptBlowfishLe(bf, decIndex);
            if (TryParseIndex(s, decIndex, count, 0x14L + indexLen, candidate, c.CancellationToken, out var items))
                return items;
            if (explicitKey)
                throw Protected(false, "tamamo_key");
        }
        throw Protected(true, "tamamo_key");
    }

    private static bool TryParseIndex(
        IBinarySource s, byte[] index, int count, long dataOffset, byte[] key, CancellationToken ct, out List<Item> items)
    {
        items = new List<Item>(count);
        int pos = 0;
        long cur = dataOffset;
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            if (pos + 4 > index.Length) return false;
            uint unpackedSize = U32(index, pos);
            pos += 4;
            int nul = Array.IndexOf(index, (byte)0, pos);
            if (nul <= pos || nul + 5 > index.Length) return false;
            string entryName;
            try { entryName = Sjis.GetString(index, pos, nul - pos); }
            catch (DecoderFallbackException) { return false; }
            if (string.IsNullOrWhiteSpace(entryName) || entryName.Any(char.IsControl)) return false;
            pos = nul + 1;
            uint encSize = U32(index, pos);
            pos += 4;
            if (cur + 1L + encSize > s.Length) return false;

            long capOffset = cur;
            long capEncSize = encSize;
            long capUnpacked = unpackedSize;
            byte[] capKey = key;
            items.Add(new Item(entryName, capOffset + 1, capEncSize, capUnpacked, ctx =>
            {
                long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                byte dataType = s.ReadUInt8(capOffset);
                if (dataType == 0)
                    return Bytes(s, capOffset + 1, capEncSize, max, ctx.CancellationToken);

                Require((capEncSize & 7) == 0, "Invalid Tamamo PCK encrypted block size.");
                byte[] buf = Bytes(s, capOffset + 1, capEncSize, max, ctx.CancellationToken);
                var engine = MinoriPazArchiveFormat.CreateLittleEndianBlowfish(capKey, forEncryption: false);
                MinoriPazArchiveFormat.DecryptBlowfishLe(engine, buf);
                if (dataType != 3)
                {
                    int outLen = Size(capUnpacked, max);
                    Require(outLen <= buf.Length, "Tamamo PCK unpacked size exceeds encrypted block.");
                    return outLen == buf.Length ? buf : buf[..outLen];
                }
                return UnpackBzip2Bounded(buf, max, ctx.CancellationToken);
            }));
            cur += 1L + encSize;
        }
        return items.Count == count;
    }

    private static byte[] UnpackBzip2Bounded(byte[] data, long maxBytes, CancellationToken ct)
    {
        using var input = new MemoryStream(data, writable: false);
        using var bzip = new CBZip2InputStream(input);
        using var output = new MemoryStream();
        byte[] chunk = new byte[16384];
        long total = 0;
        int read;
        while ((read = bzip.Read(chunk, 0, chunk.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            total += read;
            if (total > maxBytes || total > Array.MaxLength)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "BZip2 output exceeds limit.");
            output.Write(chunk, 0, read);
        }
        return output.ToArray();
    }

    private IEnumerable<byte[]> ResolveKeys(OperationContext c, out bool explicitKey)
    {
        string? raw = Key(c, "tamamo_key");
        if (raw is not null)
        {
            explicitKey = true;
            var candidates = new List<byte[]>();
            if (!string.IsNullOrEmpty(raw))
                candidates.Add(Utf8.GetBytes(raw));
            if (Wave6Batch4Helper.TryParseHexBytes(raw, out byte[] hex))
                candidates.Add(hex);
            if (candidates.Count == 0)
                throw Protected(false, "tamamo_key");
            return candidates;
        }
        explicitKey = false;
        var keys = new List<byte[]>();
        foreach (JsonElement el in Wave6Schemes.GetObjectValues("PCK/TAMAMO", "KnownKeys"))
        {
            byte[]? key = Wave6Schemes.DecodeBase64(el);
            if (key is { Length: > 0 } && !keys.Any(k => k.AsSpan().SequenceEqual(key)))
                keys.Add(key);
        }
        return keys;
    }
}
