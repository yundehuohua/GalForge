using System.Text.Json.Serialization;
using GalForge.Core.Vfs;

namespace GalForge.App.ViewModels;

public enum EntrySortColumn
{
    Name,
    Type,
    Size
}

public sealed record RecentPathEntry(string FullPath, bool IsDirectory, DateTimeOffset LastOpenedUtc)
{
    [JsonIgnore]
    public string DisplayName => Path.GetFileName(Path.TrimEndingDirectorySeparator(FullPath))
        is { Length: > 0 } name ? name : FullPath;
    [JsonIgnore]
    public string KindLabel => IsDirectory ? "目录" : "文件";
}

public enum InspectorState
{
    None,
    FolderSummary,
    Directory,
    Archive,
    ProtectedArchive,
    EngineInfo,
    Loading,
    Image,
    Audio,
    Video,
    Text,
    Binary,
    Error
}

public sealed record BreadcrumbSegment(VfsTreeNodeViewModel Node, string Label, bool IsLast);

public sealed record RuntimeKeyCandidateView(
    string Value,
    string MaskedValue,
    string Source,
    string Evidence,
    bool Verified,
    string BadgeText,
    double Confidence)
{
    public string ConfidenceText => $"{Confidence * 100:0}%";

    public override string ToString() => $"{MaskedValue} ({BadgeText}) — {Source}";
}

public sealed record FolderSummary(
    string Title,
    string Path,
    int Total,
    int Directories,
    int Archives,
    int ProtectedArchives,
    int Images,
    int Audio,
    int Videos,
    int Texts,
    int Others,
    string TotalSizeText);

public sealed record ProtectionHint(
    VfsNodeId? NodeId,
    string NodeName,
    string EngineFamily,
    string FormatId,
    string SchemeName,
    string KeyName,
    string KeyDisplayName,
    string FormatHint,
    string Explanation,
    bool KeyAlreadyConfigured,
    string? SiblingSuggestion,
    string? TechnicalDetail,
    string? KeyGuide = null)
{
    public bool HasSiblingSuggestion => !string.IsNullOrEmpty(SiblingSuggestion);
    public bool HasTechnicalDetail => !string.IsNullOrEmpty(TechnicalDetail);
    public bool HasKeyGuide => !string.IsNullOrEmpty(KeyGuide);
    public bool CanRetry => NodeId is not null;
    public string RetryLabel => KeyAlreadyConfigured ? "已检测到保存的密钥，重试打开" : "已填写密钥，重试打开";
}
