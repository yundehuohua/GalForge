namespace GalForge.Engines.Tests.Classic;

public sealed class PacVerTests
{
    private static readonly PacVerArchiveFormat Format = new();
    private static byte[] Header => [.. "PAC VER-1.00"u8, .. I(0)];

    private static byte[] Record(string name, long pos, byte[] data)
    {
        return [.. Encoding.ASCII.GetBytes(name.PadRight(32, '\0')), .. L(pos + 32),
            .. BitConverter.GetBytes((ushort)(pos + 32)), .. L(data.Length),
            .. BitConverter.GetBytes((ushort)data.Length), .. data];
    }

    private static byte[] Quick(byte distance = 32) =>
        [0x5f, .. I(26), .. I(15), .. I(unchecked((int)0x80000100)), .. "UnityFS\0"u8, distance, 1,2,3,4];

    [Fact]
    public async Task MixedRawAndQuickLzRecords()
    {
        byte[] first = Record("first", 16, "UnityFS\0raw"u8.ToArray());
        byte[] file = [.. Header, .. first, .. Record("second", 16 + first.Length, Quick())];
        using var source = new MemoryBinarySource(file);
        Assert.False(Format.Probe("a.pac", source, new() { MaxProbeBytes = 15 }).IsMatch);
        await using var session = (await Format.OpenAsync("a.pac", source, Default)).Value;
        var paths = new List<string>();
        await foreach (var e in session.EnumerateEntriesAsync(Default)) paths.Add(e.NormalizedPath);
        Assert.Equal(["first.bundle", "second.bundle"], paths);
        using var raw = (await session.OpenEntrySourceAsync(new(0), Default)).Value;
        Assert.Equal("UnityFS\0raw"u8.ToArray(), raw.ReadBytesAt(0, 11));
        using var expanded = (await session.OpenEntrySourceAsync(new(1), Default)).Value;
        Assert.Equal((byte[])[.. "UnityFS\0Uni"u8, 1,2,3,4], expanded.ReadBytesAt(0, 15));
        var low = new OperationContext { Limits = new() { MaxMemoryCacheBytes = 40 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await session.OpenEntrySourceAsync(new(1), low)).Error!.Code);
    }

    [Fact]
    public async Task PayloadLookaheadDoesNotConsumeIndexBudget()
    {
        byte[] file = [.. Header, 97, .. new byte[31], .. L(48), .. L(25), .. "SPM VER-"u8, .. new byte[17]];
        using var source = new MemoryBinarySource(file);
        var low = new OperationContext { Limits = new() { MaxIndexBytes = 63 } };
        var exact = new OperationContext { Limits = new() { MaxIndexBytes = 64 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await Format.OpenAsync("a.pac", source, low)).Error!.Code);
        await using var session = (await Format.OpenAsync("a.pac", source, exact)).Value;
        using var part = (await session.OpenEntrySourceAsync(new(0), exact)).Value;
        Assert.Equal(25, part.Length);
    }

    [Fact]
    public async Task SpmRecordsUseShortHeader()
    {
        byte[] file = [.. Header, 97, .. new byte[31], .. L(48), .. L(8), .. "SPM VER-"u8];
        using var source = new MemoryBinarySource(file);
        await using var session = (await Format.OpenAsync("a.pac", source, Default)).Value;
        using var raw = (await session.OpenEntrySourceAsync(new(0), Default)).Value;
        Assert.Equal("SPM VER-"u8.ToArray(), raw.ReadBytesAt(0, 8));
    }

    [Fact]
    public async Task RejectsCorruptOffsetsNamesAndLengths()
    {
        byte[] valid = [.. Header, .. Record("item", 16, Quick())];
        foreach (int p in new[] { 48, 56, 58, 66, 69 })
        {
            var file = valid.ToArray();
            file[p] ^= 1;
            using var source = new MemoryBinarySource(file);
            Assert.False((await Format.OpenAsync("a.pac", source, Default)).IsSuccess);
        }
        using var truncated = new MemoryBinarySource(valid[..^1]);
        Assert.False((await Format.OpenAsync("a.pac", truncated, Default)).IsSuccess);
        using var invalid = new MemoryBinarySource((byte[])[.. Header, .. Record("../x", 16, Quick())]);
        Assert.False((await Format.OpenAsync("a.pac", invalid, Default)).IsSuccess);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(36)]
    [InlineData(255)]
    public async Task InvalidBackReferenceFailsWithoutData(byte tag)
    {
        using var source = new MemoryBinarySource((byte[])[.. Header, .. Record("x", 16, Quick(tag))]);
        await using var session = (await Format.OpenAsync("a.pac", source, Default)).Value;
        Assert.Equal(DiagnosticCode.MalformedData, (await session.OpenEntrySourceAsync(new(0), Default)).Error!.Code);
    }
}
