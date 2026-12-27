using System.Numerics;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;

namespace GalForge.Engines.Classic;

internal sealed record Hxv4DerivedShared(byte[] Key, byte[] Nonce1, byte[] Material);

internal sealed record Hxv4SchemeParameters(
    byte[] Key,
    byte[] Nonce0,
    byte[] Nonce1,
    byte[] Params,
    uint[] ControlTable,
    uint HolderLow,
    uint HolderHigh);

internal static class Hxv4Crypto
{
    public const int ParameterBytes = 22;
    public const int ControlWordCount = 1024;
    public const int ControlTableBytes = ControlWordCount * 4;
    public const ushort Nonce1Flag = 1;

    private static readonly byte[] DefaultArchiveSeed =
        [0xCE, 0xEA, 0xAF, 0x2C, 0xEF, 0xBE, 0xAD, 0xDE];

    private static readonly ulong[] KeccakRoundConstants =
    [
        0x0000000000000001, 0x0000000000008082, 0x800000000000808A, 0x8000000080008000,
        0x000000000000808B, 0x0000000080000001, 0x8000000080008081, 0x8000000000008009,
        0x000000000000008A, 0x0000000000000088, 0x0000000080008009, 0x000000008000000A,
        0x000000008000808B, 0x800000000000008B, 0x8000000000008089, 0x8000000000008003,
        0x8000000000008002, 0x8000000000000080, 0x000000000000800A, 0x800000008000000A,
        0x8000000080008081, 0x8000000000008080, 0x0000000080000001, 0x8000000080008008
    ];

    private static readonly int[] KeccakRotations =
    [
        0, 1, 62, 28, 27, 36, 44, 6, 55, 20, 3, 10, 43, 25,
        39, 41, 45, 15, 21, 8, 18, 2, 61, 56, 14
    ];

    public static Hxv4DerivedShared DeriveShared(byte[] parameterBytes, string warning, string prefix)
    {
        byte[] finalBootstrap = Encoding.Unicode.GetBytes(prefix + warning);
        byte[] salt = CxSponge.Hash(parameterBytes, 0x90, 0x06, 16);
        Argon2Parameters argonParameters = new Argon2Parameters.Builder(Argon2Parameters.Argon2i)
            .WithVersion(Argon2Parameters.Version13)
            .WithSalt(salt)
            .WithIterations(3)
            .WithMemoryAsKB(8)
            .WithParallelism(1)
            .Build();
        var generator = new Argon2BytesGenerator();
        generator.Init(argonParameters);
        byte[] material = new byte[64];
        generator.GenerateBytes(finalBootstrap, material);

        byte[] keyPart = DeriveKeyBlock(finalBootstrap, 32, 0);
        byte[] noncePart = DeriveKeyBlock(parameterBytes, 32, 1);
        byte[] key = new byte[32];
        byte[] nonce1 = new byte[24];
        for (int i = 0; i < 32; i++)
        {
            key[i] = (byte)(keyPart[i] ^ material[i]);
            if (i < 24) nonce1[i] = (byte)(noncePart[i] ^ material[i]);
        }
        return new Hxv4DerivedShared(key, nonce1, material);
    }

    public static byte[] DeriveNonce0(byte[] uniqueUtf16Le, byte[] archiveSeed)
    {
        Require(archiveSeed.Length >= 8, "HXV4 archive seed is truncated.");
        uint seed = BinaryPrimitives.ReadUInt32LittleEndian(archiveSeed);
        byte[] uniquePart = DeriveKeyBlock(uniqueUtf16Le, 32, 2);
        byte[] modifierPart = DeriveKeyBlock(archiveSeed, 32, seed);
        byte[] nonce = new byte[24];
        for (int i = 0; i < nonce.Length; i++)
            nonce[i] = (byte)(uniquePart[i] ^ modifierPart[i]);
        return nonce;
    }

