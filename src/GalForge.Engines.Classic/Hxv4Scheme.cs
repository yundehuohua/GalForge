using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;

namespace GalForge.Engines.Classic;

public sealed record Xp3Hxv4Descriptor(long Offset, int Size, ushort Flags);

internal sealed record Xp3EntryTransformContext(
    uint Checksum,
    ulong? Hxv4Id,
    Xp3Hxv4Descriptor? Hxv4,
    ReadOnlyMemory<byte> Hxv4Payload);

internal interface IXp3EntryTransform
{
    void ApplyEntry(Span<byte> file, Xp3EntryTransformContext context);
}

internal sealed class Hxv4SchemeTransform : IXp3Transform, IXp3EntryTransform
{
    private const int MaxSpecialIndexBytes = 64 * 1024 * 1024;
    private const int MaxArrayCount = 2_000_000;
    private const int MaxDictionaryCount = 1_000_000;
    private const int MaxStringCharacters = 1_000_000;
    private const int MaxDepth = 128;

    private readonly byte[] _key;
    private readonly byte[] _nonce0;
    private readonly byte[] _nonce1;
    private readonly byte[] _parameterBytes;
    private readonly Hxv4NativeFilterManager _filterManager;
    private Xp3Hxv4Descriptor? _cachedDescriptor;
    private int _cachedPayloadLength;
    private Hxv4IndexSnapshot? _cachedIndex;

    private Hxv4SchemeTransform(
        byte[] key,
        byte[] nonce0,
        byte[] nonce1,
        byte[] parameterBytes,
        Hxv4NativeFilterManager filterManager)
    {
        _key = key;
        _nonce0 = nonce0;
        _nonce1 = nonce1;
        _parameterBytes = parameterBytes;
        _filterManager = filterManager;
    }

    public static Hxv4SchemeTransform Parse(JsonElement root)
    {
        EnsureOnlyProperties(root,
            "profile", "key", "nonce0", "nonce1", "params", "controlTable", "holderLow", "holderHigh");
        byte[] key = ReadHex(root, "key", 32);
        byte[] nonce0 = ReadHex(root, "nonce0", 24);
        byte[] nonce1 = ReadHex(root, "nonce1", 24);
        byte[] parameterBytes = ReadHex(root, "params", Hxv4Crypto.ParameterBytes);
        uint[] table = ReadControlTable(root);
        uint holderLow = ReadUInt32(root, "holderLow");
        uint holderHigh = ReadUInt32(root, "holderHigh");
        var manager = new Hxv4NativeFilterManager(parameterBytes, table, holderLow, holderHigh);
        return new Hxv4SchemeTransform(key, nonce0, nonce1, parameterBytes, manager);
    }

    public void Apply(Span<byte> file, uint checksum) =>
        throw new InvalidDataException("HXV4 条目必须提供 Hxv4 标识和 Special index。");

    public void ApplyEntry(Span<byte> file, Xp3EntryTransformContext context)
    {
        if (context.Hxv4 is null || context.Hxv4Payload.IsEmpty || context.Hxv4Id is not ulong id)
            throw new InvalidDataException("HXV4 条目缺少 Special index 或 synthetic id。");
        Hxv4IndexSnapshot index = GetIndex(context.Hxv4, context.Hxv4Payload.Span);
        if (!index.ById.TryGetValue((uint)id, out Hxv4IndexRecord? record))
            throw new InvalidDataException($"HXV4 Special index 中不存在条目 {id}。");
        _filterManager.ApplyEntry(record.EntryKey, record.FilterFlag, file);
    }

    internal void ApplyEntryPrefix(Span<byte> prefix, Xp3EntryTransformContext context)
    {
        if (context.Hxv4 is null || context.Hxv4Payload.IsEmpty || context.Hxv4Id is not ulong id)
            throw new InvalidDataException("HXV4 条目缺少 Special index 或 synthetic id。");
        Hxv4IndexSnapshot index = GetIndex(context.Hxv4, context.Hxv4Payload.Span);
        if (!index.ById.TryGetValue((uint)id, out Hxv4IndexRecord? record))
            throw new InvalidDataException($"HXV4 Special index 中不存在条目 {id}。");
        _filterManager.StateForEntry(record.EntryKey, record.FilterFlag).Apply(0, prefix);
    }

