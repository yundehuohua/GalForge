using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>
/// Decodes Escu:de scenario bytecode ("@code:__") and message tables ("@mess:__").
/// Scenario code can resolve dialogue strings from its companion ".001" message table
/// through the archive/directory companion resolver.
/// </summary>
public sealed class EscudeTextDecoder()
    : ClassicFormat("text.escude", "Escu:de scenario script", "Escu:de", ".bin", ".001"), ITextDecoder
{
    private const int CodeHeaderSize = 24;
    private const int MessageHeaderSize = 16;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < MessageHeaderSize || limits.MaxProbeBytes < 8) return false;
        Span<byte> head = stackalloc byte[8];
        s.ReadExactlyAt(0, head);
        return head.SequenceEqual("@code:__"u8) || head.SequenceEqual("@mess:__"u8);
    }

    public async ValueTask<Result<DecodedText>> DecodeAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Not an Escu:de scenario script.");
            long maxBytes = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
            if (source.Length > maxBytes)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Escu:de script exceeds the decode budget.");

            byte[] raw = source.ReadBytesAt(0, (int)source.Length);
            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["escude.encodedLength"] = raw.Length.ToString(CultureInfo.InvariantCulture)
            };

            if (raw.AsSpan().StartsWith("@code:__"u8))
            {
                string? companionName = null;
                IReadOnlyList<string>? messages = null;
                if (context.CompanionResolver is not null)
                    (companionName, messages) = await TryReadMessageCompanionAsync(virtualName, context).ConfigureAwait(false);

                var (text, instructionCount, messageCount) = DisassembleCode(raw, messages, context.Limits);
                metadata["escude.kind"] = "scenario";
                metadata["escude.instructions"] = instructionCount.ToString(CultureInfo.InvariantCulture);
                metadata["escude.messages"] = messageCount.ToString(CultureInfo.InvariantCulture);
                metadata["escude.companionResolved"] = companionName ?? string.Empty;
                string detail = companionName is null
                    ? $"场景脚本 {instructionCount} 条指令 / {messageCount} 个消息引用"
                    : $"场景脚本 {instructionCount} 条指令 / {messageCount} 个消息引用（已解析 {companionName}）";
                metadata["escude.detail"] = detail;
                return Result<DecodedText>.Ok(new DecodedText(
                    text, FormatId, "Escu:de 场景脚本", ".txt", null, metadata));
            }

            string[] messageTexts = ReadMessages(raw, context.Limits);
            var builder = new StringBuilder();
            builder.Append("# Escu:de message table — ")
                .Append(messageTexts.Length.ToString(CultureInfo.InvariantCulture))
                .AppendLine(" messages")
                .AppendLine(ScriptEncoding.EscapeHeader);
            for (int i = 0; i < messageTexts.Length; i++)
            {
                builder.Append(i.ToString("D4", CultureInfo.InvariantCulture)).Append('\t')
                    .Append(ScriptEncoding.Escape(messageTexts[i]))
                    .AppendLine();
            }

            metadata["escude.kind"] = "messages";
            metadata["escude.messages"] = messageTexts.Length.ToString(CultureInfo.InvariantCulture);
            return Result<DecodedText>.Ok(new DecodedText(
                builder.ToString(), FormatId, "Escu:de 消息表", ".txt", null, metadata));
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return Failure<DecodedText>(e, virtualName);
        }
    }

    private static async ValueTask<(string? Name, IReadOnlyList<string>? Messages)> TryReadMessageCompanionAsync(
        string virtualName, OperationContext context)
    {
        if (context.CompanionResolver is not { } resolver) return (null, null);
        string? companion = CompanionPath(virtualName);
        if (companion is null) return (null, null);

        try
        {
            var opened = await resolver.TryOpenCompanionAsync(companion, context).ConfigureAwait(false);
            if (!opened.IsSuccess) return (null, null);
            using var source = opened.Value;
            long maxBytes = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
            if (source.Length > maxBytes) return (null, null);
            byte[] data = source.ReadBytesAt(0, (int)source.Length);
            if (data.Length < MessageHeaderSize || !data.AsSpan().StartsWith("@mess:__"u8)) return (null, null);
            return (companion, ReadMessages(data, context.Limits));
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return (null, null);
        }
    }

    private static string? CompanionPath(string virtualName)
    {
        string normalized = virtualName.Replace('\\', '/');
        int slash = normalized.LastIndexOf('/');
        string directory = slash >= 0 ? normalized[..(slash + 1)] : string.Empty;
        string file = slash >= 0 ? normalized[(slash + 1)..] : normalized;
        string stem = Path.GetFileNameWithoutExtension(file);
        return stem.Length == 0 ? null : directory + stem + ".001";
    }

    private static (string Text, int InstructionCount, int DeclaredMessages) DisassembleCode(
        byte[] raw, IReadOnlyList<string>? messages, ResourceLimits limits)
    {
        Require(raw.Length >= CodeHeaderSize && raw.AsSpan().StartsWith("@code:__"u8),
            "Invalid Escu:de scenario header.");
        int codeSize = Size(U32(raw, 8), limits.MaxMemoryCacheBytes);
        int stringCount = Size(U32(raw, 12), limits.MaxEntryCount);
        int textSize = Size(U32(raw, 16), limits.MaxMemoryCacheBytes);
        int declaredMessages = Size(U32(raw, 20), limits.MaxEntryCount);
        long offsetsStart = CodeHeaderSize + (long)codeSize;
        long textStart = offsetsStart + (long)stringCount * 4;
        long end = textStart + textSize;
        Require(end <= raw.Length, "Truncated Escu:de scenario script.");

        string[] constants = new string[stringCount];
        byte[] pool = raw[(int)textStart..(int)end];
        for (int i = 0; i < stringCount; i++)
        {
            uint offset = U32(raw, (int)offsetsStart + i * 4);
            Require(offset < pool.Length, "Escu:de string offset outside pool.");
            int start = (int)offset;
            int nul = Array.IndexOf(pool, (byte)0, start);
            Require(nul >= 0, "Unterminated Escu:de string constant.");
            constants[i] = NameLenient(pool.AsSpan(start, nul - start));
        }

        var builder = new StringBuilder();
        builder.Append("# Escu:de scenario script — ")
            .Append(codeSize.ToString(CultureInfo.InvariantCulture)).Append(" code bytes, ")
            .Append(declaredMessages.ToString(CultureInfo.InvariantCulture)).AppendLine(" message references");
        if (messages is not null)
            builder.Append("# resolved message table: ")
                .Append(messages.Count.ToString(CultureInfo.InvariantCulture)).AppendLine(" messages");

        var boundaries = new HashSet<int>();
        var targets = new List<(int InstructionOffset, int Target)>();
        int pos = 0;
        int instructionCount = 0;
        while (pos < codeSize)
        {
            int at = pos;
            boundaries.Add(at);
            byte op = raw[CodeHeaderSize + pos++];
            OpcodeInfo info = Opcode(op) ??
                throw new InvalidDataException($"Unknown Escu:de scenario opcode 0x{op:X2} at 0x{at:X}.");
            uint[] operands = new uint[info.Operands];
            for (int i = 0; i < operands.Length; i++)
            {
                Require(pos + 4 <= codeSize, "Truncated Escu:de scenario operand.");
                operands[i] = U32(raw, CodeHeaderSize + pos);
                pos += 4;
            }

            builder.Append(at.ToString("X4", CultureInfo.InvariantCulture)).Append("  ").Append(info.Mnemonic);
            string? comment = null;
            switch (op)
            {
                case 4:
                    builder.Append(' ').Append(unchecked((int)operands[0]).ToString(CultureInfo.InvariantCulture));
                    break;
                case 5:
                    builder.Append(' ').Append(
                        BitConverter.UInt32BitsToSingle(operands[0]).ToString("R", CultureInfo.InvariantCulture));
                    break;
                case 7:
                    builder.Append(' ').Append(operands[0].ToString(CultureInfo.InvariantCulture));
                    if (operands[0] < constants.Length)
                        comment = Quote(constants[(int)operands[0]]);
                    break;
                case 8:
                case 41:
                    builder.Append(' ').Append(operands[0].ToString(CultureInfo.InvariantCulture));
                    comment = MessageText(messages, operands[0]);
                    break;
                case 10:
                case 12:
                case 40:
                case 45:
                    builder.Append(' ').Append(unchecked((int)operands[0]).ToString(CultureInfo.InvariantCulture));
                    break;
                case 15:
                case 16:
                case 17:
                    Require(operands[0] <= int.MaxValue, "Escu:de jump target out of range.");
                    builder.Append(" L").Append(operands[0].ToString("X4", CultureInfo.InvariantCulture));
                    targets.Add((at, (int)operands[0]));
                    break;
                case 43:
                    builder.Append(' ').Append(operands[0].ToString(CultureInfo.InvariantCulture))
                        .Append(", L").Append(operands[1].ToString("X4", CultureInfo.InvariantCulture));
                    Require(operands[1] <= int.MaxValue, "Escu:de jump target out of range.");
                    targets.Add((at, (int)operands[1]));
                    comment = MessageText(messages, operands[0]);
                    break;
                default:
                    if (operands.Length > 0)
                        builder.Append(' ').Append(operands[0].ToString(CultureInfo.InvariantCulture));
                    break;
            }

            if (comment is not null) builder.Append(" ; ").Append(comment);
            builder.AppendLine();
            instructionCount++;
        }

        foreach (var (at, target) in targets)
            Require(boundaries.Contains(target),
                $"Escu:de jump at 0x{at:X} targets non-instruction offset 0x{target:X}.");
        return (builder.ToString(), instructionCount, declaredMessages);
    }

    private static string[] ReadMessages(byte[] raw, ResourceLimits limits)
    {
        Require(raw.Length >= MessageHeaderSize && raw.AsSpan().StartsWith("@mess:__"u8),
            "Invalid Escu:de message table header.");
        int count = Size(U32(raw, 8), limits.MaxEntryCount);
        int size = Size(U32(raw, 12), limits.MaxMemoryCacheBytes);
        long offsetsEnd = MessageHeaderSize + (long)count * 4;
        long poolEnd = offsetsEnd + size;
        Require(poolEnd <= raw.Length, "Truncated Escu:de message table.");

        byte[] pool = raw[(int)offsetsEnd..(int)poolEnd];
        for (int i = 0; i < pool.Length; i++) pool[i] ^= 0x55;
        string[] messages = new string[count];
        for (int i = 0; i < count; i++)
        {
            uint offset = U32(raw, MessageHeaderSize + i * 4);
            Require(offset < pool.Length, "Escu:de message offset outside pool.");
            int start = (int)offset;
            int nul = Array.IndexOf(pool, (byte)0, start);
            Require(nul >= 0, "Unterminated Escu:de message string.");
            messages[i] = NameLenient(pool.AsSpan(start, nul - start));
        }
        return messages;
    }

    private static string? MessageText(IReadOnlyList<string>? messages, uint index) =>
        messages is not null && index < messages.Count ? Quote(messages[(int)index]) : null;

    private static string Quote(string value) =>
        "\"" + value.Replace("\r", string.Empty).Replace("\n", "\\n") + "\"";

    private readonly record struct OpcodeInfo(string Mnemonic, int Operands);

    private static OpcodeInfo? Opcode(byte code) => code switch
    {
        1 => new("INST_POP", 0),
        2 => new("INST_POP_N", 1),
        3 => new("INST_POP_RET", 0),
        4 => new("INST_PUSH_INT", 1),
        5 => new("INST_PUSH_FLOAT", 1),
        6 => new("INST_PUSH_RET", 0),
        7 => new("INST_PUSH_TEXT", 1),
        8 => new("INST_PUSH_MESS", 1),
        9 => new("INST_PUSH_GVAR", 1),
        10 => new("INST_PUSH_LVAR", 1),
        11 => new("INST_STORE_GVAR", 1),
        12 => new("INST_STORE_LVAR", 1),
        13 => new("INST_ENTER", 1),
        14 => new("INST_LEAVE", 0),
        15 => new("INST_JMP", 1),
        16 => new("INST_JMPZ", 1),
        17 => new("INST_CALL", 1),
        18 => new("INST_RET", 0),
        19 => new("INST_LOG_OR", 0),
        20 => new("INST_LOG_AND", 0),
        21 => new("INST_LOG_NOT", 0),
        22 => new("INST_OR", 0),
        23 => new("INST_XOR", 0),
        24 => new("INST_AND", 0),
        25 => new("INST_NOT", 0),
        26 => new("INST_CMP_EQ", 0),
        27 => new("INST_CMP_NE", 0),
        28 => new("INST_CMP_LT", 0),
        29 => new("INST_CMP_LE", 0),
        30 => new("INST_CMP_GT", 0),
        31 => new("INST_CMP_GE", 0),
        32 => new("INST_SHL", 0),
        33 => new("INST_SHR", 0),
        34 => new("INST_ADD", 0),
        35 => new("INST_SUB", 0),
        36 => new("INST_MUL", 0),
        37 => new("INST_DIV", 0),
        38 => new("INST_MOD", 0),
        39 => new("INST_NEG", 0),
        40 => new("INST_NAME", 1),
        41 => new("INST_TEXT", 1),
        42 => new("INST_PAGE", 0),
        43 => new("INST_OPTION", 2),
        44 => new("INST_PROC", 1),
        45 => new("INST_LINE", 1),
        _ => null
    };
}
