namespace GalForge.Engines.Classic;

/// <summary>Receives the concatenated, inflated file and its XP3 adlr value.</summary>
public interface IXp3Transform
{
    void Apply(Span<byte> file, uint checksum);
}

public sealed class Xp3ArchiveFormat(IXp3Transform? transform = null)
    : ClassicArchive("archive.xp3", "Kirikiri XP3", "Kirikiri", ".xp3")
{
    private sealed record Segment(long Offset, long Size, long Raw, bool Compressed);
    private sealed record FileInfo(string Name, bool Protected, uint? Hash, List<Segment> Parts,
        long Packed, long Raw, Dictionary<string, string> Attributes);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        s.Length >= 19 && Magic(s, [88, 80, 51, 13, 10, 32, 10, 26, 139, 103, 1]);

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        var aliases = new Dictionary<uint, string>();
        var files = new List<FileInfo>();
        var visited = new HashSet<long>();
        bool sawCustomProtectionChunk = false;
        int skippedFileEntries = 0;
        long pointer = 11, used = 0;
        while (true)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            long offset = s.ReadInt64LE(pointer);
            Require(offset >= 19 && visited.Add(offset), "Invalid or cyclic XP3 index.");
            Size(visited.Count, c.Limits.MaxEntryCount);
            byte flags = s.ReadUInt8(offset);
            if ((flags & 0x7e) != 0) throw Protected(true, "xp3_xor_key", "xp3_cxdec_scheme");
            long size = s.ReadInt64LE(checked(offset + 1));
            bool zipped = (flags & 1) != 0;
            long raw = zipped ? s.ReadInt64LE(checked(offset + 9)) : size;
            long start = checked(offset + (zipped ? 17 : 9));
            long available = c.Limits.MaxIndexBytes - used;
            var bytes = Bytes(s, start, size, available);
            if (zipped) bytes = Inflate(bytes, raw, available, allowTrailingPadding: true);
            used = checked(used + Math.Max(size, raw));
            using var index = new MemoryBinarySource(bytes);
            foreach (var (id, pos, length) in Chunks(index))
            {
                using var chunk = index.Slice(pos, length);
                if (id == "File")
                {
                    var parsed = TryParseFile(chunk, s.Length, c.Limits);
                    if (parsed is null)
                    {
                        skippedFileEntries++;
                    }
                    else
                    {
                        Size(files.Count + 1L, c.Limits.MaxEntryCount);
                        files.Add(parsed);
                    }
                }
                else if (id is "hnfn" or "smil" or "eliF" or "Yuzu")
                {
                    if (chunk.Length >= 6)
                    {
                        uint aliasHash = chunk.ReadUInt32LE(0);
                        if (TryFileName(chunk, 4, out string? aliasName))
                        {
                            Size(aliases.Count + 1L, c.Limits.MaxEntryCount);
                            aliases[aliasHash] = aliasName!;
                        }
                    }
                }
                else if (id.Length == 4 && id[3] == ':')
                {
                    // Yuzusoft / Kirikiri Z encrypted name table markers such as yuz:, sen:, dls:.
                    sawCustomProtectionChunk = true;
                }
            }
            if ((flags & 128) == 0) break;
            pointer = checked(start + size);
        }

        var resolvedFiles = new List<(FileInfo File, string Path)>(files.Count);
        foreach (var file in files)
        {
            string path = file.Hash is uint h && aliases.TryGetValue(h, out var alias) ? alias : file.Name;
            if (IsInvalidOrDecoyPath(path))
            {
                skippedFileEntries++;
                continue;
            }
            resolvedFiles.Add((file, path));
        }

        if (resolvedFiles.Count == 0 && (sawCustomProtectionChunk || skippedFileEntries > 0))
        {
            throw Protected(true, "xp3_xor_key", "xp3_cxdec_scheme");
        }

        IXp3Transform? selected = transform;
        foreach (var (file, path) in resolvedFiles)
        {
            if (file.Protected) selected ??= FromKeys(c);
            var first = file.Parts[0];
            bool direct = !file.Protected && file.Parts.Count == 1 && !first.Compressed;
            yield return new(path, direct ? first.Offset : 0, file.Packed, file.Raw,
                direct ? null : ctx => Extract(s, file, selected, ctx), file.Attributes);
        }
    }

    private static bool IsInvalidOrDecoyPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 0x200 || path.Any(char.IsControl))
            return true;
        string normalized = path.Replace('\\', '/');
        return normalized.Split('/').Any(segment => segment == "..");
    }

    private static IEnumerable<(string Id, long Position, long Length)> Chunks(IBinarySource s, bool allowOversizedInfo = false)
    {
        for (long p = 0; s.Length - p >= 12;)
        {
            string id = Encoding.ASCII.GetString(s.ReadBytesAt(p, 4));
            long length = s.ReadInt64LE(p + 4);
            p += 12;
            if (length < 0)
            {
                if (allowOversizedInfo) yield break;
                Require(false, "Invalid chunk length.");
            }
            if (length > s.Length - p)
            {
                if (allowOversizedInfo && id == "info")
                    length = s.Length - p;
                else if (allowOversizedInfo)
                    yield break;
                else
                    Require(false, "Invalid chunk length.");
            }
            yield return (id, p, length);
            p += length;
        }
    }

    private static bool TryFileName(IBinarySource info, long offset, out string? result)
    {
        result = null;
        if (offset < 0 || info.Length - offset < 2) return false;
        int n = info.ReadUInt16LE(offset);
        long remaining = info.Length - offset - 2;
        try
        {
            if (remaining >= n * 2L)
            {
                result = Wide.GetString(info.ReadBytesAt(offset + 2, n * 2)).TrimEnd('\0');
                return true;
            }
            if (remaining == n)
            {
                result = Name(info.ReadBytesAt(offset + 2, n));
                return true;
            }
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
        return false;
    }

    private static FileInfo? TryParseFile(IBinarySource chunk, long end, ResourceLimits limits)
    {
        var parts = new List<Segment>();
        var attributes = new Dictionary<string, string>();
        string? path = null;
        uint? hash = null;
        bool encrypted = false;
        long rawSum = 0, packedSum = 0;
        foreach (var (id, pos, length) in Chunks(chunk, allowOversizedInfo: true))
        {
            using var field = chunk.Slice(pos, length);
            switch (id)
            {
                case "info":
                    if (path is not null || field.Length < 22) return null;
                    encrypted = (field.ReadUInt32LE(0) & 0x80000000) != 0;
                    _ = field.ReadInt64LE(4);
                    _ = field.ReadInt64LE(12);
                    if (!TryFileName(field, 20, out path)) return null;
                    break;
                case "segm":
                    if (length % 28 != 0) return null;
                    Size(parts.Count + length / 28, limits.MaxEntryCount);
                    for (long p = 0; p < length; p += 28)
                    {
                        uint method = field.ReadUInt32LE(p);
                        bool compressed = (method & 7u) != 0;
                        long offset = field.ReadInt64LE(p + 4);
                        long unpacked = field.ReadInt64LE(p + 12), size = field.ReadInt64LE(p + 20);
                        if (unpacked < 0 || size < 0 || offset < 0 || size > end - offset) return null;
                        if (!compressed && size != unpacked) return null;
                        if (long.MaxValue - rawSum < unpacked || long.MaxValue - packedSum < size) return null;
                        rawSum += unpacked;
                        packedSum += size;
                        parts.Add(new(offset, size, unpacked, compressed));
                    }
                    break;
                case "time":
                    if (field.Length >= 8) attributes["time"] = field.ReadUInt64LE(0).ToString();
                    break;
                case "hnfn" or "smil" or "eliF" or "Yuzu":
                    if (field.Length >= 6 && TryFileName(field, 4, out string? localAlias))
                        attributes["hnfn"] = localAlias!;
                    break;
                case "adlr":
                    if (field.Length == 4)
                    {
                        hash = field.ReadUInt32LE(0);
                        attributes["adlr"] = hash.Value.ToString("X8");
                    }
                    break;
            }
        }
        if (path is null || parts.Count == 0) return null;
        return new(attributes.GetValueOrDefault("hnfn", path), encrypted, hash, parts, packedSum, rawSum, attributes);
    }

    private byte[] Extract(IBinarySource s, FileInfo file, IXp3Transform? selected, OperationContext ctx)
    {
        long max = ctx.Limits.MaxMemoryCacheBytes;
        var result = new byte[Size(file.Raw, max)];
        int p = 0;
        foreach (var segment in file.Parts)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            if (segment.Compressed)
                Inflate(Bytes(s, segment.Offset, segment.Size, max), segment.Raw, max, allowTrailingPadding: true).CopyTo(result, p);
            else s.ReadExactlyAt(segment.Offset, result.AsSpan(p, (int)segment.Size));
            p += (int)segment.Raw;
        }
        if (file.Protected)
        {
            selected!.Apply(result, file.Hash ?? 0);
            if (file.Hash is uint hash && Adler(result) != hash)
                throw Protected(false, "xp3_xor_key", "xp3_cxdec_scheme");
        }
        return result;
    }

    private IXp3Transform FromKeys(OperationContext c)
    {
        string? xor = Key(c, "xp3_xor_key"), json = Key(c, "xp3_cxdec_scheme");
        if (xor == null && json == null) throw Protected(true, "xp3_xor_key", "xp3_cxdec_scheme");
        try
        {
            if (xor != null)
            {
                string text = xor.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? xor[2..] : xor;
                Require(text.Length is > 0 and <= 8192);
                if (text.Length is 1 or 3 && byte.TryParse(text, out byte single)) return new Xor([single]);
                if (text.Length == 1 && Uri.IsHexDigit(text[0])) text = "0" + text;
                return new Xor(Convert.FromHexString(text));
            }
            Size(json!.Length, c.Limits.MaxMetadataBytes);
            using var doc = JsonDocument.Parse(json, new() { AllowDuplicateProperties = false, MaxDepth = 4 });
            var root = doc.RootElement;
            Require(root.ValueKind == JsonValueKind.Object);
            foreach (var property in root.EnumerateObject())
                Require(property.Name is "mask" or "offset" or "blocks");
            uint mask = root.GetProperty("mask").GetUInt32();
            uint offset = root.GetProperty("offset").GetUInt32();
            var blocks = new Dictionary<uint, byte[]>();
            foreach (var block in root.GetProperty("blocks").EnumerateObject())
            {
                var hex = block.Value.GetString();
                Require(block.Name.Length == 8 && hex?.Length == 16);
                blocks.Add(Convert.ToUInt32(block.Name, 16), Convert.FromHexString(hex!));
            }
            Require(blocks.Count > 0);
            return new ControlBlocks(mask, offset, blocks, this);
        }
        catch (Exception e) when (BadInput(e) || e is InvalidOperationException or KeyNotFoundException)
        { throw Protected(false, "xp3_xor_key", "xp3_cxdec_scheme"); }
    }

    private sealed class Xor(byte[] key) : IXp3Transform
    {
        public void Apply(Span<byte> file, uint checksum)
        {
            for (int i = 0; i < file.Length; i++) file[i] ^= key[i % key.Length];
        }
    }

    // Data-only Cxdec profile. Each caller-provided block is the precomputed output
    // for one hash: two LE positions, two position bytes, uniform byte, reserved zero.
    private sealed class ControlBlocks(uint mask, uint offset, Dictionary<uint, byte[]> blocks, Xp3ArchiveFormat owner)
        : IXp3Transform
    {
        public void Apply(Span<byte> file, uint checksum)
        {
            int split = (int)Math.Min((long)(checksum & mask) + offset, file.Length);
            ApplyRange(file, 0, split, checksum);
            ApplyRange(file, split, file.Length, (checksum >> 16) ^ checksum);
        }

        private void ApplyRange(Span<byte> data, int from, int to, uint hash)
        {
            if (from == to) return;
            if (!blocks.TryGetValue(hash, out var block) || block[7] != 0)
                throw owner.Protected(false, "xp3_cxdec_scheme");
            for (int i = from; i < to; i++) data[i] ^= block[6];
            for (int j = 0; j < 2; j++)
            {
                int index = U16(block, j * 2);
                if (index >= from && index < to) data[index] ^= block[4 + j];
            }
        }
    }
}