    internal void ApplyEntryRange(
        Span<byte> range,
        long logicalOffset,
        Xp3EntryTransformContext context)
    {
        if (range.IsEmpty) return;
        if (logicalOffset < 0) throw new ArgumentOutOfRangeException(nameof(logicalOffset));
        if (context.Hxv4 is null || context.Hxv4Payload.IsEmpty || context.Hxv4Id is not ulong id)
            throw new InvalidDataException("HXV4 条目缺少 Special index 或 synthetic id。");
        Hxv4IndexSnapshot index = GetIndex(context.Hxv4, context.Hxv4Payload.Span);
        if (!index.ById.TryGetValue((uint)id, out Hxv4IndexRecord? record))
            throw new InvalidDataException($"HXV4 Special index 中不存在条目 {id}。");
        _filterManager.StateForEntry(record.EntryKey, record.FilterFlag)
            .Apply((ulong)logicalOffset, range);
    }

    internal Hxv4IndexSnapshot GetIndex(Xp3Hxv4Descriptor descriptor, ReadOnlySpan<byte> payload)
    {
        if (_cachedIndex is not null
            && _cachedDescriptor == descriptor
            && _cachedPayloadLength == payload.Length)
            return _cachedIndex;

        Hxv4IndexSnapshot index = DecodeIndex(descriptor, payload);
        _cachedDescriptor = descriptor;
        _cachedPayloadLength = payload.Length;
        _cachedIndex = index;
        return index;
    }

    private Hxv4IndexSnapshot DecodeIndex(Xp3Hxv4Descriptor descriptor, ReadOnlySpan<byte> payload)
    {
        byte[] nonce = (descriptor.Flags & Hxv4Crypto.Nonce1Flag) != 0 ? _nonce1 : _nonce0;
        Hxv4IndexSnapshot index = DecodeIndexCore(_key, nonce, payload);
        return index;
    }

    internal static bool TryValidateSpecialIndex(byte[] key, byte[] nonce, ReadOnlySpan<byte> payload)
    {
        try
        {
            return key.Length == 32 && nonce.Length == 24
                && DecodeIndexCore(key, nonce, payload).ById.Count > 0;
        }
        catch (Exception ex) when (ex is InvalidDataException or CryptographicException
                                       or IOException or ArgumentException
                                       or OverflowException or IndexOutOfRangeException
                                       or DecoderFallbackException)
        {
            return false;
        }
    }

    private static Hxv4IndexSnapshot DecodeIndexCore(
        byte[] key,
        byte[] nonce,
        ReadOnlySpan<byte> payload)
    {
        byte[] decrypted;
        try
        {
            decrypted = Hxv4Crypto.DecryptXChaCha20Poly1305(key, nonce, payload);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidDataException("HXV4 Special index 的 XChaCha20-Poly1305 认证失败。", ex);
        }
        catch (PlatformNotSupportedException ex)
        {
            throw new InvalidDataException("当前平台不支持 XChaCha20-Poly1305。", ex);
        }

        if (decrypted.Length <= 4)
            throw new InvalidDataException("HXV4 Special index 明文被截断。");
        uint expected = BinaryPrimitives.ReadUInt32LittleEndian(decrypted);
        if (expected is 0 or > MaxSpecialIndexBytes)
            throw new InvalidDataException($"HXV4 Special index 解压大小异常：{expected}。");

        byte[] inflated = new byte[expected];
        try
        {
            using var input = new MemoryStream(decrypted, 4, decrypted.Length - 4, writable: false);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            zlib.ReadExactly(inflated);
            if (zlib.ReadByte() != -1)
                throw new InvalidDataException("HXV4 Special index 的 zlib 流包含尾随数据。");
        }
        catch (IOException ex)
        {
            throw new InvalidDataException("HXV4 Special index 的 zlib 解压失败。", ex);
        }

        var reader = new HxReader(inflated);
        object? root = ReadHxObject(reader, 0);
        if (reader.Position != inflated.Length)
            throw new InvalidDataException("HXV4 Special index 对象解析后仍有尾随字节。");
        return ExtractIndex(root);
    }