    public static uint[] DeriveControlTable(byte[] parameterBytes, byte[] material)
    {
        Require(parameterBytes.Length == ParameterBytes, "Invalid HXV4 PARAMS length.");
        Require(material.Length == 64, "Invalid HXV4 KDF material length.");
        byte[] shake = CxSponge.Hash(material, 136, 0x1F, 0x2000);
        bool combine = (parameterBytes[17] & 1) != 0;
        uint[] table = new uint[ControlWordCount];
        Span<byte> word = stackalloc byte[4];
        for (int index = 0; index < table.Length; index++)
        {
            int offset = index * 4;
            shake.AsSpan(offset, 4).CopyTo(word);
            if (combine)
            {
                for (int i = 0; i < 4; i++)
                    word[i] ^= shake[0x1000 + offset + i];
            }
            table[index] = BinaryPrimitives.ReadUInt32LittleEndian(word);
        }
        return table;
    }

    public static byte[] DeriveKeyBlock(byte[] input, int size, uint seed)
    {
        Require(size is > 0 and <= 32 && size % 4 == 0, "Invalid HXV4 key-block size.");
        uint[] words = new uint[size / 4];
        uint state = unchecked(0x01000193u * (seed ^ 0x811C9DC5u));
        for (int index = 0; index < input.Length; index++)
        {
            uint value = input[index] ^ state;
            value ^= value >> 17;
            value = unchecked(value * 0xED5AD4BBu);
            value ^= value >> 11;
            value = unchecked(value * 0xAC4C1B51u);
            value ^= value >> 15;
            value = unchecked(value * 0x31848BABu);
            state = value ^ (value >> 14);
            words[index % words.Length] ^= state;
        }

        byte[] prehash = new byte[size];
        for (int index = 0; index < words.Length; index++)
            BinaryPrimitives.WriteUInt32LittleEndian(prehash.AsSpan(index * 4, 4), words[index]);

        var digest = new Blake2sDigest(size * 8);
        digest.BlockUpdate(input, 0, input.Length);
        digest.BlockUpdate(prehash, 0, prehash.Length);
        byte[] output = new byte[size];
        digest.DoFinal(output, 0);
        return output;
    }

    public static byte[] DecryptXChaCha20Poly1305(byte[] key, byte[] nonce, ReadOnlySpan<byte> sealedPayload)
    {
        Require(key.Length == 32 && nonce.Length == 24, "Invalid HXV4 XChaCha20 key or nonce length.");
        Require(sealedPayload.Length >= 16, "HXV4 special index is too short.");
        byte[] subkey = HChaCha20(key, nonce.AsSpan(0, 16));
        byte[] nonce12 = new byte[12];
        nonce.AsSpan(16, 8).CopyTo(nonce12.AsSpan(4));
        ReadOnlySpan<byte> tag = sealedPayload[..16];
        ReadOnlySpan<byte> ciphertext = sealedPayload[16..];
        byte[] plaintext = new byte[ciphertext.Length];
        using var aead = new ChaCha20Poly1305(subkey);
        aead.Decrypt(nonce12, ciphertext, tag, plaintext, ReadOnlySpan<byte>.Empty);
        return plaintext;
    }

    internal static byte[] EncryptXChaCha20Poly1305(byte[] key, byte[] nonce, ReadOnlySpan<byte> plaintext)
    {
        Require(key.Length == 32 && nonce.Length == 24, "Invalid HXV4 XChaCha20 key or nonce length.");
        byte[] subkey = HChaCha20(key, nonce.AsSpan(0, 16));
        byte[] nonce12 = new byte[12];
        nonce.AsSpan(16, 8).CopyTo(nonce12.AsSpan(4));
        byte[] sealedPayload = new byte[16 + plaintext.Length];
        using var aead = new ChaCha20Poly1305(subkey);
        aead.Encrypt(
            nonce12,
            plaintext,
            sealedPayload.AsSpan(16),
            sealedPayload.AsSpan(0, 16),
            ReadOnlySpan<byte>.Empty);
        return sealedPayload;
    }

