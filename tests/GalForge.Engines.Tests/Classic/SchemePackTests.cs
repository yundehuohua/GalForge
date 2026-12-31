using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.Catalog;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Infrastructure.Catalog;

namespace GalForge.Engines.Tests.Classic;

[CollectionDefinition("ExternalSchemeOverlay", DisableParallelization = true)]
public sealed class ExternalSchemeOverlayCollection;

[Collection("ExternalSchemeOverlay")]
public sealed class SchemePackTests
{
    static SchemePackTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private sealed class TempWorkspace : IDisposable
    {
        public string Root { get; }
        public string BuiltInPath { get; }
        public string UserOverridesPath { get; }
        public string PacksDirectory { get; }

        public TempWorkspace()
        {
            Root = Path.Combine(Path.GetTempPath(), $"galforge-packs-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
            BuiltInPath = Path.Combine(Root, "schemes.builtin.json");
            UserOverridesPath = Path.Combine(Root, "schemes.user.json");
            PacksDirectory = Path.Combine(Root, "scheme-packs");
            File.WriteAllText(BuiltInPath, """
                {
                  "schemaVersion": 1,
                  "updatedAt": "2026-12-01",
                  "schemes": [
                    {
                      "schemeId": "kirikiri.xp3",
                      "engineFamily": "Kirikiri",
                      "formatId": "archive.xp3",
                      "displayName": "Kirikiri XP3 Archive",
                      "defaultStatus": "supported",
                      "extensions": [".xp3"],
                      "parameters": []
                    }
                  ]
                }
                """);
        }

        public string WriteFile(string name, string content)
        {
            string path = Path.Combine(Root, name);
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, content, Encoding.UTF8);
            return path;
        }

        public JsonSchemeCatalog CreateCatalog()
            => new(BuiltInPath, UserOverridesPath, PacksDirectory);

        public void Dispose()
        {
            ExternalSchemeOverlay.Clear();
            if (Directory.Exists(Root))
            {
                try { Directory.Delete(Root, recursive: true); } catch { }
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void ImportRejectsUnsupportedSchemaVersion(int schemaVersion)
    {
        using var ws = new TempWorkspace();
        string file = ws.WriteFile("bad-ver.json", $$"""
            {
              "schemaVersion": {{schemaVersion}},
              "packId": "sample-pack",
              "name": "Sample Pack",
              "version": "1.0.0"
            }
            """);

        using var catalog = ws.CreateCatalog();
        var res = catalog.ImportPack(file);

        Assert.False(res.IsSuccess);
        Assert.Equal(DiagnosticCode.MalformedData, res.Error?.Code);
        Assert.Empty(catalog.GetInstalledPacks());
    }

    [Fact]
    public void ImportRejectsFileExceedingFourMiB()
    {
        using var ws = new TempWorkspace();
        string file = Path.Combine(ws.Root, "oversized.json");
        using (var fs = File.Create(file))
        {
            fs.SetLength(JsonSchemePackStore.MaxPackBytes + 1);
        }

        using var catalog = ws.CreateCatalog();
        var res = catalog.ImportPack(file);

        Assert.False(res.IsSuccess);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, res.Error?.Code);
    }

    [Theory]
    [InlineData("")]
    [InlineData("../evil")]
    [InlineData("..\\evil")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("CON")]
    [InlineData("con.pack")]
    [InlineData("NUL")]
    [InlineData("COM1")]
    [InlineData("LPT9")]
    [InlineData(".dot")]
    [InlineData("-dash")]
    [InlineData("has space")]
    [InlineData("a..b")]
    [InlineData("dot.")]
    public void RejectsInvalidAndReservedPackIds(string packId)
    {
        using var ws = new TempWorkspace();
        string escapedId = JsonSerializer.Serialize(packId);
        string file = ws.WriteFile("bad-id.json", $$"""
            {
              "schemaVersion": 1,
              "packId": {{escapedId}},
              "name": "Invalid ID Pack",
              "version": "1.0.0"
            }
            """);

        using var catalog = ws.CreateCatalog();
        var importRes = catalog.ImportPack(file);
        Assert.False(importRes.IsSuccess);
        Assert.Equal(DiagnosticCode.PathValidationFailed, importRes.Error?.Code);

        var removeRes = catalog.RemovePack(packId);
        Assert.False(removeRes.IsSuccess);
        Assert.Equal(DiagnosticCode.PathValidationFailed, removeRes.Error?.Code);
    }

    [Fact]
    public void RejectsOverlongPackId()
    {
        string tooLong = new('a', 65);
        using var ws = new TempWorkspace();
        string file = ws.WriteFile("long-id.json", $$"""
            {
              "schemaVersion": 1,
              "packId": "{{tooLong}}",
              "name": "Long ID Pack",
              "version": "1.0.0"
            }
            """);

        using var catalog = ws.CreateCatalog();
        var res = catalog.ImportPack(file);
        Assert.False(res.IsSuccess);
        Assert.Equal(DiagnosticCode.PathValidationFailed, res.Error?.Code);
    }

    [Theory]
    [InlineData("{ not valid json")]
    [InlineData("[]")]
    [InlineData("""{"schemaVersion":1,"packId":"dup","name":"Dup","name":"Dup2","version":"1.0.0"}""")]
    [InlineData("""{"schemaVersion":1,"packId":"no-name","name":" ","version":"1.0.0"}""")]
    [InlineData("""{"schemaVersion":1,"packId":"no-ver","name":"Valid","version":""}""")]
    public void ImportRejectsMalformedJsonAndMissingMetadata(string json)
    {
        using var ws = new TempWorkspace();
        string file = ws.WriteFile("malformed.json", json);

        using var catalog = ws.CreateCatalog();
        var res = catalog.ImportPack(file);

        Assert.False(res.IsSuccess);
        Assert.Equal(DiagnosticCode.MalformedData, res.Error?.Code);
    }

    [Fact]
    public void ImportOverwriteRemoveAndCorruptStartupTolerance()
    {
        using var ws = new TempWorkspace();
        Directory.CreateDirectory(ws.PacksDirectory);
        File.WriteAllText(Path.Combine(ws.PacksDirectory, "corrupt.json"), "{ broken");
        File.WriteAllText(Path.Combine(ws.PacksDirectory, "zeta.json"), """
            {
              "schemaVersion": 1,
              "packId": "zeta-pack",
              "name": "Zeta Pack",
              "version": "1.0.0"
            }
            """);

        string alphaV1 = ws.WriteFile("alpha-v1.json", """
            {
              "schemaVersion": 1,
              "packId": "Alpha-Pack",
              "name": "Alpha Pack",
              "version": "1.0.0",
              "author": "Community"
            }
            """);
        string alphaV2 = ws.WriteFile("alpha-v2.json", """
            {
              "schemaVersion": 1,
              "packId": "Alpha-Pack",
              "name": "Alpha Pack Updated",
              "version": "2.0.0",
              "author": "Community"
            }
            """);

        using var catalog = ws.CreateCatalog();
        catalog.ReloadPacks();
        var initial = catalog.GetInstalledPacks();
        Assert.Single(initial);
        Assert.Equal("zeta-pack", initial[0].PackId);

        var imp1 = catalog.ImportPack(alphaV1, overwrite: false);
        Assert.True(imp1.IsSuccess, imp1.Error?.Message);
        Assert.False(imp1.Value.ReplacedExisting);
        Assert.Equal(new[] { "Alpha-Pack", "zeta-pack" }, catalog.GetInstalledPacks().Select(p => p.PackId));

        var dup = catalog.ImportPack(alphaV2, overwrite: false);
        Assert.False(dup.IsSuccess);
        Assert.Equal(DiagnosticCode.CollisionDetected, dup.Error?.Code);

        var imp2 = catalog.ImportPack(alphaV2, overwrite: true);
        Assert.True(imp2.IsSuccess, imp2.Error?.Message);
        Assert.True(imp2.Value.ReplacedExisting);
        Assert.Equal("2.0.0", imp2.Value.Summary.Version);
        Assert.Equal("Alpha Pack Updated", imp2.Value.Summary.Name);

        var miss = catalog.RemovePack("does-not-exist");
        Assert.True(miss.IsSuccess, miss.Error?.Message);
        Assert.False(miss.Value);

        var removed = catalog.RemovePack("Alpha-Pack");
        Assert.True(removed.IsSuccess, removed.Error?.Message);
        Assert.True(removed.Value);
        Assert.False(File.Exists(imp2.Value.Summary.FilePath));
        Assert.Equal(new[] { "zeta-pack" }, catalog.GetInstalledPacks().Select(p => p.PackId));
    }

    [Fact]
    public async Task PackOverridesDoNotPolluteUserFileAndPersonalOverridesTakePrecedence()
    {
        using var ws = new TempWorkspace();
        string packFile = ws.WriteFile("community.json", """
            {
              "schemaVersion": 1,
              "packId": "community-keys",
              "name": "Community Keys",
              "version": "1.2.0",
              "catalogSchemes": [
                {
                  "schemeId": "kirikiri.xp3",
                  "engineFamily": "Kirikiri",
                  "formatId": "archive.xp3",
                  "displayName": "Should Not Replace BuiltIn",
                  "defaultStatus": "supported",
                  "extensions": [".xp3"],
                  "parameters": []
                },
                {
                  "schemeId": "example.custom",
                  "engineFamily": "ExampleEngine",
                  "formatId": "archive.example.custom",
                  "displayName": "Example Custom Archive",
                  "defaultStatus": "protectedResource",
                  "extensions": [".exc"],
                  "parameters": []
                }
              ],
              "overrides": [
                {
                  "id": "pack-conflict",
                  "label": "Pack Conflict Game",
                  "engineId": "archive.siglus.pck",
                  "matchGameFolder": "ConflictGame",
                  "parameters": { "siglus_key": "00112233445566778899AABBCCDDEEFF" }
                },
                {
                  "id": "pack-only",
                  "label": "Pack Only Game",
                  "engineId": "archive.catsystem2.int",
                  "matchGameFolder": "PackOnlyGame",
                  "parameters": { "v_code2": "community-pass" }
                }
              ]
            }
            """);

        using var catalog = ws.CreateCatalog();
        await catalog.ReloadAsync();
        var imp = catalog.ImportPack(packFile);
        Assert.True(imp.IsSuccess, imp.Error?.Message);

        await catalog.SaveUserOverrideAsync(new UserKeyOverride(
            "personal-conflict",
            "Personal Conflict Game",
            "archive.siglus.pck",
            "ConflictGame",
            new Dictionary<string, string> { ["siglus_key"] = "FFEEDDCCBBAA99887766554433221100" }));

        var allOverrides = catalog.GetUserOverrides();
        Assert.Equal(3, allOverrides.Count);
        Assert.Equal("personal-conflict", Assert.Single(catalog.PersonalUserOverrides).Id);
        Assert.Equal(2, catalog.PackProvidedOverrides.Count);
        Assert.Equal("personal-conflict", allOverrides[0].Id);
        Assert.Equal("personal-conflict", catalog.UserOverrides[0].Id);

        // Personal key wins on conflict; pack key still applies for pack-only games.
        var conflictKeys = catalog.BuildKeyProvider(Path.Combine(ws.Root, "ConflictGame"));
        Assert.True(conflictKeys.TryGetValue("archive.siglus.pck", "siglus_key", out string? resolvedConflict));
        Assert.Equal("FFEEDDCCBBAA99887766554433221100", resolvedConflict);

        var packOnlyKeys = catalog.BuildKeyProvider(Path.Combine(ws.Root, "PackOnlyGame"));
        Assert.True(packOnlyKeys.TryGetValue("archive.catsystem2.int", "v_code2", out string? resolvedPackOnly));
        Assert.Equal("community-pass", resolvedPackOnly);

        // Built-in catalog keeps canonical archive.xp3 without duplication and appends new entry.
        var builtInSchemes = catalog.GetBuiltInSchemes();
        Assert.Single(builtInSchemes, s => s.FormatId == "archive.xp3" && s.DisplayName == "Kirikiri XP3 Archive");
        Assert.Single(builtInSchemes, s => s.FormatId == "archive.example.custom");

        // Personal schemes.user.json and exports contain ONLY personal overrides.
        string rawUserJson = await File.ReadAllTextAsync(ws.UserOverridesPath);
        Assert.Contains("personal-conflict", rawUserJson);
        Assert.DoesNotContain("pack-conflict", rawUserJson);
        Assert.DoesNotContain("pack-only", rawUserJson);

        string exportPath = Path.Combine(ws.Root, "export.json");
        var exported = await catalog.ExportUserOverridesAsync(exportPath);
        Assert.True(exported.IsSuccess, exported.Error?.Message);
        Assert.Equal(1, exported.Value);
        string rawExportJson = await File.ReadAllTextAsync(exportPath);
        Assert.Contains("personal-conflict", rawExportJson);
        Assert.DoesNotContain("pack-only", rawExportJson);
    }

    [Fact]
    public async Task HotImportEnablesEncryptedSeleneKcapAndRemovalDisablesIt()
    {
        using var ws = new TempWorkspace();
        ExternalSchemeOverlay.Clear();

        const string customPass = "SyntheticPackSeleneKey42!";
        byte[] customPng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R'];
        byte[] customArchive = BuildSeleneKcap("cg.png", customPng, customPass);

        byte[] builtInPlain = Encoding.ASCII.GetBytes("Built-in Selene scheme payload line 1\r\n");
        byte[] builtInArchive = BuildSeleneKcap("script.txt", builtInPlain, "hahadata256pasyamada2zikan");

        var format = new LeafKcapArchiveFormat();

        // Fails before pack import.
        using (var srcBefore = new MemoryBinarySource(customArchive))
        {
            var before = await format.OpenAsync("custom.pack", srcBefore, OperationContext.Default);
            Assert.False(before.IsSuccess);
            Assert.Equal(DiagnosticCode.KeyRequired, before.Error?.Code);
        }

        string packFile = ws.WriteFile("selene-pack.json", $$"""
            {
              "schemaVersion": 1,
              "packId": "selene-community",
              "name": "Selene Community Pack",
              "version": "1.0.0",
              "engineSchemes": {
                "Schemes": {
                  "KCAP": {
                    "KnownSchemes": {
                      "Synthetic Pack Title": "{{customPass}}"
                    }
                  }
                }
              }
            }
            """);

        using var catalog = ws.CreateCatalog();
        catalog.EngineSchemesChanged += ExternalSchemeOverlay.ApplyPacks;

        var imp = catalog.ImportPack(packFile);
        Assert.True(imp.IsSuccess, imp.Error?.Message);
        Assert.Equal(1, imp.Value.Summary.EngineSchemeCount);

        // Hot-imported synthetic archive now opens and extracts exact bytes.
        var extracted = await ExtractSingleAsync(format, "custom.pack", customArchive);
        Assert.Equal("cg.png", extracted.Name);
        Assert.Equal(customPng, extracted.Data);

        // Built-in Selene scheme remains functional alongside the overlay.
        var builtInExtracted = await ExtractSingleAsync(format, "builtin.pack", builtInArchive);
        Assert.Equal("script.txt", builtInExtracted.Name);
        Assert.Equal(builtInPlain, builtInExtracted.Data);

        // Removing the pack clears the overlay and restores KeyRequired failure.
        var rem = catalog.RemovePack("selene-community");
        Assert.True(rem.IsSuccess, rem.Error?.Message);
        Assert.True(rem.Value);

        using (var srcAfter = new MemoryBinarySource(customArchive))
        {
            var after = await format.OpenAsync("custom.pack", srcAfter, OperationContext.Default);
            Assert.False(after.IsSuccess);
            Assert.Equal(DiagnosticCode.KeyRequired, after.Error?.Code);
        }
    }

    [Fact]
    public void OverlayDeepMergesObjectsCandidateArraysAndNumericKeyOverrides()
    {
        ExternalSchemeOverlay.Clear();
        try
        {
            int builtInDpkCount = Wave6Schemes.GetObjectValues("DPK", "KnownSchemes").Count;
            Assert.True(builtInDpkCount > 0);
            Assert.True(Wave6Schemes.TryGetScheme("PP/ILLUSION", out var builtInPp));
            string existingPpGame = builtInPp.GetProperty("KnownKeys").EnumerateObject().First().Name;
            int builtInAirCount = Wave6Schemes.GetStringValues("AIR", "KnownKeys").Count;

            using var doc = JsonDocument.Parse($$"""
                {
                  "Schemes": {
                    "DPK": {
                      "KnownSchemes": [
                        {
                          "<Key1>k__BackingField": 12345,
                          "<Key2>k__BackingField": 67890,
                          "<Name>k__BackingField": "Synthetic DPK"
                        }
                      ]
                    },
                    "PP/ILLUSION": {
                      "KnownKeys": {
                        "{{existingPpGame}}": {
                          "Method": 2,
                          "Key": [11, 22, 33, 44]
                        },
                        "Synthetic PP Title": {
                          "Method": 1,
                          "Key": [55, null, 66, "bad", 77, 1.5, 88]
                        }
                      }
                    },
                    "AIR": {
                      "KnownKeys": {
                        "Synthetic AIR Title": "SYNTHETIC_AIR_KEY"
                      }
                    },
                    "CUSTOM/SYNTHETIC": {
                      "RawKey": { "$b64": "AQIDBA==" },
                      "Map": { "alpha": "one", "beta": "two" }
                    }
                  }
                }
                """);

            var pack = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonProperty p in doc.RootElement.EnumerateObject())
                pack[p.Name] = p.Value.Clone();

            ExternalSchemeOverlay.ApplyPacks([pack]);

            // DPK KnownSchemes array concatenates built-in + external entries.
            Assert.Equal(builtInDpkCount + 1, Wave6Schemes.GetObjectValues("DPK", "KnownSchemes").Count);

            // PP/ILLUSION replaces numeric Key array for existing game and adds new game.
            Assert.True(Wave6Schemes.TryGetScheme("PP/ILLUSION", out var mergedPp));
            var knownPp = mergedPp.GetProperty("KnownKeys");
            Assert.Equal(new uint[] { 11, 22, 33, 44 }, Wave6Schemes.GetUInt32Array(knownPp.GetProperty(existingPpGame).GetProperty("Key")));
            Assert.Equal(new uint[] { 55, 66, 77, 88 }, Wave6Schemes.GetUInt32Array(knownPp.GetProperty("Synthetic PP Title").GetProperty("Key")));

            // GetStringValues / GetStringMap / GetBytesProperty reflect external additions.
            var airKeys = Wave6Schemes.GetStringValues("AIR", "KnownKeys");
            Assert.Equal(builtInAirCount + 1, airKeys.Count);
            Assert.Contains("SYNTHETIC_AIR_KEY", airKeys);

            var customMap = Wave6Schemes.GetStringMap("CUSTOM/SYNTHETIC", "Map");
            Assert.Equal("one", customMap["alpha"]);
            Assert.Equal("two", customMap["beta"]);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, Wave6Schemes.GetBytesProperty("CUSTOM/SYNTHETIC", "RawKey"));

            // Clear restores built-in state cleanly.
            ExternalSchemeOverlay.Clear();
            Assert.Equal(builtInDpkCount, Wave6Schemes.GetObjectValues("DPK", "KnownSchemes").Count);
            Assert.Equal(builtInAirCount, Wave6Schemes.GetStringValues("AIR", "KnownKeys").Count);
            Assert.False(Wave6Schemes.TryGetScheme("CUSTOM/SYNTHETIC", out _));
        }
        finally
        {
            ExternalSchemeOverlay.Clear();
        }
    }

