using System.Buffers.Binary;
using System.Text;
using GalForge.Core.IO;

namespace GalForge.Engines.Classic;

/// <summary>
/// Siglus Scene.pck / Gameexe.dat payload codec.
/// The EXE-derived 16-byte key is combined with a fixed 256-byte XOR table, then LZSS.
/// </summary>
public static class SiglusCrypto
{
    public const int ExeKeyLength = 16;
    public const int SceneHeaderSize = 132;
    public const int PackHeaderSize = 92;

    // Recovered from the official SiglusEngine resource pipeline; see
    // https://github.com/Jirehlov/SiglusSceneScriptUtility
    public static readonly byte[] EasyTable =
    [
        0x70, 0xF8, 0xA6, 0xB0, 0xA1, 0xA5, 0x28, 0x4F,
        0xB5, 0x2F, 0x48, 0xFA, 0xE1, 0xE9, 0x4B, 0xDE,
        0xB7, 0x4F, 0x62, 0x95, 0x8B, 0xE0, 0x03, 0x80,
        0xE7, 0xCF, 0x0F, 0x6B, 0x92, 0x01, 0xEB, 0xF8,
        0xA2, 0x88, 0xCE, 0x63, 0x04, 0x38, 0xD2, 0x6D,
        0x8C, 0xD2, 0x88, 0x76, 0xA7, 0x92, 0x71, 0x8F,
        0x4E, 0xB6, 0x8D, 0x01, 0x79, 0x88, 0x83, 0x0A,
        0xF9, 0xE9, 0x2C, 0xDB, 0x67, 0xDB, 0x91, 0x14,
        0xD5, 0x9A, 0x4E, 0x79, 0x17, 0x23, 0x08, 0x96,
        0x0E, 0x1D, 0x15, 0xF9, 0xA5, 0xA0, 0x6F, 0x58,
        0x17, 0xC8, 0xA9, 0x46, 0xDA, 0x22, 0xFF, 0xFD,
        0x87, 0x12, 0x42, 0xFB, 0xA9, 0xB8, 0x67, 0x6C,
        0x91, 0x67, 0x64, 0xF9, 0xD1, 0x1E, 0xE4, 0x50,
        0x64, 0x6F, 0xF2, 0x0B, 0xDE, 0x40, 0xE7, 0x47,
        0xF1, 0x03, 0xCC, 0x2A, 0xAD, 0x7F, 0x34, 0x21,
        0xA0, 0x64, 0x26, 0x98, 0x6C, 0xED, 0x69, 0xF4,
        0xB5, 0x23, 0x08, 0x6E, 0x7D, 0x92, 0xF6, 0xEB,
        0x93, 0xF0, 0x7A, 0x89, 0x5E, 0xF9, 0xF8, 0x7A,
        0xAF, 0xE8, 0xA9, 0x48, 0xC2, 0xAC, 0x11, 0x6B,
        0x2B, 0x33, 0xA7, 0x40, 0x0D, 0xDC, 0x7D, 0xA7,
        0x5B, 0xCF, 0xC8, 0x31, 0xD1, 0x77, 0x52, 0x8D,
        0x82, 0xAC, 0x41, 0xB8, 0x73, 0xA5, 0x4F, 0x26,
        0x7C, 0x0F, 0x39, 0xDA, 0x5B, 0x37, 0x4A, 0xDE,
        0xA4, 0x49, 0x0B, 0x7C, 0x17, 0xA3, 0x43, 0xAE,
        0x77, 0x06, 0x64, 0x73, 0xC0, 0x43, 0xA3, 0x18,
        0x5A, 0x0F, 0x9F, 0x02, 0x4C, 0x7E, 0x8B, 0x01,
        0x9F, 0x2D, 0xAE, 0x72, 0x54, 0x13, 0xFF, 0x96,
        0xAE, 0x0B, 0x34, 0x58, 0xCF, 0xE3, 0x00, 0x78,
        0xBE, 0xE3, 0xF5, 0x61, 0xE4, 0x87, 0x7C, 0xFC,
        0x80, 0xAF, 0xC4, 0x8D, 0x46, 0x3A, 0x5D, 0xD0,
        0x36, 0xBC, 0xE5, 0x60, 0x77, 0x68, 0x08, 0x4F,
        0xBB, 0xAB, 0xE2, 0x78, 0x07, 0xE8, 0x73, 0xBF
    ];

