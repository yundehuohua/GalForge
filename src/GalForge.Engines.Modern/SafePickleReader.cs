using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace GalForge.Engines.Modern;

/// <summary>
/// Clean-room, non-executing restricted Python pickle bytecode reader supporting ONLY primitive data types
/// required by Ren'Py RPA v2.0 / v3.0 archive indexes (dict, list, tuple, int/long, bytes, str, bool, None).
/// All callable, global, class instantiation, attribute, and extension opcodes are strictly rejected.
/// Enforces stack, memo, opcode, token-length, container-item, and aggregate materialization byte budgets.
/// </summary>
public static class SafePickleReader
{
    private const int MaxStackDepth = 1024;
    private const int MaxMemoEntries = 500_000;
    private const int MaxOps = 5_000_000;
    private const int MaxTextIntChars = 64;
    private static readonly object MarkObject = new();

    public static object? Load(
        ReadOnlySpan<byte> data,
        int maxContainerItems = 500_000,
        long maxTotalMaterializedBytes = 64L * 1024 * 1024,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var stack = new List<object?>(64);
        var memo = new Dictionary<int, object?>();
        int pos = 0;
        int ops = 0;
        // A flat dict is materialized as MARK + key/value pairs before SETITEMS, so legitimate
        // RPA indexes need roughly two stack slots per container item. Bound this by caller items.
        int stackLimit = maxContainerItems > 0
            ? (int)Math.Min(1_000_000L, Math.Max(MaxStackDepth, maxContainerItems * 2L + 64L))
            : MaxStackDepth;
        long totalContainerItems = 0;
        long totalBytes = 0;

        void AccountItems(int count)
        {
            if (count > maxContainerItems)
                throw new InvalidDataException($"Pickle container item count {count} exceeds limit {maxContainerItems}.");
            totalContainerItems = checked(totalContainerItems + count);
            if (totalContainerItems > checked((long)maxContainerItems * 4))
                throw new InvalidDataException("Pickle aggregate container item budget exceeded.");
        }

        void AccountBytes(long bytes)
        {
            if (bytes < 0 || bytes > maxTotalMaterializedBytes - totalBytes)
                throw new InvalidDataException("Pickle aggregate byte budget exceeded.");
            totalBytes += bytes;
        }

        while (pos < data.Length)
        {
            if ((++ops & 0xFF) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (ops > MaxOps) throw new InvalidDataException("Pickle opcode limit exceeded.");
            if (stack.Count > stackLimit) throw new InvalidDataException("Pickle stack depth limit exceeded.");

            byte op = data[pos++];
            switch (op)
            {
                case 0x80: // PROTO
                    RequireBytes(data, pos, 1);
                    byte proto = data[pos++];
                    if (proto > 5) throw new InvalidDataException($"Unsupported pickle protocol version {proto}.");
                    break;

                case 0x95: // FRAME (protocol 4+)
                    RequireBytes(data, pos, 8);
                    pos += 8;
                    break;

                case (byte)'.': // STOP
                    return stack.Count == 1 ? stack[0] : throw new InvalidDataException("Pickle STOP with invalid stack height.");

                case (byte)'(': // MARK
                    stack.Add(MarkObject);
                    break;

                case (byte)'N': // NONE
                    stack.Add(null);
                    break;

                case 0x88: // NEWTRUE
                    stack.Add(true);
                    break;

                case 0x89: // NEWFALSE
                    stack.Add(false);
                    break;

                case (byte)'}': // EMPTY_DICT
                    stack.Add(new Dictionary<object, object?>());
                    break;

                case (byte)']': // EMPTY_LIST
                    stack.Add(new List<object?>());
                    break;

                case (byte)')': // EMPTY_TUPLE
                    stack.Add(Array.Empty<object?>());
                    break;

                case (byte)'K': // BININT1
                    RequireBytes(data, pos, 1);
                    stack.Add((long)data[pos++]);
                    break;

                case (byte)'M': // BININT2
                    RequireBytes(data, pos, 2);
                    stack.Add((long)BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos, 2)));
                    pos += 2;
                    break;

                case (byte)'J': // BININT
                    RequireBytes(data, pos, 4);
                    stack.Add((long)BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4)));
                    pos += 4;
                    break;

