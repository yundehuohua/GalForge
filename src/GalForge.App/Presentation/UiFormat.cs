using System.Text;
using System.Text.RegularExpressions;
using GalForge.Core.Archives;
using GalForge.Core.Catalog;
using GalForge.Core.Operations;
using GalForge.Core.Vfs;

namespace GalForge.App.Presentation;

public static partial class UiFormat
{
    public static string Size(long? bytes)
    {
        if (!bytes.HasValue) return "—";
        double b = bytes.Value;
        string[] u = ["B", "KB", "MB", "GB", "TB"];
        int i = 0;
        while (b >= 1024 && i < u.Length - 1) { b /= 1024; i++; }
        return i == 0 ? $"{bytes.Value:N0} B" : $"{b:0.#} {u[i]}";
    }

    public static string TextPreviewLimit(long bytes) => $"仅读取前 {Size(bytes)}，请解包获取完整文本";

    public static bool IsContainer(VfsNode n) =>
        n.Kind is VfsNodeKind.Directory or VfsNodeKind.Archive ||
        (n.Capabilities & ArchiveEntryCapabilities.NestedArchive) != 0;

    public static bool IsProtected(VfsNode n) =>
        (n.Capabilities & ArchiveEntryCapabilities.Protected) != 0;

    public static bool IsUnavailable(VfsNode n) =>
        n.Metadata?.ContainsKey("unavailableReason") == true;

    public static bool IsListExportable(VfsNode node) =>
        !IsUnavailable(node) && (node.IsCompanionGroup ||
            (node.Kind is VfsNodeKind.File or VfsNodeKind.ArchiveEntry && !IsContainer(node)));

    public static bool CanSendToStudio(VfsNode? node) =>
        IsSpriteMetadata(node) ||
        (node is not null && IsListExportable(node) &&
         (node.Capabilities & ArchiveEntryCapabilities.PreviewImage) != 0);

    public static bool IsSpriteMetadata(VfsNode? node) =>
        node is not null && !IsUnavailable(node) && !IsProtected(node) &&
        node.Kind != VfsNodeKind.Directory &&
        (node.Capabilities & ArchiveEntryCapabilities.SpriteMetadata) != 0;

    public static string FolderPath(VfsNode folder, string? openedRootPath = null)
    {
        if (folder.ParentId is null && !string.IsNullOrWhiteSpace(openedRootPath))
            return Path.TrimEndingDirectorySeparator(openedRootPath);

        // VFS paths use '/' for the root. Keep breadcrumb labels independent of host paths.
        string path = folder.DisplayPath.TrimEnd('/', '\\');
        return path.Length == 0 ? folder.Name : path;
    }

    public static string ExtractListLabel(int count, bool isArchive) =>
        isArchive ? $"解包当前列表 ({count:N0})" : $"导出当前列表 ({count:N0})";

    public static string ExtractCountLabel(int count, bool isArchive) =>
        isArchive ? $"可解包文件 {count:N0}" : $"可导出文件 {count:N0}";

    public static string IconKey(VfsNode? n) => n switch
    {
        null => "Icon.File",
        { Kind: VfsNodeKind.Directory } => "Icon.Folder",
        _ when IsContainer(n) => IsProtected(n) ? "Icon.ArchiveLock" : "Icon.Archive",
        _ when IsUnavailable(n) => "Icon.File",
        _ when (n.Capabilities & ArchiveEntryCapabilities.SpriteMetadata) != 0 => "Icon.Layers",
        _ when (n.Capabilities & ArchiveEntryCapabilities.PreviewImage) != 0 => "Icon.Image",
        _ when (n.Capabilities & ArchiveEntryCapabilities.PreviewVideo) != 0 => "Icon.Video",
        _ when (n.Capabilities & ArchiveEntryCapabilities.PreviewAudio) != 0 => "Icon.Audio",
        _ when (n.Capabilities & ArchiveEntryCapabilities.PreviewText) != 0 => "Icon.Text",
        _ => "Icon.File"
    };

    public static string KindLabel(VfsNode? n) => n switch
    {
        null => string.Empty,
        { Kind: VfsNodeKind.Directory } => "目录",
        _ when n.IsCompanionGroup => "模型资源组",
        _ when IsContainer(n) && !IsProtected(n) && (n.Capabilities & ArchiveEntryCapabilities.SpriteMetadata) != 0 => "立绘容器",
        _ when IsContainer(n) => IsProtected(n) ? "加密封包" : "封包",
        _ when IsUnavailable(n) => "不可提取",
        { Size: 0 } => "空文件",
        _ when (n.Capabilities & (ArchiveEntryCapabilities.PreviewImage | ArchiveEntryCapabilities.SpriteMetadata)) ==
               (ArchiveEntryCapabilities.PreviewImage | ArchiveEntryCapabilities.SpriteMetadata) => "立绘图像",
        _ when (n.Capabilities & ArchiveEntryCapabilities.PreviewImage) != 0 => "图像",
        _ when (n.Capabilities & ArchiveEntryCapabilities.PreviewVideo) != 0 => "视频",
        _ when (n.Capabilities & ArchiveEntryCapabilities.PreviewAudio) != 0 => "音频",
        _ when (n.Capabilities & ArchiveEntryCapabilities.SpriteMetadata) != 0 => "立绘元数据",
        _ when (n.Capabilities & ArchiveEntryCapabilities.PreviewText) != 0 => "文本",
        _ => Path.GetExtension(n.Name) is { Length: > 1 } ext ? ext[1..].ToUpperInvariant() : "文件"
    };

