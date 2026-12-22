using System.Text.Json;
using System.Text.Json.Serialization;
using GalForge.Core.Catalog;
using GalForge.Core.Operations;

namespace GalForge.Infrastructure.Catalog;

public sealed class JsonSchemeCatalog : ISchemeCatalog
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private sealed record CatalogSnapshot(SchemeCatalogDocument BuiltIn, UserKeyOverride[] UserOverrides);

    private readonly string _builtInPath;
    private readonly string _userOverridesPath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile CatalogSnapshot _snapshot = new(new(1, string.Empty, Array.Empty<SchemeCatalogEntry>()), []);

    public SchemeCatalogDocument BuiltIn => _snapshot.BuiltIn;
    public IReadOnlyList<UserKeyOverride> UserOverrides => _snapshot.UserOverrides;

    public JsonSchemeCatalog(string? builtInPath = null, string? userOverridesPath = null)
    {
        _builtInPath = builtInPath ?? Path.Combine(AppContext.BaseDirectory, "data", "schemes.builtin.json");
        _userOverridesPath = userOverridesPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GalForge",
            "schemes.user.json");
    }

    public async ValueTask ReloadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SchemeCatalogDocument newBuiltIn = _snapshot.BuiltIn;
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

            // Single atomic snapshot swap so readers never see mixed-generation state.
            _snapshot = new CatalogSnapshot(newBuiltIn, newOverrides);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask SaveUserOverrideAsync(UserKeyOverride keyOverride, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keyOverride);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = _snapshot;
            var next = current.UserOverrides.ToList();
            int idx = next.FindIndex(x => string.Equals(x.Id, keyOverride.Id, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) next[idx] = keyOverride;
            else next.Add(keyOverride);

            await PersistUserOverridesAsync(next, cancellationToken).ConfigureAwait(false);
            _snapshot = new CatalogSnapshot(current.BuiltIn, next.ToArray());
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
            var current = _snapshot;
            var next = current.UserOverrides
                .Where(x => !string.Equals(x.Id, overrideId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            await PersistUserOverridesAsync(next, cancellationToken).ConfigureAwait(false);
            _snapshot = new CatalogSnapshot(current.BuiltIn, next.ToArray());
        }
        finally
        {
            _gate.Release();
        }
    }

    public IKeyMaterialProvider BuildKeyProvider(string? gameFolderPath = null, IKeyMaterialProvider? extraKeys = null)
    {
        var snapshot = _snapshot.UserOverrides;
        var dict = new DictionaryKeyMaterialProvider();
        string? folderName = string.IsNullOrWhiteSpace(gameFolderPath)
            ? null
            : Path.GetFileName(gameFolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

        foreach (var item in snapshot.Where(x => string.IsNullOrWhiteSpace(x.MatchGameFolder)))
        {
            ApplyOverride(dict, item);
        }

        if (!string.IsNullOrWhiteSpace(folderName))
        {
            foreach (var item in snapshot.Where(x =>
                         !string.IsNullOrWhiteSpace(x.MatchGameFolder) &&
                         folderName.Contains(x.MatchGameFolder, StringComparison.OrdinalIgnoreCase)))
            {
                ApplyOverride(dict, item);
            }
        }

        return extraKeys is null ? dict : new CompositeKeyMaterialProvider(extraKeys, dict);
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
