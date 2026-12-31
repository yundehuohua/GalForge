using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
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

        var catalog = ws.CreateCatalog();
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

        var catalog = ws.CreateCatalog();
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

        var catalog = ws.CreateCatalog();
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

        var catalog = ws.CreateCatalog();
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

        var catalog = ws.CreateCatalog();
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

        var catalog = ws.CreateCatalog();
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

        var catalog = ws.CreateCatalog();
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

        var catalog = ws.CreateCatalog();
        catalog.EngineSchemesChanged += schemes =>
        {
            if (schemes.Count == 0) ExternalSchemeOverlay.Clear();
            else ExternalSchemeOverlay.ApplyPacks(schemes);
        };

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
                          "Key": [55, 66, 77, 88]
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