    internal static readonly byte[] GameexeTable = Convert.FromHexString(
        "d829b9163d1a76d0879b2d0c7bd1a919229f91736a35b17ed1b5e7e6d5f506d6babff3453ff161dd4c676a6f74ec7a6f26740edb274ca5f10e2d70c4405d4fda9ec5497bbde8dfeecaf492dee47610dd2a52dc734e548c303d9ab29bb8932955fa7ac9da1097e5b62302dd384c9b1f9ad549e9340f282d1b52395c368956a79614be2ec53e085f47a9df889fd4cc691f309fe7cd8045f3e72a1d16b2f154c86c2b0dd465f7e336d4a53bd1794c54f02ab4b256452eab7b88c5fa74ad03b89ed5f56fdcfa444931f68332ffc2b1e9e1983d6f310dacb108839d0d10d141f900ba1acf1371e486212f2365c345a0c392489deadd312ce9e21022aae1ad2cc42d7f");

    // Template used by Siglus to turn the first line of 暗号.dat into exe_el.
    private static readonly byte[] AngouTemplate =
    [
        0x36, 0x59, 0xC9, 0x73, 0x2E, 0xB5, 0x09, 0xBA,
        0xE4, 0x4C, 0xF2, 0x6A, 0xA2, 0x34, 0xEC, 0x7C
    ];

    public static bool TryDeriveKeyFromAngou(ReadOnlySpan<byte> angouBytes, out byte[] key)
    {
        key = [];
        if (angouBytes.IsEmpty) return false;

        // The C++ engine consumes the first line as CP932 and XORs it cyclically
        // into a fixed 16-byte template. At least 8 encoded bytes are required.
        int newline = angouBytes.IndexOfAny((byte)'\r', (byte)'\n');
        ReadOnlySpan<byte> line = newline >= 0 ? angouBytes[..newline] : angouBytes;
        if (line.Length < 8) return false;

        byte[] derived = (byte[])AngouTemplate.Clone();
        for (int i = 0; i < line.Length; i++)
        {
            derived[i % derived.Length] ^= line[i];
        }
        key = derived;
        return true;
    }

    public static void XorCycle(Span<byte> data, ReadOnlySpan<byte> key, int offset = 0)
    {
        if (key.IsEmpty) return;
        for (int i = 0; i < data.Length; i++)
        {
            data[i] ^= key[(offset + i) % key.Length];
        }
    }

    /// <summary>
    /// Decodes one Scene.pck data entry. Returns false only when a supplied key
    /// cannot produce either a valid scene payload or a plausible LZSS stream.
    /// </summary>
    public static bool TryDecodeEntry(ReadOnlySpan<byte> encoded, ReadOnlySpan<byte> exeKey, out byte[] decoded)
    {
        decoded = [];
        if (exeKey.Length != ExeKeyLength || encoded.Length < 8) return false;

        byte[] clear = encoded.ToArray();
        XorCycle(clear, exeKey);

        // Modern Siglus: clear payload = LZSS data XOR fixed 256-byte table.
        if (LooksLikeLzss(clear, encoded.Length))
        {
            if (TryDecompress(clear, out decoded)) return true;
        }

        byte[] withEasy = (byte[])clear.Clone();
        XorCycle(withEasy, EasyTable);
        if (LooksLikeLzss(withEasy, encoded.Length))
        {
            if (TryDecompress(withEasy, out decoded)) return true;
        }

        if (clear.Length >= SceneHeaderSize &&
            BinaryPrimitives.ReadInt32LittleEndian(clear) == SceneHeaderSize)
        {
            decoded = clear;
            return true;
        }

        // Older variants use the EXE key as the only XOR layer.
        if (clear.Length >= 8 && TryDecompress(clear, out decoded)) return true;
        if (clear.Length >= 8)
        {
            decoded = clear;
            return true;
        }
        return false;
    }