                case (byte)'I': // INT (protocol 0 text)
                {
                    string line = ReadLineAsciiBounded(data, ref pos, MaxTextIntChars);
                    if (line == "01") stack.Add(true);
                    else if (line == "00") stack.Add(false);
                    else if (long.TryParse(line, out long lv)) stack.Add(lv);
                    else if (BigInteger.TryParse(line, out var bi)) stack.Add(bi);
                    else throw new InvalidDataException($"Invalid pickle INT token '{line}'.");
                    break;
                }

                case (byte)'L': // LONG (protocol 0 text)
                {
                    string line = ReadLineAsciiBounded(data, ref pos, MaxTextIntChars).TrimEnd('L');
                    if (long.TryParse(line, out long lv)) stack.Add(lv);
                    else if (BigInteger.TryParse(line, out var bi)) stack.Add(bi);
                    else throw new InvalidDataException($"Invalid pickle LONG token '{line}'.");
                    break;
                }

                case 0x8A: // LONG1
                {
                    RequireBytes(data, pos, 1);
                    int len = data[pos++];
                    if (len > 32) throw new InvalidDataException($"LONG1 byte length {len} exceeds limit.");
                    RequireBytes(data, pos, len);
                    stack.Add(DecodeTwosComplementLong(data.Slice(pos, len)));
                    pos += len;
                    break;
                }

