using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using AssetsTools.NET;
using AssetsTools.NET.Texture;
using SevenZip;
using SevenZip.Compression.LZMA;
using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.Catalog;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using GalForge.Core.Vfs;
using GalForge.Engines.Modern;
using GalForge.Infrastructure.IO;
using GalForge.Studio;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace GalForge.Integration.Tests;

public sealed class ReleaseGateRegressionTests
{
    [Theory]
    [InlineData(true)]  // in-memory unpack path
    [InlineData(false)] // temp-file unpack path (small MaxMemoryCacheBytes)
    public async Task Gate1_CompressedLz4UnityBundleExtractsExactPayload(bool inMemory)
    {
        byte[] expected = inMemory
            ? Enumerable.Range(0, 512).Select(i => (byte)(i & 0x0F)).ToArray()
            : Enumerable.Range(0, 4096).Select(i => (byte)(i < 2048 ? (i * 37 + 13) & 0xFF : 0x42)).ToArray();
        byte[] packed = BuildRealLz4UnityFsBundle([("payload.bin", expected, 0u)]);

        // Confirm AssetsTools.NET genuinely LZ4-compressed the data block rather than storing it raw,
        // and confirm the temp-file case genuinely exceeds MaxMemoryCacheBytes.
        if (!inMemory)
        {
            Assert.True(packed.Length > 256, $"Expected packed length > 256 to exercise temp-file path, got {packed.Length}.");
        }
        using (var verifyMs = new MemoryStream(packed, writable: false))
        {
            var verifyBun = new AssetBundleFile();
            verifyBun.Read(new AssetsFileReader(verifyMs));
            Assert.NotEqual(0, verifyBun.BlockAndDirInfo.BlockInfos[0].Flags & 0x3F);
            verifyBun.Close();
        }

        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-u1-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            using var src = new MemoryBinarySource(packed);
            var ctx = new OperationContext
            {
                TempDirectory = tmpDir,
                Limits = inMemory
                    ? ResourceLimits.Default
                    : new ResourceLimits { MaxMemoryCacheBytes = 256, MaxTempDiskBytes = 10 * 1024 * 1024 }
            };

            var fmt = new UnityBundleArchiveFormat();
            var opened = await fmt.OpenAsync("lz4.bundle", src, ctx);
            Assert.True(opened.IsSuccess, opened.Error?.Message);
            await using (var session = opened.Value)
            {
                ArchiveEntry? first = null;
                await foreach (var e in session.EnumerateEntriesAsync(ctx)) { first = e; break; }
                Assert.NotNull(first);
                Assert.Equal("payload.bin", first!.NormalizedPath);

                var entryRes = await session.OpenEntrySourceAsync(first.Id, new OperationContext { Limits = ResourceLimits.Default });
                Assert.True(entryRes.IsSuccess, entryRes.Error?.Message);
                using var entrySrc = entryRes.Value;
                byte[] actual = await entrySrc.ReadAllBytesBoundedAsync(8192);
                Assert.Equal(expected, actual);
            }

            Assert.Empty(Directory.GetFiles(tmpDir, "galforge-unity-*.bundle"));
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public async Task Gate2_LibraryGeneratedV22HeaderAndNestedBundleSiblingResS()
    {
        // Build real v22 header via AssetsTools.NET AssetsFileHeader.Write.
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
        byte[] cabBytes = hdrMs.ToArray();

        using (var cabSrc = new MemoryBinarySource(cabBytes))
        {
            var probe = new UnityAssetsArchiveFormat().Probe("CAB-test123", cabSrc, ResourceLimits.Default);
            Assert.True(probe.IsMatch, "Library-generated v22+ header must match probe.");
        }

        // Verify nested VFS companion chaining: bundle -> CAB-test123 -> sibling CAB-test123.resS inside the same bundle!
        byte[] resSData = [0, 0, 10, 20, 30, 40, 0];
        byte[] bundle = BuildRealLz4UnityFsBundle([("CAB-test123", cabBytes, 4u), ("CAB-test123.resS", resSData, 0u)]);

        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-u2-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string bundlePath = Path.Combine(tmpDir, "nested.bundle");
            await File.WriteAllBytesAsync(bundlePath, bundle);

            var registry = new FormatRegistry();
            registry.AddArchiveFormat(new UnityBundleArchiveFormat());
            registry.AddArchiveFormat(new NestedCabStubFormat());
            await using var vfs = (await VirtualFileSystem.OpenPathAsync(bundlePath, registry, OperationContext.Default)).Value;

            var bundleChildren = (await vfs.ListChildrenAsync(vfs.Root.Id, OperationContext.Default)).Value;
            var cabNode = Assert.Single(bundleChildren, n => n.Name == "CAB-test123");

            // Descend INTO the nested CAB session so resolution genuinely walks inner child -> CAB miss -> parent bundle hit -> .resS.
            var cabChildren = await vfs.ListChildrenAsync(cabNode.Id, OperationContext.Default);
            Assert.True(cabChildren.IsSuccess, cabChildren.Error?.Message);
            var texChild = Assert.Single(cabChildren.Value, n => n.Name == "Texture2D_1.png");

            var resolver = vfs.CreateCompanionResolver(texChild.Id);
            var tex = new TextureFile
            {
                m_StreamData = new TextureFile.StreamingInfo { path = "archive:/CAB-test123/CAB-test123.resS", offset = 2, size = 4 }
            };
            var pic = await UnityAssetsArchiveFormat.ReadTexturePictureDataAsync(tex, new OperationContext { CompanionResolver = resolver });
            Assert.True(pic.IsSuccess, pic.Error?.Message);
            Assert.Equal([10, 20, 30, 40], pic.Value);
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public async Task Gate3_UnityBudgetRejectionCleansUpTempFiles()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-u3-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            // (a) Valid tiny LZ4 blocksInfo declaring blockCount = 10,000,000 must be rejected BEFORE AssetsTools.NET allocates arrays.
            byte[] bombBlocksInfo = new byte[24];
            BinaryPrimitives.WriteInt32BigEndian(bombBlocksInfo.AsSpan(16, 4), 10_000_000);
            byte[] lz4BlocksInfo = [0xF0, 0x09, .. bombBlocksInfo];
            byte[] bombBundle = BuildRawUnityFsBundle(flags: 2u, compBlocksInfo: lz4BlocksInfo, uncompSize: (uint)bombBlocksInfo.Length, payload: []);
            using (var bombSrc = new MemoryBinarySource(bombBundle))
            {
                var bombRes = await new UnityBundleArchiveFormat().OpenAsync("bomb-blocks.bundle", bombSrc, new OperationContext { TempDirectory = tmpDir });
                Assert.False(bombRes.IsSuccess);
                Assert.Equal(DiagnosticCode.ResourceLimitExceeded, bombRes.Error!.Code);
            }

            // (b1) Unterminated directory name in compType=0 blocksInfo must be rejected at preflight (no EOF scan in library).
            byte[] badNoneBlocksInfo = new byte[45];
            BinaryPrimitives.WriteInt32BigEndian(badNoneBlocksInfo.AsSpan(16, 4), 0); // blockCount = 0
            BinaryPrimitives.WriteInt32BigEndian(badNoneBlocksInfo.AsSpan(20, 4), 1); // dirCount = 1
            badNoneBlocksInfo[44] = (byte)'A';
            byte[] nonZeroTail = Enumerable.Repeat((byte)'A', 400).ToArray();
            byte[] corruptNoneBundle = BuildRawUnityFsBundle(flags: 0u, compBlocksInfo: badNoneBlocksInfo, uncompSize: (uint)badNoneBlocksInfo.Length, payload: nonZeroTail);
            using (var corruptSrc = new MemoryBinarySource(corruptNoneBundle))
            {
                var ctx = new OperationContext
                {
                    TempDirectory = tmpDir,
                    Limits = new ResourceLimits { MaxMemoryCacheBytes = 128, MaxIndexBytes = 128, MaxTempDiskBytes = 10 * 1024 * 1024 }
                };
                var res = await new UnityBundleArchiveFormat().OpenAsync("corrupt-none.bundle", corruptSrc, ctx);
                if (res.IsSuccess) await res.Value.DisposeAsync();
                Assert.False(res.IsSuccess);
                Assert.Equal(DiagnosticCode.MalformedData, res.Error!.Code);
            }

            // (b2) Non-ASCII UTF-8 bytes in UnityFS EngineVersion must be rejected at preflight before offset calculation.
            byte[] nonAsciiVer = [.. "2022."u8, 0xC3, 0xA9, 0x00];
            byte[] nonAsciiBundle = BuildRawUnityFsBundle(flags: 0u, compBlocksInfo: new byte[24], uncompSize: 24, payload: [], engineVersionBytes: nonAsciiVer);
            using (var nonAsciiSrc = new MemoryBinarySource(nonAsciiBundle))
            {
                var res = await new UnityBundleArchiveFormat().OpenAsync("non-ascii-ver.bundle", nonAsciiSrc, new OperationContext { TempDirectory = tmpDir });
                if (res.IsSuccess) await res.Value.DisposeAsync();
                Assert.False(res.IsSuccess);
                Assert.Equal(DiagnosticCode.MalformedData, res.Error!.Code);
            }

            // (b3) UnityRaw bundle larger than MaxMemoryCacheBytes creates tempFile + FileStream, fails inside LoadBundleFile, and leaves 0 temp files.
            byte[] rawBundle = new byte[512];
            "UnityRaw\0"u8.CopyTo(rawBundle);
            using (var rawSrc = new MemoryBinarySource(rawBundle))
            {
                var ctx = new OperationContext
                {
                    TempDirectory = tmpDir,
                    Limits = new ResourceLimits { MaxMemoryCacheBytes = 128, MaxTempDiskBytes = 10 * 1024 * 1024 }
                };
                var res = await new UnityBundleArchiveFormat().OpenAsync("raw.bundle", rawSrc, ctx);
                if (res.IsSuccess) await res.Value.DisposeAsync();
                Assert.False(res.IsSuccess);
            }
            Assert.Empty(Directory.GetFiles(tmpDir, "galforge-unity-*.bundle"));

            // (c) Overhead-only temp budget boundary: force tempFile (packed.Length > 256) so remainingTemp == totalDecompressed
            // leaves zero room for header/blocksInfo/alignment overhead.
            byte[] payload = Enumerable.Range(0, 1024).Select(i => (byte)(i < 512 ? (i * 37 + 13) & 0xFF : 0x42)).ToArray();
            byte[] packed = BuildRealLz4UnityFsBundle([("a.bin", payload, 0u)]);
            Assert.True(packed.Length > 256, $"Expected packed.Length > 256, got {packed.Length}.");
            using (var overheadSrc = new MemoryBinarySource(packed))
            {
                var ctx = new OperationContext
                {
                    TempDirectory = tmpDir,
                    Limits = new ResourceLimits
                    {
                        MaxMemoryCacheBytes = 256,
                        MaxTempDiskBytes = packed.Length + payload.Length
                    }
                };
                var res = await new UnityBundleArchiveFormat().OpenAsync("overhead.bundle", overheadSrc, ctx);
                if (res.IsSuccess) await res.Value.DisposeAsync();
                Assert.False(res.IsSuccess, "Overhead-only budget boundary should reject unpacked bundle.");
                Assert.Equal(DiagnosticCode.ResourceLimitExceeded, res.Error!.Code);
            }

            // (d) LZMA dictionary-size bomb (512 MiB dict in valid 5-byte props header) must be rejected at preflight before allocation.
            byte[] dictBombLzma = new byte[16];
            dictBombLzma[0] = 0x5D; // lc=3, lp=0, pb=2
            BinaryPrimitives.WriteUInt32LittleEndian(dictBombLzma.AsSpan(1, 4), 512u * 1024u * 1024u);
            byte[] dictBombBundle = BuildRawUnityFsBundle(flags: 1u, compBlocksInfo: dictBombLzma, uncompSize: 24, payload: []);
            using (var dictBombSrc = new MemoryBinarySource(dictBombBundle))
            {
                var res = await new UnityBundleArchiveFormat().OpenAsync("lzma-dict-bomb.bundle", dictBombSrc, new OperationContext { TempDirectory = tmpDir });
                Assert.False(res.IsSuccess);
                Assert.Equal(DiagnosticCode.ResourceLimitExceeded, res.Error!.Code);
            }

            // (e) Valid LZMA-compressed blocksInfo declaring blockCount = 10,000,000 must be rejected at preflight before library parsing.
            byte[] lzmaBlocksInfo = LzmaCompressWithSmallDict(bombBlocksInfo, dictSize: 4096);
            byte[] lzmaCountBombBundle = BuildRawUnityFsBundle(flags: 1u, compBlocksInfo: lzmaBlocksInfo, uncompSize: (uint)bombBlocksInfo.Length, payload: []);
            using (var lzmaBombSrc = new MemoryBinarySource(lzmaCountBombBundle))
            {
                var res = await new UnityBundleArchiveFormat().OpenAsync("lzma-count-bomb.bundle", lzmaBombSrc, new OperationContext { TempDirectory = tmpDir });
                Assert.False(res.IsSuccess);
                Assert.Equal(DiagnosticCode.ResourceLimitExceeded, res.Error!.Code);
            }

            Assert.Empty(Directory.GetFiles(tmpDir, "galforge-unity-*.bundle"));
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public async Task Gate4_StudioSaveReopenImportResavePreservesOriginalPixels()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-s4-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            using var sp = GalForgeServices.BuildServiceProvider();
            var extSvc = sp.GetRequiredService<IExtractionService>();
            var studio = new StudioSessionManager();

            byte[] redPng = MakeSolidPng(2, 2, 255, 0, 0, 255);
            byte[] bluePng = MakeSolidPng(2, 2, 0, 0, 255, 255);

            // 1. Save project with Layer A (red).
            string keyA = StudioSessionManager.MakeLocalKey("red.png");
            studio.ImageCache[keyA] = redPng;
            var comp1 = new SpriteCompositionDefinition("c1", "Hero", 2, 2, [], [new SpriteLayerDefinition("a", "red", keyA, ZIndex: 0)]);
            string projPath = Path.Combine(tmpDir, "hero.galproj.json");
            var saved1 = await studio.SaveProjectPortableAsync(projPath, comp1, extSvc, OperationContext.Default);
            Assert.True(saved1.IsSuccess, saved1.Error?.Message);

            // 2. Clear cache & reopen project.
            studio.Clear();
            var loaded1 = await SpriteProjectSerializer.LoadFromFileAsync(projPath);
            Assert.True(loaded1.IsSuccess, loaded1.Error?.Message);
            studio.AuthorizedBaseDir = tmpDir;

            // 3. Import Layer B (blue) and resave to same project.
            string keyB = StudioSessionManager.MakeLocalKey("blue.png");
            studio.ImageCache[keyB] = bluePng;
            var comp2 = loaded1.Value with
            {
                Layers = [.. loaded1.Value.Layers, new SpriteLayerDefinition("b", "blue", keyB, ZIndex: 1)]
            };
            var saved2 = await studio.SaveProjectPortableAsync(projPath, comp2, extSvc, OperationContext.Default);
            Assert.True(saved2.IsSuccess, saved2.Error?.Message);

            // 4. Clear cache, reload, and verify BOTH layer A (red) AND layer B (blue) pixels!
            studio.Clear();
            var loaded2 = await SpriteProjectSerializer.LoadFromFileAsync(projPath);
            Assert.True(loaded2.IsSuccess, loaded2.Error?.Message);
            Assert.Equal(2, loaded2.Value.Layers.Count);

            var imgARes = await StudioSessionManager.ResolveLayerFromSnapshotAsync(loaded2.Value.Layers[0], studio.CreateSnapshot(), tmpDir, ResourceLimits.Default, CancellationToken.None);
            var imgBRes = await StudioSessionManager.ResolveLayerFromSnapshotAsync(loaded2.Value.Layers[1], studio.CreateSnapshot(), tmpDir, ResourceLimits.Default, CancellationToken.None);
            Assert.True(imgARes.IsSuccess); Assert.True(imgBRes.IsSuccess);
            using var imgA = imgARes.Value; using var imgB = imgBRes.Value;
            Assert.Equal([255, 0, 0, 255], imgA.Pixels[..4]);
            Assert.Equal([0, 0, 255, 255], imgB.Pixels[..4]);

            // 5. Failed save due to missing layer must leave existing JSON completely untouched.
            byte[] originalJson = await File.ReadAllBytesAsync(projPath);
            var brokenComp = loaded2.Value with
            {
                Layers = [.. loaded2.Value.Layers, new SpriteLayerDefinition("missing", "ghost", "hero_layers/does_not_exist.png", ZIndex: 2)]
            };
            var failedSave = await studio.SaveProjectPortableAsync(projPath, brokenComp, extSvc, OperationContext.Default);
            Assert.False(failedSave.IsSuccess);
            Assert.Equal(DiagnosticCode.MissingCompanion, failedSave.Error!.Code);
            Assert.Equal(originalJson, await File.ReadAllBytesAsync(projPath));
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public async Task Gate5_StudioCrossVfsKeysDoNotCollideAndSaveAsIsPortable()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-s5-{Guid.NewGuid():N}");
        string dir1 = Path.Combine(tmpDir, "proj1");
        string dir2 = Path.Combine(tmpDir, "proj2");
        Directory.CreateDirectory(dir1); Directory.CreateDirectory(dir2);
        try
        {
            using var sp = GalForgeServices.BuildServiceProvider();
            var registry = sp.GetRequiredService<FormatRegistry>();
            var extSvc = sp.GetRequiredService<IExtractionService>();
            var studio = new StudioSessionManager();

            byte[] greenPng = MakeSolidPng(1, 1, 10, 200, 30, 255);
            byte[] magentaPng = MakeSolidPng(1, 1, 200, 10, 90, 255);
            string asar1Path = Path.Combine(tmpDir, "a.asar");
            string asar2Path = Path.Combine(tmpDir, "b.asar");
            await File.WriteAllBytesAsync(asar1Path, BuildTinyAsar("one.png", greenPng));
            await File.WriteAllBytesAsync(asar2Path, BuildTinyAsar("two.png", magentaPng));

            await using var vfs1 = (await VirtualFileSystem.OpenPathAsync(asar1Path, registry, OperationContext.Default)).Value;
            await using var vfs2 = (await VirtualFileSystem.OpenPathAsync(asar2Path, registry, OperationContext.Default)).Value;
            var node1 = Assert.Single((await vfs1.ListChildrenAsync(vfs1.Root.Id, OperationContext.Default)).Value);
            var node2 = Assert.Single((await vfs2.ListChildrenAsync(vfs2.Root.Id, OperationContext.Default)).Value);
            Assert.Equal(node1.Id.Value, node2.Id.Value);

            string key1 = StudioSessionManager.MakeVfsKey(vfs1.SessionId, node1.Id.Value);
            string key2 = StudioSessionManager.MakeVfsKey(vfs2.SessionId, node2.Id.Value);
            Assert.NotEqual(key1, key2);

            using (var s1 = (await vfs1.OpenSourceAsync(node1.Id, OperationContext.Default)).Value)
                studio.ImageCache[key1] = await s1.ReadAllBytesBoundedAsync(4096);
            using (var s2 = (await vfs2.OpenSourceAsync(node2.Id, OperationContext.Default)).Value)
                studio.ImageCache[key2] = await s2.ReadAllBytesBoundedAsync(4096);

            var comp = new SpriteCompositionDefinition("c", "Cross", 1, 1, [], [
                new SpriteLayerDefinition("l1", "one", key1, ZIndex: 0),
                new SpriteLayerDefinition("l2", "two", key2, ZIndex: 1)
            ]);

            string p1 = Path.Combine(dir1, "cross.galproj.json");
            Assert.True((await studio.SaveProjectPortableAsync(p1, comp, extSvc, OperationContext.Default)).IsSuccess);

            // Save As to a completely different directory.
            string p2 = Path.Combine(dir2, "cross_copy.galproj.json");
            var saved1 = (await SpriteProjectSerializer.LoadFromFileAsync(p1)).Value;
            studio.Clear();
            studio.AuthorizedBaseDir = dir1;
            var saved2 = await studio.SaveProjectPortableAsync(p2, saved1, extSvc, OperationContext.Default);
            Assert.True(saved2.IsSuccess, saved2.Error?.Message);

            // Delete dir1 entirely and verify dir2 reloads independently with exact distinct pixels!
            Directory.Delete(dir1, recursive: true);
            studio.Clear();
            var reloaded = (await SpriteProjectSerializer.LoadFromFileAsync(p2)).Value;
            using var a = (await StudioSessionManager.ResolveLayerFromSnapshotAsync(reloaded.Layers[0], studio.CreateSnapshot(), dir2, ResourceLimits.Default, CancellationToken.None)).Value;
            using var b = (await StudioSessionManager.ResolveLayerFromSnapshotAsync(reloaded.Layers[1], studio.CreateSnapshot(), dir2, ResourceLimits.Default, CancellationToken.None)).Value;
            Assert.Equal([10, 200, 30, 255], a.Pixels);
            Assert.Equal([200, 10, 90, 255], b.Pixels);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public async Task Gate6_RpaSharedMemoizedSegmentLimitAndPreCancelledPickle()
    {
        // Pre-cancelled token on 3-byte pickle must throw OperationCanceledException immediately.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => SafePickleReader.Load([(byte)'K', 1, (byte)'.'], cancellationToken: cts.Token));

        // Shared memoized segment list referenced by 5 entries with MaxEntryCount=1? Test MaxEntryCount=5 with 5 refs x 5 segs = 25 > 20!
        byte[] payload = "AB"u8.ToArray();
        long hdrLen = Encoding.ASCII.GetBytes($"RPA-2.0 {0:x16}\n").Length;
        using var pk = new MemoryStream();
        pk.WriteByte(0x80); pk.WriteByte(2);
        pk.WriteByte((byte)'}');
        Span<byte> b4 = stackalloc byte[4];
        for (int i = 0; i < 5; i++)
        {
            byte[] k = Encoding.UTF8.GetBytes($"f{i}.txt");
            pk.WriteByte(0x8C); pk.WriteByte((byte)k.Length); pk.Write(k);
            if (i == 0)
            {
                pk.WriteByte((byte)']');
                for (int s = 0; s < 5; s++)
                {
                    pk.WriteByte((byte)'J'); BinaryPrimitives.WriteInt32LittleEndian(b4, (int)hdrLen); pk.Write(b4);
                    pk.WriteByte((byte)'J'); BinaryPrimitives.WriteInt32LittleEndian(b4, 2); pk.Write(b4);
                    pk.WriteByte(0x86); // TUPLE2
                    pk.WriteByte((byte)'a');
                }
                pk.WriteByte((byte)'q'); pk.WriteByte(0); // BINPUT 0 (memoize list)
            }
            else
            {
                pk.WriteByte((byte)'h'); pk.WriteByte(0); // BINGET 0 (share same list!)
            }
            pk.WriteByte((byte)'s');
        }
        pk.WriteByte((byte)'.');

        byte[] z = ZlibCompress(pk.ToArray());
        byte[] hdr = Encoding.ASCII.GetBytes($"RPA-2.0 {hdrLen + payload.Length:x16}\n");
        byte[] archive = [.. hdr, .. payload, .. z];

        using var src = new MemoryBinarySource(archive);
        var ctx = new OperationContext { Limits = new ResourceLimits { MaxEntryCount = 5 } };
        var res = await new RenPyRpaArchiveFormat().OpenAsync("amp.rpa", src, ctx);
        Assert.False(res.IsSuccess);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, res.Error!.Code);
    }

    [Fact]
    public async Task Gate7_ConcurrentVfsOpenDisposeAndCliDepthLimitExitCode()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-g7-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            // Hammer concurrent ListChildrenAsync + DisposeAsync on a real Godot PCK archive.
            byte[] pck = BuildTinyGodotPck("a.txt", "hello"u8.ToArray());
            string pckPath = Path.Combine(tmpDir, "race.pck");
            await File.WriteAllBytesAsync(pckPath, pck);

            using var sp = GalForgeServices.BuildServiceProvider();
            var registry = sp.GetRequiredService<FormatRegistry>();
            for (int iter = 0; iter < 20; iter++)
            {
                var vfs = (await VirtualFileSystem.OpenPathAsync(pckPath, registry, OperationContext.Default)).Value;
                var tasks = Enumerable.Range(0, 6)
                    .Select(_ => Task.Run(async () => await vfs.ListChildrenAsync(vfs.Root.Id, OperationContext.Default)))
                    .ToList();
                var disposeTask = Task.Run(async () => await vfs.DisposeAsync());
                await Task.WhenAll([.. tasks, disposeTask]);
            }

            // Build 6-level nested ASAR archives (exceeding default MaxNestingDepth=4) and verify CLI exits non-zero!
            byte[] current = BuildTinyAsar("leaf.txt", "ok"u8.ToArray());
            for (int d = 0; d < 6; d++)
            {
                current = BuildTinyAsar($"nest{d}.asar", current);
            }
            string wrapDir = Path.Combine(tmpDir, "wrap");
            Directory.CreateDirectory(wrapDir);
            string deepAsarPath = Path.Combine(wrapDir, "deep.asar");
            await File.WriteAllBytesAsync(deepAsarPath, current);

            string cliDll = Path.Combine(Path.GetDirectoryName(typeof(ReleaseGateRegressionTests).Assembly.Location)!, "galforge.dll");
            var psi = new ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add(cliDll);
            psi.ArgumentList.Add("extract");
            psi.ArgumentList.Add(wrapDir);
            psi.ArgumentList.Add("--output");
            psi.ArgumentList.Add(Path.Combine(tmpDir, "out"));
            psi.ArgumentList.Add("--json");
            using var proc = Process.Start(psi)!;
            string stdout = await proc.StandardOutput.ReadToEndAsync();
            await proc.WaitForExitAsync();
            Assert.NotEqual(0, proc.ExitCode);
            Assert.Contains("resourceLimitExceeded", stdout, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Stopped descending nested archive beyond depth 4", stdout, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public async Task Gate8_ConcurrentEditDuringSaveAsPreservesOriginalBaseDirAndLayers()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-s8-{Guid.NewGuid():N}");
        string dir1 = Path.Combine(tmpDir, "dir1");
        string dir2 = Path.Combine(tmpDir, "dir2");
        string dir3 = Path.Combine(tmpDir, "dir3");
        Directory.CreateDirectory(dir1);
        Directory.CreateDirectory(dir2);
        Directory.CreateDirectory(dir3);
        try
        {
            using var sp = GalForgeServices.BuildServiceProvider();
            var extSvc = sp.GetRequiredService<IExtractionService>();
            var studio = new StudioSessionManager();

            byte[] redPng = MakeSolidPng(2, 2, 255, 0, 0, 255);
            byte[] bluePng = MakeSolidPng(2, 2, 0, 0, 255, 255);

            string keyRed = StudioSessionManager.MakeLocalKey("red.png");
            studio.ImageCache[keyRed] = redPng;
            var comp1 = new SpriteCompositionDefinition("c1", "Hero", 2, 2, [], [new SpriteLayerDefinition("a", "red", keyRed, ZIndex: 0)]);
            string proj1 = Path.Combine(dir1, "hero.galproj.json");
            Assert.True((await studio.SaveProjectPortableAsync(proj1, comp1, extSvc, OperationContext.Default)).IsSuccess);

            studio.Clear();
            var loaded1 = (await SpriteProjectSerializer.LoadFromFileAsync(proj1)).Value;
            studio.AuthorizedBaseDir = dir1;

            // Simulate a concurrent edit firing while Save As writes layer assets to dir2.
            bool editFired = false;
            var intercepting = new InterceptingExtractionService(extSvc, () =>
            {
                if (!editFired)
                {
                    editFired = true;
                    studio.BumpRevision();
                }
            });

            string proj2 = Path.Combine(dir2, "hero_copy.galproj.json");
            var savedAs = await studio.SaveProjectPortableAsync(proj2, loaded1, intercepting, OperationContext.Default);
            Assert.True(savedAs.IsSuccess, savedAs.Error?.Message);
            Assert.True(editFired);

            // dir2 project must be complete and readable on its own.
            var loaded2 = (await SpriteProjectSerializer.LoadFromFileAsync(proj2)).Value;
            using (var copyImg = (await StudioSessionManager.ResolveLayerFromSnapshotAsync(loaded2.Layers[0], new Dictionary<string, byte[]>(), dir2, ResourceLimits.Default, CancellationToken.None)).Value)
            {
                Assert.Equal([255, 0, 0, 255], copyImg.Pixels[..4]);
            }

            // Because a concurrent edit happened during Save As, AuthorizedBaseDir must remain dir1!
            Assert.Equal(Path.GetFullPath(dir1), Path.GetFullPath(studio.AuthorizedBaseDir!));
            using (var origImg = (await StudioSessionManager.ResolveLayerFromSnapshotAsync(loaded1.Layers[0], studio.CreateSnapshot(), studio.AuthorizedBaseDir, ResourceLimits.Default, CancellationToken.None)).Value)
            {
                Assert.Equal([255, 0, 0, 255], origImg.Pixels[..4]);
            }

            // Subsequent in-place save in dir1 with a new blue layer must succeed and preserve both layers.
            string keyBlue = StudioSessionManager.MakeLocalKey("blue.png");
            studio.ImageCache[keyBlue] = bluePng;
            var compWithBlue = loaded1 with
            {
                Layers = [.. loaded1.Layers, new SpriteLayerDefinition("b", "blue", keyBlue, ZIndex: 1)]
            };
            var savedInPlace = await studio.SaveProjectPortableAsync(proj1, compWithBlue, extSvc, OperationContext.Default);
            Assert.True(savedInPlace.IsSuccess, savedInPlace.Error?.Message);
            var reloaded1 = (await SpriteProjectSerializer.LoadFromFileAsync(proj1)).Value;
            Assert.Equal(2, reloaded1.Layers.Count);
            using (var rImg = (await StudioSessionManager.ResolveLayerFromSnapshotAsync(reloaded1.Layers[0], new Dictionary<string, byte[]>(), dir1, ResourceLimits.Default, CancellationToken.None)).Value)
                Assert.Equal([255, 0, 0, 255], rImg.Pixels[..4]);
            using (var bImg = (await StudioSessionManager.ResolveLayerFromSnapshotAsync(reloaded1.Layers[1], new Dictionary<string, byte[]>(), dir1, ResourceLimits.Default, CancellationToken.None)).Value)
                Assert.Equal([0, 0, 255, 255], bImg.Pixels[..4]);

            // Non-concurrent Save As to dir3 (no revision bump) must commit AuthorizedBaseDir to dir3.
            string proj3 = Path.Combine(dir3, "hero_clean.galproj.json");
            var cleanSaveAs = await studio.SaveProjectPortableAsync(proj3, reloaded1, extSvc, OperationContext.Default);
            Assert.True(cleanSaveAs.IsSuccess, cleanSaveAs.Error?.Message);
            Assert.Equal(Path.GetFullPath(dir3), Path.GetFullPath(studio.AuthorizedBaseDir!));
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    private sealed class InterceptingExtractionService(IExtractionService inner, Action onWriteBytes) : IExtractionService
    {
        public Result<string> ValidateDestinationPath(string outputRoot, string relativePath)
            => inner.ValidateDestinationPath(outputRoot, relativePath);

        public IReadOnlyList<string> DetectCollisions(string outputRoot, IEnumerable<string> relativePaths)
            => inner.DetectCollisions(outputRoot, relativePaths);

        public ValueTask<Result<string>> WriteStreamAtomicAsync(string outputRoot, string relativePath, Stream source, OperationContext context, bool overwrite = true)
            => inner.WriteStreamAtomicAsync(outputRoot, relativePath, source, context, overwrite);

        public ValueTask<Result<string>> WriteBytesAtomicAsync(string outputRoot, string relativePath, ReadOnlyMemory<byte> data, OperationContext context, bool overwrite = true)
        {
            onWriteBytes();
            return inner.WriteBytesAtomicAsync(outputRoot, relativePath, data, context, overwrite);
        }
    }

    private static byte[] LzmaCompressWithSmallDict(byte[] input, int dictSize)
    {
        var encoder = new SevenZip.Compression.LZMA.Encoder();
        encoder.SetCoderProperties([CoderPropID.DictionarySize], [dictSize]);
        using var outMs = new MemoryStream();
        encoder.WriteCoderProperties(outMs);
        using var inMs = new MemoryStream(input, writable: false);
        encoder.Code(inMs, outMs, input.Length, -1, null);
        return outMs.ToArray();
    }

    private static byte[] BuildRawUnityFsBundle(uint flags, byte[] compBlocksInfo, uint uncompSize, byte[] payload, byte[]? engineVersionBytes = null)
    {
        using var ms = new MemoryStream();
        ms.Write("UnityFS\0"u8);
        Span<byte> b4 = stackalloc byte[4];
        Span<byte> b8 = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(b4, 7u);
        ms.Write(b4);
        ms.Write("5.x.x\0"u8);
        ms.Write(engineVersionBytes ?? "2022.3.0f1\0"u8);
        long sizeOffset = ms.Position;
        ms.Write(new byte[8]);
        BinaryPrimitives.WriteUInt32BigEndian(b4, (uint)compBlocksInfo.Length);
        ms.Write(b4);
        BinaryPrimitives.WriteUInt32BigEndian(b4, uncompSize);
        ms.Write(b4);
        BinaryPrimitives.WriteUInt32BigEndian(b4, flags);
        ms.Write(b4);
        while ((ms.Position & 15) != 0) ms.WriteByte(0);
        ms.Write(compBlocksInfo);
        ms.Write(payload);
        long total = ms.Position;
        ms.Position = sizeOffset;
        BinaryPrimitives.WriteUInt64BigEndian(b8, (ulong)total);
        ms.Write(b8);
        return ms.ToArray();
    }

    private sealed class NestedCabStubFormat : IArchiveFormat
    {
        public string FormatId => "test.cab.stub";
        public string DisplayName => "Test CAB Stub";
        public string EngineFamily => "Unity";
        public IReadOnlyList<string> KnownExtensions => [];

        public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
            => virtualName.Equals("CAB-test123", StringComparison.OrdinalIgnoreCase)
                ? new FormatProbeResult(FormatId, 1.0, ["test stub"])
                : FormatProbeResult.NoMatch(FormatId);

        public ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
            => ValueTask.FromResult(Result<IArchiveSession>.Ok(new StubSession(virtualName, source)));

        private sealed class StubSession(string sourceName, IBinarySource owner) : IArchiveSession
        {
            private static readonly ArchiveEntry Child = new(
                new ArchiveEntryId(1), "Texture2D_1.png", "Texture2D/Texture2D_1.png", 4, 4, ArchiveEntryCapabilities.Extract);

            public string FormatId => "test.cab.stub";
            public string EngineFamily => "Unity";
            public string SourceName => sourceName;
            public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>();

            public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
            {
                yield return Child;
                await Task.CompletedTask;
            }

            public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
                => ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(new byte[] { 1, 2, 3, 4 })));

            public ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
                => ValueTask.FromResult(Result<Stream>.Ok(new MemoryStream([1, 2, 3, 4], writable: false)));

            public ValueTask DisposeAsync() => owner.DisposeAsync();
        }
    }

    private static byte[] BuildRealLz4UnityFsBundle(IReadOnlyList<(string Name, byte[] Data, uint Flags)> entries)
    {
        using var payloadMs = new MemoryStream();
        var dirs = new List<AssetBundleDirectoryInfo>(entries.Count);
        foreach (var (name, data, flags) in entries)
        {
            long off = payloadMs.Position;
            payloadMs.Write(data);
            dirs.Add(new AssetBundleDirectoryInfo { Name = name, Offset = off, DecompressedSize = data.Length, Flags = flags });
        }

        byte[] rawPayload = payloadMs.ToArray();
        var uncompressed = new AssetBundleFile
        {
            Header = new AssetBundleHeader
            {
                Signature = "UnityFS",
                Version = 7,
                GenerationVersion = "5.x.x",
                EngineVersion = "2022.3.0f1",
                FileStreamHeader = new AssetBundleFSHeader
                {
                    TotalFileSize = 0,
                    CompressedSize = 0,
                    DecompressedSize = 0,
                    Flags = AssetBundleFSHeaderFlags.None
                }
            },
            BlockAndDirInfo = new AssetBundleBlockAndDirInfo
            {
                Hash = new Hash128(new byte[16]),
                BlockInfos = [new AssetBundleBlockInfo { DecompressedSize = (uint)rawPayload.Length, CompressedSize = (uint)rawPayload.Length, Flags = 0 }],
                DirectoryInfos = dirs
            },
            DataReader = new AssetsFileReader(new MemoryStream(rawPayload, writable: false))
        };

        using var uncompressedMs = new MemoryStream();
        uncompressed.Write(new AssetsFileWriter(uncompressedMs));
        uncompressedMs.Position = 0;

        var reloaded = new AssetBundleFile();
        reloaded.Read(new AssetsFileReader(uncompressedMs));

        using var packedMs = new MemoryStream();
        reloaded.Pack(new AssetsFileWriter(packedMs), AssetBundleCompressionType.LZ4, blockDirAtEnd: false, progress: null);
        return packedMs.ToArray();
    }

    private static byte[] BuildTinyGodotPck(string name, byte[] payload)
    {
        byte[] pathBytes = Encoding.UTF8.GetBytes(name + "\0\0\0");
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(0x43504447u);
        bw.Write(2u);
        bw.Write(4u); bw.Write(3u); bw.Write(0u);
        bw.Write(0u);
        long fbPos = ms.Position;
        bw.Write(0UL);
        bw.Write(new byte[64]);
        bw.Write(1u);
        bw.Write((uint)pathBytes.Length);
        bw.Write(pathBytes);
        bw.Write(0UL);
        bw.Write((ulong)payload.Length);
        bw.Write(new byte[16]);
        bw.Write(0u);
        long fb = ms.Position;
        bw.Write(payload);
        ms.Position = fbPos;
        bw.Write((ulong)fb);
        return ms.ToArray();
    }

    private static byte[] BuildTinyAsar(string name, byte[] payload)
    {
        string json = $"{{\"files\":{{\"{name}\":{{\"size\":{payload.Length},\"offset\":\"0\"}}}}}}";
        byte[] jb = Encoding.UTF8.GetBytes(json);
        int padded = (jb.Length + 3) & ~3;
        byte[] hdr = new byte[16 + padded];
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0, 4), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(4, 4), (uint)(8 + padded));
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(8, 4), (uint)(4 + padded));
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(12, 4), (uint)jb.Length);
        Buffer.BlockCopy(jb, 0, hdr, 16, jb.Length);
        return [.. hdr, .. payload];
    }

    private static byte[] MakeSolidPng(int w, int h, byte r, byte g, byte b, byte a)
    {
        using var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        var col = new SKColor(r, g, b, a);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                bmp.SetPixel(x, y, col);
        using var data = bmp.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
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
