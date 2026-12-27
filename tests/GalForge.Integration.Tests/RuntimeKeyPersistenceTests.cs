using GalForge.Application;
using GalForge.Core.Catalog;
using GalForge.Core.Operations;
using GalForge.Infrastructure.Catalog;

namespace GalForge.Integration.Tests;

public sealed class RuntimeKeyPersistenceTests
{
    private static string BuiltInPath => Path.Combine(AppContext.BaseDirectory, "data", "schemes.builtin.json");

    [Fact]
    public async Task AutoSaveIsExactFolderScopedIdempotentAndPersisted()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-persist-{Guid.NewGuid():N}");
        string gameDir = Path.Combine(tmpDir, "Game");
        Directory.CreateDirectory(gameDir);
        string archivePath = Path.Combine(gameDir, "Scene.pck");
        await File.WriteAllBytesAsync(archivePath, []);
        string userPath = Path.Combine(tmpDir, "schemes.user.json");

        try
        {
            var catalog = new JsonSchemeCatalog(BuiltInPath, userPath);
            await catalog.ReloadAsync();
            var request = new RuntimeKeyExtractionRequest(
                gameDir,
                "game.exe",
                archivePath,
                "archive.siglus.pck",
                "siglus_key",
                "SiglusEngine");
            var first = new RuntimeKeyCandidate(
                "00112233445566778899AABBCCDDEEFF",
                "test",
                "verified",
                0.99,
                true);

            var r1 = await RuntimeKeyPersistence.SaveAsync(catalog, request, first);
            Assert.True(r1.IsSuccess, r1.Error?.Message);
            Assert.True(r1.Value.Override.ExactFolderMatch);
            Assert.StartsWith("auto-", r1.Value.Override.Id, StringComparison.Ordinal);
            Assert.Single(catalog.UserOverrides);

            var second = first with { Value = "FFEEDDCCBBAA99887766554433221100" };
            var r2 = await RuntimeKeyPersistence.SaveAsync(catalog, request, second);
            Assert.True(r2.IsSuccess, r2.Error?.Message);
            Assert.Equal(r1.Value.Override.Id, r2.Value.Override.Id);
            Assert.Single(catalog.UserOverrides);
            Assert.Equal(second.Value, r2.Value.Override.Parameters!["siglus_key"]);

            Assert.True(catalog.BuildKeyProvider(gameDir)
                .TryGetValue("archive.siglus.pck", "siglus_key", out string? exact));
            Assert.Equal(second.Value, exact);
            Assert.False(catalog.BuildKeyProvider(Path.Combine(tmpDir, "Game2"))
                .TryGetValue("archive.siglus.pck", "siglus_key", out _));
            Assert.False(catalog.BuildKeyProvider(Path.Combine(tmpDir, "MyGame"))
                .TryGetValue("archive.siglus.pck", "siglus_key", out _));
            Assert.True(catalog.BuildKeyProvider(archivePath)
                .TryGetValue("archive.siglus.pck", "siglus_key", out string? fromFile));
            Assert.Equal(second.Value, fromFile);

            var reloaded = new JsonSchemeCatalog(BuiltInPath, userPath);
            await reloaded.ReloadAsync();
            var persisted = Assert.Single(reloaded.UserOverrides);
            Assert.True(persisted.ExactFolderMatch);
            Assert.Equal(second.Value, persisted.Parameters!["siglus_key"]);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public async Task ManualOverrideTakesPriorityOverAutoSavedEntryAndConflictIsReported()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-priority-{Guid.NewGuid():N}");
        string gameDir = Path.Combine(tmpDir, "Game");
        Directory.CreateDirectory(gameDir);
        string userPath = Path.Combine(tmpDir, "schemes.user.json");

        try
        {
            var catalog = new JsonSchemeCatalog(BuiltInPath, userPath);
            await catalog.ReloadAsync();
            await catalog.SaveUserOverrideAsync(new UserKeyOverride(
                "manual",
                "Manual",
                "archive.siglus.pck",
                "Game",
                new Dictionary<string, string> { ["siglus_key"] = "MANUALVALUE" }));

            var request = new RuntimeKeyExtractionRequest(
                gameDir,
                "game.exe",
                ArchivePath: null,
                "archive.siglus.pck",
                "siglus_key",
                "SiglusEngine");
            var candidate = new RuntimeKeyCandidate(
                "00112233445566778899AABBCCDDEEFF",
                "test",
                "verified",
                0.99,
                true);

            var saved = await RuntimeKeyPersistence.SaveAsync(catalog, request, candidate);
            Assert.True(saved.IsSuccess, saved.Error?.Message);
            Assert.True(saved.Value.HasManualConfigConflict);
            Assert.True(catalog.BuildKeyProvider(gameDir)
                .TryGetValue("archive.siglus.pck", "siglus_key", out string? manualValue));
            Assert.Equal("MANUALVALUE", manualValue);

            await catalog.RemoveUserOverrideAsync("manual");
            Assert.True(catalog.BuildKeyProvider(gameDir)
                .TryGetValue("archive.siglus.pck", "siglus_key", out string? autoValue));
            Assert.Equal(candidate.Value, autoValue);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public async Task SaveFailureReturnsResultAndLeavesCatalogUnchanged()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-save-fail-{Guid.NewGuid():N}");
        string gameDir = Path.Combine(tmpDir, "Game");
        Directory.CreateDirectory(gameDir);
        string userPath = Path.Combine(tmpDir, "schemes.user.json");
        Directory.CreateDirectory(userPath);

        try
        {
            var catalog = new JsonSchemeCatalog(BuiltInPath, userPath);
            await catalog.ReloadAsync();
            var request = new RuntimeKeyExtractionRequest(
                gameDir,
                "game.exe",
                ArchivePath: null,
                "archive.siglus.pck",
                "siglus_key",
                "SiglusEngine");
            var candidate = new RuntimeKeyCandidate(
                "00112233445566778899AABBCCDDEEFF",
                "test",
                "verified",
                0.99,
                true);

            var res = await RuntimeKeyPersistence.SaveAsync(catalog, request, candidate);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.IoError, res.Error!.Code);
            Assert.Empty(catalog.UserOverrides);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public async Task AutoSaveRefusesUnverifiedOrWeakCandidates()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-verify-gate-{Guid.NewGuid():N}");
        string gameDir = Path.Combine(tmpDir, "Game");
        Directory.CreateDirectory(gameDir);
        string userPath = Path.Combine(tmpDir, "schemes.user.json");

        try
        {
            var catalog = new JsonSchemeCatalog(BuiltInPath, userPath);
            await catalog.ReloadAsync();
            var request = new RuntimeKeyExtractionRequest(
                gameDir,
                "game.exe",
                ArchivePath: null,
                "archive.siglus.pck",
                "siglus_key",
                "SiglusEngine");

            var unverified = new RuntimeKeyCandidate(
                "00112233445566778899AABBCCDDEEFF",
                "test",
                "unverified",
                0.99,
                false);
            var weak = new RuntimeKeyCandidate(
                "00112233445566778899AABBCCDDEEFF",
                "test",
                "weak",
                0.89,
                true);

            var r1 = await RuntimeKeyPersistence.SaveAsync(
                catalog, request, unverified, requireStrongVerification: true);
            Assert.False(r1.IsSuccess);
            Assert.Equal(DiagnosticCode.VerificationRequired, r1.Error!.Code);
            Assert.Empty(catalog.UserOverrides);

            var r2 = await RuntimeKeyPersistence.SaveAsync(
                catalog, request, weak, requireStrongVerification: true);
            Assert.False(r2.IsSuccess);
            Assert.Equal(DiagnosticCode.VerificationRequired, r2.Error!.Code);
            Assert.Empty(catalog.UserOverrides);

            var boundary = weak with { Confidence = 0.9 };
            var r3 = await RuntimeKeyPersistence.SaveAsync(
                catalog, request, boundary, requireStrongVerification: true);
            Assert.True(r3.IsSuccess, r3.Error?.Message);
            Assert.Single(catalog.UserOverrides);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }
}
