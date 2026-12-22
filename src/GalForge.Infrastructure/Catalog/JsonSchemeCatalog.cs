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

    private readonly string _builtInPath;
    private readonly string _userOverridesPath;
    private readonly List<UserKeyOverride> _userOverrides = new();
    private SchemeCatalogDocument _builtIn = new(1, string.Empty, Array.Empty<SchemeCatalogEntry>());

    public SchemeCatalogDocument BuiltIn => _builtIn;
    public IReadOnlyList<UserKeyOverride> UserOverrides => _userOverrides.ToArray();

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
        if (File.Exists(_builtInPath))
        {
            await using var stream = File.OpenRead(_builtInPath);
            var doc = await JsonSerializer.DeserializeAsync<SchemeCatalogDocument>(stream, JsonOptions, cancellationToken)
                .ConfigureAwait(false);
            if (doc is not null && doc.SchemaVersion == 1)
            {
                _builtIn = doc;
            }
        }

        _userOverrides.Clear();
        if (File.Exists(_userOverridesPath))
        {
            await using var stream = File.OpenRead(_userOverridesPath);
            var list = await JsonSerializer.DeserializeAsync<List<UserKeyOverride>>(stream, JsonOptions, cancellationToken)
                .ConfigureAwait(false);
            if (list is not null)
            {
                _userOverrides.AddRange(list);
            }
        }
    }

    public async ValueTask SaveUserOverrideAsync(UserKeyOverride keyOverride, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keyOverride);
        int idx = _userOverrides.FindIndex(x => string.Equals(x.Id, keyOverride.Id, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            _userOverrides[idx] = keyOverride;
        }
        else
        {
            _userOverrides.Add(keyOverride);
        }

        await PersistUserOverridesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask RemoveUserOverrideAsync(string overrideId, CancellationToken cancellationToken = default)
    {
        _userOverrides.RemoveAll(x => string.Equals(x.Id, overrideId, StringComparison.OrdinalIgnoreCase));
        await PersistUserOverridesAsync(cancellationToken).ConfigureAwait(false);
    }

    public IKeyMaterialProvider BuildKeyProvider(string? gameFolderPath = null, IKeyMaterialProvider? extraKeys = null)
    {
        var dict = new DictionaryKeyMaterialProvider();
        string? folderName = string.IsNullOrWhiteSpace(gameFolderPath)
            ? null
            : Path.GetFileName(gameFolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

        // Apply global overrides first, then folder-specific overrides so specific wins.
        foreach (var item in _userOverrides.Where(x => string.IsNullOrWhiteSpace(x.MatchGameFolder)))
        {
            ApplyOverride(dict, item);
        }

        if (!string.IsNullOrWhiteSpace(folderName))
        {
            foreach (var item in _userOverrides.Where(x =>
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

    private async ValueTask PersistUserOverridesAsync(CancellationToken cancellationToken)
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
                await JsonSerializer.SerializeAsync(fs, _userOverrides, JsonOptions, cancellationToken).ConfigureAwait(false);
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
