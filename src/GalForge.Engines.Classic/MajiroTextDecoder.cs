using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>
/// Decodes Majiro compiled script objects ("MajiroObjX1.000" encrypted bytecode
/// and "MajiroObjV1.000" plaintext bytecode). The encrypted variant only XORs
/// the bytecode section with the 1024-byte CRC-32 table, so the original
/// instructions and inline strings can be recovered without keys.
/// </summary>
public sealed class MajiroTextDecoder()
    : ClassicFormat("text.majiro.mjo", "Majiro compiled script", "Majiro", ".mjo"), ITextDecoder
{
    private const string EncryptedSignature = "MajiroObjX1.000\0";
    private const string PlainSignature = "MajiroObjV1.000\0";
    private const int HeaderSize = 28;
    private const int MinimumSize = HeaderSize + 4 + 2;

    private static readonly byte[] CryptKey = BuildCryptKey();
    private static readonly Dictionary<ushort, MajiroOpcode> Opcodes = BuildOpcodes();

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < MinimumSize || limits.MaxProbeBytes < HeaderSize) return false;
        Span<byte> signature = stackalloc byte[16];
        s.ReadExactlyAt(0, signature);
        if (!signature.SequenceEqual(Encoding.ASCII.GetBytes(EncryptedSignature)) &&
            !signature.SequenceEqual(Encoding.ASCII.GetBytes(PlainSignature)))
            return false;

        uint functionCount = s.ReadUInt32LE(24);
        long limit = Math.Min((long)limits.MaxEntryCount, 100_000L);
        if (functionCount == 0 || functionCount > limit) return false;
        long codeSizeOffset = HeaderSize + functionCount * 8L;
        if (codeSizeOffset + 4 > s.Length || codeSizeOffset + 4 > Math.Max(limits.MaxProbeBytes, HeaderSize))
            return false;
        int codeSize = s.ReadInt32LE(codeSizeOffset);
        return codeSize >= 2 && codeSizeOffset + 4 + codeSize <= s.Length;
    }

    public ValueTask<Result<DecodedText>> DecodeAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Not a Majiro compiled script.");
            long maxBytes = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
            if (source.Length > maxBytes)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Majiro script exceeds the decode budget.");

            byte[] raw = source.ReadBytesAt(0, (int)source.Length);
            bool encrypted = raw.AsSpan(0, 16).SequenceEqual(Encoding.ASCII.GetBytes(EncryptedSignature));
            uint entryPoint = U32(raw, 16);
            uint readMarkSize = U32(raw, 20);
            int functionCount = Size(U32(raw, 24), Math.Min((long)context.Limits.MaxEntryCount, 100_000L));
            Require(functionCount > 0, "Majiro script has no functions.");
            int codeSizeOffset = HeaderSize + functionCount * 8;
            Require(codeSizeOffset + 4 <= raw.Length, "Truncated Majiro function table.");
            var functions = new (uint Hash, uint Offset)[functionCount];
            for (int i = 0; i < functionCount; i++)
            {
                int entry = HeaderSize + i * 8;
                functions[i] = (U32(raw, entry), U32(raw, entry + 4));
            }
            int codeSize = Size(I32(raw, codeSizeOffset), maxBytes);
            Require(codeSize > 0 && codeSizeOffset + 4L + codeSize <= raw.Length,
                "Majiro bytecode range is outside the object.");
            byte[] code = raw.AsSpan(codeSizeOffset + 4, codeSize).ToArray();
            if (encrypted)
            {
                for (int i = 0; i < code.Length; i++)
                    code[i] ^= CryptKey[i & 0x3FF];
            }

            var builder = new StringBuilder();
            builder.Append("# Majiro script — ")
                .Append(functionCount.ToString(CultureInfo.InvariantCulture)).Append(" functions, ")
                .Append(codeSize.ToString(CultureInfo.InvariantCulture)).AppendLine(" code bytes");
            builder.Append("# entry=0x").Append(entryPoint.ToString("X4", CultureInfo.InvariantCulture));
            if (readMarkSize != 0)
                builder.Append(" readmark=0x").Append(readMarkSize.ToString("X4", CultureInfo.InvariantCulture));
            builder.AppendLine();
            for (int i = 0; i < functionCount; i++)
            {
                builder.Append("# func[").Append(i.ToString(CultureInfo.InvariantCulture)).Append("] @")
                    .Append(functions[i].Hash.ToString("x8", CultureInfo.InvariantCulture))
                    .Append(" offset 0x").Append(functions[i].Offset.ToString("X4", CultureInfo.InvariantCulture))
                    .AppendLine();
            }
            builder.Append("# encrypted=").Append(encrypted ? "MajiroObjX1" : "MajiroObjV1").AppendLine();

            int position = 0, instructionCount = 0, stringCount = 0;
            while (position < code.Length)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                int offset = position;
                Require(position + 2 <= code.Length, "Truncated Majiro opcode.");
                int value = U16(code, position);
                position += 2;
                if (!Opcodes.TryGetValue((ushort)value, out MajiroOpcode? opcode) || opcode is null)
                    throw new InvalidDataException($"Unknown Majiro opcode 0x{value:X4} at 0x{offset:X4}.");
                builder.Append(offset.ToString("X4", CultureInfo.InvariantCulture)).Append("  ")
                    .Append(opcode.Mnemonic.PadRight(14));
                foreach (char operand in opcode.Encoding)
                {
                    switch (operand)
                    {
                        case 't':
                        {
                            Require(position + 2 <= code.Length, "Truncated Majiro type list.");
                            int count = U16(code, position);
                            position += 2;
                            Require(position + count <= code.Length, "Truncated Majiro type list.");
                            builder.Append(" [");
                            for (int i = 0; i < count; i++)
                            {
                                if (i > 0) builder.Append(", ");
                                builder.Append(TypeName(code[position + i]));
                            }
                            builder.Append(']');
                            position += count;
                            break;
                        }
                        case 's':
                        {
                            Require(position + 2 <= code.Length, "Truncated Majiro string length.");
                            int length = U16(code, position);
                            position += 2;
                            Require(length >= 1 && position + length <= code.Length, "Truncated Majiro string.");
                            int bytes = length - 1;
                            string text = ScenarioText.Decode(code.AsSpan(position, bytes));
                            position += length;
                            stringCount++;
                            builder.Append(" \"").Append(Escape(text)).Append('"');
                            break;
                        }
                        case 'f':
                        {
                            Require(position + 2 <= code.Length, "Truncated Majiro flags.");
                            int flags = U16(code, position);
                            position += 2;
                            builder.Append(' ').Append(FormatFlags(flags));
                            break;
                        }
                        case 'h':
                        {
                            Require(position + 4 <= code.Length, "Truncated Majiro name hash.");
                            uint hash = U32(code, position);
                            position += 4;
                            builder.Append(" $").Append(hash.ToString("x8", CultureInfo.InvariantCulture));
                            break;
                        }
                        case 'o':
                        {
                            Require(position + 2 <= code.Length, "Truncated Majiro variable offset.");
                            short variable = I16(code, position);
                            position += 2;
                            builder.Append(' ').Append(variable.ToString(CultureInfo.InvariantCulture));
                            break;
                        }
                        case '0':
                            Require(position + 4 <= code.Length, "Truncated Majiro address placeholder.");
                            position += 4;
                            break;
                        case 'i':
                        {
                            Require(position + 4 <= code.Length, "Truncated Majiro integer.");
                            int number = I32(code, position);
                            position += 4;
                            builder.Append(' ').Append(number.ToString(CultureInfo.InvariantCulture));
                            break;
                        }
                        case 'r':
                        {
                            Require(position + 4 <= code.Length, "Truncated Majiro float.");
                            float number = BinaryPrimitives.ReadSingleLittleEndian(code.AsSpan(position));
                            position += 4;
                            builder.Append(' ').Append(number.ToString("R", CultureInfo.InvariantCulture));
                            break;
                        }
                        case 'a':
                        {
                            Require(position + 2 <= code.Length, "Truncated Majiro argument count.");
                            int count = U16(code, position);
                            position += 2;
                            builder.Append('(').Append(count.ToString(CultureInfo.InvariantCulture)).Append(')');
                            break;
                        }
                        case 'j':
                        {
                            Require(position + 4 <= code.Length, "Truncated Majiro jump offset.");
                            int jump = I32(code, position);
                            position += 4;
                            builder.Append(' ').Append(FormatJump(jump));
                            break;
                        }
                        case 'l':
                        {
                            Require(position + 2 <= code.Length, "Truncated Majiro line number.");
                            int line = U16(code, position);
                            position += 2;
                            builder.Append(" #").Append(line.ToString(CultureInfo.InvariantCulture));
                            break;
                        }
                        case 'c':
                        {
                            Require(position + 2 <= code.Length, "Truncated Majiro switch count.");
                            int count = U16(code, position);
                            position += 2;
                            Require(position + count * 4 <= code.Length, "Truncated Majiro switch table.");
                            builder.Append(" [");
                            for (int i = 0; i < count; i++)
                            {
                                if (i > 0) builder.Append(", ");
                                builder.Append(FormatJump(I32(code, position + i * 4)));
                            }
                            builder.Append(']');
                            position += count * 4;
                            break;
                        }
                        default:
                            throw new InvalidDataException($"Unsupported Majiro operand encoding '{operand}'.");
                    }
                }
                builder.AppendLine();
                instructionCount++;
            }

            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["majiro.kind"] = "script",
                ["majiro.functions"] = functionCount.ToString(CultureInfo.InvariantCulture),
                ["majiro.instructions"] = instructionCount.ToString(CultureInfo.InvariantCulture),
                ["majiro.strings"] = stringCount.ToString(CultureInfo.InvariantCulture),
                ["majiro.encrypted"] = encrypted ? "true" : "false",
                ["majiro.detail"] = $"脚本 {functionCount} 函数 / {instructionCount} 指令 / {stringCount} 字符串"
            };
            return ValueTask.FromResult(Result<DecodedText>.Ok(new DecodedText(
                builder.ToString(), FormatId, "Majiro 编译脚本", ".txt", code, metadata)));
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<DecodedText>(e, virtualName));
        }
    }

    private static string TypeName(byte value) => value switch
    {
        0 => "int",
        1 => "float",
        2 => "string",
        3 => "int[]",
        4 => "float[]",
        5 => "string[]",
        _ => "unknown"
    };

    private static string FormatFlags(int flags)
    {
        string scope = ((flags >> 5) & 7) switch
        {
            0 => "persistent",
            1 => "save",
            2 => "thread",
            3 => "local",
            _ => "scope?"
        };
        string type = ((flags >> 8) & 7) switch
        {
            0 => "int",
            1 => "float",
            2 => "string",
            3 => "int[]",
            4 => "float[]",
            5 => "string[]",
            _ => "type?"
        };
        var text = new StringBuilder(scope).Append(' ').Append(type);
        switch ((flags >> 3) & 3)
        {
            case 1: text.Append(" invert_numeric"); break;
            case 2: text.Append(" invert_boolean"); break;
            case 3: text.Append(" invert_bitwise"); break;
        }
        switch (flags & 7)
        {
            case 1: text.Append(" preinc"); break;
            case 2: text.Append(" predec"); break;
            case 3: text.Append(" postinc"); break;
            case 4: text.Append(" postdec"); break;
        }
        int dimension = (flags >> 11) & 3;
        if (dimension is >= 1 and <= 3) text.Append(" dim").Append(dimension);
        return text.ToString();
    }

    private static string FormatJump(int offset) => offset switch
    {
        < 0 => $"@~-{-offset:X4}",
        > 0 => $"@~+{offset:X4}",
        _ => "@~0"
    };

    private static string Escape(string value)
    {
        var builder = new StringBuilder(value.Length + 8);
        foreach (char c in value)
        {
            switch (c)
            {
                case '\\': builder.Append("\\\\"); break;
                case '"': builder.Append("\\\""); break;
                case '\r': builder.Append("\\r"); break;
                case '\n': builder.Append("\\n"); break;
                case '\t': builder.Append("\\t"); break;
                default:
                    if (c < 0x20) builder.Append("\\x").Append(((int)c).ToString("X2", CultureInfo.InvariantCulture));
                    else builder.Append(c);
                    break;
            }
        }
        return builder.ToString();
    }

    private static byte[] BuildCryptKey()
    {
        const uint polynomial = 0xEDB88320;
        var key = new byte[1024];
        for (int i = 0; i < 256; i++)
        {
            uint value = (uint)i;
            for (int bit = 0; bit < 8; bit++)
                value = (value & 1) != 0 ? (value >> 1) ^ polynomial : value >> 1;
            BinaryPrimitives.WriteUInt32LittleEndian(key.AsSpan(i * 4), value);
        }
        return key;
    }

    private static Dictionary<ushort, MajiroOpcode> BuildOpcodes()
    {
        var ops = new Dictionary<ushort, MajiroOpcode>();
        void Add(int value, string mnemonic, string encoding) =>
            ops[(ushort)value] = new MajiroOpcode(mnemonic, encoding);

        // Binary operators: 6 type slots (int, float, string, int[], float[], string[])
        // spaced by 8; only some slots exist for a given operator family.
        (int Base, string Name, int Mask)[] binary =
        [
            (0x100, "mul", 3), (0x108, "div", 3), (0x110, "mod", 1),
            (0x118, "add", 7), (0x120, "sub", 3), (0x128, "shr", 1),
            (0x130, "shl", 1), (0x138, "cle", 7), (0x140, "clt", 7),
            (0x148, "cge", 7), (0x150, "cgt", 7), (0x158, "ceq", 63),
            (0x160, "cne", 63), (0x168, "xor", 1), (0x170, "andl", 1),
            (0x178, "orl", 1), (0x180, "and", 1), (0x188, "or", 1)
        ];
        foreach (var item in binary) AddVariants(ops, item.Base, item.Name, "", item.Mask);

        Add(0x190, "notl", ""); Add(0x198, "not", "");
        Add(0x1A0, "neg.i", ""); Add(0x1A1, "neg.r", "");
        Add(0x191, "nop.191", ""); Add(0x1A8, "nop.1a8", ""); Add(0x1A9, "nop.1a9", "");

        (int Base, string Name, int Mask)[] assignments =
        [
            (0x1B0, "st", 63), (0x1B8, "st.mul", 3), (0x1C0, "st.div", 3),
            (0x1C8, "st.mod", 1), (0x1D0, "st.add", 7), (0x1D8, "st.sub", 3),
            (0x1E0, "st.shl", 1), (0x1E8, "st.shr", 1), (0x1F0, "st.and", 1),
            (0x1F8, "st.xor", 1), (0x200, "st.or", 1)]
        ;
        foreach (var item in assignments) AddVariants(ops, item.Base, item.Name, "fho", item.Mask);
        (int Base, string Name, int Mask)[] pushAssignments =
        [
            (0x210, "stp", 63), (0x218, "stp.mul", 3), (0x220, "stp.div", 3),
            (0x228, "stp.mod", 1), (0x230, "stp.add", 7), (0x238, "stp.sub", 3),
            (0x240, "stp.shl", 1), (0x248, "stp.shr", 1), (0x250, "stp.and", 1),
            (0x258, "stp.xor", 1), (0x260, "stp.or", 1)]
        ;
        foreach (var item in pushAssignments) AddVariants(ops, item.Base, item.Name, "fho", item.Mask);
        (int Base, string Name, int Mask)[] elementAssignments =
        [
            (0x270, "stelem", 7), (0x278, "stelem.mul", 3), (0x280, "stelem.div", 3),
            (0x288, "stelem.mod", 1), (0x290, "stelem.add", 7), (0x298, "stelem.sub", 3),
            (0x2A0, "stelem.shl", 1), (0x2A8, "stelem.shr", 1), (0x2B0, "stelem.and", 1),
            (0x2B8, "stelem.xor", 1), (0x2C0, "stelem.or", 1)]
        ;
        foreach (var item in elementAssignments) AddVariants(ops, item.Base, item.Name, "fho", item.Mask);
        (int Base, string Name, int Mask)[] elementPushAssignments =
        [
            (0x2D0, "stelemp", 7), (0x2D8, "stelemp.mul", 3), (0x2E0, "stelemp.div", 3),
            (0x2E8, "stelemp.mod", 1), (0x2F0, "stelemp.add", 7), (0x2F8, "stelemp.sub", 3),
            (0x300, "stelemp.shl", 1), (0x308, "stelemp.shr", 1), (0x310, "stelemp.and", 1),
            (0x318, "stelemp.xor", 1), (0x320, "stelemp.or", 1)]
        ;
        foreach (var item in elementPushAssignments) AddVariants(ops, item.Base, item.Name, "fho", item.Mask);

        (int Value, string Name, string Encoding)[] special =
        [
            (0x800, "ldc.i", "i"), (0x801, "ldstr", "s"), (0x802, "ld", "fho"), (0x803, "ldc.r", "r"),
            (0x80F, "call", "h0a"), (0x810, "callp", "h0a"), (0x829, "alloca", "t"), (0x82B, "ret", ""),
            (0x82C, "br", "j"), (0x82D, "brtrue", "j"), (0x82E, "brfalse", "j"), (0x82F, "pop", ""),
            (0x830, "br.case", "j"), (0x831, "bne.case", "j"), (0x832, "bge.case", "j"),
            (0x833, "ble.case", "j"), (0x838, "blt.case", "j"), (0x839, "bgt.case", "j"),
            (0x834, "syscall", "ha"), (0x835, "syscallp", "ha"), (0x836, "argcheck", "t"),
            (0x837, "ldelem", "fho"), (0x83A, "line", "l"), (0x83B, "bsel.1", "j"),
            (0x83C, "bsel.3", "j"), (0x83D, "bsel.2", "j"), (0x83E, "conv.i", ""),
            (0x83F, "conv.r", ""), (0x840, "text", "s"), (0x841, "proc", ""), (0x842, "ctrl", "s"),
            (0x843, "bsel.x", "j"), (0x844, "bsel.clr", ""), (0x845, "bsel.4", "j"),
            (0x846, "bsel.jmp.4", ""), (0x847, "bsel.5", "j"), (0x850, "switch", "c")
        ];
        foreach (var item in special) Add(item.Value, item.Name, item.Encoding);
        return ops;
    }

    private static void AddVariants(Dictionary<ushort, MajiroOpcode> ops, int baseValue, string name, string encoding, int mask)
    {
        if ((mask & 1) != 0) ops[(ushort)baseValue] = new MajiroOpcode(mask == 1 ? name : name + ".i", encoding);
        if ((mask & 2) != 0) ops[(ushort)(baseValue + 1)] = new MajiroOpcode(name + ".r", encoding);
        if ((mask & 4) != 0) ops[(ushort)(baseValue + 2)] = new MajiroOpcode(name + ".s", encoding);
        if ((mask & 8) != 0) ops[(ushort)(baseValue + 3)] = new MajiroOpcode(name + ".iarr", encoding);
        if ((mask & 16) != 0) ops[(ushort)(baseValue + 4)] = new MajiroOpcode(name + ".rarr", encoding);
        if ((mask & 32) != 0) ops[(ushort)(baseValue + 5)] = new MajiroOpcode(name + ".sarr", encoding);
    }

    private static short I16(byte[] data, int offset) =>
        BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(offset));

    private sealed record MajiroOpcode(string Mnemonic, string Encoding);
}