    private static string Pack(string id, string version = "1") =>
        JsonSerializer.Serialize(new { schemaVersion = 1, packId = id, name = id, version });

    private static UserKeyOverride Personal(string id) =>
        new(id, id, "example", id, new Dictionary<string, string> { ["key"] = "value" });

    [Theory]
    [InlineData("{broken")]
    [InlineData("null")]
    [InlineData("{}")]
    public async Task CorruptPersonalFileIsIsolatedAndBackedUpOnlyOnce(string contents)
    {
        using var ws = new TempWorkspace();
        ws.WriteFile("schemes.user.json", contents);
        byte[] original = File.ReadAllBytes(ws.UserOverridesPath);
        ws.WriteFile("scheme-packs/valid.json", Pack("valid"));
        ws.WriteFile("scheme-packs/broken.json", "{");
        using var catalog = ws.CreateCatalog();
        ISchemeCatalogHealth health = catalog;
        await catalog.ReloadAsync();
        Assert.Equal("kirikiri.xp3", Assert.Single(catalog.GetBuiltInSchemes()).SchemeId);
        Assert.Empty(catalog.PersonalUserOverrides);
        Assert.Equal("valid", Assert.Single(catalog.GetInstalledPacks()).PackId);
        Assert.Equal("broken.json", Assert.Single(catalog.GetSkippedPacks()).FileName);
        Assert.False(string.IsNullOrWhiteSpace(health.UserOverridesLoadError));
        string backup = Assert.IsType<string>(health.CorruptUserOverridesBackupPath);
        Assert.Matches(@"^schemes\.user\.json\.corrupt-\d{14}-[a-f0-9]{6}\.bak$", Path.GetFileName(backup));
        Assert.Equal(original, File.ReadAllBytes(backup));
        AssertPrivateFile(backup);
        await catalog.ReloadAsync();
        catalog.ReloadPacks();
        Assert.Equal(backup, health.CorruptUserOverridesBackupPath);
        using var restarted = ws.CreateCatalog();
        await restarted.ReloadAsync();
        Assert.Equal(backup, restarted.CorruptUserOverridesBackupPath);
        Assert.Equal(backup, Assert.Single(Directory.GetFiles(ws.Root, "*.corrupt-*.bak")));
        Assert.Equal(original, File.ReadAllBytes(ws.UserOverridesPath));
    }

