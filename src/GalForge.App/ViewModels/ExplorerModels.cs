using GalForge.Core.Vfs;

namespace GalForge.App.ViewModels;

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
    Text,
    Binary,
    Error
}

public sealed record BreadcrumbSegment(VfsTreeNodeViewModel Node, string Label, bool IsLast);

public sealed record FolderSummary(
    string Title,
    string Path,
    int Total,
    int Directories,
    int Archives,
    int ProtectedArchives,
    int Images,
    int Audio,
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
