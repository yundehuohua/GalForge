using System.IO.Compression;
using System.Text;
using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.Operations;
using GalForge.Core.Vfs;
using GalForge.Engines.Classic;

namespace GalForge.Integration.Tests;

public sealed class CatSystemAtxExplorerClassificationTests
{
    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(i =>
    {
        uint value = (uint)i;
        for (int j = 0; j < 8; j++) value = (value >> 1) ^ ((value & 1) != 0 ? 0xEDB88320u : 0);
        return value;
    }).ToArray();

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint state = uint.MaxValue;
        foreach (byte b in data)
            state = (state >> 8) ^ CrcTable[(state ^ b) & 255];
        return ~state;
    }

    private static void UpdateKeys(byte value, ref uint k0, ref uint k1, ref uint k2)
    {
        k0 = (k0 >> 8) ^ CrcTable[(k0 ^ value) & 255];
        k1 = unchecked((k1 + (k0 & 255)) * 134775813u + 1u);
        k2 = (k2 >> 8) ^ CrcTable[(k2 ^ (k1 >> 24)) & 255];
    }

    private static byte[] ZipCryptoEncrypt(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> password, byte checkByte)
    {
        uint k0 = 0x12345678u, k1 = 0x23456789u, k2 = 0x34567890u;
        foreach (byte b in password)
            UpdateKeys(b, ref k0, ref k1, ref k2);

        byte[] output = new byte[12 + payload.Length];
        for (int i = 0; i < 12; i++)
        {
            byte plain = i == 11 ? checkByte : (byte)(0x50 + i);
            uint temp = (k2 | 2u) & 0xFFFFu;
            byte cipher = (byte)(plain ^ ((temp * (temp ^ 1u)) >> 8));
            UpdateKeys(plain, ref k0, ref k1, ref k2);
            output[i] = cipher;
        }
        for (int i = 0; i < payload.Length; i++)
        {
            byte plain = payload[i];
            uint temp = (k2 | 2u) & 0xFFFFu;
            byte cipher = (byte)(plain ^ ((temp * (temp ^ 1u)) >> 8));
            UpdateKeys(plain, ref k0, ref k1, ref k2);
            output[12 + i] = cipher;
        }
        return output;
    }

    private static byte[] BuildMinimalZipCryptoDat(string password, string entryName, byte[] entryData)
    {
        byte[] pwdBytes = Encoding.UTF8.GetBytes(password);
        byte[] nameBytes = Encoding.UTF8.GetBytes(entryName);
        uint crc = ComputeCrc32(entryData);
        using var cms = new MemoryStream();
        using (var ds = new DeflateStream(cms, CompressionLevel.Optimal, leaveOpen: true))
            ds.Write(entryData);
        byte[] compressed = cms.ToArray();
        byte[] encrypted = ZipCryptoEncrypt(compressed, pwdBytes, (byte)(crc >> 24));

        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(0x04034B50u);
            bw.Write((ushort)20);
            bw.Write((ushort)0x0801);
            bw.Write((ushort)8);
            bw.Write((ushort)0x2000);
            bw.Write((ushort)0x5421);
            bw.Write(crc);
            bw.Write(checked((uint)encrypted.Length));
            bw.Write(checked((uint)entryData.Length));
            bw.Write((ushort)nameBytes.Length);
            bw.Write((ushort)0);
            bw.Write(nameBytes);
            bw.Write(encrypted);

            uint cdOffset = checked((uint)ms.Position);
            bw.Write(0x02014B50u);
            bw.Write((ushort)20);
            bw.Write((ushort)20);
            bw.Write((ushort)0x0801);
            bw.Write((ushort)8);
            bw.Write((ushort)0x2000);
            bw.Write((ushort)0x5421);
            bw.Write(crc);
            bw.Write(checked((uint)encrypted.Length));
            bw.Write(checked((uint)entryData.Length));
            bw.Write((ushort)nameBytes.Length);
            bw.Write((ushort)0);
            bw.Write((ushort)0);
            bw.Write((ushort)0);
            bw.Write((ushort)0);
            bw.Write(0u);
            bw.Write(0u);
            bw.Write(nameBytes);

            uint cdSize = checked((uint)ms.Position - cdOffset);
            bw.Write(0x06054B50u);
            bw.Write((ushort)0);
            bw.Write((ushort)0);
            bw.Write((ushort)1);
            bw.Write((ushort)1);
            bw.Write(cdSize);
            bw.Write(cdOffset);
            bw.Write((ushort)0);
        }
        return ms.ToArray();
    }

    private static byte[] BuildAtxBytes()
    {
        // Minimal valid 1x1 RGBA PNG.
        byte[] png1x1 = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
        byte[] json = Encoding.UTF8.GetBytes(
            """{"Canvas":{"Width":1,"Height":1},"Block":[{"filename":"bg","width":1,"height":1,"offsetX":0,"offsetY":0,"Mesh":[{"texNo":0,"viewX":0,"viewY":0,"srcOffsetX":0,"srcOffsetY":0,"width":1,"height":1}]}]}""");
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var t = zip.CreateEntry("tex0.png").Open()) t.Write(png1x1);
            using (var j = zip.CreateEntry("atlas.json").Open()) j.Write(json);
        }
        return ms.ToArray();
    }

    [Fact]
    public async Task AtxDoesNotCollideWithZipArchiveAndClassifiesAsImageInExplorer()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"galforge-atx-explorer-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            byte[] dat = BuildMinimalZipCryptoDat("IrsysPack_CipherKey", "image/bg/sample.atx", BuildAtxBytes());
            await File.WriteAllBytesAsync(Path.Combine(tempDir, "data_01.dat"), dat);

            var registry = new FormatRegistry()
                .AddArchiveFormat(new ZipGameArchiveFormat())
                .AddImageDecoder(new CatSystemAtxImageDecoder());

            await using var vfs = (await VirtualFileSystem.OpenForExplorerAsync(tempDir, registry, OperationContext.Default)).Value;
            var rootChildren = await vfs.ListChildrenAsync(vfs.Root.Id, OperationContext.Default);
            Assert.True(rootChildren.IsSuccess, rootChildren.Error?.Message);

            var datNode = Assert.Single(rootChildren.Value, n => n.Name == "data_01.dat");
            Assert.Equal(VfsNodeKind.Archive, datNode.Kind);
            Assert.Equal("archive.zip", datNode.FormatId);

            var entries = await vfs.ListChildrenAsync(datNode.Id, OperationContext.Default);
            Assert.True(entries.IsSuccess, entries.Error?.Message);
            var atxNode = Assert.Single(entries.Value);
            Assert.Equal("sample.atx", atxNode.Name);
            Assert.Equal(VfsNodeKind.ArchiveEntry, atxNode.Kind);
            Assert.True(atxNode.Capabilities.HasFlag(ArchiveEntryCapabilities.PreviewImage));
            Assert.False(atxNode.Capabilities.HasFlag(ArchiveEntryCapabilities.NestedArchive));
            Assert.Equal("image.catsystem.atx", atxNode.ContentFormatId);
            Assert.Null(atxNode.Metadata?.GetValueOrDefault("unavailableReason"));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