    [Fact]
    public async Task CorruptionWithSameSizeAndTimestampStillPreservesDistinctBytes()
    {
        using var ws = new TempWorkspace();
        using var catalog = ws.CreateCatalog();
        File.WriteAllText(ws.UserOverridesPath, "bad1");
        DateTime modified = File.GetLastWriteTimeUtc(ws.UserOverridesPath);
        await catalog.ReloadAsync();
        string first = Assert.IsType<string>(catalog.CorruptUserOverridesBackupPath);
        File.WriteAllText(ws.UserOverridesPath, "bad2");
        File.SetLastWriteTimeUtc(ws.UserOverridesPath, modified);
        await catalog.ReloadAsync();
        string second = Assert.IsType<string>(catalog.CorruptUserOverridesBackupPath);
        Assert.Equal("bad1", File.ReadAllText(first));
        Assert.Equal("bad2", File.ReadAllText(second));
    }

    [Fact]
    public async Task MutationsRecheckDiskRefuseCorruptionAndRecoverAfterRepair()
    {
        using var ws = new TempWorkspace();
        using var catalog = ws.CreateCatalog();
        await catalog.SaveUserOverrideAsync(Personal("first"));
        string incoming = ws.WriteFile("import.json", """[{"engineId":"example","id":"extra","parameters":{"a":"b"}}]""");
        byte[] original = [0xff, 0x00, 0x7b];
        File.WriteAllBytes(ws.UserOverridesPath, original);
        var save = await Assert.ThrowsAsync<InvalidDataException>(() => catalog.SaveUserOverrideAsync(Personal("second")).AsTask());
        string backup = Assert.IsType<string>(catalog.CorruptUserOverridesBackupPath);
        Assert.Contains(backup, save.Message);
        Assert.NotNull(catalog.UserOverridesLoadError);
        Assert.Empty(catalog.PersonalUserOverrides);
        var remove = await Assert.ThrowsAsync<InvalidDataException>(() => catalog.RemoveUserOverrideAsync("first").AsTask());
        Assert.Contains(backup, remove.Message);
        var result = await catalog.ImportUserOverridesAsync(incoming);
        Assert.Equal(DiagnosticCode.MalformedData, result.Error?.Code);
        Assert.Contains(backup, result.Error!.Message);
        Assert.Equal(original, File.ReadAllBytes(ws.UserOverridesPath));
        Assert.Equal(original, File.ReadAllBytes(Assert.Single(Directory.GetFiles(ws.Root, "*.corrupt-*.bak"))));
        File.WriteAllText(ws.UserOverridesPath, "[]");
        Assert.True((await catalog.ImportUserOverridesAsync(incoming)).IsSuccess);
        Assert.Equal("extra", Assert.Single(catalog.PersonalUserOverrides).Id);
        Assert.Null(catalog.UserOverridesLoadError);
        Assert.Null(catalog.CorruptUserOverridesBackupPath);
    }

