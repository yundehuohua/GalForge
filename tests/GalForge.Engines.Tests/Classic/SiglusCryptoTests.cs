using System.Buffers.Binary;
using GalForge.Core.IO;

namespace GalForge.Engines.Tests.Classic;

public sealed class SiglusCryptoTests
{
    [Fact]
    public void DecodesEasyTableLzssSceneHeader()
    {
        byte[] plain = BuildScenePlain();
        byte[] packed = BuildLiteralLzss(plain);
        byte[] key = Convert.FromHexString("B91D47E6BD0D09BFE7E8FD7EAC17FD3A");
        byte[] encoded = new byte[packed.Length];
        for (int i = 0; i < packed.Length; i++)
            encoded[i] = (byte)(packed[i] ^ SiglusCrypto.EasyTable[i & 255] ^ key[i & 15]);

        Assert.True(SiglusCrypto.TryDecodeEntry(encoded, key, out byte[] decoded));
        Assert.Equal(plain, decoded);
        Assert.True(SiglusCrypto.LooksLikeScenePayload(decoded));

        byte[] wrong = (byte[])key.Clone();
        wrong[5] ^= 0x40;
        Assert.False(SiglusCrypto.TryDecodeEntry(encoded, wrong, out byte[] garbage) &&
                     SiglusCrypto.LooksLikeScenePayload(garbage));
    }

    [Fact]
    public void ValidatesSceneWithDeferredStringTableLayout()
    {
        byte[] plain = new byte[240];
        void Put(int index, uint value) =>
            BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(index * 4), value);
        Put(0, 132);
        Put(1, 140);
        Put(2, 16);
        Put(3, 132);
        Put(4, 2);
        Put(5, 220);
        Put(6, 2);
        Put(7, 156);
        Put(8, 1);
        Put(9, 160);
        Put(10, 1);
        Put(11, 164);
        Put(13, 164);
        Put(15, 164);
        Put(17, 164);
        Put(19, 164);
        Put(21, 164);
        Put(23, 164);
        Put(25, 164);
        Put(27, 164);
        Put(29, 164);
        Put(31, 164);

        byte[] packed = BuildLiteralLzss(plain);
        byte[] key = Convert.FromHexString("B5064A2CADEA8AE567137135216B6F23");
        byte[] encoded = new byte[packed.Length];
        for (int i = 0; i < packed.Length; i++)
            encoded[i] = (byte)(packed[i] ^ SiglusCrypto.EasyTable[i & 255] ^ key[i & 15]);

        Assert.True(SiglusCrypto.LooksLikeScenePayload(plain));
        var sample = new SiglusSceneKeyValidator.Sample(encoded, encoded.Length);
        var validation = SiglusSceneKeyValidator.Validate(sample, key);
        Assert.True(validation.IsValid);
        Assert.True(validation.IsStronglyVerified);
    }

    [Fact]
    public void DerivesAngouKeyByCyclicXorWithTemplate()
    {
        byte[] angou = "ABCDEFGH12345678"u8.ToArray();
        Assert.True(SiglusCrypto.TryDeriveKeyFromAngou(angou, out byte[] key));
        byte[] expected = Convert.FromHexString("3659C9732EB509BAE44CF26AA234EC7C");
        for (int i = 0; i < 16; i++) expected[i] ^= angou[i];
        Assert.Equal(expected, key);
    }

    [Fact]
    public void RecoversKeyFromSyntheticPe32ImmediatePattern()
    {
        byte[] expected = Convert.FromHexString("00112233445566778899AABBCCDDEEFF");
        byte[] pe = BuildPeWithKeyPattern(expected);
        using var source = new MemoryBinarySource(pe);
        Assert.True(SiglusExecutableKeyRecovery.TryRecover(source, out byte[] key, out _));
        Assert.Equal(expected, key);
    }

    private static byte[] BuildScenePlain()
    {
        byte[] plain = new byte[140];
        BinaryPrimitives.WriteInt32LittleEndian(plain.AsSpan(0), 132);
        BinaryPrimitives.WriteInt32LittleEndian(plain.AsSpan(4), 132);
        BinaryPrimitives.WriteInt32LittleEndian(plain.AsSpan(8), 8);
        BinaryPrimitives.WriteInt32LittleEndian(plain.AsSpan(12), 132);
        BinaryPrimitives.WriteInt32LittleEndian(plain.AsSpan(16), 0);
        BinaryPrimitives.WriteInt32LittleEndian(plain.AsSpan(20), 132);
        BinaryPrimitives.WriteInt32LittleEndian(plain.AsSpan(24), 0);
        return plain;
    }

    private static byte[] BuildLiteralLzss(byte[] plain)
    {
        int arcSize = 8 + ((plain.Length + 7) / 8) * 9;
        var data = new List<byte>();
        byte[] header = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(header, arcSize);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), plain.Length);
        data.AddRange(header);
        for (int i = 0; i < plain.Length; i += 8)
        {
            data.Add(0xFF);
            for (int j = 0; j < 8; j++)
                data.Add(i + j < plain.Length ? plain[i + j] : (byte)0);
        }
        return data.ToArray();
    }

    private static byte[] BuildPeWithKeyPattern(byte[] key)
    {
        byte[] pe = new byte[0x600];
        pe[0] = (byte)'M';
        pe[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(0x3C), 0x40);
        pe[0x40] = (byte)'P';
        pe[0x41] = (byte)'E';
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(0x46), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(0x54), 0xE0);
        int optional = 0x58;
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(optional), 0x10B);
        BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(optional + 28), 0x400000);
        int section = optional + 0xE0;
        BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(section + 12), 0x1000);
        BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(section + 16), 0x400);
        BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(section + 20), 0x200);
        BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(section + 36), 0x60000020);

        int position = 0x200;
        const int displacement = -32;
        for (int i = 0; i < 16; i++)
        {
            pe[position++] = 0xB0;
            pe[position++] = key[i];
            pe[position++] = 0x88;
            pe[position++] = 0x45;
            pe[position++] = unchecked((byte)(displacement + i));
        }
        while (position < 0x400 - 11 - 0x20) pe[position++] = 0x90;
        // The scanner reads the stack displacement directly from the signature.
        pe[position++] = 0x8A;
        pe[position++] = 0x44;
        pe[position++] = 0x0D;
        pe[position++] = unchecked((byte)displacement);
        pe[position++] = 0x8D;
        pe[position++] = 0x52;
        pe[position++] = 0x01;
        pe[position++] = 0x30;
        pe[position++] = 0x42;
        pe[position++] = 0xFF;
        pe[position++] = 0x41;
        return pe;
    }
}
