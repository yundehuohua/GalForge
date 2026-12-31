using System.Buffers.Binary;
using System.Text;

namespace GalForge.Engines.Tests.Classic;

public sealed class LeafKcapLacTests
{
    static LeafKcapLacTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    private static byte[] LiteralLzss(byte[] plain)
    {
        var output = new List<byte>();
        for (int offset = 0; offset < plain.Length; offset += 8)
        {
            int count = Math.Min(8, plain.Length - offset);
            output.Add((byte)((1 << count) - 1));
            for (int i = 0; i < count; i++)
                output.Add(plain[offset + i]);
        }
        return [.. output];
    }

    private static async Task<(string Name, byte[] Data)> ExtractSingleAsync(
        IArchiveFormat format,
        string fileName,
        byte[] archive)
    {
        using var source = new MemoryBinarySource(archive);
        var open = await format.OpenAsync(fileName, source, OperationContext.Default);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(OperationContext.Default))
            entries.Add(entry);
        var item = Assert.Single(entries);
        var result = await session.OpenEntrySourceAsync(item.Id, OperationContext.Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        await using var data = result.Value;
        return (item.NormalizedPath, data.ReadBytesAt(0, checked((int)data.Length)));
    }

    [Fact]
    public async Task KcapV2PackedEntryUsesPrefixAndOkumuraLzss()
    {
        byte[] plain = Encoding.ASCII.GetBytes("synthetic packed KCAP v2 payload");
        byte[] lzss = LiteralLzss(plain);
        byte[] payload = new byte[8 + lzss.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4), (uint)plain.Length);
        lzss.CopyTo(payload, 8);

