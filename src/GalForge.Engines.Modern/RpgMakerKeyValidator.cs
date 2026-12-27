using GalForge.Core.Catalog;

namespace GalForge.Engines.Modern;

public static class RpgMakerKeyValidator
{
    private static readonly byte[] RpgMvSignature = "RPGMV\0\0\0"u8.ToArray();

    public static RuntimeKeyValidation ValidateMediaHeader(ReadOnlySpan<byte> encryptedWithHeader, string? hexKey)
    {
        if (encryptedWithHeader.Length < RpgMakerHeaderHelper.HeaderLength + 16) return RuntimeKeyValidation.Invalid;
        if (!encryptedWithHeader[..RpgMvSignature.Length].SequenceEqual(RpgMvSignature))
        {
            return RuntimeKeyValidation.Invalid;
        }
        if (!RpgMakerHeaderHelper.TryParseHexKey16(hexKey, out byte[] key)) return RuntimeKeyValidation.Invalid;

        Span<byte> plain = stackalloc byte[16];
        for (int i = 0; i < 16; i++)
        {
            plain[i] = (byte)(encryptedWithHeader[RpgMakerHeaderHelper.HeaderLength + i] ^ key[i]);
        }

        if (RpgMakerHeaderHelper.LooksLikePng(plain))
        {
            return new RuntimeKeyValidation(true, true, "RPG Maker 解密后 PNG 文件头校验通过", 0.99);
        }
        if (RpgMakerHeaderHelper.LooksLikeOgg(plain))
        {
            return new RuntimeKeyValidation(true, true, "RPG Maker 解密后 Ogg 文件头校验通过", 0.99);
        }
        if (RpgMakerHeaderHelper.LooksLikeM4a(plain))
        {
            return new RuntimeKeyValidation(true, true, "RPG Maker 解密后 M4A 文件头校验通过", 0.99);
        }
        return RuntimeKeyValidation.Invalid;
    }
}
