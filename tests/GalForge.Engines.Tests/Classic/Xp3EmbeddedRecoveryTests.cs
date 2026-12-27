using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using GalForge.Core.Archives;
using GalForge.Core.Operations;
using GalForge.Infrastructure.IO;
using GalForge.Infrastructure.Vfs;

namespace GalForge.Engines.Tests.Classic;

public sealed class Xp3EmbeddedRecoveryTests
{
    private static readonly byte[] SampleEven = [4, 6, 5, 2, 1, 7, 0, 3];
    private static readonly byte[] SampleOdd = [3, 5, 4, 2, 0, 1];
    private static readonly byte[] SampleProlog = [1, 2, 0];

    [Fact]
    public void EmbeddedDllParametersConvertToCxProgramOrdering()
    {
        uint[] table = BuildTable();
        byte[] dll = BuildEmbeddedDll(SampleEven, SampleOdd, SampleProlog, 430, 306, table);

        bool parsed = Xp3EmbeddedCxSchemeRecovery.TryParseDll(dll, out Xp3KnownCxScheme? scheme);

        Assert.True(parsed);
        Assert.NotNull(scheme);
        Assert.Equal(430u, scheme!.Mask);
        Assert.Equal(306u, scheme.Offset);
        Assert.Equal([2, 0, 1], scheme.Prolog);
        Assert.Equal([1, 0, 4, 2, 3, 5], scheme.Odd);
        Assert.Equal([7, 5, 1, 4, 0, 3, 2, 6], scheme.Even);
        Assert.Equal(0x400, scheme.ControlBlock!.Length);
        for (int word = 0; word < table.Length; word++)
            Assert.Equal(unchecked(~table[word]), scheme.ControlBlock[word]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CxDecStreamingRangesMatchWholeFileDecode(bool riddle)
    {
        Xp3CxKind kind = riddle ? Xp3CxKind.Riddle : Xp3CxKind.Standard;
        uint[] control = BuildControlBlock();
        var scheme = new Xp3KnownCxScheme(
            "stream-test",
            0x1FF,
            123,
            [2, 0, 1],
            [1, 0, 4, 2, 3, 5],
            [7, 5, 1, 4, 0, 3, 2, 6],
            false,
            false,
            control,
            string.Empty,
            kind,
            RandomSeed: 0x13579BDFu,
            YuzKey: kind == Xp3CxKind.Riddle ? [1u, 2u, 3u, 4u, 5u, 6u] : null);
        IXp3Transform transform = Xp3CryptoScheme.CreateKnownCxDec(scheme);
        var streaming = Assert.IsAssignableFrom<IXp3StreamingTransform>(transform);
        uint checksum = 0x91A2B3C4u;
        byte[] cipher = new byte[5000];
        new Random(42).NextBytes(cipher);
        byte[] expected = (byte[])cipher.Clone();
        transform.Apply(expected, checksum);

        byte[] actual = (byte[])cipher.Clone();
        int[] sizes = [1, 2, 3, 7, 31, 97, 256, 1023];
        int position = 0;
        int index = 0;
        while (position < actual.Length)
        {
            int count = Math.Min(sizes[index++ % sizes.Length], actual.Length - position);
            streaming.ApplyRange(actual.AsSpan(position, count), position, actual.Length, checksum);
            position += count;
        }

        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task LargeSingleFileArchiveAutoDetectsStreamingTransform()
    {
        Xp3KnownCxScheme scheme = Xp3KnownCxSchemes.Detectable.First();
        IXp3Transform transform = Xp3CryptoScheme.CreateKnownCxDec(scheme);
        byte[] plain = new byte[600];
        "RIFF"u8.CopyTo(plain);
        for (int i = 4; i < plain.Length; i++) plain[i] = (byte)(i * 31 + 7);
        uint checksum = Xp3SchemeValidator.Adler32(plain);
        byte[] cipher = (byte[])plain.Clone();
        transform.Apply(cipher, checksum);
        byte[] archive = BuildXp3("large.bin", plain, cipher, checksum);
        using var source = new MemoryBinarySource(archive);
        var context = new OperationContext
        {
            Limits = new ResourceLimits { MaxMemoryCacheBytes = 1024, MaxIndexBytes = 1024 }
        };

        var opened = await new Xp3ArchiveFormat().OpenAsync("large-only.xp3", source, context);

        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (ArchiveEntry entry in session.EnumerateEntriesAsync(context))
            entries.Add(entry);
        ArchiveEntry file = Assert.Single(entries);
        using var data = (await session.OpenEntrySourceAsync(file.Id, context)).Value;
        Assert.Equal(plain, await data.ReadAllBytesBoundedAsync(4096));
    }

    [Fact]
    public async Task CompanionExecutableEmbeddedDllRecoversScheme()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"galforge-embedded-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            uint[] table = BuildTable();
            byte[] dll = BuildEmbeddedDll(SampleEven, SampleOdd, SampleProlog, 430, 306, table);
            byte[] executable = [.. "MZ"u8, .. new byte[126], .. Compress(dll), .. new byte[64], .. "TAIL"u8];
            File.WriteAllBytes(Path.Combine(directory, "game.exe"), executable);

            uint[] control = table.Select(static word => ~word).ToArray();
            var scheme = new Xp3KnownCxScheme(
                "embedded-test",
                430,
                306,
                [2, 0, 1],
                [1, 0, 4, 2, 3, 5],
                [7, 5, 1, 4, 0, 3, 2, 6],
                false,
                false,
                control,
                string.Empty);
            IXp3Transform transform = Xp3CryptoScheme.CreateKnownCxDec(scheme);
            byte[] plain = Encoding.UTF8.GetBytes("TJS2 protected synthetic payload for embedded DLL recovery");
            uint checksum = Xp3SchemeValidator.Adler32(plain);
            byte[] cipher = (byte[])plain.Clone();
            transform.Apply(cipher, checksum);
            string archivePath = Path.Combine(directory, "data.xp3");
            File.WriteAllBytes(archivePath, BuildXp3("script.tjs", plain, cipher, checksum));

            var context = new OperationContext()
                .WithCompanionResolver(new HostCompanionResolver(directory));
            using var source = new FileBinarySource(archivePath);
            var opened = await new Xp3ArchiveFormat().OpenAsync("data.xp3", source, context);

            Assert.True(opened.IsSuccess, opened.Error?.Message);
            await using var session = opened.Value;
            var entries = new List<ArchiveEntry>();
            await foreach (ArchiveEntry entry in session.EnumerateEntriesAsync(context))
                entries.Add(entry);
            ArchiveEntry file = Assert.Single(entries);
            using var data = (await session.OpenEntrySourceAsync(file.Id, context)).Value;
            Assert.Equal(plain, await data.ReadAllBytesBoundedAsync(4096));
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static uint[] BuildTable()
    {
        var table = new uint[0x400];
        for (int i = 0; i < table.Length; i++)
            table[i] = unchecked((uint)i * 2654435761u + 0x1234567u);
        return table;
    }

    private static uint[] BuildControlBlock() =>
        BuildTable().Select(static word => ~word).ToArray();

    private static byte[] BuildEmbeddedDll(
        byte[] rawEven,
        byte[] rawOdd,
        byte[] rawProlog,
        ushort mask,
        ushort offset,
        uint[] table,
        byte flags = 0)
    {
        using var output = new MemoryStream();
        output.Write("MZ"u8);
        output.Write(new byte[62]);
        output.Write("--data--PARAMS\0"u8);
        Span<byte> parameters = stackalloc byte[22];
        rawEven.CopyTo(parameters[0..8]);
        rawOdd.CopyTo(parameters[8..14]);
        rawProlog.CopyTo(parameters[14..17]);
        parameters[17] = flags;
        BinaryPrimitives.WriteUInt16LittleEndian(parameters[18..], mask);
        BinaryPrimitives.WriteUInt16LittleEndian(parameters[20..], offset);
        WriteUInt16(output, 22);
        output.Write(parameters);
        output.Write("TABLE\0"u8);
        WriteUInt16(output, (ushort)(table.Length * 4));
        Span<byte> word = stackalloc byte[4];
        foreach (uint value in table)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(word, value);
            output.Write(word);
        }
        return output.ToArray();
    }

    private static void WriteUInt16(Stream stream, ushort value)
    {
        Span<byte> bytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, value);
        stream.Write(bytes);
    }

    private static byte[] Compress(byte[] data)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
            zlib.Write(data);
        return output.ToArray();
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
