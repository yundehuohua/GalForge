using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>
/// Decodes SoftPal <c>TEXT.DAT</c> string tables (for example inside SoftPal
/// <c>data.pac</c> archives). Layout: the 12-byte ASCII signature
/// <c>$TEXT_LIST__</c>, a little-endian u32 entry count, then that many records
/// consisting of a u32 sequential id followed by a NUL-terminated CP932/GBK
/// string.
/// </summary>
public sealed class SoftpalTextListDecoder()
    : ClassicFormat("text.softpal.textdat", "SoftPal TEXT.DAT", "SoftPal", ".dat"), ITextDecoder
{
    private static readonly byte[] Signature = "$TEXT_LIST__"u8.ToArray();

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 16 || limits.MaxProbeBytes < 16) return false;
        if (!Magic(s, Signature)) return false;
        uint count = s.ReadUInt32LE(12);
        uint maxCount = (uint)Math.Clamp(limits.MaxEntryCount, 0, 1_000_000);
        if (count == 0 || count > maxCount) return false;
        return 16L + (long)count * 5 <= s.Length;
    }

    public ValueTask<Result<DecodedText>> DecodeAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Not a SoftPal TEXT.DAT table.");
            long maxBytes = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
            if (source.Length > maxBytes)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "SoftPal text table exceeds the decode budget.");
            byte[] raw = source.ReadBytesAt(0, (int)source.Length);
            Require(raw.Length >= 16 && raw.AsSpan(0, Signature.Length).SequenceEqual(Signature),
                "Invalid SoftPal TEXT.DAT signature.");
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(12));
            Require(count > 0 && count <= (uint)Math.Min(1_000_000, Math.Max(0, context.Limits.MaxEntryCount)),
                "Invalid SoftPal TEXT.DAT entry count.");

            var entries = new List<(uint Id, int Offset, string Text)>();
            int pos = 16;
            for (uint i = 0; i < count; i++)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                Require(raw.Length - pos >= 4, "Truncated SoftPal TEXT.DAT record.");
                uint id = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(pos));
                pos += 4;
                int start = pos;
                int nul = raw.AsSpan(pos).IndexOf((byte)0);
                Require(nul >= 0, "Unterminated SoftPal TEXT.DAT string.");
                if (nul > 0)
                    entries.Add((id, start, ScenarioText.Decode(raw.AsSpan(start, nul))));
                pos = start + nul + 1;
            }

            var builder = new StringBuilder();
            builder.Append("# SoftPal TEXT.DAT — ")
                .Append(count.ToString(CultureInfo.InvariantCulture)).Append(" entries, ")
                .Append(entries.Count.ToString(CultureInfo.InvariantCulture)).AppendLine(" text entries");
            foreach (var entry in entries)
            {
                builder.Append(entry.Id.ToString("X8", CultureInfo.InvariantCulture)).Append('\t')
                    .Append("TEXT\t")
                    .AppendLine(Escape(entry.Text));
            }

            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["softpal.entries"] = count.ToString(CultureInfo.InvariantCulture),
                ["softpal.texts"] = entries.Count.ToString(CultureInfo.InvariantCulture),
                ["softpal.detail"] =
                    $"SoftPal 文本表（{count.ToString(CultureInfo.InvariantCulture)} 条 / {entries.Count.ToString(CultureInfo.InvariantCulture)} 条非空）"
            };
            return ValueTask.FromResult(Result<DecodedText>.Ok(new DecodedText(
                builder.ToString(), FormatId, "SoftPal 文本表", ".txt", null, metadata)));
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<DecodedText>(e, virtualName));
        }
    }

    private static string Escape(string value) =>
        value.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\\n").Replace("\t", "\\t");
}
