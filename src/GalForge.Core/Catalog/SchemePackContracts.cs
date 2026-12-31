using System.Text.Json;
using GalForge.Core.Operations;

namespace GalForge.Core.Catalog;

public sealed record SchemePackDocument(
    int SchemaVersion,
    string PackId,
    string Name,
    string Version,
    string? Author = null,
    string? UpdatedAt = null,
    string? Description = null,
    IReadOnlyList<SchemeCatalogEntry>? CatalogSchemes = null,
    IReadOnlyList<UserKeyOverride>? Overrides = null,
    IReadOnlyDictionary<string, JsonElement>? EngineSchemes = null);

public sealed record SchemePackSummary(
    string PackId,
    string Name,
    string Version,
    string? Author,
    string? UpdatedAt,
    string? Description,
    int CatalogSchemeCount,
    int OverrideCount,
    int EngineSchemeCount,
    string FilePath,
    long FileBytes);

public sealed record SchemePackImportResult(
    SchemePackSummary Summary,
    bool ReplacedExisting);

public sealed record SchemePackCollision(SchemePackSummary Installed, SchemePackSummary Incoming);

public sealed record SkippedSchemePack(string FilePath, string FileName, DiagnosticCode Code, string Reason);

public sealed record PackOverrideEntry(UserKeyOverride Override, string PackId, string PackName);

public interface ISchemeCatalogHealth
{
    string? UserOverridesLoadError { get; }
    string? CorruptUserOverridesBackupPath { get; }
}

public interface ISchemeOverrideSources
{
    IReadOnlyList<UserKeyOverride> PersonalUserOverrides { get; }
    IReadOnlyList<UserKeyOverride> PackProvidedOverrides { get; }
    IReadOnlyList<PackOverrideEntry> PackProvidedOverrideEntries => [];
}

public interface ISchemePackCatalog
{
    IReadOnlyList<SchemePackSummary> GetInstalledPacks();
    IReadOnlyList<SkippedSchemePack> GetSkippedPacks() => [];
    IReadOnlyList<IReadOnlyDictionary<string, JsonElement>> GetInstalledEngineSchemes();
    Result<SchemePackImportResult> ImportPack(string filePath, bool overwrite = false);
    Result<SchemePackImportResult> ImportPack(string filePath, bool overwrite, out SchemePackCollision? collision)
    {
        collision = null;
        return ImportPack(filePath, overwrite);
    }
    Result<bool> RemovePack(string packId);
    void ReloadPacks();
    event Action<IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>>? EngineSchemesChanged;
}
