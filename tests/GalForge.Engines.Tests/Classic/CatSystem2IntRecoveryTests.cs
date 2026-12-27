using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public sealed class CatSystem2IntRecoveryTests
{
    private const string TestResourceKey = "testkey!";
    private static readonly string[] SampleNames = ["bg001.hg3", "bg002.hg3", "se001.ogg", "config.txt"];
    private static readonly byte[] Payload = "CAT2-PAYLOAD!"u8.ToArray();

    [Fact]
    public void SeedMatchesGarBroKnownKeysVectors()
    {
        Assert.Equal(4124520947u, CatSystem2KeyRecovery.SeedFromPassphrase("CL-8390LX5M"));
        Assert.Equal(497914144u, CatSystem2KeyRecovery.SeedFromPassphrase("FW-6JD55162"));
    }

    [Fact]
    public void ReadsVCode2ResourceWithXoredKeyCode()
    {
        const string passphrase = "SECRET-42";
        byte[] key = Encoding.ASCII.GetBytes(TestResourceKey);
        byte[] keyCode = key.Select(b => (byte)(b ^ 0xCD)).ToArray();
        byte[] pe = BuildPe(
            ("V_CODE2", "DATA", EncryptPassphrase(key, passphrase)),
            ("KEY_CODE", "KEY", keyCode));

        var candidates = CatSystem2KeyRecovery.PassphrasesFromExecutable(pe, "game.exe");
        var match = Assert.Single(candidates, c => c.Passphrase == passphrase);
        Assert.Equal("game.exe:V_CODE2", match.Source);
    }

    [Fact]
    public void FallsBackToWindmillKeyWhenKeyCodeMissing()
    {
        const string passphrase = "WINDMILL-KEY";
        byte[] pe = BuildPe(("V_CODE2", "DATA", EncryptPassphrase("windmill"u8.ToArray(), passphrase)));

        var candidates = CatSystem2KeyRecovery.PassphrasesFromExecutable(pe, "legacy.exe");
        Assert.Contains(candidates, c => c.Passphrase == passphrase);
    }

    [Fact]
    public void IgnoresMalformedExecutables()
    {
        Assert.Empty(CatSystem2KeyRecovery.PassphrasesFromExecutable([], "empty.exe"));
        Assert.Empty(CatSystem2KeyRecovery.PassphrasesFromExecutable("MZ"u8.ToArray(), "short.exe"));
        Assert.Empty(CatSystem2KeyRecovery.PassphrasesFromExecutable(new byte[512], "zero.exe"));
    }

    [Fact]
    public async Task RecoversFromSiblingExecutableAndDecryptsEntries()
    {
        const string passphrase = "SECRET-42";
        byte[] key = Encoding.ASCII.GetBytes(TestResourceKey);
        byte[] archive = BuildKif(passphrase);
        byte[] pe = BuildPe(
            ("V_CODE2", "DATA", EncryptPassphrase(key, passphrase)),
            ("KEY_CODE", "KEY", key.Select(b => (byte)(b ^ 0xCD)).ToArray()));
        var resolver = new DictionaryCompanionResolver(new Dictionary<string, byte[]> { ["game.exe"] = pe });

        var format = new CatSystem2IntArchiveFormat();
        using var source = new MemoryBinarySource(archive);
        var opened = await format.OpenAsync("image.int", source, Context(resolver));
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        Assert.Equal("game.exe:V_CODE2", session.Metadata["keySource"]);

        var entries = await EnumerateAsync(session);
        Assert.Equal(SampleNames, entries.Select(e => e.OriginalName).ToArray());
        await AssertEntryPayloadAsync(session, entries[0]);
    }

    [Fact]
    public async Task RecoversFromExecutableInParentDirectory()
    {
        const string passphrase = "SECRET-42";
        byte[] key = Encoding.ASCII.GetBytes(TestResourceKey);
        byte[] archive = BuildKif(passphrase);
        byte[] pe = BuildPe(
            ("V_CODE2", "DATA", EncryptPassphrase(key, passphrase)),
            ("KEY_CODE", "KEY", key.Select(b => (byte)(b ^ 0xCD)).ToArray()));
        var resolver = new DictionaryCompanionResolver(
            new Dictionary<string, byte[]> { ["../game.exe"] = pe });

        var format = new CatSystem2IntArchiveFormat();
        using var source = new MemoryBinarySource(archive);
        var opened = await format.OpenAsync("image.int", source, Context(resolver));
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        Assert.Equal("../game.exe:V_CODE2", session.Metadata["keySource"]);
    }

    [Fact]
    public async Task FallsBackToBuiltInKnownPassphrase()
    {
        byte[] archive = BuildKif("FW-6JD55162");
        var format = new CatSystem2IntArchiveFormat();
        using var source = new MemoryBinarySource(archive);
        var opened = await format.OpenAsync("image.int", source, OperationContext.Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        Assert.Equal("built-in:Grisaia no Kajitsu", session.Metadata["keySource"]);

        var entries = await EnumerateAsync(session);
        Assert.Equal(SampleNames, entries.Select(e => e.OriginalName).ToArray());
        await AssertEntryPayloadAsync(session, entries[0]);
    }

    [Fact]
    public async Task RejectsExecutablePassphraseThatFailsTocValidation()
    {
        byte[] archive = BuildKif("REAL-KEY-1");
        byte[] pe = BuildPe(("V_CODE2", "DATA", EncryptPassphrase("wrongkey"u8.ToArray(), "WRONG-KEY")));
        var resolver = new DictionaryCompanionResolver(new Dictionary<string, byte[]> { ["game.exe"] = pe });

        var format = new CatSystem2IntArchiveFormat();
        using var source = new MemoryBinarySource(archive);
        var opened = await format.OpenAsync("image.int", source, Context(resolver));
        Assert.False(opened.IsSuccess);
        Assert.Equal(DiagnosticCode.KeyRequired, opened.Error!.Code);
        Assert.Equal("v_code2", Assert.Single(opened.Error.Requirement!.RequiredParameters).KeyName);
    }

    [Fact]
    public async Task RecoversSingleEntryArchive()
    {
        string[] names = ["test_mastervol.ogg"];
        byte[] archive = BuildKif("FW-6JD55162", names);
        var format = new CatSystem2IntArchiveFormat();
        using var source = new MemoryBinarySource(archive);
        var opened = await format.OpenAsync("pcm_l.int", source, OperationContext.Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        Assert.Equal(names, (await EnumerateAsync(session)).Select(e => e.OriginalName).ToArray());
    }

    [Fact]
    public async Task RecoversSmallArchiveWithUppercasePrefix()
    {
        string[] names = ["FF_OP1.mpg", "FF_OP2.mpg"];
        byte[] archive = BuildKif("FW-6JD55162", names);
        var format = new CatSystem2IntArchiveFormat();
        using var source = new MemoryBinarySource(archive);
        var opened = await format.OpenAsync("movie.int", source, OperationContext.Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        Assert.Equal(names, (await EnumerateAsync(session)).Select(e => e.OriginalName).ToArray());
    }

    [Theory]
    [InlineData("REAL-KEY-1", true)]
    [InlineData("WRONG-KEY", false)]
    public async Task ExplicitKeyTakesPriorityAndIsValidated(string key, bool expected)
    {
        byte[] archive = BuildKif("REAL-KEY-1");
        var format = new CatSystem2IntArchiveFormat();
        using var source = new MemoryBinarySource(archive);
        var opened = await format.OpenAsync("image.int", source, Context(null, key));
        Assert.Equal(expected, opened.IsSuccess);
        if (expected)
        {
            await using var session = opened.Value;
            Assert.Equal("explicit", session.Metadata["keySource"]);
        }
        else
        {
            Assert.Equal(DiagnosticCode.ProtectedResource, opened.Error!.Code);
            Assert.NotNull(opened.Error.Requirement);
        }
    }

    private static OperationContext Context(ICompanionResolver? resolver, string? explicitKey = null)
    {
        var withKey = explicitKey is null ? OperationContext.Default : Fixture.With("v_code2", explicitKey);
        return new OperationContext
        {
            CancellationToken = withKey.CancellationToken,
            Progress = withKey.Progress,
            Limits = withKey.Limits,
            CompanionResolver = resolver,
            Diagnostics = withKey.Diagnostics,
            Keys = withKey.Keys,
            TempDirectory = withKey.TempDirectory
        };
    }

    private static async Task<List<ArchiveEntry>> EnumerateAsync(IArchiveSession session)
    {
        var entries = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(OperationContext.Default))
            entries.Add(entry);
        return entries;
    }

    private static async Task AssertEntryPayloadAsync(IArchiveSession session, ArchiveEntry entry)
    {
        var opened = await session.OpenEntrySourceAsync(entry.Id, OperationContext.Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var source = opened.Value;
        Assert.Equal(Payload, source.ReadBytesAt(0, Payload.Length));
    }

    private static byte[] EncryptPassphrase(byte[] key, string passphrase)
    {
        int length = Math.Max(8, ((Encoding.ASCII.GetByteCount(passphrase) + 1 + 7) / 8) * 8);
        byte[] data = new byte[length];
        Encoding.ASCII.GetBytes(passphrase, data);
        new KifBlowfish(key).Encrypt(data);
        return data;
    }

    private static byte[] BuildKif(string passphrase, string[]? names = null)
    {
        names ??= SampleNames;
        int count = names.Length + 1;
        long tocLength = count * 72L;
        int dataStart = (int)(8 + tocLength);
        byte[] file = new byte[dataStart + Payload.Length];
        "KIF\0"u8.CopyTo(file);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), (uint)count);
        "__key__.dat\0"u8.CopyTo(file.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(8 + 68), 42);

        uint seed = CatSystem2KeyRecovery.SeedFromPassphrase(passphrase);
        var cipher = new KifBlowfish(CatSystem2KeyRecovery.FirstRandom(42));
        Payload.CopyTo(file.AsSpan(dataStart));
        cipher.Encrypt(file.AsSpan(dataStart, Payload.Length));

        for (int i = 1; i <= names.Length; i++)
        {
            int p = 8 + i * 72;
            EncodeName(names[i - 1], i, seed).CopyTo(file.AsSpan(p));
            byte[] block = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(block, (uint)dataStart);
            BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(4), (uint)Payload.Length);
            cipher.Encrypt(block);
            uint encPos = BinaryPrimitives.ReadUInt32LittleEndian(block);
            uint encLen = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(4));
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(p + 64), unchecked(encPos - (uint)i));
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(p + 68), encLen);
        }

        return file;
    }

    private static byte[] EncodeName(string plain, int index, uint seed)
    {
        const string letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
        byte[] name = new byte[64];
        Encoding.ASCII.GetBytes(plain).CopyTo(name, 0);
        uint r = CatSystem2KeyRecovery.FirstRandom(unchecked(seed + (uint)index));
        int shift = (byte)(r + (r >> 8) + (r >> 16) + (r >> 24));
        for (int j = 0; j < name.Length; j++)
        {
            int p = letters.IndexOf((char)name[j]);
            if (p < 0) continue;
            int k = ((51 - p - shift - j) % 52 + 52) % 52;
            name[j] = (byte)letters[k];
        }
        return name;
    }

    private const int SectionRva = 0x1000;
    private const int SectionFileOffset = 0x400;

    private static byte[] BuildPe(params (string Type, string Name, byte[] Data)[] resources)
    {
        int n = resources.Length;
        int rootSize = 16 + 8 * n;
        int blockSize = 2 * 24 + 16;
        int blocksStart = rootSize;
        int stringsStart = blocksStart + blockSize * n;

        var typeStrOff = new int[n];
        var nameStrOff = new int[n];
        var typeDirOff = new int[n];
        var nameDirOff = new int[n];
        var dataEntryOff = new int[n];
        var blobOff = new int[n];

        int stringsLen = 0;
        for (int i = 0; i < n; i++)
        {
            typeStrOff[i] = stringsStart + stringsLen;
            stringsLen += 2 + resources[i].Type.Length * 2;
            nameStrOff[i] = stringsStart + stringsLen;
            stringsLen += 2 + resources[i].Name.Length * 2;
        }

        int blobStart = Align8(stringsStart + stringsLen);
        int blobLen = 0;
        for (int i = 0; i < n; i++)
        {
            typeDirOff[i] = blocksStart + i * blockSize;
            nameDirOff[i] = typeDirOff[i] + 24;
            dataEntryOff[i] = nameDirOff[i] + 24;
            blobOff[i] = blobStart + blobLen;
            blobLen += Align8(resources[i].Data.Length);
        }

        byte[] section = new byte[blobStart + blobLen];
        PutDirectoryHeader(section, 0, named: n, ids: 0);
        for (int i = 0; i < n; i++)
        {
            PutEntry(section, 16 + i * 8,
                0x80000000u | (uint)typeStrOff[i], 0x80000000u | (uint)typeDirOff[i]);
            PutDirectoryHeader(section, typeDirOff[i], named: 1, ids: 0);
            PutEntry(section, typeDirOff[i] + 16,
                0x80000000u | (uint)nameStrOff[i], 0x80000000u | (uint)nameDirOff[i]);
            PutDirectoryHeader(section, nameDirOff[i], named: 0, ids: 1);
            PutEntry(section, nameDirOff[i] + 16, 1033u, (uint)dataEntryOff[i]);

            BinaryPrimitives.WriteUInt32LittleEndian(
                section.AsSpan(dataEntryOff[i]), (uint)(SectionRva + blobOff[i]));
            BinaryPrimitives.WriteUInt32LittleEndian(
                section.AsSpan(dataEntryOff[i] + 4), (uint)resources[i].Data.Length);
            resources[i].Data.CopyTo(section.AsSpan(blobOff[i]));
            PutUtf16String(section, typeStrOff[i], resources[i].Type);
            PutUtf16String(section, nameStrOff[i], resources[i].Name);
        }

        byte[] pe = new byte[SectionFileOffset + section.Length];
        pe[0] = (byte)'M';
        pe[1] = (byte)'Z';
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(0x3C), 0x80);
        const int peOffset = 0x80;
        "PE\0\0"u8.CopyTo(pe.AsSpan(peOffset));
        int coff = peOffset + 4;
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(coff), 0x14C);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(coff + 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(coff + 16), 0xE0);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(coff + 18), 0x0102);

        int optional = coff + 20;
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(optional), 0x10B);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(optional + 96 + 16), SectionRva);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(optional + 96 + 20), (uint)section.Length);

        int sectionHeader = optional + 0xE0;
        ".rsrc"u8.CopyTo(pe.AsSpan(sectionHeader));
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(sectionHeader + 8), (uint)section.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(sectionHeader + 12), SectionRva);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(sectionHeader + 16), (uint)section.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(sectionHeader + 20), SectionFileOffset);
        section.CopyTo(pe.AsSpan(SectionFileOffset));
        return pe;
    }

    private static int Align8(int value) => (value + 7) & ~7;

    private static void PutDirectoryHeader(byte[] section, int offset, int named, int ids)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(section.AsSpan(offset + 12), (ushort)named);
        BinaryPrimitives.WriteUInt16LittleEndian(section.AsSpan(offset + 14), (ushort)ids);
    }

    private static void PutEntry(byte[] section, int offset, uint nameField, uint dataField)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(section.AsSpan(offset), nameField);
        BinaryPrimitives.WriteUInt32LittleEndian(section.AsSpan(offset + 4), dataField);
    }

    private static void PutUtf16String(byte[] section, int offset, string value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(section.AsSpan(offset), (ushort)value.Length);
        Encoding.Unicode.GetBytes(value).CopyTo(section.AsSpan(offset + 2));
    }

    private sealed class DictionaryCompanionResolver(Dictionary<string, byte[]> files) : ICompanionResolver
    {
        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(
            string referencePath,
            OperationContext context)
        {
            if (files.TryGetValue(referencePath, out byte[]? data))
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(data)));
            return ValueTask.FromResult(
                Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, "missing", referencePath));
        }

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(
            string directoryOrEmpty,
            CancellationToken cancellationToken = default)
        {
            string dir = directoryOrEmpty.Replace('\\', '/').Trim('/');
            string prefix = dir.Length == 0 ? "" : dir + "/";
            string[] names = files.Keys
                .Where(path => path.StartsWith(prefix, StringComparison.Ordinal) &&
                               !path[prefix.Length..].Contains('/'))
                .Select(path => path[prefix.Length..])
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return ValueTask.FromResult<IReadOnlyList<string>>(names);
        }
    }
}
