using System.IO.Compression;

namespace GalForge.Engines.Tests.Classic;

public sealed class ZipVolumeTests
{
    private static readonly ZipGameArchiveFormat Format = new();
    private static readonly byte[] Payload = Enumerable.Range(0, 1024).Select(i => (byte)(i * 17)).ToArray();

    private static byte[] Single()
    {
        using var data = new MemoryStream();
        using (var z = new ZipArchive(data, ZipArchiveMode.Create, true))
        using (var file = z.CreateEntry("a", CompressionLevel.NoCompression).Open())
            file.Write(Payload);
        return data.ToArray();
    }

    private static byte[] Zip64(bool offsetOnly = false)
    {
        byte[] zip = Single();
        int central = zip.Length - 69;
        byte[] fields = offsetOnly ? L(0) : [.. L(Payload.Length), .. L(Payload.Length), .. L(0)];
        if (!offsetOnly) zip.AsSpan(central + 20, 8).Fill(255);
        zip.AsSpan(central + 42, 4).Fill(255);
        zip[central + 30] = (byte)(fields.Length + 4);
        int size = 47 + fields.Length + 4;
        return [.. zip[..^22], 1, 0, (byte)fields.Length, 0, .. fields,
            .. I(0x06064b50), .. L(44), 45,0,45,0, .. L(0), .. L(1), .. L(1), .. L(size), .. L(central),
            .. I(0x07064b50), .. I(0), .. L(central + size), .. I(1),
            .. I(0x06054b50), .. I(0), .. I(-1), .. I(-1), .. I(-1), 0,0];
    }

