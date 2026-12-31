using System.Globalization;
using static GalForge.Engines.Classic.ScriptEncoding;

namespace GalForge.Engines.Classic;

public sealed class BgiTextEncoder : ITextEncoder
{
    public string FormatId => "text.bgi";
    public string DisplayName => "BGI/Ethornell script";
    public string EngineFamily => "BGI / Ethornell";
    public string DefaultExtension => ".bgi";
    public IReadOnlyList<string> SupportedExtensions => [".bgi", ".bsi", "._bsi", ".gdb", ".sdb"];
    public bool RequiresOriginalTemplate => false;
    public bool SupportsCompression => true;
    public IReadOnlyList<string> SupportedVariants => ["auto", "bsi", "bitmap-db", "scenario-db", "v1"];
    public IReadOnlyList<string> SupportedEncodings => ["shift_jis", "gbk", "utf-8"];

    public ValueTask<Result<byte[]>> EncodeAsync(string scriptText, ReadOnlyMemory<byte>? originalTemplate,
        ScriptEncodeOptions options, OperationContext context) =>
        Run(this, scriptText, originalTemplate, options, context,
            (variant, encoding) =>
            {
                if (variant == "auto")
                {
                    var start = scriptText.AsSpan().TrimStart();
                    variant = start.StartsWith("{") ? "bsi" :
                        start.StartsWith("# BitmapNameDB") ? "bitmap-db" :
                        start.StartsWith("# ScenarioDB") ? "scenario-db" : "v1";
                }
                byte[] data = variant switch
                {
                    "bsi" => EncodeBsi(scriptText, context),
                    "bitmap-db" => EncodeDatabase(scriptText, encoding, true, context),
                    "scenario-db" => EncodeDatabase(scriptText, encoding, false, context),
                    _ => PatchScript(scriptText, originalTemplate, encoding, context)
                };
                return options.Compress ? WrapDsc(data, context) : data;
            });