    [Fact]
    public async Task ConcurrentCatalogsMergeEditsOnDisk()
    {
        using var ws = new TempWorkspace();
        using var first = ws.CreateCatalog();
        using var second = ws.CreateCatalog();
        await Task.WhenAll(
            Task.Run(() => first.SaveUserOverrideAsync(Personal("one")).AsTask()),
            Task.Run(() => second.SaveUserOverrideAsync(Personal("two")).AsTask()));
        AssertPrivateFile(ws.UserOverridesPath);
        using var reader = ws.CreateCatalog();
        await reader.ReloadAsync();
        Assert.Equal(new[] { "one", "two" }, reader.PersonalUserOverrides.Select(x => x.Id).Order());
        await first.SaveUserOverrideAsync(Personal("three"));
        await second.RemoveUserOverrideAsync("two");
        await reader.ReloadAsync();
        Assert.Equal(new[] { "one", "three" }, reader.PersonalUserOverrides.Select(x => x.Id).Order());
        Assert.Empty(Directory.GetFiles(ws.Root, "*.tmp"));
    }

    private static void AssertPrivateFile(string path)
    {
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [Fact]
    public async Task WaitingPersonalWriterCanCancelWithoutReplacingTheLock()
    {
        using var ws = new TempWorkspace();
        using var catalog = ws.CreateCatalog();
        string path = Path.Combine(ws.Root, ".schemes.user.lock");
        using var lease = File.Open(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            catalog.SaveUserOverrideAsync(Personal("one"), timeout.Token).AsTask());
        Assert.True(File.Exists(path));
        Assert.False(File.Exists(ws.UserOverridesPath));
    }

    [Theory]
    [InlineData("""{"$b64":"***"}""")]
    [InlineData("""{"$b64":null}""")]
    [InlineData("""{"$b64":[1,2,3]}""")]
    [InlineData("""{"keyBytes":[1,256]}""")]
    [InlineData("""{"bytes":[true]}""")]
    public void ImportRejectsMalformedNestedBytePayload(string payload)
    {
        using var ws = new TempWorkspace();
        using var catalog = ws.CreateCatalog();
        string source = ws.WriteFile("bad.json", Pack("bad")[..^1] +
            ""","engineSchemes":{"Schemes":{"TEST":{"nested":[""" + payload + "]}}}}");
        Assert.Equal(DiagnosticCode.MalformedData, catalog.ImportPack(source).Error?.Code);
        Assert.Empty(catalog.GetInstalledPacks());
    }

    [Fact]
    public async Task PackDiagnosticsAndProvenanceFollowChanges()
    {
        using var ws = new TempWorkspace();
        ws.WriteFile("scheme-packs/broken.json", "}");
        string oversized = ws.WriteFile(Path.Combine("scheme-packs", "large.JSON"), "");
        using (var fs = File.OpenWrite(oversized)) fs.SetLength(JsonSchemePackStore.MaxPackBytes + 1);
        using var catalog = ws.CreateCatalog();
        await catalog.ReloadAsync();
        ISchemePackCatalog packs = catalog;
        Assert.Collection(packs.GetSkippedPacks(),
            bad => { Assert.Equal("broken.json", bad.FileName); Assert.Equal(DiagnosticCode.MalformedData, bad.Code); },
            large => { Assert.Equal(oversized, large.FilePath); Assert.Equal(DiagnosticCode.ResourceLimitExceeded, large.Code); });
        string source = ws.WriteFile("test.json", """
            {"schemaVersion":1,"name":"Example Pack","packId":"example","version":"1",
             "engineSchemes":{"TEST":{"nested":[{"$b64":"AQID"},{"bytes":[1,255],"words":[65536]}]}},
             "overrides":[{"id":"shared","engineId":"sample","parameters":{"test":"a"}}]}
            """);
        var imported = catalog.ImportPack(source);
        Assert.True(imported.IsSuccess, imported.Error?.Message);
        AssertPrivateFile(imported.Value.Summary.FilePath);
        ISchemeOverrideSources sources = catalog;
        var entry = Assert.Single(sources.PackProvidedOverrideEntries);
        Assert.Equal("example", entry.PackId);
        Assert.Equal("Example Pack", entry.PackName);
        Assert.Equal("shared", entry.Override.Id);
        await catalog.SaveUserOverrideAsync(Personal("SHARED"));
        Assert.Empty(sources.PackProvidedOverrideEntries);
        Assert.Equal("SHARED", Assert.Single(catalog.UserOverrides).Id);
        await catalog.RemoveUserOverrideAsync("shared");
        Assert.Equal(entry, Assert.Single(sources.PackProvidedOverrideEntries));
        Assert.Equal(2, packs.GetSkippedPacks().Count);
        Assert.True(catalog.RemovePack("broken").Value);
        Assert.Equal(oversized, Assert.Single(packs.GetSkippedPacks()).FilePath);
    }

    [Fact]
    public void BadOverlayKeepsBuiltInArchiveReadableAndAcceptsNextGeneration()
    {
        using var ws = new TempWorkspace();
        ExternalSchemeOverlay.Clear();
        static bool MatchesAt(int offset)
        {
            // One directory with a single one-byte entry.
            byte[] data = new byte[offset + 25];
            data[offset] = data[offset + 4] = data[offset + 12] = data[offset + 20] = 1;
            data[offset + 8] = (byte)(offset + 24);
            using var source = new MemoryBinarySource(data);
            return SeraphimArchPacArchive.MatchesKnownScheme(source, ResourceLimits.Default);
        }

        static void Apply(object offset) => ExternalSchemeOverlay.ApplyPacks([new Dictionary<string, JsonElement>
        {
            ["SERAPH/ARCH"] = JsonSerializer.SerializeToElement(new
            {
                KnownSchemes = new { Example = new { IndexOffset = offset } }
            })
        }]);

        Assert.True(MatchesAt(0));
        Assert.False(MatchesAt(8));
        Apply("bad");
        Assert.True(MatchesAt(0));
        Assert.True(MatchesAt(0));
        Assert.Equal(1, ExternalSchemeOverlay.ActiveTagCount);
        Apply(8);
        Assert.True(MatchesAt(8));
    }

    [Fact]
    public void ByteReaderSkipsMalformedEntriesWithoutTruncation()
    {
        using var ws = new TempWorkspace();
        using var doc = JsonDocument.Parse("""
            {"KnownKeys":[{"$b64":"!"},"!",[256],[-1],[null],[1.5],[1,255],{"$b64":"AQID"}]}
            """);
        ExternalSchemeOverlay.ApplyPacks([new Dictionary<string, JsonElement> { ["TEST"] = doc.RootElement }]);
        Assert.Collection(ActgsShared.LoadKnownKeys("TEST"),
            first => Assert.Equal(new byte[] { 1, 255 }, first),
            second => Assert.Equal(new byte[] { 1, 2, 3 }, second));
    }

    private sealed class ThrowingProbe(Exception error) : IArchiveFormat
    {
        public string FormatId => "throwing";
        public string DisplayName => FormatId;
        public string EngineFamily => "test";
        public IReadOnlyList<string> KnownExtensions => [];
        public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits) => throw error;
        public ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
            => throw new NotSupportedException();
    }

