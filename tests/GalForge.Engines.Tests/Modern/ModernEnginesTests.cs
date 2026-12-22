using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using GalForge.Core.Archives;
using GalForge.Core.Operations;
using GalForge.Engines.Modern;
using GalForge.Infrastructure.IO;

namespace GalForge.Engines.Tests.Modern;

public sealed class ModernEnginesTests
{
    [Fact]
    public async Task AsarArchiveListsAndSlicesFiles()
    {
        byte[] payloadA = "hello tyrano"u8.ToArray();
        byte[] payloadB = [1, 2, 3, 4, 5, 6];
        string json = JsonSerializer.Serialize(new
        {
            files = new Dictionary<string, object>
            {
                ["index.html"] = new { size = payloadA.Length, offset = "0" },
                ["img"] = new
                {
                    files = new Dictionary<string, object>
                    {
                        ["sprite.bin"] = new { size = payloadB.Length, offset = payloadA.Length.ToString() }
                    }
                }
            }
        });
        byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
        int paddedJson = (jsonBytes.Length + 3) & ~3;
        byte[] header = new byte[16 + paddedJson];
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), (uint)(8 + paddedJson));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), (uint)(4 + paddedJson));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12, 4), (uint)jsonBytes.Length);
        Buffer.BlockCopy(jsonBytes, 0, header, 16, jsonBytes.Length);

        byte[] archive = [.. header, .. payloadA, .. payloadB];
        using var src = new MemoryBinarySource(archive);
        var fmt = new AsarArchiveFormat();
        var probe = fmt.Probe("app.asar", src, ResourceLimits.Default);
        Assert.True(probe.IsMatch);

        var open = await fmt.OpenAsync("app.asar", src, OperationContext.Default);
        Assert.True(open.IsSuccess);
        await using var session = open.Value;

        var entries = new List<ArchiveEntry>();
        await foreach (var e in session.EnumerateEntriesAsync(OperationContext.Default)) entries.Add(e);
        Assert.Equal(2, entries.Count);

        var s1 = await session.OpenEntrySourceAsync(entries[0].Id, OperationContext.Default);
        Assert.True(s1.IsSuccess);
        byte[] readA = new byte[payloadA.Length];
        s1.Value.ReadAt(0, readA);
        Assert.Equal(payloadA, readA);

        var s2 = await session.OpenEntrySourceAsync(entries[1].Id, OperationContext.Default);
        Assert.True(s2.IsSuccess);
        byte[] readB = new byte[payloadB.Length];
        s2.Value.ReadAt(0, readB);
        Assert.Equal(payloadB, readB);
    }

    [Fact]
    public async Task RpgMakerDecryptsImageAndAudioWithKey()
    {
        byte[] key = Convert.FromHexString("00112233445566778899AABBCCDDEEFF");
        byte[] pngPlain = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0xAA, 0xBB];
        byte[] header = "RPGMV\0\0\0\0\x03\x01\0\0\0\0\0"u8.ToArray();
        byte[] enc = [.. header, .. pngPlain];
        for (int i = 0; i < 16; i++) enc[16 + i] ^= key[i];

        var keys = new DictionaryKeyMaterialProvider();
        keys.SetForEngine("media.rpgmaker", "encryptionKey", "00112233445566778899AABBCCDDEEFF");
        var ctx = new OperationContext { Keys = keys };

        using var src = new MemoryBinarySource(enc);
        var fmt = new RpgMakerImageContainerFormat();
        Assert.True(fmt.Probe("hero.rpgmvp", src, ResourceLimits.Default).IsMatch);

        var open = await fmt.OpenAsync("hero.rpgmvp", src, ctx);
        Assert.True(open.IsSuccess);
        await using var session = open.Value;
        var entry = await FirstEntryAsync(session);
        var entrySrc = await session.OpenEntrySourceAsync(entry.Id, ctx);
        byte[] decoded = new byte[pngPlain.Length];
        entrySrc.Value.ReadAt(0, decoded);
        Assert.Equal(pngPlain, decoded);

        // Missing key yields KeyRequired.
        var noKey = await fmt.OpenAsync("hero.rpgmvp", src, OperationContext.Default);
        Assert.False(noKey.IsSuccess);
        Assert.Equal(DiagnosticCode.KeyRequired, noKey.Error!.Code);

        // Audio test (.rpgmvo -> OggS)
        byte[] oggPlain = [(byte)'O', (byte)'g', (byte)'g', (byte)'S', 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 1, 2, 3, 4];
        byte[] oggEnc = [.. header, .. oggPlain];
        for (int i = 0; i < 16; i++) oggEnc[16 + i] ^= key[i];
        using var oggSrc = new MemoryBinarySource(oggEnc);
        var audioDec = new RpgMakerAudioDecoder();
        var dec = await audioDec.DecodeAsync("bgm.rpgmvo", oggSrc, ctx);
        Assert.True(dec.IsSuccess);
        Assert.Equal("ogg", dec.Value.ContainerFormat);
        Assert.Equal(oggPlain, dec.Value.Data);
    }

    [Fact]
    public async Task RenPyRpa3ReadsValidIndexAndRejectsMaliciousPickle()
    {
        // Build a synthetic RPA-3.0 archive with protocol 2 pickle:
        // { "images/ch01.txt": [ (offset ^ key, len ^ key, b"AB") ] }
        const uint key = 0x42424242;
        byte[] entryBody = "CDE"u8.ToArray();
        byte[] headerPlaceholder = Encoding.ASCII.GetBytes($"RPA-3.0 {0:x16} {key:x8}\n");
        long dataOffset = headerPlaceholder.Length;

        byte[] pickle = BuildTinyRpaPickle("images/ch01.txt", dataOffset ^ key, (long)entryBody.Length ^ key, "AB"u8.ToArray());
        byte[] compressedIndex = ZlibCompress(pickle);
        long indexOffset = dataOffset + entryBody.Length;

        byte[] header = Encoding.ASCII.GetBytes($"RPA-3.0 {indexOffset:x16} {key:x8}\n");
        byte[] archive = [.. header, .. entryBody, .. compressedIndex];

        using var src = new MemoryBinarySource(archive);
        var fmt = new RenPyRpaArchiveFormat();
        Assert.True(fmt.Probe("game.rpa", src, ResourceLimits.Default).IsMatch);

        var open = await fmt.OpenAsync("game.rpa", src, OperationContext.Default);
        Assert.True(open.IsSuccess);
        await using var session = open.Value;
        var entry = await FirstEntryAsync(session);
        Assert.Equal("images/ch01.txt", entry.NormalizedPath);

        var entrySrc = await session.OpenEntrySourceAsync(entry.Id, OperationContext.Default);
        byte[] got = new byte[5];
        entrySrc.Value.ReadAt(0, got);
        Assert.Equal("ABCDE"u8.ToArray(), got);

        // Malicious pickle containing GLOBAL ('c') + REDUCE ('R') MUST be rejected!
        byte[] malicious = [(byte)'c', (byte)'o', (byte)'s', (byte)'\n', (byte)'s', (byte)'y', (byte)'s', (byte)'t', (byte)'e', (byte)'m', (byte)'\n', (byte)'(', (byte)'U', 2, (byte)'i', (byte)'d', (byte)'t', (byte)'R', (byte)'.'];
        Assert.Throws<InvalidDataException>(() => SafePickleReader.Load(malicious));
    }

    [Fact]
    public async Task GodotPckV2ExtractsAndFlagsEncryptedEntries()
    {
        byte[] fileData = "godot-asset"u8.ToArray();
        byte[] pathBytes = Encoding.UTF8.GetBytes("textures/hero.png\0\0\0"); // padded to 20 bytes
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(0x43504447u); // GDPC
        bw.Write(2u); // format v2
        bw.Write(4u); bw.Write(3u); bw.Write(0u); // Godot 4.3.0
        bw.Write(2u); // PACK_REL_FILEBASE
        long fileBasePos = ms.Position;
        bw.Write(0UL); // placeholder fileBase
        bw.Write(new byte[64]); // reserved
        bw.Write(1u); // fileCount
        bw.Write((uint)pathBytes.Length);
        bw.Write(pathBytes);
        bw.Write(0UL); // rel offset 0
        bw.Write((ulong)fileData.Length);
        bw.Write(new byte[16]); // MD5
        bw.Write(0u); // flags = unencrypted
        long fileBase = ms.Position;
        bw.Write(fileData);
        ms.Position = fileBasePos;
        bw.Write((ulong)fileBase);

        using var src = new MemoryBinarySource(ms.ToArray());
        var fmt = new GodotPckArchiveFormat();
        Assert.True(fmt.Probe("data.pck", src, ResourceLimits.Default).IsMatch);

        var open = await fmt.OpenAsync("data.pck", src, OperationContext.Default);
        Assert.True(open.IsSuccess);
        await using var session = open.Value;
        var entry = await FirstEntryAsync(session);
        Assert.Equal("textures/hero.png", entry.NormalizedPath);

        var es = await session.OpenEntrySourceAsync(entry.Id, OperationContext.Default);
        byte[] got = new byte[fileData.Length];
        es.Value.ReadAt(0, got);
        Assert.Equal(fileData, got);
    }

    [Fact]
    public void UnityBundleProbeDetectsValidShiftedAndTruncated()
    {
        var fmt = new UnityBundleArchiveFormat();

        byte[] valid = [.. "UnityFS\0"u8.ToArray(), 0, 0, 0, 7, 0, 0, 0, 0, 0, 0, 0, 0];
        using (var src = new MemoryBinarySource(valid))
        {
            var probe = fmt.Probe("char.bundle", src, ResourceLimits.Default);
            Assert.True(probe.IsMatch);
            Assert.False(probe.IsProtected);
        }

        byte[] shifted = [.. new byte[12], .. "UnityFS\0"u8.ToArray(), 0, 0, 0, 7, 0, 0, 0, 0];
        using (var src = new MemoryBinarySource(shifted))
        {
            var probe = fmt.Probe("obf.bundle", src, ResourceLimits.Default);
            Assert.True(probe.IsMatch);
            Assert.True(probe.IsProtected);
        }

        using (var tiny = new MemoryBinarySource(new byte[] { 1, 2, 3 }))
        {
            Assert.False(fmt.Probe("tiny.bundle", tiny, ResourceLimits.Default).IsMatch);
        }
    }

    [Fact]
    public async Task GodotPckFlagsEncryptedDirectoryAsProtected()
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(0x43504447u); // GDPC
        bw.Write(2u);
        bw.Write(4u); bw.Write(3u); bw.Write(0u);
        bw.Write(1u); // PACK_DIR_ENCRYPTED
        bw.Write(0UL);
        bw.Write(new byte[64]);
        bw.Write(0u);

        using var src = new MemoryBinarySource(ms.ToArray());
        var fmt = new GodotPckArchiveFormat();
        var probe = fmt.Probe("enc.pck", src, ResourceLimits.Default);
        Assert.True(probe.IsMatch);
        Assert.True(probe.IsProtected);

        var open = await fmt.OpenAsync("enc.pck", src, OperationContext.Default);
        Assert.False(open.IsSuccess);
        Assert.Equal(DiagnosticCode.ProtectedResource, open.Error!.Code);
    }

    [Fact]
    public void SafePickleReaderRejectsDangerousOpcodes()
    {
        // STACK_GLOBAL (0x93)
        Assert.Throws<InvalidDataException>(() => SafePickleReader.Load([0x8C, 2, (byte)'o', (byte)'s', 0x8C, 6, (byte)'s', (byte)'y', (byte)'s', (byte)'t', (byte)'e', (byte)'m', 0x93, (byte)'.']));
        // NEWOBJ (0x81)
        Assert.Throws<InvalidDataException>(() => SafePickleReader.Load([0x81, (byte)'.']));
        // BUILD ('b')
        Assert.Throws<InvalidDataException>(() => SafePickleReader.Load([(byte)'}', (byte)'}', (byte)'b', (byte)'.']));
        // REDUCE ('R')
        Assert.Throws<InvalidDataException>(() => SafePickleReader.Load([0x29, 0x29, (byte)'R', (byte)'.']));
    }

    private static async Task<ArchiveEntry> FirstEntryAsync(IArchiveSession session)
    {
        await foreach (var e in session.EnumerateEntriesAsync(OperationContext.Default)) return e;
        throw new InvalidOperationException("Archive had no entries.");
    }

    private static byte[] BuildTinyRpaPickle(string key, long off, long len, byte[] prefix)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(0x80); ms.WriteByte(2); // PROTO 2
        ms.WriteByte((byte)'}'); // EMPTY_DICT
        byte[] keyBytes = Encoding.UTF8.GetBytes(key);
        ms.WriteByte(0x8C); ms.WriteByte((byte)keyBytes.Length); ms.Write(keyBytes); // SHORT_BINUNICODE
        ms.WriteByte((byte)']'); // EMPTY_LIST
        // J (BININT) for off, len
        Span<byte> buf4 = stackalloc byte[4];
        ms.WriteByte((byte)'J'); BinaryPrimitives.WriteInt32LittleEndian(buf4, (int)off); ms.Write(buf4);
        ms.WriteByte((byte)'J'); BinaryPrimitives.WriteInt32LittleEndian(buf4, (int)len); ms.Write(buf4);
        ms.WriteByte((byte)'C'); ms.WriteByte((byte)prefix.Length); ms.Write(prefix); // SHORT_BINBYTES
        ms.WriteByte(0x87); // TUPLE3
        ms.WriteByte((byte)'a'); // APPEND
        ms.WriteByte((byte)'s'); // SETITEM
        ms.WriteByte((byte)'.'); // STOP
        return ms.ToArray();
    }

    private static byte[] ZlibCompress(byte[] input)
    {
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(input);
        }
        return ms.ToArray();
    }
}
