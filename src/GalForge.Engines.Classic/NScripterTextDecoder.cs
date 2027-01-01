using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>
/// Recognizes plaintext scenario scripts used by NScripter ("nscript.dat" /
/// "nscript.zat" obfuscated with a single-byte XOR) and by engines that ship
/// readable CP932/GBK/UTF-8 scripts under ".scr" / ".nss" / ".tjs" / ".ks" /
/// ".ast" / ".lua" names, as well as text-shaped ".bin" scripts (for example
/// NekoPack scenario entries). Binary files using those extensions are rejected
/// by a text-shape probe.
/// </summary>
public sealed class NScripterTextDecoder()
    : ClassicFormat("text.nscripter", "NScripter / plain scenario script", "NScripter / ONScripter / KiriKiri / Artemis", ".scr", ".nss", ".tjs", ".dat", ".zat", ".ks", ".ast", ".lua", ".bin"), ITextDecoder
{
    private const int SampleLimit = 4096;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length == 0 || limits.MaxProbeBytes <= 0) return false;
        string file = Path.GetFileName(name.Replace('\\', '/'));
        if (file.Equals("nscript.dat", StringComparison.OrdinalIgnoreCase) ||
            file.Equals("nscript.zat", StringComparison.OrdinalIgnoreCase))
            return s.Length >= 8;

        int headerProbe = (int)Math.Min(s.Length, Math.Min(limits.MaxProbeBytes, 21));
        if (headerProbe >= 5)
        {
            byte[] header = s.ReadBytesAt(0, headerProbe);
            if (KirikiriTextWrapper.LooksValidHeader(header, s.Length))
                return true;
        }

        if (!Extension(name)) return false;
        string ext = Path.GetExtension(name);
        if (!ext.Equals(".scr", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".nss", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".tjs", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".ks", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".ast", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".lua", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".bin", StringComparison.OrdinalIgnoreCase))
            return false;

        int probe = (int)Math.Min(s.Length, Math.Min(limits.MaxProbeBytes, SampleLimit));
        byte[] sample = s.ReadBytesAt(0, probe);
        return LooksLikeText(sample, out _);
    }

    public ValueTask<Result<DecodedText>> DecodeAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Not a plain NScripter-compatible scenario script.");
            long maxBytes = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
            if (source.Length > maxBytes)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Script exceeds the decode budget.");
            byte[] raw = source.ReadBytesAt(0, (int)source.Length);
            if (KirikiriTextWrapper.HasHeader(raw))
            {
                Require(KirikiriTextWrapper.TryDecodeText(raw, out string decodedText, out byte mode, maxBytes),
                    "Invalid Kirikiri obfuscated text stream.");
                var krkrMetadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["plainScript.kind"] = "source",
                    ["plainScript.encoding"] = "UTF-16 LE",
                    ["plainScript.obfuscation"] = $"kirikiri mode {mode}",
                    ["plainScript.bytes"] = raw.Length.ToString(CultureInfo.InvariantCulture),
                    ["plainScript.detail"] = $"Kirikiri 混淆文本（Mode {mode}，{raw.Length} 字节）"
                };
                return ValueTask.FromResult(Result<DecodedText>.Ok(new DecodedText(
                    decodedText, FormatId, $"Kirikiri 混淆文本 (Mode {mode})", ".txt", null, krkrMetadata)));
            }

            string file = Path.GetFileName(virtualName.Replace('\\', '/'));
            string obfuscation = "none";
            if (file.Equals("nscript.dat", StringComparison.OrdinalIgnoreCase))
            {
                for (int i = 0; i < raw.Length; i++) raw[i] ^= 0x84;
                obfuscation = "xor 0x84";
            }
            else if (file.Equals("nscript.zat", StringComparison.OrdinalIgnoreCase))
            {
                for (int i = 0; i < raw.Length; i++) raw[i] ^= 0x6F;
                obfuscation = "xor 0x6F";
            }

            string text = DecodeText(raw, out string encodingName);
            const string extension = ".txt";
            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["plainScript.kind"] = "source",
                ["plainScript.encoding"] = encodingName,
                ["plainScript.obfuscation"] = obfuscation,
                ["plainScript.bytes"] = raw.Length.ToString(CultureInfo.InvariantCulture),
                ["plainScript.detail"] = $"明文脚本（{encodingName}，{raw.Length} 字节）"
            };
            return ValueTask.FromResult(Result<DecodedText>.Ok(new DecodedText(
                text, FormatId, "明文场景脚本", extension, null, metadata)));
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<DecodedText>(e, virtualName));
        }
    }

    private static bool LooksLikeText(ReadOnlySpan<byte> sample, out string encodingName)
    {
        if (sample.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            encodingName = "UTF-8 BOM";
            return true;
        }
        if (sample.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]))
        {
            encodingName = "UTF-16 LE";
            return true;
        }
        if (sample.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
        {
            encodingName = "UTF-16 BE";
            return true;
        }
        if (sample.IndexOf((byte)0) >= 0)
        {
            encodingName = string.Empty;
            return false;
        }

        foreach ((Encoding Encoding, string Name) candidate in new[]
                 {
                     (Utf8, "UTF-8"),
                     (Sjis, "Shift-JIS (CP932)"),
                     (Gbk, "GBK"),
                     (Gb18030, "GB18030")
                 })
        {
            try
            {
                string decoded = DecodeSample(candidate.Encoding, sample);
                if (decoded.Length > 0 && PrintableRatio(decoded) >= 0.95)
                {
                    encodingName = candidate.Name;
                    return true;
                }
            }
            catch (DecoderFallbackException) { }
        }
        encodingName = string.Empty;
        return false;
    }

    private static string DecodeText(byte[] bytes, out string encodingName)
    {
        encodingName = "Latin-1";
        if (bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            encodingName = "UTF-8 BOM";
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }
        if (bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]))
        {
            encodingName = "UTF-16 LE";
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }
        if (bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
        {
            encodingName = "UTF-16 BE";
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }
        if (bytes.AsSpan().IndexOf((byte)0) < 0)
        {
            bool hasNonAscii = bytes.Any(value => value >= 0x80);
            if (hasNonAscii)
            {
                try
                {
                    string utf8 = Utf8.GetString(bytes);
                    if (!HasControl(utf8)) { encodingName = "UTF-8"; return utf8; }
                }
                catch (DecoderFallbackException) { }

                string? sjis = null;
                try
                {
                    sjis = Sjis.GetString(bytes);
                    if (!HasControl(sjis) && !HasHalfwidthKatakana(sjis))
                    {
                        encodingName = "Shift-JIS (CP932)";
                        return sjis;
                    }
                }
                catch (DecoderFallbackException) { }

                foreach ((Encoding Encoding, string Name) candidate in new[]
                         {
                             (Gbk, "GBK"),
                             (Gb18030, "GB18030")
                         })
                {
                    try
                    {
                        string legacy = candidate.Encoding.GetString(bytes);
                        if (!HasControl(legacy) && !HasHalfwidthKatakana(legacy))
                        {
                            encodingName = candidate.Name;
                            return legacy;
                        }
                    }
                    catch (DecoderFallbackException) { }
                }
                if (sjis is not null && !HasControl(sjis))
                {
                    encodingName = "Shift-JIS (CP932)";
                    return sjis;
                }
            }
            else
            {
                encodingName = "ASCII";
                return Encoding.ASCII.GetString(bytes);
            }
        }
        encodingName = "Latin-1";
        return Encoding.Latin1.GetString(bytes);
    }

    private static double PrintableRatio(string text)
    {
        int printable = 0;
        foreach (char c in text)
        {
            if (c is '\r' or '\n' or '\t' || c >= 0x20 && c != 0x7F) printable++;
        }
        return text.Length == 0 ? 0 : (double)printable / text.Length;
    }

    private static string DecodeSample(Encoding encoding, ReadOnlySpan<byte> bytes)
    {
        // flush:false tolerates a multi-byte character cut by the probe limit.
        Decoder decoder = encoding.GetDecoder();
        int count = decoder.GetCharCount(bytes, flush: false);
        char[] chars = new char[count];
        decoder.GetChars(bytes, chars, flush: false);
        return new string(chars);
    }

    private static bool HasHalfwidthKatakana(string value)
    {
        foreach (char c in value)
            if (c is >= '\uFF61' and <= '\uFF9F') return true;
        return false;
    }

    private static bool HasControl(string value)
    {
        foreach (char c in value)
            if (c < 0x20 && c is not ('\r' or '\n' or '\t')) return true;
        return false;
    }

    private static int TextScore(string text)
    {
        int score = 0;
        foreach (char value in text)
        {
            if (value < 0x20 || value == 0x7F) score -= 20;
            else if (value < 0x7F) score += 1;
            else if (value is >= '\u3040' and <= '\u30FF') score += 4;
            else if (value is >= '\u4E00' and <= '\u9FFF') score += 2;
            else if (value is >= '\uFF61' and <= '\uFF9F') score -= 3;
            else if (value is >= '\uFF01' and <= '\uFF60') score += 1;
            else if (value is >= '\u3400' and <= '\u4DBF') score += 1;
            else score -= 1;
        }
        return score;
    }
}
