using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>
/// Decodes NeXAS compiled scenario scripts shipped as <c>.bin</c> entries
/// (for example inside GIGA's <c>Script.pac</c>). Three layouts are recognized:
/// <list type="bullet">
/// <item>Pool layout, current family (marker version 27 at header offset 8,
/// 16 or 24; optionally behind a 32-byte wrapper): <c>u32 0, u32 codeWords</c>,
/// then code data, a 64-bit trailer <c>u32 0, u32 stringCount</c>, and
/// <c>stringCount</c> NUL-terminated C strings. Debug symbols may follow.</item>
/// <item>Pool layout, older family: the header starts directly with
/// <c>u32 codeWords</c>; after <c>codeWords * 8</c> bytes a trailer holds
/// <c>u32 unknown, u32 stringCount</c>, followed by <c>stringCount</c>
/// NUL-terminated C strings.</item>
/// <item>Inline layout (older titles such as BaFor): <c>u32 0, u32 type,
/// u32 tableCount, u32 bodySize</c>, a <c>tableCount</c>-entry offset table,
/// then a 6-byte-per-instruction bytecode stream in which opcode <c>0x0B</c>
/// carries an inline <c>u32 length</c> + CP932/GBK string (including its NUL).</item>
/// </list>
/// Dialogue strings contain inline <c>@</c> control codes such as <c>@v</c>,
/// <c>@n</c> and <c>@t</c>.
/// </summary>
public sealed class NexasTextDecoder()
    : ClassicFormat("text.nexas.script", "NeXAS scenario script", "NeXAS", ".bin"), ITextDecoder
{
    private const ushort InlineStringOpcode = 0x0B;
    private const uint PoolVersion = 27;
    private const int WrapperSize = 32;
    private const int ChsTableSize = 122880;

    private enum Layout
    {
        PoolA,
        PoolB,
        Inline
    }

    private readonly record struct Header(
        Layout Layout,
        int CodeUnits,
        int StringCount,
        long StringsOffset,
        int BaseOffset,
        int CodeOffset,
        int CodeSize,
        int TableCount,
        uint Flags,
        uint Unknown);

    private static string FamilyName(Layout layout) => layout switch
    {
        Layout.PoolA => "A (version 27 pool)",
        Layout.PoolB => "B (legacy pool)",
        _ => "C (inline bytecode)"
    };

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 24 || limits.MaxProbeBytes < 8) return false;
        if (!TryReadHeader(s, limits, out Header header)) return false;
        return header.Layout == Layout.Inline
            ? ProbeInlineTable(s, header, limits)
            : ProbeStringTable(s, header, limits);
    }

    public async ValueTask<Result<DecodedText>> DecodeAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Not a NeXAS scenario script.");
            long maxBytes = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
            if (source.Length > maxBytes)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "NeXAS script exceeds the decode budget.");

            byte[] raw = source.ReadBytesAt(0, (int)source.Length);
            Require(TryReadHeader(raw, context.Limits, out Header header), "Invalid NeXAS script header.");
            byte[]? chsTable = await TryLoadChsTableAsync(context).ConfigureAwait(false);
            var entries = header.Layout == Layout.Inline
                ? DecodeInline(raw, header, context, chsTable)
                : DecodePool(raw, header, context, chsTable);
            int labels = entries.Count(entry => entry.Kind == "LABEL");

            bool inline = header.Layout == Layout.Inline;
            string layoutName = inline ? "inline" : "pool";
            var builder = new StringBuilder();
            builder.Append("# NeXAS script — ").Append(layoutName).Append(" layout — ")
                .Append(header.CodeUnits.ToString(CultureInfo.InvariantCulture))
                .Append(inline ? " instructions, " : " code words, ")
                .Append(header.StringCount.ToString(CultureInfo.InvariantCulture)).Append(" strings, ")
                .Append(entries.Count.ToString(CultureInfo.InvariantCulture)).AppendLine(" text entries");
            foreach (var entry in entries)
            {
                builder.Append(entry.Offset.ToString("X8", CultureInfo.InvariantCulture)).Append('\t')
                    .Append(entry.Kind).Append('\t')
                    .AppendLine(Escape(entry.Text));
            }

            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["nexas.layout"] = layoutName,
                ["nexas.family"] = FamilyName(header.Layout),
                [inline ? "nexas.instructions" : "nexas.codeWords"] =
                    header.CodeUnits.ToString(CultureInfo.InvariantCulture),
                ["nexas.strings"] = header.StringCount.ToString(CultureInfo.InvariantCulture),
                ["nexas.encoding"] = chsTable is null ? "auto" : "CHS.TBL mapped",
                ["nexas.labels"] = labels.ToString(CultureInfo.InvariantCulture),
                ["nexas.texts"] = entries.Count.ToString(CultureInfo.InvariantCulture),
                ["nexas.detail"] =
                    $"NeXAS 场景脚本（{layoutName}，{entries.Count.ToString(CultureInfo.InvariantCulture)} 条文本）"
            };
            return Result<DecodedText>.Ok(new DecodedText(
                builder.ToString(), FormatId, "NeXAS 场景脚本", ".txt", null, metadata));
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return Failure<DecodedText>(e, virtualName);
        }
    }

    private static async ValueTask<byte[]?> TryLoadChsTableAsync(OperationContext context)
    {
        if (context.CompanionResolver is null) return null;
        Result<IBinarySource> opened;
        try
        {
            opened = await context.CompanionResolver.TryOpenCompanionAsync("CHS.TBL", context).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or FormatFailure)
        {
            return null;
        }
        if (!opened.IsSuccess) return null;
        using var source = opened.Value;
        if (source.Length != ChsTableSize) return null;
        return source.ReadBytesAt(0, ChsTableSize);
    }

    private static List<(int Offset, string Kind, string Text)> DecodePool(
        byte[] raw,
        Header header,
        OperationContext context,
        byte[]? chsTable)
    {
        var entries = new List<(int Offset, string Kind, string Text)>();
        int pos = (int)header.StringsOffset;
        for (int i = 0; i < header.StringCount; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(pos < raw.Length, "Truncated NeXAS string pool.");
            int start = pos;
            int nul = raw.AsSpan(pos).IndexOf((byte)0);
            Require(nul >= 0, "Unterminated NeXAS string.");
            if (nul > 0)
            {
                string value = DecodeString(raw.AsSpan(start, nul), chsTable);
                bool label = value.StartsWith("L_", StringComparison.Ordinal);
                entries.Add((start, label ? "LABEL" : "TEXT", value));
            }
            pos = start + nul + 1;
        }
        return entries;
    }

    private static List<(int Offset, string Kind, string Text)> DecodeInline(
        byte[] raw,
        Header header,
        OperationContext context,
        byte[]? chsTable)
    {
        var entries = new List<(int Offset, string Kind, string Text)>();
        int pos = header.CodeOffset;
        int end = header.CodeOffset + header.CodeSize;
        int instructions = 0;
        while (pos < end)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(end - pos >= 6, "Truncated NeXAS instruction.");
            ushort opcode = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(pos));
            uint operand = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(pos + 2));
            pos += 6;
            instructions++;
            if (opcode != InlineStringOpcode) continue;
            Require(operand <= (uint)(end - pos), "Truncated NeXAS inline string.");
            int start = pos;
            int length = (int)operand;
            pos += length;
            if (length == 0) continue;
            ReadOnlySpan<byte> textBytes = raw.AsSpan(start, length);
            int nul = textBytes.IndexOf((byte)0);
            if (nul >= 0) textBytes = textBytes[..nul];
            if (textBytes.IsEmpty) continue;
            string value = DecodeString(textBytes, chsTable);
            entries.Add((start, "TEXT", value));
        }
        Require(pos == end, "NeXAS inline bytecode exceeds its declared size.");
        Require(instructions > 0, "NeXAS inline script has no instructions.");
        return entries;
    }

    private static bool TryReadHeader(IBinarySource s, ResourceLimits limits, out Header header)
    {
        header = default;
        if (s.Length < 16) return false;
        Span<byte> head = stackalloc byte[16];
        if (s.ReadAt(0, head) < 16) return false;
        uint maxCount = (uint)Math.Clamp(limits.MaxEntryCount, 0, 1_000_000);

        // Family C: fixed-size header, offset table and inline bytecode.
        if (U32(head, 0) == 0)
        {
            uint flags = U32(head, 4);
            uint tableCount = U32(head, 8);
            uint codeSize = U32(head, 12);
            if (flags <= 3 && tableCount > 0 && tableCount <= maxCount && codeSize > 0)
            {
                long codeOffset = 16 + (long)tableCount * 4;
                if (codeOffset + codeSize == s.Length && codeOffset <= int.MaxValue && codeSize <= int.MaxValue)
                {
                    header = new(Layout.Inline, (int)(codeSize / 6), 0, codeOffset, 0,
                        (int)codeOffset, (int)codeSize, (int)tableCount, flags, 0);
                    return true;
                }
            }
        }

        // Family A: version 27 somewhere in the first 32-byte header, optional 32-byte wrapper.
        Span<byte> block = stackalloc byte[28];
        Span<byte> trailer = stackalloc byte[8];
        for (int baseOffset = 0; baseOffset <= WrapperSize; baseOffset += WrapperSize)
        {
            if (baseOffset == WrapperSize
                && (s.Length < WrapperSize + 28 || U32(head, 0) != 4 || U32(head, 12) != 0x0E))
            {
                continue;
            }
            if (s.ReadAt(baseOffset, block) < 28) continue;
            if (U32(block, 0) != 0) continue;
            uint words = U32(block, 4);
            if (words == 0 || words > int.MaxValue / 8) continue;
            if (U32(block, 8) != PoolVersion && U32(block, 16) != PoolVersion && U32(block, 24) != PoolVersion)
                continue;
            long pool = baseOffset + 12L + 8L * words;
            if (pool > s.Length || pool - 8 < baseOffset) continue;
            if (s.ReadAt(pool - 8, trailer) < 8) continue;
            uint unknown = U32(trailer, 0);
            uint count = U32(trailer, 4);
            if (unknown != 0 || count == 0 || count > words || count > maxCount || pool + count > s.Length)
                continue;
            header = new(Layout.PoolA, (int)words, (int)count, pool, baseOffset, 0, 0, 0, 0, 0);
            return true;
        }

        // Family B: legacy pool without the zero-prefixed header; starts with u32 codeWords.
        uint legacyWords = U32(head, 0);
        if (legacyWords > 0 && legacyWords <= (uint)(int.MaxValue / 8))
        {
            long trailerOffset = 8L * legacyWords;
            long pool = trailerOffset + 8;
            if (pool <= s.Length && s.ReadAt(trailerOffset, trailer) >= 8)
            {
                uint unknown = U32(trailer, 0);
                uint count = U32(trailer, 4);
                if (count > 0 && count <= legacyWords && count <= maxCount && pool + count <= s.Length)
                {
                    header = new(Layout.PoolB, (int)legacyWords, (int)count, pool, 0, 0, 0, 0, 0, unknown);
                    return true;
                }
            }
        }
        return false;
    }

    private static bool TryReadHeader(byte[] raw, ResourceLimits limits, out Header header)
    {
        using var source = new MemoryBinarySource(raw);
        if (!TryReadHeader(source, limits, out header)) return false;
        if (header.Layout != Layout.Inline) return true;
        if (!ValidateInlineTable(raw, header)) return false;
        CountInlineStats(raw, header, out int instructions, out int stringCount);
        header = header with { CodeUnits = instructions, StringCount = stringCount };
        return true;
    }

    private static bool ProbeInlineTable(IBinarySource s, Header header, ResourceLimits limits)
    {
        int sample = (int)Math.Min((long)header.TableCount * 4, Math.Min(Math.Max(0, limits.MaxProbeBytes), 4096));
        if (sample < 4) return false;
        byte[] table = s.ReadBytesAt(16, sample);
        for (int i = 0; i + 4 <= table.Length; i += 4)
        {
            uint value = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(i));
            if (value != uint.MaxValue && value > (uint)header.CodeSize) return false;
        }
        return true;
    }

    private static bool ValidateInlineTable(byte[] raw, Header header)
    {
        for (int i = 0; i < header.TableCount; i++)
        {
            uint value = U32(raw, 16 + i * 4);
            if (value != uint.MaxValue && value > (uint)header.CodeSize) return false;
        }
        return true;
    }

    private static void CountInlineStats(byte[] raw, Header header, out int instructions, out int strings)
    {
        int pos = header.CodeOffset;
        int end = header.CodeOffset + header.CodeSize;
        instructions = 0;
        strings = 0;
        while (pos < end)
        {
            Require(end - pos >= 6, "Truncated NeXAS instruction.");
            ushort opcode = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(pos));
            uint operand = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(pos + 2));
            pos += 6;
            if (opcode == InlineStringOpcode)
            {
                Require(operand <= (uint)(end - pos), "Truncated NeXAS inline string.");
                if (operand > 0) strings++;
                pos += (int)operand;
            }
            instructions++;
        }
    }

    private static bool ProbeStringTable(IBinarySource s, Header header, ResourceLimits limits)
    {
        long available = s.Length - header.StringsOffset;
        if (available < header.StringCount) return false;
        int sampleSize = (int)Math.Min(available, Math.Min(Math.Max(0, limits.MaxProbeBytes), 16 * 1024));
        if (sampleSize <= 0) return false;
        byte[] sample = s.ReadBytesAt(header.StringsOffset, sampleSize);

        int pos = 0;
        int wanted = Math.Min(header.StringCount, 12);
        for (int i = 0; i < wanted && pos < sample.Length; i++)
        {
            int nul = sample.AsSpan(pos).IndexOf((byte)0);
            if (nul < 0) return false; // probe window ends inside the first strings: not a plausible pool.
            pos += nul + 1;
        }
        return true;
    }

    private static string DecodeString(ReadOnlySpan<byte> bytes, byte[]? chsTable) =>
        chsTable is null ? ScenarioText.Decode(bytes) : ScenarioText.DecodeMapped(bytes, chsTable);

    private static string Escape(string value) =>
        value.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\\n").Replace("\t", "\\t");
}
