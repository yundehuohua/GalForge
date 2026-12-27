using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

internal static class KifTestArchive
{
    public const string Key = "CODE";
    private const string Letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    public static byte[] Build(int entryCount = 12)
    {
        int count = entryCount + 1;
        long tocLength = count * 72L;
        long dataStart = 8 + tocLength;
        byte[] payload = "ABCDEFGHI"u8.ToArray();
        byte[] file = new byte[dataStart + payload.Length];
        "KIF\0"u8.CopyTo(file);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), (uint)count);
        "__key__.dat\0"u8.CopyTo(file.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(8 + 64), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(8 + 68), 42);
        payload.CopyTo(file.AsSpan((int)dataStart));

        uint seed = ComputeSeed(Key);
        var cipher = new KifBlowfish(FirstRandom(42));
        for (int i = 1; i <= entryCount; i++)
        {
            int p = 8 + i * 72;
            byte[] name = EncodeName($"img{i:D3}.png", i, seed);
            name.CopyTo(file.AsSpan(p));
            byte[] block = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(0), (uint)dataStart);
            BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(4), (uint)payload.Length);
            cipher.Encrypt(block);
            uint encPos = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(0));
            uint encLen = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(4));
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(p + 64), unchecked(encPos - (uint)i));
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(p + 68), encLen);
        }
        return file;
    }

    private static byte[] EncodeName(string plain, int index, uint seed)
    {
        byte[] name = new byte[64];
        Encoding.ASCII.GetBytes(plain).CopyTo(name, 0);
        uint r = FirstRandom(unchecked(seed + (uint)index));
        int shift = (byte)(r + (r >> 8) + (r >> 16) + (r >> 24));
        for (int j = 0; j < name.Length; j++)
        {
            int p = Letters.IndexOf((char)name[j]);
            if (p >= 0)
            {
                int k = ((51 - p - shift - j) % 52 + 52) % 52;
                name[j] = (byte)Letters[k];
            }
        }
        return name;
    }

    private static uint ComputeSeed(string code)
    {
        uint seed = uint.MaxValue;
        foreach (char ch in code)
        {
            seed ^= (uint)ch << 24;
            for (int j = 0; j < 8; j++) seed = (seed << 1) ^ ((seed >> 31) * 0x04c11db7u);
            seed = ~seed;
        }
        return seed;
    }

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

public sealed class KeyValidatorTests
{
    private static byte[] BuildSiglusPck(byte[] encryptedChunk)
    {
        byte[] scene =
        [
            .. I(92), .. new byte[48], .. I(92), .. I(1), .. I(100), .. I(1),
            .. I(102), .. I(1), .. I(110), .. I(1), .. I(0), .. I(0),
            .. I(0), .. I(1), 97, 0, .. I(0), .. I(encryptedChunk.Length), .. encryptedChunk
        ];
        scene[84] = 1;
        return scene;
    }

    [Fact]
    public void SiglusKeyValidatorAcceptsCorrectLzssKeyAndRejectsWrongKey()
    {
        byte[] key = [0x10, 0x32, 0x54, 0x76, 0x98, 0xBA, 0xDC, 0xFE, 0x01, 0x23, 0x45, 0x67, 0x89, 0xAB, 0xCD, 0xEF];
        byte[] scene = BuildSceneHeaderPlain();
        byte[] plainChunk = BuildLiteralLzssChunk(scene);
        byte[] encryptedChunk = new byte[plainChunk.Length];
        for (int i = 0; i < plainChunk.Length; i++)
        {
            encryptedChunk[i] = (byte)(plainChunk[i] ^ SiglusCrypto.EasyTable[i & 255] ^ key[i % key.Length]);
        }

        using var source = new MemoryBinarySource(BuildSiglusPck(encryptedChunk));
        var sample = SiglusSceneKeyValidator.TryReadSample(source, Default.Limits);
        Assert.True(sample.IsSuccess, sample.Error?.Message);
        Assert.Equal(plainChunk.Length, sample.Value.EntryLength);

        var valid = SiglusSceneKeyValidator.Validate(sample.Value, key);
        Assert.True(valid.IsValid, $"{valid.Evidence} plain={plainChunk.Length} sample={sample.Value.Data.Length} entry={sample.Value.EntryLength}");
        Assert.True(valid.Strong);

        byte[] wrong = key.Select(b => (byte)(b ^ 1)).ToArray();
        Assert.False(SiglusSceneKeyValidator.Validate(sample.Value, wrong).IsValid);
        Assert.True(SiglusSceneKeyValidator.ValidateHex(sample.Value, Convert.ToHexString(key)).IsValid);
        Assert.False(SiglusSceneKeyValidator.ValidateHex(sample.Value, "not-a-key").IsValid);
    }

    private static byte[] BuildSceneHeaderPlain()
    {
        byte[] plain = new byte[140];
        BitConverter.GetBytes(132).CopyTo(plain, 0);
        BitConverter.GetBytes(132).CopyTo(plain, 4);
        BitConverter.GetBytes(8).CopyTo(plain, 8);
        BitConverter.GetBytes(132).CopyTo(plain, 12);
        BitConverter.GetBytes(0).CopyTo(plain, 16);
        BitConverter.GetBytes(132).CopyTo(plain, 20);
        BitConverter.GetBytes(0).CopyTo(plain, 24);
        return plain;
    }

    private static byte[] BuildLiteralLzssChunk(byte[] plain)
    {
        int arcSize = 8 + ((plain.Length + 7) / 8) * 9;
        var data = new List<byte>();
        data.AddRange(I(arcSize));
        data.AddRange(I(plain.Length));
        for (int i = 0; i < plain.Length; i += 8)
        {
            data.Add(0xFF);
            for (int j = 0; j < 8; j++)
                data.Add(i + j < plain.Length ? plain[i + j] : (byte)0);
        }
        return data.ToArray();
    }

    [Fact]
    public void CatSystem2KeyValidatorAcceptsVectorKeyAndRejectsWrongPassphrase()
    {
        using var source = new MemoryBinarySource(KifTestArchive.Build());

        var ok = CatSystem2KeyValidator.Validate(source, KifTestArchive.Key, Default.Limits);
        Assert.True(ok.IsValid, ok.Evidence);
        Assert.True(ok.Strong);
        Assert.False(CatSystem2KeyValidator.Validate(source, "WRONG", Default.Limits).IsValid);
        Assert.False(CatSystem2KeyValidator.Validate(source, "", Default.Limits).IsValid);
    }

    [Fact]
    public void KifBlowfishEncryptAndDecryptRoundTrip()
    {
        var cipher = new KifBlowfish(0x12345678u);
        byte[] block = [1, 2, 3, 4, 5, 6, 7, 8];
        byte[] original = (byte[])block.Clone();
        cipher.Encrypt(block);
        Assert.NotEqual(original, block);
        cipher.Decrypt(block);
        Assert.Equal(original, block);
    }

    [Fact]
    public async Task KifFixtureRoundTripsThroughActualArchiveParser()
    {
        using var source = new MemoryBinarySource(KifTestArchive.Build());
        var format = new CatSystem2IntArchiveFormat();
        var opened = await format.OpenAsync("test.int", source, With("v_code2", KifTestArchive.Key));
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(Default)) entries.Add(entry);
        Assert.Equal(12, entries.Count);
        Assert.All(entries, e => Assert.EndsWith(".png", e.NormalizedPath, StringComparison.OrdinalIgnoreCase));
    }
}
