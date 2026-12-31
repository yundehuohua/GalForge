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

public interface ISchemePackCatalog
{
    IReadOnlyList<SchemePackSummary> GetInstalledPacks();
    IReadOnlyList<IReadOnlyDictionary<string, JsonElement>> GetInstalledEngineSchemes();
    Result<SchemePackImportResult> ImportPack(string filePath, bool overwrite = false);
    Result<bool> RemovePack(string packId);
    void ReloadPacks();
    event Action<IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>>? EngineSchemesChanged;
}
