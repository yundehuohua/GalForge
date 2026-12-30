namespace GalForge.Engines.Classic;

/// <summary>
/// Encoding heuristics for compiled-scenario strings. Japanese engines default
/// to CP932, while Chinese fan patches sometimes store GBK/GB18030 bytes in the
/// same field. UTF-8 / CP932 / GBK / GB18030 candidates are scored by character
/// distribution and the most plausible East Asian text wins (ties prefer UTF-8,
/// then CP932).
/// </summary>
internal static class ScenarioText
{
    internal static string Decode(ReadOnlySpan<byte> bytes)
    {
        int nul = bytes.IndexOf((byte)0);
        if (nul >= 0) bytes = bytes[..nul];
        if (bytes.IsEmpty) return string.Empty;
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]))
            return Encoding.Unicode.GetString(bytes[2..]);
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
            return Encoding.BigEndianUnicode.GetString(bytes[2..]);
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
            bytes = bytes[3..];

        bool hasNonAscii = false;
        foreach (byte value in bytes)
        {
            if (value >= 0x80) { hasNonAscii = true; break; }
        }
        if (!hasNonAscii) return Encoding.ASCII.GetString(bytes);

        string? best = null;
        int bestScore = int.MinValue;
        foreach (Encoding encoding in new[] { Binary.Utf8, Binary.Sjis, Binary.Gbk, Binary.Gb18030 })
        {
            string candidate;
            try { candidate = encoding.GetString(bytes); }
            catch (DecoderFallbackException) { continue; }
            if (HasControl(candidate)) continue;
            int score = Score(candidate);
            if (score > bestScore)
            {
                best = candidate;
                bestScore = score;
            }
        }
        if (best is not null) return best;

        try
        {
            string sjis = Binary.Sjis.GetString(bytes);
            if (!HasControl(sjis)) return sjis;
        }
        catch (DecoderFallbackException) { }
        return Binary.NameLenient(bytes);
    }

    /// <summary>
    /// Decodes strings from Chinese fan-patch scripts that replace non-ASCII
    /// byte pairs with big-endian indexes into a 61,440-entry mapping table
    /// (for example <c>CHS.TBL</c>). Each table entry is a little-endian u16
    /// containing the GBK code point, emitted high byte first.
    /// </summary>
    internal static string DecodeMapped(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> table)
    {
        int nul = bytes.IndexOf((byte)0);
        if (nul >= 0) bytes = bytes[..nul];
        if (bytes.IsEmpty) return string.Empty;

        byte[] output = new byte[bytes.Length + 2];
        int length = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            byte value = bytes[i];
            if (value < 0x80)
            {
                output[length++] = value;
                continue;
            }
            if (i + 1 >= bytes.Length)
            {
                output[length++] = value;
                continue;
            }
            byte low = bytes[++i];
            int index = (value << 8) | low;
            if (index * 2 + 2 > table.Length)
            {
                output[length++] = value;
                output[length++] = low;
                continue;
            }
            ushort mapped = BinaryPrimitives.ReadUInt16LittleEndian(table.Slice(index * 2, 2));
            if (mapped == 0)
            {
                output[length++] = value;
                output[length++] = low;
                continue;
            }
            byte highByte = (byte)(mapped >> 8);
            byte lowByte = (byte)mapped;
            if (highByte != 0) output[length++] = highByte;
            if (lowByte != 0) output[length++] = lowByte;
        }
        try
        {
            string candidate = Binary.Gbk.GetString(output.AsSpan(0, length));
            if (!HasControl(candidate)) return candidate;
        }
        catch (DecoderFallbackException)
        {
            // Fall through to the generic detector.
        }
        return Decode(output.AsSpan(0, length));
    }

    internal static int Score(string value)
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
                score += 4; // Hiragana / Katakana
            }
            else if (c is >= '\u4E00' and <= '\u9FFF')
            {
                score += 2; // CJK ideographs
            }
            else if (c is >= '\u2000' and <= '\u206F' or >= '\u3000' and <= '\u303F'
                or >= '\uFF01' and <= '\uFF60')
            {
                score += 2; // General/CJK/fullwidth punctuation
            }
            else if (c is >= '\uFF61' and <= '\uFF9F')
            {
                score -= 3; // half-width Katakana usually means a wrong code page
            }
            else if (c is >= '\u0370' and <= '\u04FF' or >= '\u2500' and <= '\u257F'
                or >= '\uE000' and <= '\uF8FF')
            {
                score -= 4; // Greek/Cyrillic/box drawing/private use from a wrong decode
            }
            else if (c is >= '\u3400' and <= '\u4DBF')
            {
                score += 1;
            }
            else
            {
                score -= 1;
            }
        }
        return score;
    }

    internal static bool HasControl(string value)
    {
        foreach (char c in value)
            if (c < 0x20 && c is not ('\r' or '\n' or '\t')) return true;
        return false;
    }
}
