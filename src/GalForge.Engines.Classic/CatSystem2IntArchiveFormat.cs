using System.Numerics;

namespace GalForge.Engines.Classic;

public sealed class CatSystem2IntArchiveFormat() : ClassicArchive("archive.catsystem2.int", "KIF INT", "CatSystem2", ".int")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        s.Length >= 8 && Magic(s, "KIF\0"u8);

    protected override bool HasProtection(string name, IBinarySource source) => Magic(source, "__key__.dat\0"u8, 8);

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(4), c.Limits.MaxEntryCount);
        var toc = Bytes(s, 8, count * 72L, c.Limits.MaxIndexBytes);
        KifBlowfish? cipher = null;
        uint seed = 0;
        int marker = -1;
        for (int i = 0; i < count; i++)
        {
            if (!toc.AsSpan(i * 72, 12).SequenceEqual("__key__.dat\0"u8)) continue;
            Require(marker < 0);
            marker = i;
            string code = Key(c, "v_code2") ?? throw Protected(true, "v_code2");
            if (string.IsNullOrWhiteSpace(code)) throw Protected(false, "v_code2");
            seed = uint.MaxValue;
            foreach (var ch in code)
            {
                seed ^= (uint)ch << 24;
                for (int j = 0; j < 8; j++) seed = (seed << 1) ^ ((seed >> 31) * 0x04c11db7u);
                seed = ~seed;
            }
            cipher = new(FirstRandom(U32(toc, i * 72 + 68)));
        }

        for (int i = 0; i < count; i++)
        {
            if (i == marker) continue;
            int p = i * 72;
            if (cipher != null)
            {
                const string letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
                uint r = FirstRandom(seed + (uint)i);
                int shift = (byte)(r + (r >> 8) + (r >> 16) + (r >> 24));
                for (int j = 0; j < 64; j++)
                {
                    int k = letters.IndexOf((char)toc[p + j]);
                    if (k >= 0) toc[p + j] = (byte)letters[51 - (shift + j + k) % 52];
                }
                BinaryPrimitives.WriteUInt32LittleEndian(toc.AsSpan(p + 64), U32(toc, p + 64) + (uint)i);
                cipher.Decrypt(toc.AsSpan(p + 64, 8));
            }
            long pos = U32(toc, p + 64), length = U32(toc, p + 68);
            if (cipher != null && (pos < 8L + toc.Length || pos + length > s.Length))
                throw Protected(false, "v_code2");
            Require(pos >= 8L + toc.Length);
            yield return new(Name(toc.AsSpan(p, 64)), pos, length, Decode: cipher == null ? null : ctx =>
            {
                var data = Bytes(s, pos, length, ctx.Limits.MaxMemoryCacheBytes);
                cipher.Decrypt(data);
                return data;
            });
        }
    }

    // KIF uses only the first output of the 1999 MT19937 initializer.
    private static uint FirstRandom(uint seed)
    {
        uint Word()
        {
            uint hi = seed & 0xffff0000;
            seed = seed * 69069 + 1;
            uint value = hi | (seed >> 16);
            seed = seed * 69069 + 1;
            return value;
        }
        uint pair = (Word() & 0x80000000) | (Word() & 0x7fffffff);
        for (int i = 2; i < 397; i++) Word();
        uint x = Word() ^ (pair >> 1) ^ ((pair & 1) * 0x9908b0df);
        x ^= x >> 11;
        x ^= (x << 7) & 0x9d2c5680;
        x ^= (x << 15) & 0xefc60000;
        return x ^ (x >> 18);
    }
}

// Blowfish with little-endian input/output words as used in KIF.
internal sealed class KifBlowfish
{
    private static readonly uint[] Initial = PiWords();
    private readonly uint[] _state = (uint[])Initial.Clone();

    public KifBlowfish(uint key)
    {
        for (int i = 0; i < 18; i++) _state[i] ^= BinaryPrimitives.ReverseEndianness(key);
        uint a = 0, b = 0;
        for (int i = 0; i < _state.Length; i += 2)
        {
            (a, b) = Block(a, b, false);
            _state[i] = a;
            _state[i + 1] = b;
        }
    }

    private (uint, uint) Block(uint a, uint b, bool reverse)
    {
        int p = reverse ? 17 : 0, step = reverse ? -1 : 1;
        for (int i = 0; i < 16; i++, p += step)
        {
            a ^= _state[p];
            uint f = _state[18 + (a >> 24)] + _state[274 + ((a >> 16) & 255)];
            f = (f ^ _state[530 + ((a >> 8) & 255)]) + _state[786 + (a & 255)];
            (a, b) = (b ^ f, a);
        }
        return (b ^ _state[p + step], a ^ _state[p]);
    }

    public void Decrypt(Span<byte> data)
    {
        while (data.Length >= 8)
        {
            var (left, right) = Block(U32(data, 0), U32(data, 4), true);
            BinaryPrimitives.WriteUInt32LittleEndian(data, left);
            BinaryPrimitives.WriteUInt32LittleEndian(data[4..], right);
            data = data[8..];
        }
    }

    // Compute the standard P/S constants once via Machin's formula, with 64 guard bits.
    private static uint[] PiWords()
    {
        uint[] words = new uint[18 + 1024];
        var scale = BigInteger.One << (words.Length * 32 + 64);
        BigInteger Atan(int q)
        {
            BigInteger sum = 0, power = scale / q;
            for (int n = 1; power != 0; n += 2, power /= -q * q) sum += power / n;
            return sum;
        }
        BigInteger digits = (16 * Atan(5) - 4 * Atan(239)) >> 64;
        for (int i = words.Length - 1; i >= 0; i--, digits >>= 32)
            words[i] = (uint)(digits & uint.MaxValue);
        return words;
    }
}
