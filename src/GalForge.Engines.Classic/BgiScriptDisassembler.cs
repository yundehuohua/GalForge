namespace GalForge.Engines.Classic;

/// <summary>
/// Text disassembler for BGI/Ethornell compiled scripts (v1 bytecode: 32-bit opcodes
/// with inline CP932/GBK strings). Operand layout and opcode names follow the
/// MIT-licensed Bgi_asdis project; this is an independent C# implementation.
/// </summary>
public static class BgiScriptDisassembler
{
    private static ReadOnlySpan<byte> HeaderSignatureBytes => "BurikoCompiledScriptVer1.00\0"u8;
    private const uint MaxOpcode = 0x5FF;
    private const int InstructionLimit = 1_000_000;
    private const int ChainLookahead = 24;
    private const int NoChain = -1_000_000;

    private enum OperandKind
    {
        None,
        I32,
        U32,
        Offset,
        String,
        Line,
        U32I32I32
    }

    private readonly record struct OpSpec(OperandKind Kind, string Format);

    private static readonly IReadOnlyDictionary<uint, OpSpec> ExplicitOps = new Dictionary<uint, OpSpec>
    {
        [0x000] = new(OperandKind.I32, "push_dword({0})"),
        [0x001] = new(OperandKind.Offset, "push_offset({0})"),
        [0x002] = new(OperandKind.I32, "push_base_offset({0})"),
        [0x003] = new(OperandKind.String, "push_string(\"{0}\")"),
        [0x004] = new(OperandKind.I32, "f_004({0})"),
        [0x005] = new(OperandKind.I32, "f_005({0})"),
        [0x006] = new(OperandKind.I32, "f_006({0})"),
        [0x007] = new(OperandKind.I32, "f_007({0})"),
        [0x008] = new(OperandKind.I32, "load({0})"),
        [0x009] = new(OperandKind.I32, "move({0})"),
        [0x00A] = new(OperandKind.I32, "move_arg({0})"),
        [0x00B] = new(OperandKind.I32, "f_00b({0})"),
        [0x00C] = new(OperandKind.I32, "f_00c({0})"),
        [0x00D] = new(OperandKind.I32, "f_00d({0})"),
        [0x00E] = new(OperandKind.I32, "f_00e({0})"),
        [0x00F] = new(OperandKind.I32, "f_00f({0})"),
        [0x010] = new(OperandKind.None, "load_base()"),
        [0x011] = new(OperandKind.None, "store_base()"),
        [0x012] = new(OperandKind.I32, "f_012({0})"),
        [0x013] = new(OperandKind.I32, "f_013({0})"),
        [0x014] = new(OperandKind.I32, "f_014({0})"),
        [0x015] = new(OperandKind.I32, "f_015({0})"),
        [0x016] = new(OperandKind.I32, "f_016({0})"),
        [0x017] = new(OperandKind.I32, "f_017({0})"),
        [0x018] = new(OperandKind.None, "jmp()"),
        [0x019] = new(OperandKind.U32, "jc({0})"),
        [0x01A] = new(OperandKind.None, "call()"),
        [0x01B] = new(OperandKind.None, "ret()"),
        [0x01E] = new(OperandKind.None, "reg_exception_handler()"),
        [0x01F] = new(OperandKind.None, "unreg_exception_handler()"),
        [0x020] = new(OperandKind.None, "add()"),
        [0x021] = new(OperandKind.None, "sub()"),
        [0x022] = new(OperandKind.None, "mul()"),
        [0x023] = new(OperandKind.None, "div()"),
        [0x024] = new(OperandKind.None, "mod()"),
        [0x025] = new(OperandKind.None, "and()"),
        [0x026] = new(OperandKind.None, "or()"),
        [0x027] = new(OperandKind.None, "xor()"),
        [0x028] = new(OperandKind.None, "not()"),
        [0x029] = new(OperandKind.None, "shl()"),
        [0x02A] = new(OperandKind.None, "shr()"),
        [0x02B] = new(OperandKind.None, "sar()"),
        [0x030] = new(OperandKind.None, "eq()"),
        [0x031] = new(OperandKind.None, "neq()"),
        [0x032] = new(OperandKind.None, "leq()"),
        [0x033] = new(OperandKind.None, "geq()"),
        [0x034] = new(OperandKind.None, "lt()"),
        [0x035] = new(OperandKind.None, "gt()"),
        [0x038] = new(OperandKind.None, "bool_and()"),
        [0x039] = new(OperandKind.None, "bool_or()"),
        [0x03A] = new(OperandKind.None, "bool_zero()"),
        [0x03F] = new(OperandKind.I32, "nargs({0})"),
        [0x07B] = new(OperandKind.U32I32I32, "f_07b(0x{0:x}, {1}, {2})"),
        [0x07E] = new(OperandKind.Offset, "f_07e({0})"),
        [0x07F] = new(OperandKind.Line, "line(\"{0}\", {1})"),
    };

