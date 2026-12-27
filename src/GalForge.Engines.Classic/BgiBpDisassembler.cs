using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>
/// Disassembler for BGI/Ethornell "._bp" system scripts: a 16-byte header
/// (first dword 0x10, second dword code length) followed by single-byte opcodes,
/// SLEB128 immediates, relative string references and a NUL-terminated string table.
/// Opcode names, operand layouts and variable-instruction decoding follow the
/// MIT-licensed Bgi_asdis project (src/bp/bpdis.py and bpop.py).
/// </summary>
public static class BgiBpDisassembler
{
    private const int HeaderSize = 16;
    private const int InstructionLimit = 1_000_000;

    private readonly record struct FixedOp(string Args, string Format);

    private static readonly Dictionary<byte, string> NoArgOps = new()
    {
        [0x10] = "load_base",
        [0x11] = "store_base",
        [0x14] = "jmp",
        [0x16] = "call",
        [0x17] = "ret",
        [0x20] = "add",
        [0x21] = "sub",
        [0x22] = "mul",
        [0x23] = "div",
        [0x24] = "mod",
        [0x25] = "and",
        [0x26] = "or",
        [0x27] = "xor",
        [0x28] = "not",
        [0x29] = "shl",
        [0x2A] = "shr",
        [0x2B] = "sar",
        [0x30] = "eq",
        [0x31] = "neq",
        [0x32] = "leq",
        [0x33] = "geq",
        [0x34] = "lt",
        [0x35] = "gt",
        [0x38] = "bool_and",
        [0x39] = "bool_or",
        [0x3A] = "bool_zero",
        [0x40] = "ternary",
        [0x42] = "muldiv",
        [0x43] = "arctan",
        [0x44] = "veclen",
        [0x45] = "rotate3d",
        [0x46] = "lerp",
        [0x47] = "lerpfix",
        [0x48] = "sin",
        [0x49] = "cos",
        [0x50] = "add64",
        [0x51] = "sub64",
        [0x52] = "mul64",
        [0x53] = "div64",
        [0x54] = "mod64",
        [0x55] = "pow",
        [0x56] = "mul64high",
        [0x57] = "divfix",
        [0x58] = "addpd",
        [0x59] = "subpd",
        [0x5A] = "mulp",
        [0x5B] = "divvec4fix",
        [0x5D] = "normalizevec",
        [0x5E] = "scalevec4fix",
        [0x5F] = "divvec4scalar",
        [0x60] = "memcpy",
        [0x61] = "memclr",
        [0x62] = "memset",
        [0x63] = "memcmp",
        [0x64] = "memcpymulti",
        [0x65] = "memcmpmulti",
        [0x66] = "strstr",
        [0x67] = "strreplace",
        [0x68] = "strlen",
        [0x69] = "streq",
        [0x6A] = "strcpy",
        [0x6B] = "concat",
        [0x6C] = "getchar",
        [0x6D] = "tolower",
        [0x6E] = "quote",
        [0x6F] = "sprintf",
        [0x70] = "malloc",
        [0x71] = "free",
        [0x73] = "regsetinstalledfolder",
        [0x74] = "enablewritelog",
        [0x75] = "stralloc",
        [0x77] = "getgamestate",
        [0x78] = "confirm",
        [0x79] = "message",
        [0x7A] = "assert",
        [0x7B] = "dumpmem",
        [0x7C] = "listselectdlg",
        [0x7D] = "drawhexdump",
        [0x7E] = "setclipboardtext"
    };

