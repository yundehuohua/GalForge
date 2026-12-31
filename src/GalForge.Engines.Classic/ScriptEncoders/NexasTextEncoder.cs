using GalForge.Infrastructure.Security;
using static GalForge.Engines.Classic.ScriptEncoding;

namespace GalForge.Engines.Classic;

public sealed class NexasTextEncoder : ITextEncoder
{
    public string FormatId => "text.nexas.bin";
    public string DisplayName => "NeXAS scenario script";
    public string EngineFamily => "NeXAS";
    public string DefaultExtension => ".bin";
    public IReadOnlyList<string> SupportedExtensions => [".bin"];
    public bool RequiresOriginalTemplate => true;
    public bool SupportsCompression => false;
    public IReadOnlyList<string> SupportedVariants => ["auto", "pool-a", "pool-b", "inline-c"];
    public IReadOnlyList<string> SupportedEncodings => ["shift_jis", "gbk", "utf-8"];

    public ValueTask<Result<byte[]>> EncodeAsync(string scriptText, ReadOnlyMemory<byte>? originalTemplate,
        ScriptEncodeOptions options, OperationContext context) =>
        Run(this, scriptText, originalTemplate, options, context,
            (variant, encoding) =>
            {
                var raw = originalTemplate.GetValueOrDefault().Span;
                var layout = Identify(raw, context);
                if (variant != "auto" && layout.Variant != variant)
                    throw Unsupported("Selected NeXAS layout does not match the template.");
                var edits = new Dictionary<int, string>();
                var rows = Rows(scriptText, context, out bool escaped);
                foreach (string row in rows)
                {
                    var (offset, kind, value) = OffsetRow(row);
                    Require(kind is "LABEL" or "TEXT" && edits.TryAdd(offset, value), "Invalid or duplicate NeXAS entry.");
                }
                var table = options.ExtraOptions?.TryGetValue("chs_tbl", out string? path) == true
                    ? new ChsTable(path) : null;
                var patch = new Patch(edits, escaped, encoding, table, context);
                byte[] result = layout.Variant == "inline-c"
                    ? patch.Inline(raw, layout.Start)
                    : patch.Pool(raw, layout.Start, layout.Count);
                Require(edits.Count == 0, "NeXAS text offsets do not match the original template.");
                return result;
            });

    private static FormatFailure Unsupported(string message) => new(DiagnosticCode.UnsupportedVariant, message);

    private static (string Variant, int Start, int Count) Identify(ReadOnlySpan<byte> raw, OperationContext context)
    {
        Require(raw.Length >= 24, "Truncated NeXAS header.");
        int max = Math.Min(1_000_000, context.Limits.MaxEntryCount);
        uint first = U32(raw, 0);
        long start = 16L + 4L * U32(raw, 8);
        if (first == 0 && U32(raw, 4) <= 3 && U32(raw, 8) > 0 && U32(raw, 12) > 0 &&
            start + U32(raw, 12) == raw.Length)
            return ("inline-c", (int)start, Size(U32(raw, 8), max));

        int prefix = first == 4 && U32(raw, 12) == 14 ? 32 : 0;
        if (raw.Length >= prefix + 28 && U32(raw, prefix) == 0 &&
            (U32(raw, prefix + 8) == 27 || U32(raw, prefix + 16) == 27 || U32(raw, prefix + 24) == 27))
        {
            uint words = U32(raw, prefix + 4);
            long pool = prefix + 12L + 8L * words;
            if (pool <= raw.Length && U32(raw, (int)pool - 8) == 0)
            {
                uint count = U32(raw, (int)pool - 4);
                if (count > 0 && count <= words && pool + count <= raw.Length)
                    return ("pool-a", (int)pool, Size(count, max));
            }
        }
        long legacy = 8L + 8L * first;
        if (first > 0 && legacy <= raw.Length)
        {
            uint count = U32(raw, (int)legacy - 4);
            if (count > 0 && count <= first && legacy + count <= raw.Length)
                return ("pool-b", (int)legacy, Size(count, max));
        }
        throw Unsupported("Unrecognized NeXAS template layout.");
    }

    private sealed class Patch(Dictionary<int, string> edits, bool escaped, Encoding encoding, ChsTable? table, OperationContext context)
    {
        private byte[] Replace(int offset, ReadOnlySpan<byte> original)
        {
            if (original.IsEmpty) return [];
            if (!edits.Remove(offset, out string? value))
                throw new InvalidDataException($"Missing NeXAS entry at 0x{offset:X8}.");
            string previous = table is null ? ScenarioText.Decode(original) : ScenarioText.DecodeMapped(original, table.Data);
            if ((escaped ? Escape(previous) : LegacyEscape(previous)) == value)
                return original.ToArray();
            string plain = ParseEdit(value, escaped);
            return table is null ? encoding.GetBytes(plain) : table.Encode(plain);
        }

