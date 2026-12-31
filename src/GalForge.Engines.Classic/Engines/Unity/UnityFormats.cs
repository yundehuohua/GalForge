// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
using System.Security.Cryptography;

namespace GalForge.Engines.Classic;

// Unity BIN/IDX AES-CBC archive (ref ArcFormats/Unity/ArcBIN.cs, Wave6Schemes "BIN/IDX")
public sealed class UnityBinIdxArchiveFormat()
    : ClassicFormat("archive.unity.binidx", "Unity BIN/IDX", "Unity", ".bin"), IArchiveFormat
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 16 || l.MaxProbeBytes < 16 || (s.Length & 15) != 0 ||
            Wave6Batch5Helper.IsAllZeroOrStandard(s, l))
            return false;

        // BIN contains only AES-CBC ciphertext, so it has no signature of its own. Reject
        // block-aligned plaintext containers such as Escu:de "mdb\0" databases so they are
        // not mistaken for Unity archives requiring a companion .idx.
        Span<byte> head = stackalloc byte[4];
        s.ReadExactlyAt(0, head);
        return !head.SequenceEqual("mdb\0"u8) && LooksLikeCiphertext(s, l);
    }

    private static bool LooksLikeCiphertext(IBinarySource s, ResourceLimits l)
    {
        int sampleLength = (int)Math.Min(s.Length, Math.Min(l.MaxProbeBytes, 4096));
        if (sampleLength < 16) return false;
        byte[] sample = new byte[sampleLength];
        s.ReadExactlyAt(0, sample);
        Span<int> frequency = stackalloc int[256];
        frequency.Clear();
        int zeros = 0, maxFrequency = 0;
        foreach (byte value in sample)
        {
            if (value == 0) zeros++;
            int count = ++frequency[value];
            if (count > maxFrequency) maxFrequency = count;
        }
        // AES-CBC output is uniformly random. Reject plaintext scripts/containers whose
        // sample is dominated by zero padding or a single repeated byte.
        if (zeros * 8 > sampleLength || maxFrequency * 4 > sampleLength) return false;
        if (sampleLength < 256) return true;
        double entropy = 0;
        for (int i = 0; i < frequency.Length; i++)
        {
            int count = frequency[i];
            if (count == 0) continue;
            double p = count / (double)sampleLength;
            entropy -= p * Math.Log2(p);
        }
        return entropy >= 6.5;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid Unity BIN container.");
            string idxFile = Path.GetFileName(Path.ChangeExtension(virtualName, ".idx"));
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Unity BIN requires companion index '{idxFile}'.");

            var openedIdx = await context.CompanionResolver.TryOpenCompanionAsync(idxFile, context).ConfigureAwait(false);
            if (!openedIdx.IsSuccess)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing Unity IDX companion '{idxFile}'.");

            byte[] idxBytes;
            using (var idxSource = openedIdx.Value)
                idxBytes = Bytes(idxSource, 0, idxSource.Length, context.Limits.MaxIndexBytes, context.CancellationToken);

            var candidates = LoadCandidateKeys(context);
            if (candidates.Count == 0)
                throw Protected(true, "unity_bin_key", "unity_bin_iv");

            foreach (var (key, iv) in candidates)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (key.Length is not (16 or 24 or 32) || iv.Length != 16) continue;
                var items = TryParseIndex(source, idxBytes, key, iv, context);
                if (items is not null && items.Count > 0)
                    return Result<IArchiveSession>.Ok(new Wave6Batch5Helper.CustomSession(this, virtualName, source, items));
            }
            throw Protected(false, "unity_bin_key", "unity_bin_iv");
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException or CryptographicException)
        {
            return Failure<IArchiveSession>(e, virtualName);
        }
    }

    private List<(byte[] Key, byte[] IV)> LoadCandidateKeys(OperationContext context)
    {
        var list = new List<(byte[] Key, byte[] IV)>();
        string? customKey = Key(context, "unity_bin_key");
        string? customIv = Key(context, "unity_bin_iv");
        if (!string.IsNullOrWhiteSpace(customKey) && !string.IsNullOrWhiteSpace(customIv))
        {
            list.Add((ParseKeyMaterial(customKey), ParseKeyMaterial(customIv)));
        }
        foreach (var obj in Wave6Schemes.GetObjectValues("BIN/IDX", "KnownKeys"))
        {
            if (obj.ValueKind == JsonValueKind.Object &&
                obj.TryGetProperty("Key", out var kEl) &&
                obj.TryGetProperty("IV", out var ivEl))
            {
                byte[]? k = Wave6Schemes.DecodeBase64(kEl);
                byte[]? iv = Wave6Schemes.DecodeBase64(ivEl);
                if (k is not null && iv is not null)
                    list.Add((k, iv));
            }
        }
        return list;
    }

    private static byte[] ParseKeyMaterial(string text)
    {
        string trimmed = text.Trim();
        string hex = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? trimmed[2..] : trimmed;
        if (hex.Length is 32 or 48 or 64 && hex.All(Uri.IsHexDigit))
            return Convert.FromHexString(hex);
        byte[] utf8 = Encoding.UTF8.GetBytes(trimmed);
        if (utf8.Length is 16 or 24 or 32)
            return utf8;
        return Convert.FromBase64String(trimmed);
    }

    private static List<Wave6Batch5Helper.SessionItem>? TryParseIndex(
        IBinarySource source, byte[] idxBytes, byte[] key, byte[] iv, OperationContext context)
    {
        try
        {
            using var aes = Aes.Create();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            aes.Key = key;
            aes.IV = iv;

            var items = new List<Wave6Batch5Helper.SessionItem>();
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var nextSuffix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int pos = 0;

            while (pos < idxBytes.Length)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (pos + 4 > idxBytes.Length) return null;
                int recLen = I32(idxBytes, pos);
                pos += 4;
                if (recLen <= 0 || recLen > idxBytes.Length - pos) return null;

                byte[] plain;
                using (var decryptor = aes.CreateDecryptor())
                    plain = decryptor.TransformFinalBlock(idxBytes, pos, recLen);
                pos += recLen;

                var map = ReadFixMap(plain);
                if (map is null ||
                    !map.TryGetValue("fileName", out var nameObj) || nameObj is not string rawName ||
                    !map.TryGetValue("index", out var offObj) ||
                    !map.TryGetValue("size", out var sizeObj))
                    return null;

                long entryOff = ConvertToLong(offObj);
                long entrySize = ConvertToLong(sizeObj);
                if (entryOff < 0 || entrySize < 0 || entryOff > source.Length || entrySize > source.Length - entryOff)
                    return null;

                string safeName = Wave6Batch5Helper.Deduplicate(
                    Wave6Batch5Helper.SanitizeName(rawName, $"entry_{items.Count}"), used, nextSuffix);
                Size(items.Count + 1L, context.Limits.MaxEntryCount);

                byte[] capturedKey = key, capturedIv = iv;
                long capturedOff = entryOff, capturedSize = entrySize;
                items.Add(new(safeName, capturedOff, capturedSize, capturedSize, ctx =>
                {
                    byte[] enc = Bytes(source, capturedOff, capturedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    using var entryAes = Aes.Create();
                    entryAes.Mode = CipherMode.CBC;
                    entryAes.Padding = PaddingMode.PKCS7;
                    entryAes.Key = capturedKey;
                    entryAes.IV = capturedIv;
                    using var dec = entryAes.CreateDecryptor();
                    return new MemoryBinarySource(dec.TransformFinalBlock(enc, 0, enc.Length));
                }));
            }
            return items;
        }
        catch (Exception e) when (BadInput(e) || e is CryptographicException)
        {
            return null;
        }
    }

    private static long ConvertToLong(object? v) => v switch
    {
        int i => i,
        sbyte sb => sb,
        short s => s,
        long l => l,
        _ => throw new FormatException("Invalid BIN/IDX integer field.")
    };

    private static Dictionary<string, object?>? ReadFixMap(byte[] data)
    {
        int pos = 0;
        if (pos >= data.Length) return null;
        int header = data[pos++];
        if (header is < 0x80 or > 0x8F) return null;
        int fieldCount = header & 0x0F;
        var map = new Dictionary<string, object?>(fieldCount, StringComparer.Ordinal);
        for (int i = 0; i < fieldCount; i++)
        {
            if (pos >= data.Length) return null;
            int ktag = data[pos++];
            if (ktag is < 0xA0 or > 0xBF) return null;
            int klen = ktag & 0x1F;
            if (pos + klen > data.Length) return null;
            string fieldKey = Encoding.UTF8.GetString(data, pos, klen);
            pos += klen;
            map[fieldKey] = ReadField(data, ref pos);
        }
        return map;
    }

    private static object? ReadField(byte[] data, ref int pos)
    {
        if (pos >= data.Length) throw new FormatException("Truncated BIN/IDX field.");
        int tag = data[pos++];
        if (tag < 0x80) return tag;
        if (tag is >= 0xA0 and < 0xC0)
        {
            int len = tag & 0x1F;
            Bounds(pos, len, data.Length);
            string s = Encoding.UTF8.GetString(data, pos, len);
            pos += len;
            return s;
        }
        switch (tag)
        {
            case 0xD0:
                Bounds(pos, 1, data.Length);
                return (sbyte)data[pos++];
            case 0xD1:
                Bounds(pos, 2, data.Length);
                short s16 = BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(pos, 2));
                pos += 2;
                return s16;
            case 0xD2:
                Bounds(pos, 4, data.Length);
                int s32 = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(pos, 4));
                pos += 4;
                return s32;
            case 0xDA:
                Bounds(pos, 2, data.Length);
                int len16 = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos, 2));
                pos += 2;
                Bounds(pos, len16, data.Length);
                string str = Encoding.UTF8.GetString(data, pos, len16);
                pos += len16;
                return str;
            default:
                throw new FormatException($"Unsupported BIN/IDX field tag 0x{tag:X2}.");
        }
    }
}

