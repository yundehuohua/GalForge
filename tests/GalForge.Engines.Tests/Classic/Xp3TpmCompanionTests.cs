using GalForge.Core.Operations;
using GalForge.Engines.Classic;
using GalForge.Infrastructure.Vfs;

namespace GalForge.Engines.Tests.Classic;

public sealed class Xp3TpmCompanionTests
{
    [Theory]
    [InlineData("Dolphin Divers.tpm", 0x2d5u, 0xf6u)]
    [InlineData("百花繚乱エリクシル.tpm", 0x2afu, 0x9fu)]
    [InlineData("Mercuria.tpm", 0x217u, 0x151u)]
    [InlineData("osanafd.tpm", 0x100u, 0x17fu)]
    public void CompanionTpmSchemesCoverVerifiedPlugins(string tpmFile, uint mask, uint offset)
    {
        Xp3KnownCxScheme? scheme = Xp3KnownCxSchemes.CompanionTpmCandidates
            .FirstOrDefault(s => s.TpmFileName.Equals(tpmFile, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(scheme);
        Assert.Equal(mask, scheme!.Mask);
        Assert.Equal(offset, scheme.Offset);
        Assert.False(scheme.ObfuscatedIndex);
        Assert.False(scheme.HasControlBlock);
    }

    [Fact]
    public void CompanionTpmLookupWalksToParentPluginDirectoryForBackupArchives()
    {
        string root = Path.Combine(Path.GetTempPath(), $"galforge-tpm-parent-{Guid.NewGuid():N}");
        string gameRoot = Path.Combine(root, "game");
        string pluginDir = Path.Combine(gameRoot, "plugin");
        string backupDir = Path.Combine(gameRoot, "补丁", "原版备份");
        Directory.CreateDirectory(pluginDir);
        Directory.CreateDirectory(backupDir);
        try
        {
            byte[] tpmData = new byte[0x400 * 4 + 64];
            for (int word = 0; word < 0x400; word++)
                BitConverter.GetBytes(unchecked(~(uint)(word * 2654435761u ^ 0xA5A5A5A5u))).CopyTo(tpmData, word * 4);
            " Encryption control block"u8.CopyTo(tpmData);
            File.WriteAllBytes(Path.Combine(pluginDir, "test.tpm"), tpmData);

            // Simulates a single-archive VFS open whose root is the backup folder: ".." cannot escape it,
            // so the host-directory fallback must walk to the actual game-root plugin directory.
            var resolver = new HostCompanionResolver(backupDir);
            uint[]? control = Xp3KnownCxSchemes.TryReadCompanionTpmControlBlock(
                resolver, "test.tpm", 1024 * 1024, new OperationContext());

            Assert.NotNull(control);
            Assert.Equal(0x400, control!.Length);
            Assert.Equal(unchecked((uint)(7 * 2654435761u ^ 0xA5A5A5A5u)), control[7]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