        const int indexOffset = 16;
        const int stride = 0x2C;
        const int dataOffset = indexOffset + stride;
        byte[] archive = new byte[dataOffset + payload.Length];
        "KCAP"u8.CopyTo(archive);
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(12), 1);
        int record = indexOffset;
        archive[record] = 1;
        Encoding.ASCII.GetBytes("packed.txt").CopyTo(archive, record + 4);
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(record + 0x20), (uint)plain.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(record + 0x24), dataOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(record + 0x28), (uint)payload.Length);
        payload.CopyTo(archive, dataOffset);

        var extracted = await ExtractSingleAsync(new LeafKcapArchiveFormat(), "test.pak", archive);
        Assert.Equal("packed.txt", extracted.Name);
        Assert.Equal(plain, extracted.Data);
    }

    [Fact]
    public async Task LacPakPackedEntryDecodesXorNameAndSizePrefix()
    {
        byte[] plain = Encoding.ASCII.GetBytes("synthetic packed LAC/Pak payload");
        byte[] lzss = LiteralLzss(plain);
        byte[] payload = new byte[8 + lzss.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4), (uint)plain.Length);
        lzss.CopyTo(payload, 8);

        const int indexOffset = 8;
        const int stride = 0x28;
        const int dataOffset = indexOffset + stride;
        byte[] archive = new byte[dataOffset + payload.Length];
        "LAC\0"u8.CopyTo(archive);
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(4), 1);
        int record = indexOffset;
        archive.AsSpan(record, 0x1F).Clear();
        byte[] rawName = Encoding.ASCII.GetBytes("packed.bin");
        for (int i = 0; i < rawName.Length; i++)
            archive[record + i] = (byte)~rawName[i];
        archive[record + 0x1F] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(record + 0x20), (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(record + 0x24), dataOffset);
        payload.CopyTo(archive, dataOffset);

        var extracted = await ExtractSingleAsync(new LeafLacPakArchiveFormat(), "test.pak", archive);
        Assert.Equal("packed.bin", extracted.Name);
        Assert.Equal(plain, extracted.Data);
    }

    private static async Task<(string Name, byte[] Data)> ExtractSingleAsync(
        IArchiveFormat format,
        string fileName,
        byte[] archive,
        OperationContext context)
    {
        using var source = new MemoryBinarySource(archive);
        var open = await format.OpenAsync(fileName, source, context);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(context))
            entries.Add(entry);
        var item = Assert.Single(entries);
        var result = await session.OpenEntrySourceAsync(item.Id, context);
        Assert.True(result.IsSuccess, result.Error?.Message);
        await using var data = result.Value;
        return (item.NormalizedPath, data.ReadBytesAt(0, checked((int)data.Length)));
    }

    private static byte[] BuildSeleneKcap(string entryName, byte[] plain, string passphrase, bool encrypted, int extraPadding = 0)
    {
        byte[] body = (byte[])plain.Clone();
        if (encrypted)
        {
            byte[] keyTable = BuildSeleneKeyTable(passphrase);
            for (int i = 0; i < body.Length; i++)
                body[i] ^= keyTable[i & 0xFFFF];
        }

        const int indexOffset = 8;
        const int stride = 0x54;
        int dataOffset = indexOffset + stride + extraPadding;
        byte[] archive = new byte[dataOffset + body.Length];
        "KCAP"u8.CopyTo(archive);
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(4), 1);
        Encoding.ASCII.GetBytes(entryName).CopyTo(archive, indexOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(indexOffset + 0x48), (uint)dataOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(indexOffset + 0x4C), (uint)body.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(indexOffset + 0x50), encrypted ? 1u : 0u);
        body.CopyTo(archive, dataOffset);
        return archive;
    }

    private static byte[] BuildSeleneKeyTable(string passphrase)
    {
        if (passphrase.Length < 8) passphrase = "Selene.Default.Password";
        byte[] passBytes = Encoding.GetEncoding(932).GetBytes(passphrase);
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in passBytes)
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        int seed = unchecked((int)~crc);

        int[] state = new int[624];
        state[0] = seed;
        for (int i = 1; i < 624; i++)
            state[i] = unchecked(i + 0x6C078965 * (state[i - 1] ^ (state[i - 1] >> 30)));
        int pos = 624;
        int Next()
        {
            if (pos >= 624)
            {
                const int matrixA = unchecked((int)0x9908B0DF);
                int i;
                for (i = 0; i < 624 - 397; i++)
                {
                    int x = state[i] ^ state[i + 1];
                    state[i] = state[i + 397] ^ (((state[i] ^ x) & 1) != 0 ? matrixA : 0) ^ ((state[i] ^ (x & 0x7FFFFFFF)) >> 1);
                }
                for (; i < 623; i++)
                {
                    int x = state[i] ^ state[i + 1];
                    state[i] = state[i + 397 - 624] ^ (((state[i] ^ x) & 1) != 0 ? matrixA : 0) ^ ((state[i] ^ (x & 0x7FFFFFFF)) >> 1);
                }
                int z = state[623] ^ ((state[0] ^ state[623]) & 0x7FFFFFFF);
                state[623] = state[396] ^ (z >> 1) ^ ((z & 1) != 0 ? matrixA : 0);
                pos = 0;
            }
            int y = state[pos++];
            y ^= y >> 11;
            y ^= (y << 7) & unchecked((int)0x9D2C5680);
            y ^= (y << 15) & unchecked((int)0xEFC60000);
            y ^= y >> 18;
            return y;
        }

        byte[] table = new byte[0x10000];
        for (int i = 0; i < table.Length; i++)
            table[i] = (byte)(passphrase[i % passphrase.Length] ^ (Next() >> 16));
        return table;
    }

    private sealed class DictKeyProvider(Dictionary<string, string> keys) : IKeyMaterialProvider
    {
        public bool TryGetValue(string formatId, string keyName, out string? value)
        {
            if (keys.TryGetValue(keyName, out string? v)) { value = v; return true; }
            value = null;
            return false;
        }
    }

    [Fact]
    public async Task SeleneKcapAutoProbesKnownScheme()
    {
        byte[] plain = Encoding.ASCII.GetBytes("Selene known scheme script payload line 1\r\n");
        byte[] archive = BuildSeleneKcap("script.txt", plain, "hahadata256pasyamada2zikan", encrypted: true);
        var extracted = await ExtractSingleAsync(new LeafKcapArchiveFormat(), "data.pack", archive, OperationContext.Default);
        Assert.Equal("script.txt", extracted.Name);
        Assert.Equal(plain, extracted.Data);
    }

    [Fact]
    public async Task SeleneKcapAutoProbesDefaultPassword()
    {
        byte[] plain = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R'];
        byte[] archive = BuildSeleneKcap("cg.png", plain, "Selene.Default.Password", encrypted: true);
        var extracted = await ExtractSingleAsync(new LeafKcapArchiveFormat(), "cg.pack", archive, OperationContext.Default);
        Assert.Equal("cg.png", extracted.Name);
        Assert.Equal(plain, extracted.Data);
    }

    [Fact]
    public async Task SeleneKcapSupportsExplicitPassphraseAndPaddedOffset()
    {
        byte[] plain = Encoding.ASCII.GetBytes("Custom Selene passphrase payload");
        byte[] archive = BuildSeleneKcap("custom.txt", plain, "MyCustomSelenePassphrase!", encrypted: true, extraPadding: 32);
        var ctx = new OperationContext { Keys = new DictKeyProvider(new() { ["kcap_passphrase"] = "MyCustomSelenePassphrase!" }) };
        var extracted = await ExtractSingleAsync(new LeafKcapArchiveFormat(), "custom.pack", archive, ctx);
        Assert.Equal("custom.txt", extracted.Name);
        Assert.Equal(plain, extracted.Data);
    }

    [Fact]
    public async Task SeleneKcapUnknownPassphraseReturnsKeyRequired()
    {
        byte[] plain = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4, 5, 6, 7, 8];
        byte[] archive = BuildSeleneKcap("secret.png", plain, "UnlistedSecretPassphrase99!", encrypted: true);
        using var source = new MemoryBinarySource(archive);
        var result = await new LeafKcapArchiveFormat().OpenAsync("secret.pack", source, OperationContext.Default);
        Assert.False(result.IsSuccess);
        Assert.Equal(DiagnosticCode.KeyRequired, result.Error?.Code);
    }
}