    private static readonly Dictionary<byte, FixedOp> FixedOps = new()
    {
        [0x00] = new("b", "push_byte(0x{0:x2})"),
        [0x01] = new("h", "push_word(0x{0:x4})"),
        [0x02] = new("i", "push_dword(0x{0:x8})"),
        [0x04] = new("h", "push_base_offset(0x{0:x4})"),
        [0x05] = new("h", "push_string(\"{0}\")"),
        [0x06] = new("h", "push_offset(L{0:X5})"),
        [0x08] = new("b", "load(0x{0:x2})"),
        [0x09] = new("b", "move(0x{0:x2})"),
        [0x0A] = new("b", "move_arg(0x{0:x2})"),
        [0x0B] = new("b", "read_data(0x{0:x2})"),
        [0x0C] = new("BB", "copystack(0x{0:x2}, 0x{1:x2})"),
        [0x0F] = new("H", "store_base_typed(0x{0:x4})"),
        [0x13] = new("h", "add_base_word({0})"),
        [0x18] = new("I", "load_typed_ptr(0x{0:x8})"),
        [0x19] = new("H", "load_base_typed(0x{0:x4})"),
        [0x1C] = new("Hb", "shift_base_typed(0x{0:x4}, {1})"),
        [0x1D] = new("H", "mul_base_typed(0x{0:x4})"),
        [0x1E] = new("H", "div_base_typed(0x{0:x4})"),
        [0x3C] = new("b", "shift_imm({0})"),
        [0x3E] = new("B", "cmp_store(0x{0:x2})"),
        [0xD4] = new("H", "load_code_ref32(0x{0:x4})"),
        [0xE8] = new("H", "select_store(0x{0:x4})"),
        [0xE9] = new("HH", "store_indirect(0x{0:x4}, 0x{1:x4})"),
        [0xEE] = new("h", "call_base_rel({0})"),
        [0xEF] = new("I", "call_ptr(0x{0:x8})"),
        [0xF4] = new("HIHh", "store_affine_imm(0x{0:x4}, 0x{1:x8}, 0x{2:x4}, {3})"),
        [0xF5] = new("HHhHh", "store_affine_rel(0x{0:x4}, 0x{1:x4}, {2}, 0x{3:x4}, {4})"),
        [0xF7] = new("HHh", "load_affine_rel(0x{0:x4}, 0x{1:x4}, {2})"),
        [0xF8] = new("IHh", "load_affine_imm(0x{0:x8}, 0x{1:x4}, {2})"),
        [0xF9] = new("HhHh", "load_affine_stack(0x{0:x4}, {1}, 0x{2:x4}, {3})"),
        [0xFA] = new("IHh", "load_ptr_indexed(0x{0:x8}, 0x{1:x4}, {2})"),
        [0xFB] = new("HHh", "load_indirect_indexed(0x{0:x4}, 0x{1:x4}, {2})")
    };

    private static readonly Dictionary<byte, string> SubopGroups = new()
    {
        [0x7F] = "sys0",
        [0x80] = "sys1",
        [0x81] = "sys2",
        [0x90] = "grp1",
        [0x91] = "grp2",
        [0x92] = "grp3",
        [0xA0] = "snd1",
        [0xB0] = "usr1",
        [0xC0] = "usr2",
        [0xD0] = "usr3",
        [0xE0] = "usr4",
        [0xFF] = "userscript"
    };

    private static readonly HashSet<byte> VariableOps =
    [
        0x03, 0x0D, 0x0E, 0x12, 0x15, 0x1A, 0x1B, 0x1F, 0x2C, 0x2D, 0x2E, 0x2F,
        0x36, 0x37, 0x3B, 0x3F, 0xD5, 0xD6, 0xD7, 0xD8, 0xDA, 0xDB, 0xDC, 0xDD,
        0xDE, 0xDF, 0xEA, 0xEC, 0xED, 0xE2, 0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xF0,
        0xF1, 0xF2
    ];

