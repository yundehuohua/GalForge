using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>
/// Decodes CatSystem2 CatScene compressed scenario containers (".cst").
/// The outer file is a zlib stream; the inflated data holds a small bytecode
/// area, a table of offsets into the string area, and typed NUL-terminated
/// entries (script commands, dialogue text and speaker names).
/// </summary>
public sealed class CatSceneTextDecoder()
    : ClassicFormat("text.catsystem2.cst", "CatSystem2 CatScene script", "CatSystem2", ".cst"), ITextDecoder
{
    private const int FileHeaderSize = 16;
    private const int ScriptHeaderSize = 16;
    private const int TypeCommand = 0x3001;
    private const int TypeText = 0x2001;
    private const int TypeName = 0x2101;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < FileHeaderSize + 6 || limits.MaxProbeBytes < FileHeaderSize) return false;
        Span<byte> header = stackalloc byte[FileHeaderSize];
        s.ReadExactlyAt(0, header);
        if (!header[..8].SequenceEqual("CatScene"u8)) return false;
        uint compressed = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
        uint decompressed = BinaryPrimitives.ReadUInt32LittleEndian(header[12..]);
        if (compressed < 2 || compressed > s.Length - FileHeaderSize || decompressed < ScriptHeaderSize)
            return false;
        // CatScene payloads are raw zlib streams. Checking the CMF byte filters
        // out files that merely share the signature prefix.
        return s.ReadUInt8(FileHeaderSize) is 0x08 or 0x18 or 0x28 or 0x38 or 0x48 or 0x58 or 0x68 or 0x78;
    }

    public ValueTask<Result<DecodedText>> DecodeAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Not a CatSystem2 CatScene script.");
            long maxBytes = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
            if (source.Length > maxBytes + FileHeaderSize)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "CatScene script exceeds the decode budget.");

            Span<byte> fileHeader = stackalloc byte[FileHeaderSize];
            source.ReadExactlyAt(0, fileHeader);
            int compressedSize = Size(BinaryPrimitives.ReadUInt32LittleEndian(fileHeader[8..]), maxBytes);
            int decompressedSize = Size(BinaryPrimitives.ReadUInt32LittleEndian(fileHeader[12..]), maxBytes);
            byte[] packed = Bytes(source, FileHeaderSize, compressedSize, maxBytes, context.CancellationToken);
            byte[] data = Inflate(packed, decompressedSize, maxBytes);
            Require(data.Length == decompressedSize && data.Length >= ScriptHeaderSize,
                "CatScene decompressed size mismatch.");

            int scriptLength = Size(U32(data, 0), maxBytes);
            int offsetTable = Size(U32(data, 8), maxBytes);
            int stringTable = Size(U32(data, 12), maxBytes);
            Require((long)scriptLength + ScriptHeaderSize == data.Length, "CatScene payload length mismatch.");
            Require(offsetTable >= 0 && stringTable >= offsetTable && stringTable <= scriptLength,
                "CatScene table offsets are outside the payload.");
            Require((stringTable - offsetTable) % 4 == 0, "CatScene offset table is misaligned.");
            int entryCount = Size((stringTable - offsetTable) / 4, context.Limits.MaxEntryCount);

            long offsetsStart = ScriptHeaderSize + offsetTable;
            long stringsStart = ScriptHeaderSize + stringTable;
            long stringsLength = data.Length - stringsStart;
            Require(stringsLength >= 0, "CatScene string area is missing.");

            var builder = new StringBuilder();
            builder.Append("# CatSystem2 CatScene script — ")
                .Append(entryCount.ToString(CultureInfo.InvariantCulture)).AppendLine(" entries");
            int commands = 0, texts = 0, names = 0, other = 0;
            for (int i = 0; i < entryCount; i++)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                uint relative = U32(data, (int)offsetsStart + i * 4);
                Require(relative <= stringsLength, "CatScene string offset outside the string area.");
                long start = stringsStart + relative;
                builder.Append(i.ToString("D4", CultureInfo.InvariantCulture)).Append('\t');
                if (start == data.Length)
                {
                    builder.AppendLine("EMPTY");
                    other++;
                    continue;
                }

                Require(start + 2 <= data.Length, "Truncated CatScene string entry.");
                int type = U16(data, (int)start);
                int contentStart = (int)start + 2;
                int available = data.Length - contentStart;
                int nul = data.AsSpan(contentStart, available).IndexOf((byte)0);
                int length = nul >= 0 ? nul : available;
                string content = ScenarioText.Decode(data.AsSpan(contentStart, length));
                string label = type switch
                {
                    TypeCommand => "CMD",
                    TypeText => "TEXT",
                    TypeName => "NAME",
                    _ => "0x" + type.ToString("X4", CultureInfo.InvariantCulture)
                };
                switch (type)
                {
                    case TypeCommand: commands++; break;
                    case TypeText: texts++; break;
                    case TypeName: names++; break;
                    default: other++; break;
                }
                builder.Append(label);
                if (content.Length > 0)
                    builder.Append('\t').Append(Escape(content));
                builder.AppendLine();
            }

            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["catsystem.kind"] = "script",
                ["catsystem.entries"] = entryCount.ToString(CultureInfo.InvariantCulture),
                ["catsystem.commands"] = commands.ToString(CultureInfo.InvariantCulture),
                ["catsystem.texts"] = texts.ToString(CultureInfo.InvariantCulture),
                ["catsystem.names"] = names.ToString(CultureInfo.InvariantCulture),
                ["catsystem.compressedBytes"] = compressedSize.ToString(CultureInfo.InvariantCulture),
                ["catsystem.detail"] =
                    $"场景脚本 {entryCount} 条目（{commands} 指令 / {texts} 文本 / {names} 名称）"
            };
            return ValueTask.FromResult(Result<DecodedText>.Ok(new DecodedText(
                builder.ToString(), FormatId, "CatSystem2 CatScene 场景脚本", ".txt", null, metadata)));
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<DecodedText>(e, virtualName));
        }
    }

    internal static string Escape(string value) =>
        value.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");
}
