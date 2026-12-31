// Format reference (MIT): GARbro-Mod ArcFormats/StudioJikkenshitsu/SjTransform.cs (morkt).
namespace GalForge.Engines.Classic;

internal static class SjCrypto
{
    internal const string KeyParamName = "sj_key";

    internal static readonly byte[] GiinOyakoKey =
        [15, 0, 1, 2, 8, 5, 10, 11, 5, 9, 14, 13, 1, 8, 0, 6];

    private static readonly Wave6Schemes.SchemeCache<List<byte[]>> KnownKeysCache = Wave6Schemes.CreateCache(LoadKnownKeysCore);

    private static List<byte[]> LoadKnownKeysCore()
    {
        var keys = new List<byte[]>();
        foreach (var el in Wave6Schemes.GetObjectValues("DAT/SPEED", "KnownSchemes"))
        {
            byte[]? bytes = Wave6Schemes.DecodeBase64(el);
            if (bytes is not { Length: > 0 }) continue;
            if (!keys.Any(k => k.AsSpan().SequenceEqual(bytes)))
                keys.Add(bytes);
        }
        if (!keys.Any(k => k.AsSpan().SequenceEqual(GiinOyakoKey)))
            keys.Add(GiinOyakoKey);
        return keys;
    }

    internal static IReadOnlyList<byte[]> KnownKeys => KnownKeysCache.Value;

