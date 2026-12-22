namespace GalForge.Core.Operations;

public sealed record ResourceLimits
{
    public static ResourceLimits Default { get; } = new();

    public long MaxIndexBytes { get; init; } = 256L * 1024 * 1024;
    public int MaxEntryCount { get; init; } = 250_000;
    public int MaxImageDimension { get; init; } = 30_000;
    public long MaxDecodedImageBytes { get; init; } = 512L * 1024 * 1024;
    public int MaxNestingDepth { get; init; } = 4;
    public long MaxExtractionBytes { get; init; } = 16L * 1024 * 1024 * 1024;
    public long MaxTempDiskBytes { get; init; } = 2L * 1024 * 1024 * 1024;
    public long MaxMemoryCacheBytes { get; init; } = 256L * 1024 * 1024;
    public long MaxThumbnailCacheBytes { get; init; } = 128L * 1024 * 1024;
    public int MaxBatchCombinations { get; init; } = 5_000;
    public int MaxParallelism { get; init; } = Math.Clamp(Environment.ProcessorCount / 2, 1, 8);
    public long MaxProbeBytes { get; init; } = 64L * 1024;
    public long MaxMetadataBytes { get; init; } = 32L * 1024 * 1024;
}

public sealed record OperationProgress(
    string Stage,
    long Completed,
    long? Total = null,
    string? CurrentItem = null)
{
    public double? Fraction => Total is > 0 ? Math.Clamp((double)Completed / Total.Value, 0.0, 1.0) : null;
}

public sealed record ProtectionParameterSpec(
    string KeyName,
    string DisplayName,
    string Description,
    bool IsSecret = true,
    string? FormatHint = null);

public sealed record ProtectionRequirement(
    string EngineId,
    string SchemeName,
    string Explanation,
    IReadOnlyList<ProtectionParameterSpec> RequiredParameters);

public interface IKeyMaterialProvider
{
    bool TryGetValue(string engineId, string keyName, out string? value);
}

public sealed class EmptyKeyMaterialProvider : IKeyMaterialProvider
{
    public static readonly EmptyKeyMaterialProvider Instance = new();
    public bool TryGetValue(string engineId, string keyName, out string? value)
    {
        value = null;
        return false;
    }
}

public sealed class DictionaryKeyMaterialProvider : IKeyMaterialProvider
{
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

    public DictionaryKeyMaterialProvider(IEnumerable<KeyValuePair<string, string>>? entries = null)
    {
        if (entries is null) return;
        foreach (var (k, v) in entries)
        {
            _values[k] = v;
        }
    }

    public void Set(string keyName, string value) => _values[keyName] = value;
    public void SetForEngine(string engineId, string keyName, string value) => _values[$"{engineId}:{keyName}"] = value;

    public bool TryGetValue(string engineId, string keyName, out string? value)
    {
        if (_values.TryGetValue($"{engineId}:{keyName}", out value) && !string.IsNullOrEmpty(value))
        {
            return true;
        }

        if (_values.TryGetValue(keyName, out value) && !string.IsNullOrEmpty(value))
        {
            return true;
        }

        value = null;
        return false;
    }
}
