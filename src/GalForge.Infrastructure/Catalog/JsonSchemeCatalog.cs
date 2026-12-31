using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using GalForge.Core.Catalog;
using GalForge.Core.Operations;
using GalForge.Infrastructure.IO;

namespace GalForge.Infrastructure.Catalog;

public sealed class JsonSchemeCatalog : ISchemeCatalog, ISchemePackCatalog, ISchemeOverrideSources, ISchemeCatalogHealth, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    // Keep the original event signature while carrying the owner and its exact publication order.
    public sealed class EngineSchemeSnapshot(JsonSchemeCatalog owner, long generation,
        IReadOnlyDictionary<string, JsonElement>[] schemes)
        : ReadOnlyCollection<IReadOnlyDictionary<string, JsonElement>>(schemes)
    {
        public JsonSchemeCatalog Owner { get; } = owner;
        public long Generation { get; } = generation;
    }

    private sealed record PersonalState(UserKeyOverride[] Overrides, string? Error = null, string? BackupPath = null);

    private sealed record CatalogSnapshot(
        SchemeCatalogDocument BaseBuiltIn,
        PersonalState Personal,
        SkippedSchemePack[] SkippedPacks,
        PackOverrideEntry[] PackEntries,
        JsonSchemePackStore.LoadedSchemePack[] LoadedPacks,
        SchemeCatalogDocument EffectiveBuiltIn,
        UserKeyOverride[] EffectiveOverrides,
        UserKeyOverride[] PackOverrides,
        SchemePackSummary[] InstalledPacks,
        EngineSchemeSnapshot InstalledEngineSchemes);

    private static readonly SchemeCatalogDocument EmptyCatalog = new(1, string.Empty, Array.Empty<SchemeCatalogEntry>());

    private readonly string _builtInPath;
    private readonly string _userOverridesPath;
    private readonly JsonSchemePackStore _packStore;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile CatalogSnapshot _snapshot;
    private int _disposed;
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
    public event Action<object>? Disposed;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Disposed?.Invoke(this);
        Disposed = null;
        EngineSchemesChanged = null;
    }

    public SchemeCatalogDocument BuiltIn => _snapshot.EffectiveBuiltIn;
    public IReadOnlyList<UserKeyOverride> PersonalUserOverrides => _snapshot.Personal.Overrides;
    public string? UserOverridesLoadError => _snapshot.Personal.Error;
    public string? CorruptUserOverridesBackupPath => _snapshot.Personal.BackupPath;
    public IReadOnlyList<PackOverrideEntry> PackProvidedOverrideEntries => _snapshot.PackEntries;
    public IReadOnlyList<SkippedSchemePack> GetSkippedPacks() => _snapshot.SkippedPacks;
    public IReadOnlyList<UserKeyOverride> PackProvidedOverrides => _snapshot.PackOverrides;
    public IReadOnlyList<UserKeyOverride> UserOverrides => _snapshot.EffectiveOverrides;

    public event Action<IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>>? EngineSchemesChanged;

    public JsonSchemeCatalog(
        string? builtInPath = null,
        string? userOverridesPath = null,
        string? schemePacksDirectory = null)
    {
        _snapshot = BuildSnapshot(EmptyCatalog, new([]), ([], []), 0);
        _builtInPath = builtInPath ?? GalForgePaths.BuiltInCatalog;
        _userOverridesPath = Path.GetFullPath(userOverridesPath ?? Path.Combine(GalForgePaths.UserDataDirectory, "schemes.user.json"));
        if (!string.IsNullOrWhiteSpace(schemePacksDirectory))
        {
            _packStore = JsonSchemePackStore.FromPacksDirectory(schemePacksDirectory);
        }
        else if (!string.IsNullOrWhiteSpace(userOverridesPath))
        {
            string? overrideDir = Path.GetDirectoryName(Path.GetFullPath(userOverridesPath));
            _packStore = new JsonSchemePackStore(overrideDir);
        }
        else
        {
            _packStore = new JsonSchemePackStore();
        }
    }

    public IReadOnlyList<SchemeCatalogEntry> GetBuiltInSchemes() => _snapshot.EffectiveBuiltIn.Schemes;

    public IReadOnlyList<UserKeyOverride> GetUserOverrides() => _snapshot.EffectiveOverrides;

    public IReadOnlyList<SchemePackSummary> GetInstalledPacks() => _snapshot.InstalledPacks;

    public IReadOnlyList<IReadOnlyDictionary<string, JsonElement>> GetInstalledEngineSchemes() => _snapshot.InstalledEngineSchemes;

    private EngineSchemeSnapshot UpdatePacks(
        (JsonSchemePackStore.LoadedSchemePack[] Packs, SkippedSchemePack[] Skipped) packs)
    {
        var current = _snapshot;
        var next = BuildSnapshot(current.BaseBuiltIn, current.Personal, packs,
            current.InstalledEngineSchemes.Generation + 1);
        _snapshot = next;
        return next.InstalledEngineSchemes;
    }

    public async ValueTask ReloadAsync(CancellationToken cancellationToken = default)
    {
        EngineSchemeSnapshot engineSchemes;
        Exception? builtInError = null;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            var current = _snapshot;
            SchemeCatalogDocument builtIn = current.BaseBuiltIn;
            try
            {
                if (File.Exists(_builtInPath))
                {
                    await using var stream = File.OpenRead(_builtInPath);
                    var doc = await JsonSerializer.DeserializeAsync<SchemeCatalogDocument>(stream, JsonOptions, cancellationToken)
                        .ConfigureAwait(false);
                    if (doc is null || doc.SchemaVersion != 1 || doc.Schemes is null || doc.Schemes.Any(x => x is null))
                        throw new InvalidDataException($"Invalid built-in scheme catalog in '{_builtInPath}'.");
                    builtIn = doc;
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
            {
                // Preserve the prior built-in catalog and report the error after publishing other sources.
                builtInError = ex;
            }

            PersonalState personal;
            try
            {
                personal = await ReadPersonalAsync(locked: false, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
            {
                personal = new([], ex.Message);
            }

            var packs = _packStore.LoadAllWithDiagnostics(cancellationToken);
            var next = BuildSnapshot(builtIn, personal, packs, current.InstalledEngineSchemes.Generation + 1);
            _snapshot = next;
            engineSchemes = next.InstalledEngineSchemes;
        }
        finally
        {
            _gate.Release();
        }

        EngineSchemesChanged?.Invoke(engineSchemes);
        if (builtInError is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(builtInError);
    }

    public Result<SchemePackImportResult> ImportPack(string filePath, bool overwrite = false)
        => ImportPack(filePath, overwrite, out _);

    public Result<SchemePackImportResult> ImportPack(string filePath, bool overwrite, out SchemePackCollision? collision)
    {
        Result<SchemePackImportResult> result;
        EngineSchemeSnapshot? changedSchemes = null;
        _gate.Wait();
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            result = _packStore.ImportPack(filePath, overwrite, out collision, out var loadedPacks);
            if (loadedPacks is { } packs) changedSchemes = UpdatePacks(packs);
        }
        finally
        {
            _gate.Release();
        }

        if (changedSchemes is not null)
        {
            EngineSchemesChanged?.Invoke(changedSchemes);
        }

        return result;
    }

    public Result<bool> RemovePack(string packId)
    {
        Result<bool> result;
        EngineSchemeSnapshot? changedSchemes = null;
        _gate.Wait();
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            result = _packStore.RemovePack(packId, out var loadedPacks);
            if (loadedPacks is { } packs) changedSchemes = UpdatePacks(packs);
        }
        finally
        {
            _gate.Release();
        }

        if (changedSchemes is not null)
        {
            EngineSchemesChanged?.Invoke(changedSchemes);
        }

        return result;
    }

    public void ReloadPacks()
    {
        EngineSchemeSnapshot engineSchemes;
        _gate.Wait();
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            engineSchemes = UpdatePacks(_packStore.LoadAllWithDiagnostics());
        }
        finally
        {
            _gate.Release();
        }

        EngineSchemesChanged?.Invoke(engineSchemes);
    }

    public ValueTask SaveUserOverrideAsync(UserKeyOverride keyOverride, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keyOverride);
        return MutatePersonalAsync(next =>
        {
            int idx = next.FindIndex(x => string.Equals(x.Id, keyOverride.Id, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) next[idx] = keyOverride;
            else next.Add(keyOverride);
        }, cancellationToken);
    }

    public ValueTask RemoveUserOverrideAsync(string overrideId, CancellationToken cancellationToken = default)
        => MutatePersonalAsync(next => next.RemoveAll(x =>
            string.Equals(x.Id, overrideId, StringComparison.OrdinalIgnoreCase)), cancellationToken);

    private FileStream AcquireUserOverridesLock(CancellationToken cancellationToken)
        => JsonSchemePackStore.AcquireDirectoryLock(Path.GetDirectoryName(_userOverridesPath)!,
            ".schemes.user.lock", cancellationToken);

    private async ValueTask MutatePersonalAsync(Action<List<UserKeyOverride>> mutate, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            using var lease = AcquireUserOverridesLock(cancellationToken);
            var personal = await ReadPersonalAsync(locked: true, cancellationToken).ConfigureAwait(false);
            if (personal.Error is not null)
            {
                _snapshot = WithPersonalOverrides(_snapshot, personal);
                throw new InvalidDataException($"Refusing to overwrite '{_userOverridesPath}'. {personal.Error}" +
                    (personal.BackupPath is null ? "" : $" Backup: {personal.BackupPath}"));
            }

            var next = personal.Overrides.ToList();
            mutate(next);
            var updated = WithPersonalOverrides(_snapshot, new(next.ToArray()));
            await PersistUserOverridesAsync(next, cancellationToken).ConfigureAwait(false);
            _snapshot = updated;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<Result<int>> ImportUserOverridesAsync(string jsonFilePath, CancellationToken cancellationToken = default)
    {
        const long MaxImportBytes = 2L * 1024 * 1024;
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(jsonFilePath) || !File.Exists(jsonFilePath))
        {
            return Result<int>.Fail(DiagnosticCode.IoError, $"密钥方案文件不存在: {jsonFilePath}", jsonFilePath);
        }

        byte[] raw;
        try
        {
            await using var fs = new FileStream(jsonFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (fs.Length > MaxImportBytes)
            {
                return Result<int>.Fail(DiagnosticCode.ResourceLimitExceeded, $"密钥方案 JSON 超出 2 MiB 上限 ({fs.Length} bytes)。", jsonFilePath);
            }

            using var ms = new MemoryStream((int)Math.Max(0, fs.Length));
            byte[] buf = new byte[16384];
            long total = 0;
            while (true)
            {
                int remaining = (int)Math.Min(buf.Length, MaxImportBytes - total + 1);
                int n = await fs.ReadAsync(buf.AsMemory(0, remaining), cancellationToken).ConfigureAwait(false);
                if (n == 0) break;
                total += n;
                if (total > MaxImportBytes)
                {
                    return Result<int>.Fail(DiagnosticCode.ResourceLimitExceeded, "密钥方案 JSON 在读取期间超出 2 MiB 上限。", jsonFilePath);
                }
                ms.Write(buf, 0, n);
            }
            raw = ms.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result<int>.Fail(DiagnosticCode.IoError, ex.Message, jsonFilePath);
        }

        List<UserKeyOverride>? parsed;
        try
        {
            using var doc = JsonDocument.Parse(raw.AsMemory(raw.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble) ? 3 : 0));
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                parsed = JsonSerializer.Deserialize<List<UserKeyOverride>>(doc.RootElement.GetRawText(), JsonOptions);
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                     doc.RootElement.TryGetProperty("overrides", out var overridesEl) &&
                     overridesEl.ValueKind == JsonValueKind.Array)
            {
                parsed = JsonSerializer.Deserialize<List<UserKeyOverride>>(overridesEl.GetRawText(), JsonOptions);
            }
            else
            {
                return Result<int>.Fail(DiagnosticCode.MalformedData, "JSON 格式应为覆盖项数组 [...] 或包含 \"overrides\": [...] 的对象。", jsonFilePath);
            }
        }
        catch (JsonException ex)
        {
            return Result<int>.Fail(DiagnosticCode.MalformedData, $"密钥方案 JSON 解析失败: {ex.Message}", jsonFilePath);
        }

        if (parsed is null)
        {
            return Result<int>.Fail(DiagnosticCode.MalformedData, "密钥方案 JSON 内容为空。", jsonFilePath);
        }

        var valid = new List<UserKeyOverride>();
        foreach (var item in parsed)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.EngineId) || item.Parameters is null) continue;
            var cleanedParams = item.Parameters
                .Where(static kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                .ToDictionary(static kv => kv.Key.Trim(), static kv => kv.Value.Trim(), StringComparer.OrdinalIgnoreCase);
            if (cleanedParams.Count == 0) continue;

            string id = string.IsNullOrWhiteSpace(item.Id) ? Guid.NewGuid().ToString("N")[..12] : item.Id.Trim();
            string label = string.IsNullOrWhiteSpace(item.Label) ? item.EngineId.Trim() : item.Label.Trim();
            string? folder = string.IsNullOrWhiteSpace(item.MatchGameFolder) ? null : item.MatchGameFolder.Trim();
            valid.Add(new UserKeyOverride(
                id, label, item.EngineId.Trim(), folder, cleanedParams, item.ExactFolderMatch));
        }

        if (valid.Count == 0)
        {
            return Result<int>.Fail(DiagnosticCode.MalformedData, "未在 JSON 中找到有效的密钥条目（需要 engineId 和非空 parameters）。", jsonFilePath);
        }

        try
        {
            await MutatePersonalAsync(next =>
            {
                foreach (var entry in valid)
                {
                    int idx = next.FindIndex(x =>
                        string.Equals(x.Id, entry.Id, StringComparison.OrdinalIgnoreCase) ||
                        (string.Equals(x.EngineId, entry.EngineId, StringComparison.OrdinalIgnoreCase) &&
                         string.Equals(x.MatchGameFolder ?? string.Empty, entry.MatchGameFolder ?? string.Empty, StringComparison.OrdinalIgnoreCase)));
                    if (idx >= 0) next[idx] = entry;
                    else next.Add(entry);
                }
            }, cancellationToken).ConfigureAwait(false);
            return Result<int>.Ok(valid.Count);
        }
        catch (InvalidDataException ex)
        {
            return Result<int>.Fail(DiagnosticCode.MalformedData, ex.Message, _userOverridesPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result<int>.Fail(DiagnosticCode.IoError, ex.Message, _userOverridesPath);
        }
    }

    public async ValueTask<Result<int>> ExportUserOverridesAsync(string outputJsonPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(outputJsonPath))
        {
            return Result<int>.Fail(DiagnosticCode.IoError, "导出路径为空。");
        }

        var snapshot = _snapshot.Personal.Overrides;
        string fullOut = Path.GetFullPath(outputJsonPath);
        string? dir = Path.GetDirectoryName(fullOut);
        string tempPath = fullOut + $".{Guid.NewGuid():N}.tmp";
        try
        {
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                GalForgePaths.SetPrivateFilePermissions(tempPath);
                await JsonSerializer.SerializeAsync(fs, snapshot, JsonOptions, cancellationToken).ConfigureAwait(false);
                await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            File.Move(tempPath, fullOut, overwrite: true);
            tempPath = string.Empty;
            return Result<int>.Ok(snapshot.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result<int>.Fail(DiagnosticCode.IoError, ex.Message, fullOut);
        }
        finally
        {
            if (!string.IsNullOrEmpty(tempPath) && File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    public IKeyMaterialProvider BuildKeyProvider(string? gameFolderPath = null, IKeyMaterialProvider? extraKeys = null)
    {
        var snapshot = _snapshot;
        var dict = new DictionaryKeyMaterialProvider();
        string? folderName = GameFolderName.FromPath(gameFolderPath);

        // Apply pack overrides first so personal overrides win on last-write-wins conflicts.
        foreach (var pack in snapshot.LoadedPacks)
        {
            if (pack.Document.Overrides is { Count: > 0 } packOverrides)
            {
                ApplyOverrideTiers(dict, packOverrides, folderName);
            }
        }

        ApplyOverrideTiers(dict, snapshot.Personal.Overrides, folderName);

        return extraKeys is null ? dict : new CompositeKeyMaterialProvider(extraKeys, dict);
    }

    private static void ApplyOverrideTiers(
        DictionaryKeyMaterialProvider target,
        IReadOnlyList<UserKeyOverride> overrides,
        string? folderName)
    {
        if (!string.IsNullOrWhiteSpace(folderName))
        {
            foreach (var item in overrides.Where(x =>
                         x.ExactFolderMatch &&
                         !string.IsNullOrWhiteSpace(x.MatchGameFolder) &&
                         string.Equals(folderName, x.MatchGameFolder.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                ApplyOverride(target, item);
            }
        }

        foreach (var item in overrides.Where(x =>
                     !x.ExactFolderMatch && string.IsNullOrWhiteSpace(x.MatchGameFolder)))
        {
            ApplyOverride(target, item);
        }

        if (!string.IsNullOrWhiteSpace(folderName))
        {
            foreach (var item in overrides.Where(x =>
                         !x.ExactFolderMatch &&
                         !string.IsNullOrWhiteSpace(x.MatchGameFolder) &&
                         folderName.Contains(x.MatchGameFolder, StringComparison.OrdinalIgnoreCase)))
            {
                ApplyOverride(target, item);
            }
        }
    }

    private static CatalogSnapshot WithPersonalOverrides(CatalogSnapshot current, PersonalState personal)
    {
        var entries = VisiblePackEntries(personal.Overrides, current.LoadedPacks);
        return current with
        {
            Personal = personal,
            PackEntries = entries,
            EffectiveOverrides = MergeOverrides(personal.Overrides, entries)
        };
    }

    private CatalogSnapshot BuildSnapshot(
        SchemeCatalogDocument baseBuiltIn, PersonalState personal,
        (JsonSchemePackStore.LoadedSchemePack[] Packs, SkippedSchemePack[] Skipped) loaded, long generation)
    {
        var packsArray = loaded.Packs;
        SchemeCatalogDocument effectiveBuiltIn = MergeBuiltInSchemes(baseBuiltIn, packsArray);
        UserKeyOverride[] packOverrides = packsArray.SelectMany(static p => p.Document.Overrides ?? []).ToArray();
        var entries = VisiblePackEntries(personal.Overrides, packsArray);
        UserKeyOverride[] effectiveOverrides = MergeOverrides(personal.Overrides, entries);
        SchemePackSummary[] summaries = packsArray.Select(static p => p.Summary).ToArray();
        IReadOnlyDictionary<string, JsonElement>[] engineSchemes = packsArray
            .Where(static p => p.Document.EngineSchemes is { Count: > 0 })
            .Select(static p => p.Document.EngineSchemes!)
            .ToArray();

        return new CatalogSnapshot(
            baseBuiltIn,
            personal,
            loaded.Skipped,
            entries,
            packsArray,
            effectiveBuiltIn,
            effectiveOverrides,
            packOverrides,
            summaries,
            new EngineSchemeSnapshot(this, generation, engineSchemes));
    }

    private static SchemeCatalogDocument MergeBuiltInSchemes(
        SchemeCatalogDocument baseBuiltIn,
        IReadOnlyList<JsonSchemePackStore.LoadedSchemePack> packs)
    {
        if (packs.Count == 0)
        {
            return baseBuiltIn;
        }

        var merged = new List<SchemeCatalogEntry>(baseBuiltIn.Schemes);
        var builtInSchemeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var builtInFormatIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (SchemeCatalogEntry entry in baseBuiltIn.Schemes)
        {
            builtInSchemeIds.Add(entry.SchemeId);
            builtInFormatIds.Add(entry.FormatId);
        }

        var byScheme = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var byFormat = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var pack in packs)
        {
            if (pack.Document.CatalogSchemes is not { Count: > 0 } entries) continue;
            foreach (SchemeCatalogEntry entry in entries)
            {
                if (builtInSchemeIds.Contains(entry.SchemeId) || builtInFormatIds.Contains(entry.FormatId))
                    continue;

                bool hasScheme = byScheme.TryGetValue(entry.SchemeId, out int schemeIndex);
                bool hasFormat = byFormat.TryGetValue(entry.FormatId, out int formatIndex);
                // An ambiguous entry cannot replace two distinct schemes. Preserve both.
                if (hasScheme && hasFormat && schemeIndex != formatIndex) continue;
                int index = hasScheme ? schemeIndex : hasFormat ? formatIndex : merged.Count;
                if (index == merged.Count) merged.Add(entry);
                else
                {
                    byScheme.Remove(merged[index].SchemeId);
                    byFormat.Remove(merged[index].FormatId);
                    merged[index] = entry;
                }
                byScheme[entry.SchemeId] = index;
                byFormat[entry.FormatId] = index;
            }
        }

        return baseBuiltIn with { Schemes = merged };
    }

    private static PackOverrideEntry[] VisiblePackEntries(UserKeyOverride[] personal,
        JsonSchemePackStore.LoadedSchemePack[] packs)
    {
        if (packs.Length == 0) return [];
        var personalIds = personal.Select(static x => x.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return packs.SelectMany(static p => p.Document.Overrides ?? [], static (pack, item) =>
                new PackOverrideEntry(item, pack.Summary.PackId, pack.Summary.Name))
            .Where(x => !personalIds.Contains(x.Override.Id)).ToArray();
    }

    private static UserKeyOverride[] MergeOverrides(UserKeyOverride[] personal, PackOverrideEntry[] fromPacks)
        => fromPacks.Length == 0 ? personal : [.. personal, .. fromPacks.Select(static x => x.Override)];

    private static void ApplyOverride(DictionaryKeyMaterialProvider target, UserKeyOverride item)
    {
        if (item.Parameters is null) return;
        foreach (var (k, v) in item.Parameters)
        {
            if (string.IsNullOrWhiteSpace(v)) continue;
            if (!string.IsNullOrWhiteSpace(item.EngineId))
            {
                target.SetForEngine(item.EngineId, k, v);
            }
            else
            {
                target.Set(k, v);
            }
        }
    }

    private async ValueTask<PersonalState> ReadPersonalAsync(bool locked, CancellationToken cancellationToken)
    {
        JsonSchemePackStore.CheckPath(_userOverridesPath);
        FileStream stream;
        try
        {
            stream = new FileStream(_userOverridesPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new([]);
        }

        await using (stream)
        {
            try
            {
                var list = await JsonSerializer.DeserializeAsync<UserKeyOverride[]>(stream, JsonOptions, cancellationToken)
                    .ConfigureAwait(false);
                if (list is null) throw new InvalidDataException("User overrides must be a JSON array.");
                return new(list.Where(static x => x is not null && !string.IsNullOrWhiteSpace(x.Id)).ToArray());
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                try
                {
                    // Normal reloads are read-only. Serialize recovery and recheck in case another
                    // process repaired the file between the failed read and acquiring the lock.
                    if (!locked)
                    {
                        using var lease = AcquireUserOverridesLock(cancellationToken);
                        return await ReadPersonalAsync(locked: true, cancellationToken).ConfigureAwait(false);
                    }
                    string backup = await BackupCorruptOverridesAsync(stream, cancellationToken).ConfigureAwait(false);
                    return new([], ex.Message, backup);
                }
                catch (Exception backupError) when (backupError is IOException or UnauthorizedAccessException or
                                                   InvalidDataException or NotSupportedException)
                {
                    return new([], $"{ex.Message} Backup failed: {backupError.Message}");
                }
            }
        }
    }

    private async ValueTask<string> BackupCorruptOverridesAsync(FileStream source, CancellationToken cancellationToken)
    {
        string directory = Path.GetDirectoryName(_userOverridesPath)!;
        string prefix = Path.GetFileName(_userOverridesPath) + ".corrupt-";
        DateTime modified = File.GetLastWriteTimeUtc(source.SafeFileHandle);
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*.bak"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!file.Name.StartsWith(prefix, StringComparison.Ordinal) || file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                file.Length != source.Length || file.LastWriteTimeUtc != modified) continue;

            // A timestamp collision must not prevent backup of different bytes.
            using var previous = file.OpenRead();
            source.Position = 0;
            if (SameContents(source, previous, cancellationToken)) return file.FullName;
        }

        string suffix = Guid.NewGuid().ToString("N")[..6];
        string backup = FormattableString.Invariant($"{_userOverridesPath}.corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}-{suffix}.bak");
        string temp = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            await using (output)
            {
                GalForgePaths.SetPrivateFilePermissions(temp);
                source.Position = 0;
                await source.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
            }
            File.SetLastWriteTimeUtc(temp, modified);
            File.Move(temp, backup);
            return backup;
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static bool SameContents(Stream left, Stream right, CancellationToken cancellationToken)
    {
        Span<byte> a = stackalloc byte[4096];
        Span<byte> b = stackalloc byte[4096];
        int n;
        while ((n = left.Read(a)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            right.ReadExactly(b[..n]);
            if (!a[..n].SequenceEqual(b[..n])) return false;
        }
        return right.ReadByte() == -1;
    }

    private async ValueTask PersistUserOverridesAsync(List<UserKeyOverride> list, CancellationToken cancellationToken)
    {
        string tempPath = _userOverridesPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                GalForgePaths.SetPrivateFilePermissions(tempPath);
                await JsonSerializer.SerializeAsync(fs, list, JsonOptions, cancellationToken).ConfigureAwait(false);
                await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            JsonSchemePackStore.CheckPath(_userOverridesPath);
            File.Move(tempPath, _userOverridesPath, overwrite: true);
            tempPath = string.Empty;
        }
        finally
        {
            if (!string.IsNullOrEmpty(tempPath) && File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    private sealed class CompositeKeyMaterialProvider(IKeyMaterialProvider primary, IKeyMaterialProvider fallback)
        : IKeyMaterialProvider
    {
        public bool TryGetValue(string engineId, string keyName, out string? value)
        {
            if (primary.TryGetValue(engineId, keyName, out value)) return true;
            return fallback.TryGetValue(engineId, keyName, out value);
        }
    }
}
