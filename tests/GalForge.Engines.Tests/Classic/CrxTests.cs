namespace GalForge.Engines.Tests.Classic;

public class CrxTests
{
    private static byte[] Frame(byte[] rows, short x = -1, byte width = 1, byte height = 1)
    {
        var z = Z(rows);
        return [.. "CRXG"u8, .. BitConverter.GetBytes(x), 3,0, width,0, height,0,
            2,0, 16,0, 1,0, 0,0, .. I(z.Length), .. z];
    }

    [Fact]
    public async Task RgbaAndPosition()
    {
        using var s = new MemoryBinarySource(Frame([0, 5,3,2,1, 1, 2,4,6,8], height: 2));
        using var result = (await new CrxImageDecoder().DecodeAsync("a.crx", s, Default)).Value;
        var image = Assert.Single(result.Images);
        Assert.Equal((-1,3), (image.OffsetX, image.OffsetY));
        Assert.Equal(new byte[] {1,2,3,250,9,8,7,248}, image.Pixels);
    }

    [Fact]
    public async Task RleValidatesChannelWidth()
    {
        byte[] row = [4, 0,0,1, 1,1,1, 2,2,1, 3,3,1];
        using var s = new MemoryBinarySource(Frame(row, width: 2));
        using var set = (await new CrxImageDecoder().DecodeAsync("a.crx", s, Default)).Value;
        Assert.Equal(new byte[] {3,2,1,255,3,2,1,255}, set.Images[0].Pixels);
        row[3] = 2;
        using var bad = new MemoryBinarySource(Frame(row, width: 2));
        Assert.False((await new CrxImageDecoder().DecodeAsync("a.crx", bad, Default)).IsSuccess);
    }

    private sealed class Resolver(byte[] original, byte[] delta) : ICompanionResolver, IArchiveOffsetResolver
    {
        public ValueTask<Result<IBinarySource>> TryOpenAtOffsetAsync(long offset, OperationContext context) =>
            ValueTask.FromResult(offset == 80 ? Result<IBinarySource>.Ok(new MemoryBinarySource(delta)) :
                Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, "missing"));
        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string name, OperationContext context) =>
            ValueTask.FromResult(name == "base.crx" ? Result<IBinarySource>.Ok(new MemoryBinarySource(original)) :
                Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, "missing"));
        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string directory, CancellationToken token = default) =>
            ValueTask.FromResult<IReadOnlyList<string>>(["base.crx"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DifferentialFrameClipsAndPreservesBase(bool indirect)
    {
        byte[] header = [.. "CRXD"u8, .. L(0), .. "base.crx"u8, .. new byte[12]];
        byte[] original = Frame([0, 0,3,2,1, 0,0,0,0], width: 2);
        byte[] delta = [.. header, .. Frame([0, 250,1,2,3], x: 0)];
        byte[] file = indirect ? [.. header, .. "CRXJ"u8, .. I(0), .. I(80)] : delta;
        using var s = new MemoryBinarySource(file);
        var decoder = new CrxImageDecoder();
        Assert.Equal(DiagnosticCode.MissingCompanion, (await decoder.DecodeAsync("x.crx", s, Default)).Error!.Code);
        var ctx = Default.WithCompanionResolver(new Resolver(original, delta));
        using var result = (await decoder.DecodeAsync("x.crx", s, ctx)).Value;
        Assert.Equal(new byte[] {1,2,3,255,4,4,4,250}, result.Images[0].Pixels);
    }
}
