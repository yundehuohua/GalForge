using static GalForge.Engines.Classic.ScriptEncoding;

namespace GalForge.Engines.Classic;

public sealed class EscudeMessageTextEncoder : ITextEncoder
{
    public string FormatId => "text.escude.mess";
    public string DisplayName => "Escu:de message table";
    public string EngineFamily => "Escu:de";
    public string DefaultExtension => ".001";
    public IReadOnlyList<string> SupportedExtensions => [".001", ".bin"];
    public bool RequiresOriginalTemplate => false;
    public bool SupportsCompression => false;
    public IReadOnlyList<string> SupportedVariants => ["auto", "mess"];
    public IReadOnlyList<string> SupportedEncodings => ["shift_jis", "gbk", "utf-8"];

    public ValueTask<Result<byte[]>> EncodeAsync(string scriptText, ReadOnlyMemory<byte>? originalTemplate,
        ScriptEncodeOptions options, OperationContext context) =>
        Run(this, scriptText, originalTemplate, options, context,
            (_, encoding) => Encode(scriptText, originalTemplate, encoding, context));

    private static byte[] Encode(string text, ReadOnlyMemory<byte>? template, Encoding encoding, OperationContext context)
    {
        var rows = Rows(text, context);
        int pool = Size(16L + 4L * rows.Count, Budget(context));
        byte[]? originalPool = null;
        if (template is { } original)
        {
            var raw = original.Span;
            Require(raw.Length >= pool && raw.StartsWith("@mess:__"u8) && U32(raw, 8) == rows.Count &&
                U32(raw, 12) <= raw.Length - pool, "Invalid Escu:de message template or entry count mismatch.");
            originalPool = raw.Slice(pool, I32(raw, 12)).ToArray();
            for (int j = 0; j < originalPool.Length; j++) originalPool[j] ^= 0x55;
        }

        using var output = new MemoryStream();
        output.SetLength(pool);
        output.Write("@mess:__"u8);
        Put(output.GetBuffer(), 8, rows.Count);
        output.Position = pool;
        for (int i = 0; i < rows.Count; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            string value = Fields(rows[i], i, 2)[1];
            string plain = Unescape(value);
            if (originalPool is not null)
            {
                int offset = I32(template.GetValueOrDefault().Span, 16 + i * 4);
                Require((uint)offset < originalPool.Length, "Invalid Escu:de message offset.");
                int length = originalPool.AsSpan(offset).IndexOf((byte)0);
                Require(length >= 0, "Unterminated Escu:de message.");
                // Escu:de export does not escape literal backslashes. Resolve ambiguous rows against the template.
                if (value.Contains('\\'))
                {
                    string old = NameLenient(originalPool.AsSpan(offset, length));
                    if (old.ReplaceLineEndings("\n").Replace("\n", "\\n") == value) plain = old;
                }
            }
            byte[] bytes = encoding.GetBytes(plain);
            Size(output.Length + bytes.Length + 1, Budget(context));
            Put(output.GetBuffer(), 16 + i * 4, (int)output.Length - pool);
            for (int j = 0; j < bytes.Length; j++) bytes[j] ^= 0x55;
            output.Write(bytes);
            output.WriteByte(0x55);
        }
        Put(output.GetBuffer(), 12, (int)output.Length - pool);
        return output.ToArray();
    }
}