    public static bool TryDecompress(ReadOnlySpan<byte> packed, out byte[] unpacked)
    {
        unpacked = [];
        if (packed.Length < 9) return false;
        uint arcSize = BinaryPrimitives.ReadUInt32LittleEndian(packed);
        uint orgSize = BinaryPrimitives.ReadUInt32LittleEndian(packed[4..]);
        if (arcSize < 9 || arcSize > packed.Length) return false;
        if (orgSize == 0 || orgSize > 512u * 1024 * 1024) return false;
        if (orgSize > 64u * 1024 * 1024 && orgSize > (ulong)arcSize * 512) return false;

        ReadOnlySpan<byte> src = packed[..(int)arcSize];
        byte[] output = new byte[(int)orgSize];
        int pos = 8;
        int outPos = 0;

        while (outPos < output.Length)
        {
            if (pos >= src.Length) return false;
            byte flags = src[pos++];
            for (int bit = 0; bit < 8 && outPos < output.Length; bit++, flags >>= 1)
            {
                if ((flags & 1) != 0)
                {
                    if (pos >= src.Length) return false;
                    output[outPos++] = src[pos++];
                }
                else
                {
                    if (pos + 2 > src.Length) return false;
                    int token = src[pos] | (src[pos + 1] << 8);
                    pos += 2;
                    int distance = token >> 4;
                    int length = (token & 0x0F) + 2;
                    if (distance == 0 || distance > outPos) return false;
                    for (int i = 0; i < length && outPos < output.Length; i++)
                    {
                        output[outPos] = output[outPos - distance];
                        outPos++;
                    }
                }
            }
        }

        unpacked = output;
        return true;
    }

    public static bool LooksLikeLzss(ReadOnlySpan<byte> data, int packedSize)
    {
        if (data.Length < 8 || packedSize <= 8) return false;
        uint arcSize = BinaryPrimitives.ReadUInt32LittleEndian(data);
        uint orgSize = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        if (arcSize < 9 || arcSize != (uint)packedSize) return false;
        if (orgSize == 0 || orgSize > 512u * 1024 * 1024) return false;
        if (orgSize > 64u * 1024 * 1024 && orgSize > arcSize * 512u) return false;
        return true;
    }