    public static bool LooksLikeBp(ReadOnlySpan<byte> data) =>
        data.Length >= HeaderSize + 16 &&
        BinaryPrimitives.ReadUInt32LittleEndian(data) == HeaderSize &&
        BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) >= 16 &&
        BinaryPrimitives.ReadUInt64LittleEndian(data[8..]) == 0;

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
        if (!LooksLikeBp(data))
            throw new InvalidDataException("Not a BGI/Ethornell BP script.");
        ReadOnlySpan<byte> code = data[HeaderSize..];
        codeSize = FindCodeEnd(code);
        if (codeSize < 1)
            throw new InvalidDataException("No BP code region found.");

        var instructions = new List<(int Offset, string Text)>();
        var labels = new HashSet<int>();
        int pos = 0;
        while (pos < codeSize)
        {
            if (instructions.Count >= InstructionLimit)
                throw new InvalidDataException("BP instruction limit exceeded.");
            int addr = pos;
            byte op = code[pos++];
            string text;
            if (SubopGroups.TryGetValue(op, out string? group))
            {
                Require(pos < code.Length, "Truncated BP sub-op.");
                byte sub = code[pos++];
                text = $"{group}(0x{sub:x2})";
            }
            else if (VariableOps.Contains(op))
            {
                text = DecodeVariable(op, code, addr, ref pos, labels);
            }
            else if (NoArgOps.TryGetValue(op, out string? name))
            {
                text = name + "()";
            }
            else if (FixedOps.TryGetValue(op, out FixedOp fixedOp))
            {
                text = DecodeFixed(op, fixedOp, code, addr, ref pos, labels);
            }
            else
            {
                throw new InvalidDataException($"Unknown BP opcode 0x{op:x2} at 0x{addr:X5}.");
            }
            Require(pos <= codeSize, $"BP instruction at 0x{addr:X5} crosses the code boundary.");
            instructions.Add((addr, text));
        }

        var instructionAddresses = new HashSet<int>(instructions.Select(i => i.Offset));
        int codeLength = code.Length;
        int[] extraLabels = labels
            .Where(l => l is >= 0 && l < codeLength && !instructionAddresses.Contains(l))
            .OrderBy(l => l)
            .ToArray();

        var builder = new StringBuilder();
        builder.AppendLine("; BGI/Ethornell BP script disassembly (GalForge)");
        int extraIndex = 0;
        foreach (var (addr, text) in instructions)
        {
            while (extraIndex < extraLabels.Length && extraLabels[extraIndex] < addr)
            {
                builder.Append('\n').Append('L').Append(extraLabels[extraIndex].ToString("X5")).AppendLine(":");
                extraIndex++;
            }
            if (labels.Contains(addr))
                builder.Append('\n').Append('L').Append(addr.ToString("X5")).AppendLine(":");
            builder.Append('\t').Append(text).AppendLine(";");
        }
        while (extraIndex < extraLabels.Length)
        {
            builder.Append('\n').Append('L').Append(extraLabels[extraIndex].ToString("X5")).AppendLine(":");
            extraIndex++;
        }
        return builder.ToString();
    }

    private static int FindCodeEnd(ReadOnlySpan<byte> code)
    {
        int lastCandidate = 0;
        for (int pos = 0; pos < code.Length; pos++)
        {
            if (code[pos] != 0x17) continue;
            int padEnd = ((pos + 1 + 15) / 16) * 16;
            if (padEnd > code.Length) continue;
            bool zeroPadding = true;
            for (int i = pos + 1; i < padEnd; i++)
            {
                if (code[i] != 0) { zeroPadding = false; break; }
            }
            if (zeroPadding) lastCandidate = pos + 1;
        }
        if (lastCandidate > 0) return lastCandidate;
        int last = code.LastIndexOf((byte)0x17);
        return last >= 0 ? last + 1 : 0;
    }

    private static string DecodeFixed(
        byte op,
        FixedOp spec,
        ReadOnlySpan<byte> code,
        int addr,
        ref int pos,
        HashSet<int> labels)
    {
        int operandSize = spec.Args.Length switch
        {
            1 => spec.Args[0] is 'b' or 'B' ? 1 : spec.Args[0] is 'h' or 'H' ? 2 : 4,
            2 => 2,
            _ => 0
        };
        if (op is 0x05 or 0x06) operandSize = 2;

        if (op == 0x05)
        {
            Require(pos + 2 <= code.Length, "Truncated BP push_string.");
            int target = addr + BinaryPrimitives.ReadInt16LittleEndian(code[pos..]);
            pos += 2;
            return $"push_string(\"{BgiScriptDisassembler.Escape(ReadCString(code, target))}\")";
        }
        if (op == 0x06)
        {
            Require(pos + 2 <= code.Length, "Truncated BP push_offset.");
            int target = addr + BinaryPrimitives.ReadInt16LittleEndian(code[pos..]);
            pos += 2;
            labels.Add(target);
            return $"push_offset(L{target:X5})";
        }

        Require(pos + operandSize <= code.Length, $"Truncated BP operands for opcode 0x{op:x2}.");
        var args = new object[spec.Args.Length];
        for (int i = 0; i < spec.Args.Length; i++)
        {
            bool hex = spec.Format.Contains($"{{{i}:x", StringComparison.Ordinal);
            switch (spec.Args[i])
            {
                case 'b':
                    int bv = code[pos++];
                    args[i] = hex ? bv : (sbyte)bv;
                    break;
                case 'B':
                    args[i] = code[pos++];
                    break;
                case 'h':
                    short hv = BinaryPrimitives.ReadInt16LittleEndian(code[pos..]);
                    pos += 2;
                    args[i] = hex ? (ushort)hv : hv;
                    break;
                case 'H':
                    args[i] = BinaryPrimitives.ReadUInt16LittleEndian(code[pos..]);
                    pos += 2;
                    break;
                case 'i':
                    int iv = BinaryPrimitives.ReadInt32LittleEndian(code[pos..]);
                    pos += 4;
                    args[i] = hex ? (uint)iv : iv;
                    break;
                case 'I':
                    args[i] = BinaryPrimitives.ReadUInt32LittleEndian(code[pos..]);
                    pos += 4;
                    break;
                default:
                    throw new InvalidDataException("Invalid BP operand specification.");
            }
        }
        return string.Format(CultureInfo.InvariantCulture, spec.Format, args);
    }

    private static string DecodeVariable(
        byte op,
        ReadOnlySpan<byte> code,
        int addr,
        ref int pos,
        HashSet<int> labels)
    {
        switch (op)
        {
            case 0x03:
            {
                Require(pos < code.Length, "Truncated BP pushx.");
                sbyte mode = (sbyte)code[pos++];
                if (mode >= 0)
                {
                    int count = mode + 1;
                    var values = new long[count];
                    for (int i = 0; i < count; i++) values[i] = ReadSleb128(code, ref pos);
                    return $"pushx(0x{(byte)mode:x}, [{string.Join(", ", values.Select(v => v.ToString(CultureInfo.InvariantCulture)))}])";
                }
                if ((mode & 0x7C) != 0)
                    return $"pushx(0x{(byte)mode:x})";
                int width = mode & 3;
                long value = width switch
                {
                    0 => ReadI8(code, ref pos),
                    1 => ReadI16(code, ref pos),
                    2 => ReadI32(code, ref pos),
                    _ => ReadI64(code, ref pos)
                };
                return $"pushx(0x{(byte)mode:x}, {value.ToString(CultureInfo.InvariantCulture)})";
            }
            case 0x0D:
            {
                (int type, long imm) = ReadTypedSleb128(code, ref pos);
                return $"store_typed_imm(0x{type:x}, {imm.ToString(CultureInfo.InvariantCulture)})";
            }
            case 0x0E:
            {
                ushort rel = ReadU16(code, ref pos);
                (int type, long imm) = ReadTypedSleb128(code, ref pos);
                return $"store_rel_typed_imm(0x{rel:x}, 0x{type:x}, {imm.ToString(CultureInfo.InvariantCulture)})";
            }
            case 0x12:
                return $"add_base_imm({ReadSleb128(code, ref pos).ToString(CultureInfo.InvariantCulture)})";
            case 0x15:
            {
                byte flag = ReadU8(code, ref pos);
                if ((flag & 0x08) != 0)
                {
                    short rel = ReadI16(code, ref pos);
                    int target = addr + 3 + rel;
                    labels.Add(target);
                    return $"jc(0x{flag:x}, L{target:X5})";
                }
                return $"jc(0x{flag:x})";
            }
            case 0x1A:
            {
                ushort type = ReadU16(code, ref pos);
                long imm = ReadSleb128(code, ref pos);
                return $"load_base_typed_add(0x{type:x}, {imm.ToString(CultureInfo.InvariantCulture)})";
            }
            case 0x1B:
            {
                ushort type = ReadU16(code, ref pos);
                long imm = ReadSleb128(code, ref pos);
                return $"ret2(0x{type:x}, {imm.ToString(CultureInfo.InvariantCulture)})";
            }
            case 0x1F:
                return $"load_offset_typed({ReadSleb128(code, ref pos).ToString(CultureInfo.InvariantCulture)})";
            case 0x2C:
                return $"add_imm({ReadSleb128(code, ref pos).ToString(CultureInfo.InvariantCulture)})";
            case 0x2D:
                return $"mul_imm({ReadSleb128(code, ref pos).ToString(CultureInfo.InvariantCulture)})";
            case 0x2E:
                return $"mad_imm({ReadSleb128(code, ref pos).ToString(CultureInfo.InvariantCulture)})";
            case 0x2F:
                return $"div_imm({ReadSleb128(code, ref pos).ToString(CultureInfo.InvariantCulture)})";
            case 0x36:
            {
                byte flag = ReadU8(code, ref pos);
                long imm = ReadSleb128(code, ref pos);
                return $"cmp_imm(0x{flag:x}, {imm.ToString(CultureInfo.InvariantCulture)})";
            }
            case 0x37:
            {
                byte flag = ReadU8(code, ref pos);
                short rel = ReadI16(code, ref pos);
                long imm = ReadSleb128(code, ref pos);
                int target = addr + 3 + rel;
                labels.Add(target);
                return $"cmp_imm_jc(0x{flag:x}, L{target:X5}, {imm.ToString(CultureInfo.InvariantCulture)})";
            }
            case 0x3B:
            {
                byte flag = ReadU8(code, ref pos);
                short rel = ReadI16(code, ref pos);
                int target = addr + 3 + rel;
                labels.Add(target);
                return $"jcmp(0x{flag:x}, L{target:X5})";
            }
            case 0x3F:
            {
                byte flag = ReadU8(code, ref pos);
                long imm = ReadSleb128(code, ref pos);
                return $"cmp_store_imm(0x{flag:x}, {imm.ToString(CultureInfo.InvariantCulture)})";
            }
            case 0xD5:
            {
                ushort rel = ReadU16(code, ref pos);
                long imm = ReadSleb128(code, ref pos);
                return $"load_code_ref_add_imm(0x{rel:x}, {imm.ToString(CultureInfo.InvariantCulture)})";
            }
            case 0xD6:
            {
                ushort rel = ReadU16(code, ref pos);
                (int type, long imm) = ReadTypedSleb128(code, ref pos);
                return $"load_code_ref_indexed_typed(0x{rel:x}, 0x{type:x}, {imm.ToString(CultureInfo.InvariantCulture)})";
            }
            case 0xD7:
            {
                ushort rel0 = ReadU16(code, ref pos);
                ushort rel1 = ReadU16(code, ref pos);
                (int type, long imm) = ReadTypedSleb128(code, ref pos);
                return $"store_code_ref_indexed_typed(0x{rel0:x}, 0x{rel1:x}, 0x{type:x}, {imm.ToString(CultureInfo.InvariantCulture)})";
            }
            case 0xD8:
            {
                ushort rel = ReadU16(code, ref pos);
                long imm = ReadSleb128(code, ref pos);
                return $"load_code_ref_scaled_add(0x{rel:x}, {imm.ToString(CultureInfo.InvariantCulture)})";
            }
            case 0xDA:
            {
                byte flag = ReadU8(code, ref pos);
                ushort rel = ReadU16(code, ref pos);
                long imm = ReadSleb128(code, ref pos);
                return $"cmp_code_ref_imm(0x{flag:x}, 0x{rel:x}, {imm.ToString(CultureInfo.InvariantCulture)})";
            }
            case 0xDB:
            {
                byte flag = ReadU8(code, ref pos);
                ushort rel = ReadU16(code, ref pos);
                (int type, long imm0) = ReadTypedSleb128(code, ref pos);
                long imm1 = ReadSleb128(code, ref pos);
                return $"cmp_code_ref_indexed_imm(0x{flag:x}, 0x{rel:x}, 0x{type:x}, {imm0.ToString(CultureInfo.InvariantCulture)}, {imm1.ToString(CultureInfo.InvariantCulture)})";
            }
            case 0xDC:
            {
                byte flag = ReadU8(code, ref pos);
                short rel = ReadI16(code, ref pos);
                ushort reference = ReadU16(code, ref pos);
                long imm = ReadSleb128(code, ref pos);
                int target = addr + 5 + rel;
                labels.Add(target);
                return $"jc_cmp_code_ref_imm(0x{flag:x}, L{target:X5}, 0x{reference:x}, {imm.ToString(CultureInfo.InvariantCulture)})";
            }
            case 0xDD:
            {
                byte flag = ReadU8(code, ref pos);
                short rel = ReadI16(code, ref pos);
                ushort reference = ReadU16(code, ref pos);
                (int type, long imm0) = ReadTypedSleb128(code, ref pos);
                long imm1 = ReadSleb128(code, ref pos);
                int target = addr + 5 + rel;
                labels.Add(target);
                return $"jc_cmp_code_ref_indexed_imm(0x{flag:x}, L{target:X5}, 0x{reference:x}, 0x{type:x}, {imm0.ToString(CultureInfo.InvariantCulture)}, {imm1.ToString(CultureInfo.InvariantCulture)})";
            }
            case 0xDE:
            {
                short rel = ReadI16(code, ref pos);
                ushort reference = ReadU16(code, ref pos);
                int target = addr + 4 + rel;
                labels.Add(target);
                return $"jc_test_code_ref(L{target:X5}, 0x{reference:x})";
            }
            case 0xDF:
            {
                short rel = ReadI16(code, ref pos);
                ushort reference = ReadU16(code, ref pos);
                (int type, long imm) = ReadTypedSleb128(code, ref pos);
                int target = addr + 4 + rel;
                labels.Add(target);
                return $"jc_test_code_ref_indexed(L{target:X5}, 0x{reference:x}, 0x{type:x}, {imm.ToString(CultureInfo.InvariantCulture)})";
            }
            case 0xEA:
            {
                ushort rel0 = ReadU16(code, ref pos);
                ushort rel1 = ReadU16(code, ref pos);
                long imm = ReadSleb128(code, ref pos);
                return $"store_indirect_imm(0x{rel0:x}, 0x{rel1:x}, {imm.ToString(CultureInfo.InvariantCulture)})";
            }
            case 0xEC:
                return $"memcpy_stack({ReadSleb128(code, ref pos).ToString(CultureInfo.InvariantCulture)})";
            case 0xED:
            {
                ushort rel = ReadU16(code, ref pos);
                long imm = ReadSleb128(code, ref pos);
                return $"memcpy_rel_stack(0x{rel:x}, {imm.ToString(CultureInfo.InvariantCulture)})";
            }
            case 0xE2:
            case 0xE3:
            {
                Require(pos < code.Length, "Truncated BP multi-offset instruction.");
                int count = code[pos++] + 1;
                Require(pos + count * 2 <= code.Length, "Truncated BP multi-offset payload.");
                var offsets = new ushort[count];
                for (int i = 0; i < count; i++) offsets[i] = ReadU16(code, ref pos);
                string name = op == 0xE2 ? "store_multi" : "load_multi";
                return $"{name}([{string.Join(", ", offsets.Select(o => $"0x{o:x}"))}])";
            }
            case 0xE4:
            {
                ushort rel = ReadU16(code, ref pos);
                (int type, long imm) = ReadTypedSleb128(code, ref pos);
                return $"load_rel_add(0x{rel:x}, 0x{type:x}, {imm.ToString(CultureInfo.InvariantCulture)})";
            }
            case 0xE5:
            {
                ushort rel = ReadU16(code, ref pos);
                (int type, long imm) = ReadTypedSleb128(code, ref pos);
                return $"load_indexed(0x{rel:x}, 0x{type:x}, {imm.ToString(CultureInfo.InvariantCulture)})";
            }
            case 0xE6:
            {
                ushort rel = ReadU16(code, ref pos);
                (int type, long imm) = ReadTypedSleb128(code, ref pos);
                return $"store_rel_add(0x{rel:x}, 0x{type:x}, {imm.ToString(CultureInfo.InvariantCulture)})";
            }
            case 0xE7:
            {
                ushort rel = ReadU16(code, ref pos);
                (int type, long imm) = ReadTypedSleb128(code, ref pos);
                return $"store_indexed(0x{rel:x}, 0x{type:x}, {imm.ToString(CultureInfo.InvariantCulture)})";
            }
            case 0xF0:
            {
                uint pointer = ReadU32(code, ref pos);
                ushort rel = ReadU16(code, ref pos);
                long imm = ReadSleb128(code, ref pos);
                return $"store_ptr_add(0x{pointer:x}, 0x{rel:x}, {imm.ToString(CultureInfo.InvariantCulture)})";
            }
            case 0xF1:
            {
                ushort rel0 = ReadU16(code, ref pos);
                ushort rel1 = ReadU16(code, ref pos);
                long imm = ReadSleb128(code, ref pos);
                return $"store_rel_add32(0x{rel0:x}, 0x{rel1:x}, {imm.ToString(CultureInfo.InvariantCulture)})";
            }
            case 0xF2:
            {
                ushort rel0 = ReadU16(code, ref pos);
                ushort rel1 = ReadU16(code, ref pos);
                ushort rel2 = ReadU16(code, ref pos);
                long imm = ReadSleb128(code, ref pos);
                return $"store_indirect_add32(0x{rel0:x}, 0x{rel1:x}, 0x{rel2:x}, {imm.ToString(CultureInfo.InvariantCulture)})";
            }
            default:
                throw new InvalidDataException($"Unsupported variable BP opcode 0x{op:x2}.");
        }
    }

    private static string ReadCString(ReadOnlySpan<byte> code, int offset)
    {
        if (offset < 0 || offset >= code.Length) return "<bad>";
        int length = 0;
        while (offset + length < code.Length && code[offset + length] != 0 && length < 8192) length++;
        return BgiScriptDisassembler.DecodeText(code.Slice(offset, length));
    }

    private static long ReadSleb128(ReadOnlySpan<byte> code, ref int pos)
    {
        long result = 0;
        int shift = 0;
        byte b;
        do
        {
            Require(pos < code.Length, "Truncated BP SLEB128 value.");
            b = code[pos++];
            result |= (long)(b & 0x7F) << shift;
            shift += 7;
            Require(shift <= 63, "BP SLEB128 value is too large.");
        } while ((b & 0x80) != 0);
        if ((b & 0x40) != 0)
            result |= -(1L << shift);
        return result;
    }

    private static (int Type, long Value) ReadTypedSleb128(ReadOnlySpan<byte> code, ref int pos)
    {
        long value = ReadSleb128(code, ref pos);
        return ((int)(value & 3), value >> 2);
    }

    private static byte ReadU8(ReadOnlySpan<byte> code, ref int pos)
    {
        Require(pos < code.Length, "Truncated BP operand.");
        return code[pos++];
    }

    private static ushort ReadU16(ReadOnlySpan<byte> code, ref int pos)
    {
        Require(pos + 2 <= code.Length, "Truncated BP operand.");
        ushort value = BinaryPrimitives.ReadUInt16LittleEndian(code[pos..]);
        pos += 2;
        return value;
    }

    private static uint ReadU32(ReadOnlySpan<byte> code, ref int pos)
    {
        Require(pos + 4 <= code.Length, "Truncated BP operand.");
        uint value = BinaryPrimitives.ReadUInt32LittleEndian(code[pos..]);
        pos += 4;
        return value;
    }

    private static short ReadI16(ReadOnlySpan<byte> code, ref int pos) =>
        (short)ReadU16(code, ref pos);

    private static int ReadI32(ReadOnlySpan<byte> code, ref int pos) =>
        (int)ReadU32(code, ref pos);

    private static long ReadI64(ReadOnlySpan<byte> code, ref int pos)
    {
        Require(pos + 8 <= code.Length, "Truncated BP operand.");
        long value = BinaryPrimitives.ReadInt64LittleEndian(code[pos..]);
        pos += 8;
        return value;
    }

    private static long ReadI8(ReadOnlySpan<byte> code, ref int pos) =>
        (sbyte)ReadU8(code, ref pos);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