    public static string SerializeScheme(Hxv4SchemeParameters scheme)
    {
        Require(scheme.Key.Length == 32, "Invalid HXV4 key length.");
        Require(scheme.Nonce0.Length == 24 && scheme.Nonce1.Length == 24, "Invalid HXV4 nonce length.");
        Require(scheme.Params.Length == ParameterBytes, "Invalid HXV4 PARAMS length.");
        Require(scheme.ControlTable.Length == ControlWordCount, "Invalid HXV4 control table length.");
        byte[] tableBytes = new byte[ControlTableBytes];
        for (int index = 0; index < scheme.ControlTable.Length; index++)
            BinaryPrimitives.WriteUInt32LittleEndian(
                tableBytes.AsSpan(index * 4, 4),
                scheme.ControlTable[index]);
        return "{"
            + "\"profile\":\"hxv4\","
            + $"\"key\":\"{Convert.ToHexString(scheme.Key).ToLowerInvariant()}\","
            + $"\"nonce0\":\"{Convert.ToHexString(scheme.Nonce0).ToLowerInvariant()}\","
            + $"\"nonce1\":\"{Convert.ToHexString(scheme.Nonce1).ToLowerInvariant()}\","
            + $"\"params\":\"{Convert.ToHexString(scheme.Params).ToLowerInvariant()}\","
            + $"\"controlTable\":\"{Convert.ToBase64String(tableBytes)}\","
            + $"\"holderLow\":{scheme.HolderLow},"
            + $"\"holderHigh\":{scheme.HolderHigh}"
            + "}";
    }

    public static bool IsValidParameterBytes(ReadOnlySpan<byte> value) =>
        value.Length == ParameterBytes
        && IsPermutation(value[..8], 8)
        && IsPermutation(value.Slice(8, 6), 6)
        && IsPermutation(value.Slice(14, 3), 3)
        && (value[17] >> 7) <= 1;

    public static byte[] DefaultArchiveSeedBytes() => (byte[])DefaultArchiveSeed.Clone();

    private static bool IsPermutation(ReadOnlySpan<byte> data, int length)
    {
        if (data.Length != length) return false;
        int seen = 0;
        foreach (byte value in data)
        {
            if (value >= length) return false;
            int bit = 1 << value;
            if ((seen & bit) != 0) return false;
            seen |= bit;
        }
        return seen == (1 << length) - 1;
    }

