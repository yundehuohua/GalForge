using GalForge.Engines.Modern;

namespace GalForge.Engines.Tests.Modern;

public sealed class RpgMakerKeyValidatorTests
{
    [Fact]
    public void RpgMakerKeyValidatorChecksDecryptedHeaderSignature()
    {
        byte[] key = Convert.FromHexString("00112233445566778899AABBCCDDEEFF");
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0, 0, 0, 0, 0];
        byte[] media = new byte[32];
        "RPGMV\0\0\0"u8.CopyTo(media);
        for (int i = 0; i < 16; i++) media[16 + i] = (byte)(png[i] ^ key[i]);

        var ok = RpgMakerKeyValidator.ValidateMediaHeader(media, Convert.ToHexString(key));
        Assert.True(ok.IsValid, ok.Evidence);
        Assert.True(ok.Strong);
        Assert.False(RpgMakerKeyValidator.ValidateMediaHeader(media, "FFEEDDCCBBAA99887766554433221100").IsValid);
        Assert.False(RpgMakerKeyValidator.ValidateMediaHeader(media, "not-hex").IsValid);
    }
}
