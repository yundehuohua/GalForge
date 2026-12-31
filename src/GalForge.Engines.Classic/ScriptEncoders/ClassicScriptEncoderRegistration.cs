using System.Globalization;

namespace GalForge.Engines.Classic;

public static class ClassicScriptEncoderRegistration
{
    public static void Register(Action<ITextEncoder> add)
    {
        add(new SiglusSceneTextEncoder());
        add(new CatSceneTextEncoder());
        add(new EscudeMessageTextEncoder());
        add(new BgiTextEncoder());
        add(new NexasTextEncoder());
    }
}

internal static class ScriptEncoding
{
    internal static long Budget(OperationContext context) =>
        Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);

    internal static ValueTask<Result<byte[]>> Run(ITextEncoder encoder, string text,
        ReadOnlyMemory<byte>? template, ScriptEncodeOptions options, OperationContext context,
        Func<string, Encoding, byte[]> encode)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            long limit = Budget(context);
            Size(text.Length, limit);
            Size(template?.Length ?? 0, limit);
            Require(!text.Contains('\0'), "Script text contains a NUL character.");
            if (encoder.RequiresOriginalTemplate && template is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, "An original script template is required.");
            string variant = options.Variant?.Trim().ToLowerInvariant() ?? "auto";
            string name = options.EncodingName?.Trim().ToLowerInvariant() ?? encoder.SupportedEncodings[0];
            if (!encoder.SupportedVariants.Contains(variant) || !encoder.SupportedEncodings.Contains(name) ||
                (options.Compress && !encoder.SupportsCompression))
                throw new FormatFailure(DiagnosticCode.UnsupportedVariant,
                    $"Unsupported variant, encoding or compression for {encoder.DisplayName} ({variant}, {name}).");

            var encoding = name switch
            {
                "utf-16le" => Wide,
                "gbk" => Gbk,
                "utf-8" => Utf8,
                _ => Sjis
            };
            byte[] bytes = encode(variant, encoding);
            Size(bytes.Length, limit);
            context.CancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Result<byte[]>.Ok(bytes));
        }
        catch (UnauthorizedAccessException ex)
        {
            return ValueTask.FromResult(Result<byte[]>.Fail(DiagnosticCode.IoError, ex.Message));
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<byte[]>(ex, encoder.FormatId));
        }
    }

    internal const string EscapeHeader = "# escape: v2";

    internal static string Escape(string value) =>
        value.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");

    internal static string LegacyEscape(string value, bool escapeTabs = true)
    {
        string line = value.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\\n");
        return escapeTabs ? line.Replace("\t", "\\t") : line;
    }

    internal static bool HasAmbiguousEscape(string value)
    {
        for (int i = 0; i + 1 < value.Length; i++)
            if (value[i] == '\\' && value[i + 1] is 'n' or 'r' or 't' or '\\') return true;
        return false;
    }

    internal static string ParseEdit(string value, bool escaped)
    {
        if (escaped) return Unescape(value);
        Require(!HasAmbiguousEscape(value),
            "Ambiguous backslash in legacy text. Re-export the original with '# escape: v2' before editing.");
        return value;
    }

    internal static List<string> Rows(string text, OperationContext context) => Rows(text, context, out _);

    internal static List<string> Rows(string text, OperationContext context, out bool escaped)
    {
        escaped = false;
        var rows = new List<string>();
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (rows.Count == 0 && line == EscapeHeader) escaped = true;
            if (line.StartsWith('#') || string.IsNullOrWhiteSpace(line)) continue;
            Size(rows.Count + 1, context.Limits.MaxEntryCount);
            rows.Add(line);
        }
        return rows;
    }

    internal static string[] Fields(string line, int index, int columns, bool optionalLast = false)
    {
        string[] fields = line.Split('\t', columns);
        Require((fields.Length == columns || optionalLast && fields.Length == columns - 1) &&
            int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out int number) &&
            number == index, $"Expected entry {index:D4} with tab-separated fields.");
        return fields;
    }

    internal static (int Offset, string Kind, string Text) OffsetRow(string row)
    {
        string[] fields = row.Split('\t', 3);
        Require(fields.Length == 3, "Expected offset, entry type and text separated by tabs.");
        return (int.Parse(fields[0], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture), fields[1], fields[2]);
    }

    internal static string Unescape(string text, bool bgi = false)
    {
        if (!text.Contains('\\')) return text;
        var result = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '\\' || i + 1 == text.Length)
            {
                result.Append(text[i]);
                continue;
            }
            char? value = text[i + 1] switch
            {
                'n' => '\n', 'r' => '\r', 't' => '\t', '\\' => '\\',
                '"' when bgi => '"', 'a' when bgi => '\a', 'b' when bgi => '\b',
                'v' when bgi => '\v', 'f' when bgi => '\f', _ => null
            };
            result.Append(value ?? '\\');
            if (value.HasValue) i++;
        }
        return result.ToString();
    }

    internal static void Put(Span<byte> data, int offset, int value) =>
        BinaryPrimitives.WriteInt32LittleEndian(data[offset..], value);
}
