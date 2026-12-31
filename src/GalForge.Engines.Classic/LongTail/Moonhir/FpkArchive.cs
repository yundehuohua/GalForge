// Format references (MIT): GARbro-Mod ArcFormats/Moonhir/ArcFPK.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class MoonhirFpkArchive()
    : ClassicArchive("archive.moonhir.fpk", "MoonhirGames FPK 0100", "Moonhir", ".fpk")
{
    private static readonly Wave6Schemes.SchemeCache<uint[]> KnownKeys = Wave6Schemes.CreateCache(LoadKnownKeys);

    private static uint[] LoadKnownKeys()
    {
        if (!Wave6Schemes.TryGetScheme("FPK/MOONHIR", out var scheme) ||
            !scheme.TryGetProperty("KnownKeys", out var prop))
            return [0u];
        uint[] loaded = Wave6Schemes.GetUInt32Array(prop);
        return loaded.Length > 0 ? loaded : [0u];
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("FPK\00100"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x28 || l.MaxProbeBytes < 0x10 || !Magic(s, "FPK\00100"u8))
            return false;
        long indexOffset = s.ReadUInt32LE(8);
        int count = s.ReadInt32LE(0x0C);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * 0x18L;
        return indexBytes <= l.MaxIndexBytes && indexOffset >= 0x10 && indexOffset + indexBytes <= s.Length;
    }

    protected override bool HasProtection(string name, IBinarySource s)
    {
        if (s.Length < 0x28) return false;
        long indexOffset = s.ReadUInt32LE(8);
        int count = s.ReadInt32LE(0x0C);
        if (count <= 0 || indexOffset + 0x18L > s.Length) return false;
        for (int i = 0; i < Math.Min(count, 16) && indexOffset + (i + 1) * 0x18L <= s.Length; i++)
        {
            if (s.ReadUInt32LE(indexOffset + i * 0x18L) != 0)
                return true;
        }
        return false;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long indexOffset = s.ReadUInt32LE(8);
        int count = Size(s.ReadInt32LE(0x0C), c.Limits.MaxEntryCount);
        long indexBytes = Size((long)count * 0x18L, c.Limits.MaxIndexBytes);
        byte[] table = Bytes(s, indexOffset, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);

        var raw = new List<(string Name, long Offset, long Size, bool Encrypted)>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * 0x18;
            bool isEnc = U32(table, p) != 0;
            long off = U32(table, p + 4);
            long size = U32(table, p + 8);
            string entryName = Wave7Batch4Helper.ReadCString(table.AsSpan(p + 12, 12));
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName),
                "Invalid Moonhir FPK entry name.");
            Bounds(off, size, s.Length);
            raw.Add((safeName, off, size, isEnc));
        }

        uint? key = null;
        var encSample = raw.FirstOrDefault(r => r.Encrypted && r.Size >= 8);
        if (encSample.Size >= 8)
        {
            string? explicitKey = Key(c, "fpk_key");
            if (!string.IsNullOrWhiteSpace(explicitKey))
            {
                if (!Wave7Batch4Helper.TryParseOptionalUInt(explicitKey, out uint parsed))
                    throw Protected(missing: false, "fpk_key");
                if (!TestKey(s, encSample.Offset, encSample.Size, parsed))
                    throw Protected(missing: false, "fpk_key");
                key = parsed;
            }
            else
            {
                key = FindKey(s, encSample.Offset, encSample.Size);
                if (key is null)
                    throw Protected(missing: true, "fpk_key");
            }
        }

        var items = new List<Item>(raw.Count);
        foreach (var (entryName, off, size, isEnc) in raw)
        {
            bool needsDecode = isEnc || (size >= 16 && Magic(s, "FBX\x01"u8, off));
            if (!needsDecode)
            {
                items.Add(new Item(entryName, off, size, size));
                continue;
            }
            uint? capKey = key;
            items.Add(new Item(entryName, off, size, Decode: ctx =>
            {
                long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                byte[] data = Bytes(s, off, size, max, ctx.CancellationToken);
                if (isEnc)
                {
                    Require(capKey is not null, "Missing Moonhir FPK decryption key.");
                    Require(data.Length >= 8, "Truncated encrypted Moonhir FPK entry.");
                    Decrypt(data, capKey!.Value);
                    int payloadLen = I32(data, data.Length - 8);
                    Require(payloadLen >= 0 && payloadLen <= data.Length - 8,
                        "Invalid decrypted Moonhir FPK entry length.");
                    data = data[..payloadLen];
                }
                if (data.Length >= 16 && data.AsSpan(0, 4).SequenceEqual("FBX\x01"u8))
                {
                    int start = data[7];
                    int unpacked = Size(I32(data, 0x0C), max);
                    Require(start >= 16 && start <= data.Length, "Invalid FBX header size.");
                    return UnpackFbx(data.AsSpan(start), unpacked, ctx.CancellationToken);
                }
                return data;
            }));
        }
        return items;
    }

    private static uint? FindKey(IBinarySource s, long offset, long size)
    {
        foreach (uint candidate in KnownKeys.Value)
        {
            if (TestKey(s, offset, size, candidate))
                return candidate;
        }
        return null;
    }

    private static bool TestKey(IBinarySource s, long offset, long size, uint key)
    {
        if (size < 8) return false;
        uint t0 = s.ReadUInt32LE(offset + size - 8);
        uint t1 = s.ReadUInt32LE(offset + size - 4);
        uint k1 = unchecked(key + (uint)size - 4u);
        uint k2 = unchecked(((key - ((t1 - k1) ^ key)) >> 7) ^ ((k1 + key) << 7));
        uint testLen = unchecked(((((t0 - (k1 - 3u)) ^ k2) + 3u) & ~3u) + 8u);
        return (uint)size == testLen;
    }

    private static void Decrypt(byte[] data, uint key)
    {
        int length = data.Length;
        if (length < 8) return;
        uint k1 = unchecked(key + (uint)length - 4u);
        uint k2 = key;
        for (int p = (length / 4 - 1) * 4; p >= 0; p -= 4)
        {
            uint w = unchecked((U32(data, p) - k1) ^ k2);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(p, 4), w);
            k2 = unchecked(((k2 - w) >> 7) ^ ((k1 + k2) << 7));
            k1 = unchecked(k1 - 3u);
        }
    }

    private static byte[] UnpackFbx(ReadOnlySpan<byte> input, int unpackedSize, CancellationToken ct)
    {
        byte[] output = new byte[unpackedSize];
        int src = 0;
        int dst = 0;
        int ctl = 1;
        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (ctl == 1)
            {
                if (src >= input.Length) break;
                ctl = input[src++] | 0x100;
            }
            switch (ctl & 3)
            {
                case 0:
                    Require(src < input.Length, "Truncated FBX literal.");
                    output[dst++] = input[src++];
                    break;
                case 1:
                {
                    if (src >= input.Length) return output;
                    int count = Math.Min(input[src++] + 2, output.Length - dst);
                    Require(src + count <= input.Length, "Truncated FBX literal run.");
                    input.Slice(src, count).CopyTo(output.AsSpan(dst, count));
                    src += count;
                    dst += count;
                    break;
                }
                case 2:
                {
                    if (src + 2 > input.Length) return output;
                    int val = (input[src++] << 8) | input[src++];
                    int count = Math.Min((val & 0x1F) + 4, output.Length - dst);
                    int offset = val >> 5;
                    Wave7Batch1Helper.CopyOverlapped(output, dst - offset - 1, dst, count);
                    dst += count;
                    break;
                }
                case 3:
                {
                    if (src >= input.Length) return output;
                    int exctl = input[src++];
                    int count = exctl & 0x3F;
                    switch (exctl >> 6)
                    {
                        case 0:
                            if (src >= input.Length) return output;
                            count = Math.Min(((count << 8) | input[src++]) + 0x102, output.Length - dst);
                            Require(src + count <= input.Length, "Truncated FBX extended literal run.");
                            input.Slice(src, count).CopyTo(output.AsSpan(dst, count));
                            src += count;
                            dst += count;
                            break;
                        case 1:
                            if (src + 2 > input.Length) return output;
                            int val = (input[src++] << 8) | input[src++];
                            count = Math.Min(((count << 5) | (val & 0x1F)) + 0x24, output.Length - dst);
                            int offset = val >> 5;
                            Wave7Batch1Helper.CopyOverlapped(output, dst - offset - 1, dst, count);
                            dst += count;
                            break;
                        case 3:
                            Require(src + count <= input.Length, "Truncated FBX skip.");
                            src += count;
                            ctl = 1 << 2;
                            break;
                    }
                    break;
                }
            }
            ctl >>= 2;
        }
        return output;
    }
}
