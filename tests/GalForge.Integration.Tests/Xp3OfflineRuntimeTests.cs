using System.Text;
using GalForge.Application;
using GalForge.Core.Catalog;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Engines.Classic;

namespace GalForge.Integration.Tests;

public sealed class Xp3OfflineRuntimeTests
{
    [Fact]
    public async Task RuntimeExtractorFindsOfflineXp3SchemeWithoutLaunchingExecutable()
    {
        byte[] plain =
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
            .. Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("offline-xp3-test-", 260)))
        ];
        IXp3Transform transform = Xp3CryptoScheme.CreateKeyless("haikuo");
        uint checksum = Xp3SchemeValidator.Adler32(plain);
        byte[] encrypted = (byte[])plain.Clone();
        transform.Apply(encrypted, checksum);
        byte[] archive = BuildXp3("image.png", plain.Length, encrypted, checksum);

        string directory = Path.Combine(Path.GetTempPath(), $"galforge-xp3-offline-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string archivePath = Path.Combine(directory, "data.xp3");
        await File.WriteAllBytesAsync(archivePath, archive);
        try
        {
            var request = new RuntimeKeyExtractionRequest(
                directory,
                ExecutablePath: "",
                archivePath,
                "archive.xp3",
                "xp3_xor_key",
                "Kirikiri",
                Mode: RuntimeKeyExtractionMode.MemoryScan);
            var result = await new RuntimeKeyExtractor().ExtractAsync(request, new OperationContext());
            Assert.True(result.IsSuccess, result.Error?.Message);
            Assert.Equal("offline-xp3", result.Value.Strategy);
            Assert.Equal(0, result.Value.ProcessId);
            Assert.Contains(result.Value.Candidates, candidate =>
                candidate.Verified &&
                candidate.Value.Contains("\"profile\":\"haikuo\"", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static byte[] BuildXp3(string name, int rawSize, byte[] encrypted, uint checksum)
    {
        static byte[] Chunk(string tag, byte[] data) =>
            [.. Encoding.ASCII.GetBytes(tag), .. L(data.Length), .. data];
        byte[] info =
        [
            .. I(0x80000000u),
            .. L(rawSize),
            .. L(encrypted.Length),
            .. BitConverter.GetBytes((ushort)name.Length),
            .. Encoding.Unicode.GetBytes(name)
        ];
        byte[] segment = [.. I(0), .. L(19), .. L(rawSize), .. L(encrypted.Length)];
        byte[] file = Chunk("File",
        [
            .. Chunk("info", info),
            .. Chunk("segm", segment),
            .. Chunk("adlr", I(checksum))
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

    private static byte[] I(uint value) => BitConverter.GetBytes(value);
    private static byte[] L(long value) => BitConverter.GetBytes(value);
}