// Unity DSM encrypted script container (ref ArcFormats/Unity/ArcDSM.cs)
public sealed class UnityDsmArchiveFormat()
    : ClassicArchive("archive.unity.dsm", "Unity DSM", "Unity", ".dsm")
{
    private const string DefaultPassword = "pass";
    private static readonly byte[] DefaultSalt = Encoding.UTF8.GetBytes("saltは必ず8バイト以上");

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!string.Equals(Path.GetFileName(name), "data.dsm", StringComparison.OrdinalIgnoreCase))
            return false;
        if (s.Length < 7 || l.MaxProbeBytes < 7) return false;
        int take = (int)Math.Min(s.Length, Math.Min(l.MaxProbeBytes, 64));
        byte[] head = new byte[take];
        s.ReadExactlyAt(0, head);
        if (head[0] != 0xEF || head[1] != 0xBB || head[2] != 0xBF) return false;
        for (int i = 3; i < head.Length; i++)
        {
            byte b = head[i];
            if (b is not ((>= (byte)'A' and <= (byte)'Z') or (>= (byte)'a' and <= (byte)'z') or
                          (>= (byte)'0' and <= (byte)'9') or (byte)'+' or (byte)'/' or (byte)'=' or
                          (byte)'\r' or (byte)'\n'))
                return false;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        string password = Key(c, "dsm_password") ?? DefaultPassword;
        long estimated = checked(s.Length / 4 * 3);
        return
        [
            new("data.txt", 0, s.Length, estimated, ctx =>
            {
                byte[] raw = Bytes(s, 0, s.Length, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                int start = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF ? 3 : 0;
                string b64 = Encoding.UTF8.GetString(raw, start, raw.Length - start).Trim();
                byte[] cipher = Convert.FromBase64String(b64);
                byte[] keyIv = Rfc2898DeriveBytes.Pbkdf2(
                    Encoding.UTF8.GetBytes(password), DefaultSalt, 1000, HashAlgorithmName.SHA1, 48);
                using var aes = Aes.Create();
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = keyIv[..32];
                aes.IV = keyIv[32..48];
                using var dec = aes.CreateDecryptor();
                return dec.TransformFinalBlock(cipher, 0, cipher.Length);
            })
        ];
    }
}