    private static Hxv4IndexSnapshot ExtractIndex(object? root)
    {
        if (root is not List<object?> groups || groups.Count % 2 != 0)
            throw new InvalidDataException("HXV4 Special index 根节点不是键值对数组。");
        var records = new List<Hxv4IndexRecord>();
        for (int groupIndex = 0; groupIndex < groups.Count; groupIndex += 2)
        {
            if (groups[groupIndex] is not byte[] pathHash || pathHash.Length != 8)
                throw new InvalidDataException("HXV4 path hash 必须是 8 字节。");
            if (groups[groupIndex + 1] is not List<object?> entries || entries.Count % 2 != 0)
                throw new InvalidDataException("HXV4 目录分组不是键值对数组。");
            for (int entryIndex = 0; entryIndex < entries.Count; entryIndex += 2)
            {
                if (entries[entryIndex] is not byte[] nameHash || nameHash.Length != 32)
                    throw new InvalidDataException("HXV4 filename hash 必须是 32 字节。");
                if (entries[entryIndex + 1] is not List<object?> info || info.Count != 2
                    || info[0] is not long packedValue
                    || info[1] is not long entryKeyValue
                    || packedValue < 0)
                    throw new InvalidDataException("HXV4 条目元数据无效。");

                ulong packed = unchecked((ulong)packedValue);
                uint locator = (uint)(packed >> 32);
                records.Add(new Hxv4IndexRecord(
                    records.Count,
                    (uint)packed,
                    (ushort)(locator >> 16),
                    (ushort)locator,
                    unchecked((ulong)entryKeyValue),
                    pathHash,
                    nameHash));
            }
        }
        if (records.Count == 0)
            throw new InvalidDataException("HXV4 Special index 不包含资源记录。");
        records.Sort(static (left, right) =>
        {
            int slot = left.ArchiveSlot.CompareTo(right.ArchiveSlot);
            if (slot != 0) return slot;
            int id = left.Id.CompareTo(right.Id);
            return id != 0 ? id : left.RecordIndex.CompareTo(right.RecordIndex);
        });
        var byId = new Dictionary<uint, Hxv4IndexRecord>();
        foreach (Hxv4IndexRecord record in records)
        {
            if (record.ArchiveSlot == 0) byId[record.Id] = record;
        }
        return new Hxv4IndexSnapshot(byId);
    }

    private static object? ReadHxObject(HxReader reader, int depth)
    {
        if (depth > MaxDepth)
            throw new InvalidDataException("HXV4 Special index 嵌套深度超限。");
        byte type = reader.ReadByte();
        switch (type)
        {
            case 0x00:
            case 0x01:
                return null;
            case 0x02:
            {
                int characters = ReadCount(reader, MaxStringCharacters, "HXV4 string");
                byte[] bytes = reader.ReadBytes(checked(characters * 2));
                return Encoding.BigEndianUnicode.GetString(bytes);
            }
            case 0x03:
            {
                int count = ReadCount(reader, MaxSpecialIndexBytes, "HXV4 byte array");
                return reader.ReadBytes(count);
            }
            case 0x04:
                return reader.ReadInt64BigEndian();
            case 0x05:
                return BitConverter.Int64BitsToDouble(reader.ReadInt64BigEndian());
            case 0x81:
            {
                int count = ReadCount(reader, MaxArrayCount, "HXV4 array");
                var values = new List<object?>(count);
                for (int index = 0; index < count; index++)
                    values.Add(ReadHxObject(reader, depth + 1));
                return values;
            }
            case 0xC1:
            {
                int count = ReadCount(reader, MaxDictionaryCount, "HXV4 dictionary");
                var values = new Dictionary<string, object?>(count, StringComparer.Ordinal);
                for (int index = 0; index < count; index++)
                {
                    string key = ReadHxString(reader);
                    values[key] = ReadHxObject(reader, depth + 1);
                }
                return values;
            }
            default:
                throw new InvalidDataException($"未知 HXV4 对象类型：0x{type:X2}。");
        }
    }

