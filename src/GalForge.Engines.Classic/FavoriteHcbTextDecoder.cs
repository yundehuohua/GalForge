using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>
/// Decodes Favorite engine <c>.hcb</c> / <c>.bch</c> scenario bytecode.
/// Files start with a u32 metadata offset, a fixed instruction signature and a
/// trailing metadata block (title, builtin symbol table, optional appended
/// translation stubs). String literals in the code and in appended stubs are
/// encoded as <c>0x0E + (textLength + 1) + bytes + NUL</c>. Japanese scripts
/// use CP932 while translated scripts use GBK, so the code page is detected
/// from the whole set of valid string literals.
/// </summary>
public sealed class FavoriteHcbTextDecoder()
    : ClassicFormat("text.favorite.hcb", "Favorite HCB scenario script", "Favorite", ".hcb", ".bch"), ITextDecoder
{
    private const int HeaderSize = 24;
    private const int ProbeLimit = 512;

    private readonly record struct Structure(int MetadataOffset, int TitleLength, int SymbolCount, int SymbolEnd);

    private readonly record struct Candidate(int Offset, int Start, int Length);

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 64 || limits.MaxProbeBytes < HeaderSize) return false;
        Span<byte> head = stackalloc byte[HeaderSize];
        if (s.ReadAt(0, head) < head.Length) return false;
        if (!LooksLikeHeader(head, s.Length, out int metadataOffset)) return false;
        int available = (int)Math.Min(ProbeLimit, s.Length - metadataOffset);
        byte[] tail = new byte[available];
        if (s.ReadAt(metadataOffset, tail) < available) return false;
        return LooksLikeMetadata(tail, s.Length - metadataOffset);
    }

    public ValueTask<Result<DecodedText>> DecodeAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Not a Favorite HCB/BCH scenario script.");
            long maxBytes = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
            if (source.Length > maxBytes)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Favorite HCB script exceeds the decode budget.");

            byte[] raw = source.ReadBytesAt(0, (int)source.Length);
            Require(TryReadStructure(raw, out Structure structure), "Invalid Favorite HCB structure.");

            var candidates = new List<Candidate>();
            CollectCandidates(raw, 4, structure.MetadataOffset, candidates, context);
            CollectCandidates(raw, structure.SymbolEnd, raw.Length, candidates, context);

            Encoding encoding = DetectEncoding(raw, candidates);
            string title = DecodeString(raw, structure.MetadataOffset + 11, structure.TitleLength);

            var entries = new List<(int Offset, string Text)>();
            foreach (Candidate candidate in candidates)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                string? text = DecodeCandidate(raw, candidate, encoding);
                if (string.IsNullOrEmpty(text)) continue;
                entries.Add((candidate.Offset, text));
            }

            var builder = new StringBuilder();
            builder.Append("# Favorite HCB script — ").Append(encoding.WebName).Append(", ")
                .Append(structure.SymbolCount.ToString(CultureInfo.InvariantCulture)).Append(" builtins, ")
                .Append(entries.Count.ToString(CultureInfo.InvariantCulture)).Append(" text entries");
            if (title.Length > 0) builder.Append(", title: ").Append(Escape(title));
            builder.AppendLine();
            foreach (var entry in entries)
            {
                builder.Append(entry.Offset.ToString("X8", CultureInfo.InvariantCulture)).Append("\tTEXT\t")
                    .AppendLine(Escape(entry.Text));
            }

            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["favorite.hcb.encoding"] = encoding.WebName,
                ["favorite.hcb.title"] = title,
                ["favorite.hcb.symbols"] = structure.SymbolCount.ToString(CultureInfo.InvariantCulture),
                ["favorite.hcb.texts"] = entries.Count.ToString(CultureInfo.InvariantCulture),
                ["favorite.hcb.detail"] =
                    $"Favorite HCB 场景脚本（{encoding.WebName}，{entries.Count.ToString(CultureInfo.InvariantCulture)} 条文本）"
            };
            return ValueTask.FromResult(Result<DecodedText>.Ok(new DecodedText(
                builder.ToString(), FormatId, "Favorite HCB 场景脚本", ".txt", null, metadata)));
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<DecodedText>(e, virtualName));
        }
    }

    private static bool LooksLikeHeader(ReadOnlySpan<byte> head, long length, out int metadataOffset)
    {
        metadataOffset = 0;
        if (head.Length < HeaderSize) return false;
        if (head[4] != 0x01 || head[5] != 0x03 || head[6] != 0x00 || head[7] != 0x0C ||
            head[8] != 0x01 || head[9] != 0x15)
            return false;
        if (head[12] != 0x0F || head[13] != head[10] || head[14] != head[11] || head[15] != 0x02)
            return false;
        if (head[20] != 0x0F || head[23] != 0x0C) return false;
        uint offset = U32(head, 0);
        if (offset < HeaderSize || offset + 14 > length) return false;
        metadataOffset = (int)offset;
        return true;
    }

    private static bool LooksLikeMetadata(ReadOnlySpan<byte> tail, long remaining)
    {
        if (tail.Length < 14) return false;
        int titleLength = tail[10];
        if (titleLength < 2 || 11 + titleLength + 2 > remaining) return false;
        if (11 + titleLength > tail.Length) return false;
        if (tail[10 + titleLength] != 0) return false;
        int symbolCount = U16(tail, 11 + titleLength);
        if (symbolCount == 0 || symbolCount > 8192) return false;
        int symbolStart = 13 + titleLength;
        if (symbolStart + 2 > tail.Length) return false;
        int nameLength = tail[symbolStart + 1];
        if (nameLength < 2 || nameLength > 64) return false;
        if (symbolStart + 1 + nameLength >= tail.Length) return false;
        return tail[symbolStart + 1 + nameLength] == 0;
    }

    private static bool TryReadStructure(byte[] raw, out Structure structure)
    {
        structure = default;
        if (raw.Length < HeaderSize) return false;
        if (!LooksLikeHeader(raw.AsSpan(0, HeaderSize), raw.Length, out int metadataOffset)) return false;
        int titleLength = raw[metadataOffset + 10];
        if (titleLength < 2) return false;
        long symbolCountOffset = metadataOffset + 11L + titleLength;
        if (symbolCountOffset + 2 > raw.Length) return false;
        if (raw[metadataOffset + 10 + titleLength] != 0) return false;
        int symbolCount = U16(raw, (int)symbolCountOffset);
        if (symbolCount == 0 || symbolCount > 8192) return false;
        int pos = (int)symbolCountOffset + 2;
        for (int i = 0; i < symbolCount; i++)
        {
            if (pos + 2 > raw.Length) return false;
            int argCount = raw[pos];
            int nameLength = raw[pos + 1];
            if (argCount > 32 || nameLength < 2 || nameLength > 64) return false;
            int nul = pos + 1 + nameLength;
            if (nul >= raw.Length || raw[nul] != 0) return false;
            string name;
            try { name = Encoding.ASCII.GetString(raw, pos + 2, nameLength - 1); }
            catch (ArgumentException) { return false; }
            foreach (char c in name)
                if (c < 0x20 || c > 0x7E) return false;
            pos += 2 + nameLength;
        }
        structure = new Structure(metadataOffset, titleLength, symbolCount, pos);
        return true;
    }

    private static void CollectCandidates(
        byte[] raw,
        int start,
        int end,
        List<Candidate> candidates,
        OperationContext context)
    {
        end = Math.Min(end, raw.Length);
        for (int i = Math.Max(start, 0); i + 2 < end; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (raw[i] != 0x0E) continue;
            int spanLength = raw[i + 1];
            if (spanLength < 2) continue;
            int nul = i + 1 + spanLength;
            if (nul >= end || raw[nul] != 0) continue;
            int textStart = i + 2;
            int textLength = spanLength - 1;
            if (textLength <= 0) continue;
            if (raw.AsSpan(textStart, textLength).IndexOf((byte)0) >= 0) continue;
            candidates.Add(new Candidate(i, textStart, textLength));
        }
    }

    private static Encoding DetectEncoding(byte[] raw, List<Candidate> candidates)
    {
        Encoding? best = null;
        long bestRank = long.MinValue;
        foreach (Encoding encoding in new[] { Binary.Utf8, Binary.Sjis, Binary.Gbk, Binary.Gb18030 })
        {
            long rank = 0;
            bool accepted = false;
            foreach (Candidate candidate in candidates)
            {
                if (!TryDecode(raw, candidate, encoding, out string text)) continue;
                accepted = true;
                rank += Score(text) + 8L * CountKana(text);
            }
            if (accepted && rank > bestRank)
            {
                best = encoding;
                bestRank = rank;
            }
        }
        return best ?? Binary.Sjis;
    }

    private static bool TryDecode(byte[] raw, Candidate candidate, Encoding encoding, out string text)
    {
        try
        {
            text = encoding.GetString(raw, candidate.Start, candidate.Length);
        }
        catch (DecoderFallbackException)
        {
            text = string.Empty;
            return false;
        }
        foreach (char c in text)
        {
            if (c == 0x7F || (c < 0x20 && c is not ('\r' or '\n' or '\t')))
            {
                text = string.Empty;
                return false;
            }
        }
        return true;
    }

    private static string DecodeString(byte[] raw, int start, int length)
    {
        int end = start;
        int limit = Math.Min(raw.Length, start + length);
        while (end < limit && raw[end] != 0) end++;
        return end == start ? string.Empty : ScenarioText.Decode(raw.AsSpan(start, end - start));
    }

    private static string? DecodeCandidate(byte[] raw, Candidate candidate, Encoding global)
    {
        string? best = null;
        int bestScore = int.MinValue;
        foreach (Encoding encoding in new[] { global, Binary.Sjis, Binary.Gbk, Binary.Gb18030 })
        {
            if (!TryDecode(raw, candidate, encoding, out string text)) continue;
            if (encoding == global)
            {
                if (best is null)
                {
                    best = text;
                    bestScore = Score(text) + 8 * CountKana(text);
                }
                continue;
            }
            if (best is null)
            {
                int rank = Score(text) + 8 * CountKana(text);
                if (rank > bestScore) { best = text; bestScore = rank; }
                continue;
            }
            // Some translations leave a handful of original CP932 strings in a GBK script.
            // Re-decode those only when the alternative clearly restores Japanese kana.
            int kana = CountKana(text);
            if (kana >= 2 && kana > CountKana(best) && Score(text) > Score(best))
            {
                best = text;
                bestScore = Score(text) + 8 * kana;
            }
        }
        return best;
    }

    private static int Score(string value)
    {
        int score = 0;
        foreach (char c in value)
        {
            if (c < 0x7F)
            {
                score += c >= 0x20 ? 1 : -20;
            }
            else if (c is >= '\u3040' and <= '\u30FF')
            {
                score += 4;
            }
            else if (c is >= '\u4E00' and <= '\u9FFF')
            {
                score += 2;
            }
            else if (c is >= '\u2000' and <= '\u206F' or >= '\u3000' and <= '\u303F'
                or >= '\uFF01' and <= '\uFF60')
            {
                score += 2;
            }
            else if (c is >= '\uFF61' and <= '\uFF9F')
            {
                score -= 4;
            }
            else if (c is >= '\u0370' and <= '\u04FF' or >= '\uE000' and <= '\uF8FF')
            {
                score -= 4;
            }
            else if (c is >= '\u3400' and <= '\u4DBF')
            {
                score += 1;
            }
        }
        return score;
    }

    private static int CountKana(string value)
    {
        int count = 0;
        foreach (char c in value)
            if (c is >= '\u3040' and <= '\u30FF') count++;
        return count;
    }

    private static string Escape(string value) =>
        value.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\\n").Replace("\t", "\\t");
}