                case 0x8B: // LONG4
                {
                    RequireBytes(data, pos, 4);
                    int len = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4));
                    if (len < 0 || len > 32) throw new InvalidDataException($"Invalid LONG4 length {len}.");
                    RequireBytes(data, pos + 4, len);
                    pos += 4;
                    stack.Add(DecodeTwosComplementLong(data.Slice(pos, len)));
                    pos += len;
                    break;
                }

                case (byte)'C': // SHORT_BINBYTES
                {
                    RequireBytes(data, pos, 1);
                    int len = data[pos++];
                    RequireBytes(data, pos, len);
                    AccountBytes(len);
                    stack.Add(data.Slice(pos, len).ToArray());
                    pos += len;
                    break;
                }

                case (byte)'B': // BINBYTES
                {
                    RequireBytes(data, pos, 4);
                    uint len = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos, 4));
                    if (len > 16 * 1024 * 1024) throw new InvalidDataException($"BINBYTES length {len} exceeds limit.");
                    pos += 4;
                    RequireBytes(data, pos, (int)len);
                    AccountBytes(len);
                    stack.Add(data.Slice(pos, (int)len).ToArray());
                    pos += (int)len;
                    break;
                }

                case 0x8E: // BINBYTES8
                {
                    RequireBytes(data, pos, 8);
                    ulong len = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(pos, 8));
                    if (len > 16 * 1024 * 1024) throw new InvalidDataException($"BINBYTES8 length {len} exceeds limit.");
                    pos += 8;
                    RequireBytes(data, pos, (int)len);
                    AccountBytes((long)len);
                    stack.Add(data.Slice(pos, (int)len).ToArray());
                    pos += (int)len;
                    break;
                }

                case (byte)'U': // SHORT_BINSTRING (latin-1)
                {
                    RequireBytes(data, pos, 1);
                    int len = data[pos++];
                    RequireBytes(data, pos, len);
                    AccountBytes(len * 2L);
                    stack.Add(Encoding.Latin1.GetString(data.Slice(pos, len)));
                    pos += len;
                    break;
                }

                case (byte)'T': // BINSTRING (latin-1)
                {
                    RequireBytes(data, pos, 4);
                    int len = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4));
                    if (len < 0 || len > 16 * 1024 * 1024) throw new InvalidDataException($"Invalid BINSTRING length {len}.");
                    pos += 4;
                    RequireBytes(data, pos, len);
                    AccountBytes(len * 2L);
                    stack.Add(Encoding.Latin1.GetString(data.Slice(pos, len)));
                    pos += len;
                    break;
                }

                case 0x8C: // SHORT_BINUNICODE
                {
                    RequireBytes(data, pos, 1);
                    int len = data[pos++];
                    RequireBytes(data, pos, len);
                    AccountBytes(len * 2L);
                    stack.Add(Encoding.UTF8.GetString(data.Slice(pos, len)));
                    pos += len;
                    break;
                }

                case (byte)'X': // BINUNICODE
                {
                    RequireBytes(data, pos, 4);
                    uint len = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos, 4));
                    if (len > 16 * 1024 * 1024) throw new InvalidDataException($"BINUNICODE length {len} exceeds limit.");
                    pos += 4;
                    RequireBytes(data, pos, (int)len);
                    AccountBytes((long)len * 2L);
                    stack.Add(Encoding.UTF8.GetString(data.Slice(pos, (int)len)));
                    pos += (int)len;
                    break;
                }

                case 0x8D: // BINUNICODE8
                {
                    RequireBytes(data, pos, 8);
                    ulong len = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(pos, 8));
                    if (len > 16 * 1024 * 1024) throw new InvalidDataException($"BINUNICODE8 length {len} exceeds limit.");
                    pos += 8;
                    RequireBytes(data, pos, (int)len);
                    AccountBytes((long)len * 2L);
                    stack.Add(Encoding.UTF8.GetString(data.Slice(pos, (int)len)));
                    pos += (int)len;
                    break;
                }

                case 0x85: // TUPLE1
                    AccountItems(1);
                    stack.Add(new[] { Pop(stack) });
                    break;

                case 0x86: // TUPLE2
                {
                    AccountItems(2);
                    var b = Pop(stack);
                    var a = Pop(stack);
                    stack.Add(new[] { a, b });
                    break;
                }

                case 0x87: // TUPLE3
                {
                    AccountItems(3);
                    var c = Pop(stack);
                    var b = Pop(stack);
                    var a = Pop(stack);
                    stack.Add(new[] { a, b, c });
                    break;
                }

                case (byte)'t': // TUPLE
                {
                    var items = PopMark(stack);
                    AccountItems(items.Length);
                    stack.Add(items);
                    break;
                }

                case (byte)'l': // LIST
                {
                    var items = PopMark(stack);
                    AccountItems(items.Length);
                    stack.Add(new List<object?>(items));
                    break;
                }

                case (byte)'a': // APPEND
                {
                    var val = Pop(stack);
                    if (stack.Count == 0 || stack[^1] is not List<object?> list)
                        throw new InvalidDataException("Pickle APPEND target is not a list.");
                    if (list.Count >= maxContainerItems) throw new InvalidDataException("Pickle list item limit exceeded.");
                    AccountItems(1);
                    list.Add(val);
                    break;
                }

                case (byte)'e': // APPENDS
                {
                    var items = PopMark(stack);
                    if (stack.Count == 0 || stack[^1] is not List<object?> list)
                        throw new InvalidDataException("Pickle APPENDS target is not a list.");
                    if (list.Count + items.Length > maxContainerItems) throw new InvalidDataException("Pickle list item limit exceeded.");
                    AccountItems(items.Length);
                    list.AddRange(items);
                    break;
                }

                case (byte)'d': // DICT
                {
                    var items = PopMark(stack);
                    if (items.Length % 2 != 0) throw new InvalidDataException("Pickle DICT has odd number of items.");
                    AccountItems(items.Length / 2);
                    var dict = new Dictionary<object, object?>(items.Length / 2);
                    for (int i = 0; i < items.Length; i += 2)
                    {
                        if (items[i] is null) throw new InvalidDataException("Pickle DICT key is null.");
                        if (dict.Count >= maxContainerItems) throw new InvalidDataException("Pickle dict item limit exceeded.");
                        dict[items[i]!] = items[i + 1];
                    }
                    stack.Add(dict);
                    break;
                }

                case (byte)'s': // SETITEM
                {
                    var val = Pop(stack);
                    var key = Pop(stack);
                    if (stack.Count == 0 || stack[^1] is not Dictionary<object, object?> dict || key is null)
                        throw new InvalidDataException("Pickle SETITEM target is invalid.");
                    if (dict.Count >= maxContainerItems && !dict.ContainsKey(key)) throw new InvalidDataException("Pickle dict item limit exceeded.");
                    if (!dict.ContainsKey(key)) AccountItems(1);
                    dict[key] = val;
                    break;
                }

                case (byte)'u': // SETITEMS
                {
                    var items = PopMark(stack);
                    if (items.Length % 2 != 0) throw new InvalidDataException("Pickle SETITEMS has odd number of items.");
                    if (stack.Count == 0 || stack[^1] is not Dictionary<object, object?> dict)
                        throw new InvalidDataException("Pickle SETITEMS target is not a dict.");
                    for (int i = 0; i < items.Length; i += 2)
                    {
                        if (items[i] is null) throw new InvalidDataException("Pickle SETITEMS key is null.");
                        bool isNew = !dict.ContainsKey(items[i]!);
                        if (isNew && dict.Count >= maxContainerItems)
                            throw new InvalidDataException("Pickle dict item limit exceeded.");
                        if (isNew) AccountItems(1);
                        dict[items[i]!] = items[i + 1];
                    }
                    break;
                }

                case (byte)'q': // BINPUT
                    RequireBytes(data, pos, 1);
                    StoreMemo(memo, data[pos++], Peek(stack));
                    break;

                case (byte)'r': // LONG_BINPUT
                    RequireBytes(data, pos, 4);
                    StoreMemo(memo, BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4)), Peek(stack));
                    pos += 4;
                    break;

                case 0x94: // MEMOIZE
                    StoreMemo(memo, memo.Count, Peek(stack));
                    break;

                case (byte)'h': // BINGET
                    RequireBytes(data, pos, 1);
                    stack.Add(GetMemo(memo, data[pos++]));
                    break;

                case (byte)'j': // LONG_BINGET
                    RequireBytes(data, pos, 4);
                    stack.Add(GetMemo(memo, BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4))));
                    pos += 4;
                    break;

                case (byte)'0': // POP
                    Pop(stack);
                    break;

                case (byte)'1': // POP_MARK
                    PopMark(stack);
                    break;

                case (byte)'2': // DUP
                    stack.Add(Peek(stack));
                    break;

                default:
                    throw new InvalidDataException($"Rejected disallowed or unsupported pickle opcode 0x{op:X2} at offset {pos - 1}.");
            }
        }

        throw new InvalidDataException("Pickle stream terminated without STOP opcode.");
    }

    private static object DecodeTwosComplementLong(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0) return 0L;
        var bi = new BigInteger(bytes, isUnsigned: false, isBigEndian: false);
        return bi >= long.MinValue && bi <= long.MaxValue ? (long)bi : bi;
    }

    private static void RequireBytes(ReadOnlySpan<byte> data, int pos, int count)
    {
        if (pos < 0 || count < 0 || pos > data.Length - count)
        {
            throw new InvalidDataException("Unexpected end of pickle data.");
        }
    }

    private static string ReadLineAsciiBounded(ReadOnlySpan<byte> data, ref int pos, int maxChars)
    {
        int start = pos;
        int limit = Math.Min(data.Length, start + maxChars + 1);
        while (pos < limit && data[pos] != (byte)'\n') pos++;
        if (pos >= data.Length) throw new InvalidDataException("Unterminated pickle text line.");
        if (data[pos] != (byte)'\n') throw new InvalidDataException($"Pickle text token exceeds max length {maxChars}.");
        string line = Encoding.ASCII.GetString(data.Slice(start, pos - start));
        pos++;
        return line;
    }

    private static object? Pop(List<object?> stack)
    {
        if (stack.Count == 0) throw new InvalidDataException("Pickle stack underflow.");
        var val = stack[^1];
        stack.RemoveAt(stack.Count - 1);
        return val;
    }

    private static object? Peek(List<object?> stack)
    {
        if (stack.Count == 0) throw new InvalidDataException("Pickle stack is empty.");
        return stack[^1];
    }

    private static object?[] PopMark(List<object?> stack)
    {
        int idx = stack.LastIndexOf(MarkObject);
        if (idx < 0) throw new InvalidDataException("Pickle MARK not found on stack.");
        int count = stack.Count - idx - 1;
        var result = new object?[count];
        for (int i = 0; i < count; i++) result[i] = stack[idx + 1 + i];
        stack.RemoveRange(idx, count + 1);
        return result;
    }

    private static void StoreMemo(Dictionary<int, object?> memo, int key, object? value)
    {
        if (memo.Count >= MaxMemoEntries && !memo.ContainsKey(key))
            throw new InvalidDataException("Pickle memo entry limit exceeded.");
        memo[key] = value;
    }

    private static object? GetMemo(Dictionary<int, object?> memo, int key)
        => memo.TryGetValue(key, out var val) ? val : throw new InvalidDataException($"Unknown pickle memo key {key}.");
}