    private static string ReadHxString(HxReader reader)
    {
        int characters = ReadCount(reader, MaxStringCharacters, "HXV4 string");
        byte[] bytes = reader.ReadBytes(checked(characters * 2));
        return Encoding.BigEndianUnicode.GetString(bytes);
    }

    private static int ReadCount(HxReader reader, int limit, string label)
    {
        int value = reader.ReadInt32BigEndian();
        if (value < 0 || value > limit)
            throw new InvalidDataException($"{label} 数量越界：{value}。");
        return value;
    }

    private static uint[] ReadControlTable(JsonElement root)
    {
        string? base64 = ReadString(root, "controlTable");
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(base64!);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException("HXV4 controlTable 不是有效的 Base64。", ex);
        }
        if (bytes.Length != Hxv4Crypto.ControlTableBytes)
            throw new InvalidDataException("HXV4 controlTable 长度必须为 4096 字节。");
        uint[] table = new uint[Hxv4Crypto.ControlWordCount];
        for (int index = 0; index < table.Length; index++)
            table[index] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(index * 4, 4));
        return table;
    }

    private static byte[] ReadHex(JsonElement root, string name, int expectedBytes)
    {
        string text = ReadString(root, name)!;
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..];
        if (text.Length != expectedBytes * 2 || !text.All(Uri.IsHexDigit))
            throw new InvalidDataException($"HXV4 属性 '{name}' 必须是 {expectedBytes} 字节十六进制字符串。");
        return Convert.FromHexString(text);
    }

    private static uint ReadUInt32(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement value))
            throw new InvalidDataException($"缺少 HXV4 属性 '{name}'。");
        if (value.ValueKind == JsonValueKind.Number && value.TryGetUInt32(out uint number))
            return number;
        if (value.ValueKind == JsonValueKind.String)
        {
            string text = value.GetString()!.Trim();
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return uint.Parse(text[2..], System.Globalization.NumberStyles.AllowHexSpecifier);
            return uint.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
        }
        throw new InvalidDataException($"HXV4 属性 '{name}' 不是有效的 32 位整数。");
    }

    private static string? ReadString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"HXV4 属性 '{name}' 必须是字符串。");
        return value.GetString();
    }

    private static void EnsureOnlyProperties(JsonElement root, params string[] names)
    {
        var allowed = new HashSet<string>(names, StringComparer.Ordinal);
        foreach (JsonProperty property in root.EnumerateObject())
        {
            if (!allowed.Contains(property.Name))
                throw new InvalidDataException($"HXV4 方案包含未知属性 '{property.Name}'。");
        }
    }

    internal sealed record Hxv4IndexRecord(
        int RecordIndex,
        uint Id,
        ushort ArchiveSlot,
        ushort FilterFlag,
        ulong EntryKey,
        byte[] PathHash,
        byte[] NameHash);

    internal sealed record Hxv4IndexSnapshot(IReadOnlyDictionary<uint, Hxv4IndexRecord> ById);

    private sealed class HxReader(byte[] data)
    {
        public int Position { get; private set; }

        public byte ReadByte()
        {
            if (Position >= data.Length) throw new InvalidDataException("HXV4 Special index 数据被截断。");
            return data[Position++];
        }

        public byte[] ReadBytes(int count)
        {
            if (count < 0 || count > data.Length - Position)
                throw new InvalidDataException("HXV4 Special index 数据被截断。");
            byte[] result = data.AsSpan(Position, count).ToArray();
            Position += count;
            return result;
        }

        public int ReadInt32BigEndian()
        {
            byte[] bytes = ReadBytes(4);
            return BinaryPrimitives.ReadInt32BigEndian(bytes);
        }

        public long ReadInt64BigEndian()
        {
            byte[] bytes = ReadBytes(8);
            return BinaryPrimitives.ReadInt64BigEndian(bytes);
        }
    }
}

