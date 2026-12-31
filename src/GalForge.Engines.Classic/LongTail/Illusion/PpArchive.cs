// Format references (MIT): GARbro-Mod ArcFormats/Illusion/ArcPP.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class IllusionPpArchive() : LongTailArchive("Illusion", "PP", ".pp")
{
    private static readonly byte[] Key0Init = [0xFA, 0x49, 0x7B, 0x1C, 0xF9, 0x4D, 0x83, 0x0A];
    private static readonly byte[] Key1 = [0x3A, 0xE3, 0x87, 0xC2, 0xBD, 0x1E, 0xA6, 0xFE];

    private sealed record PpSchemeDef(byte Method, uint[] Key);
    private sealed record PpHeader(byte EncMethod, int Count, long IndexOffset, int ExtraSize);
    private sealed record PpEntry(string Name, long Offset, long Size);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        bool hasSig = s.Length >= 0x11 && l.MaxProbeBytes >= 12 && Magic(s, "[PPVER]\0"u8);
        if (!hasSig && (!Extension(name) || !LongTailProbe.Possible(s, l, 5 + 0x10C)))
            return false;
        return TryParseIndex(s, l, default, out _, out _);
    }

    protected override bool HasProtection(string name, IBinarySource source)
    {
        if (!TryReadHeader(source, default, out var hdr)) return false;
        return hdr.EncMethod is 1 or 3;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryParseIndex(s, c.Limits, c.CancellationToken, out var hdr, out var entries),
            "Invalid Illusion PP archive.");

        PpSchemeDef? scheme = null;
        if (hdr.EncMethod is 1 or 3)
            scheme = ResolveScheme(s, hdr.EncMethod, entries, c);

        var list = new List<Item>(entries.Count);
        foreach (var e in entries)
        {
            var cap = e;
            if (hdr.EncMethod is 0 or 2 or 4)
            {
                list.Add(new Item(cap.Name, cap.Offset, cap.Size, cap.Size));
            }
            else
            {
                var capScheme = scheme!;
                byte method = hdr.EncMethod;
                list.Add(new Item(cap.Name, cap.Offset, cap.Size, cap.Size, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] data = Bytes(s, cap.Offset, cap.Size, max, ctx.CancellationToken);
                    if (method == 1) DecryptData1(data, capScheme);
                    else if (method == 3) DecryptData3(data, capScheme);
                    return data;
                }));
            }
        }
        return list;
    }

    private PpSchemeDef ResolveScheme(IBinarySource s, byte encMethod, List<PpEntry> entries, OperationContext c)
    {
        string? explicitScheme = Key(c, "pp_scheme");
        if (explicitScheme is not null)
        {
            var parsed = ParseExplicitScheme(explicitScheme);
            if (parsed is null) throw Protected(false, "pp_scheme", "pp_key");
            return parsed;
        }

        string? explicitKey = Key(c, "pp_key");
        if (explicitKey is not null)
        {
            var words = ParseKeyWords(explicitKey);
            if (words is null || words.Length == 0)
                throw Protected(false, "pp_scheme", "pp_key");
            byte m = 2;
            if (Key(c, "pp_method") is { } mStr && byte.TryParse(mStr, out byte pm) && pm <= 2)
                m = pm;
            return new PpSchemeDef(m, words);
        }

        var known = LoadKnownSchemes();
        var probe = entries.FirstOrDefault(e => e.Size > 0);
        if (probe is null)
            throw Protected(true, "pp_scheme", "pp_key");

        byte[] sample = Bytes(s, probe.Offset, Math.Min(probe.Size, 4096), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        foreach (var candidate in known.Values)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            byte[] buf = (byte[])sample.Clone();
            if (encMethod == 1) DecryptData1(buf, candidate);
            else if (encMethod == 3) DecryptData3(buf, candidate);
            if (LooksValid(buf, probe.Name))
                return candidate;
        }
        throw Protected(true, "pp_scheme", "pp_key");
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static bool LooksValid(byte[] data, string entryName)
    {
        if (data.Length == 0) return false;
        ReadOnlySpan<byte> head = data.AsSpan(0, Math.Min(16, data.Length));
        string ext = Path.GetExtension(entryName).ToLowerInvariant();
        switch (ext)
        {
            case ".bmp":
                return head.Length >= 2 && head[0] == 'B' && head[1] == 'M';
            case ".png":
                return head.Length >= 8 && head[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
            case ".jpg" or ".jpeg":
                return head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF;
            case ".ogg":
                return head.Length >= 4 && head[..4].SequenceEqual("OggS"u8);
            case ".wav":
                return head.Length >= 4 && head[..4].SequenceEqual("RIFF"u8);
            case ".dds":
                return head.Length >= 4 && head[..4].SequenceEqual("DDS "u8);
        }

        if (Wave2.DetectExt(head) != ".bin") return true;
        if (head.Length >= 4 && (head[..4].SequenceEqual("DDS "u8) || head[..4].SequenceEqual("xof "u8) ||
                                 head[..4].SequenceEqual("RIFF"u8) || head[..4].SequenceEqual("OggS"u8) ||
                                 head[..4].SequenceEqual("GIF8"u8)))
            return true;

        int n = Math.Min(data.Length, 128);
        bool hasHigh = false;
        for (int i = 0; i < n; i++)
        {
            byte b = data[i];
            if (b == 0 || (b < 0x20 && b is not (0x09 or 0x0A or 0x0D)) || b == 0x7F)
                return false;
            if (b >= 0x80) hasHigh = true;
        }
        if (!hasHigh) return true;

        try
        {
            string utf8 = StrictUtf8.GetString(data, 0, n);
            if (utf8.Length > 0 && !utf8.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n')))
                return true;
        }
        catch (DecoderFallbackException) { }

        // Strict Shift-JIS check: require valid 2-byte lead+trail pairs (reject arbitrary high-bit noise).
        int pairs = 0;
        for (int i = 0; i < n; i++)
        {
            byte b = data[i];
            if (b < 0x80) continue;
            if ((b is >= 0x81 and <= 0x9F or >= 0xE0 and <= 0xEF) && i + 1 < n)
            {
                byte t = data[i + 1];
                if (t is >= 0x40 and <= 0x7E or >= 0x80 and <= 0xFC)
                {
                    pairs++;
                    i++;
                    continue;
                }
            }
            return false;
        }
        return pairs > 0;
    }

    private static Dictionary<string, PpSchemeDef> LoadKnownSchemes()
    {
        var map = new Dictionary<string, PpSchemeDef>(StringComparer.OrdinalIgnoreCase);
        if (!Wave6Schemes.TryGetScheme("PP/ILLUSION", out var scheme) ||
            !scheme.TryGetProperty("KnownKeys", out var known) ||
            known.ValueKind != JsonValueKind.Object)
            return map;
        foreach (var prop in known.EnumerateObject())
        {
            if (TryReadSchemeJson(prop.Value, out var def))
                map[prop.Name] = def;
        }
        return map;
    }

    private static PpSchemeDef? ParseExplicitScheme(string value)
    {
        string trimmed = value.Trim();
        if (trimmed.Length == 0) return null;
        var known = LoadKnownSchemes();
        if (known.TryGetValue(trimmed, out var byTitle))
            return byTitle;
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (TryReadSchemeJson(doc.RootElement, out var def))
                    return def;
            }
            catch (JsonException) { }
        }
        return null;
    }

    private static bool TryReadSchemeJson(JsonElement el, out PpSchemeDef def)
    {
        def = new PpSchemeDef(0, []);
        if (el.ValueKind != JsonValueKind.Object) return false;
        if (!el.TryGetProperty("Method", out var mEl) || !el.TryGetProperty("Key", out var kEl))
            return false;
        byte method = (byte)mEl.GetInt32();
        uint[] words = Wave6Schemes.GetUInt32Array(kEl);
        if (method > 2 || words.Length == 0) return false;
        def = new PpSchemeDef(method, words);
        return true;
    }

    private static uint[]? ParseKeyWords(string value)
    {
        string[] parts = value.Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        if (parts.Length == 1 && parts[0].Length > 8 && Wave6Batch4Helper.TryParseHexBytes(parts[0], out byte[] hex))
        {
            if (hex.Length % 4 != 0) return null;
            uint[] arr = new uint[hex.Length / 4];
            for (int i = 0; i < arr.Length; i++) arr[i] = U32(hex, i * 4);
            return arr;
        }
        var words = new uint[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!Wave7Batch4Helper.TryParseOptionalUInt(parts[i], out uint w))
                return null;
            words[i] = w;
        }
        return words;
    }

    private static bool TryReadHeader(IBinarySource s, ResourceLimits? l, out PpHeader header)
    {
        header = default!;
        long baseOff = 0;
        int extraSize = 0;
        if (s.Length >= 12 && Magic(s, "[PPVER]\0"u8))
        {
            byte[] ver = s.ReadBytesAt(8, 4);
            DecryptIndex(ver);
            if (I32(ver, 0) < 0x6C) return false;
            baseOff = 0x0C;
            extraSize = 0x14;
        }
        if (baseOff + 5 > s.Length) return false;
        byte[] buf = s.ReadBytesAt(baseOff, 5);
        DecryptIndex(buf.AsSpan(0, 1));
        byte method = buf[0];
        if (method > 4) return false;
        DecryptIndex(buf.AsSpan(1, 4));
        int count = I32(buf, 1);
        int maxCount = l is null ? 0xFFFFF : Math.Min(l.MaxEntryCount, 0xFFFFF);
        if (count <= 0 || count > maxCount) return false;
        header = new PpHeader(method, count, baseOff + 5, extraSize);
        return true;
    }

    private static bool TryParseIndex(
        IBinarySource s, ResourceLimits l, CancellationToken ct, out PpHeader header, out List<PpEntry> entries)
    {
        entries = [];
        if (!TryReadHeader(s, l, out header)) return false;
        int stride = 0x10C + header.ExtraSize;
        long indexSize = (long)header.Count * stride;
        if (indexSize > l.MaxIndexBytes || header.IndexOffset + indexSize > s.Length) return false;
        byte[] index = s.ReadBytesAt(header.IndexOffset, (int)indexSize);
        DecryptIndex(index);

        var list = new List<PpEntry>(header.Count);
        for (int i = 0; i < header.Count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            int p = i * stride;
            string rawName = NameLenient(index.AsSpan(p, 0x104));
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName)) return false;
            long size = U32(index, p + 0x104);
            long off = U32(index, p + 0x108);
            if (off < header.IndexOffset + indexSize || off + size > s.Length) return false;
            list.Add(new PpEntry(safeName, off, size));
        }
        entries = list;
        return true;
    }

    private static void DecryptIndex(Span<byte> data)
    {
        Span<byte> k0 = stackalloc byte[8];
        Key0Init.CopyTo(k0);
        for (int i = 0; i < data.Length; i++)
        {
            int k = i & 7;
            k0[k] = unchecked((byte)(k0[k] + Key1[k]));
            data[i] ^= k0[k];
        }
    }

    private static void DecryptData1(byte[] data, PpSchemeDef scheme)
    {
        if (scheme.Method > 2 || scheme.Key.Length == 0) return;
        if (scheme.Method == 0)
        {
            for (int i = 0; i < data.Length; i++)
                data[i] ^= (byte)scheme.Key[i % scheme.Key.Length];
        }
        else if (scheme.Method == 1)
        {
            int count = data.Length / 2;
            for (int i = 0; i < count; i++)
            {
                Span<byte> word = data.AsSpan(i * 2, 2);
                ushort v = (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(word) ^ (ushort)scheme.Key[i % scheme.Key.Length]);
                BinaryPrimitives.WriteUInt16LittleEndian(word, v);
            }
        }
        else
        {
            int count = data.Length / 4;
            for (int i = 0; i < count; i++)
            {
                Span<byte> dword = data.AsSpan(i * 4, 4);
                uint v = BinaryPrimitives.ReadUInt32LittleEndian(dword) ^ scheme.Key[i % scheme.Key.Length];
                BinaryPrimitives.WriteUInt32LittleEndian(dword, v);
            }
        }
    }

    private static void DecryptData3(byte[] data, PpSchemeDef scheme)
    {
        if (scheme.Key.Length < 8) return;
        Span<ushort> k0 = stackalloc ushort[4];
        Span<ushort> k1 = stackalloc ushort[4];
        for (int i = 0; i < 4; i++)
        {
            k0[i] = (ushort)scheme.Key[i];
            k1[i] = (ushort)scheme.Key[4 + i];
        }
        int count = data.Length / 2;
        for (int i = 0; i < count; i++)
        {
            int k = i & 3;
            k0[k] = unchecked((ushort)(k0[k] + k1[k]));
            Span<byte> word = data.AsSpan(i * 2, 2);
            ushort v = (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(word) ^ k0[k]);
            BinaryPrimitives.WriteUInt16LittleEndian(word, v);
        }
    }
}
