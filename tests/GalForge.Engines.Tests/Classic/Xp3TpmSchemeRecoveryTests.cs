using GalForge.Engines.Classic;

namespace GalForge.Engines.Tests.Classic;

public sealed class Xp3TpmSchemeRecoveryTests
{
    private const uint TestMask = 0x1C9;
    private const uint TestOffset = 0x1F3;

    private static readonly uint[] SyntheticControlBlock = Enumerable.Range(0, 0x400)
        .Select(static index => unchecked((uint)(index * 2654435761u) ^ 0x5A3C96E1u))
        .ToArray();

    private static readonly byte[] SyntheticPlain =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        .. Enumerable.Range(0, 512).Select(static i => (byte)((i * 37 + 13) & 0xFF))
    ];

    [Fact]
    public void ParsesAlreadyDecodedDeccSectionAndControlBlock()
    {
        byte[] decoded = BuildDecodedSection(TestMask, TestOffset, [1, 2, 0], [5, 3, 1, 4, 0, 2], [7, 2, 5, 0, 1, 6, 3, 4]);
        byte[] tpm = BuildTpm(decoded);
        uint[] expectedControl = Xp3KnownCxSchemes.TryExtractControlBlock(tpm)!;

        Xp3KnownCxScheme? scheme = Xp3TpmSchemeRecovery.TryParseTpm(tpm, "companion.tpm");

        Assert.NotNull(scheme);
        Assert.Equal(TestMask, scheme.Mask);
        Assert.Equal(TestOffset, scheme.Offset);
        Assert.Equal([1, 2, 0], scheme.Prolog);
        Assert.Equal([5, 3, 1, 4, 0, 2], scheme.Odd);
        Assert.Equal([7, 2, 5, 0, 1, 6, 3, 4], scheme.Even);
        Assert.Equal(expectedControl, scheme.ControlBlock);
        Assert.Equal("TPM:companion.tpm", scheme.Name);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void DecodesObfuscatedDeccSectionFromNativePermutationLoop(bool permuteBeforeUpdate, bool arithmeticShift)
    {
        int[] permutationTypes = [2, 0, 3, 1];
        byte[] decoded = BuildDecodedSection(TestMask, TestOffset, [2, 0, 1], [1, 4, 2, 5, 3, 0], [3, 6, 0, 4, 1, 7, 2, 5]);
        byte[] obfuscated = ObfuscateDecc(decoded, TestOffset, permutationTypes, permuteBeforeUpdate, arithmeticShift);
        byte[] stub = BuildDecodeStub(TestOffset, permutationTypes, permuteBeforeUpdate, arithmeticShift);
        byte[] tpm = BuildTpm(obfuscated, stub);

        Xp3KnownCxScheme? scheme = Xp3TpmSchemeRecovery.TryParseTpm(tpm, "obfuscated.tpm");

        Assert.NotNull(scheme);
        Assert.Equal(TestMask, scheme.Mask);
        Assert.Equal(TestOffset, scheme.Offset);
        Assert.Equal([2, 0, 1], scheme.Prolog);
        Assert.Equal([1, 4, 2, 5, 3, 0], scheme.Odd);
        Assert.Equal([3, 6, 0, 4, 1, 7, 2, 5], scheme.Even);
    }

    [Fact]
    public async Task OpensArchiveUsingAutoRecoveredCompanionTpmScheme()
    {
        byte[] decoded = BuildDecodedSection(TestMask, TestOffset, [1, 2, 0], [5, 3, 1, 4, 0, 2], [7, 2, 5, 0, 1, 6, 3, 4]);
        byte[] tpm = BuildTpm(decoded);
        uint[] effectiveControl = Xp3KnownCxSchemes.TryExtractControlBlock(tpm)!;
        var expectedScheme = new Xp3KnownCxScheme(
            "test", TestMask, TestOffset, [1, 2, 0], [5, 3, 1, 4, 0, 2], [7, 2, 5, 0, 1, 6, 3, 4],
            false, false, effectiveControl, "");
        uint checksum = Xp3SchemeValidator.Adler32(SyntheticPlain);
        byte[] cipher = ApplyCopy(Xp3CryptoScheme.CreateKnownCxDec(expectedScheme), SyntheticPlain, checksum);
        byte[] archive = BuildXp3("cg/test.png", SyntheticPlain, cipher, protectedFile: true);

        string root = Path.Combine(Path.GetTempPath(), $"galforge-tpm-auto-{Guid.NewGuid():N}");
        string patchDirectory = Path.Combine(root, "patch");
        string pluginDirectory = Path.Combine(root, "plugin");
        Directory.CreateDirectory(patchDirectory);
        Directory.CreateDirectory(pluginDirectory);
        try
        {
            File.WriteAllBytes(Path.Combine(pluginDirectory, "companion.tpm"), tpm);
            using var source = new MemoryBinarySource(archive);
            var context = new OperationContext();
            string archiveName = Path.Combine(patchDirectory, "data.xp3");
            var opened = await new Xp3ArchiveFormat().OpenAsync(archiveName, source, context);

            Assert.True(opened.IsSuccess, opened.Error?.Message);
            await using var session = opened.Value;
            var entries = new List<ArchiveEntry>();
            await foreach (ArchiveEntry entry in session.EnumerateEntriesAsync(context))
                entries.Add(entry);
            ArchiveEntry single = Assert.Single(entries);
            using var read = (await session.OpenEntrySourceAsync(single.Id, context)).Value;
            Assert.Equal(SyntheticPlain, await read.ReadAllBytesBoundedAsync(1024 * 1024));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RoutesCompanionTpmDiscoveryThroughCompanionResolver()
    {
        byte[] decoded = BuildDecodedSection(TestMask, TestOffset, [1, 2, 0], [5, 3, 1, 4, 0, 2], [7, 2, 5, 0, 1, 6, 3, 4]);
        byte[] tpm = BuildTpm(decoded);
        uint[] effectiveControl = Xp3KnownCxSchemes.TryExtractControlBlock(tpm)!;
        var expectedScheme = new Xp3KnownCxScheme(
            "test", TestMask, TestOffset, [1, 2, 0], [5, 3, 1, 4, 0, 2], [7, 2, 5, 0, 1, 6, 3, 4],
            false, false, effectiveControl, "");
        uint checksum = Xp3SchemeValidator.Adler32(SyntheticPlain);
        byte[] cipher = ApplyCopy(Xp3CryptoScheme.CreateKnownCxDec(expectedScheme), SyntheticPlain, checksum);
        byte[] archive = BuildXp3("cg/test.png", SyntheticPlain, cipher, protectedFile: true);

        var resolver = new TpmStubResolver(tpm);
        using var source = new MemoryBinarySource(archive);
        var context = new OperationContext().WithCompanionResolver(resolver);
        var opened = await new Xp3ArchiveFormat().OpenAsync("virtual.xp3", source, context);

        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (ArchiveEntry entry in session.EnumerateEntriesAsync(context))
            entries.Add(entry);
        ArchiveEntry single = Assert.Single(entries);
        using var read = (await session.OpenEntrySourceAsync(single.Id, context)).Value;
        Assert.Equal(SyntheticPlain, await read.ReadAllBytesBoundedAsync(1024 * 1024));
        Assert.Contains("plugin/companion.tpm", resolver.RequestedPaths);
    }

    private static byte[] BuildDecodedSection(
        uint mask,
        uint offset,
        byte[] prolog,
        byte[] odd,
        byte[] even)
    {
        const uint baseVa = 0x10001000;
        var buffer = new List<byte>();
        buffer.AddRange([0x6a, 0xff, 0x68, 0x00, 0x00, 0x00, 0x00]);
        buffer.AddRange([0x81, 0xe7]);
        WriteU32(buffer, mask);
        buffer.AddRange([0x81, 0xc7]);
        WriteU32(buffer, offset);

        buffer.AddRange([0xb9, 0x03, 0x00, 0x00, 0x00, 0xf7, 0xf1]);
        buffer.AddRange([0x83, 0xea, 0x00]);
        int jumpRemainder0 = buffer.Count;
        buffer.AddRange([0x74, 0x00]);
        buffer.Add(0x4a);
        int jumpRemainder1 = buffer.Count;
        buffer.AddRange([0x74, 0x00]);
        buffer.Add(0x4a);
        buffer.AddRange([0x75, 0x00]);
        int remainder2Block = AppendBlock(buffer, BuildPrologBlock(prolog[2]));
        int remainder0Block = AppendBlock(buffer, BuildPrologBlock(prolog[0]));
        int remainder1Block = AppendBlock(buffer, BuildPrologBlock(prolog[1]));
        PatchRelative8(buffer, jumpRemainder0, remainder0Block);
        PatchRelative8(buffer, jumpRemainder1, remainder1Block);
        Assert.Equal(remainder2Block, jumpRemainder1 + 5);

        buffer.AddRange([0x83, 0xe0, 0x07, 0x83, 0xf8, 0x07]);
        buffer.AddRange([0xff, 0x24, 0x85]);
        int evenTableVaPosition = buffer.Count;
        WriteU32(buffer, 0);
        var evenBlocks = new int[8];
        for (int semantic = 0; semantic < 8; semantic++)
            evenBlocks[semantic] = AppendBlock(buffer, BuildEvenBlock(semantic));
        int evenTable = buffer.Count;
        for (int slot = 0; slot < 8; slot++)
            WriteU32(buffer, baseVa + (uint)evenBlocks[even[slot]]);
        PatchU32(buffer, evenTableVaPosition, baseVa + (uint)evenTable);

        buffer.AddRange([0xb9, 0x06, 0x00, 0x00, 0x00, 0xf7, 0xf1]);
        buffer.AddRange([0xff, 0x24, 0x95]);
        int oddTableVaPosition = buffer.Count;
        WriteU32(buffer, 0);
        var oddBlocks = new int[6];
        for (int semantic = 0; semantic < 6; semantic++)
            oddBlocks[semantic] = AppendBlock(buffer, BuildOddBlock(semantic));
        int oddTable = buffer.Count;
        for (int slot = 0; slot < 6; slot++)
            WriteU32(buffer, baseVa + (uint)oddBlocks[odd[slot]]);
        PatchU32(buffer, oddTableVaPosition, baseVa + (uint)oddTable);

        return [.. buffer];
    }

    private static byte[] BuildPrologBlock(int semantic) => semantic switch
    {
        0 => [0x68, 0xb8, 0x00, 0x00, 0x00],
        1 => [0x68, 0xc7, 0x00, 0x00, 0x00],
        2 => [0x68, 0xbe, 0x00, 0x00, 0x00],
        _ => throw new ArgumentOutOfRangeException(nameof(semantic))
    };

    private static byte[] BuildEvenBlock(int semantic) => semantic switch
    {
        0 => [0x68, 0xd0, 0x00, 0x00, 0x00, 0x68, 0xf7, 0x00, 0x00, 0x00],
        1 => [0x6a, 0x48],
        2 => [0x68, 0xd8, 0x00, 0x00, 0x00, 0x68, 0xf7, 0x00, 0x00, 0x00],
        3 => [0x6a, 0x40],
        4 => [0x68, 0xbe, 0x00, 0x00, 0x00],
        5 => [0x6a, 0x53],
        6 => [0x6a, 0x35],
        7 => [0x8b, 0xce],
        _ => throw new ArgumentOutOfRangeException(nameof(semantic))
    };

    private static byte[] BuildOddBlock(int semantic) => semantic switch
    {
        0 => [0x6a, 0x51, 0x00, 0x00, 0x68, 0xe8, 0x00, 0x00, 0x00],
        1 => [0x6a, 0x51, 0x00, 0x00, 0x68, 0xe0, 0x00, 0x00, 0x00],
        2 => [0x68, 0xd8, 0x00, 0x00, 0x00, 0x6a, 0x01],
        3 => [0x68, 0xd8, 0x00, 0x00, 0x00, 0x68, 0xf7, 0x00, 0x00, 0x00],
        4 => [0x68, 0xc3, 0x00, 0x00, 0x00],
        5 => [0x68, 0xd8, 0x00, 0x00, 0x00, 0x6a, 0x29],
        _ => throw new ArgumentOutOfRangeException(nameof(semantic))
    };

    private static int AppendBlock(List<byte> buffer, byte[] block)
    {
        int offset = buffer.Count;
        buffer.AddRange(block);
        for (int index = block.Length; index < 16; index++)
            buffer.Add(0x90);
        return offset;
    }

    private static byte[] BuildDecodeStub(
        uint seed,
        int[] permutationTypes,
        bool permuteBeforeUpdate,
        bool arithmeticShift)
    {
        const uint imageBase = 0x10000000;
        const uint textRva = 0x2000;
        const int tableOffset = 0x40;
        const int blockOffset = 0x60;
        byte[] stub = new byte[blockOffset + 4 * 16];
        stub[0] = 0xbf;
        WriteU32(stub, 1, seed);
        stub[5] = 0x0f;
        stub[6] = 0x86;
        int lcgPosition;
        int jumpPosition;
        if (permuteBeforeUpdate)
        {
            jumpPosition = 0x0b;
            stub[jumpPosition] = 0xff;
            stub[jumpPosition + 1] = 0x24;
            stub[jumpPosition + 2] = 0x8d;
            lcgPosition = 0x12;
            stub[lcgPosition] = 0x81;
            stub[lcgPosition + 1] = 0xc1;
            stub[lcgPosition + 2] = 0x01;
            stub[lcgPosition + 3] = 0x1b;
        }
        else
        {
            lcgPosition = 0x0b;
            stub[lcgPosition] = 0x81;
            stub[lcgPosition + 1] = 0xc1;
            stub[lcgPosition + 2] = 0x01;
            stub[lcgPosition + 3] = 0x1b;
            jumpPosition = 0x14;
            stub[jumpPosition] = 0xff;
            stub[jumpPosition + 1] = 0x24;
            stub[jumpPosition + 2] = 0x8d;
        }
        stub[lcgPosition + 6] = 0xc1;
        stub[lcgPosition + 7] = arithmeticShift ? (byte)0xff : (byte)0xef;
        stub[lcgPosition + 8] = 0x03;
        uint tableVa = imageBase + textRva + tableOffset;
        WriteU32(stub, jumpPosition + 3, tableVa);
        byte[] masks = [0x55, 0x7f, 0x0f, 0x33];
        for (int slot = 0; slot < 4; slot++)
        {
            uint targetVa = imageBase + textRva + (uint)(blockOffset + slot * 16);
            WriteU32(stub, tableOffset + slot * 4, targetVa);
            int blockStart = blockOffset + slot * 16;
            stub[blockStart] = 0x8a;
            stub[blockStart + 1] = 0x0c;
            stub[blockStart + 2] = 0x30;
            stub[blockStart + 3] = 0x8a;
            stub[blockStart + 4] = 0xd9;
            stub[blockStart + 5] = 0x80;
            stub[blockStart + 6] = 0xe3;
            stub[blockStart + 7] = masks[permutationTypes[slot]];
        }
        return stub;
    }

    private static byte[] ObfuscateDecc(
        byte[] decoded,
        uint seed,
        int[] permutationTypes,
        bool permuteBeforeUpdate,
        bool arithmeticShift)
    {
        byte[] raw = new byte[decoded.Length];
        uint state = seed;
        for (int index = 0; index < decoded.Length; index++)
        {
            if (permuteBeforeUpdate)
            {
                raw[index] = InversePermute(decoded[index], permutationTypes[(int)(state & 3)]);
                state = UpdateState(state, arithmeticShift);
            }
            else
            {
                state = UpdateState(state, arithmeticShift);
                raw[index] = InversePermute(decoded[index], permutationTypes[(int)(state & 3)]);
            }
        }
        return raw;
    }

    private static uint UpdateState(uint previous, bool arithmeticShift)
    {
        uint product = unchecked(previous * 12869u + 0x1b01u);
        uint shifted = arithmeticShift
            ? unchecked((uint)((int)previous >> 3))
            : previous >> 3;
        return shifted ^ product;
    }

    private static byte InversePermute(byte value, int type) => type switch
    {
        0 => (byte)(((value & 0x55) << 1) | ((value >> 1) & 0x55)),
        1 => (byte)(((value >> 1) & 0x7f) | ((value & 1) << 7)),
        2 => (byte)(((value & 0x0f) << 4) | (value >> 4)),
        _ => (byte)(((value & 0x33) << 2) | ((value >> 2) & 0x33))
    };

    private static byte[] BuildTpm(byte[] deccData, byte[]? textStub = null)
    {
        const uint imageBase = 0x10000000;
        const int peOffset = 0x80;
        const int optionalSize = 0xE0;
        const int headerSize = 0x400;
        var sections = new List<(string Name, byte[] Data, uint Rva)> { (".decc", deccData, 0x1000) };
        if (textStub is not null) sections.Add((".text", textStub, 0x2000));

        int cursor = headerSize;
        var placed = new List<(string Name, byte[] Data, uint Rva, int RawOffset)>();
        foreach (var (name, data, rva) in sections)
        {
            int rawOffset = Align(cursor, 0x200);
            placed.Add((name, data, rva, rawOffset));
            cursor = rawOffset + data.Length;
        }
        int controlOffset = Align(cursor, 4);
        byte[] file = new byte[controlOffset + 0x400 * 4];

        file[0] = (byte)'M';
        file[1] = (byte)'Z';
        WriteU32(file, 0x3c, peOffset);
        file[peOffset] = (byte)'P';
        file[peOffset + 1] = (byte)'E';
        WriteU16(file, peOffset + 6, (ushort)placed.Count);
        WriteU16(file, peOffset + 20, optionalSize);
        int optionalOffset = peOffset + 24;
        WriteU16(file, optionalOffset, 0x10b);
        WriteU32(file, optionalOffset + 28, imageBase);
        int sectionTable = optionalOffset + optionalSize;
        for (int index = 0; index < placed.Count; index++)
        {
            var section = placed[index];
            int header = sectionTable + index * 40;
            for (int letter = 0; letter < section.Name.Length; letter++)
                file[header + letter] = (byte)section.Name[letter];
            WriteU32(file, header + 8, (uint)section.Data.Length);
            WriteU32(file, header + 12, section.Rva);
            WriteU32(file, header + 16, (uint)section.Data.Length);
            WriteU32(file, header + 20, (uint)section.RawOffset);
            section.Data.CopyTo(file, section.RawOffset);
        }
        for (int word = 0; word < 0x400; word++)
            WriteU32(file, controlOffset + word * 4, ~SyntheticControlBlock[word]);
        " Encryption control block"u8.CopyTo(file.AsSpan(controlOffset));
        return file;
    }

    private static byte[] BuildXp3(string name, byte[] plain, byte[] data, bool protectedFile)
    {
        static byte[] Chunk(string tag, byte[] payload) =>
            [.. Encoding.ASCII.GetBytes(tag), .. BitConverter.GetBytes((long)payload.Length), .. payload];

        long fileOffset = 19;
        uint checksum = Xp3SchemeValidator.Adler32(plain);
        byte[] info =
        [
            .. BitConverter.GetBytes(protectedFile ? 0x80000000u : 0u),
            .. BitConverter.GetBytes((long)plain.Length),
            .. BitConverter.GetBytes((long)data.Length),
            .. BitConverter.GetBytes((ushort)name.Length),
            .. Encoding.Unicode.GetBytes(name)
        ];
        byte[] segment =
        [
            .. BitConverter.GetBytes(0u),
            .. BitConverter.GetBytes(fileOffset),
            .. BitConverter.GetBytes((long)plain.Length),
            .. BitConverter.GetBytes((long)data.Length)
        ];
        byte[] index = Chunk("File",
        [
            .. Chunk("info", info),
            .. Chunk("segm", segment),
            .. Chunk("adlr", BitConverter.GetBytes(checksum))
        ]);
        long indexOffset = 19 + data.Length;
        return
        [
            88, 80, 51, 13, 10, 32, 10, 26, 139, 103, 1,
            .. BitConverter.GetBytes(indexOffset),
            .. data,
            0,
            .. BitConverter.GetBytes((long)index.Length),
            .. index
        ];
    }

    private static byte[] ApplyCopy(IXp3Transform transform, byte[] plain, uint checksum)
    {
        byte[] result = (byte[])plain.Clone();
        transform.Apply(result, checksum);
        return result;
    }

    private static int Align(int value, int alignment) => (value + alignment - 1) & ~(alignment - 1);

    private static void WriteU16(byte[] buffer, int offset, ushort value)
    {
        buffer[offset] = (byte)value;
        buffer[offset + 1] = (byte)(value >> 8);
    }

    private static void WriteU32(byte[] buffer, int offset, uint value) =>
        BitConverter.TryWriteBytes(buffer.AsSpan(offset, 4), value);

    private static void WriteU32(List<byte> buffer, uint value) =>
        buffer.AddRange(BitConverter.GetBytes(value));

    private static void PatchU32(List<byte> buffer, int offset, uint value)
    {
        byte[] bytes = BitConverter.GetBytes(value);
        for (int index = 0; index < 4; index++)
            buffer[offset + index] = bytes[index];
    }

    private static void PatchRelative8(List<byte> buffer, int opcodeOffset, int targetOffset)
    {
        int relative = targetOffset - (opcodeOffset + 2);
        Assert.InRange(relative, -128, 127);
        buffer[opcodeOffset + 1] = (byte)(sbyte)relative;
    }

    private sealed class TpmStubResolver(byte[] tpm) : ICompanionResolver
    {
        public List<string> RequestedPaths { get; } = [];

        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(
            string referencePath,
            OperationContext context)
        {
            RequestedPaths.Add(referencePath);
            return ValueTask.FromResult(
                referencePath.Equals("plugin/companion.tpm", StringComparison.OrdinalIgnoreCase)
                    ? Result<IBinarySource>.Ok(new MemoryBinarySource(tpm))
                    : Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, "missing"));
        }

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(
            string directoryOrEmpty,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyList<string> names = directoryOrEmpty.Equals("plugin", StringComparison.OrdinalIgnoreCase)
                ? ["companion.tpm"]
                : [];
            return ValueTask.FromResult(names);
        }
    }
}
