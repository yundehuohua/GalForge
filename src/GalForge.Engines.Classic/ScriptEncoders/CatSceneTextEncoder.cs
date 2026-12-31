using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using static GalForge.Engines.Classic.ScriptEncoding;

namespace GalForge.Engines.Classic;

public sealed class CatSceneTextEncoder : ITextEncoder
{
    public string FormatId => "text.catsystem2.cst";
    public string DisplayName => "CatSystem2 CatScene script";
    public string EngineFamily => "CatSystem2";
    public string DefaultExtension => ".cst";
    public IReadOnlyList<string> SupportedExtensions => [".cst"];
    public bool RequiresOriginalTemplate => false;
    public bool SupportsCompression => true;
    public IReadOnlyList<string> SupportedVariants => ["auto", "cst"];
    public IReadOnlyList<string> SupportedEncodings => ["shift_jis", "gbk", "utf-8"];

    public ValueTask<Result<byte[]>> EncodeAsync(string scriptText, ReadOnlyMemory<byte>? originalTemplate,
        ScriptEncodeOptions options, OperationContext context) =>
        Run(this, scriptText, originalTemplate, options, context,
            (_, encoding) => Encode(scriptText, originalTemplate, encoding, options.Compress, context));

    private static byte[] Encode(string text, ReadOnlyMemory<byte>? template, Encoding encoding,
        bool compress, OperationContext context)
    {
        long budget = Budget(context);
        var rows = Rows(text, context);
        using var body = new MemoryStream();
        if (template is { } original)
        {
            var raw = original.Span;
            Require(raw.Length >= 16 && raw.StartsWith("CatScene"u8), "Invalid CatScene template.");
            Bounds(16, U32(raw, 8), raw.Length);
            // Inflate directly into the reusable body. Only the prefix survives the rebuild.
            var packedBody = original.Slice(16, (int)U32(raw, 8));
            Require(packedBody.Length >= 6, "Truncated CatScene template.");
            using var source = MemoryMarshal.TryGetArray(packedBody, out var segment)
                ? new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false)
                : new MemoryStream(packedBody.ToArray(), writable: false);
            using var inflater = new ZLibStream(source, CompressionMode.Decompress);
            body.SetLength(Size(U32(raw, 12), budget));
            var data = body.GetBuffer().AsSpan(0, (int)body.Length);
            inflater.ReadExactly(data);
            Require(inflater.ReadByte() == -1 && BinaryPrimitives.ReadUInt32BigEndian(packedBody.Span[^4..]) == Adler(data),
                "Invalid CatScene zlib length or checksum.");
            Require(data.Length >= 16 && U32(data, 0) == data.Length - 16 &&
                U32(data, 12) <= data.Length - 16 && U32(data, 8) + 4L * rows.Count == U32(data, 12),
                "CatScene template table or entry count mismatch.");
            body.SetLength(16 + I32(data, 8));
        }
        else body.SetLength(16);

        int offsets = (int)body.Length;
        int strings = Size(offsets + 4L * rows.Count, budget);
        body.SetLength(strings);
        body.Position = strings;
        Put(body.GetBuffer(), 12, strings - 16);
        using var writer = new BinaryWriter(body, encoding, leaveOpen: true);
        var empty = new List<int>();
        for (int i = 0; i < rows.Count; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var fields = Fields(rows[i], i, 3, optionalLast: true);
            int slot = offsets + i * 4;
            if (fields[1] == "EMPTY")
            {
                Require(fields.Length == 2, "EMPTY cannot have a payload.");
                empty.Add(slot);
                continue;
            }
            ushort type = fields[1] switch
            {
                "CMD" => 0x3001, "TEXT" => 0x2001, "NAME" => 0x2101,
                string tag when tag.StartsWith("0x", StringComparison.OrdinalIgnoreCase) =>
                    ushort.Parse(tag.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                _ => throw new InvalidDataException($"Unknown CatScene entry type at {i:D4}.")
            };
            Put(body.GetBuffer(), slot, (int)body.Length - strings);
            writer.Write(type);
            if (fields.Length == 3) writer.Write(encoding.GetBytes(Unescape(fields[2])));
            writer.Write((byte)0);
            Size(body.Length, budget);
        }
        foreach (int slot in empty) Put(body.GetBuffer(), slot, (int)body.Length - strings);
        Put(body.GetBuffer(), 0, (int)body.Length - 16);

        using var packed = new MemoryStream();
        packed.Write("CatScene"u8);
        packed.Write(new byte[8]);
        // The container always requires RFC 1950 framing, including for stored blocks.
        using (var zlib = new ZLibStream(packed, compress ? CompressionLevel.Optimal : CompressionLevel.NoCompression, true))
        {
            for (int pos = 0; pos < body.Length; pos += 65536)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                zlib.Write(body.GetBuffer(), pos, Math.Min(65536, (int)body.Length - pos));
            }
        }
        Put(packed.GetBuffer(), 8, (int)packed.Length - 16);
        Put(packed.GetBuffer(), 12, (int)body.Length);
        return packed.ToArray();
    }
}
