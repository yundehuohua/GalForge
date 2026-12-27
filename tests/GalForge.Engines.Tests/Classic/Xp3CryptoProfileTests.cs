using System.Text;
using System.Text.Json;
using GalForge.Core.Catalog;
using GalForge.Core.Operations;

namespace GalForge.Engines.Tests.Classic;

public sealed class Xp3CryptoProfileTests
{
    private static readonly byte[] Plain =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        .. Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("xp3-profile-test-", 260)))
    ];

    [Fact]
    public async Task Xp3AutoDetectsKeylessProfileWithoutKeys()
    {
        IXp3Transform transform = Xp3CryptoScheme.CreateKeyless("yuzu");
        byte[] archive = BuildEncryptedXp3("image.png", Plain, transform);

        var format = new Xp3ArchiveFormat();
        using var source = new MemoryBinarySource(archive);
        var opened = await format.OpenAsync("auto.xp3", source, new OperationContext());
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (ArchiveEntry entry in session.EnumerateEntriesAsync(new OperationContext()))
            entries.Add(entry);
        ArchiveEntry file = Assert.Single(entries);
        using var data = (await session.OpenEntrySourceAsync(file.Id, new OperationContext())).Value;
        Assert.Equal(Plain, await data.ReadAllBytesBoundedAsync(1024 * 1024));
    }

    [Theory]
    [InlineData("akabei", "0x12345678")]
    [InlineData("mado", "0x89ABCDEF")]
    public async Task Xp3SeedProfilesValidateAndExtract(string profile, string seedText)
    {
        uint seed = Convert.ToUInt32(seedText, 16);
        IXp3Transform transform = Xp3CryptoScheme.CreateSeed(profile, seed);
        byte[] archive = BuildEncryptedXp3("image.png", Plain, transform);

        var format = new Xp3ArchiveFormat();
        using var source = new MemoryBinarySource(archive);
        Assert.Equal(DiagnosticCode.KeyRequired,
            (await format.OpenAsync("seeded.xp3", source, new OperationContext())).Error!.Code);

        var planResult = await Xp3SchemeValidator.LoadPlanAsync(
            "seeded.xp3",
            source,
            new ResourceLimits());
        Assert.True(planResult.IsSuccess, planResult.Error?.Message);
        Xp3ValidationPlan plan = planResult.Value;
        RuntimeKeyValidation valid = Xp3SchemeValidator.ValidateSeed(plan, profile, seed);
        Assert.True(valid.IsStronglyVerified, valid.Evidence);
        Assert.False(Xp3SchemeValidator.ValidateSeed(plan, profile, seed ^ 1).IsValid);

        string scheme = Xp3SchemeValidator.SerializeSeedScheme(profile, seed);
        var context = new OperationContext
        {
            Keys = Keys("xp3_cxdec_scheme", scheme)
        };
        await using var session = (await format.OpenAsync("seeded.xp3", source, context)).Value;
        using var data = (await session.OpenEntrySourceAsync(new ArchiveEntryId(0), context)).Value;
        Assert.Equal(Plain, await data.ReadAllBytesBoundedAsync(1024 * 1024));
    }

    [Fact]
    public async Task Xp3StripeAndXorOfflineDetectionFindsKeys()
    {
        byte[] stripeEncrypted = Plain.Select(value => (byte)((value - 1) ^ 0xA7)).ToArray();
        byte[] stripeArchive = BuildXp3("image.png", Plain, stripeEncrypted);
        using var stripeSource = new MemoryBinarySource(stripeArchive);
        Xp3ValidationPlan stripePlan = (await Xp3SchemeValidator.LoadPlanAsync(
            "stripe.xp3",
            stripeSource,
            new ResourceLimits())).Value;
        var stripeValidation = Xp3SchemeValidator.FindStripeScheme(stripePlan, out byte stripeKey);
        Assert.True(stripeValidation.IsStronglyVerified);
        Assert.Equal((byte)0xA7, stripeKey);

        IXp3Transform xor = Xp3CryptoScheme.Parse("""{"profile":"xor","key":"0x5A"}""");
        byte[] xorArchive = BuildEncryptedXp3("image.png", Plain, xor);
        using var xorSource = new MemoryBinarySource(xorArchive);
        Xp3ValidationPlan xorPlan = (await Xp3SchemeValidator.LoadPlanAsync(
            "xor.xp3",
            xorSource,
            new ResourceLimits())).Value;
        var xorValidation = Xp3SchemeValidator.FindSingleByteXor(xorPlan, out byte xorKey);
        Assert.True(xorValidation.IsStronglyVerified);
        Assert.Equal((byte)0x5A, xorKey);
    }

    [Fact]
    public async Task Xp3OpenValidatesNumericHexAdlerWithoutDecimalMisparse()
    {
        byte[] plain = [];
        for (int suffix = 0; suffix < 200000; suffix++)
        {
            byte[] candidate = [.. Plain, .. BitConverter.GetBytes(suffix)];
            if (Xp3SchemeValidator.Adler32(candidate).ToString("X8").All(char.IsAsciiDigit))
            {
                plain = candidate;
                break;
            }
        }
        Assert.NotEmpty(plain);

        IXp3Transform transform = Xp3CryptoScheme.Parse("""{"profile":"xor","key":"5A"}""");
        byte[] archive = BuildEncryptedXp3("image.png", plain, transform);
        using var source = new MemoryBinarySource(archive);
        var context = new OperationContext { Keys = Keys("xp3_cxdec_scheme", """{"profile":"xor","key":"5A"}""") };

        var opened = await new Xp3ArchiveFormat().OpenAsync("numeric-adlr.xp3", source, context);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        using var data = (await session.OpenEntrySourceAsync(new ArchiveEntryId(0), context)).Value;
        Assert.Equal(plain, await data.ReadAllBytesBoundedAsync(1024 * 1024));
    }

    [Fact]
    public async Task Xp3FullCxdecProfileParsesValidatesAndDecrypts()
    {
        uint[] controlBlock = Enumerable.Range(0, 1024)
            .Select(index => unchecked((uint)(index * 16777619) ^ 0xA5A5A5A5u))
            .ToArray();
        var scheme = new
        {
            profile = "cxdec",
            mask = 0xFFFF,
            offset = 37,
            prolog = new[] { 2, 1, 0 },
            odd = new[] { 0, 1, 2, 3, 4, 5 },
            even = new[] { 0, 1, 2, 3, 4, 5, 6, 7 },
            controlBlock
        };
        string json = JsonSerializer.Serialize(scheme);
        IXp3Transform transform = Xp3CryptoScheme.Parse(json);
        byte[] plain = [.. Plain, .. Enumerable.Range(0, 4096).Select(index => (byte)(index * 31))];
        byte[] archive = BuildEncryptedXp3("image.png", plain, transform);

        await using var source = new MemoryBinarySource(archive);
        Xp3ValidationPlan plan = (await Xp3SchemeValidator.LoadPlanAsync(
            "cxdec.xp3",
            source,
            new ResourceLimits())).Value;
        RuntimeKeyValidation validation = Xp3SchemeValidator.ValidateScheme(plan, json);
        Assert.True(validation.IsStronglyVerified, validation.Evidence);

        var format = new Xp3ArchiveFormat();
        var context = new OperationContext { Keys = Keys("xp3_cxdec_scheme", json) };
        await using var session = (await format.OpenAsync("cxdec.xp3", source, context)).Value;
        using var data = (await session.OpenEntrySourceAsync(new ArchiveEntryId(0), context)).Value;
        Assert.Equal(plain, await data.ReadAllBytesBoundedAsync(1024 * 1024));
    }

    private static byte[] BuildEncryptedXp3(string name, byte[] plain, IXp3Transform transform)
    {
        uint checksum = Xp3SchemeValidator.Adler32(plain);
        byte[] encrypted = (byte[])plain.Clone();
        transform.Apply(encrypted, checksum);
        return BuildXp3(name, plain, encrypted);
    }

    private static byte[] BuildXp3(string name, byte[] plain, byte[] encrypted)
    {
        static byte[] Chunk(string tag, byte[] data) =>
            [.. Encoding.ASCII.GetBytes(tag), .. L(data.Length), .. data];

        uint checksum = Xp3SchemeValidator.Adler32(plain);

        byte[] info =
        [
            .. BitConverter.GetBytes(0x80000000u),
            .. L(plain.Length),
            .. L(encrypted.Length),
            .. BitConverter.GetBytes((ushort)name.Length),
            .. Encoding.Unicode.GetBytes(name)
        ];
        byte[] segment = [.. I(0), .. L(19), .. L(plain.Length), .. L(encrypted.Length)];
        byte[] file = Chunk("File",
        [
            .. Chunk("info", info),
            .. Chunk("segm", segment),
            .. Chunk("adlr", BitConverter.GetBytes(checksum))
        ]);
        return
        [
            88, 80, 51, 13, 10, 32, 10, 26, 139, 103, 1,
            .. L(19 + encrypted.Length),
            .. encrypted,
            0,
            .. L(file.Length),
            .. file
        ];
    }

    private static DictionaryKeyMaterialProvider Keys(string name, string value)
    {
        var keys = new DictionaryKeyMaterialProvider();
        keys.SetForEngine("archive.xp3", name, value);
        return keys;
    }
}
