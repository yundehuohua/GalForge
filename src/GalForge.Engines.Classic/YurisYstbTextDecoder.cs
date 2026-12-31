using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>
/// Decodes YU-RIS YSTB compiled scripts. Supports the older V2 layout used by
/// version 0x107/0x122 scripts (code/args segments with XOR key derivation from
/// the instruction stream) and the V5 layout used from version 0x22B onward
/// (instruction/argument index tables plus argument data).
/// </summary>
public sealed class YurisYstbTextDecoder()
    : ClassicFormat("text.yuris.ybn", "YU-RIS YSTB script", "YU-RIS", ".ybn"), ITextDecoder
{
    private const uint Version2First = 0x107;
    private const uint Version2Second = 0x122;
    private const uint Version5 = 0x22B;
    private const int HeaderSize = 32;

    private static readonly HashSet<string> TextFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "es.char.name",
        "es.char.name.mark.set",
        "es.char.name.path.set",
        "es.sel.set",
        "es.input.str.set",
        "es.tips.def.set",
        "es.tips.tx.def.set"
    };

    private readonly record struct V5Header(
        uint Version,
        int InstCount,
        int InstIndexSize,
        int ArgsIndexSize,
        int ArgsDataSize,
        int LineNumbersSize);

    private readonly record struct TextEntry(int Offset, string Label, string Text);

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < HeaderSize || limits.MaxProbeBytes < HeaderSize) return false;
        byte[] head = s.ReadBytesAt(0, HeaderSize);
        if (!head.AsSpan(0, 4).SequenceEqual("YSTB"u8)) return false;
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4));
        long budget = Math.Min(limits.MaxMemoryCacheBytes, limits.MaxExtractionBytes);
        if (version is Version2First or Version2Second)
        {
            uint codeSize = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(8));
            uint argsSize = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(12));
            uint argsOffset = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(16));
            if (codeSize < 18 || argsOffset != 32L + codeSize) return false;
            if (32L + codeSize + argsSize != s.Length) return false;
            if (codeSize > budget || argsSize > budget) return false;
            byte[] code = s.ReadBytesAt(HeaderSize, (int)codeSize);
            return TryFindV2Key(code, version, (int)argsSize, out _, out _);
        }
        if (version == Version5)
        {
            return TryReadV5Header(s.Length, head, limits, out _);
        }
        return false;
    }

    public ValueTask<Result<DecodedText>> DecodeAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Not a YU-RIS YSTB script.");
            long maxBytes = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
            if (source.Length > maxBytes)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "YU-RIS script exceeds the decode budget.");

            byte[] raw = source.ReadBytesAt(0, (int)source.Length);
            uint version = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(4));
            List<TextEntry> entries;
            int instructionCount;
            string layout;
            string keyText;
            if (version is Version2First or Version2Second)
            {
                int codeSize = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(8)));
                int argsSize = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(12)));
                byte[] code = raw.AsSpan(HeaderSize, codeSize).ToArray();
                Require(TryFindV2Key(code, version, argsSize, out byte[] key, out instructionCount),
                    "Unable to derive YU-RIS YSTB V2 key.");
                byte[] plainCode = XorSegment(code, key);
                byte[] plainArgs = XorSegment(raw.AsSpan(HeaderSize + codeSize, argsSize), key);
                entries = ExtractV2(plainCode, plainArgs, version);
                layout = "V2";
                keyText = "0x" + BinaryPrimitives.ReadUInt32LittleEndian(key).ToString("X8", CultureInfo.InvariantCulture);
            }
            else
            {
                V5Header header = default;
                Require(version == Version5 && TryReadV5Header(raw.Length, raw, context.Limits, out header),
                    "Invalid YU-RIS YSTB V5 header.");
                instructionCount = header.InstCount;
                entries = ExtractV5(raw, header, out keyText);
                layout = "V5";
            }

            string versionText = "0x" + version.ToString("X4", CultureInfo.InvariantCulture);
            var builder = new StringBuilder();
            builder.Append("# YU-RIS YSTB script — version ")
                .Append(versionText).Append(" (").Append(layout).Append(") — ")
                .Append(instructionCount.ToString(CultureInfo.InvariantCulture)).Append(" instructions, ")
                .Append(entries.Count.ToString(CultureInfo.InvariantCulture)).AppendLine(" text entries");
            builder.Append("# key ").AppendLine(keyText);
            foreach (TextEntry entry in entries)
            {
                builder.Append(entry.Offset.ToString("X8", CultureInfo.InvariantCulture)).Append('\t')
                    .Append(entry.Label).Append('\t')
                    .AppendLine(Escape(entry.Text));
            }

            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["yuris.version"] = versionText,
                ["yuris.layout"] = layout,
                ["yuris.key"] = keyText,
                ["yuris.instructions"] = instructionCount.ToString(CultureInfo.InvariantCulture),
                ["yuris.texts"] = entries.Count.ToString(CultureInfo.InvariantCulture),
                ["yuris.detail"] =
                    $"YU-RIS YSTB 脚本（{layout}，{versionText}）：{instructionCount} 条指令 / {entries.Count} 条文本"
            };
            return ValueTask.FromResult(Result<DecodedText>.Ok(new DecodedText(
                builder.ToString(), FormatId, "YU-RIS YSTB 脚本", ".txt", null, metadata)));
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<DecodedText>(e, virtualName));
        }
    }

    private static bool TryReadV5Header(long length, ReadOnlySpan<byte> head, ResourceLimits limits, out V5Header header)
    {
        header = default;
        if (head.Length < HeaderSize) return false;
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(head[4..]);
        if (version != Version5) return false;
        uint instCount = BinaryPrimitives.ReadUInt32LittleEndian(head[8..]);
        uint instIndexSize = BinaryPrimitives.ReadUInt32LittleEndian(head[12..]);
        uint argsIndexSize = BinaryPrimitives.ReadUInt32LittleEndian(head[16..]);
        uint argsDataSize = BinaryPrimitives.ReadUInt32LittleEndian(head[20..]);
        uint lineNumbersSize = BinaryPrimitives.ReadUInt32LittleEndian(head[24..]);
        long budget = Math.Min(limits.MaxMemoryCacheBytes, limits.MaxExtractionBytes);
        if (instCount == 0 || instCount > limits.MaxEntryCount || instCount > 1_000_000) return false;
        if ((ulong)instCount * 4 != instIndexSize) return false;
        if (argsIndexSize % 12 != 0) return false;
        if (lineNumbersSize % 4 != 0) return false;
        long total = HeaderSize + (long)instIndexSize + argsIndexSize + argsDataSize + lineNumbersSize;
        if (total != length) return false;
        if (instIndexSize > budget || argsIndexSize > budget || argsDataSize > budget) return false;
        if (argsDataSize != 0 && argsIndexSize < 12) return false;
        header = new V5Header(version, (int)instCount, (int)instIndexSize,
            (int)argsIndexSize, (int)argsDataSize, (int)lineNumbersSize);
        return true;
    }

    private static bool TryFindV2Key(
        ReadOnlySpan<byte> code,
        uint version,
        int argsSize,
        out byte[] key,
        out int instructions)
    {
        key = [];
        instructions = 0;
        if (code.Length < 18) return false;

        Span<byte> k0Candidates = stackalloc byte[] { code[4], code[12], code[16] };
        Span<byte> k1Candidates = stackalloc byte[] { code[5], code[9], code[13], code[17] };
        Span<int> seen = stackalloc int[16];
        int seenCount = 0;
        // Avoid a 256-entry table in source; special opcodes are checked directly.
        for (int i = 0; i < k0Candidates.Length; i++)
        {
            for (int j = 0; j < k1Candidates.Length; j++)
            {
                byte k0 = k0Candidates[i];
                byte k1 = k1Candidates[j];
                int pair = (k0 << 8) | k1;
                bool duplicate = false;
                for (int s = 0; s < seenCount; s++)
                {
                    if (seen[s] == pair) { duplicate = true; break; }
                }
                if (duplicate) continue;
                seen[seenCount++] = pair;

                byte op0 = (byte)(code[0] ^ k0);
                byte argc0 = (byte)(code[1] ^ k1);
                if (argc0 > 64) continue;
                bool firstSpecial = IsV2Special(version, op0);
                int firstLength = firstSpecial ? 10 : 6 + argc0 * 12;
                if (firstLength > code.Length) continue;

                bool firstHasArgs = argc0 > 0 && !firstSpecial;
                byte un1Lo = 0;
                if (firstHasArgs)
                {
                    un1Lo = (byte)(code[8] ^ k0);
                    byte un1Hi = (byte)(code[9] ^ k1);
                    if (un1Lo > 3 || un1Hi > 0x1F) continue;
                }

                if (firstHasArgs && un1Lo != 0)
                {
                    byte sizeHi2 = (byte)(code[12] ^ k0);
                    byte sizeHi3 = (byte)(code[13] ^ k1);
                    byte rvaHi2 = (byte)(code[16] ^ k0);
                    byte rvaHi3 = (byte)(code[17] ^ k1);
                    for (int k2 = 0; k2 < 256; k2++)
                    {
                        byte size0 = (byte)(code[10] ^ k2);
                        byte rva0 = (byte)(code[14] ^ k2);
                        for (int k3 = 0; k3 < 256; k3++)
                        {
                            byte size1 = (byte)(code[11] ^ k3);
                            byte rva1 = (byte)(code[15] ^ k3);
                            uint size = (uint)(size0 | (size1 << 8) | (sizeHi2 << 16) | (sizeHi3 << 24));
                            uint rva = (uint)(rva0 | (rva1 << 8) | (rvaHi2 << 16) | (rvaHi3 << 24));
                            if ((ulong)rva + size > (ulong)argsSize) continue;
                            if (!QuickNextInstruction(code, version, firstLength, k0, k1, (byte)k2, (byte)k3)) continue;
                            int count = ValidateV2Code(code, version, argsSize, k0, k1, (byte)k2, (byte)k3);
                            if (count >= 0)
                            {
                                key = [k0, k1, (byte)k2, (byte)k3];
                                instructions = count;
                                return true;
                            }
                        }
                    }
                }
                else
                {
                    for (int k2 = 0; k2 < 256; k2++)
                    {
                        for (int k3 = 0; k3 < 256; k3++)
                        {
                            if (!QuickNextInstruction(code, version, firstLength, k0, k1, (byte)k2, (byte)k3)) continue;
                            int count = ValidateV2Code(code, version, argsSize, k0, k1, (byte)k2, (byte)k3);
                            if (count >= 0)
                            {
                                key = [k0, k1, (byte)k2, (byte)k3];
                                instructions = count;
                                return true;
                            }
                        }
                    }
                }
            }
        }
        return false;
    }

    private static bool QuickNextInstruction(
        ReadOnlySpan<byte> code,
        uint version,
        int position,
        byte k0,
        byte k1,
        byte k2,
        byte k3)
    {
        int length = code.Length;
        if (position >= length) return true;
        if (position + 6 > length) return true; // trailing zero padding is validated by the full parser
        byte op = XorAt(code, position, k0, k1, k2, k3);
        if (IsV2Special(version, op)) return position + 10 <= length;
        byte argc = XorAt(code, position + 1, k0, k1, k2, k3);
        if (argc > 64) return false;
        int instructionLength = 6 + argc * 12;
        if (position + instructionLength > length) return false;
        if (argc > 0)
        {
            byte un1Lo = XorAt(code, position + 8, k0, k1, k2, k3);
            byte un1Hi = XorAt(code, position + 9, k0, k1, k2, k3);
            if (un1Lo > 3 || un1Hi > 0x1F) return false;
        }
        return true;
    }

    private static int ValidateV2Code(
        ReadOnlySpan<byte> code,
        uint version,
        int argsSize,
        byte k0,
        byte k1,
        byte k2,
        byte k3)
    {
        int length = code.Length;
        int position = 0;
        int count = 0;
        while (position < length)
        {
            if (position + 6 > length)
            {
                for (int i = position; i < length; i++)
                {
                    if (XorAt(code, i, k0, k1, k2, k3) != 0) return -1;
                }
                return count;
            }
            byte op = XorAt(code, position, k0, k1, k2, k3);
            if (IsV2Special(version, op))
            {
                if (position + 10 > length) return -1;
                position += 10;
                count++;
                continue;
            }
            byte argc = XorAt(code, position + 1, k0, k1, k2, k3);
            if (argc > 64) return -1;
            int instructionLength = 6 + argc * 12;
            if (position + instructionLength > length) return -1;
            for (int arg = 0; arg < argc; arg++)
            {
                int entry = position + 6 + arg * 12;
                byte un1Lo = XorAt(code, entry + 2, k0, k1, k2, k3);
                byte un1Hi = XorAt(code, entry + 3, k0, k1, k2, k3);
                if (un1Lo > 3 || un1Hi > 0x1F) return -1;
                if (un1Lo != 0)
                {
                    uint size = XorU32(code, entry + 4, k0, k1, k2, k3);
                    uint rva = XorU32(code, entry + 8, k0, k1, k2, k3);
                    if ((ulong)rva + size > (ulong)argsSize) return -1;
                }
            }
            position += instructionLength;
            count++;
        }
        return count;
    }

    private static bool IsV2Special(uint version, byte op) => version == Version2First
        ? op is 0x38 or 0x7B
        : op is 0x38 or 0x3B or 0x7B;

    private static byte XorAt(ReadOnlySpan<byte> code, int index, byte k0, byte k1, byte k2, byte k3)
    {
        byte key = (index & 3) switch
        {
            0 => k0,
            1 => k1,
            2 => k2,
            _ => k3
        };
        return (byte)(code[index] ^ key);
    }

    private static uint XorU32(ReadOnlySpan<byte> code, int index, byte k0, byte k1, byte k2, byte k3) =>
        (uint)(XorAt(code, index, k0, k1, k2, k3)
            | (XorAt(code, index + 1, k0, k1, k2, k3) << 8)
            | (XorAt(code, index + 2, k0, k1, k2, k3) << 16)
            | (XorAt(code, index + 3, k0, k1, k2, k3) << 24));

    private static byte[] XorSegment(ReadOnlySpan<byte> cipher, ReadOnlySpan<byte> key)
    {
        byte[] plain = new byte[cipher.Length];
        for (int i = 0; i < cipher.Length; i++)
            plain[i] = (byte)(cipher[i] ^ key[i & 3]);
        return plain;
    }

    private static List<TextEntry> ExtractV2(ReadOnlySpan<byte> code, ReadOnlySpan<byte> args, uint version)
    {
        var entries = new List<TextEntry>();
        byte msgOp = version == Version2First ? (byte)0x54 : (byte)0x57;
        byte callOp = version == Version2First ? (byte)0x19 : (byte)0x1A;
        int position = 0;
        while (position + 6 <= code.Length)
        {
            byte op = code[position];
            if (IsV2Special(version, op))
            {
                if (position + 10 > code.Length) break;
                position += 10;
                continue;
            }
            byte argc = code[position + 1];
            if (argc > 64) throw new InvalidDataException("Invalid YU-RIS V2 argument count.");
            int instructionLength = 6 + argc * 12;
            if (position + instructionLength > code.Length)
                throw new InvalidDataException("Truncated YU-RIS V2 instruction.");
            int argBase = position + 6;
            if (op == msgOp && argc >= 1)
            {
                string? text = ExtractV2TextArg(code, args, argBase);
                if (!string.IsNullOrEmpty(text))
                    entries.Add(new TextEntry(HeaderSize + position, "TEXT", text));
            }
            else if (op == callOp && argc >= 1)
            {
                string? function = ExtractV2StringArg(code, args, argBase);
                if (function is not null && TextFunctions.Contains(function))
                {
                    string label = LabelFor(function);
                    for (int arg = 1; arg < argc; arg++)
                    {
                        string? value = ExtractV2StringArg(code, args, argBase + arg * 12);
                        if (value is not null && IsUsableText(value))
                            entries.Add(new TextEntry(HeaderSize + position, label, value));
                    }
                }
            }
            position += instructionLength;
        }
        return entries;
    }

    private static string? ExtractV2TextArg(ReadOnlySpan<byte> code, ReadOnlySpan<byte> args, int entry)
    {
        int un1 = U16(code, entry + 2);
        uint size = U32(code, entry + 4);
        uint rva = U32(code, entry + 8);
        return (un1 & 0xFF) == 0
            ? RawAt(args, rva, size)
            : ExtractV2StringArg(code, args, entry);
    }

    private static string? ExtractV2StringArg(ReadOnlySpan<byte> code, ReadOnlySpan<byte> args, int entry)
    {
        int un1 = U16(code, entry + 2);
        if ((un1 & 0xFF) != 3) return null;
        uint rva = U32(code, entry + 8);
        if ((ulong)rva + 3 > (ulong)args.Length) return null;
        byte resourceType = args[(int)rva];
        int contentLength = U16(args, (int)rva + 1);
        if (resourceType != 0x4D) return null;
        if ((ulong)rva + 3UL + (ulong)contentLength > (ulong)args.Length) return null;
        string value = ScenarioText.Decode(args.Slice((int)rva + 3, contentLength));
        return Unquote(value.TrimEnd('\0'));
    }

    private static List<TextEntry> ExtractV5(byte[] raw, V5Header header, out string keyText)
    {
        int argsStart = HeaderSize + header.InstIndexSize;
        int argsDataStart = argsStart + header.ArgsIndexSize;
        uint keyValue = 0;
        if (header.ArgsDataSize != 0)
        {
            Require(header.ArgsIndexSize >= 12);
            keyValue = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(argsStart + 8));
        }
        keyText = "0x" + keyValue.ToString("X8", CultureInfo.InvariantCulture);
        byte[] key = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(key, keyValue);
        byte[] instructions = XorSegment(raw.AsSpan(HeaderSize, header.InstIndexSize), key);
        byte[] argIndex = XorSegment(raw.AsSpan(argsStart, header.ArgsIndexSize), key);
        byte[] argData = XorSegment(raw.AsSpan(argsDataStart, header.ArgsDataSize), key);
        int argCount = header.ArgsIndexSize / 12;

        var entries = new List<TextEntry>();
        int argCursor = 0;
        for (int i = 0; i < header.InstCount; i++)
        {
            byte op = instructions[i * 4];
            byte argc = instructions[i * 4 + 1];
            if (argc > 64 || argCursor + argc > argCount)
                throw new InvalidDataException("YU-RIS V5 argument index exceeds table.");
            if (op == 0x6C && argc >= 1)
            {
                string? text = ExtractV5TextArg(argIndex, argData, argCursor);
                if (!string.IsNullOrEmpty(text))
                    entries.Add(new TextEntry(HeaderSize + i * 4, "TEXT", text));
            }
            else if (op == 0x2B && argc >= 1)
            {
                string? function = ExtractV5StringArg(argIndex, argData, argCursor);
                if (function is not null && TextFunctions.Contains(function))
                {
                    string label = LabelFor(function);
                    for (int arg = 1; arg < argc; arg++)
                    {
                        string? value = ExtractV5StringArg(argIndex, argData, argCursor + arg);
                        if (value is not null && IsUsableText(value))
                            entries.Add(new TextEntry(HeaderSize + i * 4, label, value));
                    }
                }
            }
            argCursor += argc;
        }
        Require(argCursor == argCount, "YU-RIS V5 argument count does not match index table.");
        return entries;
    }

    private static string? ExtractV5TextArg(ReadOnlySpan<byte> index, ReadOnlySpan<byte> data, int arg)
    {
        int type = U16(index, arg * 12 + 2);
        if (type == 3) return ExtractV5StringArg(index, data, arg);
        if (type != 0) return null;
        uint size = U32(index, arg * 12 + 4);
        uint offset = U32(index, arg * 12 + 8);
        return RawAt(data, offset, size);
    }

    private static string? ExtractV5StringArg(ReadOnlySpan<byte> index, ReadOnlySpan<byte> data, int arg)
    {
        int type = U16(index, arg * 12 + 2);
        if (type != 3) return null;
        uint offset = U32(index, arg * 12 + 8);
        if ((ulong)offset + 3 > (ulong)data.Length) return null;
        byte resourceType = data[(int)offset];
        int contentLength = U16(data, (int)offset + 1);
        if (resourceType != 0x4D) return null;
        if ((ulong)offset + 3UL + (ulong)contentLength > (ulong)data.Length) return null;
        string value = ScenarioText.Decode(data.Slice((int)offset + 3, contentLength));
        return Unquote(value.TrimEnd('\0'));
    }

    private static string? RawAt(ReadOnlySpan<byte> data, uint offset, uint size)
    {
        if ((ulong)offset + size > (ulong)data.Length) return null;
        if (size == 0) return null;
        string value = ScenarioText.Decode(data.Slice((int)offset, (int)size)).TrimEnd('\0');
        return value.Length == 0 ? null : value;
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2 &&
            ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
            return value[1..^1];
        return value;
    }

    private static bool IsUsableText(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        foreach (char character in value)
        {
            if (character == '\0') return false;
            if (character < 0x20 && character is not ('\r' or '\n' or '\t')) return false;
        }
        return true;
    }

    private static string LabelFor(string function) => function.ToLowerInvariant() switch
    {
        "es.char.name" => "NAME",
        "es.char.name.path.set" => "PATH",
        "es.char.name.mark.set" => "MARK",
        "es.sel.set" => "CHOICE",
        "es.input.str.set" => "INPUT",
        "es.tips.def.set" or "es.tips.tx.def.set" => "TIPS",
        _ => "CALL"
    };

    private static string Escape(string value) =>
        value.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\\n").Replace("\t", "\\t");
}
