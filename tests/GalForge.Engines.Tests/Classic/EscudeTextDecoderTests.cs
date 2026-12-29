using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public sealed class EscudeTextDecoderTests
{
    private static readonly Encoding Cp932 = CodePagesEncodingProvider.Instance.GetEncoding(932)!;

    [Fact]
    public async Task DecodesMessagesAndResolvesScenarioCompanion()
    {
        byte[] messages = BuildMessages("こんにちは", "選択肢A");
        byte[] code = BuildCode(
            [45, 10],
            [40, 1],
            [41, 0],
            [4, unchecked((int)0xFFFFFFFB)],
            [15, 25],
            [18]);

        using var codeSource = new MemoryBinarySource(code);
        var decoder = new EscudeTextDecoder();
        Assert.True(decoder.Probe("a_prologue_01.bin", codeSource, ResourceLimits.Default).IsMatch);
        using var messageSource = new MemoryBinarySource(messages);
        Assert.True(decoder.Probe("a_prologue_01.001", messageSource, ResourceLimits.Default).IsMatch);

        var resolver = new MapCompanionResolver(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["a_prologue_01.001"] = messages
        });
        var context = OperationContext.Default.WithCompanionResolver(resolver);
        var decoded = await decoder.DecodeAsync("a_prologue_01.bin", codeSource, context);
        Assert.True(decoded.IsSuccess, decoded.Error?.Message);
        Assert.Equal("scenario", decoded.Value.Metadata!["escude.kind"]);
        Assert.Contains("INST_LINE 10", decoded.Value.Text);
        Assert.Contains("INST_NAME 1", decoded.Value.Text);
        Assert.Contains("INST_TEXT 0 ; \"こんにちは\"", decoded.Value.Text);
        Assert.Contains("INST_PUSH_INT -5", decoded.Value.Text);
        Assert.Contains("INST_JMP L0019", decoded.Value.Text);
        Assert.Contains("INST_RET", decoded.Value.Text);

        var table = await decoder.DecodeAsync("a_prologue_01.001", messageSource, OperationContext.Default);
        Assert.True(table.IsSuccess, table.Error?.Message);
        Assert.Equal("messages", table.Value.Metadata!["escude.kind"]);
        Assert.Contains("0000\tこんにちは", table.Value.Text);
        Assert.Contains("0001\t選択肢A", table.Value.Text);
    }

    [Fact]
    public async Task RejectsTruncatedScenarioAndInvalidJumpTarget()
    {
        var decoder = new EscudeTextDecoder();
        byte[] truncated = [.. "@code:__"u8, .. I(5), .. I(0), .. I(0), .. I(0), 1];
        using var truncatedSource = new MemoryBinarySource(truncated);
        var bad = await decoder.DecodeAsync("bad.bin", truncatedSource, OperationContext.Default);
        Assert.False(bad.IsSuccess);

        int codeSize = 5;
        int target = 1;
        byte[] invalidJump = [.. "@code:__"u8, .. I(codeSize), .. I(0), .. I(0), .. I(0), 15, .. I(target)];
        using var jumpSource = new MemoryBinarySource(invalidJump);
        var jump = await decoder.DecodeAsync("jump.bin", jumpSource, OperationContext.Default);
        Assert.False(jump.IsSuccess);
    }

    private static byte[] BuildMessages(params string[] messages)
    {
        byte[] pool = [];
        uint[] offsets = new uint[messages.Length];
        for (int i = 0; i < messages.Length; i++)
        {
            offsets[i] = (uint)pool.Length;
            byte[] encoded = Cp932.GetBytes(messages[i]);
            for (int j = 0; j < encoded.Length; j++) encoded[j] ^= 0x55;
            pool = [.. pool, .. encoded, 0x55];
        }

        byte[] result = [.. "@mess:__"u8, .. I(messages.Length), .. I(pool.Length)];
        foreach (uint offset in offsets)
            result = [.. result, .. I((int)offset)];
        return [.. result, .. pool];
    }

    private static byte[] BuildCode(params int[][] instructions)
    {
        var code = new List<byte>();
        foreach (int[] instruction in instructions)
        {
            code.Add((byte)instruction[0]);
            for (int i = 1; i < instruction.Length; i++)
                code.AddRange(I(instruction[i]));
        }
        return [.. "@code:__"u8, .. I(code.Count), .. I(0), .. I(0), .. I(2), .. code];
    }

    private static byte[] I(int value)
    {
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        return bytes;
    }

    private sealed class MapCompanionResolver(Dictionary<string, byte[]> files) : ICompanionResolver
    {
        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string relativePath, OperationContext context) =>
            files.TryGetValue(relativePath, out byte[]? data)
                ? ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(data)))
                : ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.IoError, "Not found."));

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string relativePath, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<string>>([.. files.Keys]);
    }
}
