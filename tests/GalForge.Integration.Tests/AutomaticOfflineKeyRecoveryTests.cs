using System.Buffers.Binary;
using System.Text;
using GalForge.Application;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Engines.Classic;
using Microsoft.Extensions.DependencyInjection;

namespace GalForge.Integration.Tests;

public sealed class AutomaticOfflineKeyRecoveryTests
{
    [Fact]
    public async Task VfsRecoversSingleByteXorXp3AndOpensEntryWithoutExplicitKey()
    {
        if (!OperatingSystem.IsWindows()) return;

        byte[] plain =
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
            .. Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("single-byte-xor-xp3-test-", 160)))
        ];
        const byte xorKey = 0xA5;
        byte[] encrypted = (byte[])plain.Clone();
        for (int i = 0; i < encrypted.Length; i++) encrypted[i] ^= xorKey;
        uint checksum = Xp3SchemeValidator.Adler32(plain);
        byte[] archive = BuildXp3("image.png", plain.Length, encrypted, checksum);

        string directory = Path.Combine(Path.GetTempPath(), $"galforge-auto-xp3-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string archivePath = Path.Combine(directory, "data.xp3");
        await File.WriteAllBytesAsync(archivePath, archive);
        try
        {
            using var services = GalForgeServices.BuildServiceProvider();
            var registry = services.GetRequiredService<FormatRegistry>();
            await using var vfs = (await VirtualFileSystem.OpenPathAsync(
                archivePath,
                registry,
                OperationContext.Default)).Value;

            var children = await vfs.ListChildrenAsync(vfs.Root.Id, OperationContext.Default);
            Assert.True(children.IsSuccess, children.Error?.Message);
            var entry = Assert.Single(children.Value);
            Assert.Equal("image.png", entry.Name);

            var sourceResult = await vfs.OpenSourceAsync(entry.Id, OperationContext.Default);
            Assert.True(sourceResult.IsSuccess, sourceResult.Error?.Message);
            await using var source = sourceResult.Value;
            Assert.Equal(plain, source.ReadBytesAt(0, plain.Length));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task VfsRecoversSiglusKeyFromNearbyKeyFileAndOpensEntry()
    {
        if (!OperatingSystem.IsWindows()) return;

        byte[] key = Guid.NewGuid().ToByteArray();
        byte[] plain = BuildSiglusPlainChunk();
        byte[] encrypted = new byte[plain.Length];
        for (int i = 0; i < plain.Length; i++)
        {
            encrypted[i] = (byte)(plain[i] ^ SiglusCrypto.EasyTable[i & 255] ^ key[i % key.Length]);
        }
        byte[] pck = BuildSiglusPck(encrypted);

        string gameDirectory = Path.Combine(Path.GetTempPath(), $"galforge-auto-siglus-{Guid.NewGuid():N}");
        string dataDirectory = Path.Combine(gameDirectory, "data");
        Directory.CreateDirectory(dataDirectory);
        string archivePath = Path.Combine(dataDirectory, "Scene.pck");
        await File.WriteAllBytesAsync(archivePath, pck);
        await File.WriteAllTextAsync(
            Path.Combine(dataDirectory, "key.txt"),
            Convert.ToHexString(key),
            Encoding.ASCII);
        try
        {
            using var services = GalForgeServices.BuildServiceProvider();
            var registry = services.GetRequiredService<FormatRegistry>();
            await using var vfs = (await VirtualFileSystem.OpenPathAsync(
                archivePath,
                registry,
                OperationContext.Default)).Value;

            var children = await vfs.ListChildrenAsync(vfs.Root.Id, OperationContext.Default);
            Assert.True(children.IsSuccess, children.Error?.Message);
            var entry = Assert.Single(children.Value);
            Assert.Equal("a.ss", entry.Name);

            var sourceResult = await vfs.OpenSourceAsync(entry.Id, OperationContext.Default);
            Assert.True(sourceResult.IsSuccess, sourceResult.Error?.Message);
            await using var source = sourceResult.Value;
            byte[] decoded = source.ReadBytesAt(0, (int)source.Length);
            Assert.True(SiglusCrypto.LooksLikeScenePayload(decoded));
            Assert.Equal(132, decoded.Length);
        }
        finally
        {
            Directory.Delete(gameDirectory, recursive: true);
        }
    }

    private static byte[] BuildXp3(string name, int rawSize, byte[] encrypted, uint checksum)
    {
        static byte[] Chunk(string tag, byte[] data) =>
            [.. Encoding.ASCII.GetBytes(tag), .. BitConverter.GetBytes((long)data.Length), .. data];
        byte[] info =
        [
            .. BitConverter.GetBytes(0x80000000u),
            .. BitConverter.GetBytes((long)rawSize),
            .. BitConverter.GetBytes((long)encrypted.Length),
            .. BitConverter.GetBytes((ushort)name.Length),
            .. Encoding.Unicode.GetBytes(name)
        ];
        byte[] segment =
        [
            .. BitConverter.GetBytes(0u),
            .. BitConverter.GetBytes(19L),
            .. BitConverter.GetBytes((long)rawSize),
            .. BitConverter.GetBytes((long)encrypted.Length)
        ];
        byte[] file = Chunk("File",
        [
            .. Chunk("info", info),
            .. Chunk("segm", segment),
            .. Chunk("adlr", BitConverter.GetBytes(checksum))
        ]);
        return
        [
            88, 80, 51, 13, 10, 32, 10, 26, 139, 103, 1,
            .. BitConverter.GetBytes(19L + encrypted.Length),
            .. encrypted,
            0,
            .. BitConverter.GetBytes((long)file.Length),
            .. file
        ];
    }

    private static byte[] BuildSiglusPlainChunk()
    {
        byte[] scene = new byte[132];
        BinaryPrimitives.WriteUInt32LittleEndian(scene.AsSpan(0), 132);
        BinaryPrimitives.WriteUInt32LittleEndian(scene.AsSpan(4), 132);
        BinaryPrimitives.WriteUInt32LittleEndian(scene.AsSpan(12), 132);
        BinaryPrimitives.WriteUInt32LittleEndian(scene.AsSpan(20), 132);

        var data = new List<byte>();
        data.AddRange(BitConverter.GetBytes(8 + 17 * 9));
        data.AddRange(BitConverter.GetBytes(scene.Length));
        for (int i = 0; i < scene.Length; i += 8)
        {
            data.Add(0xFF);
            for (int j = 0; j < 8; j++)
                data.Add(i + j < scene.Length ? scene[i + j] : (byte)0);
        }
        return data.ToArray();
    }

    private static byte[] BuildSiglusPck(byte[] encrypted)
    {
        return
        [
            .. BitConverter.GetBytes(92), .. new byte[48],
            .. BitConverter.GetBytes(92), .. BitConverter.GetBytes(1),
            .. BitConverter.GetBytes(100), .. BitConverter.GetBytes(1),
            .. BitConverter.GetBytes(102), .. BitConverter.GetBytes(1),
            .. BitConverter.GetBytes(110), .. BitConverter.GetBytes(1),
            .. BitConverter.GetBytes(1), .. BitConverter.GetBytes(0),
            .. BitConverter.GetBytes(0), .. BitConverter.GetBytes(1), 97, 0,
            .. BitConverter.GetBytes(0), .. BitConverter.GetBytes(encrypted.Length),
            .. encrypted
        ];
    }
}