// Unity SpVM DAT/INF archive with safe bounded NRBF parser (ref ArcFormats/Unity/ArcSpVM.cs)
public sealed class UnitySpVmArchiveFormat()
    : ClassicFormat("archive.unity.spvm", "Unity SpVM DAT/INF", "Unity", ".bytes"), IArchiveFormat
{
    private const string DatSuffix = "DAT.bytes";
    private const string InfSuffix = "INF.bytes";

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        name.EndsWith(DatSuffix, StringComparison.OrdinalIgnoreCase) &&
        s.Length > 0 && l.MaxProbeBytes > 0 &&
        !Wave6Batch5Helper.IsAllZeroOrStandard(s, l);

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid Unity SpVM DAT archive.");
            string fileName = Path.GetFileName(virtualName);
            string infName = string.Concat(fileName.AsSpan(0, fileName.Length - DatSuffix.Length), InfSuffix);
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Unity SpVM requires companion '{infName}'.");

            var openedInf = await context.CompanionResolver.TryOpenCompanionAsync(infName, context).ConfigureAwait(false);
            if (!openedInf.IsSuccess)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing Unity SpVM companion '{infName}'.");

            byte[] infBytes;
            using (var infSource = openedInf.Value)
                infBytes = Bytes(infSource, 0, infSource.Length, context.Limits.MaxIndexBytes, context.CancellationToken);

            var reader = new LinkerListNrbfReader(infBytes, context.Limits.MaxEntryCount, context.CancellationToken);
            var list = reader.ReadEntries();
            Require(list.Count > 0, "Empty Unity SpVM INF index.");

            var items = new List<Wave6Batch5Helper.SessionItem>(list.Count);
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var nextSuffix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < list.Count; i++)
            {
                var (entryName, off, size) = list[i];
                Bounds(off, size, source.Length);
                string safe = Wave6Batch5Helper.Deduplicate(
                    Wave6Batch5Helper.SanitizeName(entryName, $"entry_{i}"), used, nextSuffix);
                long capturedOff = off, capturedSize = size;
                items.Add(new(safe, capturedOff, capturedSize, capturedSize, _ => source.Slice(capturedOff, capturedSize)));
            }
            return Result<IArchiveSession>.Ok(new Wave6Batch5Helper.CustomSession(this, virtualName, source, items));
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(e, virtualName);
        }
    }

    // Minimal, non-executing NRBF parser strictly whitelisted for List<SpVM.Library.LinkerInfo>.
    private sealed class LinkerListNrbfReader(byte[] data, int maxEntries, CancellationToken ct)
    {
        private const int MaxDepth = 16;
        private readonly Dictionary<int, object> _objects = [];
        private readonly Dictionary<int, ClassMeta> _meta = [];
        private readonly long _maxRecords = checked((long)Math.Max(maxEntries, 0) * 6L + 2048L);
        private int _pos;
        private int _rootId;
        private bool _ended;
        private long _records;

        private sealed record ClassMeta(int Id, string Name, string[] Fields, byte[] Types, byte?[] PrimTypes);
        private sealed record Obj(string Name, Dictionary<string, object?> Fields);
        private sealed record Ref(int Id);

        public List<(string Name, long Offset, long Size)> ReadEntries()
        {
            Require(data.Length >= 17 && data[0] == 0, "Invalid SpVM NRBF stream.");
            while (!_ended && _pos < data.Length)
            {
                ct.ThrowIfCancellationRequested();
                ReadRecord(0);
            }
            Obj? root = _ended && _objects.TryGetValue(_rootId, out var rootObj) ? rootObj as Obj : null;
            Require(root is not null, "Missing SpVM NRBF root List.");
            Require(root!.Name.StartsWith("System.Collections.Generic.List`1[[SpVM.Library.LinkerInfo", StringComparison.Ordinal),
                "Disallowed SpVM NRBF root type.");

            int count = root.Fields.TryGetValue("_size", out var szObj) && szObj is int sz ? sz : 0;
            Require(count >= 0 && count <= maxEntries, "Invalid SpVM List size.");
            if (count == 0) return [];

            Require(root.Fields.TryGetValue("_items", out var itemsObj), "Missing SpVM _items field.");
            object? resolvedItems = Deref(itemsObj);
            Require(resolvedItems is object?[] itemsArr && count <= itemsArr.Length, "Invalid SpVM _items array.");
            var arr = (object?[])resolvedItems!;

            var result = new List<(string, long, long)>(count);
            for (int i = 0; i < count; i++)
            {
                object? elem = Deref(arr[i]);
                Require(elem is Obj { Name: "SpVM.Library.LinkerInfo" }, "Invalid SpVM LinkerInfo element.");
                var fields = ((Obj)elem!).Fields;
                object? nameVal = Deref(GetField(fields, "<name>k__BackingField", "name"));
                object? offVal = GetField(fields, "<offset>k__BackingField", "offset");
                object? sizeVal = GetField(fields, "<size>k__BackingField", "size");
                Require(nameVal is string && offVal is int && sizeVal is int, "Invalid SpVM LinkerInfo fields.");
                result.Add(((string)nameVal!, (int)offVal!, (int)sizeVal!));
            }
            return result;
        }

        private static object? GetField(Dictionary<string, object?> map, string primary, string fallback) =>
            map.TryGetValue(primary, out var v) ? v : map.TryGetValue(fallback, out v) ? v : null;

        private object? Deref(object? value) =>
            value is Ref r ? (_objects.TryGetValue(r.Id, out var target) ? target : throw new InvalidDataException("Unresolved NRBF ref.")) : value;

        private static bool IsAllowedType(string name) =>
            name == "SpVM.Library.LinkerInfo" ||
            name == "SpVM.Library.LinkerInfo[]" ||
            name.StartsWith("System.Collections.Generic.List`1[[SpVM.Library.LinkerInfo", StringComparison.Ordinal);

        private object? ReadValueRecord(int depth)
        {
            while (true)
            {
                Require(_pos < data.Length, "Unexpected end of SpVM NRBF stream.");
                if (data[_pos] == 12) { ReadRecord(depth); continue; }
                return ReadRecord(depth);
            }
        }

        private object? ReadRecord(int depth)
        {
            Require(depth <= MaxDepth && ++_records <= _maxRecords, "SpVM NRBF limit exceeded.");
            byte rec = ReadByte();
            switch (rec)
            {
                case 0:
                    Require(_pos == 1 && _rootId == 0, "Unexpected NRBF header.");
                    _rootId = ReadI32();
                    _ = ReadI32();
                    Require(ReadI32() == 1 && ReadI32() == 0, "Unsupported NRBF version.");
                    return null;
                case 1:
                {
                    int id = ReadI32(), metaId = ReadI32();
                    Require(_meta.TryGetValue(metaId, out var m), "Unknown NRBF class metadata.");
                    return ReadMembers(id, m!, depth + 1);
                }
                case 4:
                case 5:
                {
                    int id = ReadI32();
                    string className = ReadStr();
                    Require(IsAllowedType(className), "Disallowed SpVM NRBF class.");
                    int count = ReadI32();
                    Require(count is >= 0 and <= 16, "Invalid SpVM NRBF member count.");
                    string[] names = new string[count];
                    for (int i = 0; i < count; i++) names[i] = ReadStr();
                    byte[] types = new byte[count];
                    for (int i = 0; i < count; i++) types[i] = ReadByte();
                    byte?[] prims = new byte?[count];
                    for (int i = 0; i < count; i++)
                    {
                        switch (types[i])
                        {
                            case 0:
                                byte pt = ReadByte();
                                Require(pt is 8 or 9, "Disallowed SpVM primitive type.");
                                prims[i] = pt;
                                break;
                            case 1:
                                break;
                            case 3:
                                Require(IsAllowedType(ReadStr()), "Disallowed SpVM system class member.");
                                break;
                            case 4:
                                string tname = ReadStr();
                                _ = ReadI32();
                                Require(IsAllowedType(tname), "Disallowed SpVM class member.");
                                break;
                            default:
                                throw new InvalidDataException($"Unsupported SpVM member type {types[i]}.");
                        }
                    }
                    if (rec == 5) _ = ReadI32();
                    var meta = new ClassMeta(id, className, names, types, prims);
                    Require(_meta.TryAdd(id, meta), "Duplicate SpVM metadata id.");
                    return ReadMembers(id, meta, depth + 1);
                }
                case 6:
                {
                    int id = ReadI32();
                    string s = ReadStr();
                    Register(id, s);
                    return s;
                }
                case 7:
                {
                    int id = ReadI32();
                    Require(ReadByte() == 0 && ReadI32() == 1, "Unsupported SpVM array kind.");
                    int len = ReadI32();
                    Size(len, Math.Max(maxEntries, 1024));
                    byte elemType = ReadByte();
                    Require(elemType is 3 or 4, "Unsupported SpVM array element type.");
                    Require(IsAllowedType(ReadStr()), "Disallowed SpVM array element class.");
                    if (elemType == 4) _ = ReadI32();
                    var arr = new object?[len];
                    for (int idx = 0; idx < len;)
                    {
                        ct.ThrowIfCancellationRequested();
                        Require(_pos < data.Length, "Truncated SpVM array.");
                        byte next = data[_pos];
                        if (next is 13 or 14)
                        {
                            _pos++;
                            int nulls = next == 13 ? ReadByte() : ReadI32();
                            Require(nulls > 0 && nulls <= len - idx, "Invalid SpVM null run.");
                            idx += nulls;
                        }
                        else
                        {
                            arr[idx++] = ReadValueRecord(depth + 1);
                        }
                    }
                    Register(id, arr);
                    return arr;
                }
                case 9:
                    return new Ref(ReadI32());
                case 10:
                    return null;
                case 11:
                    Require(depth == 0, "Unexpected SpVM MessageEnd.");
                    _ended = true;
                    return null;
                case 12:
                    _ = ReadI32();
                    _ = ReadStr();
                    return null;
                default:
                    throw new InvalidDataException($"Unsupported SpVM NRBF record {rec}.");
            }
        }

        private Obj ReadMembers(int id, ClassMeta meta, int depth)
        {
            var dict = new Dictionary<string, object?>(meta.Fields.Length, StringComparer.Ordinal);
            for (int i = 0; i < meta.Fields.Length; i++)
            {
                dict[meta.Fields[i]] = meta.Types[i] == 0
                    ? (meta.PrimTypes[i] == 8 ? (object)ReadI32() : ReadI64())
                    : ReadValueRecord(depth);
            }
            var obj = new Obj(meta.Name, dict);
            Register(id, obj);
            return obj;
        }

        private void Register(int id, object value)
        {
            Require(id != 0 && _objects.TryAdd(id, value), "Invalid SpVM NRBF object id.");
        }

        private byte ReadByte() { Require(_pos < data.Length, "Truncated NRBF byte."); return data[_pos++]; }
        private int ReadI32() { Bounds(_pos, 4, data.Length); int v = I32(data, _pos); _pos += 4; return v; }
        private long ReadI64() { Bounds(_pos, 8, data.Length); long v = Wave2.I64(data, _pos); _pos += 8; return v; }

        private string ReadStr()
        {
            int len = 0, shift = 0;
            while (true)
            {
                Require(shift <= 28, "Invalid NRBF string length.");
                byte b = ReadByte();
                if (shift == 28 && (b & 0xF8) != 0) throw new InvalidDataException("NRBF string overflow.");
                len |= (b & 0x7F) << shift;
                if ((b & 0x80) == 0) break;
                shift += 7;
            }
            Bounds(_pos, len, data.Length);
            string s = Utf8.GetString(data.AsSpan(_pos, len));
            _pos += len;
            return s;
        }
    }
}

