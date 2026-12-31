using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>
/// Decodes Circus MES compiled scenario scripts. The container stores a label
/// table followed by a version word and a token stream. Only the "encstr"
/// token family is obfuscated (byte-wise +0x20); dialogue strings in a small
/// set of opcodes are stored as plaintext C strings. Supported layouts and
/// versions were validated against the ffexs/ds/dsif/tmpl releases.
/// </summary>
public sealed class MesTextDecoder()
    : ClassicFormat("text.circus.mes", "Circus MES script", "Circus", ".mes"), ITextDecoder
{
    private readonly record struct Section(byte Begin, byte End)
    {
        public bool Contains(byte value) => value >= Begin && value <= End;
    }

    private sealed record VersionInfo(
        ushort Version,
        bool Offset2,
        Section U8X2,
        Section U8Str,
        Section Str,
        Section EncStr,
        Section U16X4,
        byte EncKey,
        byte[] OpStrings);

    private static readonly VersionInfo[] Versions =
    [
        new(0x7B6B, false,
            new(0x00, 0x28), new(0x29, 0x2E), new(0x2F, 0x4B), new(0x4C, 0x4F), new(0x50, 0xFF),
            0x20, [0x35, 0x43, 0x45]),
        new(0x9F9A, true,
            new(0x00, 0x38), new(0x39, 0x4A), new(0x41, 0x5E), new(0x5F, 0x62), new(0x63, 0xFF),
            0x20, [0x54]),
        new(0xA1A1, true,
            new(0x00, 0x39), new(0x3A, 0x42), new(0x43, 0x60), new(0x61, 0x64), new(0x65, 0xFF),
            0x20, [0x56]),
        new(0xA6B4, true,
            new(0x00, 0x3B), new(0x3A, 0x46), new(0x46, 0x67), new(0x68, 0x6E), new(0x6D, 0xFF),
            0x20, [0x5C])
    ];

    private enum TokenKind
    {
        U8X2,
        U8Str,
        Str,
        EncStr,
        U16X4
    }

    private readonly record struct Header(
        VersionInfo Info,
        bool Offset2,
        int Labels,
        long Base,
        int Start);

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 12 || limits.MaxProbeBytes < 8) return false;
        return TryReadHeader(s, limits, out _);
    }

    public ValueTask<Result<DecodedText>> DecodeAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Not a Circus MES script.");
            long maxBytes = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
            if (source.Length > maxBytes)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Circus MES script exceeds the decode budget.");

            Require(TryReadHeader(source, context.Limits, out Header header), "Invalid Circus MES header.");
            byte[] raw = source.ReadBytesAt(0, (int)source.Length);
            Require(header.Start >= 0 && header.Start < raw.Length, "Circus MES token stream is empty.");

            var builder = new StringBuilder();
            var entries = new List<(int Offset, string Label, string Text)>();
            int tokenCount = 0;
            int pos = header.Start;
            while (pos < raw.Length)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                int start = pos;
                byte op = raw[pos];
                TokenKind kind;
                int length;
                int textOffset;
                int textLength;
                if (header.Info.U8X2.Contains(op))
                {
                    kind = TokenKind.U8X2;
                    length = 3;
                    textOffset = textLength = 0;
                }
                else if (header.Info.U8Str.Contains(op))
                {
                    Require(pos + 2 < raw.Length, "Truncated Circus MES uint8str token.");
                    int nul = raw.AsSpan(pos + 2).IndexOf((byte)0);
                    Require(nul >= 0, "Unterminated Circus MES uint8str token.");
                    kind = TokenKind.U8Str;
                    length = 2 + nul + 1;
                    textOffset = textLength = 0;
                }
                else if (header.Info.Str.Contains(op))
                {
                    Require(pos + 1 < raw.Length, "Truncated Circus MES string token.");
                    int nul = raw.AsSpan(pos + 1).IndexOf((byte)0);
                    Require(nul >= 0, "Unterminated Circus MES string token.");
                    kind = TokenKind.Str;
                    length = 1 + nul + 1;
                    textOffset = pos + 1;
                    textLength = nul;
                }
                else if (header.Info.EncStr.Contains(op))
                {
                    Require(pos + 1 < raw.Length, "Truncated Circus MES encstr token.");
                    int nul = raw.AsSpan(pos + 1).IndexOf((byte)0);
                    Require(nul >= 0, "Unterminated Circus MES encstr token.");
                    kind = TokenKind.EncStr;
                    length = 1 + nul + 1;
                    textOffset = pos + 1;
                    textLength = nul;
                }
                else if (header.Info.U16X4.Contains(op))
                {
                    kind = TokenKind.U16X4;
                    length = 9;
                    textOffset = textLength = 0;
                }
                else
                {
                    throw new InvalidDataException(
                        $"Unknown Circus MES opcode 0x{op:X2} at 0x{start:X}.");
                }

                Require(length > 0 && start + length <= raw.Length, "Circus MES token exceeds the file.");
                pos += length;
                tokenCount++;

                if (kind == TokenKind.EncStr)
                {
                    byte[] decoded = new byte[textLength];
                    for (int i = 0; i < textLength; i++)
                        decoded[i] = unchecked((byte)(raw[textOffset + i] + header.Info.EncKey));
                    entries.Add((start, "ENC", ScenarioText.Decode(decoded)));
                }
                else if (kind == TokenKind.Str && op != 0x00 && header.Info.OpStrings.Contains(op))
                {
                    entries.Add((start, "STR", ScenarioText.Decode(raw.AsSpan(textOffset, textLength))));
                }
            }

            string versionText = "0x" + header.Info.Version.ToString("X4", CultureInfo.InvariantCulture);
            string layoutText = header.Offset2 ? "offset2" : "offset1";
            builder.Append("# Circus MES script — version ")
                .Append(versionText).Append(" (").Append(layoutText).Append(") — ")
                .Append(header.Labels.ToString(CultureInfo.InvariantCulture)).Append(" labels, ")
                .Append(tokenCount.ToString(CultureInfo.InvariantCulture)).Append(" tokens, ")
                .Append(entries.Count.ToString(CultureInfo.InvariantCulture)).AppendLine(" text strings");
            foreach (var entry in entries)
            {
                builder.Append(entry.Offset.ToString("X8", CultureInfo.InvariantCulture)).Append('\t')
                    .Append(entry.Label).Append('\t')
                    .AppendLine(Escape(entry.Text));
            }

            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["circus.mes.version"] = versionText,
                ["circus.mes.layout"] = layoutText,
                ["circus.mes.labels"] = header.Labels.ToString(CultureInfo.InvariantCulture),
                ["circus.mes.tokens"] = tokenCount.ToString(CultureInfo.InvariantCulture),
                ["circus.mes.texts"] = entries.Count.ToString(CultureInfo.InvariantCulture),
                ["circus.mes.detail"] =
                    $"Circus MES 脚本（{versionText}，{layoutText}）：{tokenCount} 个标记 / {entries.Count} 条文本"
            };
            return ValueTask.FromResult(Result<DecodedText>.Ok(new DecodedText(
                builder.ToString(), FormatId, "Circus MES 脚本", ".txt", null, metadata)));
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<DecodedText>(e, virtualName));
        }
    }

    private static bool TryReadHeader(IBinarySource s, ResourceLimits limits, out Header header)
    {
        header = default;
        if (s.Length < 8) return false;
        uint count = s.ReadUInt32LE(0);
        uint second = s.ReadUInt32LE(4);
        if (count > 100_000 || count > (ulong)Math.Max(0, limits.MaxEntryCount)) return false;

        long offset2Base = (long)count * 6 + 4;
        if (second == 3 && offset2Base + 3 <= s.Length)
        {
            ushort version = s.ReadUInt16LE(offset2Base);
            VersionInfo? info = FindVersion(version, offset2: true);
            if (info is not null)
            {
                int start = checked((int)(offset2Base + 3));
                if (LooksLikeTokenStart(s, start, info))
                {
                    header = new Header(info, true, (int)count, offset2Base, start);
                    return true;
                }
            }
        }

        long offset1Base = (long)count * 4 + 4;
        if (offset1Base + 2 <= s.Length)
        {
            ushort version = s.ReadUInt16LE(offset1Base);
            VersionInfo? info = FindVersion(version, offset2: false);
            if (info is not null)
            {
                int versionLength = second == 3 ? 3 : (version & 0xFF00) == 0 ? 1 : 2;
                long start = offset1Base + versionLength;
                if (start < s.Length && LooksLikeTokenStart(s, (int)start, info))
                {
                    header = new Header(info, false, (int)count, offset1Base, (int)start);
                    return true;
                }
            }
        }
        return false;
    }

    private static bool LooksLikeTokenStart(IBinarySource s, int start, VersionInfo info)
    {
        if (start < 0 || start >= s.Length) return false;
        byte op = s.ReadUInt8(start);
        if (info.U8X2.Contains(op)) return (long)start + 3 <= s.Length;
        if (info.U8Str.Contains(op)) return (long)start + 3 <= s.Length;
        if (info.Str.Contains(op) || info.EncStr.Contains(op)) return (long)start + 2 <= s.Length;
        if (info.U16X4.Contains(op)) return (long)start + 9 <= s.Length;
        return false;
    }

    private static VersionInfo? FindVersion(ushort version, bool offset2)
    {
        foreach (VersionInfo info in Versions)
        {
            if (info.Offset2 == offset2 && info.Version == version) return info;
        }
        return null;
    }

    private static string Escape(string value) =>
        value.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\\n").Replace("\t", "\\t");
}