internal readonly record struct Hxv4Boundary(
    ushort Position0,
    ushort Position1,
    byte XorByte,
    byte Correction0,
    byte Correction1);

internal readonly record struct Hxv4FilterState(
    ulong EntryKey,
    ushort LocalFlag,
    bool OpenFlag,
    ulong Split,
    byte[] PrefixXor,
    Hxv4Boundary Left,
    Hxv4Boundary Right)
{
    public void Apply(ulong logicalOffset, Span<byte> data)
    {
        if (data.IsEmpty) return;
        ulong end = logicalOffset + (ulong)data.Length;
        ulong prefixStart = Math.Min(logicalOffset, 16);
        ulong prefixEnd = Math.Min(end, 16);
        for (ulong position = prefixStart; position < prefixEnd; position++)
            data[(int)(position - logicalOffset)] ^= PrefixXor[(int)position];

        if (logicalOffset < Split)
        {
            ulong leftEnd = Math.Min(end, Split);
            XorByteRange(data, logicalOffset, logicalOffset, leftEnd, Left.XorByte);
        }
        if (end > Split)
        {
            ulong rightStart = Math.Max(logicalOffset, Split);
            XorByteRange(data, logicalOffset, rightStart, end, Right.XorByte);
        }
        ApplyBoundaryCorrections(Left, Split, true, logicalOffset, end, data);
        ApplyBoundaryCorrections(Right, Split, false, logicalOffset, end, data);
    }

    private static void XorByteRange(
        Span<byte> data,
        ulong baseOffset,
        ulong start,
        ulong end,
        byte key)
    {
        if (key == 0 || start >= end) return;
        int from = (int)(start - baseOffset);
        int to = (int)(end - baseOffset);
        for (int index = from; index < to; index++) data[index] ^= key;
    }

    private static void ApplyBoundaryCorrections(
        Hxv4Boundary boundary,
        ulong split,
        bool leftSide,
        ulong start,
        ulong end,
        Span<byte> data)
    {
        ReadOnlySpan<(ulong Position, byte Value)> corrections =
        [
            (boundary.Position0, boundary.Correction0),
            (boundary.Position1, boundary.Correction1)
        ];
        foreach ((ulong position, byte value) in corrections)
        {
            if (value == 0 || position < start || position >= end) continue;
            if (leftSide && position >= split) continue;
            if (!leftSide && position < split) continue;
            data[(int)(position - start)] ^= value;
        }
    }
}

internal sealed class Hxv4NativeFilterManager
{
    private const ulong Gamma = 0x9E3779B97F4A7C15UL;

    private readonly byte[] _parameterBytes;
    private readonly uint[] _table;
    private readonly VmProgram[] _lanes = new VmProgram[128];
    private readonly uint _mask;
    private readonly uint _offset;
    private readonly byte _randomType;
    private readonly uint _holderLow;
    private readonly uint _holderHigh;

    public Hxv4NativeFilterManager(
        byte[] parameterBytes,
        uint[] table,
        uint holderLow,
        uint holderHigh)
    {
        if (!Hxv4Crypto.IsValidParameterBytes(parameterBytes))
            throw new InvalidDataException("HXV4 PARAMS 不是有效的置换表。");
        if (table.Length != Hxv4Crypto.ControlWordCount)
            throw new InvalidDataException("HXV4 control table 必须包含 1024 个 32 位字。");
        _parameterBytes = parameterBytes;
        _table = table;
        _mask = BinaryPrimitives.ReadUInt16LittleEndian(parameterBytes.AsSpan(18, 2));
        _offset = BinaryPrimitives.ReadUInt16LittleEndian(parameterBytes.AsSpan(20, 2));
        _randomType = (byte)(parameterBytes[17] >> 7);
        _holderLow = holderLow;
        _holderHigh = holderHigh;
        for (int lane = 0; lane < _lanes.Length; lane++)
            _lanes[lane] = BuildLane((uint)lane);
    }