    private static async Task Check(byte[] file, string name, OperationContext ctx)
    {
        using var source = new MemoryBinarySource(file);
        Assert.True(Format.Probe(name, source, ctx.Limits).IsMatch);
        var result = await Format.OpenAsync(name, source, ctx);
        Assert.True(result.IsSuccess, result.Error?.Message);
        await using var session = result.Value;
        using var stream = (await session.OpenEntryStreamAsync(new(0), ctx)).Value;
        await session.DisposeAsync();
        var data = new byte[Payload.Length];
        await stream.ReadExactlyAsync(data);
        Assert.Equal(Payload, data);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Zip64SubstitutesOnlySentinels(bool offsetOnly) => Check(Zip64(offsetOnly), "a.zip", Default);

    [Fact]
    public async Task OffsetsAboveFourGiBAreNotTruncated()
    {
        // Simulate a very large leading member without creating a multi-gigabyte file.
        const long padding = (1L << 32) + 50;
        var file = Zip64();
        int record = file.Length - 98;
        long central = BitConverter.ToInt64(file, record + 48);
        L(padding).CopyTo(file, record - 8);
        L(central + padding).CopyTo(file, record + 48);
        L(record + padding).CopyTo(file, file.Length - 34);
        using var source = new LargeSource(file, padding);
        await using var session = (await Format.OpenAsync("big.zip", source, Default)).Value;
        using var entry = (await session.OpenEntrySourceAsync(new(0), Default)).Value;
        Assert.Equal(Payload, entry.ReadBytesAt(0, Payload.Length));
    }

    private sealed class LargeSource(byte[] tail, long padding) : IBinarySource
    {
        public long Length => padding + tail.Length;
        public int ReadAt(long offset, Span<byte> destination)
        {
            if (offset >= Length) return 0;
            int n = (int)Math.Min(Length - offset, destination.Length);
            destination[..n].Clear();
            if (offset == 0 && n >= 4) tail.AsSpan(0, 4).CopyTo(destination);
            if (offset + n > padding)
            {
                int gap = (int)Math.Max(0, padding - offset);
                tail.AsSpan((int)Math.Max(0, offset - padding), n - gap).CopyTo(destination[gap..]);
            }
            return n;
        }
        public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(ReadAt(offset, destination.Span));
        public IBinarySource Slice(long offset, long length)
            => new MemoryBinarySource(tail.AsMemory(checked((int)(offset - padding)), (int)length));
        public Stream OpenRead() => throw new NotSupportedException();
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task FooterAndLocatorSignaturesInCommentsAreData()
    {
        var zip = Single();
        zip[^2] = 22;
        await Check([.. zip, .. I(0x06054b50), .. new byte[18]], "a.zip", Default);
        zip = Single();
        zip[^37] = 20; // central directory file comment length
        zip[^10] += 20;
        await Check([.. zip[..^22], .. I(0x07064b50), .. new byte[16], .. zip[^22..]], "a.zip", Default);
        await Check(Single(), "a.zip.001", Default);
    }

    [Fact]
    public async Task CorruptZip64LocatorExtraOrSizeIsRejected()
    {
        byte[] zip = Zip64();
        foreach (int i in new[] { zip.Length - 34, zip.Length - 98, zip.Length - 54, zip.Length - 126, zip.Length - 124 })
        {
            byte[] bad = zip.ToArray();
            bad[i] ^= 0xff;
            using var source = new MemoryBinarySource(bad);
            Assert.False((await Format.OpenAsync("a.zip", source, Default)).IsSuccess);
            Assert.Equal(80, source.ReadUInt8(0));
        }
    }

    [Theory]
    [InlineData(16)]
    [InlineData(451)]
    [InlineData(1066)]
    [InlineData(1160)]
    public async Task RawByteSplitCanCrossAnyStructure(int at)
    {
        byte[] zip = Zip64();
        var resolver = new Volumes(new() { ["data.zip.002"] = zip[at..] });
        await Check(zip[..at], "data.zip.001", Default.WithCompanionResolver(resolver));
        Assert.Throws<ObjectDisposedException>(() => resolver.Opened.Single().ReadUInt8(0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiskRelativeOffsetsAndSpanningPayload(bool fromFirstDisk)
    {
        byte[] zip = Single();
        byte[] first = [.. I(0x08074b50), .. zip[..400]];
        byte[] last = zip[400..];
        last[^18] = last[^16] = 1;
        I(last.Length - 69).CopyTo(last, last.Length - 6);
        I(4).CopyTo(last, last.Length - 27);
        var files = new Dictionary<string, byte[]> { ["x.z01"] = first, ["x.zip"] = last };
        var resolver = new Volumes(files);
        string name = fromFirstDisk ? "x.z01" : "x.zip";
        await Check(files[name], name, Default.WithCompanionResolver(resolver));
        Assert.Throws<ObjectDisposedException>(() => resolver.Opened.Single().ReadUInt8(0));
    }

    [Fact]
    public async Task MissingPartReleasesAllAcquiredSiblingsButNotCaller()
    {
        byte[] zip = Single();
        var resolver = new Volumes(new() { ["a.zip.002"] = zip[80..200], ["a.zip.004"] = zip[400..] });
        using var source = new MemoryBinarySource(zip[..80]);
        var r = await Format.OpenAsync("a.zip.001", source, Default.WithCompanionResolver(resolver));
        Assert.Equal(DiagnosticCode.MissingCompanion, r.Error?.Code);
        Assert.Throws<ObjectDisposedException>(() => resolver.Opened.Single().ReadUInt8(0));
        Assert.Equal(80, source.ReadUInt8(0));
    }

    private sealed class Volumes(Dictionary<string, byte[]> files) : ICompanionResolver
    {
        public List<MemoryBinarySource> Opened { get; } = new();
        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string path, OperationContext context)
        {
            if (!files.TryGetValue(path, out var bytes))
                return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, path));
            var source = new MemoryBinarySource(bytes);
            Opened.Add(source);
            return ValueTask.FromResult(Result<IBinarySource>.Ok(source));
        }
        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string directoryOrEmpty, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<string>>(files.Keys.ToArray());
    }
}
