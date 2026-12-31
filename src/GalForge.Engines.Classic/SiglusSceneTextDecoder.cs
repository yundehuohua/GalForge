using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>
/// Decodes SiglusEngine compiled scene scripts (<c>.ss</c>). The payload starts
/// with a 132-byte table of 33 little-endian u32 offsets/counts, followed by a
/// UTF-16LE string index and string payload. Each string is XOR-obfuscated with
/// a repeating 16-bit key derived from its index (<c>0x7087 * index</c>); some
/// engine revisions leave the strings unencoded. The script bytecode follows
/// the string table and refers to these strings by index.
/// </summary>
public sealed class SiglusSceneTextDecoder()
    : ClassicFormat("text.siglus.ss", "Siglus Scene script", "SiglusEngine", ".ss"), ITextDecoder
{
    private const int HeaderSize = 132;
    private const int HeaderWords = 33;
    private const int StringXorMultiplier = 0x7087;

    private readonly record struct Structure(
        int StringIndexOffset,
        int StringCount,
        int StringListOffset,
        int ScnOffset,
        int ScnSize,
        int NameOffset,
        int NameCount);

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < HeaderSize || limits.MaxProbeBytes < HeaderSize) return false;
        Span<byte> head = stackalloc byte[HeaderSize];
        if (s.ReadAt(0, head) < head.Length) return false;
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
            Require(Matches(virtualName, source, context.Limits), "Not a Siglus Scene script.");
            long maxBytes = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
            if (source.Length > maxBytes)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Siglus Scene script exceeds the decode budget.");

            byte[] raw = source.ReadBytesAt(0, (int)source.Length);
            Require(TryReadHeader(raw, raw.Length, context.Limits, out Structure structure), "Invalid Siglus Scene header.");

            var pairs = new List<(int Offset, int Length)>(structure.StringCount);
            long regionChars = (raw.Length - structure.StringListOffset) / 2;
            for (int i = 0; i < structure.StringCount; i++)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                int p = structure.StringIndexOffset + i * 8;
                long offset = U32(raw, p);
                long length = U32(raw, p + 4);
                Require(offset + length <= regionChars, "Invalid Siglus Scene string range.");
                pairs.Add(((int)offset, (int)length));
            }

            int multiplier = DetectMultiplier(raw, structure, pairs);
            var strings = DecodeStrings(raw, structure, pairs, multiplier);
            var names = ReadNameIndices(raw, structure);

            var builder = new StringBuilder();
            builder.Append("# Siglus Scene script — ")
                .Append(structure.StringCount.ToString(CultureInfo.InvariantCulture))
                .Append(" strings, ")
                .Append(names.Count.ToString(CultureInfo.InvariantCulture))
                .Append(" names, scn ")
                .Append(structure.ScnSize.ToString(CultureInfo.InvariantCulture)).AppendLine(" bytes");
            for (int i = 0; i < strings.Count; i++)
            {
                string text = strings[i];
                if (text.Length == 0) continue;
                int offset = structure.StringListOffset + pairs[i].Offset * 2;
                builder.Append(offset.ToString("X8", CultureInfo.InvariantCulture))
                    .Append(names.Contains(i) ? "\tNAME\t" : "\tTEXT\t")
                    .AppendLine(Escape(text));
            }

            string multiplierText = multiplier == 0
                ? "none"
                : "0x" + multiplier.ToString("X4", CultureInfo.InvariantCulture);
            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["siglus.ss.strings"] = structure.StringCount.ToString(CultureInfo.InvariantCulture),
                ["siglus.ss.names"] = names.Count.ToString(CultureInfo.InvariantCulture),
                ["siglus.ss.scnBytes"] = structure.ScnSize.ToString(CultureInfo.InvariantCulture),
                ["siglus.ss.stringXor"] = multiplierText,
                ["siglus.ss.detail"] =
                    $"Siglus Scene 场景脚本（{strings.Count(s => s.Length > 0).ToString(CultureInfo.InvariantCulture)} 条字符串，{names.Count.ToString(CultureInfo.InvariantCulture)} 个角色名）"
            };
            return ValueTask.FromResult(Result<DecodedText>.Ok(new DecodedText(
                builder.ToString(), FormatId, "Siglus Scene 场景脚本", ".txt", null, metadata)));
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<DecodedText>(e, virtualName));
        }
    }

    private static bool TryReadHeader(
        ReadOnlySpan<byte> head,
        long totalLength,
        ResourceLimits limits,
        out Structure structure)
    {
        structure = default;
        if (head.Length < HeaderSize) return false;
        if (U32(head, 0) != HeaderSize) return false;
        long scnOffset = U32(head, 4);
        long scnSize = U32(head, 8);
        long indexOffset = U32(head, 12);
        long indexCount = U32(head, 16);
        long listOffset = U32(head, 20);
        long stringCount = U32(head, 24);
        if (indexOffset != HeaderSize || indexCount != stringCount || stringCount <= 0) return false;
        if (stringCount > limits.MaxEntryCount || stringCount > int.MaxValue / 8) return false;
        if (listOffset < indexOffset + stringCount * 8 || listOffset > totalLength) return false;
        if (scnOffset < HeaderSize || scnOffset > totalLength || scnSize <= 0) return false;
        if (scnSize > totalLength - scnOffset) return false;

        long nameOffset = U32(head, 29 * 4);
        long nameCount = U32(head, 30 * 4);
        if (nameCount > limits.MaxEntryCount || nameOffset > totalLength ||
            nameCount * 4 > totalLength - nameOffset)
        {
            nameOffset = 0;
            nameCount = 0;
        }

        structure = new Structure(
            (int)indexOffset,
            (int)stringCount,
            (int)listOffset,
            (int)scnOffset,
            (int)scnSize,
            (int)nameOffset,
            (int)nameCount);
        return true;
    }

    private static int DetectMultiplier(
        byte[] raw,
        Structure structure,
        List<(int Offset, int Length)> pairs)
    {
        long encoded = 0, plain = 0;
        int sample = Math.Min(pairs.Count, 256);
        for (int i = 0; i < sample; i++)
        {
            string withXor = ReadString(raw, structure, pairs[i], StringXorMultiplier, i);
            string withoutXor = ReadString(raw, structure, pairs[i], 0, i);
            encoded += ScenarioText.Score(withXor);
            plain += ScenarioText.Score(withoutXor);
        }
        return encoded >= plain ? StringXorMultiplier : 0;
    }

    private static List<string> DecodeStrings(
        byte[] raw,
        Structure structure,
        List<(int Offset, int Length)> pairs,
        int multiplier)
    {
        var result = new List<string>(pairs.Count);
        for (int i = 0; i < pairs.Count; i++)
            result.Add(ReadString(raw, structure, pairs[i], multiplier, i));
        return result;
    }

    private static string ReadString(
        byte[] raw,
        Structure structure,
        (int Offset, int Length) pair,
        int multiplier,
        int index)
    {
        if (pair.Length <= 0) return string.Empty;
        int start = structure.StringListOffset + pair.Offset * 2;
        byte[] bytes = raw.AsSpan(start, pair.Length * 2).ToArray();
        int key = multiplier == 0 ? 0 : multiplier * index & 0xFFFF;
        if (key != 0)
        {
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] ^= (byte)(key >> ((i & 1) * 8));
        }
        string value;
        try
        {
            value = new UnicodeEncoding(false, false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            value = Encoding.Unicode.GetString(bytes);
        }
        return value.Replace("\0", string.Empty);
    }

    private static HashSet<int> ReadNameIndices(byte[] raw, Structure structure)
    {
        var names = new HashSet<int>();
        if (structure.NameCount <= 0 || structure.NameOffset <= 0) return names;
        int limit = structure.NameOffset + structure.NameCount * 4;
        if (limit > raw.Length) return names;
        for (int i = 0; i < structure.NameCount; i++)
        {
            uint value = U32(raw, structure.NameOffset + i * 4);
            if (value < (uint)structure.StringCount) names.Add((int)value);
        }
        return names;
    }

    private static string Escape(string value) =>
        value.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\\n").Replace("\t", "\\t");
}