    private static readonly Dictionary<uint, string> Names = BuildNames();

    public static bool LooksLikeBytecode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 16) return false;
        if (data.StartsWith(HeaderSignatureBytes))
            return data.Length > 0x20 && TryReadHeaderSize(data, out _);

        uint first = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (!ExplicitOps.ContainsKey(first) && first > MaxOpcode) return false;
        return TryParse(data, out var instructions, out _) && instructions.Count > 1;
    }

    public static bool TryDisassemble(
        ReadOnlySpan<byte> data,
        out string text,
        out int codeSize,
        out string? error)
    {
        try
        {
            text = Disassemble(data, out codeSize);
            error = null;
            return true;
        }
        catch (Exception ex) when (Binary.BadInput(ex))
        {
            text = string.Empty;
            codeSize = 0;
            error = ex.Message;
            return false;
        }
    }

    public static string Disassemble(ReadOnlySpan<byte> data, out int codeSize)
    {
        var builder = new StringBuilder();
        builder.AppendLine("; BGI/Ethornell v1 script disassembly (GalForge)");

        byte[] code;
        if (data.StartsWith(HeaderSignatureBytes))
        {
            if (!TryReadHeaderSize(data, out int headerSize) || headerSize > data.Length)
                throw new InvalidDataException("Invalid BGI script header size.");
            string headerText = Encoding.ASCII.GetString(data[..0x1C]).TrimEnd('\0');
            builder.Append("#header \"").Append(Escape(headerText)).AppendLine("\"");
            AppendImports(builder, data[..headerSize]);
            code = data[headerSize..].ToArray();
        }
        else
        {
            code = data.ToArray();
        }

        if (!TryParse(code, out var instructions, out var labelOffsets))
        {
            // Not script bytecode: expose printable strings instead of failing.
            builder.AppendLine("; Not valid v1 bytecode; extracted printable strings:");
            AppendStrings(builder, code);
            codeSize = 0;
            return builder.ToString();
        }

        codeSize = instructions.Count > 0 ? instructions[^1].End : 0;
        foreach (var instruction in instructions)
        {
            if (labelOffsets.Contains(instruction.Offset))
                builder.Append("\nL").Append(instruction.Offset.ToString("X5")).AppendLine(":");
            builder.Append('\t').Append(instruction.Text).AppendLine(";");
        }
        return builder.ToString();
    }

    private static bool TryReadHeaderSize(ReadOnlySpan<byte> data, out int headerSize)
    {
        headerSize = 0;
        if (data.Length < 0x20 || !data.StartsWith(HeaderSignatureBytes)) return false;
        uint relative = BinaryPrimitives.ReadUInt32LittleEndian(data[0x1C..]);
        long total = 0x1C + (long)relative;
        if (total < 0x20 || total > data.Length) return false;
        headerSize = (int)total;
        return true;
    }

    private static void AppendImports(StringBuilder builder, ReadOnlySpan<byte> header)
    {
        if (header.Length < 0x24) return;
        int count = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(header[0x20..]), 1024u);
        int pos = 0x24;
        var imports = new List<string>();
        for (int i = 0; i < count && pos < header.Length; i++)
        {
            int end = header[pos..].IndexOf((byte)0);
            if (end < 0) break;
            imports.Add(Escape(DecodeText(header.Slice(pos, end))));
            pos += end + 1;
        }
        foreach (string import in imports)
            builder.Append("#import \"").Append(import).AppendLine("\"");
    }

    private sealed record Instruction(int Offset, int End, string Text);

    private static bool TryParse(ReadOnlySpan<byte> code, out List<Instruction> instructions, out HashSet<int> labels)
    {
        instructions = [];
        labels = [];
        if (code.Length < 8) return false;
        var chainMemo = new Dictionary<long, int>();

        int scan = 0;
        int stringStart = code.Length;
        int lastTerminatorEnd = 0;
        while (scan < stringStart)
        {
            if (scan + 4 > code.Length)
            {
                if (lastTerminatorEnd == 0) return false;
                stringStart = lastTerminatorEnd;
                break;
            }
            uint op = BinaryPrimitives.ReadUInt32LittleEndian(code[scan..]);
            int opOffset = scan;
            scan += 4;
            if (op > MaxOpcode)
            {
                if (lastTerminatorEnd == 0) return false;
                stringStart = lastTerminatorEnd;
                break;
            }
            int operandSize = OperandSizeAt(code, opOffset, op, chainMemo);
            if (scan + operandSize > code.Length)
            {
                if (lastTerminatorEnd == 0) return false;
                stringStart = lastTerminatorEnd;
                break;
            }
            if ((op == 0x03 || op == 0x7F) && operandSize >= 4)
            {
                int offset = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(code[scan..]), (uint)code.Length);
                if (offset < stringStart) stringStart = offset;
            }
            if (op is 0x1B or 0xF4) lastTerminatorEnd = scan + operandSize;
            scan += operandSize;
        }

        int codeEnd = stringStart;
        if (codeEnd < 4 || codeEnd > code.Length) return false;

        int pos = 0;
        while (pos < codeEnd)
        {
            if (instructions.Count >= InstructionLimit) return false;
            uint op = BinaryPrimitives.ReadUInt32LittleEndian(code[pos..]);
            if (op > MaxOpcode) return false;
            int start = pos;
            pos += 4;
            int operandSize = OperandSizeAt(code, start, op, chainMemo);
            if (pos + operandSize > codeEnd) return false;

            string text = FormatInstruction(op, code, pos, operandSize, labels);
            pos += operandSize;
            instructions.Add(new Instruction(start, pos, text));
        }
        return instructions.Count > 0;
    }

    private static int OperandSize(uint op) => op switch
    {
        0x07B => 12,
        0x7F => 8,
        0x000 or 0x001 or 0x002 or 0x003 or 0x004 or 0x005 or 0x006 or 0x007 or 0x008 or 0x009 or 0x00A
            or 0x00B or 0x00C or 0x00D or 0x00E or 0x00F or 0x012 or 0x013 or 0x014 or 0x015
            or 0x016 or 0x017 or 0x019 or 0x03F or 0x07E => 4,
        _ => 0
    };

    private static int OperandSizeAt(
        ReadOnlySpan<byte> code,
        int opOffset,
        uint op,
        Dictionary<long, int> chainMemo)
    {
        int size = OperandSize(op);
        if (op != 0x016) return size;
        int noArgScore = BestChainScore(code, opOffset + 4, ChainLookahead, chainMemo);
        int withArgScore = opOffset + 8 <= code.Length
            ? BestChainScore(code, opOffset + 8, ChainLookahead, chainMemo)
            : NoChain;
        return noArgScore >= withArgScore ? 0 : 4;
    }

    private static int BestChainScore(
        ReadOnlySpan<byte> code,
        int position,
        int depth,
        Dictionary<long, int> memo)
    {
        if (depth <= 0) return 0;
        long key = ((long)position << 8) | (uint)depth;
        if (memo.TryGetValue(key, out int cached)) return cached;

        int best = NoChain;
        if (position + 4 <= code.Length)
        {
            uint op = BinaryPrimitives.ReadUInt32LittleEndian(code[position..]);
            if (op <= MaxOpcode)
            {
                if (op == 0x016)
                {
                    int noArg = 1 + BestChainScore(code, position + 4, depth - 1, memo);
                    int withArg = position + 8 <= code.Length
                        ? 1 + BestChainScore(code, position + 8, depth - 1, memo)
                        : NoChain;
                    best = Math.Max(noArg, withArg);
                }
                else
                {
                    int next = position + 4 + OperandSize(op);
                    if (next <= code.Length)
                        best = 1 + BestChainScore(code, next, depth - 1, memo);
                }
            }
        }

        memo[key] = best;
        return best;
    }

    private static string FormatInstruction(
        uint op,
        ReadOnlySpan<byte> code,
        int operandOffset,
        int operandSize,
        HashSet<int> labels)
    {
        string name = Names[op];
        if (!ExplicitOps.TryGetValue(op, out OpSpec spec))
            return name;
        if (op == 0x016 && operandSize == 0)
            return "f_016()";

        switch (spec.Kind)
        {
            case OperandKind.None:
                return spec.Format;
            case OperandKind.I32:
                return string.Format(spec.Format, BinaryPrimitives.ReadInt32LittleEndian(code[operandOffset..]));
            case OperandKind.U32:
                return string.Format(spec.Format, BinaryPrimitives.ReadUInt32LittleEndian(code[operandOffset..]));
            case OperandKind.Offset:
            {
                int target = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(code[operandOffset..]), (uint)int.MaxValue);
                labels.Add(target);
                return string.Format(spec.Format, $"L{target:X5}");
            }
            case OperandKind.U32I32I32:
                return string.Format(
                    spec.Format,
                    BinaryPrimitives.ReadUInt32LittleEndian(code[operandOffset..]),
                    BinaryPrimitives.ReadInt32LittleEndian(code[(operandOffset + 4)..]),
                    BinaryPrimitives.ReadInt32LittleEndian(code[(operandOffset + 8)..]));
            case OperandKind.String:
            {
                int offset = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(code[operandOffset..]), (uint)code.Length);
                return string.Format(spec.Format, Escape(ReadCString(code, offset)));
            }
            case OperandKind.Line:
            {
                int offset = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(code[operandOffset..]), (uint)code.Length);
                int line = BinaryPrimitives.ReadInt32LittleEndian(code[(operandOffset + 4)..]);
                return string.Format(spec.Format, Escape(ReadCString(code, offset)), line);
            }
            default:
                return name;
        }
    }

    private static string ReadCString(ReadOnlySpan<byte> code, int offset)
    {
        if (offset < 0 || offset >= code.Length) return "<bad>";
        int limit = code.Length;
        int length = 0;
        while (offset + length < limit && code[offset + length] != 0) length++;
        if (length > 8192) length = 8192;
        return DecodeText(code.Slice(offset, length));
    }

    private static void AppendStrings(StringBuilder builder, byte[] code)
    {
        int count = 0;
        int pos = 0;
        while (pos < code.Length && count < 2000)
        {
            while (pos < code.Length && (code[pos] < 0x20 || code[pos] > 0x7E)) pos++;
            int start = pos;
            while (pos < code.Length && code[pos] >= 0x20 && code[pos] <= 0x7E) pos++;
            int length = pos - start;
            if (length >= 4)
            {
                builder.Append("; ").Append(Encoding.ASCII.GetString(code, start, length)).AppendLine();
                count++;
            }
        }
    }

    private static Dictionary<uint, string> BuildNames()
    {
        var names = new Dictionary<uint, string>((int)MaxOpcode + 1);
        for (uint op = 0; op <= MaxOpcode; op++)
        {
            if (ExplicitOps.TryGetValue(op, out OpSpec spec))
                names[op] = NameOf(spec.Format);
            else
                names[op] = DefaultName(op) + "()";
        }
        names[0x140] = "f_PrintMessage()"; // Bgi_asdis bss_mapping.json
        return names;
    }

    private static string NameOf(string format)
    {
        int paren = format.IndexOf('(');
        return paren < 0 ? format : format[..paren];
    }

    private static string DefaultName(uint op) => op switch
    {
        < 0x100 => $"f_{op:x3}",
        < 0x140 => $"sys_::f_{op:x3}",
        < 0x160 => $"msg_::f_{op:x3}",
        < 0x180 => $"slct::f_{op:x3}",
        < 0x200 => $"snd_::f_{op:x3}",
        _ => $"grp_::f_{op:x3}"
    };

    internal static string DecodeText(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return string.Empty;
        foreach (Encoding encoding in StringEncodings)
        {
            try
            {
                return encoding.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
            }
        }
        return Encoding.UTF8.GetString(bytes);
    }

    private static readonly Encoding[] StringEncodings = BuildEncodings();

    private static Encoding[] BuildEncodings()
    {
        var provider = CodePagesEncodingProvider.Instance;
        var list = new List<Encoding> { Binary.Sjis };
        foreach (int codePage in new[] { 936, 54936 })
        {
            try
            {
                Encoding? encoding = provider.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
                if (encoding is not null) list.Add(encoding);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
            }
        }
        list.Add(Binary.Utf8);
        return [.. list];
    }

    internal static string Escape(string text)
    {
        var builder = new StringBuilder(text.Length + 8);
        foreach (char ch in text)
        {
            switch (ch)
            {
                case '\\': builder.Append("\\\\"); break;
                case '"': builder.Append("\\\""); break;
                case '\a': builder.Append("\\a"); break;
                case '\b': builder.Append("\\b"); break;
                case '\t': builder.Append("\\t"); break;
                case '\n': builder.Append("\\n"); break;
                case '\v': builder.Append("\\v"); break;
                case '\f': builder.Append("\\f"); break;
                case '\r': builder.Append("\\r"); break;
                default: builder.Append(ch); break;
            }
        }
        return builder.ToString();
    }
}
