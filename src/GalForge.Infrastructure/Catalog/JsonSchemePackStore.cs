using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using GalForge.Core.Catalog;
using GalForge.Core.Operations;
using GalForge.Infrastructure.IO;

namespace GalForge.Infrastructure.Catalog;

public sealed partial class JsonSchemePackStore
{
    public const long MaxPackBytes = 4L * 1024 * 1024;
    public const int SupportedSchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        MaxDepth = 32,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private readonly object _ioLock = new();

    public string PacksDirectory { get; }

    public JsonSchemePackStore(string? baseDirectory = null)
    {
        string root = string.IsNullOrWhiteSpace(baseDirectory) ? GalForgePaths.UserDataDirectory : baseDirectory;
        PacksDirectory = Path.GetFullPath(Path.Combine(root, "scheme-packs"));
    }

    private JsonSchemePackStore(string packsDirectory, bool isDirectPacksDirectory)
    {
        _ = isDirectPacksDirectory;
        PacksDirectory = Path.GetFullPath(packsDirectory);
    }

    public static JsonSchemePackStore FromPacksDirectory(string packsDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packsDirectory);
        return new JsonSchemePackStore(packsDirectory, isDirectPacksDirectory: true);
    }

    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PackIdRegex();

    internal sealed record LoadedSchemePack(SchemePackDocument Document, SchemePackSummary Summary);

    public static bool IsValidPackId(string? packId, out string? reason)
    {
        if (string.IsNullOrWhiteSpace(packId))
        {
            reason = "Pack ID cannot be empty.";
            return false;
        }

        if (packId.Contains('\r') || packId.Contains('\n') ||
            packId.Contains('/') || packId.Contains('\\') ||
            packId.Contains("..", StringComparison.Ordinal) ||
            packId.EndsWith('.'))
        {
            reason = $"Pack ID '{packId}' contains disallowed path characters.";
            return false;
        }

        if (!PackIdRegex().IsMatch(packId))
        {
            reason = $"Pack ID '{packId}' must match ^[a-zA-Z0-9][a-zA-Z0-9._-]{{0,63}}$.";
            return false;
        }

        int dot = packId.IndexOf('.');
        string stem = dot >= 0 ? packId[..dot] : packId;
        if (WindowsReservedNames.Contains(stem))
        {
            reason = $"Pack ID '{packId}' uses a reserved device name.";
            return false;
        }

        reason = null;
        return true;
    }

    internal IReadOnlyList<LoadedSchemePack> LoadAll()
    {
        lock (_ioLock)
        {
            return LoadAllCore();
        }
    }

    public Result<SchemePackImportResult> ImportPack(string filePath, bool overwrite = false)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return Result<SchemePackImportResult>.Fail(DiagnosticCode.IoError, "Scheme pack file path is empty.");
        }

        lock (_ioLock)
        {
            string sourcePath;
            try
            {
                sourcePath = Path.GetFullPath(filePath);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return Result<SchemePackImportResult>.Fail(DiagnosticCode.PathValidationFailed, ex.Message, filePath);
            }

            if (!TryReadAndValidate(sourcePath, out byte[] rawBytes, out SchemePackDocument? doc, out SchemePackSummary? summary, out DiagnosticMessage? error))
            {
                return Result<SchemePackImportResult>.Fail(error!);
            }

            if (!TryResolvePackPath(doc!.PackId, out string targetPath, out string? pathError))
            {
                return Result<SchemePackImportResult>.Fail(DiagnosticCode.PathValidationFailed, pathError!, sourcePath);
            }

            List<string> existingFiles = FindMatchingPackFiles(doc.PackId, targetPath);
            bool replacedExisting = existingFiles.Count > 0;
            if (replacedExisting && !overwrite)
            {
                return Result<SchemePackImportResult>.Fail(
                    DiagnosticCode.CollisionDetected,
                    $"Scheme pack '{doc.PackId}' is already installed. Pass overwrite=true to replace it.",
                    sourcePath);
            }

            string tempPath = targetPath + $".{Guid.NewGuid():N}.tmp";
            try
            {
                Directory.CreateDirectory(PacksDirectory);
                using (var fs = File.Create(tempPath))
                {
                    fs.Write(rawBytes, 0, rawBytes.Length);
                    fs.Flush(flushToDisk: false);
                }

                File.Move(tempPath, targetPath, overwrite: true);
                tempPath = string.Empty;

                foreach (string existing in existingFiles)
                {
                    if (string.Equals(existing, targetPath, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!IsStrictlyInsidePacksDirectory(existing)) continue;
                    if (File.Exists(existing)) File.Delete(existing);
                }

                SchemePackSummary installedSummary = summary! with
                {
                    FilePath = targetPath,
                    FileBytes = rawBytes.LongLength
                };
                return Result<SchemePackImportResult>.Ok(new SchemePackImportResult(installedSummary, replacedExisting));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Result<SchemePackImportResult>.Fail(DiagnosticCode.IoError, ex.Message, sourcePath);
            }
            finally
            {
                if (!string.IsNullOrEmpty(tempPath) && File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }
    }

    public Result<bool> RemovePack(string packId)
    {
        if (!IsValidPackId(packId, out string? reason))
        {
            return Result<bool>.Fail(DiagnosticCode.PathValidationFailed, reason!, packId);
        }

        lock (_ioLock)
        {
            if (!TryResolvePackPath(packId, out string targetPath, out string? pathError))
            {
                return Result<bool>.Fail(DiagnosticCode.PathValidationFailed, pathError!, packId);
            }

            List<string> matches = FindMatchingPackFiles(packId, targetPath);
            if (matches.Count == 0)
            {
                return Result<bool>.Ok(false);
            }

            try
            {
                bool deletedAny = false;
                foreach (string file in matches)
                {
                    if (!IsStrictlyInsidePacksDirectory(file)) continue;
                    if (!File.Exists(file)) continue;
                    File.Delete(file);
                    deletedAny = true;
                }

                return Result<bool>.Ok(deletedAny);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Result<bool>.Fail(DiagnosticCode.IoError, ex.Message, packId);
            }
        }
    }

    private List<LoadedSchemePack> LoadAllCore()
    {
        if (!Directory.Exists(PacksDirectory))
        {
            return [];
        }

        string[] files;
        try
        {
            files = Directory.EnumerateFiles(PacksDirectory, "*.json", SearchOption.TopDirectoryOnly)
                .OrderBy(static p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
                .ThenBy(static p => Path.GetFileName(p), StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        var byId = new Dictionary<string, LoadedSchemePack>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in files)
        {
            if (!IsStrictlyInsidePacksDirectory(file)) continue;
            try
            {
                if (!TryReadAndValidate(file, out _, out SchemePackDocument? doc, out SchemePackSummary? summary, out _))
                {
                    continue;
                }

                byId[doc!.PackId] = new LoadedSchemePack(doc, summary!);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Skip unreadable or corrupt packs so remaining valid packs still load.
            }
        }

        return byId.Values
            .OrderBy(static p => p.Document.PackId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static p => p.Document.PackId, StringComparer.Ordinal)
            .ToList();
    }

    private List<string> FindMatchingPackFiles(string packId, string canonicalTargetPath)
    {
        var matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(canonicalTargetPath) && IsStrictlyInsidePacksDirectory(canonicalTargetPath))
        {
            matches.Add(canonicalTargetPath);
        }

        foreach (LoadedSchemePack loaded in LoadAllCore())
        {
            if (string.Equals(loaded.Document.PackId, packId, StringComparison.OrdinalIgnoreCase) &&
                IsStrictlyInsidePacksDirectory(loaded.Summary.FilePath))
            {
                matches.Add(Path.GetFullPath(loaded.Summary.FilePath));
            }
        }

        return matches.ToList();
    }

    private bool TryResolvePackPath(string packId, out string fullPath, out string? error)
    {
        fullPath = string.Empty;
        if (!IsValidPackId(packId, out error))
        {
            return false;
        }

        string fullPacksDir = Path.GetFullPath(PacksDirectory);
        string candidate = Path.GetFullPath(Path.Combine(fullPacksDir, packId + ".json"));
        if (!IsStrictlyInsideDirectory(candidate, fullPacksDir))
        {
            error = $"Resolved scheme pack path escapes '{fullPacksDir}'.";
            return false;
        }

        fullPath = candidate;
        error = null;
        return true;
    }

    private bool IsStrictlyInsidePacksDirectory(string candidatePath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath)) return false;
        try
        {
            return IsStrictlyInsideDirectory(Path.GetFullPath(candidatePath), Path.GetFullPath(PacksDirectory));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool IsStrictlyInsideDirectory(string fullCandidatePath, string fullDirectoryPath)
    {
        string trimmedDir = fullDirectoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string prefix = trimmedDir + Path.DirectorySeparatorChar;
        if (!fullCandidatePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string? parentDir = Path.GetDirectoryName(fullCandidatePath);
        return parentDir is not null &&
               string.Equals(parentDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), trimmedDir, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryReadAndValidate(
        string filePath,
        out byte[] rawBytes,
        out SchemePackDocument? normalizedDoc,
        out SchemePackSummary? summary,
        out DiagnosticMessage? error)
    {
        rawBytes = [];
        normalizedDoc = null;
        summary = null;
        error = null;

        if (!File.Exists(filePath))
        {
            error = DiagnosticMessage.Error(DiagnosticCode.IoError, $"Scheme pack file does not exist: {filePath}", filePath);
            return false;
        }

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
            if (fs.Length > MaxPackBytes)
            {
                error = DiagnosticMessage.Error(
                    DiagnosticCode.ResourceLimitExceeded,
                    $"Scheme pack exceeds the 4 MiB limit ({fs.Length} bytes).",
                    filePath);
                return false;
            }

            using var ms = new MemoryStream((int)Math.Max(0, fs.Length));
            byte[] buf = new byte[16384];
            long total = 0;
            while (true)
            {
                int remaining = (int)Math.Min(buf.Length, MaxPackBytes - total + 1);
                int read = fs.Read(buf, 0, remaining);
                if (read == 0) break;
                total += read;
                if (total > MaxPackBytes)
                {
                    error = DiagnosticMessage.Error(
                        DiagnosticCode.ResourceLimitExceeded,
                        "Scheme pack exceeded the 4 MiB limit while reading.",
                        filePath);
                    return false;
                }
                ms.Write(buf, 0, read);
            }
            rawBytes = ms.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = DiagnosticMessage.Error(DiagnosticCode.IoError, ex.Message, filePath);
            return false;
        }

        SchemePackDocument? parsed;
        try
        {
            ReadOnlySpan<byte> jsonSpan = rawBytes.Length >= 3 &&
                rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF
                ? rawBytes.AsSpan(3)
                : rawBytes.AsSpan();
            using var jsonDoc = JsonDocument.Parse(jsonSpan.ToArray(), new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
            if (jsonDoc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = DiagnosticMessage.Error(DiagnosticCode.MalformedData, "Scheme pack JSON root must be an object.", filePath);
                return false;
            }

            parsed = JsonSerializer.Deserialize<SchemePackDocument>(jsonSpan, JsonOptions);
        }
        catch (JsonException ex)
        {
            error = DiagnosticMessage.Error(DiagnosticCode.MalformedData, $"Invalid scheme pack JSON: {ex.Message}", filePath);
            return false;
        }

        if (parsed is null)
        {
            error = DiagnosticMessage.Error(DiagnosticCode.MalformedData, "Scheme pack JSON is empty.", filePath);
            return false;
        }

        if (parsed.SchemaVersion != SupportedSchemaVersion)
        {
            error = DiagnosticMessage.Error(
                DiagnosticCode.MalformedData,
                $"Unsupported scheme pack schemaVersion {parsed.SchemaVersion}. Expected {SupportedSchemaVersion}.",
                filePath);
            return false;
        }

        if (!IsValidPackId(parsed.PackId, out string? idReason))
        {
            error = DiagnosticMessage.Error(DiagnosticCode.PathValidationFailed, idReason!, filePath);
            return false;
        }

        if (string.IsNullOrWhiteSpace(parsed.Name))
        {
            error = DiagnosticMessage.Error(DiagnosticCode.MalformedData, "Scheme pack 'name' must be non-empty.", filePath);
            return false;
        }

        if (string.IsNullOrWhiteSpace(parsed.Version))
        {
            error = DiagnosticMessage.Error(DiagnosticCode.MalformedData, "Scheme pack 'version' must be non-empty.", filePath);
            return false;
        }

        var catalogSchemes = new List<SchemeCatalogEntry>();
        if (parsed.CatalogSchemes is not null)
        {
            foreach (SchemeCatalogEntry? entry in parsed.CatalogSchemes)
            {
                if (entry is null ||
                    string.IsNullOrWhiteSpace(entry.SchemeId) ||
                    string.IsNullOrWhiteSpace(entry.FormatId) ||
                    string.IsNullOrWhiteSpace(entry.DisplayName))
                {
                    continue;
                }

                catalogSchemes.Add(entry with
                {
                    SchemeId = entry.SchemeId.Trim(),
                    EngineFamily = entry.EngineFamily?.Trim() ?? string.Empty,
                    FormatId = entry.FormatId.Trim(),
                    DisplayName = entry.DisplayName.Trim(),
                    Extensions = entry.Extensions ?? [],
                    Parameters = entry.Parameters ?? []
                });
            }
        }

        var overrides = new List<UserKeyOverride>();
        if (parsed.Overrides is not null)
        {
            for (int i = 0; i < parsed.Overrides.Count; i++)
            {
                UserKeyOverride? item = parsed.Overrides[i];
                if (item is null || string.IsNullOrWhiteSpace(item.EngineId) || item.Parameters is null)
                {
                    continue;
                }

                var cleanedParams = item.Parameters
                    .Where(static kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    .ToDictionary(static kv => kv.Key.Trim(), static kv => kv.Value.Trim(), StringComparer.OrdinalIgnoreCase);
                if (cleanedParams.Count == 0)
                {
                    continue;
                }

                string id = string.IsNullOrWhiteSpace(item.Id) ? $"pack:{parsed.PackId}:{i}" : item.Id.Trim();
                string label = string.IsNullOrWhiteSpace(item.Label) ? item.EngineId.Trim() : item.Label.Trim();
                string? folder = string.IsNullOrWhiteSpace(item.MatchGameFolder) ? null : item.MatchGameFolder.Trim();
                overrides.Add(new UserKeyOverride(id, label, item.EngineId.Trim(), folder, cleanedParams, item.ExactFolderMatch));
            }
        }

        var engineSchemes = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        var uniqueEngineTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (parsed.EngineSchemes is not null)
        {
            foreach (var (rawKey, rawValue) in parsed.EngineSchemes)
            {
                if (string.IsNullOrWhiteSpace(rawKey)) continue;
                if (rawValue.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
                if (rawValue.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                {
                    error = DiagnosticMessage.Error(
                        DiagnosticCode.MalformedData,
                        $"Engine scheme entry '{rawKey}' must be a JSON object or array.",
                        filePath);
                    return false;
                }

                string key = rawKey.Trim();
                JsonElement cloned = rawValue.Clone();
                engineSchemes[key] = cloned;

                if (string.Equals(key, "Schemes", StringComparison.OrdinalIgnoreCase) && cloned.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty inner in cloned.EnumerateObject())
                    {
                        if (!string.IsNullOrWhiteSpace(inner.Name) &&
                            inner.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                        {
                            uniqueEngineTags.Add(inner.Name.Trim());
                        }
                    }
                }
                else
                {
                    uniqueEngineTags.Add(key);
                }
            }
        }

        normalizedDoc = new SchemePackDocument(
            parsed.SchemaVersion,
            parsed.PackId,
            parsed.Name.Trim(),
            parsed.Version.Trim(),
            string.IsNullOrWhiteSpace(parsed.Author) ? null : parsed.Author.Trim(),
            string.IsNullOrWhiteSpace(parsed.UpdatedAt) ? null : parsed.UpdatedAt.Trim(),
            string.IsNullOrWhiteSpace(parsed.Description) ? null : parsed.Description.Trim(),
            catalogSchemes,
            overrides,
            engineSchemes);

        summary = new SchemePackSummary(
            normalizedDoc.PackId,
            normalizedDoc.Name,
            normalizedDoc.Version,
            normalizedDoc.Author,
            normalizedDoc.UpdatedAt,
            normalizedDoc.Description,
            catalogSchemes.Count,
            overrides.Count,
            uniqueEngineTags.Count,
            Path.GetFullPath(filePath),
            rawBytes.LongLength);

        return true;
    }
}
