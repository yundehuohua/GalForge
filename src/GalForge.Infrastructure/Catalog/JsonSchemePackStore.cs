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
    public const long MaxInstalledBytes = 32L * 1024 * 1024;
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

    public IReadOnlyList<SchemePackSummary> GetInstalledPacks(CancellationToken cancellationToken = default)
        => Scan(null, cancellationToken).Packs.Select(static p => p.Summary).ToArray();

    internal IReadOnlyList<LoadedSchemePack> LoadAll(CancellationToken cancellationToken = default)
        => LoadAllWithDiagnostics(cancellationToken).Packs;

    internal (LoadedSchemePack[] Packs, SkippedSchemePack[] Skipped) LoadAllWithDiagnostics(
        CancellationToken cancellationToken = default)
    {
        try
        {
            var scan = Scan(null, cancellationToken);
            return (scan.Packs, scan.Skipped.ToArray());
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            return ([], [new(PacksDirectory, Path.GetFileName(PacksDirectory), FileErrorCode(ex), ex.Message)]);
        }
    }

    public Result<SchemePackImportResult> ImportPack(string filePath, bool overwrite = false)
        => ImportPack(filePath, overwrite, default);

    public Result<SchemePackImportResult> ImportPack(string filePath, bool overwrite, CancellationToken cancellationToken)
        => ImportPack(filePath, overwrite, out _, out _, cancellationToken);

    internal Result<SchemePackImportResult> ImportPack(
        string filePath, bool overwrite, out SchemePackCollision? collision,
        out (LoadedSchemePack[] Packs, SkippedSchemePack[] Skipped)? installed, CancellationToken cancellationToken = default)
    {
        installed = null;
        collision = null;
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(filePath))
            return Result<SchemePackImportResult>.Fail(DiagnosticCode.IoError, "Scheme pack file path is empty.");

        string? temp = null;
        try
        {
            string source = Path.GetFullPath(filePath);
            if (!TryReadAndValidate(source, out var bytes, out var doc, out var summary, out var error))
                return Result<SchemePackImportResult>.Fail(error!);

            string id = doc!.PackId;
            using var lease = AcquireLock(cancellationToken);
            var scan = Scan(id, cancellationToken);
            string target = scan.Existing?.FilePath ?? scan.Matches.LastOrDefault() ?? Path.Combine(PacksDirectory, id + ".json");
            CheckPath(target);
            bool replacing = scan.Matches.Count > 0;
            if (!replacing && File.Exists(target))
                return Result<SchemePackImportResult>.Fail(DiagnosticCode.CollisionDetected,
                    "The destination filename belongs to a different scheme pack.", target);
            if (replacing && !overwrite)
            {
                if (scan.Existing is not null)
                    collision = new SchemePackCollision(scan.Existing, summary!);
                return AlreadyInstalled(id, source);
            }
            if (scan.OtherBytes + bytes.Length > MaxInstalledBytes)
                return Result<SchemePackImportResult>.Fail(DiagnosticCode.ResourceLimitExceeded,
                    "Installed scheme packs would exceed the 32 MiB limit.", source);

            string candidate = Path.Combine(PacksDirectory, $".{Guid.NewGuid():N}.tmp");
            CheckPath(candidate);
            using (var stream = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                temp = candidate;
                GalForgePaths.SetPrivateFilePermissions(candidate);
                stream.Write(bytes);
            }

            cancellationToken.ThrowIfCancellationRequested();
            CheckPath(temp);
            CheckPath(target);
            try
            {
                File.Move(temp, target, overwrite);
                temp = null;
            }
            catch (IOException) when (!overwrite && File.Exists(target))
            {
                return AlreadyInstalled(id, source);
            }

            // The move has committed. Verify before removing duplicates and refresh the
            // caller's snapshot even if a later operation fails.
            try
            {
                CheckPath(target);
                using var committed = File.OpenRead(target);
                if (committed.Length != bytes.Length || !MatchesContent(committed, bytes))
                    throw new IOException("Installed scheme pack verification failed.");

                foreach (string path in scan.Matches)
                {
                    if (!string.Equals(path, target, StringComparison.Ordinal)) DeleteChecked(path);
                }
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                installed = LoadAllWithDiagnostics();
                return Result<SchemePackImportResult>.Fail(FileErrorCode(ex),
                    $"Scheme pack was moved to '{target}', but verification or duplicate cleanup failed: {ex.Message}", target);
            }

            var saved = summary! with { FilePath = target };
            installed = (scan.Packs.Append(new LoadedSchemePack(doc, saved))
                .OrderBy(static p => p.Document.PackId, StringComparer.OrdinalIgnoreCase).ToArray(), scan.Skipped.ToArray());
            return Result<SchemePackImportResult>.Ok(new(saved, replacing));
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            return Result<SchemePackImportResult>.Fail(FileErrorCode(ex), ex.Message, filePath);
        }
        finally
        {
            if (temp is not null)
            {
                try { DeleteChecked(temp); }
                catch (Exception ex) when (IsFileError(ex))
                {
                    System.Diagnostics.Trace.TraceWarning("Cannot remove temporary scheme pack '{0}': {1}", temp, ex.Message);
                }
            }
        }
    }

    private static bool MatchesContent(Stream stream, ReadOnlySpan<byte> expected)
    {
        Span<byte> buffer = stackalloc byte[4096];
        while (!expected.IsEmpty)
        {
            var chunk = buffer[..Math.Min(buffer.Length, expected.Length)];
            stream.ReadExactly(chunk);
            if (!chunk.SequenceEqual(expected[..chunk.Length])) return false;
            expected = expected[chunk.Length..];
        }
        return true;
    }

    private static Result<SchemePackImportResult> AlreadyInstalled(string id, string source) =>
        Result<SchemePackImportResult>.Fail(DiagnosticCode.CollisionDetected,
            $"Scheme pack '{id}' is already installed. Pass overwrite=true to replace it.", source);

    public Result<bool> RemovePack(string packId) => RemovePack(packId, CancellationToken.None);

    public Result<bool> RemovePack(string packId, CancellationToken cancellationToken)
        => RemovePack(packId, out _, cancellationToken);

    internal Result<bool> RemovePack(string packId,
        out (LoadedSchemePack[] Packs, SkippedSchemePack[] Skipped)? installed, CancellationToken cancellationToken = default)
    {
        installed = null;
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsValidPackId(packId, out string? reason))
            return Result<bool>.Fail(DiagnosticCode.PathValidationFailed, reason!, packId);
        try
        {
            CheckPath(PacksDirectory);
            if (!Directory.Exists(PacksDirectory)) return Result<bool>.Ok(false);
            using var lease = AcquireLock(cancellationToken);
            CheckPath(Path.Combine(PacksDirectory, packId + ".json"));
            var scan = Scan(packId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            foreach (string path in scan.Matches) DeleteChecked(path);
            if (scan.Matches.Count != 0) installed = (scan.Packs, scan.Skipped.ToArray());
            return Result<bool>.Ok(scan.Matches.Count != 0);
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            return Result<bool>.Fail(FileErrorCode(ex), ex.Message, packId);
        }
    }

    private sealed record ScanResult(LoadedSchemePack[] Packs, List<string> Matches, SchemePackSummary? Existing, long OtherBytes,
        List<SkippedSchemePack> Skipped);

    private ScanResult Scan(string? changingId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CheckPath(PacksDirectory);
        if (File.Exists(PacksDirectory)) throw new IOException("The scheme pack path is not a directory.");
        if (!Directory.Exists(PacksDirectory)) return new([], [], null, 0, []);
        var files = Directory.EnumerateFiles(PacksDirectory)
            .Where(static p => Path.GetExtension(p).Equals(".json", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase).ThenBy(static p => p, StringComparer.Ordinal);
        var byId = new Dictionary<string, LoadedSchemePack>(StringComparer.OrdinalIgnoreCase);
        var matches = new List<string>();
        var skipped = new List<SkippedSchemePack>();
        SchemePackSummary? existing = null;
        long total = 0;
        foreach (string file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool namedTarget = string.Equals(Path.GetFileNameWithoutExtension(file), changingId, StringComparison.OrdinalIgnoreCase);
            if (changingId is null && total >= MaxInstalledBytes)
            {
                SkipOverBudget(file);
                continue;
            }
            if (namedTarget) CheckPath(file);
            SchemePackDocument? doc;
            SchemePackSummary? summary;
            DiagnosticMessage? error;
            try
            {
                TryReadAndValidate(file, out _, out doc, out summary, out error);
            }
            catch (Exception ex) when (IsFileError(ex) || ex is FormatException or JsonException or InvalidOperationException)
            {
                // A malformed or unreadable pack must not prevent loading its neighbors.
                if (namedTarget) throw new InvalidDataException("Cannot validate the installed scheme pack.", ex);
                skipped.Add(new(file, Path.GetFileName(file),
                    IsFileError(ex) ? FileErrorCode(ex) : DiagnosticCode.MalformedData, ex.Message));
                continue;
            }

            if (doc is null || summary is null)
            {
                if (!namedTarget)
                {
                    skipped.Add(new(file, Path.GetFileName(file), error!.Code, error.Message));
                    continue;
                }
                if (error?.Code == DiagnosticCode.IoError) throw new IOException(error.Message);
                // Allow repairing a malformed regular file under its canonical name.
                CheckPath(file);
                matches.Add(file);
                continue;
            }
            if (string.Equals(doc.PackId, changingId, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(file);
                existing = summary;
                continue;
            }
            total += summary.FileBytes;
            if (total <= MaxInstalledBytes) byId[doc.PackId] = new(doc, summary);
            else SkipOverBudget(file);
        }

        return new(byId.Values.OrderBy(static p => p.Document.PackId, StringComparer.OrdinalIgnoreCase).ToArray(),
            matches, existing, total, skipped);

        void SkipOverBudget(string file) => skipped.Add(new(file, Path.GetFileName(file),
            DiagnosticCode.ResourceLimitExceeded, "Installed scheme packs exceed the 32 MiB limit."));
    }

    private FileStream AcquireLock(CancellationToken cancellationToken)
        => AcquireDirectoryLock(PacksDirectory, ".store.lock", cancellationToken);

    internal static FileStream AcquireDirectoryLock(string directory, string lockName, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CheckPath(directory);
        GalForgePaths.EnsurePrivateDirectory(directory);
        string path = Path.Combine(directory, lockName);
        long deadline = Environment.TickCount64 + 5000;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckPath(path);
            try
            {
                // Keep a stable inode. Closing the stream releases the lock even after a crash.
                // Unlinking it would allow two processes to lock different files on Unix.
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (Environment.TickCount64 < deadline)
            {
                cancellationToken.WaitHandle.WaitOne(25);
            }
        }
    }

    private static void DeleteChecked(string path)
    {
        CheckPath(path);
        File.Delete(path);
    }

    private static bool IsFileError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException;

    private static DiagnosticCode FileErrorCode(Exception ex) =>
        ex is InvalidDataException or ArgumentException or NotSupportedException
            ? DiagnosticCode.PathValidationFailed : DiagnosticCode.IoError;

    internal static void CheckPath(string path)
    {
        // Check each component before accessing its children. On macOS, /var, /tmp, and /etc
        // are SIP-protected system symlinks to /private/*; all other symlinks stay rejected.
        int start = Path.GetPathRoot(path)!.Length;

        for (int i = start; i <= path.Length; i++)
        {
            if (i < path.Length && path[i] != Path.DirectorySeparatorChar && path[i] != Path.AltDirectorySeparatorChar)
                continue;
            string component = path[..i];
            try
            {
                if ((File.GetAttributes(component) & FileAttributes.ReparsePoint) != 0 &&
                    !GalForge.Infrastructure.Security.SafePathValidator.IsMacOsSystemSymlink(component))
                    throw new InvalidDataException($"Catalog path contains a symbolic link or junction: {component}");
            }
            catch (FileNotFoundException) { return; }
            catch (DirectoryNotFoundException) { return; }
        }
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

        try
        {
            CheckPath(filePath);
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
            long length = fs.Length;
            if (length > MaxPackBytes)
            {
                error = DiagnosticMessage.Error(DiagnosticCode.ResourceLimitExceeded,
                    $"Scheme pack exceeds the 4 MiB limit ({length} bytes).", filePath);
                return false;
            }
            rawBytes = new byte[(int)length];
            fs.ReadExactly(rawBytes);
            if (fs.ReadByte() != -1) throw new IOException("Scheme pack changed while reading.");
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            error = DiagnosticMessage.Error(FileErrorCode(ex), ex.Message, filePath);
            return false;
        }

        SchemePackDocument? parsed;
        try
        {
            ReadOnlyMemory<byte> json = rawBytes.AsMemory(rawBytes.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble) ? 3 : 0);
            using var jsonDoc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
            if (jsonDoc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = DiagnosticMessage.Error(DiagnosticCode.MalformedData, "Scheme pack JSON root must be an object.", filePath);
                return false;
            }

            ValidatePropertyNames(jsonDoc.RootElement, isRoot: true);
            parsed = jsonDoc.RootElement.Deserialize<SchemePackDocument>(JsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or FormatException or InvalidOperationException or InvalidDataException)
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
                    Extensions = entry.Extensions?.Where(static e => !string.IsNullOrWhiteSpace(e)).ToArray() ?? [],
                    Parameters = entry.Parameters?.Where(static p => p is not null && !string.IsNullOrWhiteSpace(p.KeyName)).ToArray() ?? []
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

                var cleanedParams = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (name, value) in item.Parameters)
                {
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(value)) continue;
                    if (!cleanedParams.TryAdd(name.Trim(), value.Trim()))
                    {
                        error = DiagnosticMessage.Error(DiagnosticCode.MalformedData, $"Duplicate parameter '{name.Trim()}'.", filePath);
                        return false;
                    }
                }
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
        if (parsed.EngineSchemes is not null)
        {
            foreach (var (rawKey, rawValue) in parsed.EngineSchemes)
            {
                if (rawKey.Trim().Equals("Schemes", StringComparison.OrdinalIgnoreCase) && rawValue.ValueKind == JsonValueKind.Object)
                {
                    foreach (var inner in rawValue.EnumerateObject())
                    {
                        if (!TryAddTag(inner.Name, inner.Value, out error)) return false;
                    }
                }
                else if (!TryAddTag(rawKey, rawValue, out error)) return false;
            }
        }

        bool TryAddTag(string name, JsonElement value, out DiagnosticMessage? failure)
        {
            failure = null;
            string tag = name.Trim();
            if (tag.Length == 0 || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return true;
            if (value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                failure = DiagnosticMessage.Error(DiagnosticCode.MalformedData, $"Engine scheme '{tag}' must be an object or array.", filePath);
            else if (!engineSchemes.TryAdd(tag, value))
                failure = DiagnosticMessage.Error(DiagnosticCode.MalformedData, $"Duplicate engine scheme '{tag}'.", filePath);
            return failure is null;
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
            engineSchemes.Count,
            Path.GetFullPath(filePath),
            rawBytes.LongLength);

        return true;
    }

    // JsonDocument.Parse already caps the depth of this traversal at 32.
    private static void ValidatePropertyNames(JsonElement element, bool isRoot = false, bool inEngineSchemes = false)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray()) ValidatePropertyNames(item, inEngineSchemes: inEngineSchemes);
        }
        else if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new JsonException($"Duplicate property '{property.Name}'.");
                if (inEngineSchemes) ValidateBytePayload(property);
                ValidatePropertyNames(property.Value, inEngineSchemes: inEngineSchemes ||
                    (isRoot && property.Name.Equals("engineSchemes", StringComparison.OrdinalIgnoreCase)));
            }
        }
    }

    private static void ValidateBytePayload(JsonProperty property)
    {
        if (property.NameEquals("$b64"))
        {
            string? text = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
            if (text is null || !Convert.TryFromBase64String(text, new byte[text.Length / 4 * 3], out _))
                throw new JsonException("Invalid $b64 engine scheme payload.");
        }
        // Other numeric arrays can contain full-width words or lists of candidates.
        else if (property.Value.ValueKind == JsonValueKind.Array &&
                 property.Name.EndsWith("bytes", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var item in property.Value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Number || !item.TryGetByte(out _))
                    throw new JsonException($"Invalid byte in engine scheme '{property.Name}'.");
            }
        }
    }
}
