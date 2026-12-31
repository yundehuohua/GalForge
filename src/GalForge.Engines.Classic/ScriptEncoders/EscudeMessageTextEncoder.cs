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
        var rows = Rows(text, context, out bool escaped);
        long budget = Budget(context);
        int pool = Size(16L + 4L * rows.Count, budget);
        ReadOnlySpan<byte> originalPool = default;
        var entries = new Dictionary<int, (int Length, string? Plain)>();
        if (template is { } original)
        {
            var raw = original.Span;
            Require(raw.Length >= pool && raw.StartsWith("@mess:__"u8) && U32(raw, 8) == rows.Count &&
                U32(raw, 12) <= raw.Length - pool, "Invalid Escu:de message template or entry count mismatch.");
            originalPool = raw.Slice(pool, I32(raw, 12));
        }

        // Repeated offsets are cheap. Bound overlapping suffixes even if every offset is different.
        long scanLeft = Math.Min(budget, 4L * originalPool.Length);
        int size = pool;
        for (int i = 0; i < rows.Count; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            string value = Fields(rows[i], i, 2)[1];
            string? plain = null;
            if (template is { } source)
            {
                int offset = I32(source.Span, 16 + i * 4);
                Require((uint)offset < originalPool.Length, "Invalid Escu:de message offset.");
                if (!entries.TryGetValue(offset, out var entry))
                {
                    var suffix = originalPool[offset..];
                    int length = suffix[..(int)Math.Min(scanLeft, suffix.Length)].IndexOf((byte)0x55);
                    if (length < 0 && scanLeft < suffix.Length)
                        throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Escu:de pool scan limit exceeded.");
                    Require(length >= 0, "Unterminated Escu:de message.");
                    scanLeft -= length + 1;
                    entries.Add(offset, entry = (length, null));
                }
                if (!escaped && HasAmbiguousEscape(value))
                {
                    if (entry.Plain is null)
                    {
                        byte[] bytes = originalPool.Slice(offset, entry.Length).ToArray();
                        for (int j = 0; j < bytes.Length; j++) bytes[j] ^= 0x55;
                        entry.Plain = NameLenient(bytes);
                        entries[offset] = entry;
                    }
                    if (LegacyEscape(entry.Plain, escapeTabs: false) == value) plain = entry.Plain;
                }
            }
            rows[i] = plain ?? ParseEdit(value, escaped);
            size = Size((long)size + encoding.GetByteCount(rows[i]) + 1, budget);
        }

        byte[] output = new byte[size];
        "@mess:__"u8.CopyTo(output);
        Put(output, 8, rows.Count);
        Put(output, 12, size - pool);
        int position = pool;
        for (int i = 0; i < rows.Count; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Put(output, 16 + i * 4, position - pool);
            int length = encoding.GetBytes(rows[i], output.AsSpan(position));
            for (int j = 0; j <= length; j++) output[position++] ^= 0x55;
        }
        return output;
    }
}