    public static string StatusLabel(EngineSupportStatus s) => s switch
    {
        EngineSupportStatus.Supported => "已支持",
        EngineSupportStatus.PartiallySupported => "部分支持",
        EngineSupportStatus.ProtectedResource => "需密钥",
        EngineSupportStatus.UnsupportedVariant => "暂不支持",
        _ => "未知"
    };

    public static string SeverityLabel(DiagnosticSeverity s) => s switch
    {
        DiagnosticSeverity.Error => "错误",
        DiagnosticSeverity.Warning => "警告",
        _ => "信息"
    };

    [GeneratedRegex(@"^\s*(\d+)\s*hex", RegexOptions.IgnoreCase)]
    private static partial Regex HexLenRegex();

    public static bool TryGetHexLength(string? formatHint, out int length)
    {
        length = 0;
        var m = formatHint is null ? null : HexLenRegex().Match(formatHint);
        return m is { Success: true } && int.TryParse(m.Groups[1].Value, out length) && length > 0;
    }

    public static string LocalizeFormatHint(string? hint) =>
        TryGetHexLength(hint, out int n)
            ? $"{n} 位十六进制字符（{n / 2} 字节），可包含空格或 0x 前缀"
            : string.IsNullOrWhiteSpace(hint) ? "请参考该游戏的密钥说明" : hint;

    public static string MaskSecret(string value) => SecretMasking.Mask(value);

    /// <summary>Strips whitespace, commas, '-', ':', and 0x prefixes. Never logs the value.</summary>
    public static string NormalizeHex(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c == '0' && i + 1 < raw.Length && (raw[i + 1] is 'x' or 'X')) { i++; continue; }
            if (char.IsWhiteSpace(c) || c is ',' or '-' or ':') continue;
            sb.Append(c);
        }
        return sb.ToString();
    }

    public static bool IsKeyError(DiagnosticMessage e) =>
        e.Requirement is not null || e.Code is DiagnosticCode.KeyRequired or DiagnosticCode.ProtectedResource;

    public static string LocalizeDiagnostic(DiagnosticMessage d, string? subject = null)
    {
        string s = subject ?? d.Source ?? "该资源";
        string p = d.Requirement?.RequiredParameters.FirstOrDefault() is { } prm ? $"（参数 {prm.KeyName}）" : string.Empty;
        if (d.Requirement?.EngineId == "audio.cri.hca")
            return d.Code == DiagnosticCode.KeyRequired
                ? $"「{s}」需要 HCA 密钥。请在「密钥配置」中选择 CRIWARE HCA Audio，填写此作品的 hca_key。"
                : $"「{s}」的 hca_key 格式有误。请使用非零十进制整数或带 0x 前缀的十六进制整数。";
        return d.Code switch
        {
            DiagnosticCode.KeyRequired => $"「{s}」已加密，需要密钥{p}。请在右侧面板点击「前往填写此封包密钥」。",
            DiagnosticCode.ProtectedResource => $"「{s}」的密钥格式不正确或与该封包不匹配{p}。",
            DiagnosticCode.UnsupportedFormat => $"「{s}」是暂不支持的格式。",
            DiagnosticCode.UnsupportedVariant => $"「{s}」属于暂不支持的格式变体。",
            DiagnosticCode.MalformedData => $"「{s}」数据损坏或结构不符：{d.Message}",
            DiagnosticCode.ResourceLimitExceeded => $"「{s}」超出安全资源限制：{d.Message}",
            DiagnosticCode.MissingCompanion => $"「{s}」缺少配套文件：{d.Message}",
            _ => d.Message
        };
    }

    public static string HexDump(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder();
        for (int off = 0; off < data.Length; off += 16)
        {
            var row = data.Slice(off, Math.Min(16, data.Length - off));
            sb.Append(off.ToString("X4")).Append("  ");
            for (int i = 0; i < 16; i++) sb.Append(i < row.Length ? row[i].ToString("X2") + " " : "   ");
            sb.Append(" |");
            foreach (byte b in row) sb.Append(b is >= 0x20 and < 0x7F ? (char)b : '.');
            sb.AppendLine("|");
        }
        return sb.ToString();
    }
}
