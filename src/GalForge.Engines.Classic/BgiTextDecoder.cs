namespace GalForge.Engines.Classic;

using System.Text.Encodings.Web;

/// <summary>
/// Decodes BGI/Ethornell compiled scripts and script databases:
/// - "DSC FORMAT 1.00" compressed containers wrapping v1 bytecode or data tables
/// - "BurikoCompiledScriptVer1.00" bytecode
/// - headerless v1 bytecode (first dword 0x10 / load_base)
/// - raw "ScenarioDB" / "BitmapNameDB" name tables
/// - BP2 "._bsi" string tables (converted to UTF-8 JSON)
/// </summary>
public sealed class BgiTextDecoder() : ClassicFormat("text.bgi", "BGI/Ethornell script", "BGI / Ethornell"), ITextDecoder
{
    private const string BurikoHeader = "BurikoCompiledScriptVer1.00\0";
    private static readonly byte[] BurikoBytes = Encoding.ASCII.GetBytes(BurikoHeader);
    private static readonly JsonSerializerOptions BsiJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 4 || limits.MaxProbeBytes <= 0) return false;
        Span<byte> head = stackalloc byte[32];
        int read = s.ReadAt(0, head);
        if (read >= 16 && BgiDscCodec.IsDsc(head[..read])) return true;
        if (read >= BurikoBytes.Length && head[..BurikoBytes.Length].SequenceEqual(BurikoBytes)) return true;

        uint first = BinaryPrimitives.ReadUInt32LittleEndian(head);
        if (s.Length >= 32 && BgiBpDisassembler.LooksLikeBp(head))
            return true;
        if (s.Length >= 16 && first == 0x10)
        {
            if (BgiScriptDisassembler.LooksLikeBytecode(s.ReadBytesAt(0, (int)Math.Min(s.Length, 1 << 20))))
                return true;
        }

        if (ScenarioDbRecordCount(s.Length, first) >= 0 && TableHeadLooksValid(s, 64, first, limits))
            return true;
        if (BitmapNameDbRecordCount(s.Length, first) >= 0 && TableHeadLooksValid(s, 32, first, limits))
            return true;
        if (s.Length >= 12 && LooksLikeBsiHead(s.ReadBytesAt(0, (int)Math.Min(s.Length, 4096))))
            return true;
        return false;
    }

    private static bool TableHeadLooksValid(IBinarySource s, int stride, uint count, ResourceLimits limits)
    {
        int sample = (int)Math.Min(count, 16u);
        long needed = 4L + (long)sample * stride;
        if (needed > s.Length || needed > limits.MaxProbeBytes) return false;
        byte[] head = s.ReadBytesAt(0, (int)needed);
        return LooksLikeNameTable(head.AsSpan(4), stride, count, out int valid) &&
            valid > 0 &&
            LooksLikeNameTableHasName(head.AsSpan(4), stride, sample);
    }

    private static bool LooksLikeNameTableHasName(ReadOnlySpan<byte> data, int stride, int sample)
    {
        int offset = stride == 32 ? 4 : 0;
        for (int i = 0; i < sample; i++)
        {
            ReadOnlySpan<byte> nameField = data.Slice(i * stride + offset, stride - offset);
            int nul = nameField.IndexOf((byte)0);
            if (nul > 0) return true;
        }
        return false;
    }

    public async ValueTask<Result<DecodedText>> DecodeAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Not a BGI/Ethornell script.");
            long maxBytes = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
            if (source.Length > maxBytes)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "BGI script exceeds the decode budget.");
            byte[] raw = source.ReadBytesAt(0, (int)source.Length);

            byte[] decoded = raw;
            bool dsc = BgiDscCodec.IsDsc(raw);
            if (dsc)
                decoded = BgiDscCodec.Decode(raw, maxBytes);

            context.CancellationToken.ThrowIfCancellationRequested();
            string text;
            string detail;
            string suggestedExtension = ".txt";
            if (BgiBpDisassembler.LooksLikeBp(decoded) &&
                BgiBpDisassembler.TryDisassemble(decoded, out string bpText, out int bpCodeSize, out _))
            {
                text = bpText;
                detail = $"BP 系统脚本 {decoded.Length} 字节（代码区 {bpCodeSize} 字节）";
            }
            else if (decoded.AsSpan().StartsWith(BurikoBytes) ||
                BgiScriptDisassembler.LooksLikeBytecode(decoded))
            {
                text = BgiScriptDisassembler.Disassemble(decoded, out int codeSize);
                detail = $"v1 字节码 {decoded.Length} 字节（代码区 {codeSize} 字节）";
            }
            else if (TryFormatBitmapNameDb(decoded, out string bitmapText))
            {
                text = bitmapText;
                detail = "BitmapNameDB 名称表";
            }
            else if (TryFormatScenarioDb(decoded, out string scenarioText))
            {
                text = scenarioText;
                detail = "ScenarioDB 剧本表";
            }
            else if (TryDecodeBsi(decoded, out string bsiJson, out int bsiBlocks, out int bsiItems))
            {
                text = bsiJson;
                detail = $"BSI 字符串表 {bsiBlocks} 块 / {bsiItems} 条目";
                suggestedExtension = ".json";
            }
            else
            {
                text = RenderStrings(decoded);
                detail = $"原始数据 {decoded.Length} 字节";
            }

            string format = dsc ? "BGI DSC 脚本" : "BGI/Ethornell 脚本";
            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["bgi.encodedLength"] = raw.Length.ToString(),
                ["bgi.decodedLength"] = decoded.Length.ToString(),
                ["bgi.dsc"] = dsc ? "true" : "false",
                ["bgi.bsi"] = suggestedExtension == ".json" ? "true" : "false",
                ["bgi.detail"] = detail
            };
            return Result<DecodedText>.Ok(new DecodedText(
                text,
                FormatId,
                format,
                suggestedExtension,
                dsc ? decoded : null,
                metadata));
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return Failure<DecodedText>(e, virtualName);
        }
    }

    private static long ScenarioDbRecordCount(long length, uint count) =>
        count is > 0 and < 200_000 && 4 + (long)count * 64 == length ? count : -1;

    private static long BitmapNameDbRecordCount(long length, uint count) =>
        count is > 0 and < 500_000 && 4 + (long)count * 32 == length ? count : -1;

    private static bool TryFormatScenarioDb(ReadOnlySpan<byte> data, out string text)
    {
        text = string.Empty;
        if (data.Length < 68) return false;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (ScenarioDbRecordCount(data.Length, count) < 0) return false;
        if (!LooksLikeNameTable(data[4..], 64, count, out _)) return false;

        var builder = new StringBuilder();
        builder.AppendLine($"# ScenarioDB — {count} entries");
        int index = 0;
        for (int p = 4; p + 64 <= data.Length; p += 64, index++)
        {
            string name = DecodePaddedName(data.Slice(p, 64));
            builder.Append(index.ToString("D4")).Append("\t").AppendLine(name);
        }
        text = builder.ToString();
        return true;
    }

    private static bool TryFormatBitmapNameDb(ReadOnlySpan<byte> data, out string text)
    {
        text = string.Empty;
        if (data.Length < 36) return false;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (BitmapNameDbRecordCount(data.Length, count) < 0) return false;
        if (!LooksLikeNameTable(data[4..], 32, count, out _)) return false;

        var builder = new StringBuilder();
        builder.AppendLine($"# BitmapNameDB — {count} entries");
        builder.AppendLine("# index\tvalue\tvalue(float)\tname");
        int index = 0;
        for (int p = 4; p + 32 <= data.Length; p += 32, index++)
        {
            uint value = BinaryPrimitives.ReadUInt32LittleEndian(data[p..]);
            float asFloat = BitConverter.ToSingle(data.Slice(p, 4));
            string name = DecodePaddedName(data.Slice(p + 4, 28));
            builder.Append(index.ToString("D4")).Append('\t')
                .Append("0x").Append(value.ToString("X8")).Append('\t')
                .Append(asFloat.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture)).Append('\t')
                .AppendLine(name);
        }
        text = builder.ToString();
        return true;
    }

    private static bool LooksLikeNameTable(ReadOnlySpan<byte> data, int stride, uint count, out int valid)
    {
        valid = 0;
        int sample = (int)Math.Min(count, (uint)(data.Length / stride));
        sample = Math.Min(sample, 32);
        if (sample == 0) return false;
        for (int i = 0; i < sample; i++)
        {
            ReadOnlySpan<byte> record = data.Slice(i * stride, stride);
            int offset = stride == 32 ? 4 : 0;
            ReadOnlySpan<byte> nameField = record[offset..];
            int nul = nameField.IndexOf((byte)0);
            if (nul < 0) return false;
            if (nul == 0) { valid++; continue; }
            string name = BgiScriptDisassembler.DecodeText(nameField[..nul]);
            if (name.Any(ch => char.IsControl(ch))) return false;
            valid++;
        }
        return valid == sample;
    }

    private static string DecodePaddedName(ReadOnlySpan<byte> field)
    {
        int nul = field.IndexOf((byte)0);
        ReadOnlySpan<byte> bytes = nul >= 0 ? field[..nul] : field;
        return BgiScriptDisassembler.DecodeText(bytes);
    }

    private static bool LooksLikeBsiHead(ReadOnlySpan<byte> data)
    {
        if (data.Length < 10) return false;
        int pos = 0;
        uint blocks = BinaryPrimitives.ReadUInt32LittleEndian(data);
        pos += 4;
        if (blocks is 0 or > 0x10000) return false;
        if (!TryReadCString(data, ref pos, out string blockName) || !IsBsiLabel(blockName)) return false;
        if (pos + 4 > data.Length) return false;
        uint items = BinaryPrimitives.ReadUInt32LittleEndian(data[pos..]);
        pos += 4;
        if (items > 0x100000) return false;
        if (items == 0) return true;
        if (!TryReadCString(data, ref pos, out string key) || !IsBsiLabel(key)) return false;
        if (pos >= data.Length) return true;
        return TryReadCString(data, ref pos, out _);
    }

    private static bool TryDecodeBsi(
        ReadOnlySpan<byte> data,
        out string json,
        out int blockCount,
        out int itemCount)
    {
        json = string.Empty;
        blockCount = 0;
        itemCount = 0;
        if (data.Length < 12) return false;

        int pos = 0;
        uint blocks = BinaryPrimitives.ReadUInt32LittleEndian(data);
        pos += 4;
        if (blocks is 0 or > 0x10000) return false;

        var builder = new StringBuilder();
        builder.Append('{');
        int totalItems = 0;
        for (uint blockIndex = 0; blockIndex < blocks; blockIndex++)
        {
            if (!TryReadCString(data, ref pos, out string blockName) || blockName.Length == 0)
                return false;
            if (pos + 4 > data.Length) return false;
            uint items = BinaryPrimitives.ReadUInt32LittleEndian(data[pos..]);
            pos += 4;
            if (items > 0x100000) return false;
            totalItems += (int)items;

            builder.Append(blockIndex == 0 ? "\n" : ",\n");
            builder.Append("  ").Append(SerializeJson(blockName)).Append(": {");
            for (uint item = 0; item < items; item++)
            {
                if (!TryReadCString(data, ref pos, out string key) ||
                    !TryReadCString(data, ref pos, out string value))
                    return false;
                builder.Append(item == 0 ? "\n" : ",\n");
                builder.Append("    ").Append(SerializeJson(key))
                    .Append(": ").Append(SerializeJson(value));
            }
            if (items > 0) builder.Append("\n  ");
            builder.Append('}');
        }
        builder.Append("\n}");
        if (pos != data.Length) return false;

        json = builder.ToString();
        blockCount = (int)blocks;
        itemCount = totalItems;
        return true;
    }

    private static bool TryReadCString(ReadOnlySpan<byte> data, ref int position, out string value)
    {
        value = string.Empty;
        if (position < 0 || position >= data.Length) return false;
        int end = data[position..].IndexOf((byte)0);
        if (end < 0) return false;
        ReadOnlySpan<byte> bytes = data.Slice(position, end);
        try
        {
            value = Binary.Utf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
        position += end + 1;
        return true;
    }

    private static string SerializeJson(string value) => JsonSerializer.Serialize(value, BsiJsonOptions);

    private static bool IsBsiLabel(string value) =>
        value.Length is > 0 and <= 4096 && !value.Any(char.IsControl);

    private static string RenderStrings(ReadOnlySpan<byte> data)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"# No recognized BGI structure; text strings from {data.Length} bytes");
        int count = 0;
        int pos = 0;
        while (pos < data.Length && count < 4000)
        {
            int end = data[pos..].IndexOf((byte)0);
            if (end < 0) end = data.Length - pos;
            ReadOnlySpan<byte> segment = data.Slice(pos, end);
            bool printable = segment.Length >= 2;
            for (int i = 0; printable && i < segment.Length; i++)
            {
                if (segment[i] < 0x20 || segment[i] == 0x7F) printable = false;
            }
            if (printable)
            {
                string text = BgiScriptDisassembler.DecodeText(segment);
                if (IsReadableFallbackText(text))
                {
                    builder.AppendLine(text);
                    count++;
                }
            }
            pos += end + 1;
            if (end == 0 && pos >= data.Length) break;
        }
        if (count == 0)
            builder.AppendLine("(no extractable text strings)");
        return builder.ToString();
    }

    private static bool IsReadableFallbackText(string text)
    {
        if (text.Length < 2) return false;
        int lettersOrDigits = 0;
        int meaningful = 0;
        foreach (char ch in text)
        {
            if (ch == '\uFFFD' || char.IsControl(ch)) return false;
            if (ch <= 0x7E)
            {
                if (char.IsLetterOrDigit(ch)) { lettersOrDigits++; meaningful++; }
                else if (ch is ' ' or '.' or ',' or '!' or '?' or '\'' or '"' or '-' or '_' or '/' or ':' or ';' or '(' or ')' or '[' or ']' or '%' or '&' or '+' or '=' or '#' or '@' or '<' or '>' or '~' or '|' or '*' or '\\')
                    meaningful++;
                else return false;
            }
            else if (ch is >= '\u3000' and <= '\u30FF' or >= '\u3400' and <= '\u9FFF' or >= '\uFF00' and <= '\uFFEF')
            {
                meaningful++;
                if (char.IsLetterOrDigit(ch)) lettersOrDigits++;
            }
            else
            {
                return false;
            }
        }
        return lettersOrDigits >= 2 && meaningful * 10 >= text.Length * 7;
    }
}
