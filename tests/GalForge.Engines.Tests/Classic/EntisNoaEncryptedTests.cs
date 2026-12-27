using System.Buffers.Binary;
using System.Text;
using GalForge.Core.Operations;
using GalForge.Engines.Classic;
using GalForge.Infrastructure.IO;

namespace GalForge.Engines.Tests.Classic;

public sealed class EntisNoaEncryptedTests
{
    // Official noa32c 1.10A output: /p /crypt /pass test a.txt -> crypt.noa
    private const string SimpleCrypt32Archive =
        "RW50aXMaAAAABAACAAAAAEVSSVNBLUFyY2hpdmUgZmlsZQAAAAAAAAAAAAAAAAAAAAAAAAAAAABmAAAAAAAAAERpckVudHJ5OgAAAAAAAAABAAAACwAAAAAAAAAAAAABAAAAIEoAAAAAAAAAHSIAARwM6gcIAAAAhRFKDdtDFm4GAAAAYS50eHQAZmlsZWRhdGEMAAAAAAAAANVUahkulrIe4CzTmA==";

    // Official noa32c output: /p /erisa_crypt /pass test a.txt -> erisacrypt.noa
    private const string ErisaCrypt32Archive =
        "RW50aXMaAAAABAACAAAAAEVSSVNBLUFyY2hpdmUgZmlsZQAAAAAAAAAAAAAAAAAAAAAAAAAAAABqAAAAAAAAAERpckVudHJ5OgAAAAAAAAABAAAACwAAAAAAAAAAAAABEAAAoEoAAAAAAAAAHSIAARwM6gcIAAAAhRFKDYsLbgMGAAAAYS50eHQAZmlsZWRhdGEQAAAAAAAAAN3z5uJs9hB9ts67BfudLug=";

    // Official noa32c output: /p /bshf /pass test a.txt -> bshf.noa
    private const string BshfArchive =
        "RW50aXMaAAAABAACAAAAAEVSSVNBLUFyY2hpdmUgZmlsZQAAAAAAAAAAAAAAAAAAAAAAAAAAAAB2AAAAAAAAAERpckVudHJ5MgAAAAAAAAABAAAACwAAAAAAAAAAAAABAAAAQEIAAAAAAAAAHSIAARwM6gcAAAAABgAAAGEudHh0AGZpbGVkYXRhJAAAAAAAAAAkCKtBUC9dAjVGJtJQDBEEA5DAwgG9xFdbAAwKIzS+BnUpfwM=";

    // Official noa32c output: /p /crypt /pass 36EF3F8E163D80B360BA3EA4F221B36B a.txt
    // where the password is upper(MD5(ASCII(upper(MD5(bytes 0..255))))).
    internal const string DataDerivedPassword = "36EF3F8E163D80B360BA3EA4F221B36B";

    private const string DataDerivedArchive =
        "RW50aXMaAAAABAACAAAAAEVSSVNBLUFyY2hpdmUgZmlsZQAAAAAAAAAAAAAAAAAAAAAAAAAAAABmAAAAAAAAAERpckVudHJ5OgAAAAAAAAABAAAACwAAAAAAAAAAAAABAAAAIEoAAAAAAAAANwcBARwM6gcIAAAAhRFKDWxyLKsGAAAAYS50eHQAZmlsZWRhdGEMAAAAAAAAANB7oaL5+z1RQmGS0w==";

    private static OperationContext WithPassword(string password) => new()
    {
        Keys = new DictionaryKeyMaterialProvider(new[] { new KeyValuePair<string, string>("entis_noa_password", password) }),
    };

