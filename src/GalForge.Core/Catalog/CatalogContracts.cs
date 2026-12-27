using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;

namespace GalForge.Core.Catalog;

public enum EngineSupportStatus
{
    Supported = 0,
    PartiallySupported = 1,
    ProtectedResource = 2,
    UnsupportedVariant = 3,
    Unknown = 4
}

public sealed record EngineInspectionItem(
    string EngineFamily,
    string FormatId,
    EngineSupportStatus Status,
    double Confidence,
    IReadOnlyList<string> SamplePaths,
    IReadOnlyList<string> Evidence,
    ProtectionRequirement? Requirement = null);

public sealed record GameInspectionReport(
    string RootPath,
    DateTimeOffset InspectedAt,
    int FilesScanned,
    IReadOnlyList<EngineInspectionItem> DetectedEngines,
    IReadOnlyList<string> SpriteMetadataPaths,
    IReadOnlyList<DiagnosticMessage> Diagnostics);

public interface IEngineDetector
{
    ValueTask<Result<GameInspectionReport>> InspectDirectoryAsync(
        string directoryPath,
        OperationContext context);
}

public sealed record SchemeCatalogEntry(
    string SchemeId,
    string EngineFamily,
    string FormatId,
    string DisplayName,
    EngineSupportStatus DefaultStatus,
    IReadOnlyList<string> Extensions,
    IReadOnlyList<ProtectionParameterSpec> Parameters,
    string? Notes = null,
    string? Provenance = null,
    string? KeyGuide = null);

public sealed record SchemeCatalogDocument(
    int SchemaVersion,
    string UpdatedAt,
    IReadOnlyList<SchemeCatalogEntry> Schemes);

public sealed record UserKeyOverride(
    string Id,
    string Label,
    string EngineId,
    string? MatchGameFolder = null,
    Dictionary<string, string>? Parameters = null,
    bool ExactFolderMatch = false);

public static class GameFolderName
{
    public static string? FromPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string trimmed = path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.Length == 0) return null;

        try
        {
            string full = Path.GetFullPath(trimmed);
            string target = File.Exists(full)
                ? Path.GetDirectoryName(full) ?? full
                : full;
            string leaf = Path.GetFileName(target);
            return string.IsNullOrEmpty(leaf) ? target : leaf;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or ArgumentException or NotSupportedException
                                       or System.Security.SecurityException)
        {
            return null;
        }
    }
}

public interface ISchemeCatalog
{
    SchemeCatalogDocument BuiltIn { get; }
    IReadOnlyList<UserKeyOverride> UserOverrides { get; }
    ValueTask ReloadAsync(CancellationToken cancellationToken = default);
    ValueTask SaveUserOverrideAsync(UserKeyOverride keyOverride, CancellationToken cancellationToken = default);
    ValueTask RemoveUserOverrideAsync(string overrideId, CancellationToken cancellationToken = default);
    ValueTask<Result<int>> ImportUserOverridesAsync(string jsonFilePath, CancellationToken cancellationToken = default);
    ValueTask<Result<int>> ExportUserOverridesAsync(string outputJsonPath, CancellationToken cancellationToken = default);
    IKeyMaterialProvider BuildKeyProvider(string? gameFolderPath = null, IKeyMaterialProvider? extraKeys = null);
}

public interface IExtractionService
{
    Result<string> ValidateDestinationPath(string outputRoot, string relativePath);

    IReadOnlyList<string> DetectCollisions(string outputRoot, IEnumerable<string> relativePaths);

    ValueTask<Result<string>> WriteStreamAtomicAsync(
        string outputRoot,
        string relativePath,
        Stream source,
        OperationContext context,
        bool overwrite = true);

    ValueTask<Result<string>> WriteBytesAtomicAsync(
        string outputRoot,
        string relativePath,
        ReadOnlyMemory<byte> data,
        OperationContext context,
        bool overwrite = true);
}

public sealed record ExternalToolConfig(
    string ToolId,
    string DisplayName,
    bool Enabled,
    string? ExecutablePath,
    string? ArgumentsTemplate,
    int TimeoutSeconds = 60,
    string? Notes = null);

public sealed record ExternalToolExecutionResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    IReadOnlyList<string> OutputFiles);

public interface IExternalToolRunner
{
    ValueTask<Result<ExternalToolExecutionResult>> RunAsync(
        ExternalToolConfig config,
        string inputPath,
        string outputDirectory,
        OperationContext context);
}
