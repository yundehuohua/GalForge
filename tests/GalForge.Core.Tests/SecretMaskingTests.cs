using GalForge.Core.Catalog;

namespace GalForge.Core.Tests;

public sealed class SecretMaskingTests
{
    [Fact]
    public void PassphrasesAndJsonSchemesAreFullyHidden()
    {
        string passphrase = SecretMasking.Mask("MySecretPass");
        Assert.DoesNotContain("MySecret", passphrase, StringComparison.Ordinal);
        Assert.DoesNotContain("Pass", passphrase, StringComparison.Ordinal);
        Assert.All(passphrase, ch => Assert.Equal('●', ch));

        string json = SecretMasking.Mask("""{"baseKey":"0xA5B9AC6B","mask":"0x5D"}""");
        Assert.DoesNotContain("baseKey", json, StringComparison.Ordinal);
        Assert.DoesNotContain("A5B9AC6B", json, StringComparison.Ordinal);
    }

    [Fact]
    public void LongHexKeysKeepOnlyAShortFingerprint()
    {
        const string key = "00112233445566778899AABBCCDDEEFF";
        Assert.Equal("0011…EEFF", SecretMasking.Mask(key));
        Assert.Equal("0011…eeff", SecretMasking.Mask(key.ToLowerInvariant()));
    }
}
