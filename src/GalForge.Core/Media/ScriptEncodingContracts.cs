using GalForge.Core.Operations;

namespace GalForge.Core.Media;

public sealed record ScriptEncodeOptions(
    string? Variant = null,
    string? EncodingName = null,
    bool Compress = false,
    IReadOnlyDictionary<string, string>? ExtraOptions = null);

public sealed record ScriptEncodeSummary(
    string FormatId,
    string OutputPath,
    int EntryCount,
    long OutputBytes);

public sealed record ScriptBatchFailure(string RelativePath, string InputPath, DiagnosticMessage Error);

public sealed record ScriptBatchResult(
    IReadOnlyList<ScriptEncodeSummary> Succeeded,
    IReadOnlyList<ScriptBatchFailure> Failed,
    IReadOnlyList<string> Skipped);

public interface ITextEncoder
{
    string FormatId { get; }
    string DisplayName { get; }
    string EngineFamily { get; }
    string DefaultExtension { get; }
    IReadOnlyList<string> SupportedExtensions { get; }
    bool RequiresOriginalTemplate { get; }
    bool SupportsCompression { get; }
    IReadOnlyList<string> SupportedVariants { get; }
    IReadOnlyList<string> SupportedEncodings { get; }

    ValueTask<Result<byte[]>> EncodeAsync(
        string scriptText,
        ReadOnlyMemory<byte>? originalTemplate,
        ScriptEncodeOptions options,
        OperationContext context);
}
