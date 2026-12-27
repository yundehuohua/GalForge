using GalForge.Core.Operations;

namespace GalForge.Core.Catalog;

public enum RuntimeKeyExtractionMode
{
    Auto,
    MemoryScan,
    DllInjection,
    ProxyDll,
    Offline
}

public sealed record RuntimeKeyExtractionRequest(
    string GameFolder,
    string ExecutablePath,
    string? ArchivePath,
    string FormatId,
    string KeyName,
    string EngineFamily,
    string? FormatHint = null,
    string? Arguments = null,
    int StartupDelayMilliseconds = 8000,
    long MaxScanBytes = 512L * 1024 * 1024,
    RuntimeKeyExtractionMode Mode = RuntimeKeyExtractionMode.Auto,
    string? ProbeDllPath = null);

public sealed record RuntimeKeyCandidate(
    string Value,
    string Source,
    string Evidence,
    double Confidence,
    bool Verified,
    int Occurrences = 1)
{
    public const double StrongVerificationThreshold = 0.9;

    public bool IsStronglyVerified => Verified && Confidence >= StrongVerificationThreshold;

    public override string ToString() =>
        $"[{(Verified ? "verified" : "unverified")} {Confidence:P0}] {Source}";
}

public sealed record RuntimeKeyValidation(
    bool IsValid,
    bool Strong,
    string Evidence,
    double Confidence = 0.95)
{
    public static readonly RuntimeKeyValidation Invalid = new(false, false, string.Empty, 0.0);

    public bool IsStronglyVerified =>
        IsValid && Confidence >= RuntimeKeyCandidate.StrongVerificationThreshold;
}

public static class SecretMasking
{
    public static string Mask(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        string trimmed = value.Trim();
        if (trimmed.Length >= 32 && trimmed.Length % 2 == 0 && trimmed.All(Uri.IsHexDigit))
        {
            return $"{trimmed[..4]}…{trimmed[^4..]}";
        }
        return new string('●', Math.Min(8, Math.Max(4, value.Length)));
    }
}

public sealed record RuntimeKeyExtractionReport(
    int ProcessId,
    string ExecutablePath,
    bool AttachedToExistingProcess,
    long BytesScanned,
    bool ScanBudgetReached,
    IReadOnlyList<RuntimeKeyCandidate> Candidates,
    IReadOnlyList<string> Diagnostics,
    string Strategy = "memory-scan",
    int InstrumentationEvents = 0);

public interface IRuntimeKeyExtractor
{
    ValueTask<Result<RuntimeKeyExtractionReport>> ExtractAsync(
        RuntimeKeyExtractionRequest request,
        OperationContext context);
}