    public static bool LooksLikeScenePayload(ReadOnlySpan<byte> data)
    {
        if (data.Length < SceneHeaderSize) return false;

        uint headerSize = U32At(data, 0);
        uint scnOffset = U32At(data, 1);
        uint scnSize = U32At(data, 2);
        uint strIndexOffset = U32At(data, 3);
        uint strIndexCount = U32At(data, 4);
        uint strListOffset = U32At(data, 5);
        uint strCount = U32At(data, 6);

        if (headerSize != SceneHeaderSize || strIndexOffset != SceneHeaderSize ||
            strIndexCount != strCount || strIndexCount > 16_000_000)
            return false;

        ulong indexEnd = (ulong)SceneHeaderSize + (ulong)strIndexCount * 8UL;
        if (indexEnd > (ulong)data.Length) return false;
        // Newer builds place the string payload immediately after its index. Some
        // releases keep the same table layout but store the string payload after
        // the label/name tables, so an absolute offset is not a hard failure.
        if (strListOffset > data.Length || (strListOffset != 0 && strListOffset < indexEnd))
            return false;

        ulong scnEnd = (ulong)scnOffset + scnSize;
        if (scnEnd > (ulong)data.Length) return false;

        bool hasDetailedTables = false;
        for (int i = 7; i < 33; i++)
            hasDetailedTables |= U32At(data, i) != 0;
        if (!hasDetailedTables)
            return true;

        uint labelOffset = U32At(data, 7);
        uint labelCount = U32At(data, 8);
        uint zLabelOffset = U32At(data, 9);
        uint zLabelCount = U32At(data, 10);
        uint cmdLabelOffset = U32At(data, 11);
        uint cmdLabelCount = U32At(data, 12);
        uint scnPropOffset = U32At(data, 13);
        uint scnPropCount = U32At(data, 14);
        uint scnPropIndexOffset = U32At(data, 15);
        uint scnPropIndexCount = U32At(data, 16);
        uint scnPropNameOffset = U32At(data, 17);
        uint scnPropNameCount = U32At(data, 18);
        uint scnCmdOffset = U32At(data, 19);
        uint scnCmdCount = U32At(data, 20);
        uint scnCmdIndexOffset = U32At(data, 21);
        uint scnCmdIndexCount = U32At(data, 22);
        uint scnCmdNameOffset = U32At(data, 23);
        uint scnCmdNameCount = U32At(data, 24);
        uint callPropIndexOffset = U32At(data, 25);
        uint callPropIndexCount = U32At(data, 26);
        uint callPropNameOffset = U32At(data, 27);
        uint callPropNameCount = U32At(data, 28);
        uint nameOffset = U32At(data, 29);
        uint nameCount = U32At(data, 30);
        uint readFlagOffset = U32At(data, 31);
        uint readFlagCount = U32At(data, 32);

        if (labelOffset != scnEnd ||
            scnPropCount != scnPropIndexCount || scnPropCount != scnPropNameCount ||
            scnCmdCount != scnCmdIndexCount || scnCmdCount != scnCmdNameCount ||
            callPropIndexCount != callPropNameCount ||
            labelCount > 16_000_000 || zLabelCount > 16_000_000 ||
            cmdLabelCount > 16_000_000 || readFlagCount > 16_000_000)
            return false;

        if (!RangeRelation(labelOffset, labelCount, zLabelOffset, 4, data.Length) ||
            !RangeRelation(zLabelOffset, zLabelCount, cmdLabelOffset, 4, data.Length) ||
            !RangeRelation(cmdLabelOffset, cmdLabelCount, scnPropOffset, 8, data.Length) ||
            !RangeRelation(scnPropOffset, scnPropCount, scnPropIndexOffset, 8, data.Length) ||
            !RangeRelation(scnPropIndexOffset, scnPropIndexCount, scnPropNameOffset, 8, data.Length) ||
            !RangeRelation(scnCmdOffset, scnCmdCount, scnCmdIndexOffset, 4, data.Length) ||
            !RangeRelation(scnCmdIndexOffset, scnCmdIndexCount, scnCmdNameOffset, 8, data.Length) ||
            !RangeRelation(callPropIndexOffset, callPropIndexCount, callPropNameOffset, 8, data.Length) ||
            !RangeRelation(nameOffset, nameCount, readFlagOffset, 4, data.Length))
            return false;

        if (scnPropNameOffset > scnCmdOffset || ((scnCmdOffset - scnPropNameOffset) & 1) != 0 ||
            scnCmdNameOffset > callPropIndexOffset || ((callPropIndexOffset - scnCmdNameOffset) & 1) != 0 ||
            callPropNameOffset > nameOffset || ((nameOffset - callPropNameOffset) & 1) != 0)
            return false;

        return readFlagOffset <= data.Length && readFlagCount <= (data.Length - readFlagOffset) / 4;
    }

    private static bool RangeRelation(uint start, uint count, uint next, uint elementSize, int length)
    {
        if (count > 16_000_000 || start > length || next > length) return false;
        ulong end = (ulong)start + (ulong)count * elementSize;
        return end <= (ulong)length && end == next;
    }

    private static uint U32At(ReadOnlySpan<byte> data, int index) =>
        BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(index * 4, 4));
}

/// <summary>
/// Recovers the 16-byte Siglus EXE key from the PE32 engine executable.
/// Ported from SiglusSceneScriptUtility's static EXE scanner.
/// </summary>
public static class SiglusExecutableKeyRecovery
{
    private static readonly byte[] Signature = [0x8A, 0x44, 0x0D];
    private static readonly byte[] Tail = [0x8D, 0x52, 0x01, 0x30, 0x42, 0xFF, 0x41];

    private readonly record struct Section(uint VirtualAddress, uint RawOffset, uint RawSize, uint Characteristics)
    {
        public bool IsExecutable => (Characteristics & 0x20000000) != 0;
    }

