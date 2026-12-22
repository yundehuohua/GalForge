using GalForge.Application;
using GalForge.Core.Operations;
using GalForge.Infrastructure.Catalog;

namespace GalForge.Integration.Tests;

public sealed class SchemeCatalogAndPlaintextKeyTests
{
    [Fact]
    public async Task BuiltInSchemesProvideKeyGuidesForKeyedEngines()
    {
        string builtInPath = Path.Combine(AppContext.BaseDirectory, "data", "schemes.builtin.json");
        string tmpUser = Path.Combine(Path.GetTempPath(), $"galforge-cat-{Guid.NewGuid():N}.json");
        try
        {
            var catalog = new JsonSchemeCatalog(builtInPath, tmpUser);
            await catalog.ReloadAsync();

            foreach (string schemeId in new[] { "siglus.pck", "rpgmaker.mvmz", "catsystem2.int", "kirikiri.xp3" })
            {
                var entry = Assert.Single(catalog.BuiltIn.Schemes, s => s.SchemeId == schemeId);
                Assert.False(string.IsNullOrWhiteSpace(entry.KeyGuide), $"Expected KeyGuide on scheme '{schemeId}'.");
            }
        }
        finally
        {
            if (File.Exists(tmpUser)) File.Delete(tmpUser);
        }
    }

    [Fact]
    public async Task ImportAndExportUserOverridesSupportArrayWrapperMergeAndRejectBadJson()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-io-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string builtInPath = Path.Combine(AppContext.BaseDirectory, "data", "schemes.builtin.json");
            string userPath = Path.Combine(tmpDir, "schemes.user.json");
            string importArray = Path.Combine(tmpDir, "import_array.json");
            string importWrapper = Path.Combine(tmpDir, "import_wrapper.json");
            string badJson = Path.Combine(tmpDir, "bad.json");
            string exportedPath = Path.Combine(tmpDir, "exported.json");

            await File.WriteAllTextAsync(importArray, """
                [
                  {
                    "id": "k1",
                    "label": "Game A",
                    "engineId": "archive.siglus.pck",
                    "matchGameFolder": "GameA",
                    "parameters": { "siglus_key": "00112233445566778899AABBCCDDEEFF" }
                  }
                ]
                """);

            await File.WriteAllTextAsync(importWrapper, """
                {
                  "overrides": [
                    {
                      "id": "",
                      "label": "Game A Updated",
                      "engineId": "archive.siglus.pck",
                      "matchGameFolder": "GameA",
                      "parameters": { "siglus_key": "FFEEDDCCBBAA99887766554433221100" }
                    },
                    {
                      "id": "k2",
                      "label": "Game B",
                      "engineId": "archive.catsystem2.int",
                      "matchGameFolder": "GameB",
                      "parameters": { "v_code2": "example-pass" }
                    }
                  ]
                }
                """);

            await File.WriteAllTextAsync(badJson, "{ not valid json");

            var catalog = new JsonSchemeCatalog(builtInPath, userPath);
            await catalog.ReloadAsync();

            var r1 = await catalog.ImportUserOverridesAsync(importArray);
            Assert.True(r1.IsSuccess, r1.Error?.Message);
            Assert.Equal(1, r1.Value);

            var r2 = await catalog.ImportUserOverridesAsync(importWrapper);
            Assert.True(r2.IsSuccess, r2.Error?.Message);
            Assert.Equal(2, r2.Value);
            Assert.Equal(2, catalog.UserOverrides.Count); // GameA merged instead of duplicated

            var gameAKeys = catalog.BuildKeyProvider(Path.Combine(tmpDir, "GameA"));
            Assert.True(gameAKeys.TryGetValue("archive.siglus.pck", "siglus_key", out string? updatedKey));
            Assert.Equal("FFEEDDCCBBAA99887766554433221100", updatedKey);

            // Invalid JSON must fail cleanly and leave prior overrides untouched.
            var rBad = await catalog.ImportUserOverridesAsync(badJson);
            Assert.False(rBad.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, rBad.Error!.Code);
            Assert.Equal(2, catalog.UserOverrides.Count);

            var exp = await catalog.ExportUserOverridesAsync(exportedPath);
            Assert.True(exp.IsSuccess, exp.Error?.Message);
            Assert.Equal(2, exp.Value);

            string userPath2 = Path.Combine(tmpDir, "schemes.user2.json");
            var catalog2 = new JsonSchemeCatalog(builtInPath, userPath2);
            var reimport = await catalog2.ImportUserOverridesAsync(exportedPath);
            Assert.True(reimport.IsSuccess, reimport.Error?.Message);
            Assert.Equal(2, catalog2.UserOverrides.Count);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("data/System.json")]
    [InlineData("www/data/System.json")]
    public async Task PlaintextConfigKeyDetectorFindsValidRpgMakerKeyAndRejectsInvalid(string relPath)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-rm-{Guid.NewGuid():N}");
        string gameDir = Path.Combine(tmpDir, "SampleRpg");
        string sysPath = Path.Combine(gameDir, relPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(sysPath)!);
        try
        {
            await File.WriteAllTextAsync(sysPath, """{ "encryptionKey": "0123456789abcdef0123456789ABCDEF" }""");
            var found = PlaintextConfigKeyDetector.TryScanGameFolder(gameDir);
            Assert.NotNull(found);
            Assert.Equal("media.rpgmaker", found!.EngineId);
            Assert.Equal("encryptionKey", found.KeyName);
            Assert.Equal("0123456789abcdef0123456789ABCDEF", found.KeyValue);
            Assert.Equal("SampleRpg", found.MatchGameFolder);

            await File.WriteAllTextAsync(sysPath, """{ "encryptionKey": "not-hex" }""");
            Assert.Null(PlaintextConfigKeyDetector.TryScanGameFolder(gameDir));
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }
}