    internal ulong Drip64(uint value)
    {
        int lane = (int)(value & 0x7F);
        uint seed = value >> 7;
        uint low = Evaluate(_lanes[lane], seed);
        uint high = Evaluate(_lanes[lane], ~seed);
        return ((ulong)high << 32) | low;
    }

    internal Hxv4FilterState StateForEntry(ulong entryKey, ushort localFlag)
    {
        bool openFlag = (localFlag & 1) != 0;
        uint low = (uint)entryKey;
        uint high = (uint)(entryKey >> 32);
        if (!openFlag)
        {
            low ^= _holderLow;
            high ^= _holderHigh;
        }
        ulong key = ((ulong)high << 32) | low;
        ulong leftDrip = Drip64(low);
        ulong rightDrip = Drip64(high);
        ulong split = _offset + (_mask & (uint)(key >> 16));
        byte[] prefixXor = new byte[16];
        ulong cursor = ~key;
        for (int chunk = 0; chunk < 2; chunk++)
        {
            cursor = ~Drip64((uint)cursor);
            BinaryPrimitives.WriteUInt64BigEndian(prefixXor.AsSpan(chunk * 8, 8), cursor);
        }
        return new Hxv4FilterState(
            entryKey,
            localFlag,
            openFlag,
            split,
            prefixXor,
            BoundaryFromDrip(leftDrip),
            BoundaryFromDrip(rightDrip));
    }

    internal void ApplyEntry(ulong entryKey, ushort localFlag, Span<byte> data) =>
        StateForEntry(entryKey, localFlag).Apply(0, data);

    private static Hxv4Boundary BoundaryFromDrip(ulong value)
    {
        ushort position0 = (ushort)(value >> 48);
        ushort position1 = (ushort)(value >> 32);
        if (position0 == position1) position1 = unchecked((ushort)(position1 + 1));
        byte xorByte = (byte)value;
        if (xorByte == 0) xorByte = 0xA5;
        return new Hxv4Boundary(
            position0,
            position1,
            xorByte,
            (byte)(value >> 8),
            (byte)(value >> 16));
    }

    private uint Evaluate(VmProgram program, uint seed)
    {
        int pc = 0;
        uint scratch = 0;
        uint result = 0;
        ExecuteUntilStop(program, seed, ref pc, ref scratch, ref result);
        return result;
    }

    private void ExecuteUntilStop(
        VmProgram program,
        uint seed,
        ref int pc,
        ref uint scratch,
        ref uint result)
    {
        while (pc < program.Instructions.Length)
        {
            VmInstruction instruction = program.Instructions[pc++];
            switch (instruction.Op)
            {
                case VmOp.AddParam:
                    result = unchecked(result + instruction.Param);
                    break;
                case VmOp.EnterBlock:
                {
                    uint savedScratch = scratch;
                    uint nestedResult = result;
                    ExecuteUntilStop(program, seed, ref pc, ref scratch, ref nestedResult);
                    result = nestedResult;
                    scratch = savedScratch;
                    break;
                }
                case VmOp.AddScratch:
                    result = unchecked(result + scratch);
                    break;
                case VmOp.MulScratch:
                    result = unchecked(result * scratch);
                    break;
                case VmOp.ScratchMinusResult:
                    result = unchecked(scratch - result);
                    break;
                case VmOp.ShlScratch:
                    result = unchecked(result << (int)(scratch & 0x0F));
                    break;
                case VmOp.ShrScratch:
                    result >>= (int)(scratch & 0x0F);
                    break;
                case VmOp.SubScratch:
                    result = unchecked(result - scratch);
                    break;
                case VmOp.BitShuffle:
                    result = unchecked(
                        (2u * (result & ~instruction.Param))
                        | ((instruction.Param >> 1) & (result >> 1)));
                    break;
                case VmOp.LoadImmediate:
                    result = instruction.Param;
                    break;
                case VmOp.LoadSeed:
                    result = seed;
                    break;
                case VmOp.Dec:
                    result = unchecked(result - 1);
                    break;
                case VmOp.Inc:
                    result = unchecked(result + 1);
                    break;
                case VmOp.Neg:
                    result = unchecked(0u - result);
                    break;
                case VmOp.Not:
                    result = ~result;
                    break;
                case VmOp.LoadTableImmediate:
                    result = _table[(int)instruction.Param];
                    break;
                case VmOp.LoadTableMasked:
                    result = _table[(int)(instruction.Param & result)];
                    break;
                case VmOp.SubParam:
                    result = unchecked(result - instruction.Param);
                    break;
                case VmOp.StoreScratch:
                    scratch = result;
                    break;
                case VmOp.XorParam:
                    result ^= instruction.Param;
                    break;
                case VmOp.Stop:
                    return;
                default:
                    throw new InvalidDataException("HXV4 DripValue 指令无效。");
            }
        }
        throw new InvalidDataException("HXV4 DripValue 程序缺少 STOP 指令。");
    }