    private static async Task<string> ReadSingleEntry(string base64, OperationContext context)
    {
        using var source = new MemoryBinarySource(Convert.FromBase64String(base64));
        var opened = await new EntisNoaArchiveFormat().OpenAsync("a.noa", source, context);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(context)) entries.Add(entry);
        var only = Assert.Single(entries);
        Assert.Equal("a.txt", only.NormalizedPath);
        var read = await session.OpenEntrySourceAsync(only.Id, context);
        Assert.True(read.IsSuccess, read.Error?.Message);
        using var stream = read.Value;
        return Encoding.ASCII.GetString(stream.ReadBytesAt(0, (int)stream.Length));
    }

    [Fact]
    public async Task DecryptsSimpleCrypt32Entry()
    {
        Assert.Equal("hello world", await ReadSingleEntry(SimpleCrypt32Archive, WithPassword("test")));
    }

    [Fact]
    public async Task DecryptsErisaCrypt32Entry()
    {
        Assert.Equal("hello world", await ReadSingleEntry(ErisaCrypt32Archive, WithPassword("test")));
    }

    [Fact]
    public async Task DecryptsBshfEntry()
    {
        Assert.Equal("hello world", await ReadSingleEntry(BshfArchive, WithPassword("test")));
    }

    [Fact]
    public async Task EncryptedEntryWithoutPasswordIsUnavailable()
    {
        using var source = new MemoryBinarySource(Convert.FromBase64String(SimpleCrypt32Archive));
        var opened = await new EntisNoaArchiveFormat().OpenAsync("a.noa", source, OperationContext.Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(OperationContext.Default)) entries.Add(entry);
        var only = Assert.Single(entries);
        Assert.Equal(ArchiveEntryCapabilities.None, only.Capabilities & ArchiveEntryCapabilities.Extract);
        Assert.Contains("entis_noa_password", only.Metadata!["unavailableReason"]);
    }

    [Fact]
    public async Task WrongPasswordReportsKeyRequired()
    {
        using var source = new MemoryBinarySource(Convert.FromBase64String(SimpleCrypt32Archive));
        var context = WithPassword("wrong-password");
        var opened = await new EntisNoaArchiveFormat().OpenAsync("a.noa", source, context);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(context)) entries.Add(entry);
        var only = Assert.Single(entries);
        var read = await session.OpenEntrySourceAsync(only.Id, context);
        Assert.False(read.IsSuccess);
        Assert.Equal(DiagnosticCode.KeyRequired, read.Error!.Code);
    }

    [Fact]
    public void ValidatesPasswordAgainstEncryptedEntry()
    {
        using var source = new MemoryBinarySource(Convert.FromBase64String(SimpleCrypt32Archive));
        var context = new OperationContext();
        Assert.True(EntisNoaArchiveFormat.ValidatePassword(source, "test", context));
        Assert.False(EntisNoaArchiveFormat.ValidatePassword(source, "wrong", context));
        Assert.False(EntisNoaArchiveFormat.ValidatePassword(source, "", context));
    }

    [Fact]
    public void ValidatesBshfPasswordByEntisSignature()
    {
        using var source = new MemoryBinarySource(Convert.FromBase64String(BshfArchive));
        var context = new OperationContext();
        // The official fixture stores "hello world", not an Entis container, so BSHF
        // validation cannot authenticate it and must report invalid rather than guessing.
        Assert.False(EntisNoaArchiveFormat.ValidatePassword(source, "test", context));
    }

    [Fact]
    public void ExtractsArchiveKeysFromCotomiXml()
    {
        const string xml = """
            <?xml version="1.0" encoding="Shift_JIS"?>
            <script src="script.csx">
              <archive path="$(CURRENT)\script.noa"/>
              <archive path="$(CURRENT)\wm_window.noa" key="216236E2939BA0733180C57EC6D33F17"/>
            </script>
            """;
        Assert.Equal(["216236E2939BA0733180C57EC6D33F17"],
            EntisNoaCompanionKeys.ParseArchiveKeys(xml, "wm_window.noa").ToList());
        Assert.Empty(EntisNoaCompanionKeys.ParseArchiveKeys(xml, "script.noa"));
    }

    [Fact]
    public void ReadsRcDataResourceFromPortableExecutable()
    {
        byte[] payload = Encoding.ASCII.GetBytes("ERISA-N compressed XML placeholder");
        byte[] pe = BuildPeWithRcData("IDR_COTOMI", payload);
        Assert.Equal(payload, EntisNoaCompanionKeys.ReadRcDataForTests(pe, "IDR_COTOMI"));
        Assert.Null(EntisNoaCompanionKeys.ReadRcDataForTests(pe, "OTHER_RESOURCE"));
    }

    [Fact]
    public void DerivesPasswordsFromCompanionDataBlock()
    {
        byte[] block = new byte[256];
        for (int i = 0; i < block.Length; i++) block[i] = (byte)i;
        var candidates = EntisNoaCompanionKeys.DeriveDataArchiveKeys(block).ToList();
        Assert.Contains("E2C865DB4162BED963BFAA9EF6AC18F0", candidates);
        Assert.Contains(DataDerivedPassword, candidates);
    }

    [Fact]
    public async Task RecoversPasswordFromCompanionDataArchive()
    {
        byte[] data = new byte[0x100000 + 256];
        int blockOffset = data.Length - 0x100000;
        for (int i = 0; i < 256; i++) data[blockOffset + i] = (byte)i;
        var resolver = new DataCompanionResolver("l2qdata.noa", data);
        var context = new OperationContext { CompanionResolver = resolver };

        using var source = new MemoryBinarySource(Convert.FromBase64String(DataDerivedArchive));
        var opened = await new EntisNoaArchiveFormat().OpenAsync("l2qsys.noa", source, context);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(context)) entries.Add(entry);
        var only = Assert.Single(entries);
        var read = await session.OpenEntrySourceAsync(only.Id, context);
        Assert.True(read.IsSuccess, read.Error?.Message);
        using var stream = read.Value;
        Assert.Equal("hello world", Encoding.ASCII.GetString(stream.ReadBytesAt(0, (int)stream.Length)));
    }

    private sealed class DataCompanionResolver(string name, byte[] content) : ICompanionResolver
    {
        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(
            string referencePath, OperationContext context) =>
            ValueTask.FromResult(
                string.Equals(referencePath.Replace('\\', '/'), name, StringComparison.OrdinalIgnoreCase)
                    ? Result<IBinarySource>.Ok(new MemoryBinarySource(content))
                    : Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, "missing"));

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(
            string directoryOrEmpty, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<string>>(
                string.IsNullOrEmpty(directoryOrEmpty) ? [name] : []);
    }

    private static byte[] BuildPeWithRcData(string name, byte[] data)
    {
        const int peOffset = 0x40, optionalSize = 0xE0;
        const int rawBase = 0x200, rvaBase = 0x1000;
        byte[] pe = new byte[rawBase + 0x1000];
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(0), 0x5A4D);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(0x3C), peOffset);
        pe[peOffset] = (byte)'P'; pe[peOffset + 1] = (byte)'E';
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(peOffset + 6), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(peOffset + 20), optionalSize);
        int optional = peOffset + 24;
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(optional), 0x10b);
        int directory = optional + 96;
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(directory + 16), rvaBase);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(directory + 20), 0x1000);
        int section = optional + optionalSize;
        Encoding.ASCII.GetBytes(".rsrc").CopyTo(pe, section);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(section + 8), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(section + 12), rvaBase);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(section + 16), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(section + 20), rawBase);

        int res = rawBase;
        // Root directory: one id entry (type 10).
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(res + 14), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(res + 16), 10);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(res + 20), 0x80000020u);
        // Name directory: one named entry.
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(res + 0x20 + 12), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(res + 0x20 + 16), 0x80000040u);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(res + 0x20 + 20), 0x80000080u);
        // Name string.
        byte[] nameBytes = Encoding.Unicode.GetBytes(name);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(res + 0x40), (ushort)name.Length);
        nameBytes.CopyTo(pe, res + 0x42);
        // Language directory: one id entry.
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(res + 0x80 + 14), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(res + 0x80 + 16), 0x409);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(res + 0x80 + 20), 0xC0);
        // Data entry.
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(res + 0xC0), rvaBase + 0x100);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(res + 0xC4), (uint)data.Length);
        data.CopyTo(pe, res + 0x100);
        return pe;
    }
}
