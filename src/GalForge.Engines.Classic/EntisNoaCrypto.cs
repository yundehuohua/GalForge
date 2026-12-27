using System.Buffers.Binary;

namespace GalForge.Engines.Classic;

/// <summary>
/// Entis GLS NOA entry encryption codecs (ERISA SimpleCrypt32 and BSHF), ported from
/// the official noa32c 1.10A behavior and GARbro-Mod's ArcNOA implementation (MIT).
/// </summary>
internal static class EntisNoaCrypto
{
    public const uint Raw = 0x00000000;
    public const uint ErisaCode = 0x80000010;
    public const uint SimpleCrypt32 = 0x20000000;
    public const uint BshfCrypt = 0x40000000;
    public const uint ErisaCrypt = 0xC0000010;
    public const uint ErisaCrypt32 = 0xA0000010;

    private static readonly uint[] CrcTable = BuildCrcTable();

    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xffffffff;
        foreach (byte value in data)
            crc = CrcTable[(crc ^ value) & 0xff] ^ (crc >> 8);
        return crc ^ 0xffffffff;
    }

    /// <summary>
    /// Decrypts an ERISA SimpleCrypt32 (0x20000000) entry. <paramref name="seedWord"/> is the
    /// u32 stored at extra offset 4; extra offset 0 holds the CRC-32 of the plaintext.
    /// </summary>
    public static byte[] SimpleCrypt32Decrypt(ReadOnlySpan<byte> data, ReadOnlySpan<byte> password, uint seedWord)
    {
        Require(data.Length % 4 == 0);
        Require(password.Length > 0);
        uint multiplier = seedWord ^ Crc32(password);
        Require((multiplier & 1) != 0, "ERISA SimpleCrypt32 key is not invertible.");
        byte[] keyStream = BuildKeyStream(password);
        byte[] output = new byte[data.Length];
        int words = data.Length / 4;
        for (int i = 0; i < words; i++)
        {
            uint word = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i * 4, 4));
            uint key = BinaryPrimitives.ReadUInt32LittleEndian(keyStream.AsSpan((i & 7) * 4, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(i * 4, 4), unchecked(word * multiplier) ^ key);
        }
        return output;
    }

    /// <summary>
    /// Quick check for SimpleCrypt32 payloads known to hold an Entis container: decrypts the
    /// first 8 bytes and compares them against the "Entis\x1a" signature.
    /// </summary>
    public static bool HasEntisPrefix(ReadOnlySpan<byte> cipherHead, ReadOnlySpan<byte> password, uint seedWord)
    {
        if (cipherHead.Length < 8 || password.Length == 0) return false;
        uint multiplier = seedWord ^ Crc32(password);
        if ((multiplier & 1) == 0) return false;
        byte[] keyStream = BuildKeyStream(password);
        Span<byte> plain = stackalloc byte[8];
        for (int i = 0; i < 2; i++)
        {
            uint word = BinaryPrimitives.ReadUInt32LittleEndian(cipherHead.Slice(i * 4, 4));
            uint key = BinaryPrimitives.ReadUInt32LittleEndian(keyStream.AsSpan(i * 4, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(plain.Slice(i * 4, 4), unchecked(word * multiplier) ^ key);
        }
        return plain.SequenceEqual("Entis\x1a"u8);
    }

    /// <summary>
    /// BSHF (0x40000000) 32-byte block bit-transposition cipher. The trailing 4 bytes of
    /// <paramref name="data"/> are excluded from the output, matching GARbro-Mod.
    /// </summary>
    public static byte[] BshfDecrypt(ReadOnlySpan<byte> data, ReadOnlySpan<byte> password)
    {
        Require(data.Length >= 36);
        int total = data.Length - 4;
        Require(total % 32 == 0);
        byte[] key = new byte[Math.Max(password.Length, 32)];
        password.CopyTo(key);
        int count = password.Length;
        if (count < 32)
        {
            key[count++] = 0x1b;
            for (int i = count; i < 32; i++)
                key[i] = (byte)(key[i % count] + key[i - 1]);
        }

        byte[] output = new byte[total];
        byte[] src = new byte[32];
        byte[] buffer = new byte[32];
        byte[] mask = new byte[32];
        int passOffset = 0;
        int written = 0;
        int inputPos = 0;
        while (written < total)
        {
            Require(inputPos + 32 <= data.Length);
            data.Slice(inputPos, 32).CopyTo(src);
            inputPos += 32;

            if (passOffset >= key.Length) passOffset = 0;
            Array.Clear(buffer);
            Array.Clear(mask);
            int iPos = passOffset++;
            int iBit = 0;
            for (int i = 0; i < 256; i++)
            {
                iBit = (iBit + key[iPos++]) & 0xff;
                if (iPos >= key.Length) iPos = 0;
                int offset = iBit >> 3;
                int bitMask = 0x80 >> (iBit & 7);
                Require(offset < 32);
                while (mask[offset] == 0xff)
                {
                    iBit = (iBit + 8) & 0xff;
                    offset = iBit >> 3;
                    Require(offset < 32);
                }
                while ((mask[offset] & bitMask) != 0)
                {
                    iBit++;
                    bitMask >>= 1;
                    if (bitMask == 0)
                    {
                        iBit = (iBit + 8) & 0xff;
                        offset = iBit >> 3;
                        Require(offset < 32);
                        bitMask = 0x80;
                    }
                }
                mask[offset] |= (byte)bitMask;
                if ((src[i >> 3] & (0x80 >> (i & 7))) != 0)
                    buffer[offset] |= (byte)bitMask;
            }

            int take = Math.Min(32, total - written);
            Array.Copy(buffer, 0, output, written, take);
            written += take;
        }
        return output;
    }

    /// <summary>
    /// ERISA-N expansion for decrypted ERISA-Crypt payloads. The input keeps the trailing
    /// 4-byte checksum field that <see cref="ErisaNemesisDecoder"/> skips.
    /// </summary>
    public static byte[] ErisaNExpand(byte[] payload, long expectedLength, OperationContext context,
        bool trailingChecksum = true)
    {
        using var source = new MemoryBinarySource(payload);
        long stored = trailingChecksum ? payload.Length : payload.Length + 4L;
        return ErisaNemesisDecoder.Expand(source, 0, stored, expectedLength, context);
    }

    /// <summary>
    /// Builds the 32-byte ERISA SimpleCrypt32 key stream from a password. This matches
    /// the official noa32c 1.10A implementation for password lengths 1-31 (repeating
    /// groups scaled by 1, 7, 54, 127, ...) and length 32 (bytewise transform).
    /// </summary>
    internal static byte[] BuildKeyStream(ReadOnlySpan<byte> password)
    {
        Require(password.Length > 0);
        byte[] keys = new byte[32];
        if (password.Length >= 32)
        {
            for (int i = 0; i < 32; i++)
            {
                byte value = (byte)~password[i];
                keys[i] = (byte)(value ^ (value * 7));
            }
            return keys;
        }

        int factor = 1;
        int group = 0;
        for (int k = 0; k < 32; k++)
        {
            if (k > 0 && k % password.Length == 0)
            {
                group++;
                factor = group == 1 ? 7 : (7 * factor + 5) & 0xff;
            }
            byte value = (byte)~password[k % password.Length];
            keys[k] = (byte)(factor * value);
        }
        return keys;
    }

    private static uint[] BuildCrcTable()
    {
        uint[] table = new uint[256];
        for (uint n = 0; n < table.Length; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xedb88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static void Require(bool valid, string message = "Invalid field or range.")
    {
        if (!valid) throw new InvalidDataException(message);
    }
}