    internal static bool TryParseKeyOverride(string? text, out byte[] key)
    {
        key = [];
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (Wave6Batch4Helper.TryParseHexBytes(text, out byte[] hexBytes))
        {
            key = hexBytes;
            return true;
        }
        string[] parts = text.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return false;
        byte[] parsed = new byte[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!byte.TryParse(parts[i], out parsed[i]))
                return false;
        }
        key = parsed;
        return true;
    }

    internal static void DecryptInPlace(Span<byte> data, ReadOnlySpan<byte> key, CancellationToken ct)
    {
        var cipher = new SjCipher(key);
        int blocks = data.Length / 8;
        for (int i = 0; i < blocks; i++)
        {
            if ((i & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            cipher.TransformBlock(data.Slice(i * 8, 8), decrypt: true);
        }
    }

    internal static void EncryptInPlace(Span<byte> data, ReadOnlySpan<byte> key, CancellationToken ct)
    {
        var cipher = new SjCipher(key);
        int blocks = data.Length / 8;
        for (int i = 0; i < blocks; i++)
        {
            if ((i & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            cipher.TransformBlock(data.Slice(i * 8, 8), decrypt: false);
        }
    }

    private sealed class SjCipher
    {
        private readonly byte[] _key000 = new byte[0x80];
        private readonly byte[] _key080 = new byte[0x80];

        public SjCipher(ReadOnlySpan<byte> key)
        {
            Span<byte> keyBits = stackalloc byte[0x40];
            int length = Math.Min(key.Length, 16);
            int dst = 0;
            // Matches upstream SjTransform.GetKeyBits termination on zero byte.
            for (int src = 0; src < length && key[src] != 0; src++)
            {
                byte k = key[src];
                keyBits[dst++] = (byte)((k >> 3) & 1);
                keyBits[dst++] = (byte)((k >> 2) & 1);
                keyBits[dst++] = (byte)((k >> 1) & 1);
                keyBits[dst++] = (byte)(k & 1);
            }
            InitKey(keyBits);
        }

        private void InitKey(ReadOnlySpan<byte> keyBits)
        {
            int[] kb = new int[0xA8];
            kb[56] = keyBits[56]; kb[57] = keyBits[48]; kb[58] = keyBits[40]; kb[59] = keyBits[32];
            kb[60] = keyBits[24]; kb[61] = keyBits[16]; kb[62] = keyBits[8];  kb[63] = keyBits[0];
            kb[64] = keyBits[57]; kb[65] = keyBits[49]; kb[66] = keyBits[41]; kb[67] = keyBits[33];
            kb[68] = keyBits[25]; kb[69] = keyBits[17]; kb[70] = keyBits[9];  kb[71] = keyBits[1];
            kb[72] = keyBits[58]; kb[73] = keyBits[50]; kb[74] = keyBits[42]; kb[75] = keyBits[34];
            kb[76] = keyBits[26]; kb[77] = keyBits[18]; kb[78] = keyBits[10]; kb[79] = keyBits[2];
            kb[80] = keyBits[59]; kb[81] = keyBits[51]; kb[82] = keyBits[43]; kb[83] = keyBits[35];
            kb[112] = keyBits[62]; kb[113] = keyBits[54]; kb[114] = keyBits[46]; kb[115] = keyBits[38];
            kb[116] = keyBits[30]; kb[117] = keyBits[22]; kb[118] = keyBits[14]; kb[119] = keyBits[6];
            kb[120] = keyBits[61]; kb[121] = keyBits[53]; kb[122] = keyBits[45]; kb[123] = keyBits[37];
            kb[124] = keyBits[29]; kb[125] = keyBits[21]; kb[126] = keyBits[13]; kb[127] = keyBits[5];
            kb[128] = keyBits[60]; kb[129] = keyBits[52]; kb[130] = keyBits[44]; kb[131] = keyBits[36];
            kb[132] = keyBits[28]; kb[133] = keyBits[20]; kb[134] = keyBits[12]; kb[135] = keyBits[4];
            kb[136] = keyBits[27]; kb[137] = keyBits[19]; kb[138] = keyBits[11]; kb[139] = keyBits[3];

            Array.Copy(kb, 0x38, kb, 0x54, 0x1C);
            Array.Copy(kb, 0x70, kb, 0x8C, 0x1C);

            int k8 = 0, k0 = 0;
            ReadOnlySpan<byte> oA = OffA, oB = OffB, s1 = Shift1, s2 = Shift2;
            for (int i = 0; i < 16; i++)
            {
                Array.Copy(kb, s1[i], kb, oA[0], 0x1C);
                Array.Copy(kb, s2[i], kb, oB[0], 0x1C);
                _key080[k8++] = (byte)(kb[oA[0]]  + 2 * (kb[oA[20]] + 2 * (kb[oA[9]]  + 2 * kb[oA[15]])));
                _key080[k8++] = (byte)(kb[oA[18]] + 2 * (kb[oA[5]]  + 2 * (kb[oA[13]] + 2 * kb[oA[23]])));
                _key080[k8++] = (byte)(kb[oA[21]] + 2 * (kb[oA[3]]  + 2 * (kb[oA[10]] + 2 * kb[oA[16]])));
                _key080[k8++] = (byte)(kb[oA[11]] + 2 * (kb[oA[17]] + 2 * (kb[oA[22]] + 2 * kb[oA[6]])));
                _key080[k8++] = (byte)(kb[oB[15]] + 2 * (kb[oB[7]]  + 2 * (kb[oB[2]]  + 2 * kb[oB[20]])));
                _key080[k8++] = (byte)(kb[oB[4]]  + 2 * (kb[oB[13]] + 2 * (kb[oB[19]] + 2 * kb[oB[9]])));
                _key080[k8++] = (byte)(kb[oB[5]]  + 2 * (kb[oB[23]] + 2 * (kb[oB[8]]  + 2 * kb[oB[17]])));
                _key080[k8++] = (byte)(kb[oB[0]]  + 2 * (kb[oB[6]]  + 2 * (kb[oB[18]] + 2 * kb[oB[11]])));
                _key000[k0++] = (byte)(kb[oA[4]]  + 2 * kb[oA[12]]);
                _key000[k0++] = (byte)(kb[oA[8]]  + 2 * kb[oA[2]]);
                _key000[k0++] = (byte)(kb[oA[7]]  + 2 * kb[oA[19]]);
                _key000[k0++] = (byte)(kb[oA[1]]  + 2 * kb[oA[14]]);
                _key000[k0++] = (byte)(kb[oB[22]] + 2 * kb[oB[10]]);
                _key000[k0++] = (byte)(kb[oB[16]] + 2 * kb[oB[1]]);
                _key000[k0++] = (byte)(kb[oB[21]] + 2 * kb[oB[12]]);
                _key000[k0++] = (byte)(kb[oB[3]]  + 2 * kb[oB[14]]);
            }
        }

        public void TransformBlock(Span<byte> block, bool decrypt)
        {
            int b07 = (block[0] >> 7) & 1, b06 = (block[0] >> 6) & 1, b05 = (block[0] >> 5) & 1, b04 = (block[0] >> 4) & 1;
            int b03 = (block[0] >> 3) & 1, b02 = (block[0] >> 2) & 1, b01 = (block[0] >> 1) & 1, b00 = block[0] & 1;
            int b17 = (block[1] >> 7) & 1, b16 = (block[1] >> 6) & 1, b15 = (block[1] >> 5) & 1, b14 = (block[1] >> 4) & 1;
            int b13 = (block[1] >> 3) & 1, b12 = (block[1] >> 2) & 1, b11 = (block[1] >> 1) & 1, b10 = block[1] & 1;
            int b27 = (block[2] >> 7) & 1, b26 = (block[2] >> 6) & 1, b25 = (block[2] >> 5) & 1, b24 = (block[2] >> 4) & 1;
            int b23 = (block[2] >> 3) & 1, b22 = (block[2] >> 2) & 1, b21 = (block[2] >> 1) & 1, b20 = block[2] & 1;
            int b37 = (block[3] >> 7) & 1, b36 = (block[3] >> 6) & 1, b35 = (block[3] >> 5) & 1, b34 = (block[3] >> 4) & 1;
            int b33 = (block[3] >> 3) & 1, b32 = (block[3] >> 2) & 1, b31 = (block[3] >> 1) & 1, b30 = block[3] & 1;
            int b47 = (block[4] >> 7) & 1, b46 = (block[4] >> 6) & 1, b45 = (block[4] >> 5) & 1, b44 = (block[4] >> 4) & 1;
            int b43 = (block[4] >> 3) & 1, b42 = (block[4] >> 2) & 1, b41 = (block[4] >> 1) & 1, b40 = block[4] & 1;
            int b57 = (block[5] >> 7) & 1, b56 = (block[5] >> 6) & 1, b55 = (block[5] >> 5) & 1, b54 = (block[5] >> 4) & 1;
            int b53 = (block[5] >> 3) & 1, b52 = (block[5] >> 2) & 1, b51 = (block[5] >> 1) & 1, b50 = block[5] & 1;
            int b67 = (block[6] >> 7) & 1, b66 = (block[6] >> 6) & 1, b65 = (block[6] >> 5) & 1, b64 = (block[6] >> 4) & 1;
            int b63 = (block[6] >> 3) & 1, b62 = (block[6] >> 2) & 1, b61 = (block[6] >> 1) & 1, b60 = block[6] & 1;
            int b77 = (block[7] >> 7) & 1, b76 = (block[7] >> 6) & 1, b75 = (block[7] >> 5) & 1, b74 = (block[7] >> 4) & 1;
            int b73 = (block[7] >> 3) & 1, b72 = (block[7] >> 2) & 1, b71 = (block[7] >> 1) & 1, b70 = block[7] & 1;

            for (int step = 0; step < 16; step++)
            {
                int round = decrypt ? step : 15 - step;
                int t = round * 8;
                int s;
                if ((step & 1) == 0)
                {
                    s = SBox0[((_key000[t + 0] ^ (b37 | (b01 << 1))) << 4) | (_key080[t + 0] ^ (b47 | (b57 << 1) | (b67 << 2) | (b77 << 3)))];
                    b74 ^= (s >> 3) & 1; b72 ^= (s >> 2) & 1; b12 ^= (s >> 1) & 1; b10 ^= s & 1;
                    s = SBox1[((_key000[t + 1] ^ (b75 | (b47 << 1))) << 4) | (_key080[t + 1] ^ (b07 | (b17 << 1) | (b27 << 2) | (b37 << 3)))];
                    b34 ^= (s >> 3) & 1; b40 ^= (s >> 2) & 1; b66 ^= (s >> 1) & 1; b62 ^= s & 1;
                    s = SBox2[((_key000[t + 2] ^ (b35 | (b07 << 1))) << 4) | (_key080[t + 2] ^ (b45 | (b55 << 1) | (b65 << 2) | (b75 << 3)))];
                    b02 ^= (s >> 3) & 1; b04 ^= (s >> 2) & 1; b20 ^= (s >> 1) & 1; b26 ^= s & 1;
                    s = SBox3[((_key000[t + 3] ^ (b73 | (b45 << 1))) << 4) | (_key080[t + 3] ^ (b05 | (b15 << 1) | (b25 << 2) | (b35 << 3)))];
                    b60 ^= (s >> 3) & 1; b42 ^= (s >> 2) & 1; b64 ^= (s >> 1) & 1; b76 ^= s & 1;
                    s = SBox4[((_key000[t + 4] ^ (b33 | (b05 << 1))) << 4) | (_key080[t + 4] ^ (b43 | (b53 << 1) | (b63 << 2) | (b73 << 3)))];
                    b06 ^= (s >> 3) & 1; b24 ^= (s >> 2) & 1; b70 ^= (s >> 1) & 1; b56 ^= s & 1;
                    s = SBox5[((_key000[t + 5] ^ (b71 | (b43 << 1))) << 4) | (_key080[t + 5] ^ (b03 | (b13 << 1) | (b23 << 2) | (b33 << 3)))];
                    b46 ^= (s >> 3) & 1; b30 ^= (s >> 2) & 1; b54 ^= (s >> 1) & 1; b52 ^= s & 1;
                    s = SBox6[((_key000[t + 6] ^ (b31 | (b03 << 1))) << 4) | (_key080[t + 6] ^ (b41 | (b51 << 1) | (b61 << 2) | (b71 << 3)))];
                    b00 ^= (s >> 3) & 1; b44 ^= (s >> 2) & 1; b22 ^= (s >> 1) & 1; b16 ^= s & 1;
                    s = SBox7[((_key000[t + 7] ^ (b77 | (b41 << 1))) << 4) | (_key080[t + 7] ^ (b01 | (b11 << 1) | (b21 << 2) | (b31 << 3)))];
                    b36 ^= (s >> 3) & 1; b50 ^= (s >> 2) & 1; b14 ^= (s >> 1) & 1; b32 ^= s & 1;
                }
                else
                {
                    s = SBox0[((_key000[t + 0] ^ (b36 | (b00 << 1))) << 4) | (_key080[t + 0] ^ (b46 | (b56 << 1) | (b66 << 2) | (b76 << 3)))];
                    b75 ^= (s >> 3) & 1; b73 ^= (s >> 2) & 1; b13 ^= (s >> 1) & 1; b11 ^= s & 1;
                    s = SBox1[((_key000[t + 1] ^ (b74 | (b46 << 1))) << 4) | (_key080[t + 1] ^ (b06 | (b16 << 1) | (b26 << 2) | (b36 << 3)))];
                    b35 ^= (s >> 3) & 1; b41 ^= (s >> 2) & 1; b67 ^= (s >> 1) & 1; b63 ^= s & 1;
                    s = SBox2[((_key000[t + 2] ^ (b34 | (b06 << 1))) << 4) | (_key080[t + 2] ^ (b44 | (b54 << 1) | (b64 << 2) | (b74 << 3)))];
                    b03 ^= (s >> 3) & 1; b05 ^= (s >> 2) & 1; b21 ^= (s >> 1) & 1; b27 ^= s & 1;
                    s = SBox3[((_key000[t + 3] ^ (b72 | (b44 << 1))) << 4) | (_key080[t + 3] ^ (b04 | (b14 << 1) | (b24 << 2) | (b34 << 3)))];
                    b61 ^= (s >> 3) & 1; b43 ^= (s >> 2) & 1; b65 ^= (s >> 1) & 1; b77 ^= s & 1;
                    s = SBox4[((_key000[t + 4] ^ (b32 | (b04 << 1))) << 4) | (_key080[t + 4] ^ (b42 | (b52 << 1) | (b62 << 2) | (b72 << 3)))];
                    b07 ^= (s >> 3) & 1; b25 ^= (s >> 2) & 1; b71 ^= (s >> 1) & 1; b57 ^= s & 1;
                    s = SBox5[((_key000[t + 5] ^ (b70 | (b42 << 1))) << 4) | (_key080[t + 5] ^ (b02 | (b12 << 1) | (b22 << 2) | (b32 << 3)))];
                    b47 ^= (s >> 3) & 1; b31 ^= (s >> 2) & 1; b55 ^= (s >> 1) & 1; b53 ^= s & 1;
                    s = SBox6[((_key000[t + 6] ^ (b30 | (b02 << 1))) << 4) | (_key080[t + 6] ^ (b40 | (b50 << 1) | (b60 << 2) | (b70 << 3)))];
                    b01 ^= (s >> 3) & 1; b45 ^= (s >> 2) & 1; b23 ^= (s >> 1) & 1; b17 ^= s & 1;
                    s = SBox7[((_key000[t + 7] ^ (b76 | (b40 << 1))) << 4) | (_key080[t + 7] ^ (b00 | (b10 << 1) | (b20 << 2) | (b30 << 3)))];
                    b37 ^= (s >> 3) & 1; b51 ^= (s >> 2) & 1; b15 ^= (s >> 1) & 1; b33 ^= s & 1;
                }
            }

            block[0] = (byte)(b01 + 2 * (b00 + 2 * (b03 + 2 * (b02 + 2 * (b05 + 2 * (b04 + 2 * (b07 - (b06 << 1))))))));
            block[1] = (byte)(b11 + 2 * (b10 + 2 * (b13 + 2 * (b12 + 2 * (b15 + 2 * (b14 + 2 * (b17 - (b16 << 1))))))));
            block[2] = (byte)(b21 + 2 * (b20 + 2 * (b23 + 2 * (b22 + 2 * (b25 + 2 * (b24 + 2 * (b27 - (b26 << 1))))))));
            block[3] = (byte)(b31 + 2 * (b30 + 2 * (b33 + 2 * (b32 + 2 * (b35 + 2 * (b34 + 2 * (b37 - (b36 << 1))))))));
            block[4] = (byte)(b41 + 2 * (b40 + 2 * (b43 + 2 * (b42 + 2 * (b45 + 2 * (b44 + 2 * (b47 - (b46 << 1))))))));
            block[5] = (byte)(b51 + 2 * (b50 + 2 * (b53 + 2 * (b52 + 2 * (b55 + 2 * (b54 + 2 * (b57 - (b56 << 1))))))));
            block[6] = (byte)(b61 + 2 * (b60 + 2 * (b63 + 2 * (b62 + 2 * (b65 + 2 * (b64 + 2 * (b67 - (b66 << 1))))))));
            block[7] = (byte)(b71 + 2 * (b70 + 2 * (b73 + 2 * (b72 + 2 * (b75 + 2 * (b74 + 2 * (b77 - (b76 << 1))))))));
        }

        private static ReadOnlySpan<byte> Shift1 =>
            [0x54, 0x53, 0x51, 0x4F, 0x4D, 0x4B, 0x49, 0x47, 0x46, 0x44, 0x42, 0x40, 0x3E, 0x3C, 0x3A, 0x39];
        private static ReadOnlySpan<byte> Shift2 =>
            [0x8C, 0x8B, 0x89, 0x87, 0x85, 0x83, 0x81, 0x7F, 0x7E, 0x7C, 0x7A, 0x78, 0x76, 0x74, 0x72, 0x71];
        private static ReadOnlySpan<byte> OffA =>
            [0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x09, 0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F, 0x10, 0x12, 0x13, 0x14, 0x16, 0x17, 0x19, 0x1A, 0x1B];
        private static ReadOnlySpan<byte> OffB =>
            [0x1C, 0x1D, 0x1E, 0x1F, 0x20, 0x21, 0x23, 0x24, 0x26, 0x27, 0x28, 0x29, 0x2B, 0x2C, 0x2D, 0x2E, 0x2F, 0x30, 0x31, 0x32, 0x33, 0x34, 0x36, 0x37];

        private static ReadOnlySpan<byte> SBox0 =>
        [
            14,4,13,1,2,15,11,8,3,10,6,12,5,9,0,7,
            0,15,7,4,14,2,13,1,10,6,12,11,9,5,3,8,
            4,1,14,8,13,6,2,11,15,12,9,7,3,10,5,0,
            15,12,8,2,4,9,1,7,5,11,3,14,10,0,6,13
        ];
        private static ReadOnlySpan<byte> SBox1 =>
        [
            15,1,8,14,6,11,3,4,9,7,2,13,12,0,5,10,
            3,13,4,7,15,2,8,14,12,0,1,10,6,9,11,5,
            0,14,7,11,10,4,13,1,5,8,12,6,9,3,2,15,
            13,8,10,1,3,15,4,2,11,6,7,12,0,5,14,9
        ];
        private static ReadOnlySpan<byte> SBox2 =>
        [
            10,0,9,14,6,3,15,5,1,13,12,7,11,4,2,8,
            13,7,0,9,3,4,6,10,2,8,5,14,12,11,15,1,
            13,6,4,9,8,15,3,0,11,1,2,12,5,10,14,7,
            1,10,13,0,6,9,8,7,4,15,14,3,11,5,2,12
        ];
        private static ReadOnlySpan<byte> SBox3 =>
        [
            7,13,14,3,0,6,9,10,1,2,8,5,11,12,4,15,
            13,8,11,5,6,15,0,3,4,7,2,12,1,10,14,9,
            10,6,9,0,12,11,7,13,15,1,3,14,5,2,8,4,
            3,15,0,6,10,1,13,8,9,4,5,11,12,7,2,14
        ];
        private static ReadOnlySpan<byte> SBox4 =>
        [
            2,12,4,1,7,10,11,6,8,5,3,15,13,0,14,9,
            14,11,2,12,4,7,13,1,5,0,15,10,3,9,8,6,
            4,2,1,11,10,13,7,8,15,9,12,5,6,3,0,14,
            11,8,12,7,1,14,2,13,6,15,0,9,10,4,5,3
        ];
        private static ReadOnlySpan<byte> SBox5 =>
        [
            12,1,10,15,9,2,6,8,0,13,3,4,14,7,5,11,
            10,15,4,2,7,12,9,5,6,1,13,14,0,11,3,8,
            9,14,15,5,2,8,12,3,7,0,4,10,1,13,11,6,
            4,3,2,12,9,5,15,10,11,14,1,7,6,0,8,13
        ];
        private static ReadOnlySpan<byte> SBox6 =>
        [
            4,11,2,14,15,0,8,13,3,12,9,7,5,10,6,1,
            13,0,11,7,4,9,1,10,14,3,5,12,2,15,8,6,
            1,4,11,13,12,3,7,14,10,15,6,8,0,5,9,2,
            6,11,13,8,1,4,10,7,9,5,0,15,14,2,3,12
        ];
        private static ReadOnlySpan<byte> SBox7 =>
        [
            13,2,8,4,6,15,11,1,10,9,3,14,5,0,12,7,
            1,15,13,8,10,3,7,4,12,5,6,11,0,14,9,2,
            7,11,4,1,9,12,14,2,0,6,10,13,15,3,5,8,
            2,1,14,7,4,10,8,13,15,12,9,0,3,5,6,11
        ];
    }
}
