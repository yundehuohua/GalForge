using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using AssetsTools.NET;
using AssetsTools.NET.Texture;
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
            ? "DATA"u8.ToArray()
            : Enumerable.Range(0, 2048).Select(i => (byte)((i * 37 + 13) & 0xFF)).ToArray();
        byte[] packed = BuildRealLz4UnityFsBundle([("payload.bin", expected, 0u)]);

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
            await using var session = opened.Value;

            ArchiveEntry? first = null;
            await foreach (var e in session.EnumerateEntriesAsync(ctx)) { first = e; break; }
            Assert.NotNull(first);
            Assert.Equal("payload.bin", first!.NormalizedPath);

            var entryRes = await session.OpenEntrySourceAsync(first.Id, new OperationContext { Limits = ResourceLimits.Default });
            Assert.True(entryRes.IsSuccess, entryRes.Error?.Message);
            using var entrySrc = entryRes.Value;
            byte[] actual = await entrySrc.ReadAllBytesBoundedAsync(4096);
            Assert.Equal(expected, actual);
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

            using var sp = GalForgeServices.BuildServiceProvider();
            var registry = sp.GetRequiredService<FormatRegistry>();
            await using var vfs = (await VirtualFileSystem.OpenPathAsync(bundlePath, registry, OperationContext.Default)).Value;

            var bundleChildren = (await vfs.ListChildrenAsync(vfs.Root.Id, OperationContext.Default)).Value;
            var cabNode = Assert.Single(bundleChildren, n => n.Name == "CAB-test123");

            // Create an archive session inside the nested bundle (simulate CAB entry resolving sibling CAB-test123.resS).
            var resolver = vfs.CreateCompanionResolver(cabNode.Id);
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
            byte[] packed = BuildRealLz4UnityFsBundle([("a.bin", new byte[256], 0u)]);
            using (var src = new MemoryBinarySource(packed))
            {
                // Tiny MaxIndexBytes triggers pre-validation rejection BEFORE AssetsTools.NET allocates metadata!
                var ctx = new OperationContext
                {
                    TempDirectory = tmpDir,
                    Limits = new ResourceLimits { MaxIndexBytes = 8, MaxMemoryCacheBytes = 8 }
                };
                var res = await new UnityBundleArchiveFormat().OpenAsync("too-big-meta.bundle", src, ctx);
                Assert.False(res.IsSuccess);
                Assert.Equal(DiagnosticCode.ResourceLimitExceeded, res.Error!.Code);
            }

            // Tiny MaxTempDiskBytes forces failure after temp copy check.
            using (var src = new MemoryBinarySource(packed))
            {
                var ctx = new OperationContext
                {
                    TempDirectory = tmpDir,
                    Limits = new ResourceLimits { MaxMemoryCacheBytes = 100, MaxTempDiskBytes = 100 }
                };
                var res = await new UnityBundleArchiveFormat().OpenAsync("too-big-temp.bundle", src, ctx);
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
            var extSvc = sp.GetRequiredService<IExtractionService>();
            var studio = new StudioSessionManager();

            string key1 = StudioSessionManager.MakeVfsKey(Guid.NewGuid().ToString("N"), "n1");
            string key2 = StudioSessionManager.MakeVfsKey(Guid.NewGuid().ToString("N"), "n1");
            Assert.NotEqual(key1, key2);
            studio.ImageCache[key1] = MakeSolidPng(1, 1, 10, 200, 30, 255);
            studio.ImageCache[key2] = MakeSolidPng(1, 1, 200, 10, 90, 255);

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
            string deepAsarPath = Path.Combine(tmpDir, "deep.asar");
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
            psi.ArgumentList.Add(deepAsarPath);
            psi.ArgumentList.Add("--output");
            psi.ArgumentList.Add(Path.Combine(tmpDir, "out"));
            psi.ArgumentList.Add("--json");
            using var proc = Process.Start(psi)!;
            string stdout = await proc.StandardOutput.ReadToEndAsync();
            await proc.WaitForExitAsync();
            Assert.NotEqual(0, proc.ExitCode);
            Assert.Contains("resourceLimitExceeded", stdout, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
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