    private static byte[] EncodeBsi(string text, OperationContext context)
    {
        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;
        Require(root.ValueKind == JsonValueKind.Object, "BSI requires an object of named blocks.");
        int blocks = Size(root.EnumerateObject().Count(), Math.Min(0x10000, context.Limits.MaxEntryCount));
        Require(blocks > 0, "BSI requires at least one block.");
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output, Utf8);
        writer.Write(blocks);
        int total = 0;
        foreach (var block in root.EnumerateObject())
        {
            Require(block.Value.ValueKind == JsonValueKind.Object, "Expected a BSI block object.");
            WriteString(block.Name, true);
            int items = Size(block.Value.EnumerateObject().Count(), 0x100000);
            total = Size((long)total + items, context.Limits.MaxEntryCount);
            writer.Write(items);
            foreach (var item in block.Value.EnumerateObject())
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                Require(item.Value.ValueKind == JsonValueKind.String, "BSI values must be strings.");
                WriteString(item.Name, true);
                WriteString(item.Value.GetString()!, false);
            }
        }
        Require(output.Length >= 12, "BSI is shorter than the decoder's minimum header.");
        return output.ToArray();

        void WriteString(string value, bool label)
        {
            Require(!value.Contains('\0') && (!label || value.Length is > 0 and <= 4096 && !value.Any(char.IsControl)),
                "Invalid BSI label or embedded NUL.");
            writer.Write(Utf8.GetBytes(value));
            writer.Write((byte)0);
            Size(output.Length, Budget(context));
        }
    }

    private static byte[] EncodeDatabase(string text, Encoding encoding, bool bitmap, OperationContext context)
    {
        var rows = Rows(text, context);
        int stride = bitmap ? 32 : 64;
        Require(rows.Count > 0 && rows.Count < (bitmap ? 500000 : 200000), "Invalid BGI database size.");
        byte[] data = new byte[Size(4 + (long)stride * rows.Count, Budget(context))];
        Put(data, 0, rows.Count);
        bool hasName = false;
        for (int i = 0; i < rows.Count; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            string[] fields = Fields(rows[i], i, bitmap ? 4 : 2);
            Span<byte> record = data.AsSpan(4 + stride * i, stride);
            if (bitmap)
            {
                // The float column is rounded by the disassembler. The hex column retains all bits.
                Require(fields[1].StartsWith("0x", StringComparison.OrdinalIgnoreCase), "Expected a hexadecimal bitmap value.");
                uint bits = uint.Parse(fields[1].AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                BinaryPrimitives.WriteUInt32LittleEndian(record, bits);
                record = record[4..];
            }
            string name = fields[^1];
            Require(!name.Any(char.IsControl) && encoding.GetByteCount(name) < record.Length,
                $"BGI record {i} requires a printable name of at most {record.Length - 1} bytes.");
            encoding.GetBytes(name, record);
            if (i < 16 && name.Length > 0) hasName = true;
        }
        Require(hasName, "The first 16 records must contain a name.");
        return data;
    }

    private readonly record struct Reference(int Operand, int Target, bool IsLine);

    private static byte[] PatchScript(string text, ReadOnlyMemory<byte>? template, Encoding encoding, OperationContext context)
    {
        if (template is null)
            throw new FormatFailure(DiagnosticCode.MissingCompanion, "BGI v1 requires an original template.");
        ReadOnlySpan<byte> raw = template.Value.Span;
        if (BgiDscCodec.IsDsc(raw)) raw = BgiDscCodec.Decode(raw, Budget(context));
        int header = 0;
        if (raw.StartsWith("BurikoCompiledScriptVer1.00\0"u8))
        {
            Require(raw.Length >= 32 && U32(raw, 28) >= 4 && U32(raw, 28) <= raw.Length - 28,
                "Invalid Buriko header size.");
            header = 28 + I32(raw, 28);
        }
        else if (raw.Length < 16 || U32(raw, 0) != 0x10)
            throw Unsupported("Expected a Buriko v1 template.");

        var code = raw[header..];
        var references = new List<Reference>();
        int pool = code.Length;
        uint maxLabel = 0;
        int pos = 0, instructionCount = 0;
        long expanded = 0;
        while (pos < pool)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Size(++instructionCount, 1_000_000);
            if (pool - pos < 4) throw Unsupported("Unaligned BGI instruction boundary.");
            uint op = U32(code, pos);
            pos += 4;
            // 0x16 has two different widths in shipped scripts. Never guess a width for writeback.
            int width = op switch
            {
                <= 0x0F or >= 0x12 and <= 0x15 or 0x17 or 0x19 or 0x3F or 0x7E => 4,
                0x7B => 12,
                0x7F => 8,
                0x10 or 0x11 or 0x18 or 0x1A or 0x1B or >= 0x1E and <= 0x2B or
                    >= 0x30 and <= 0x35 or >= 0x38 and <= 0x3A or 0xF4 or 0x140 => 0,
                _ => throw Unsupported($"Unknown or ambiguous BGI opcode 0x{op:X} at 0x{pos - 4:X}.")
            };
            if (width > pool - pos) throw Unsupported("Truncated BGI operand.");
            if (op is 0x03 or 0x7F)
            {
                int target = I32(code, pos);
                if (target < pos + width || target >= code.Length) throw Unsupported("Invalid BGI string reference.");
                Size(references.Count + 1, context.Limits.MaxEntryCount);
                int length = code.Slice(target, Math.Min(8193, code.Length - target)).IndexOf((byte)0);
                if (length < 0) throw Unsupported("Unterminated or oversized BGI string.");
                Size(expanded += length, Budget(context));
                references.Add(new(pos, target, op == 0x7F));
                pool = Math.Min(pool, target);
            }
            if (op is 1 or 0x7E) maxLabel = Math.Max(maxLabel, U32(code, pos));
            pos += width;
        }
        if (references.Count == 0 || maxLabel >= pool) throw Unsupported("Cannot isolate a relocatable BGI string pool.");

        string disassembly = BgiScriptDisassembler.Disassemble(raw, out int codeSize);
        if (pool != codeSize) throw Unsupported("BGI instruction boundaries differ from the disassembly.");
        var edits = ReadEdits(disassembly, text);
        Require(edits.Count == references.Count(r => !r.IsLine), "BGI push_string count mismatch.");

        using var output = new MemoryStream();
        output.Write(raw[..(header + pool)]);
        int edit = 0;
        var replacements = references.Select(r => (Ref: r, Value: r.IsLine ? null : edits[edit++])).ToArray();
        // Keep the original pool order, including unreferenced strings, gaps and trailing data.
        Array.Sort(replacements, (a, b) => a.Ref.Target.CompareTo(b.Ref.Target));
        int copied = pool;
        // A shared pointer can acquire distinct translations. Keep separate copies only when needed.
        var written = new Dictionary<(int Target, string? Edit), int>();
        foreach (var (reference, value) in replacements)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (!written.TryGetValue((reference.Target, value), out int relocated))
            {
                var original = code[reference.Target..];
                int length = original.IndexOf((byte)0);
                if (reference.Target > copied) output.Write(code[copied..reference.Target]);
                copied = Math.Max(copied, reference.Target + length + 1);
                ReadOnlySpan<byte> bytes = value is null ? original[..length] : encoding.GetBytes(value);
                Require(bytes.Length <= 8192, "BGI string exceeds the 8192-byte disassembly limit.");
                Size(output.Length + bytes.Length + 1, Budget(context));
                relocated = (int)output.Length - header;
                written.Add((reference.Target, value), relocated);
                output.Write(bytes);
                output.WriteByte(0);
            }
            Put(output.GetBuffer(), header + reference.Operand, relocated);
        }
        Size(output.Length + code.Length - copied, Budget(context));
        output.Write(code[copied..]);
        return output.ToArray();
    }

    private static FormatFailure Unsupported(string message) => new(DiagnosticCode.UnsupportedVariant, message);

    private static List<string> ReadEdits(string original, string edited)
    {
        const string prefix = "push_string(\"";
        const string suffix = "\");";
        var edits = new List<string>();
        using var before = new StringReader(original);
        using var after = new StringReader(edited);
        while (before.ReadLine() is { } line)
        {
            string source = line.Trim();
            string current = after.ReadLine()?.Trim() ?? throw new InvalidDataException("Incomplete BGI disassembly.");
            if (!source.StartsWith(prefix, StringComparison.Ordinal))
            {
                Require(source == current, "Only push_string literals can be edited in BGI v1 scripts.");
                continue;
            }
            Require(current.StartsWith(prefix, StringComparison.Ordinal) && current.EndsWith(suffix, StringComparison.Ordinal)
                && current.Length >= prefix.Length + suffix.Length, "Malformed BGI push_string literal.");
            string literal = current[prefix.Length..^suffix.Length];
            string value = Unescape(literal, bgi: true);
            Require(BgiScriptDisassembler.Escape(value) == literal, "Unescaped quote or invalid BGI escape.");
            edits.Add(value);
        }
        Require(string.IsNullOrWhiteSpace(after.ReadToEnd()), "Unexpected extra BGI instructions.");
        return edits;
    }

    private static byte[] WrapDsc(byte[] data, OperationContext context)
    {
        // Canonical depth 8 for all 256 literals yields an identity bitstream (no back references).
        byte[] output = new byte[Size(BgiDscCodec.BitStreamOffset + (long)data.Length, Budget(context))];
        "DSC FORMAT 1.00\0"u8.CopyTo(output);
        Put(output, 0x14, data.Length);
        Put(output, 0x18, data.Length);
        uint key = 0;
        uint magic = (uint)U16(output, 0) << 16;
        for (int i = 0; i < BgiDscCodec.HuffmanTableSize; i++)
        {
            unchecked
            {
                uint low = 20021 * (key & 0xffff);
                uint high = ((magic | (key >> 16)) * 20021 + key * 346 + (low >> 16)) & 0xffff;
                key = (high << 16) + (low & 0xffff) + 1;
                output[BgiDscCodec.HeaderSize + i] = (byte)(high + (i < 256 ? 8 : 0));
            }
        }
        data.CopyTo(output, BgiDscCodec.BitStreamOffset);
        return output;
    }
}
