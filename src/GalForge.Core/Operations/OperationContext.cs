using GalForge.Core.Archives;

namespace GalForge.Core.Operations;

public sealed class OperationContext
{
    public static OperationContext Default { get; } = new();

    public CancellationToken CancellationToken { get; init; }
    public IProgress<OperationProgress>? Progress { get; init; }
    public ResourceLimits Limits { get; init; } = ResourceLimits.Default;
    public ICompanionResolver? CompanionResolver { get; init; }
    public IDiagnosticSink Diagnostics { get; init; } = NullDiagnosticSink.Instance;
    public IKeyMaterialProvider Keys { get; init; } = EmptyKeyMaterialProvider.Instance;
    public string? TempDirectory { get; init; }

    public OperationContext WithCompanionResolver(ICompanionResolver? resolver) => Copy(resolver, Progress);

    public OperationContext WithProgress(IProgress<OperationProgress>? progress) => Copy(CompanionResolver, progress);

    private OperationContext Copy(ICompanionResolver? resolver, IProgress<OperationProgress>? progress) => new()
    {
        CancellationToken = CancellationToken,
        Progress = progress,
        Limits = Limits,
        CompanionResolver = resolver,
        Diagnostics = Diagnostics,
        Keys = Keys,
        TempDirectory = TempDirectory
    };
}

public readonly struct Result
{
    public bool IsSuccess { get; }
    public DiagnosticMessage? Error { get; }

    private Result(bool isSuccess, DiagnosticMessage? error)
    {
        IsSuccess = isSuccess;
        Error = error;
    }

    public static Result Ok() => new(true, null);

    public static Result Fail(DiagnosticMessage error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new(false, error);
    }

    public static Result Fail(
        DiagnosticCode code,
        string message,
        string? source = null,
        string? detail = null,
        ProtectionRequirement? requirement = null)
        => new(false, DiagnosticMessage.Error(code, message, source, detail, requirement));

    public Result<TOut> MapFailure<TOut>() => Result<TOut>.Fail(
        Error ?? DiagnosticMessage.Error(DiagnosticCode.IoError, "Unknown failure."));
}

public readonly struct Result<T>
{
    private readonly T? _value;
    public bool IsSuccess { get; }
    public DiagnosticMessage? Error { get; }

    public T Value => IsSuccess
        ? _value!
        : throw new InvalidOperationException($"Cannot access Value of failed Result: {Error?.Code} - {Error?.Message}");

    private Result(bool isSuccess, T? value, DiagnosticMessage? error)
    {
        IsSuccess = isSuccess;
        _value = value;
        Error = error;
    }

    public static Result<T> Ok(T value) => new(true, value, null);

    public static Result<T> Fail(DiagnosticMessage error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new(false, default, error);
    }

    public static Result<T> Fail(
        DiagnosticCode code,
        string message,
        string? source = null,
        string? detail = null,
        ProtectionRequirement? requirement = null)
        => new(false, default, DiagnosticMessage.Error(code, message, source, detail, requirement));

    public Result<TOut> MapFailure<TOut>() => Result<TOut>.Fail(
        Error ?? DiagnosticMessage.Error(DiagnosticCode.IoError, "Unknown failure."));
}
