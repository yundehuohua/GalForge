using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using GalForge.Core.Catalog;
using GalForge.Core.Operations;
using GalForge.Infrastructure.IO;

namespace GalForge.Infrastructure.Catalog;

public sealed class JsonSchemeCatalog : ISchemeCatalog, ISchemePackCatalog, ISchemeOverrideSources, IDisposable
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

    private sealed record CatalogSnapshot(
        SchemeCatalogDocument BaseBuiltIn,
        UserKeyOverride[] PersonalOverrides,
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
    public IReadOnlyList<UserKeyOverride> PersonalUserOverrides => _snapshot.PersonalOverrides;
    public IReadOnlyList<UserKeyOverride> PackProvidedOverrides => _snapshot.PackOverrides;
    public IReadOnlyList<UserKeyOverride> UserOverrides => _snapshot.EffectiveOverrides;

    public event Action<IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>>? EngineSchemesChanged;

    public JsonSchemeCatalog(
        string? builtInPath = null,
        string? userOverridesPath = null,
        string? schemePacksDirectory = null)
    {
        _snapshot = BuildSnapshot(EmptyCatalog, [], [], 0);
        _builtInPath = builtInPath ?? GalForgePaths.BuiltInCatalog;
        _userOverridesPath = userOverridesPath ?? Path.Combine(GalForgePaths.UserDataDirectory, "schemes.user.json");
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

    private EngineSchemeSnapshot UpdatePacks(IReadOnlyList<JsonSchemePackStore.LoadedSchemePack> packs)
    {
        var current = _snapshot;
        var next = BuildSnapshot(current.BaseBuiltIn, current.PersonalOverrides, packs,
            current.InstalledEngineSchemes.Generation + 1);
        _snapshot = next;
        return next.InstalledEngineSchemes;
    }

    public async ValueTask ReloadAsync(CancellationToken cancellationToken = default)
    {
        EngineSchemeSnapshot engineSchemes;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            SchemeCatalogDocument newBuiltIn = _snapshot.BaseBuiltIn;
            if (File.Exists(_builtInPath))
            {
                await using var stream = File.OpenRead(_builtInPath);
                var doc = await JsonSerializer.DeserializeAsync<SchemeCatalogDocument>(stream, JsonOptions, cancellationToken)
                    .ConfigureAwait(false);
                if (doc is null || doc.SchemaVersion != 1 || doc.Schemes is null)
                {
                    throw new InvalidDataException($"Invalid built-in scheme catalog in '{_builtInPath}'.");
                }
                newBuiltIn = doc;
            }

            UserKeyOverride[] newOverrides = [];
            if (File.Exists(_userOverridesPath))
            {
                await using var stream = File.OpenRead(_userOverridesPath);
                var list = await JsonSerializer.DeserializeAsync<List<UserKeyOverride>>(stream, JsonOptions, cancellationToken)
                    .ConfigureAwait(false);
                if (list is null)
                {
                    throw new InvalidDataException($"Invalid user overrides file in '{_userOverridesPath}'.");
                }
                newOverrides = list.Where(static x => x is not null && !string.IsNullOrWhiteSpace(x.Id)).ToArray();
            }

            var loadedPacks = _packStore.LoadAll(cancellationToken);
            var nextSnapshot = BuildSnapshot(newBuiltIn, newOverrides, loadedPacks, _snapshot.InstalledEngineSchemes.Generation + 1);
            // Single atomic snapshot swap so readers never see mixed-generation state.
            _snapshot = nextSnapshot;
            engineSchemes = nextSnapshot.InstalledEngineSchemes;
        }
        finally
        {
            _gate.Release();
        }

        EngineSchemesChanged?.Invoke(engineSchemes);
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
            if (result.IsSuccess)
                changedSchemes = UpdatePacks(loadedPacks);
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
            if (result.IsSuccess && result.Value)
                changedSchemes = UpdatePacks(loadedPacks);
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
            engineSchemes = UpdatePacks(_packStore.LoadAll());
        }
        finally
        {
            _gate.Release();
        }

        EngineSchemesChanged?.Invoke(engineSchemes);
    }

    public async ValueTask SaveUserOverrideAsync(UserKeyOverride keyOverride, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keyOverride);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            var current = _snapshot;
            var next = current.PersonalOverrides.ToList();
            int idx = next.FindIndex(x => string.Equals(x.Id, keyOverride.Id, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) next[idx] = keyOverride;
            else next.Add(keyOverride);

            await PersistUserOverridesAsync(next, cancellationToken).ConfigureAwait(false);
            _snapshot = WithPersonalOverrides(current, next.ToArray());
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask RemoveUserOverrideAsync(string overrideId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            var current = _snapshot;
            var next = current.PersonalOverrides
                .Where(x => !string.Equals(x.Id, overrideId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            await PersistUserOverridesAsync(next, cancellationToken).ConfigureAwait(false);
            _snapshot = WithPersonalOverrides(current, next.ToArray());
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
            using var doc = JsonDocument.Parse(raw);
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

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            var current = _snapshot;
            var next = current.PersonalOverrides.ToList();
            foreach (var entry in valid)
            {
                int idx = next.FindIndex(x =>
                    string.Equals(x.Id, entry.Id, StringComparison.OrdinalIgnoreCase) ||
                    (string.Equals(x.EngineId, entry.EngineId, StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(x.MatchGameFolder ?? string.Empty, entry.MatchGameFolder ?? string.Empty, StringComparison.OrdinalIgnoreCase)));
                if (idx >= 0) next[idx] = entry;
                else next.Add(entry);
            }

            await PersistUserOverridesAsync(next, cancellationToken).ConfigureAwait(false);
            _snapshot = WithPersonalOverrides(current, next.ToArray());
            return Result<int>.Ok(valid.Count);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<Result<int>> ExportUserOverridesAsync(string outputJsonPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(outputJsonPath))
        {
            return Result<int>.Fail(DiagnosticCode.IoError, "导出路径为空。");
        }

        var snapshot = _snapshot.PersonalOverrides;
        string fullOut = Path.GetFullPath(outputJsonPath);
        string? dir = Path.GetDirectoryName(fullOut);
        string tempPath = fullOut + $".{Guid.NewGuid():N}.tmp";
        try
        {
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            await using (var fs = File.Create(tempPath))
            {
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

        ApplyOverrideTiers(dict, snapshot.PersonalOverrides, folderName);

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

    private static CatalogSnapshot WithPersonalOverrides(CatalogSnapshot current, UserKeyOverride[] personal)
        => current with
        {
            PersonalOverrides = personal,
            EffectiveOverrides = MergeOverrides(personal, current.PackOverrides)
        };

    private CatalogSnapshot BuildSnapshot(
        SchemeCatalogDocument baseBuiltIn,
        UserKeyOverride[] personalOverrides,
        IReadOnlyList<JsonSchemePackStore.LoadedSchemePack> loadedPacks, long generation)
    {
        JsonSchemePackStore.LoadedSchemePack[] packsArray = loadedPacks is JsonSchemePackStore.LoadedSchemePack[] arr
            ? arr
            : loadedPacks.ToArray();

        SchemeCatalogDocument effectiveBuiltIn = MergeBuiltInSchemes(baseBuiltIn, packsArray);
        UserKeyOverride[] packOverrides = packsArray.SelectMany(static p => p.Document.Overrides ?? []).ToArray();
        UserKeyOverride[] effectiveOverrides = MergeOverrides(personalOverrides, packOverrides);
        SchemePackSummary[] summaries = packsArray.Select(static p => p.Summary).ToArray();
        IReadOnlyDictionary<string, JsonElement>[] engineSchemes = packsArray
            .Where(static p => p.Document.EngineSchemes is { Count: > 0 })
            .Select(static p => p.Document.EngineSchemes!)
            .ToArray();

        return new CatalogSnapshot(
            baseBuiltIn,
            personalOverrides,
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

    private static UserKeyOverride[] MergeOverrides(UserKeyOverride[] personal, UserKeyOverride[] fromPacks)
    {
        if (fromPacks.Length == 0) return personal;
        var personalIds = personal.Select(static x => x.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. personal, .. fromPacks.Where(x => !personalIds.Contains(x.Id))];
    }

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

    private async ValueTask PersistUserOverridesAsync(List<UserKeyOverride> list, CancellationToken cancellationToken)
    {
        string? dir = Path.GetDirectoryName(_userOverridesPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = _userOverridesPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var fs = File.Create(tempPath))
            {
                await JsonSerializer.SerializeAsync(fs, list, JsonOptions, cancellationToken).ConfigureAwait(false);
                await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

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
