using System.Text;
using GalForge.Core.Operations;

namespace GalForge.Engines.Tests.Classic;

public sealed class Xp3KnownCxTests
{
    private static readonly byte[] RetryPlain = Encoding.ASCII.GetBytes(
        "cxdec-rng-retry-regression-vector-0123456789abcdefghijklmnopqrstuvwxyz-49");
    private const uint RetryChecksum = 0xE4C91B00u;
    private const string RetryCipherHex =
        "f0ebf7f6f0bee1fdf4bee1f6e7e1eabee1f6f4e1f6e0e0fafcfdbee5f6f0e7fce1bea3a2a1a0a7a6a5a4abaa" +
        "f2f1f0f7f6f5f4fbfaf9f8fffefdfce3e2e1e0e7e6e5e4ebeae9bea7aa";

    [Fact]
    public async Task KnownCxdecAutoDetectsOnOpenAndDecryptsRngRetryVector()
    {
        byte[] cipher = Convert.FromHexString(RetryCipherHex);
        Assert.Equal(RetryChecksum, Xp3SchemeValidator.Adler32(RetryPlain));
        byte[] archive = BuildXp3("regression.txt", RetryPlain, cipher, RetryChecksum);

        using var source = new MemoryBinarySource(archive);
        var format = new Xp3ArchiveFormat();
        var opened = await format.OpenAsync("known-cxdec.xp3", source, new OperationContext());
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (ArchiveEntry entry in session.EnumerateEntriesAsync(new OperationContext()))
            entries.Add(entry);
        ArchiveEntry file = Assert.Single(entries);
        using var data = (await session.OpenEntrySourceAsync(file.Id, new OperationContext())).Value;
        Assert.Equal(RetryPlain, await data.ReadAllBytesBoundedAsync(1024 * 1024));
    }

    [Fact]
    public async Task ValidatorFindsBundledKnownSchemeAndSerializesReference()
    {
        byte[] cipher = Convert.FromHexString(RetryCipherHex);
        byte[] archive = BuildXp3("regression.txt", RetryPlain, cipher, RetryChecksum);
        using var source = new MemoryBinarySource(archive);

        Xp3ValidationPlan plan = (await Xp3SchemeValidator.LoadPlanAsync(
            "known-cxdec.xp3",
            source,
            new ResourceLimits())).Value;
        IReadOnlyList<string> found = Xp3SchemeValidator.FindKeylessSchemes(plan);
        string reference = Assert.Single(found, json => json.Contains("\"known\"", StringComparison.Ordinal));
        Assert.Contains("9 -Nine- Kokonotsu Kokonoka Kokonoiro", reference, StringComparison.Ordinal);

        IXp3Transform transform = Xp3CryptoScheme.Parse(reference);
        byte[] decoded = (byte[])cipher.Clone();
        transform.Apply(decoded, RetryChecksum);
        Assert.Equal(RetryPlain, decoded);

        Xp3KnownCxScheme known = Assert.Single(
            Xp3KnownCxSchemes.All,
            scheme => scheme.Name == "9 -Nine- Kokonotsu Kokonoka Kokonoiro");
        Assert.True(known.HasControlBlock);
        Assert.Equal(0x206u, known.Mask);
        Assert.Equal(0x4Du, known.Offset);
        Assert.Equal([2, 1, 0], known.Prolog);
    }

    [Fact]
    public void BundledDatabaseCoversMultipleDistinctSchemes()
    {
        var names = Xp3KnownCxSchemes.All.Select(scheme => scheme.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("9 -Nine- Kokonotsu Kokonoka Kokonoiro", names);
        Assert.Contains("9-nine- Yukiiro / ShinShou (extracted from embedded cxdec_tpm.dll)", names);
        Assert.True(Xp3KnownCxSchemes.All.Count >= 110);
        Assert.True(Xp3KnownCxSchemes.Detectable.Count() >= 80);
    }

    [Fact]
    public async Task ZeroLengthProtectedEntryDoesNotRequireKey()
    {
        byte[] archive = BuildXp3("empty.tjs", [], [], 0);
        using var source = new MemoryBinarySource(archive);
        var opened = await new Xp3ArchiveFormat().OpenAsync(
            "zero-length.xp3",
            source,
            new OperationContext());
        Assert.True(opened.IsSuccess, opened.Error?.Message);

        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (ArchiveEntry entry in session.EnumerateEntriesAsync(new OperationContext()))
            entries.Add(entry);
        ArchiveEntry file = Assert.Single(entries);
        Assert.Equal(0, file.UnpackedSize);
        using var data = (await session.OpenEntrySourceAsync(file.Id, new OperationContext())).Value;
        Assert.Empty(await data.ReadAllBytesBoundedAsync(1024));
    }

    [Fact]
    public void TpmSignatureControlBlockIsReadAndInverted()
    {
        string path = Path.Combine(Path.GetTempPath(), $"galforge-tpm-{Guid.NewGuid():N}.tpm");
        try
        {
            byte[] data = new byte[0x40 + 0x400 * 4 + 16];
            byte[] signature = " Encryption control block"u8.ToArray();
            for (int word = 0; word < 0x400; word++)
                BitConverter.GetBytes(unchecked(0xA5A50000u + (uint)word))
                    .CopyTo(data, 0x40 + word * 4);
            signature.CopyTo(data, 0x40);
            File.WriteAllBytes(path, data);

            uint[]? control = Xp3KnownCxSchemes.TryReadTpmControlBlock(path);
            Assert.NotNull(control);
            Assert.Equal(0x400, control!.Length);
            Assert.Equal(unchecked(~BitConverter.ToUInt32(signature, 0)), control[0]);
            Assert.Equal(unchecked(~(0xA5A50000u + 0x3FF)), control[0x3FF]);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void UnknownKnownSchemeReferenceIsRejected()
    {
        Assert.Throws<FormatException>(() =>
            Xp3CryptoScheme.Parse("""{"profile":"cxdec","known":"no such scheme"}"""));
    }

    private static byte[] BuildXp3(string name, byte[] plain, byte[] encrypted, uint checksum)
    {
        static byte[] Chunk(string tag, byte[] data) =>
            [.. Encoding.ASCII.GetBytes(tag), .. L(data.Length), .. data];

        byte[] info =
        [
            .. BitConverter.GetBytes(0x80000000u),
            .. L(plain.Length),
            .. L(encrypted.Length),
            .. BitConverter.GetBytes((ushort)name.Length),
            .. Encoding.Unicode.GetBytes(name)
        ];
        byte[] segment = [.. BitConverter.GetBytes(0u), .. L(19), .. L(plain.Length), .. L(encrypted.Length)];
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

    private static byte[] L(long value) => BitConverter.GetBytes(value);
}
