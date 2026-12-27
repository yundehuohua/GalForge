using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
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
            Assert.False(fmt.Probe("char.bundle", src, ResourceLimits.Default with { MaxProbeBytes = 15 }).IsMatch);
            Assert.True(fmt.Probe("char.bundle", src, ResourceLimits.Default with { MaxProbeBytes = 16 }).IsMatch);
        }

        byte[] shifted = [.. new byte[12], .. "UnityFS\0"u8.ToArray(), 0, 0, 0, 7, 0, 0, 0, 0];
        using (var src = new MemoryBinarySource(shifted))
        {
            var probe = fmt.Probe("obf.bundle", src, ResourceLimits.Default);
            Assert.True(probe.IsMatch);
            Assert.True(probe.IsProtected);
            Assert.False(fmt.Probe("obf.bundle", src, ResourceLimits.Default with { MaxProbeBytes = 19 }).IsMatch);
            Assert.True(fmt.Probe("obf.bundle", src, ResourceLimits.Default with { MaxProbeBytes = 20 }).IsMatch);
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
        // Oversized text INT token (>64 chars)
        byte[] hugeInt = [(byte)'I', .. Enumerable.Repeat((byte)'9', 80), (byte)'\n', (byte)'.'];
        Assert.Throws<InvalidDataException>(() => SafePickleReader.Load(hugeInt));
        // Oversized LIST exceeding maxContainerItems
        byte[] bigList = [(byte)'(', (byte)'K', 1, (byte)'K', 2, (byte)'K', 3, (byte)'l', (byte)'.'];
        Assert.Throws<InvalidDataException>(() => SafePickleReader.Load(bigList, maxContainerItems: 2));
    }

    [Fact]
    public void SafePickleReaderLoadsLargeFlatDictionary()
    {
        const int entries = 2000;
        using var ms = new MemoryStream();
        ms.Write([0x80, 0x02, (byte)'}', (byte)'(']);
        for (int i = 0; i < entries; i++)
        {
            byte[] key = Encoding.ASCII.GetBytes($"images/file_{i:D4}.png");
            ms.WriteByte((byte)'U');
            ms.WriteByte((byte)key.Length);
            ms.Write(key);
            ms.WriteByte((byte)'J');
            ms.Write(BitConverter.GetBytes(i));
        }
        ms.WriteByte((byte)'u');
        ms.WriteByte((byte)'.');

        var dict = Assert.IsType<Dictionary<object, object?>>(SafePickleReader.Load(ms.ToArray()));
        Assert.Equal(entries, dict.Count);
        Assert.Equal(1999L, Convert.ToInt64(dict["images/file_1999.png"]));
    }

    [Fact]
    public async Task AsarRejectsMissingOffsetAndSymbolicLinks()
    {
        byte[] MakeAsar(string json)
        {
            byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
            int padded = (jsonBytes.Length + 3) & ~3;
            byte[] header = new byte[16 + padded];
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), 4);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), (uint)(8 + padded));
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), (uint)(4 + padded));
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12, 4), (uint)jsonBytes.Length);
            Buffer.BlockCopy(jsonBytes, 0, header, 16, jsonBytes.Length);
            return [.. header, .. "payload"u8.ToArray()];
        }

        var fmt = new AsarArchiveFormat();
        using (var src = new MemoryBinarySource(MakeAsar("""{"files":{"a.txt":{"size":4,"offset":"not-a-number"}}}""")))
        {
            var r = await fmt.OpenAsync("bad.asar", src, OperationContext.Default);
            Assert.False(r.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, r.Error!.Code);
        }

        using (var src = new MemoryBinarySource(MakeAsar("""{"files":{"ln":{"link":"../etc/passwd"}}}""")))
        {
            var r = await fmt.OpenAsync("link.asar", src, OperationContext.Default);
            Assert.False(r.IsSuccess);
            Assert.Equal(DiagnosticCode.UnsupportedVariant, r.Error!.Code);
        }
    }

    [Fact]
    public async Task GodotPckV2ClearRelFlagStillAppliesFileBaseAndV3Works()
    {
        byte[] payload = "data"u8.ToArray();
        byte[] pathBytes = Encoding.UTF8.GetBytes("a.txt\0\0\0");

        // v2 with flags=0 (PACK_REL_FILEBASE cleared) and nonzero fileBase
        using var ms2 = new MemoryStream();
        using (var bw = new BinaryWriter(ms2, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(0x43504447u);
            bw.Write(2u);
            bw.Write(4u); bw.Write(3u); bw.Write(0u);
            bw.Write(0u); // flags = 0
            long fbPos = ms2.Position;
            bw.Write(0UL);
            bw.Write(new byte[64]);
            bw.Write(1u);
            bw.Write((uint)pathBytes.Length);
            bw.Write(pathBytes);
            bw.Write(0UL); // entry offset relative to file_base
            bw.Write((ulong)payload.Length);
            bw.Write(new byte[16]);
            bw.Write(0u);
            long fb = ms2.Position;
            bw.Write(payload);
            ms2.Position = fbPos;
            bw.Write((ulong)fb);
        }

        using (var src = new MemoryBinarySource(ms2.ToArray()))
        {
            var opened = await new GodotPckArchiveFormat().OpenAsync("v2.pck", src, OperationContext.Default);
            Assert.True(opened.IsSuccess, opened.Error?.Message);
            await using var s = opened.Value;
            var e = await FirstEntryAsync(s);
            using var es = (await s.OpenEntrySourceAsync(e.Id, OperationContext.Default)).Value;
            byte[] got = new byte[payload.Length];
            es.ReadAt(0, got);
            Assert.Equal(payload, got);
        }

        // v3 with explicit directoryOffset
        using var ms3 = new MemoryStream();
        using (var bw = new BinaryWriter(ms3, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(0x43504447u);
            bw.Write(3u);
            bw.Write(4u); bw.Write(5u); bw.Write(0u);
            bw.Write(0u);
            bw.Write(128UL); // fileBaseOffset
            bw.Write(132UL); // directoryOffset right after 4-byte payload
            ms3.Write(new byte[128 - ms3.Position]);
            bw.Write(payload);
            bw.Write(1u);
            bw.Write((uint)pathBytes.Length);
            bw.Write(pathBytes);
            bw.Write(0UL);
            bw.Write((ulong)payload.Length);
            bw.Write(new byte[16]);
            bw.Write(0u);
        }

        using (var src3 = new MemoryBinarySource(ms3.ToArray()))
        {
            var opened = await new GodotPckArchiveFormat().OpenAsync("v3.pck", src3, OperationContext.Default);
            Assert.True(opened.IsSuccess, opened.Error?.Message);
            await using var s = opened.Value;
            var e = await FirstEntryAsync(s);
            using var es = (await s.OpenEntrySourceAsync(e.Id, OperationContext.Default)).Value;
            byte[] got = new byte[payload.Length];
            es.ReadAt(0, got);
            Assert.Equal(payload, got);
        }
    }

    [Fact]
    public async Task RenPyRpaMultiSegmentReconstructsInOrder()
    {
        byte[] seg1 = "World"u8.ToArray();
        byte[] seg2 = "!!"u8.ToArray();
        byte[] hdrPad = Encoding.ASCII.GetBytes($"RPA-2.0 {0:x16}\n");
        long off1 = hdrPad.Length;
        long off2 = off1 + seg1.Length;

        // Pickle protocol 2: { "msg.txt": [ (off1, len1, b"Hello "), (off2, len2) ] }
        using var pk = new MemoryStream();
        pk.WriteByte(0x80); pk.WriteByte(2);
        pk.WriteByte((byte)'}');
        byte[] keyB = Encoding.UTF8.GetBytes("msg.txt");
        pk.WriteByte(0x8C); pk.WriteByte((byte)keyB.Length); pk.Write(keyB);
        pk.WriteByte((byte)']');
        Span<byte> b4 = stackalloc byte[4];
        pk.WriteByte((byte)'J'); BinaryPrimitives.WriteInt32LittleEndian(b4, (int)off1); pk.Write(b4);
        pk.WriteByte((byte)'J'); BinaryPrimitives.WriteInt32LittleEndian(b4, seg1.Length); pk.Write(b4);
        byte[] pre = "Hello "u8.ToArray();
        pk.WriteByte((byte)'C'); pk.WriteByte((byte)pre.Length); pk.Write(pre);
        pk.WriteByte(0x87); // TUPLE3
        pk.WriteByte((byte)'a');
        pk.WriteByte((byte)'J'); BinaryPrimitives.WriteInt32LittleEndian(b4, (int)off2); pk.Write(b4);
        pk.WriteByte((byte)'J'); BinaryPrimitives.WriteInt32LittleEndian(b4, seg2.Length); pk.Write(b4);
        pk.WriteByte(0x86); // TUPLE2
        pk.WriteByte((byte)'a');
        pk.WriteByte((byte)'s');
        pk.WriteByte((byte)'.');

        byte[] z = ZlibCompress(pk.ToArray());
        long idxOff = off2 + seg2.Length;
        byte[] hdr = Encoding.ASCII.GetBytes($"RPA-2.0 {idxOff:x16}\n");
        byte[] archive = [.. hdr, .. seg1, .. seg2, .. z];

        using var src = new MemoryBinarySource(archive);
        var opened = await new RenPyRpaArchiveFormat().OpenAsync("multi.rpa", src, OperationContext.Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var s = opened.Value;
        var e = await FirstEntryAsync(s);
        using var es = (await s.OpenEntrySourceAsync(e.Id, OperationContext.Default)).Value;
        byte[] got = new byte[(int)e.UnpackedSize!.Value];
        es.ReadAt(0, got);
        Assert.Equal("Hello World!!"u8.ToArray(), got);
    }

    [Fact]
    public async Task UnityAssetsProbesExtensionlessCabAndValidatesStreamCompanion()
    {
        // Extensionless Unity v22 header (48+ bytes: legacy 0/4/12 are 0, metadataSize at 20, fileSize64 at 24, dataOffset64 at 32)
        byte[] cab = new byte[64];
        BinaryPrimitives.WriteUInt32BigEndian(cab.AsSpan(8, 4), 22); // format v22
        BinaryPrimitives.WriteUInt32BigEndian(cab.AsSpan(20, 4), 16); // metadataSize
        BinaryPrimitives.WriteUInt64BigEndian(cab.AsSpan(24, 8), 64); // fileSize64
        BinaryPrimitives.WriteUInt64BigEndian(cab.AsSpan(32, 8), 48); // dataOffset64
        using (var src = new MemoryBinarySource(cab))
        {
            var probe = new UnityAssetsArchiveFormat().Probe("CAB-abcdef012345", src, ResourceLimits.Default);
            Assert.True(probe.IsMatch);
        }

        // Stream companion path normalization
        Assert.Equal("sharedassets0.assets.resS", UnityAssetsArchiveFormat.NormalizeUnityStreamCompanionPath("archive:/CAB-123/sharedassets0.assets.resS"));
        Assert.Null(UnityAssetsArchiveFormat.NormalizeUnityStreamCompanionPath("../secret.bin"));
        Assert.Null(UnityAssetsArchiveFormat.NormalizeUnityStreamCompanionPath(@"C:\Windows\win.ini"));
        Assert.Null(UnityAssetsArchiveFormat.NormalizeUnityStreamCompanionPath(@"\\server\share\x.resS"));

        // ReadTexturePictureDataAsync reads strictly from ICompanionResolver
        var tex = new AssetsTools.NET.Texture.TextureFile
        {
            m_StreamData = new AssetsTools.NET.Texture.TextureFile.StreamingInfo
            {
                path = "archive:/CAB-123/tex.resS",
                offset = 2,
                size = 4
            }
        };
        var ctx = new OperationContext { CompanionResolver = new MemoryCompanionResolver("tex.resS", [9, 9, 10, 20, 30, 40, 9]) };
        var res = await UnityAssetsArchiveFormat.ReadTexturePictureDataAsync(tex, ctx);
        Assert.True(res.IsSuccess, res.Error?.Message);
        Assert.Equal([10, 20, 30, 40], res.Value);
    }

    [Fact]
    public async Task UnityAssetsLargeFileUsesTempStreamAndCleansUp()
    {
        using var hdrMs = new MemoryStream();
        var hdr = new AssetsFileHeader
        {
            Version = 22,
            MetadataSize = 16,
            FileSize = 64,
            DataOffset = 48,
            Endianness = false
        };
        hdr.Write(new AssetsFileWriter(hdrMs));
        hdrMs.Write(new byte[64 - hdrMs.Length]);
        byte[] cab = hdrMs.ToArray();

        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-uass-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            using var src = new MemoryBinarySource(cab);
            var fmt = new UnityAssetsArchiveFormat();
            Assert.True(fmt.Probe("resources.assets", src, ResourceLimits.Default).IsMatch);

            var ctx = new OperationContext
            {
                TempDirectory = tmpDir,
                Limits = new ResourceLimits
                {
                    MaxIndexBytes = 32,
                    MaxMemoryCacheBytes = 32,
                    MaxTempDiskBytes = 1024 * 1024
                }
            };
            var opened = await fmt.OpenAsync("resources.assets", src, ctx);
            // The 64-byte synthetic file is not a full serialized payload, so loading fails after
            // spooling; the important part is that it was not rejected by the in-memory length cap
            // and that the temporary copy is cleaned up.
            Assert.False(opened.IsSuccess);
            Assert.DoesNotContain("exceeds limit", opened.Error!.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(Directory.GetFiles(tmpDir, "galforge-unity-*.assets"));
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public async Task UnityLegacyAssetsListsAndSlicesObjectsWithoutTypeTrees()
    {
        const int dataOffset = 0x60;
        byte[] file = new byte[dataOffset + 7];
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(0, 4), dataOffset); // metadata size
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(4, 4), (uint)file.Length);
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(8, 4), 9);
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(12, 4), dataOffset);
        file[16] = 0; // little-endian metadata
        Encoding.ASCII.GetBytes("3.5.7f6\0").CopyTo(file, 20);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(28, 4), 5);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(32, 4), 0); // type count (no type trees)
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(36, 4), 0); // big ids disabled
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(40, 4), 2);

        int p = 44;
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(p, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(p + 4, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(p + 8, 4), 4);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(p + 12, 4), 49);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(p + 16, 2), 49);
        p += 20;
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(p, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(p + 4, 4), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(p + 8, 4), 3);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(p + 12, 4), 28);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(p + 16, 2), 28);
        "ABCDEFG"u8.CopyTo(file.AsSpan(dataOffset));

        using var src = new MemoryBinarySource(file);
        var fmt = new UnityAssetsArchiveFormat();
        Assert.True(fmt.Probe("level2", src, ResourceLimits.Default).IsMatch);
        var opened = await fmt.OpenAsync("level2", src, OperationContext.Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        Assert.Equal("legacy-v9", session.Metadata["variant"]);

        var entries = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(OperationContext.Default)) entries.Add(entry);
        Assert.Equal(["TextAsset/TextAsset_1.bin", "Texture2D/Texture2D_2.bin"], entries.Select(e => e.NormalizedPath));

        var first = await session.OpenEntrySourceAsync(entries[0].Id, OperationContext.Default);
        Assert.True(first.IsSuccess, first.Error?.Message);
        using (var source = first.Value)
        {
            byte[] payload = new byte[4];
            source.ReadAt(0, payload);
            Assert.Equal("ABCD"u8.ToArray(), payload);
        }

        var second = await session.OpenEntrySourceAsync(entries[1].Id, OperationContext.Default);
        Assert.True(second.IsSuccess, second.Error?.Message);
        using (var source = second.Value)
        {
            byte[] payload = new byte[3];
            source.ReadAt(0, payload);
            Assert.Equal("EFG"u8.ToArray(), payload);
        }
    }

    private sealed class MemoryCompanionResolver(string expectedName, byte[] data) : ICompanionResolver
    {
        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string referencePath, OperationContext context)
            => ValueTask.FromResult(string.Equals(referencePath, expectedName, StringComparison.OrdinalIgnoreCase)
                ? Result<IBinarySource>.Ok(new MemoryBinarySource(data))
                : Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, referencePath));

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string directoryOrEmpty, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<string>>([expectedName]);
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