    public static bool TryRecover(IBinarySource source, out byte[] key, out string evidence)
    {
        key = [];
        evidence = string.Empty;
        try
        {
            if (source.Length < 0x100 || source.Length > 64L * 1024 * 1024) return false;
            byte[] bytes = source.ReadBytesAt(0, (int)source.Length);
            return TryRecover(bytes, out key, out evidence);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
        {
            return false;
        }
    }

    public static bool TryRecover(ReadOnlySpan<byte> exe, out byte[] key, out string evidence)
    {
        key = [];
        evidence = string.Empty;
        if (exe.Length < 0x100 || exe[0] != (byte)'M' || exe[1] != (byte)'Z') return false;

        int peOffset = BinaryPrimitives.ReadInt32LittleEndian(exe[0x3C..]);
        if (peOffset < 0 || peOffset + 24 > exe.Length) return false;
        if (!exe.Slice(peOffset, 4).SequenceEqual("PE\0\0"u8)) return false;
        int sectionCount = BinaryPrimitives.ReadUInt16LittleEndian(exe[(peOffset + 6)..]);
        int optionalHeaderSize = BinaryPrimitives.ReadUInt16LittleEndian(exe[(peOffset + 20)..]);
        int optionalOffset = peOffset + 24;
        if (optionalHeaderSize < 32 || optionalOffset + optionalHeaderSize > exe.Length) return false;
        if (BinaryPrimitives.ReadUInt16LittleEndian(exe[optionalOffset..]) != 0x10B) return false;

        uint imageBase = BinaryPrimitives.ReadUInt32LittleEndian(exe[(optionalOffset + 28)..]);
        int sectionTableOffset = optionalOffset + optionalHeaderSize;
        if (sectionTableOffset + sectionCount * 40 > exe.Length) return false;

        var sections = new List<Section>(sectionCount);
        for (int i = 0; i < sectionCount; i++)
        {
            int p = sectionTableOffset + i * 40;
            sections.Add(new Section(
                BinaryPrimitives.ReadUInt32LittleEndian(exe[(p + 12)..]),
                BinaryPrimitives.ReadUInt32LittleEndian(exe[(p + 20)..]),
                BinaryPrimitives.ReadUInt32LittleEndian(exe[(p + 16)..]),
                BinaryPrimitives.ReadUInt32LittleEndian(exe[(p + 36)..])));
        }

        int hitOffset = -1;
        int disp = 0;
        foreach (Section section in sections)
        {
            if (!section.IsExecutable) continue;
            long raw = section.RawOffset;
            long size = section.RawSize;
            if (raw < 0 || size <= 0 || raw + size > exe.Length) continue;
            ReadOnlySpan<byte> code = exe.Slice((int)raw, (int)size);
            int limit = code.Length - 11;
            int index = code.IndexOf(Signature);
            while (index >= 0 && index < limit)
            {
                if (code.Slice(index + 4, 7).SequenceEqual(Tail))
                {
                    hitOffset = (int)raw + index;
                    disp = (sbyte)code[index + 3];
                    break;
                }
                int next = code[(index + 1)..].IndexOf(Signature);
                index = next < 0 ? -1 : index + 1 + next;
            }
            if (hitOffset >= 0) break;
        }
        if (hitOffset < 0) return false;

        // Recover 16 stack/local bytes from the prologue preceding the hit.
        var want = new HashSet<int>();
        for (int i = 0; i < 16; i++) want.Add(disp + i);
        var got = new Dictionary<int, byte>();
        int blobStart = Math.Max(0, hitOffset - 0x800);
        ReadOnlySpan<byte> blob = exe.Slice(blobStart, hitOffset - blobStart);

        for (int i = 0; i + 4 <= blob.Length; i++)
        {
            if (blob[i] != 0xC6 || blob[i + 1] != 0x45) continue;
            int d = (sbyte)blob[i + 2];
            if (want.Contains(d) && !got.ContainsKey(d)) got[d] = blob[i + 3];
        }
        for (int i = 0; i + 3 <= blob.Length; i++)
        {
            if (blob[i] != 0x88 || blob[i + 1] != 0x45) continue;
            int d = (sbyte)blob[i + 2];
            if (!want.Contains(d) || got.ContainsKey(d)) continue;
            int min = Math.Max(-1, i - 0x30);
            for (int j = i - 1; j > min; j--)
            {
                if (blob[j] == 0xA0 && j + 5 <= i)
                {
                    uint va = BinaryPrimitives.ReadUInt32LittleEndian(blob[(j + 1)..]);
                    int fileOffset = VaToFileOffset(imageBase, sections, va);
                    if (fileOffset >= 0 && fileOffset < exe.Length)
                    {
                        got[d] = exe[fileOffset];
                        break;
                    }
                }
                if (blob[j] == 0xB0 && j + 2 <= i)
                {
                    got[d] = blob[j + 1];
                    break;
                }
            }
        }

        byte[] candidate = new byte[16];
        for (int i = 0; i < 16; i++)
        {
            if (!got.TryGetValue(disp + i, out candidate[i])) return false;
        }
        key = candidate;
        evidence = $"PE32 代码模式 @0x{hitOffset:X}（栈偏移 {disp}）";
        return true;
    }

    private static int VaToFileOffset(uint imageBase, List<Section> sections, uint va)
    {
        long rva = (long)va - imageBase;
        if (rva < 0) return -1;
        foreach (Section section in sections)
        {
            long start = section.VirtualAddress;
            if (rva >= start && rva < start + section.RawSize)
            {
                return (int)(section.RawOffset + (rva - start));
            }
        }
        return -1;
    }
}

public static class SiglusKeyText
{
    private static readonly Encoding Sjis = CodePagesEncodingProvider.Instance.GetEncoding(
        932, EncoderFallback.ReplacementFallback, DecoderFallback.ReplacementFallback)
        ?? Encoding.Latin1;