    [Fact]
    public void RegistryPropagatesProbeCancellationAndMemoryFailure()
    {
        using var source = new MemoryBinarySource(new byte[] { 1 });
        foreach (var error in new Exception[] { new OperationCanceledException(), new OutOfMemoryException() })
        {
            var registry = new FormatRegistry().AddArchiveFormat(new ThrowingProbe(error));
            Assert.Same(error, Record.Exception(() => registry.ProbeAll("test.bin", source, ResourceLimits.Default)));
        }
    }

    [Fact]
    public void CaseOnlyOverwriteCleansEveryPhysicalDuplicateAndReportsBothVersions()
    {
        using var ws = new TempWorkspace();
        using var catalog = ws.CreateCatalog();
        var original = ws.WriteFile("old.json", Pack("ALPHA"));
        var update = ws.WriteFile("new.json", Pack("alpha", "2"));
        var first = catalog.ImportPack(original);
        Assert.True(first.IsSuccess);
        Assert.Equal(DiagnosticCode.CollisionDetected, catalog.ImportPack(update, false, out var collision).Error?.Code);
        Assert.Equal("1", collision!.Installed.Version);
        Assert.Equal("2", collision.Incoming.Version);
        Assert.True(catalog.ImportPack(update, true).IsSuccess);
        Assert.Equal(first.Value.Summary.FilePath, Assert.Single(catalog.GetInstalledPacks()).FilePath);

        ws.WriteFile("scheme-packs/alpha.json", Pack("ALPHA"));
        ws.WriteFile("scheme-packs/renamed.JSON", Pack("Alpha"));
        Assert.True(catalog.ImportPack(update, true).IsSuccess);
        catalog.ReloadPacks();
        Assert.Equal("2", Assert.Single(catalog.GetInstalledPacks()).Version);
        Assert.Single(Directory.GetFiles(ws.PacksDirectory), p => p.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
        ws.WriteFile("scheme-packs/other.json", Pack("AlPhA"));
        Assert.True(catalog.RemovePack("ALPHA").Value);
        catalog.ReloadPacks();
        Assert.Empty(catalog.GetInstalledPacks());
        Assert.DoesNotContain(Directory.GetFiles(ws.PacksDirectory), p => p.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void FailedDuplicateCleanupReportsCommittedPathAndRefreshesCatalog()
    {
        if (!OperatingSystem.IsWindows()) return; // Unix permits unlinking an open file.
        using var ws = new TempWorkspace();
        using var catalog = ws.CreateCatalog();
        string duplicate = ws.WriteFile("scheme-packs/a.json", Pack("example"));
        string target = ws.WriteFile(Path.Combine("scheme-packs", "z.json"), Pack("example"));
        using var lease = File.OpenRead(duplicate);
        var result = catalog.ImportPack(ws.WriteFile("update.json", Pack("example", "2")), true);
        Assert.Equal(DiagnosticCode.IoError, result.Error?.Code);
        Assert.Equal(target, result.Error!.Source);
        Assert.Contains(target, result.Error.Message);
        Assert.Equal("2", Assert.Single(catalog.GetInstalledPacks()).Version);
        Assert.True(File.Exists(duplicate));
        Assert.Empty(Directory.GetFiles(ws.PacksDirectory, "*.tmp"));
    }

    [Fact]
    public void ValidForeignPackAtCanonicalPathIsNeverOverwrittenOrDeleted()
    {
        using var ws = new TempWorkspace();
        using var catalog = ws.CreateCatalog();
        var foreign = ws.WriteFile("scheme-packs/taken.json", Pack("other"));
        var update = ws.WriteFile("incoming.json", Pack("taken"));
        Assert.Equal(DiagnosticCode.CollisionDetected, catalog.ImportPack(update, true).Error?.Code);
        Assert.False(catalog.RemovePack("taken").Value);
        Assert.Equal(Pack("other"), File.ReadAllText(foreign));
        Assert.True(catalog.RemovePack("other").Value);
    }

    [Fact]
    public void WaitingWriterCanCancelWithoutTouchingExistingPack()
    {
        using var ws = new TempWorkspace();
        var store = new JsonSchemePackStore(ws.Root);
        var source = ws.WriteFile("incoming.json", Pack("test"));
        Assert.True(store.ImportPack(source).IsSuccess);
        using var lease = File.Open(Path.Combine(ws.PacksDirectory, ".store.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        Assert.Throws<OperationCanceledException>(() => store.RemovePack("test", cancellation.Token));
        Assert.Equal("test", Assert.Single(store.GetInstalledPacks()).PackId);
    }

    [Theory]
    [InlineData("\"PackID\":\"second\"")]
    [InlineData("\"overrides\":[{\"engineId\":\"id\",\"parameters\":{\" Key \":\"a\",\"key\":\"b\"}}]")]
    [InlineData("\"engineSchemes\":{\"ABC\":{},\" abc \":{}}")]
    [InlineData("\"engineSchemes\":{\"Schemes\":{\"Foo\":{}},\" foo \":{}}")]
    [InlineData("\"engineSchemes\":{\"Schemes\":{\"Foo\":{},\" foo \":{}}}")]
    [InlineData("\"engineSchemes\":{\"Tag\":{\"Keys\":{},\"KEYS\":{}}}")]
    public async Task AmbiguousPropertiesAreRejectedAndIsolatedOnStartup(string property)
    {
        using var ws = new TempWorkspace();
        string bad = ws.WriteFile("scheme-packs/a.json", Pack("bad")[..^1] + "," + property + "}");
        ws.WriteFile("scheme-packs/b.json", Pack("good"));
        using var catalog = ws.CreateCatalog();
        Assert.Equal(DiagnosticCode.MalformedData, catalog.ImportPack(bad).Error?.Code);
        await catalog.ReloadAsync();
        Assert.Equal("good", Assert.Single(catalog.GetInstalledPacks()).PackId);
    }

    [Fact]
    public async Task ConcurrentNonOverwriteImportsHaveOneWinner()
    {
        using var ws = new TempWorkspace();
        var paths = Enumerable.Range(0, 8).Select(i =>
            ws.WriteFile($"{i}.json", Pack(i % 2 == 0 ? "a" : "A", i.ToString()))).ToArray();
        var results = await Task.WhenAll(paths.Select(path =>
            Task.Run(() => new JsonSchemePackStore(ws.Root).ImportPack(path))));
        var winner = Assert.Single(results, x => x.IsSuccess);
        Assert.All(results.Where(x => !x.IsSuccess), x => Assert.Equal(DiagnosticCode.CollisionDetected, x.Error?.Code));
        Assert.Equal(winner.Value.Summary, Assert.Single(new JsonSchemePackStore(ws.Root).GetInstalledPacks()));
        Assert.Empty(Directory.GetFiles(ws.PacksDirectory, "*.tmp"));
    }

    [Fact]
    public async Task LinkedRootAndAncestorAreRejectedForLoadCommitAndRemoval()
    {
        using var ws = new TempWorkspace();
        var source = ws.WriteFile("source.json", Pack("outside"));
        string outside = Directory.CreateDirectory(Path.Combine(ws.Root, "outside")).FullName;
        var original = ws.WriteFile("outside/outside.json", Pack("outside"));
        if (OperatingSystem.IsWindows()) await CreateJunctionAsync(ws.PacksDirectory, outside);
        else Directory.CreateSymbolicLink(ws.PacksDirectory, outside);

        try
        {
            using var catalog = ws.CreateCatalog();
            await catalog.ReloadAsync();
            Assert.Empty(catalog.GetInstalledPacks());
            Assert.Equal(DiagnosticCode.PathValidationFailed, catalog.ImportPack(source, true).Error?.Code);
            Assert.Equal(DiagnosticCode.PathValidationFailed, catalog.RemovePack("outside").Error?.Code);
            var nested = new JsonSchemePackStore(Path.Combine(ws.PacksDirectory, "child"));
            Assert.Equal(DiagnosticCode.PathValidationFailed, nested.ImportPack(source).Error?.Code);
            Assert.False(Directory.Exists(Path.Combine(outside, "child")));
            Assert.True(File.Exists(original));
        }
        finally { Directory.Delete(ws.PacksDirectory); }
    }

    private static async Task CreateJunctionAsync(string link, string target)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe")
        {
            Arguments = $"/c mklink /J \"{link}\" \"{target}\"",
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
    }

    [Fact]
    public async Task LinkedPackCannotBeReadReplacedOrDeleted()
    {
        using var ws = new TempWorkspace();
        Directory.CreateDirectory(ws.PacksDirectory);
        string target = ws.WriteFile("outside.json", Pack("linked"));
        string link = Path.Combine(ws.PacksDirectory, "linked.json");
        try { File.CreateSymbolicLink(link, target); }
        catch (Exception ex) when (OperatingSystem.IsWindows() &&
            (ex is UnauthorizedAccessException || (ex is IOException && (ex.HResult & 0xffff) == 1314)))
        {
            // Windows without symlink privileges still supports a reparse point at the pack path.
            await CreateJunctionAsync(link, Directory.CreateDirectory(Path.Combine(ws.Root, "outside")).FullName);
        }
        using var catalog = ws.CreateCatalog();
        catalog.ReloadPacks();
        Assert.Empty(catalog.GetInstalledPacks());
        Assert.Equal(DiagnosticCode.PathValidationFailed, catalog.ImportPack(link).Error?.Code);
        Assert.Equal(DiagnosticCode.PathValidationFailed, catalog.ImportPack(target, true).Error?.Code);
        Assert.Equal(DiagnosticCode.PathValidationFailed, catalog.RemovePack("linked").Error?.Code);
        Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint));
        Assert.True(File.Exists(target));
    }

    [Fact]
    public void InstalledBudgetAllowsReplacementButRejectsAdditionalPack()
    {
        using var ws = new TempWorkspace();
        for (int i = 0; i < JsonSchemePackStore.MaxInstalledBytes / JsonSchemePackStore.MaxPackBytes; i++)
        {
            string id = $"p{i}";
            Directory.CreateDirectory(ws.PacksDirectory);
            File.WriteAllText(Path.Combine(ws.PacksDirectory, id + ".json"), Pack(id).PadRight((int)JsonSchemePackStore.MaxPackBytes));
        }
        var store = new JsonSchemePackStore(ws.Root);
        using (var catalog = ws.CreateCatalog())
        {
            string overflow = ws.WriteFile("scheme-packs/z.json", Pack("overflow"));
            catalog.ReloadPacks();
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, Assert.Single(catalog.GetSkippedPacks()).Code);
            File.Delete(overflow);
        }
        string extra = ws.WriteFile("extra.json", Pack("extra"));
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, store.ImportPack(extra).Error?.Code);
        Assert.True(store.ImportPack(ws.WriteFile("update.json", Pack("p0", "2")), true).IsSuccess);
        Assert.True(store.ImportPack(extra).IsSuccess);
    }

    [Fact]
    public void CatalogMergeSkipsDualMatchesAndRemovesStaleIndexEntries()
    {
        using var ws = new TempWorkspace();
        var entries = new[] { ("a", "x"), ("b", "y"), ("A", "Y"), ("a", "z"), ("c", "x") };
        string path = ws.WriteFile("catalog.json", JsonSerializer.Serialize(new
        {
            schemaVersion = 1, packId = "test", name = "test", version = "1",
            catalogSchemes = entries.Select(x => new { schemeId = x.Item1, formatId = x.Item2, displayName = x.Item1 })
        }));
        using var catalog = ws.CreateCatalog();
        Assert.True(catalog.ImportPack(path).IsSuccess);
        Assert.Equal(new[] { ("a", "z"), ("b", "y"), ("c", "x") },
            catalog.GetBuiltInSchemes().Select(s => (s.SchemeId, s.FormatId)));
    }

    [Fact]
    public void OwnerGenerationsRejectStaleCallbacksAndRestorePreviousProvider()
    {
        using var ws = new TempWorkspace();
        using var first = ws.CreateCatalog();
        using var second = ws.CreateCatalog();
        var pack = new Dictionary<string, JsonElement> { ["FIRST"] = JsonSerializer.SerializeToElement(new { value = 1 }) };
        ExternalSchemeOverlay.ApplyPacks(first, 2, [pack]);
        long generation = ExternalSchemeOverlay.Generation;
        ExternalSchemeOverlay.ApplyPacks(first, 1, null);
        ExternalSchemeOverlay.ApplyPacks(first, 2, []);
        ExternalSchemeOverlay.ApplyPacks(second.GetInstalledEngineSchemes());
        Assert.Equal(generation, ExternalSchemeOverlay.Generation);
        Assert.True(Wave6Schemes.TryGetScheme("FIRST", out _));

        second.EngineSchemesChanged += ExternalSchemeOverlay.ApplyPacks;
        string file = ws.WriteFile("second.json", """
            {"schemaVersion":1,"packId":"second","name":"Second","version":"1","engineSchemes":{"SECOND":{}}}
            """);
        Assert.True(second.ImportPack(file).IsSuccess);
        var delayed = second.GetInstalledEngineSchemes();
        Assert.True(Wave6Schemes.TryGetScheme("SECOND", out _));
        Assert.False(Wave6Schemes.TryGetScheme("FIRST", out _));
        second.Dispose();
        Assert.True(ExternalSchemeOverlay.Generation > generation);
        ExternalSchemeOverlay.ApplyPacks(delayed);
        Assert.True(Wave6Schemes.TryGetScheme("FIRST", out _));
        Assert.False(Wave6Schemes.TryGetScheme("SECOND", out _));
        first.Dispose();
        Assert.Equal(0, ExternalSchemeOverlay.ActiveTagCount);
    }

    [Fact]
    public void MultipleContributionsMergeInOrderAndKeepOnlyLatestNumericPayload()
    {
        using var ws = new TempWorkspace();
        ExternalSchemeOverlay.ApplyPacks(Enumerable.Range(1, 4).Select(i =>
            new Dictionary<string, JsonElement>
            {
                [i % 2 == 0 ? "custom" : "CUSTOM"] = JsonSerializer.SerializeToElement(new
                {
                    KnownKeys = new[] { i }, payload = new[] { i }, labels = new[] { i.ToString() }
                })
            }).ToArray());
        Assert.True(Wave6Schemes.TryGetScheme("CUSTOM", out var merged));
        Assert.Equal(new[] { 1, 2, 3, 4 }, Wave6Schemes.GetInt32Array(merged.GetProperty("KnownKeys")));
        Assert.Equal(new[] { 4 }, Wave6Schemes.GetInt32Array(merged.GetProperty("payload")));
        Assert.Equal(4, merged.GetProperty("labels").GetArrayLength());
    }

    [Fact]
    public async Task WarmPkzReaderObservesPackImportAndRemoval()
    {
        using var ws = new TempWorkspace();
        using var catalog = ws.CreateCatalog();
        catalog.EngineSchemesChanged += ExternalSchemeOverlay.ApplyPacks;
        var format = new SviuPkzArchive();
        byte[] payload = "fixture"u8.ToArray();
        byte[] key = [89, 92, 79, 91];
        const int dataOffset = 0x14 + 0x2C;
        byte[] archive = new byte[dataOffset + payload.Length];
        "PKZ0"u8.CopyTo(archive);
        BinaryPrimitives.WriteInt32LittleEndian(archive.AsSpan(4), 1);
        "sample.txt"u8.CopyTo(archive.AsSpan(0x14));
        BinaryPrimitives.WriteInt32LittleEndian(archive.AsSpan(0x34), payload.Length);
        payload.CopyTo(archive, dataOffset);
        for (int i = 8; i < archive.Length; i++)
            archive[i] = unchecked((byte)((archive[i] - 0x80) ^ key[i % key.Length]));

        async Task AssertMissingAsync()
        {
            using var source = new MemoryBinarySource(archive);
            var result = await format.OpenAsync("fixture.pkz", source, OperationContext.Default);
            Assert.Equal(DiagnosticCode.KeyRequired, result.Error?.Code);
        }

        await AssertMissingAsync();
        string path = ws.WriteFile("pkz.json", JsonSerializer.Serialize(new
        {
            schemaVersion = 1, packId = "fixture", name = "Fixture", version = "1",
            engineSchemes = new { PKZ = new { KnownSchemes = new { Fixture = key } } }
        }));
        Assert.True(catalog.ImportPack(path).IsSuccess);
        var extracted = await ExtractSingleAsync(format, "fixture.pkz", archive);
        Assert.Equal("sample.txt", extracted.Name);
        Assert.Equal(payload, extracted.Data);
        Assert.True(catalog.RemovePack("fixture").Value);
        await AssertMissingAsync();
    }

    private static async Task<(string Name, byte[] Data)> ExtractSingleAsync(
        IArchiveFormat format,
        string fileName,
        byte[] archive)
    {
        using var source = new MemoryBinarySource(archive);
        var open = await format.OpenAsync(fileName, source, OperationContext.Default);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(OperationContext.Default))
            entries.Add(entry);
        var single = Assert.Single(entries);
        var result = await session.OpenEntrySourceAsync(single.Id, OperationContext.Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        await using var data = result.Value;
        return (single.NormalizedPath, data.ReadBytesAt(0, checked((int)data.Length)));
    }

    private static byte[] BuildSeleneKcap(string entryName, byte[] plain, string passphrase)
    {
        const int headerSize = 8;
        const int stride = 0x54;
        int dataOffset = headerSize + stride;
        byte[] archive = new byte[dataOffset + plain.Length];
        "KCAP"u8.CopyTo(archive);
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(4, 4), 1);

        byte[] nameBytes = Encoding.GetEncoding(932).GetBytes(entryName);
        nameBytes.AsSpan(0, Math.Min(nameBytes.Length, 0x40)).CopyTo(archive.AsSpan(headerSize, 0x40));
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(headerSize + 0x48, 4), (uint)dataOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(headerSize + 0x4C, 4), (uint)plain.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(headerSize + 0x50, 4), 1);