// Unity PMaster DAT archive (ref ArcFormats/Unity/PMaster/ArcDAT.cs)
public sealed class UnityPMasterDatArchiveFormat()
    : ClassicArchive("archive.unity.pmaster", "Unity PMaster DAT", "Unity", ".dat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length <= 0x414 || l.MaxProbeBytes < 0x410) return false;
        byte[] head = new byte[16];
        s.ReadExactlyAt(0, head);
        if (Wave6Batch5Helper.StartsWithStandardMagic(head)) return false;

        byte[] header = new byte[0x400];
        s.ReadExactlyAt(0, header);
        long count = 0;
        for (int i = 0; i < 0x400; i += 4)
        {
            int bucket = I32(header, i);
            if (bucket < 0) return false;
            count += bucket;
            if (count > l.MaxEntryCount) return false;
        }
        if (count <= 0) return false;
        long indexLen = count * 0x10L;
        if (indexLen > l.MaxIndexBytes || 0x400L + indexLen >= s.Length) return false;

        byte[] first = new byte[16];
        s.ReadExactlyAt(0x400, first);
        DecryptData(first, U32(header, 0xD4));
        int namePos = I32(first, 0);
        uint firstOff = U32(first, 4);
        uint firstSize = U32(first, 8);
        long namesStart = 0x400L + indexLen;
        if (firstOff <= namesStart || firstOff >= s.Length || (long)firstOff + firstSize > s.Length)
            return false;
        long namesLen = firstOff - namesStart;
        if (namePos < 0 || namePos >= namesLen || namesLen > l.MaxIndexBytes)
            return false;
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        byte[] header = Bytes(s, 0, 0x400, 0x400, c.CancellationToken);
        long total = 0;
        for (int i = 0; i < 0x400; i += 4)
        {
            int bucket = I32(header, i);
            Require(bucket >= 0, "Invalid PMaster bucket count.");
            total = checked(total + bucket);
        }
        int count = Size(total, c.Limits.MaxEntryCount);
        Require(count > 0, "Empty PMaster archive.");
        long indexLen = checked((long)count * 0x10L);
        byte[] index = Bytes(s, 0x400, indexLen, c.Limits.MaxIndexBytes, c.CancellationToken);
        DecryptData(index, U32(header, 0xD4));

        long namesStart = checked(0x400L + indexLen);
        uint firstOff = U32(index, 4);
        Require(firstOff > namesStart && firstOff < s.Length, "Invalid PMaster names range.");
        byte[] names = Bytes(s, namesStart, firstOff - namesStart, c.Limits.MaxIndexBytes, c.CancellationToken);
        DecryptData(names, U32(header, 0x5C));

        var items = new List<Item>(count);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nextSuffix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * 16;
            int namePos = I32(index, p);
            Require(namePos >= 0 && namePos < names.Length, "Invalid PMaster name offset.");
            int nul = names.AsSpan(namePos).IndexOf((byte)0);
            int nameLen = nul < 0 ? names.Length - namePos : nul;
            string entryName = Wave6Batch5Helper.Deduplicate(
                Wave6Batch5Helper.SanitizeName(NameLenient(names.AsSpan(namePos, nameLen)), $"entry_{i}"),
                used, nextSuffix);
            long off = U32(index, p + 4);
            long size = U32(index, p + 8);
            uint entryKey = U32(index, p + 12);
            Bounds(off, size, s.Length);
            items.Add(new(entryName, off, size, size, ctx =>
            {
                byte[] data = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                DecryptData(data, entryKey);
                return data;
            }));
        }
        return items;
    }

    private static void DecryptData(byte[] data, uint seed)
    {
        byte[] key = GenerateKey(seed);
        for (int i = 0; i < data.Length; i++)
        {
            byte b = data[i];
            b ^= key[i & 0xFF];
            b = unchecked((byte)(b + 0x4D));
            b = unchecked((byte)(b + key[i % 0x2B]));
            b = unchecked((byte)(b - key[i & 0xFF]));
            b ^= 0x23;
            data[i] = b;
        }
    }

    private static byte[] GenerateKey(uint seed)
    {
        byte[] key = new byte[256];
        uint n = unchecked(seed * 2281u + 59455u);
        uint n2 = (n << 17) ^ n;
        for (int i = 0; i < 256; i++)
        {
            n >>= 5;
            n ^= n2;
            n = unchecked(n * 471u);
            n = unchecked(n - seed);
            n = unchecked(n + n2);
            n2 = unchecked(n + 87u);
            n ^= n2 & 91u;
            key[i] = (byte)n;
            n >>= 1;
        }
        return key;
    }
}

