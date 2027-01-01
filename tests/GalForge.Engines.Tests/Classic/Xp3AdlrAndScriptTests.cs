using System.Buffers.Binary;
using System.Text;
using GalForge.Core.Archives;
using GalForge.Core.Operations;
using GalForge.Infrastructure.IO;
using GalForge.Infrastructure.Vfs;

namespace GalForge.Engines.Tests.Classic;

public sealed class Xp3AdlrAndScriptTests
{
    private sealed record Entry(
        string Name,
        byte[] Plain,
        byte[] Stored,
        uint InfoFlags = 0,
        uint Adlr = 0,
        bool Compressed = false,
        string? Alias = null);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SharedImageDataKeepsEachIndexedLayerName(bool interleaved)
    {
        byte[] highlight = "shared highlight"u8.ToArray();
        byte[] face = "face"u8.ToArray();
        uint shared = Xp3SchemeValidator.Adler32(highlight);
        Entry[] layers =
        [
            new("a.bin", highlight, highlight, Adlr: shared, Alias: "parts/hero_01.tlg"),
            new("b.bin", face, face, Adlr: Xp3SchemeValidator.Adler32(face), Alias: "parts/hero_02.tlg"),
            new("c.bin", highlight, highlight, Adlr: shared, Alias: "parts/hero_03.tlg"),
            new("d.bin", highlight, highlight, Adlr: shared, Alias: "parts/hero_04.tlg")
        ];
        using var source = new MemoryBinarySource(BuildXp3(layers, interleavedAliases: interleaved));
        var opened = await new Xp3ArchiveFormat().OpenAsync("sprites.xp3", source, new OperationContext());
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(new OperationContext())) entries.Add(entry);
        Assert.Equal(layers.Select(l => l.Alias), entries.Select(e => e.NormalizedPath));
        for (int i = 0; i < layers.Length; i++)
        {
            using var image = (await session.OpenEntrySourceAsync(entries[i].Id, new OperationContext())).Value;
            Assert.Equal(layers[i].Plain, await image.ReadAllBytesBoundedAsync(1024));
        }
    }

    [Fact]
    public async Task AdlrOnlyEncryptedEntriesAutoDetectWhilePlaintextEntriesStayUntouched()
    {
        IXp3Transform mado = Xp3CryptoScheme.Parse("""{"profile":"mado","seed":"0x00000000"}""");
        byte[] plain = new byte[6000];
        "TJS2"u8.CopyTo(plain);
        for (int i = 4; i < plain.Length; i++) plain[i] = (byte)(i * 17 + 3);
        uint checksum = Xp3SchemeValidator.Adler32(plain);
        byte[] cipher = (byte[])plain.Clone();
        mado.Apply(cipher, checksum);

        byte[] plainText = Encoding.UTF8.GetBytes("plain text checked by its own adler");
        uint plainTextChecksum = Xp3SchemeValidator.Adler32(plainText);
        byte[] notice = Encoding.UTF8.GetBytes("$$$ This is a protected archive. $$$");
        byte[] noAdler = [0x89, (byte)'P', (byte)'N', (byte)'G', 1, 2, 3, 4];
        byte[] archive = BuildXp3(
        [
            new("data.tjs", plain, cipher, InfoFlags: 0, Adlr: checksum),
            new("readme.txt", plainText, plainText, InfoFlags: 0, Adlr: plainTextChecksum),
            new("$$$ This is a protected archive. $$$.txt", notice, notice, InfoFlags: 0, Adlr: 0x11223344u),
            new("image.png", noAdler, noAdler, InfoFlags: 0, Adlr: 0)
        ]);

        using var source = new MemoryBinarySource(archive);
        var opened = await new Xp3ArchiveFormat().OpenAsync("patch.xp3", source, new OperationContext());

        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (ArchiveEntry entry in session.EnumerateEntriesAsync(new OperationContext()))
            entries.Add(entry);
        Assert.Equal(4, entries.Count);

        using var data = (await session.OpenEntrySourceAsync(entries[0].Id, new OperationContext())).Value;
        Assert.Equal(plain, await data.ReadAllBytesBoundedAsync(1 << 20));
        using var text = (await session.OpenEntrySourceAsync(entries[1].Id, new OperationContext())).Value;
        Assert.Equal(plainText, await text.ReadAllBytesBoundedAsync(1024));
        using var warning = (await session.OpenEntrySourceAsync(entries[2].Id, new OperationContext())).Value;
        Assert.Equal(notice, await warning.ReadAllBytesBoundedAsync(1024));
        using var png = (await session.OpenEntrySourceAsync(entries[3].Id, new OperationContext())).Value;
        Assert.Equal(noAdler, await png.ReadAllBytesBoundedAsync(1024));
    }

    [Fact]
    public async Task AdlrOnlyArchiveWithUnknownSchemeRequiresKey()
    {
        byte[] plain = new byte[4096];
        for (int i = 0; i < plain.Length; i++) plain[i] = (byte)(i * 29 + 5);
        uint checksum = Xp3SchemeValidator.Adler32(plain);
        byte[] cipher = (byte[])plain.Clone();
        for (int i = 0; i < cipher.Length; i++) cipher[i] ^= 0x5A;
        byte[] archive = BuildXp3([new("unknown.bin", plain, cipher, InfoFlags: 0, Adlr: checksum)]);
        using var source = new MemoryBinarySource(archive);

        var opened = await new Xp3ArchiveFormat().OpenAsync("unknown.xp3", source, new OperationContext());

        Assert.False(opened.IsSuccess);
        Assert.Equal(DiagnosticCode.KeyRequired, opened.Error!.Code);
    }

    [Fact]
    public void Xp3FilterScriptRecoveryParsesOrdersAndControlTable()
    {
        string text = BuildScriptText(out byte[] tableBytes, 0x2F, 0x123);

        bool parsed = Xp3FilterScriptRecovery.TryParse(text, out Xp3KnownCxScheme? scheme);

        Assert.True(parsed);
        Assert.NotNull(scheme);
        Assert.Equal(0x2Fu, scheme!.Mask);
        Assert.Equal(0x123u, scheme.Offset);
        Assert.Equal([1, 2, 0], scheme.Prolog);
        Assert.Equal([2, 3, 5, 4, 1, 0], scheme.Odd);
        Assert.Equal([6, 5, 1, 0, 7, 2, 4, 3], scheme.Even);
        Assert.Equal(0x400, scheme.ControlBlock!.Length);
        for (int word = 0; word < 0x400; word++)
        {
            uint raw = BinaryPrimitives.ReadUInt32LittleEndian(tableBytes.AsSpan(word * 4, 4));
            Assert.Equal(unchecked(~raw), scheme.ControlBlock[word]);
        }
    }

    [Fact]
    public async Task Xp3FilterScriptRecoveryAppliesCompanionScriptToArchive()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"galforge-xp3filter-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string text = BuildScriptText(out _, 0x2F, 0x123);
            File.WriteAllText(Path.Combine(directory, "xp3filter.tjs"), text, new UTF8Encoding(false));
            Assert.True(Xp3FilterScriptRecovery.TryParse(text, out Xp3KnownCxScheme? scheme));
            Assert.NotNull(scheme);
            IXp3Transform transform = Xp3CryptoScheme.CreateKnownCxDec(scheme!);
            byte[] plain = new byte[6000];
            "TJS"u8.CopyTo(plain);
            for (int i = 3; i < plain.Length; i++) plain[i] = (byte)(i * 11 + 1);
            uint checksum = Xp3SchemeValidator.Adler32(plain);
            byte[] cipher = (byte[])plain.Clone();
            transform.Apply(cipher, checksum);
            string archivePath = Path.Combine(directory, "patch.xp3");
            File.WriteAllBytes(
                archivePath,
                BuildXp3([new("data.bin", plain, cipher, InfoFlags: 0, Adlr: checksum)]));

            var context = new OperationContext().WithCompanionResolver(new HostCompanionResolver(directory));
            using var source = new FileBinarySource(archivePath);
            var opened = await new Xp3ArchiveFormat().OpenAsync("patch.xp3", source, context);

            Assert.True(opened.IsSuccess, opened.Error?.Message);
            await using var session = opened.Value;
            var entries = new List<ArchiveEntry>();
            await foreach (ArchiveEntry entry in session.EnumerateEntriesAsync(context))
                entries.Add(entry);
            ArchiveEntry file = Assert.Single(entries);
            using var data = (await session.OpenEntrySourceAsync(file.Id, context)).Value;
            Assert.Equal(plain, await data.ReadAllBytesBoundedAsync(1 << 20));
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task ZstdCompressedIndexAndSegmentAreSupported()
    {
        byte[] payload = Encoding.UTF8.GetBytes("ZSTD compressed XP3 payload \u2603");
        byte[] packed = ZstdCompress(payload);
        uint checksum = Xp3SchemeValidator.Adler32(payload);
        byte[] archive = BuildXp3(
            [new("data.txt", payload, packed, InfoFlags: 0, Adlr: checksum, Compressed: true)],
            compressIndex: true);
        using var source = new MemoryBinarySource(archive);

        var opened = await new Xp3ArchiveFormat().OpenAsync("zstd.xp3", source, new OperationContext());

        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (ArchiveEntry entry in session.EnumerateEntriesAsync(new OperationContext()))
            entries.Add(entry);
        ArchiveEntry file = Assert.Single(entries);
        using var data = (await session.OpenEntrySourceAsync(file.Id, new OperationContext())).Value;
        Assert.Equal(payload, await data.ReadAllBytesBoundedAsync(1024));
    }

    [Fact]
    public async Task FirstFileSingleByteXorMarkerIsDecoded()
    {
        byte[] plain = Encoding.UTF8.GetBytes("//!XP3FIRSTFILE!\r\n// startup.tjs");
        byte[] stored = plain.Select(static value => (byte)(value ^ 0x74)).ToArray();
        uint checksum = Xp3SchemeValidator.Adler32(plain);
        byte[] archive = BuildXp3([new("startup.tjs", plain, stored, InfoFlags: 0x80000000u, Adlr: checksum)]);
        using var source = new MemoryBinarySource(archive);
        var context = new OperationContext().WithCompanionResolver(new HostCompanionResolver(Path.GetTempPath()));

        var opened = await new Xp3ArchiveFormat().OpenAsync("a.xp3", source, context);

        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (ArchiveEntry entry in session.EnumerateEntriesAsync(context))
            entries.Add(entry);
        ArchiveEntry file = Assert.Single(entries);
        using var data = (await session.OpenEntrySourceAsync(file.Id, context)).Value;
        Assert.Equal(plain, await data.ReadAllBytesBoundedAsync(1024));
    }

    [Fact]
    public async Task AliasResolvedProtectedArchiveNoticeIsSkippedDuringDetectionAndExtraction()
    {
        IXp3Transform mado = Xp3CryptoScheme.Parse("""{"profile":"mado","seed":"0x00000000"}""");
        byte[] plain = new byte[6000];
        "TJS2"u8.CopyTo(plain);
        for (int i = 4; i < plain.Length; i++) plain[i] = (byte)(i * 13 + 7);
        uint checksum = Xp3SchemeValidator.Adler32(plain);
        byte[] cipher = (byte[])plain.Clone();
        mado.Apply(cipher, checksum);
        byte[] notice = Encoding.UTF8.GetBytes("$$$ This is a protected archive. $$$");
        const uint noticeKey = 0x689792E4u;
        const string noticeName = "$$$ This is a protected archive. $$$.txt";
        byte[] archive = BuildXp3(
        [
            new("data.tjs", plain, cipher, InfoFlags: 0, Adlr: checksum),
            new("0a784000b881a52857d00317f545af36", notice, notice, InfoFlags: 0, Adlr: noticeKey, Alias: noticeName)
        ]);

        using var source = new MemoryBinarySource(archive);
        var context = new OperationContext().WithCompanionResolver(new HostCompanionResolver(Path.GetTempPath()));
        var opened = await new Xp3ArchiveFormat().OpenAsync("a.xp3", source, context);

        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (ArchiveEntry entry in session.EnumerateEntriesAsync(context))
            entries.Add(entry);
        Assert.Equal(2, entries.Count);
        Assert.Contains(entries, entry => entry.NormalizedPath == noticeName);
        using var noticeData = (await session.OpenEntrySourceAsync(entries[1].Id, context)).Value;
        Assert.Equal(notice, await noticeData.ReadAllBytesBoundedAsync(1024));
    }

    private static string BuildScriptText(out byte[] tableBytes, uint mask, uint offset)
    {
        tableBytes = new byte[0x400 * 4];
        for (int i = 0; i < tableBytes.Length; i++) tableBytes[i] = (byte)((i * 37 + 11) & 0xFF);
        var block = new StringBuilder();
        for (int i = 0; i < tableBytes.Length; i++)
        {
            if (i % 16 == 0) block.Append("\n\t");
            block.Append("0x").Append(tableBytes[i].ToString("X2")).Append(',');
        }

        return $$"""
            tempBlock = [{{block}}];
            bondary = (hash & 0x{{mask:X}}) + 0x{{offset:X}};
            function xcode_building_first_stage(xcode) {
                switch (xcode_rand() % 3) {
                    case 1:
                        EncryptionControlBlock[xcode_rand() & 0x3ff];
                        break;
                    case 0:
                        xcode_op_load_arg;
                        break;
                    case 2:
                        xcode_rand();
                        break;
                }
            }
            function xcode_building_stage0(xcode, stage) {
                switch (xcode_rand() & 7) {
                    case 0: xcode_op_xor_val; break;
                    case 1: xcode_op_interlace; break;
                    case 2: xcode_op_dec; break;
                    case 3: xcode_op_not; break;
                    case 4: xcode_op_add_val; break;
                    case 5: xcode_op_neg; break;
                    case 6: xcode_op_table_ECB; break;
                    case 7: xcode_op_inc; break;
                }
            }
            function xcode_building_stage1(xcode, stage) {
                switch (xcode_rand() % 6) {
                    case 0: xcode_op_add_reg; break;
                    case 1: xcode_op_neg; xcode_op_add_reg; break;
                    case 2: xcode_op_sub_reg; break;
                    case 3: xcode_op_imul_reg; break;
                    case 4: xcode_op_shl_reg; break;
                    case 5: xcode_op_shr_reg; break;
                }
            }
            """;
    }

    private static byte[] ZstdCompress(byte[] data)
    {
        using var output = new MemoryStream();
        using (var zstd = new ZstdSharp.CompressionStream(output, level: 3, leaveOpen: true))
            zstd.Write(data);
        return output.ToArray();
    }

    private static byte[] BuildXp3(
        IReadOnlyList<Entry> entries,
        bool compressIndex = false, bool interleavedAliases = false)
    {
        static byte[] Chunk(string tag, byte[] data) =>
            [.. Encoding.ASCII.GetBytes(tag), .. L(data.Length), .. data];

        var data = new MemoryStream();
        var index = new MemoryStream();
        void WriteAlias(Entry entry)
        {
            if (entry.Alias is null) return;
            byte[] hash = BitConverter.GetBytes(entry.Adlr);
            byte[] alias = Encoding.Unicode.GetBytes(entry.Alias);
            index.Write(Chunk(interleavedAliases ? "Yuzu" : "eliF", [.. hash, .. BitConverter.GetBytes((ushort)entry.Alias.Length), .. alias]));
        }
        if (!interleavedAliases)
            foreach (Entry entry in entries) WriteAlias(entry);
        foreach (Entry entry in entries)
        {
            if (interleavedAliases) WriteAlias(entry);
            long offset = 19 + data.Length;
            data.Write(entry.Stored);
            byte[] info =
            [
                .. BitConverter.GetBytes(entry.InfoFlags),
                .. L(entry.Plain.Length),
                .. L(entry.Stored.Length),
                .. BitConverter.GetBytes((ushort)entry.Name.Length),
                .. Encoding.Unicode.GetBytes(entry.Name)
            ];
            uint method = entry.Compressed ? 1u : 0u;
            byte[] segment =
            [
                .. BitConverter.GetBytes(method),
                .. L(offset),
                .. L(entry.Plain.Length),
                .. L(entry.Stored.Length)
            ];
            var chunks = new MemoryStream();
            chunks.Write(Chunk("info", info));
            chunks.Write(Chunk("segm", segment));
            if (entry.Adlr != 0)
                chunks.Write(Chunk("adlr", BitConverter.GetBytes(entry.Adlr)));
            index.Write(Chunk("File", chunks.ToArray()));
        }

        byte[] indexRaw = index.ToArray();
        byte[] zip = compressIndex ? ZstdCompress(indexRaw) : ZlibCompress(indexRaw);
        long indexOffset = 19 + data.Length;
        using var archive = new MemoryStream();
        archive.Write([88, 80, 51, 13, 10, 32, 10, 26, 139, 103, 1]);
        archive.Write(L(indexOffset));
        archive.Write(data.ToArray());
        archive.WriteByte(1);
        archive.Write(L(zip.Length));
        archive.Write(L(indexRaw.Length));
        archive.Write(zip);
        return archive.ToArray();
    }

    private static byte[] ZlibCompress(byte[] data)
    {
        using var output = new MemoryStream();
        using (var zlib = new System.IO.Compression.ZLibStream(
                   output,
                   System.IO.Compression.CompressionLevel.Optimal,
                   leaveOpen: true))
            zlib.Write(data);
        return output.ToArray();
    }

    private static byte[] L(long value) => BitConverter.GetBytes(value);
}