        byte[] table = BuildSeleneKeyTable(passphrase);
        byte[] body = (byte[])plain.Clone();
        for (int i = 0; i < body.Length; i++)
            body[i] ^= table[i & 0xFFFF];
        body.CopyTo(archive, dataOffset);
        return archive;
    }

    private static byte[] BuildSeleneKeyTable(string passphrase)
    {
        byte[] passBytes = Encoding.GetEncoding(932).GetBytes(passphrase);
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in passBytes)
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        int seed = unchecked((int)~crc);

        int[] state = new int[624];
        state[0] = seed;
        for (int i = 1; i < 624; i++)
            state[i] = unchecked(i + 0x6C078965 * (state[i - 1] ^ (state[i - 1] >> 30)));
        int pos = 624;
        int Next()
        {
            if (pos >= 624)
            {
                const int matrixA = unchecked((int)0x9908B0DF);
                int i;
                for (i = 0; i < 624 - 397; i++)
                {
                    int x = state[i] ^ state[i + 1];
                    state[i] = state[i + 397] ^ (((state[i] ^ x) & 1) != 0 ? matrixA : 0) ^ ((state[i] ^ (x & 0x7FFFFFFF)) >> 1);
                }
                for (; i < 623; i++)
                {
                    int x = state[i] ^ state[i + 1];
                    state[i] = state[i + 397 - 624] ^ (((state[i] ^ x) & 1) != 0 ? matrixA : 0) ^ ((state[i] ^ (x & 0x7FFFFFFF)) >> 1);
                }
                int z = state[623] ^ ((state[0] ^ state[623]) & 0x7FFFFFFF);
                state[623] = state[396] ^ (z >> 1) ^ ((z & 1) != 0 ? matrixA : 0);
                pos = 0;
            }
            int y = state[pos++];
            y ^= y >> 11;
            y ^= (y << 7) & unchecked((int)0x9D2C5680);
            y ^= (y << 15) & unchecked((int)0xEFC60000);
            y ^= y >> 18;
            return y;
        }

        byte[] table = new byte[0x10000];
        for (int i = 0; i < table.Length; i++)
            table[i] = (byte)(passphrase[i % passphrase.Length] ^ (Next() >> 16));
        return table;
    }
}