// Unity Utage XOR-encrypted PNG/JPEG image decoder (ref ArcFormats/Unity/Utage/ImageUTAGE.cs)
public sealed class UnityUtageImageDecoder()
    : ClassicImage("image.unity.utage", "Unity Utage Image", "Unity", ".utage", ".png", ".jpg", ".jpeg")
{
    private static readonly byte[] DefaultKey = Encoding.UTF8.GetBytes("InputOriginalKey");

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 24 || l.MaxProbeBytes < 8) return false;
        byte[] head = new byte[8];
        s.ReadExactlyAt(0, head);
        if (Wave6Batch5Helper.StartsWithStandardMagic(head)) return false;
        Decrypt(head, DefaultKey);
        if (head.AsSpan().SequenceEqual(Wave6Batch5Helper.PngHeader)) return true;
        return head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF &&
               head[3] is 0xE0 or 0xE1 or 0xE2 or 0xDB or 0xEE or 0xC0 or 0xC2;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        string? custom = Key(c, "utage_key");
        byte[] key = string.IsNullOrEmpty(custom) ? DefaultKey : Encoding.UTF8.GetBytes(custom);
        Require(key.Length > 0, "Empty Utage image key.");
        byte[] data = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        Decrypt(data, key);
        var (w, h, rgba) = SkiaImageRgba.Decode(data, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private static void Decrypt(byte[] buffer, byte[] key)
    {
        int keyLen = key.Length;
        for (int i = 0; i < buffer.Length; i++)
        {
            byte k = key[i % keyLen];
            if (buffer[i] != 0 && buffer[i] != k)
                buffer[i] ^= k;
        }
    }
}
