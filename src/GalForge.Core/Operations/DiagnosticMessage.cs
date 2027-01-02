namespace GalForge.Core.Operations;

public enum DiagnosticSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2
}

public enum DiagnosticCode
{
    Ok = 0,
    UnsupportedFormat = 100,
    ProtectedResource = 101,
    KeyRequired = 102,
    UnsupportedVariant = 103,
    MalformedData = 104,
    MissingCompanion = 105,
    AmbiguousMatch = 106,
    ResourceLimitExceeded = 107,
    PathValidationFailed = 108,
    CollisionDetected = 109,
    IoError = 110,
    Cancelled = 111,
    ExternalToolDisabled = 112,
    ExternalToolFailed = 113,
    InvalidProject = 114,
    VerificationRequired = 115,
    InvalidInput = 116
}

public sealed record DiagnosticMessage(
    DiagnosticCode Code,
    DiagnosticSeverity Severity,
    string Message,
    string? Source = null,
    string? Detail = null,
    ProtectionRequirement? Requirement = null)
{
    public static DiagnosticMessage Info(string message, string? source = null)
        => new(DiagnosticCode.Ok, DiagnosticSeverity.Info, message, source);

    public static DiagnosticMessage Warn(DiagnosticCode code, string message, string? source = null, string? detail = null)
        => new(code, DiagnosticSeverity.Warning, message, source, detail);

    public static DiagnosticMessage Error(
        DiagnosticCode code,
        string message,
        string? source = null,
        string? detail = null,
        ProtectionRequirement? requirement = null)
        => new(code, DiagnosticSeverity.Error, message, source, detail, requirement);
}
