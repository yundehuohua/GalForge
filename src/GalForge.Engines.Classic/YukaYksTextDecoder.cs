using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>
/// Decodes Yuka engine <c>.yks</c> scenario scripts. The 48-byte header is
/// followed by a u32 token-index stream, 16-byte records
/// (<c>op, a, b, c</c>) and a pool of NUL-terminated strings and little-endian
/// integers. Version 1 entries XOR the pool/data section with <c>0xAA</c>.
/// Dialogue strings are <c>op=5</c> literals emitted after
/// <c>StrOut</c> / <c>StrOutNW</c> / <c>StrOutNWC</c> calls.
/// </summary>
public sealed class YukaYksTextDecoder()
    : ClassicFormat("text.yuka.yks", "Yuka YKS scenario script", "Yuka", ".yks"), ITextDecoder
{
    private const int HeaderSize = 48;
    private const byte PoolXorKey = 0xAA;

    private readonly record struct Header(
        int Version,
        int TokenOffset,
        int TokenCount,
        int RecordOffset,
        int RecordCount,
        int PoolOffset,
        int PoolSize,
        int LineMarkers);

    private readonly record struct Record(uint Op, uint A, uint B, uint C);

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < HeaderSize || limits.MaxProbeBytes < HeaderSize) return false;
        Span<byte> head = stackalloc byte[HeaderSize];
        if (s.ReadAt(0, head) < HeaderSize) return false;
        return TryReadHeader(head, s.Length, limits, out _);
    }

    public ValueTask<Result<DecodedText>> DecodeAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Not a Yuka YKS scenario script.");
            long maxBytes = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
            if (source.Length > maxBytes)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Yuka YKS script exceeds the decode budget.");

            byte[] raw = source.ReadBytesAt(0, (int)source.Length);
            Require(TryReadHeader(raw.AsSpan(0, HeaderSize), raw.Length, context.Limits, out Header header),
                "Invalid Yuka YKS header.");
            bool encrypted = header.Version == 1;
            if (encrypted)
            {
                for (int i = header.PoolOffset; i < raw.Length; i++) raw[i] ^= PoolXorKey;
            }

            var records = new Record[header.RecordCount];
            for (int i = 0; i < records.Length; i++)
            {
                int pos = header.RecordOffset + i * 16;
                records[i] = new(U32(raw, pos), U32(raw, pos + 4), U32(raw, pos + 8), U32(raw, pos + 12));
            }
            var tokens = new int[header.TokenCount];
            for (int i = 0; i < tokens.Length; i++)
            {
                uint index = U32(raw, header.TokenOffset + i * 4);
                Require(index < (uint)records.Length, "Yuka YKS token references a missing record.");
                tokens[i] = (int)index;
            }

            var stringSamples = new List<ReadOnlyMemory<byte>>();
            for (int i = 0; i < records.Length; i++)
            {
                if (records[i].Op == 5 && TryString(raw, header, records[i].B, out ReadOnlySpan<byte> bytes) && !bytes.IsEmpty)
                    stringSamples.Add(raw.AsMemory(header.PoolOffset + (int)records[i].B, bytes.Length));
            }
            Encoding? encoding = DetectEncoding(stringSamples);

            var entries = new List<(int Offset, string Kind, string Text)>();
            for (int i = 0; i < tokens.Length; i++)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                Record record = records[tokens[i]];
                if (record.Op != 5) continue;
                string? call = FindDialogueCall(records, tokens, raw, header, encoding, i);
                if (call is null) continue;
                if (!TryString(raw, header, record.B, out ReadOnlySpan<byte> bytes) || bytes.IsEmpty) continue;
                string text = DecodeString(bytes, encoding);
                if (text.Length == 0) continue;
                entries.Add((header.PoolOffset + (int)record.B, call == "StrOutNWC" ? "NAME" : "TEXT", text));
            }

            if (entries.Count == 0)
            {
                var seen = new HashSet<uint>();
                for (int i = 0; i < tokens.Length; i++)
                {
                    Record record = records[tokens[i]];
                    if (record.Op != 5 || !seen.Add(record.B)) continue;
                    if (!TryString(raw, header, record.B, out ReadOnlySpan<byte> bytes) || bytes.IsEmpty) continue;
                    string text = DecodeString(bytes, encoding);
                    if (text.Length > 0) entries.Add((header.PoolOffset + (int)record.B, "TEXT", text));
                }
            }

            string versionText = encrypted ? "v1, XOR 0xAA" : "v0";
            var builder = new StringBuilder();
            builder.Append("# Yuka YKS script — ").Append(versionText).Append(", ")
                .Append(header.TokenCount.ToString(CultureInfo.InvariantCulture)).Append(" tokens, ")
                .Append(header.RecordCount.ToString(CultureInfo.InvariantCulture)).Append(" records, ")
                .Append(entries.Count.ToString(CultureInfo.InvariantCulture)).AppendLine(" text entries");
            foreach (var entry in entries)
            {
                builder.Append(entry.Offset.ToString("X8", CultureInfo.InvariantCulture)).Append('\t')
                    .Append(entry.Kind).Append('\t')
                    .AppendLine(Escape(entry.Text));
            }

            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["yuka.yks.version"] = header.Version.ToString(CultureInfo.InvariantCulture),
                ["yuka.yks.encrypted"] = encrypted ? "true" : "false",
                ["yuka.yks.tokens"] = header.TokenCount.ToString(CultureInfo.InvariantCulture),
                ["yuka.yks.records"] = header.RecordCount.ToString(CultureInfo.InvariantCulture),
                ["yuka.yks.poolSize"] = header.PoolSize.ToString(CultureInfo.InvariantCulture),
                ["yuka.yks.encoding"] = encoding?.WebName ?? "auto",
                ["yuka.yks.texts"] = entries.Count.ToString(CultureInfo.InvariantCulture),
                ["yuka.yks.detail"] =
                    $"Yuka YKS 场景脚本（{entries.Count.ToString(CultureInfo.InvariantCulture)} 条文本）"
            };
            return ValueTask.FromResult(Result<DecodedText>.Ok(new DecodedText(
                builder.ToString(), FormatId, "Yuka YKS 场景脚本", ".txt", null, metadata)));
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<DecodedText>(e, virtualName));
        }
    }

    private static bool TryReadHeader(ReadOnlySpan<byte> head, long length, ResourceLimits limits, out Header header)
    {
        header = default;
        if (head.Length < HeaderSize || length < HeaderSize) return false;
        if (!head[..6].SequenceEqual("YKS001"u8)) return false;
        int version = head[6];
        if (version is not (0 or 1) || head[7] != 0) return false;
        uint headerSize = U32(head, 8);
        uint tokenOffset = U32(head, 16), tokenCount = U32(head, 20);
        uint recordOffset = U32(head, 24), recordCount = U32(head, 28);
        uint poolOffset = U32(head, 32), poolSize = U32(head, 36);
        uint lineMarkers = U32(head, 40);
        if (headerSize != HeaderSize || tokenOffset != HeaderSize) return false;
        if (tokenCount > (uint)Math.Clamp(limits.MaxEntryCount, 0, 10_000_000) ||
            recordCount > (uint)Math.Clamp(limits.MaxEntryCount, 0, 10_000_000))
            return false;
        long expectedRecords = HeaderSize + 4L * tokenCount;
        if (recordOffset != expectedRecords) return false;
        long expectedPool = expectedRecords + 16L * recordCount;
        if (poolOffset != expectedPool) return false;
        if (poolOffset + (long)poolSize > length) return false;
        if (lineMarkers > recordCount) return false;
        header = new(version, (int)tokenOffset, (int)tokenCount, (int)recordOffset, (int)recordCount,
            (int)poolOffset, (int)poolSize, (int)lineMarkers);
        return true;
    }

    private static string? FindDialogueCall(
        Record[] records,
        int[] tokens,
        byte[] raw,
        Header header,
        Encoding? encoding,
        int tokenIndex)
    {
        for (int step = 1; step <= 3 && tokenIndex - step >= 0; step++)
        {
            Record previous = records[tokens[tokenIndex - step]];
            if (previous.Op != 0) continue;
            string name = ReadString(raw, header, previous.A, encoding);
            if (name is "StrOut" or "StrOutNW" or "StrOutNWC") return name;
        }
        return null;
    }

    private static bool TryString(byte[] raw, Header header, uint offset, out ReadOnlySpan<byte> bytes)
    {
        bytes = default;
        long start = header.PoolOffset + (long)offset;
        if (offset > int.MaxValue || start < header.PoolOffset || start >= raw.Length) return false;
        int end = raw.AsSpan((int)start).IndexOf((byte)0);
        if (end < 0) return false;
        bytes = raw.AsSpan((int)start, end);
        return true;
    }

    private static Encoding? DetectEncoding(List<ReadOnlyMemory<byte>> samples)
    {
        if (samples.Count == 0) return null;
        Encoding? best = null;
        int bestScore = int.MinValue;
        foreach (Encoding encoding in new[] { Binary.Utf8, Binary.Sjis, Binary.Gbk, Binary.Gb18030 })
        {
            int score = 0;
            bool valid = true;
            try
            {
                foreach (ReadOnlyMemory<byte> sample in samples)
                {
                    string text = encoding.GetString(sample.Span);
                    if (ScenarioText.HasControl(text)) { valid = false; break; }
                    score += ScenarioText.Score(text);
                }
            }
            catch (DecoderFallbackException)
            {
                valid = false;
            }
            if (valid && score > bestScore)
            {
                best = encoding;
                bestScore = score;
            }
        }
        return best;
    }

    private static string DecodeString(ReadOnlySpan<byte> bytes, Encoding? encoding)
    {
        if (encoding is null) return ScenarioText.Decode(bytes);
        try { return encoding.GetString(bytes); }
        catch (DecoderFallbackException) { return ScenarioText.Decode(bytes); }
    }

    private static string ReadString(byte[] raw, Header header, uint offset, Encoding? encoding) =>
        TryString(raw, header, offset, out ReadOnlySpan<byte> bytes) ? DecodeString(bytes, encoding) : string.Empty;

    private static string Escape(string value) =>
        value.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\\n").Replace("\t", "\\t");
}
