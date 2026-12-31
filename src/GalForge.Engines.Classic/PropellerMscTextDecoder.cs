using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>
/// Decodes Propeller engine <c>.msc</c> scenario bytecode. Files begin with a
/// 10-byte header (<c>u16 0</c>, <c>u32 codeStart</c>, <c>u32 table1Bytes</c>),
/// followed by 9-byte function-table records and an optional second table.
/// Dialogue records live inline in the code stream with the pattern
/// <c>05 00 00 + u32 lineId + u32 length + bytes</c>; line IDs are sequential
/// from zero across the whole file. Raw entries starting with <c>0x88</c> are
/// XOR-obfuscated with <c>0x88</c>.
/// </summary>
public sealed class PropellerMscTextDecoder()
    : ClassicFormat("text.propeller.msc", "Propeller MSC scenario script", "Propeller", ".msc"), ITextDecoder
{
    private const int HeaderSize = 10;
    private const int TableEntrySize = 9;
    private const byte XorKey = 0x88;

    private readonly record struct Header(int CodeStart, int Table1Bytes, int Table2Bytes);

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < HeaderSize + 4 || limits.MaxProbeBytes < 14) return false;
        Span<byte> head = stackalloc byte[HeaderSize];
        if (s.ReadAt(0, head) < head.Length) return false;
        bool xored = head[0] == XorKey;
        if (xored)
        {
            for (int i = 0; i < head.Length; i++) head[i] ^= XorKey;
        }
        if (U16(head, 0) != 0) return false;
        uint codeStart = U32(head, 2), table1Bytes = U32(head, 6);
        if (codeStart < HeaderSize + 4 || codeStart > s.Length) return false;
        if (table1Bytes % TableEntrySize != 0) return false;
        long table2Offset = HeaderSize + (long)table1Bytes;
        if (table2Offset + 4 > s.Length) return false;
        Span<byte> table2Head = stackalloc byte[4];
        if (s.ReadAt(table2Offset, table2Head) < 4) return false;
        if (xored)
        {
            for (int i = 0; i < table2Head.Length; i++) table2Head[i] ^= XorKey;
        }
        uint table2Bytes = U32(table2Head, 0);
        if (table2Bytes % TableEntrySize != 0) return false;
        if (table2Offset + 4L + table2Bytes != codeStart) return false;
        long entries = table1Bytes / TableEntrySize + table2Bytes / TableEntrySize;
        if (entries > limits.MaxEntryCount) return false;
        if (table1Bytes > 0)
        {
            byte flags = s.ReadUInt8(HeaderSize);
            if (xored) flags ^= XorKey;
            if (flags != 0) return false;
        }
        return true;
    }

    public ValueTask<Result<DecodedText>> DecodeAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Not a Propeller MSC scenario script.");
            long maxBytes = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
            if (source.Length > maxBytes)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Propeller MSC script exceeds the decode budget.");

            byte[] raw = source.ReadBytesAt(0, (int)source.Length);
            if (raw[0] == XorKey)
            {
                for (int i = 0; i < raw.Length; i++) raw[i] ^= XorKey;
            }
            Require(TryReadHeader(raw, context.Limits, out Header header), "Invalid Propeller MSC header.");
            var entries = DecodeLines(raw, header, context);

            var builder = new StringBuilder();
            builder.Append("# Propeller MSC script — code at 0x")
                .Append(header.CodeStart.ToString("X", CultureInfo.InvariantCulture))
                .Append(", ")
                .Append(((header.Table1Bytes + header.Table2Bytes) / TableEntrySize).ToString(CultureInfo.InvariantCulture))
                .Append(" table entries, ")
                .Append(entries.Count.ToString(CultureInfo.InvariantCulture)).AppendLine(" text entries");
            foreach (var entry in entries)
            {
                builder.Append(entry.Offset.ToString("X8", CultureInfo.InvariantCulture)).Append("\tTEXT\t")
                    .AppendLine(Escape(entry.Text));
            }

            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["propeller.msc.codeStart"] = header.CodeStart.ToString(CultureInfo.InvariantCulture),
                ["propeller.msc.tableEntries"] =
                    ((header.Table1Bytes + header.Table2Bytes) / TableEntrySize).ToString(CultureInfo.InvariantCulture),
                ["propeller.msc.texts"] = entries.Count.ToString(CultureInfo.InvariantCulture),
                ["propeller.msc.detail"] =
                    $"Propeller MSC 场景脚本（{entries.Count.ToString(CultureInfo.InvariantCulture)} 条文本）"
            };
            return ValueTask.FromResult(Result<DecodedText>.Ok(new DecodedText(
                builder.ToString(), FormatId, "Propeller MSC 场景脚本", ".txt", null, metadata)));
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<DecodedText>(e, virtualName));
        }
    }

    private static List<(int Offset, string Text)> DecodeLines(
        byte[] raw,
        Header header,
        OperationContext context)
    {
        var entries = new List<(int Offset, string Text)>();
        uint expectedId = 0;
        int pos = header.CodeStart;
        while (pos + 11 <= raw.Length)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (raw[pos] != 0x05 || raw[pos + 1] != 0 || raw[pos + 2] != 0)
            {
                pos++;
                continue;
            }
            uint id = U32(raw, pos + 3);
            uint length = U32(raw, pos + 7);
            if (id != expectedId || length == 0 || length > ushort.MaxValue ||
                length > (uint)(raw.Length - pos - 11))
            {
                pos++;
                continue;
            }
            int textStart = pos + 11;
            int textLength = (int)length;
            entries.Add((textStart, ScenarioText.Decode(raw.AsSpan(textStart, textLength))));
            pos = textStart + textLength;
            expectedId++;
        }
        return entries;
    }

    private static bool TryReadHeader(byte[] raw, ResourceLimits limits, out Header header)
    {
        header = default;
        if (raw.Length < HeaderSize + 4 || U16(raw, 0) != 0) return false;
        uint codeStart = U32(raw, 2), table1Bytes = U32(raw, 6);
        if (codeStart < HeaderSize + 4 || codeStart > raw.Length) return false;
        if (table1Bytes % TableEntrySize != 0) return false;
        long table2Offset = HeaderSize + (long)table1Bytes;
        if (table2Offset + 4 > raw.Length) return false;
        uint table2Bytes = U32(raw, (int)table2Offset);
        if (table2Bytes % TableEntrySize != 0) return false;
        if (table2Offset + 4L + table2Bytes != codeStart) return false;
        long entries = table1Bytes / TableEntrySize + table2Bytes / TableEntrySize;
        if (entries > limits.MaxEntryCount) return false;
        header = new(checked((int)codeStart), checked((int)table1Bytes), checked((int)table2Bytes));
        return true;
    }

    private static string Escape(string value) =>
        value.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\\n").Replace("\t", "\\t");
}
