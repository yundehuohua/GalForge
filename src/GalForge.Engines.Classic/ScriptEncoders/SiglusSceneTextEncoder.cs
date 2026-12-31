using System.Globalization;
using static GalForge.Engines.Classic.ScriptEncoding;

namespace GalForge.Engines.Classic;

public sealed class SiglusSceneTextEncoder : ITextEncoder
{
    public string FormatId => "text.siglus.ss";
    public string DisplayName => "Siglus Scene script";
    public string EngineFamily => "SiglusEngine";
    public string DefaultExtension => ".ss";
    public IReadOnlyList<string> SupportedExtensions => [".ss"];
    public bool RequiresOriginalTemplate => true;
    public bool SupportsCompression => false;
    public IReadOnlyList<string> SupportedVariants => ["auto", "xored", "plain"];
    public IReadOnlyList<string> SupportedEncodings => ["utf-16le"];

    public ValueTask<Result<byte[]>> EncodeAsync(string scriptText, ReadOnlyMemory<byte>? originalTemplate,
        ScriptEncodeOptions options, OperationContext context) =>
        Run(this, scriptText, originalTemplate, options, context,
            (variant, _) => Encode(scriptText, originalTemplate.GetValueOrDefault().Span, variant, context));

    private static byte[] Encode(string text, ReadOnlySpan<byte> raw, string variant, OperationContext context)
    {
        const int index = 132;
        Require(raw.Length >= index && U32(raw, 0) == index && U32(raw, 12) == index &&
            U32(raw, 16) == U32(raw, 24) && U32(raw, 16) > 0, "Invalid Siglus Scene header.");
        int count = Size(U32(raw, 16), context.Limits.MaxEntryCount);
        int list = I32(raw, 20);
        long indexEnd = index + count * 8L;
        Require(list >= indexEnd && list <= raw.Length && U32(raw, 4) >= indexEnd && U32(raw, 8) > 0,
            "Invalid Siglus Scene section offsets.");
        Bounds(U32(raw, 4), U32(raw, 8), raw.Length);

        var entries = new (int Start, int Bytes)[count];
        long score = 0, total = 0;
        int end = list;
        for (int i = 0; i < count; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            int p = index + i * 8;
            long start = list + U32(raw, p) * 2L, bytes = U32(raw, p + 4) * 2L;
            Bounds(start, bytes, raw.Length);
            Size(total += bytes, Budget(context));
            entries[i] = ((int)start, (int)bytes);
            end = Math.Max(end, (int)(start + bytes));
            if (i >= 256 || bytes == 0) continue;
            byte[] sample = raw.Slice((int)start, (int)bytes).ToArray();
            score += ToggleAndScoreDifference(sample, i);
        }

        bool sourceXor = score >= 0;
        bool outputXor = variant == "auto" ? sourceXor : variant == "xored";
        var changes = new Dictionary<int, string>();
        int next = 0;
        foreach (string row in Rows(text, context))
        {
            int number;
            string value;
            if (row.StartsWith('['))
            {
                int close = row.IndexOf(']');
                Require(close > 1 && close + 1 < row.Length && row[close + 1] is ' ' or '\t',
                    "Expected [index] followed by a space and text.");
                number = int.Parse(row.AsSpan(1, close - 1), NumberStyles.None, CultureInfo.InvariantCulture);
                value = row[(close + 2)..];
            }
            else
            {
                var (offset, kind, content) = OffsetRow(row);
                while (next < count && entries[next].Bytes == 0) next++;
                Require(next < count && offset == entries[next].Start && kind is "NAME" or "TEXT",
                    "Siglus entry does not match the original offset or order.");
                number = next++;
                value = content;
            }
            Require(number < count && changes.TryAdd(number, value), "Invalid or duplicate Siglus index.");
        }
        // The exported form omits empty strings. Explicit [index] edits may be sparse.
        if (next > 0 || changes.Count == 0)
            Require(entries.Skip(next).All(entry => entry.Bytes == 0), "Missing Siglus entries.");

        // Only reclaim a pool ending at EOF. All following bytecode and tables stay at their original addresses.
        bool hasTail = end != raw.Length || U32(raw, 4) >= list;
        for (int p = 28; p < index; p += 8)
            if (U32(raw, p + 4) != 0 && U32(raw, p) >= list) hasTail = true;
        int newList = hasTail ? raw.Length : list;
        using var output = new MemoryStream();
        output.Write(raw[..newList]);
        Put(output.GetBuffer(), 20, newList);
        long outputScore = 0;
        for (int i = 0; i < count; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var (start, length) = entries[i];
            byte[] bytes = raw.Slice(start, length).ToArray();
            if (sourceXor) Toggle(bytes, i);
            if (changes.TryGetValue(i, out string? value))
            {
                // The decoder leaves backslashes literal. Keep unedited bytes even for ambiguous escapes.
                string old = Wide.GetString(bytes).Replace("\0", "").ReplaceLineEndings("\n")
                    .Replace("\n", "\\n").Replace("\t", "\\t");
                if (old != value) bytes = Wide.GetBytes(Unescape(value));
            }
            if (i < 256 && bytes.Length != 0)
            {
                outputScore += ToggleAndScoreDifference(bytes, i);
                if (!outputXor) Toggle(bytes, i);
            }
            else if (outputXor) Toggle(bytes, i);
            Size(output.Length + bytes.Length, Budget(context));
            int p = index + i * 8;
            Put(output.GetBuffer(), p, ((int)output.Length - newList) / 2);
            Put(output.GetBuffer(), p + 4, bytes.Length / 2);
            output.Write(bytes);
        }
        if (outputXor ? outputScore > 0 : outputScore >= 0)
            context.Diagnostics.Report(DiagnosticMessage.Warn(DiagnosticCode.AmbiguousMatch,
                "Siglus text scoring would detect a different XOR mode after editing. Keep the original template for future edits."));
        return output.ToArray();
    }

    private static long ToggleAndScoreDifference(byte[] sample, int index)
    {
        int plain = ScenarioText.Score(Encoding.Unicode.GetString(sample).Replace("\0", ""));
        Toggle(sample, index);
        return (long)ScenarioText.Score(Encoding.Unicode.GetString(sample).Replace("\0", "")) - plain;
    }

    private static void Toggle(Span<byte> bytes, int index)
    {
        int key = unchecked(0x7087 * index);
        for (int i = 0; i < bytes.Length; i++)
            bytes[i] ^= (byte)(key >> ((i & 1) * 8));
    }
}
