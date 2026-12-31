// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// MangaGamer SHA_
public sealed class MangaGamerShaArchiveFormat() : ClassicArchive("archive.mangagamer.sha", "MangaGamer SHA", "MangaGamer", ".pac")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("SHA_"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x5C || l.MaxProbeBytes < 12 || !Magic(s, "SHA_"u8)) return false;
        int count = s.ReadInt32LE(8);
        return count > 0 && count <= l.MaxEntryCount && 0xCL + (long)count * 0x50L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 0xC, (long)count * 0x50, c.Limits.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x50;
            int nameLen = table[p];
            Require(nameLen is > 0 and <= 63, "Invalid SHA entry name length.");
            string entryName = Utf8.GetString(table, p + 1, nameLen);
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid SHA entry name.");
            long off = U32(table, p + 0x40), size = U32(table, p + 0x44);
            Bounds(off, size, s.Length);
            yield return new(entryName, off, size);
        }
    }
}

// MangaGamer MGPK (v0 and v1+)
public sealed class MangaGamerMgpkArchiveFormat() : ClassicArchive("archive.mangagamer.mgpk", "MangaGamer MGPK", "MangaGamer", ".pac")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("MGPK"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x3C || l.MaxProbeBytes < 12 || !Magic(s, "MGPK"u8)) return false;
        int version = s.ReadInt32LE(4);
        int count = s.ReadInt32LE(8);
        return version >= 0 && count > 0 && count <= l.MaxEntryCount && 0xCL + (long)count * 0x30L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int version = s.ReadInt32LE(4);
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 0xC, (long)count * 0x30, c.Limits.MaxIndexBytes);
        byte[]? key = ParseKey(Key(c, "mgpk_key"));
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x30;
            string entryName;
            long off, size;
            if (version == 0)
            {
                int nul = Wave5Shared.ReadCStringLength(table, p, 0x20);
                Require(nul > 0, "Invalid MGPK0 entry name.");
                entryName = Utf8.GetString(table, p, nul);
                off = U32(table, p + 0x20);
                size = U32(table, p + 0x2C);
            }
            else
            {
                int nameLen = table[p];
                Require(nameLen is > 0 and <= 31, "Invalid MGPK entry name length.");
                entryName = Utf8.GetString(table, p + 1, nameLen);
                off = U32(table, p + 0x20);
                size = U32(table, p + 0x24);
            }
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid MGPK entry name.");
            Bounds(off, size, s.Length);
            bool isText = entryName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase);
            bool needsKey = isText || entryName.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
            if (key is not null && needsKey)
            {
                byte[] capturedKey = key;
                long capturedOff = off, capturedSize = size;
                yield return new(entryName, capturedOff, capturedSize, capturedSize, ctx =>
                {
                    byte[] data = Bytes(s, capturedOff, capturedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    byte[] rolling = (byte[])capturedKey.Clone();
                    for (int k = 0; k < data.Length; k++)
                    {
                        data[k] ^= rolling[k % rolling.Length];
                        if (version != 0) rolling[k % rolling.Length] = unchecked((byte)(rolling[k % rolling.Length] + 27));
                    }
                    return isText ? UnpackLzf(data, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken) : data;
                });
            }
            else
            {
                yield return new(entryName, off, size);
            }
        }
    }

    private static byte[] UnpackLzf(byte[] input, long maxBytes, CancellationToken ct)
    {
        int src = 0, dst = 0;
        byte[] result = new byte[Math.Min((int)maxBytes, Math.Max(64, input.Length * 2))];
        while (src < input.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int count = input[src++];
            if (count < 32)
            {
                count++;
                Require(src + count <= input.Length, "Truncated LZF literal.");
                EnsureCapacity(ref result, dst + count, maxBytes);
                input.AsSpan(src, count).CopyTo(result.AsSpan(dst, count));
                src += count;
                dst += count;
            }
            else
            {
                int offset = (count & 31) << 8;
                count >>= 5;
                if (count == 7)
                {
                    Require(src < input.Length, "Truncated LZF extended length.");
                    count += input[src++];
                }
                count += 2;
                Require(src < input.Length, "Truncated LZF offset.");
                offset += input[src++] + 1;
                Require(offset <= dst, "Invalid LZF back-reference.");
                EnsureCapacity(ref result, dst + count, maxBytes);
                for (int k = 0; k < count; k++)
                {
                    result[dst] = result[dst - offset];
                    dst++;
                }
            }
        }
        return result[..dst];
    }

    private static void EnsureCapacity(ref byte[] buffer, int needed, long maxBytes)
    {
        Require(needed <= maxBytes, "MGPK LZF output exceeds limit.");
        if (needed <= buffer.Length) return;
        int next = (int)Math.Min(maxBytes, Math.Max((long)buffer.Length * 2, needed));
        Array.Resize(ref buffer, next);
    }

    private static byte[]? ParseKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string trimmed = value.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 2 &&
            (trimmed.Length - 2) % 2 == 0)
        {
            try { return Convert.FromHexString(trimmed[2..]); }
            catch (FormatException) { }
        }
        return Encoding.UTF8.GetBytes(trimmed);
    }
}