    private static byte[] HChaCha20(byte[] key, ReadOnlySpan<byte> nonce)
    {
        uint[] state = new uint[16];
        state[0] = 0x61707865;
        state[1] = 0x3320646E;
        state[2] = 0x79622D32;
        state[3] = 0x6B206574;
        for (int index = 0; index < 8; index++)
            state[4 + index] = BinaryPrimitives.ReadUInt32LittleEndian(key.AsSpan(index * 4, 4));
        for (int index = 0; index < 4; index++)
            state[12 + index] = BinaryPrimitives.ReadUInt32LittleEndian(nonce.Slice(index * 4, 4));

        for (int round = 0; round < 10; round++)
        {
            QuarterRound(state, 0, 4, 8, 12);
            QuarterRound(state, 1, 5, 9, 13);
            QuarterRound(state, 2, 6, 10, 14);
            QuarterRound(state, 3, 7, 11, 15);
            QuarterRound(state, 0, 5, 10, 15);
            QuarterRound(state, 1, 6, 11, 12);
            QuarterRound(state, 2, 7, 8, 13);
            QuarterRound(state, 3, 4, 9, 14);
        }

        byte[] result = new byte[32];
        for (int index = 0; index < 4; index++)
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(index * 4, 4), state[index]);
        for (int index = 0; index < 4; index++)
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(16 + index * 4, 4), state[12 + index]);
        return result;
    }

    private static void QuarterRound(uint[] state, int a, int b, int c, int d)
    {
        state[a] = unchecked(state[a] + state[b]);
        state[d] = BitOperations.RotateLeft(state[d] ^ state[a], 16);
        state[c] = unchecked(state[c] + state[d]);
        state[b] = BitOperations.RotateLeft(state[b] ^ state[c], 12);
        state[a] = unchecked(state[a] + state[b]);
        state[d] = BitOperations.RotateLeft(state[d] ^ state[a], 8);
        state[c] = unchecked(state[c] + state[d]);
        state[b] = BitOperations.RotateLeft(state[b] ^ state[c], 7);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    private sealed class CxSponge(int rate, byte domain)
    {
        private readonly ulong[] _state = new ulong[25];
        private int _position;

        public static byte[] Hash(ReadOnlySpan<byte> input, int rate, byte domain, int outputLength)
        {
            var sponge = new CxSponge(rate, domain);
            sponge.Absorb(input);
            return sponge.Squeeze(outputLength);
        }

        private void Absorb(ReadOnlySpan<byte> input)
        {
            int offset = 0;
            while (offset < input.Length)
            {
                int count = Math.Min(rate - _position, input.Length - offset);
                XorStateBytes(_state, _position, input.Slice(offset, count));
                _position += count;
                offset += count;
                if (_position == rate)
                {
                    KeccakF1600(_state);
                    _position = 0;
                }
            }
        }

        private byte[] Squeeze(int outputLength)
        {
            XorStateBytes(_state, _position, [domain]);
            int last = rate - 1;
            _state[last / 8] ^= 0x80UL << (8 * (last % 8));
            KeccakF1600(_state);
            byte[] output = new byte[outputLength];
            int offset = 0;
            while (offset < output.Length)
            {
                int count = Math.Min(rate, output.Length - offset);
                ReadStateBytes(_state, output.AsSpan(offset, count));
                offset += count;
                if (offset < output.Length) KeccakF1600(_state);
            }
            return output;
        }
    }

    private static void XorStateBytes(ulong[] state, int offset, ReadOnlySpan<byte> input)
    {
        for (int index = 0; index < input.Length; index++)
        {
            int position = offset + index;
            state[position / 8] ^= (ulong)input[index] << (8 * (position % 8));
        }
    }

    private static void ReadStateBytes(ulong[] state, Span<byte> output)
    {
        for (int index = 0; index < output.Length; index++)
            output[index] = (byte)(state[index / 8] >> (8 * (index % 8)));
    }

    private static void KeccakF1600(ulong[] state)
    {
        Span<ulong> c = stackalloc ulong[5];
        Span<ulong> d = stackalloc ulong[5];
        Span<ulong> b = stackalloc ulong[25];
        foreach (ulong roundConstant in KeccakRoundConstants)
        {
            for (int x = 0; x < 5; x++)
                c[x] = state[x] ^ state[x + 5] ^ state[x + 10] ^ state[x + 15] ^ state[x + 20];
            for (int x = 0; x < 5; x++)
                d[x] = c[(x + 4) % 5] ^ BitOperations.RotateLeft(c[(x + 1) % 5], 1);
            for (int y = 0; y < 5; y++)
            {
                for (int x = 0; x < 5; x++)
                    state[x + 5 * y] ^= d[x];
            }

            b.Clear();
            for (int y = 0; y < 5; y++)
            {
                for (int x = 0; x < 5; x++)
                {
                    int nextX = y;
                    int nextY = (2 * x + 3 * y) % 5;
                    b[nextX + 5 * nextY] =
                        BitOperations.RotateLeft(state[x + 5 * y], KeccakRotations[x + 5 * y]);
                }
            }
            for (int y = 0; y < 5; y++)
            {
                for (int x = 0; x < 5; x++)
                {
                    int at = x + 5 * y;
                    int right = (x + 1) % 5 + 5 * y;
                    int right2 = (x + 2) % 5 + 5 * y;
                    state[at] = b[at] ^ ((~b[right]) & b[right2]);
                }
            }
            state[0] ^= roundConstant;
        }
    }
}