        internal byte[] Pool(ReadOnlySpan<byte> raw, int start, int count)
        {
            using var output = new MemoryStream();
            output.Write(raw[..start]);
            int pos = start;
            for (int i = 0; i < count; i++)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                int length = raw[pos..].IndexOf((byte)0);
                Require(length >= 0, "Unterminated NeXAS pool entry.");
                byte[] bytes = Replace(pos, raw.Slice(pos, length));
                Size(output.Length + bytes.Length + 1, Budget(context));
                output.Write(bytes);
                output.WriteByte(0);
                pos += length + 1;
            }
            Size(output.Length + raw.Length - pos, Budget(context));
            output.Write(raw[pos..]); // Debug symbols are outside the declared string count.
            return output.ToArray();
        }

        internal byte[] Inline(ReadOnlySpan<byte> raw, int start)
        {
            using var output = new MemoryStream();
            output.Write(raw[..start]);
            var boundaries = new Dictionary<int, int>();
            int pos = start;
            bool resized = false, opaque = false;
            while (pos < raw.Length)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                Size(boundaries.Count + 1, context.Limits.MaxEntryCount);
                boundaries.Add(pos - start, (int)output.Length - start);
                Require(raw.Length - pos >= 6, "Truncated NeXAS instruction.");
                int op = U16(raw, pos);
                uint arg = U32(raw, pos + 2);
                output.Write(raw.Slice(pos, 6));
                pos += 6;
                if (op != 0x0B)
                {
                    // Only the known zero-operand marker and terminal sentinel are safe across a size change.
                    if (!(op == 0x0C && arg == 0 || op == 0x08 && arg == uint.MaxValue)) opaque = true;
                    continue;
                }
                Bounds(pos, arg, raw.Length);
                if (arg == 0) continue;
                var field = raw.Slice(pos, (int)arg);
                int nul = field.IndexOf((byte)0);
                if (nul != field.Length - 1) throw Unsupported("Unknown NeXAS inline string padding.");
                byte[] bytes = Replace(pos, field[..nul]);
                resized |= bytes.Length != nul;
                Size(output.Length + bytes.Length + 1, Budget(context));
                Put(output.GetBuffer(), (int)output.Length - 4, bytes.Length + 1);
                output.Write(bytes);
                output.WriteByte(0);
                pos += (int)arg;
            }
            if (resized && opaque) throw Unsupported("Cannot safely relocate unidentified NeXAS instruction operands.");
            boundaries.Add(raw.Length - start, (int)output.Length - start);
            for (int p = 16; p < start; p += 4)
            {
                int old = I32(raw, p);
                if (old == -1) continue;
                if (!boundaries.TryGetValue(old, out int target))
                    throw Unsupported("NeXAS offset table points outside an instruction boundary.");
                Put(output.GetBuffer(), p, target);
            }
            Put(output.GetBuffer(), 12, (int)output.Length - start);
            return output.ToArray();
        }
    }

    private sealed class ChsTable
    {
        internal byte[] Data { get; } = new byte[122880];
        private readonly Dictionary<int, ushort> _reverse = new();

        internal ChsTable(string path)
        {
            var check = SafePathValidator.ValidateRootPath(path);
            if (!check.IsSuccess) throw new FormatFailure(check.Error!.Code, check.Error.Message);
            using var stream = File.OpenRead(check.Value);
            Require(stream.Length == Data.Length, "Expected a 122880-byte CHS.TBL.");
            stream.ReadExactly(Data);
            for (int i = 0x8000; i < Data.Length / 2; i++)
            {
                int mapped = U16(Data, i * 2);
                if ((i & 255) != 0 && mapped != 0) _reverse.TryAdd(mapped, (ushort)i);
            }
        }

        internal byte[] Encode(string text)
        {
            byte[] bytes = Gbk.GetBytes(text);
            for (int i = 0; i < bytes.Length; i++)
            {
                if (bytes[i] < 0x80) continue;
                Require(i + 1 < bytes.Length && bytes[i] != 0x80, "Unsupported single-byte GBK character.");
                int value = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(i));
                if (_reverse.TryGetValue(value, out ushort index))
                    BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(i), index);
                else if (value < Data.Length / 2 && U16(Data, value * 2) != 0)
                    throw Unsupported($"CHS.TBL has no reverse mapping for GBK 0x{value:X4}.");
                i++;
            }
            return bytes;
        }
    }
}