    private VmProgram BuildLane(uint lane)
    {
        var rng = new GeneratorRng(lane, _randomType);
        for (int depth = 5; depth >= 1; depth--)
        {
            var generator = new ProgramGenerator(_parameterBytes, rng);
            if (!generator.AddLength(9)) continue;
            if (!generator.GenerateBinary(depth)) continue;
            if (!generator.AddLength(6)) continue;
            generator.Emit(VmOp.Stop);
            return new VmProgram(generator.ToArray());
        }
        throw new InvalidDataException($"HXV4 DripValue lane {lane} 超过 128 字节生成预算。");
    }

    private enum VmOp
    {
        AddParam,
        EnterBlock,
        AddScratch,
        MulScratch,
        ScratchMinusResult,
        ShlScratch,
        ShrScratch,
        SubScratch,
        BitShuffle,
        LoadImmediate,
        LoadSeed,
        Dec,
        Inc,
        Neg,
        Not,
        LoadTableImmediate,
        LoadTableMasked,
        SubParam,
        StoreScratch,
        XorParam,
        Stop
    }

    private readonly record struct VmInstruction(VmOp Op, uint Param);

    private sealed record VmProgram(VmInstruction[] Instructions);

    private sealed class ProgramGenerator(byte[] parameterBytes, GeneratorRng rng)
    {
        private readonly List<VmInstruction> _instructions = new(128);
        private int _length;

        public bool AddLength(int amount)
        {
            int next = _length + amount;
            if (next > 128) return false;
            _length = next;
            return true;
        }

        public void Emit(VmOp op, uint param = 0) => _instructions.Add(new(op, param));

        public bool GenerateBinary(int depth)
        {
            if (depth <= 1) return GenerateLeaf();
            int childDepth = depth - 1;
            if (!AddLength(1)) return false;
            Emit(VmOp.EnterBlock);

            bool firstOk = (rng.NextU32() & 1) != 0
                ? GenerateBinary(childDepth)
                : GenerateUnary(childDepth);
            if (!firstOk || !AddLength(2)) return false;
            Emit(VmOp.StoreScratch);

            bool secondOk = (rng.NextU32() & 1) != 0
                ? GenerateBinary(childDepth)
                : GenerateUnary(childDepth);
            if (!secondOk) return false;

            int choice = (int)(rng.NextU32() % 6);
            VmOp op;
            int codeLength;
            if (choice == parameterBytes[8]) { op = VmOp.AddScratch; codeLength = 2; }
            else if (choice == parameterBytes[9]) { op = VmOp.SubScratch; codeLength = 2; }
            else if (choice == parameterBytes[10]) { op = VmOp.ScratchMinusResult; codeLength = 4; }
            else if (choice == parameterBytes[11]) { op = VmOp.MulScratch; codeLength = 3; }
            else if (choice == parameterBytes[12]) { op = VmOp.ShlScratch; codeLength = 9; }
            else if (choice == parameterBytes[13]) { op = VmOp.ShrScratch; codeLength = 9; }
            else return false;

            if (!AddLength(codeLength) || !AddLength(1)) return false;
            Emit(op);
            Emit(VmOp.Stop);
            return true;
        }