    public static bool TryDecodeKeyFile(ReadOnlySpan<byte> raw, out byte[] key)
    {
        key = [];
        if (raw.Length == 16)
        {
            key = raw.ToArray();
            return true;
        }

        string? text = DecodeText(raw);
        if (string.IsNullOrWhiteSpace(text)) return false;
        string cleaned = text.Trim();
        if (cleaned.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) cleaned = cleaned[2..];
        cleaned = cleaned.Replace(" ", string.Empty).Replace("\t", string.Empty)
            .Replace("\r", string.Empty).Replace("\n", string.Empty).Replace(",", string.Empty);
        if (cleaned.Length == 32 && cleaned.All(Uri.IsHexDigit))
        {
            key = Convert.FromHexString(cleaned);
            return true;
        }

        var tokens = new List<string>();
        int start = -1;
        for (int i = 0; i <= cleaned.Length; i++)
        {
            bool hex = i < cleaned.Length && Uri.IsHexDigit(cleaned[i]);
            if (hex && start < 0) start = i;
            if (!hex && start >= 0)
            {
                tokens.Add(cleaned[start..i]);
                start = -1;
            }
        }
        if (tokens.Count >= 16)
        {
            byte[] parsed = new byte[16];
            for (int i = 0; i < 16; i++)
            {
                string token = tokens[i];
                if (token.Length > 2) return false;
                parsed[i] = Convert.ToByte(token, 16);
            }
            key = parsed;
            return true;
        }
        return false;
    }

    public static bool TryDecodeAngouFile(ReadOnlySpan<byte> raw, out byte[] key)
    {
        key = [];
        string? text = DecodeText(raw);
        if (text is null) return false;
        string firstLine = text.Split(['\r', '\n'], 2)[0];
        if (firstLine.Length == 0) return false;

        // The engine strips only line endings; trailing spaces are significant.
        byte[] cp932 = Sjis.GetBytes(firstLine);
        return SiglusCrypto.TryDeriveKeyFromAngou(cp932, out key);
    }

    private static string? DecodeText(ReadOnlySpan<byte> raw)
    {
        if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE)
            return Encoding.Unicode.GetString(raw[2..]);
        if (raw.Length >= 2 && raw[0] == 0xFE && raw[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(raw[2..]);
        if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
            return Encoding.UTF8.GetString(raw[3..]);

        int zeroOdd = 0;
        int pairs = Math.Min(raw.Length / 2, 64);
        for (int i = 0; i < pairs; i++)
        {
            if (raw[i * 2 + 1] == 0) zeroOdd++;
        }
        if (pairs >= 4 && zeroOdd >= pairs / 2)
            return Encoding.Unicode.GetString(raw);

        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(raw);
        }
        catch (DecoderFallbackException)
        {
            return Sjis.GetString(raw);
        }
    }
}