        private bool GenerateUnary(int depth)
        {
            if (depth <= 1) return GenerateLeaf();
            int childDepth = depth - 1;
            bool childOk = (rng.NextU32() & 1) != 0
                ? GenerateBinary(childDepth)
                : GenerateUnary(childDepth);
            if (!childOk) return false;

            int choice = (int)(rng.NextU32() & 7);
            if (choice == parameterBytes[0])
            {
                if (!AddLength(2)) return false;
                Emit(VmOp.Not);
            }
            else if (choice == parameterBytes[1])
            {
                if (!AddLength(2)) return false;
                Emit(VmOp.Neg);
            }
            else if (choice == parameterBytes[2])
            {
                if (!AddLength(1)) return false;
                Emit(VmOp.Inc);
            }
            else if (choice == parameterBytes[3])
            {
                if (!AddLength(1)) return false;
                Emit(VmOp.Dec);
            }
            else if (choice == parameterBytes[4])
            {
                if (!AddLength(21)) return false;
                Emit(VmOp.BitShuffle, 0xAAAAAAAAu);
            }
            else if (choice == parameterBytes[5])
            {
                if (!AddLength(1)) return false;
                uint immediate = rng.NextU32();
                if (!AddLength(4)) return false;
                Emit(VmOp.XorParam, immediate);
            }
            else if (choice == parameterBytes[6])
            {
                bool add = (rng.NextU32() & 1) != 0;
                if (!AddLength(1)) return false;
                uint immediate = rng.NextU32();
                if (!AddLength(4)) return false;
                Emit(add ? VmOp.AddParam : VmOp.SubParam, immediate);
            }
            else if (choice == parameterBytes[7])
            {
                if (!AddLength(13)) return false;
                Emit(VmOp.LoadTableMasked, 1023);
            }
            else
            {
                return false;
            }
            return true;
        }

        private bool GenerateLeaf()
        {
            int choice = (int)(rng.NextU32() % 3);
            if (choice == parameterBytes[14])
            {
                if (!AddLength(1)) return false;
                uint immediate = rng.NextU32();
                if (!AddLength(4)) return false;
                Emit(VmOp.LoadImmediate, immediate);
            }
            else if (choice == parameterBytes[15])
            {
                if (!AddLength(2)) return false;
                Emit(VmOp.LoadSeed);
            }
            else if (choice == parameterBytes[16])
            {
                if (!AddLength(7)) return false;
                uint index = rng.NextU32() & 0x3FF;
                if (!AddLength(4)) return false;
                Emit(VmOp.LoadTableImmediate, index);
            }
            else
            {
                return false;
            }
            return true;
        }

        public VmInstruction[] ToArray() => _instructions.ToArray();
    }

    private sealed class GeneratorRng(uint lane, byte randomType)
    {
        private ulong _s0 = SplitMix64(unchecked(
            (((ulong)~lane << 32) | lane) + Gamma));
        private ulong _s1 = SplitMix64(unchecked(
            (((ulong)~lane << 32) | lane) + Gamma * 2));

        public uint NextU32() => (uint)NextU64();

        private ulong NextU64()
        {
            if (randomType == 0)
            {
                ulong result = unchecked(
                    BitOperations.RotateLeft(_s0 + _s1, 17) + _s0);
                _s1 ^= _s0;
                _s0 = BitOperations.RotateLeft(_s0, 49) ^ _s1 ^ (_s1 << 21);
                _s1 = BitOperations.RotateLeft(_s1, 28);
                return result;
            }

            ulong star = unchecked(BitOperations.RotateLeft(_s0 * 5, 7) * 9);
            _s1 ^= _s0;
            _s0 = BitOperations.RotateLeft(_s0, 24) ^ _s1 ^ (_s1 << 16);
            _s1 = BitOperations.RotateLeft(_s1, 37);
            return star;
        }

        private static ulong SplitMix64(ulong value)
        {
            value = unchecked((value ^ (value >> 30)) * 0xBF58476D1CE4E5B9UL);
            value = unchecked((value ^ (value >> 27)) * 0x94D049BB133111EBUL);
            return value ^ (value >> 31);
        }
    }
}
