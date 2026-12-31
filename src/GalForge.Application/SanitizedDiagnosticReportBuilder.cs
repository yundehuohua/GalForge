using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using GalForge.Core.Archives;
using GalForge.Core.Catalog;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using GalForge.Infrastructure.IO;

namespace GalForge.Application;

/// <summary>
/// Builds a concise Markdown report that can be pasted into a public issue. It contains only
/// safe metadata: version, OS, bare file name, byte length, a bounded header hex dump, format
/// probe candidates and redacted diagnostics. Absolute paths are reduced to bare file names.
/// </summary>
public static partial class SanitizedDiagnosticReportBuilder
{
    /// <summary>Maximum number of header bytes included in the hex dump.</summary>
    public const int MaxHeaderBytes = 64;
    private const int MaxProbeCandidates = 10;
    private const int MaxDiagnosticMessages = 20;
    private const int MaxMessageChars = 500;

    public sealed record Input
    {
        public string? Version { get; init; }
        public string? FileName { get; init; }
        public long? FileLength { get; init; }
        public ReadOnlyMemory<byte> Header { get; init; }
        public IReadOnlyList<Candidate>? Candidates { get; init; }
        public string? InspectionSummary { get; init; }
        public IReadOnlyList<EngineInspectionItem>? DetectedEngines { get; init; }
        public IReadOnlyList<DiagnosticMessage>? Diagnostics { get; init; }
    }

    public sealed record Candidate(string FormatId, string DisplayName, string EngineFamily, string ProbeKind, double Confidence);

    /// <summary>Reduces any path spelling to its bare file name; handles both separators on every platform.</summary>
    public static string BareFileName(string? nameOrPath)
    {
        if (string.IsNullOrWhiteSpace(nameOrPath)) return string.Empty;
        string trimmed = nameOrPath.Trim();
        int cut = trimmed.LastIndexOfAny(['/', '\\']);
        string bare = cut >= 0 ? trimmed[(cut + 1)..].Trim() : trimmed;
        return bare is "." or ".." ? string.Empty : bare;
    }

    /// <summary>
    /// Replaces Windows drive paths, UNC shares and Unix user directories with
    /// <c>&lt;path&gt;/&lt;file name&gt;</c> so usernames, drive letters and directory segments never survive.
    /// Already-redacted tokens are preserved, so the operation is idempotent.
    /// </summary>
    public static string RedactPaths(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        string result = UncPathRegex().Replace(text, RedactMatch);
        result = DrivePathRegex().Replace(result, RedactMatch);
        // Catch backslash remainders left by directory names containing spaces ("Program Files\Game\...").
        result = RelativeWindowsPathRegex().Replace(result, RedactMatch);
        result = UnixPathRegex().Replace(result, RedactMatch);
        return result;
    }

    private static string RedactMatch(Match m)
    {
        // A path ending in a separator names a directory, not a file: keep no segment at all.
        if (m.Value.EndsWith('\\') || m.Value.EndsWith('/')) return "<path>";
        string bare = BareFileName(m.Value);
        return bare.Length > 0 ? "<path>/" + bare : "<path>";
    }

    /// <summary>
    /// Classic <c>0000: hex… ascii</c> rows of 16 bytes. Only printable ASCII (0x20–0x7E) is
    /// shown verbatim; every other byte becomes '.'. Empty input yields an empty string.
    /// </summary>
    public static string FormatHexDump(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return string.Empty;
        var sb = new StringBuilder();
        for (int offset = 0; offset < data.Length; offset += 16)
        {
            var row = data.Slice(offset, Math.Min(16, data.Length - offset));
            if (offset > 0) sb.Append('\n');
            sb.Append(offset.ToString("X4", CultureInfo.InvariantCulture)).Append(": ");
            for (int i = 0; i < 16; i++)
            {
                if (i == 8) sb.Append(' ');
                if (i < row.Length) sb.Append(row[i].ToString("X2", CultureInfo.InvariantCulture)).Append(' ');
                else sb.Append("   ");
            }
            sb.Append(' ');
            foreach (byte b in row) sb.Append(b is >= 0x20 and <= 0x7E ? (char)b : '.');
        }
        return sb.ToString();
    }

    /// <summary>
    /// Runs <see cref="FormatRegistry.ProbeAll"/> on a bounded header copy and keeps the top
    /// candidates. Never throws for malformed data; an unreadable header simply yields no candidates.
    /// </summary>
    public static IReadOnlyList<Candidate> ProbeCandidates(
        FormatRegistry registry,
        string fileName,
        ReadOnlyMemory<byte> header,
        long? fileLength = null,
        ResourceLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        string bare = BareFileName(fileName);
        if (bare.Length == 0) return [];
        limits ??= ResourceLimits.Default;
        try
        {
            long length = Math.Max(fileLength ?? header.Length, header.Length);
            using var full = new MemoryBinarySource(header);
            // Probes may check the total length; present the real size while only the header is readable.
            IBinarySource source = length > header.Length ? new HeaderOnlySource(full, length) : full;
            var matches = registry.ProbeAll(bare, source, limits);
            return matches.Take(MaxProbeCandidates)
                .Select(m => new Candidate(
                    m.Result.FormatId,
                    m.Probe.DisplayName,
                    m.Probe.EngineFamily,
                    DescribeProbeKind(m.Probe),
                    m.Result.Confidence))
                .ToArray();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return [];
        }
    }

    public static string Build(Input input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var sb = new StringBuilder();
        sb.AppendLine("## GalForge 诊断报告（已脱敏）");
        sb.AppendLine();
        sb.Append("- GalForge 版本：").AppendLine(Inline(input.Version, "未知"));
        sb.Append("- 操作系统：").Append(Inline(RuntimeInformation.OSDescription, "未知"));
        sb.Append("（").Append(RuntimeInformation.ProcessArchitecture.ToString()).AppendLine("）");

        string bare = BareFileName(input.FileName);
        if (bare.Length > 0)
        {
            sb.Append("- 文件名：`").Append(Inline(bare)).AppendLine("`");
            sb.Append("- 文件大小：").AppendLine(input.FileLength is { } length
                ? length.ToString("N0", CultureInfo.InvariantCulture) + " 字节"
                : "未知");
        }
        else
        {
            sb.AppendLine("- 文件名：未选择文件");
        }

        sb.AppendLine();
        sb.Append("### 文件头（前 ").Append(MaxHeaderBytes).AppendLine(" 字节）");
        sb.AppendLine();
        sb.AppendLine("```text");
        string dump = FormatHexDump(input.Header.Span[..Math.Min(MaxHeaderBytes, input.Header.Length)]);
        sb.AppendLine(dump.Length > 0 ? dump : bare.Length > 0 ? "（无法读取文件头或文件为空）" : "（未选择文件）");
        sb.AppendLine("```");

        sb.AppendLine();
        sb.AppendLine("### 格式识别候选");
        sb.AppendLine();
        if (input.Candidates is { Count: > 0 } candidates)
        {
            sb.AppendLine("| FormatId | 名称 | 引擎 | 类型 | 置信度 |");
            sb.AppendLine("| :--- | :--- | :--- | :--- | ---: |");
            foreach (var c in candidates.Take(MaxProbeCandidates))
            {
                sb.Append("| ").Append(Inline(c.FormatId))
                    .Append(" | ").Append(Inline(c.DisplayName))
                    .Append(" | ").Append(Inline(c.EngineFamily))
                    .Append(" | ").Append(Inline(c.ProbeKind))
                    .Append(" | ").Append(c.Confidence.ToString("0.##", CultureInfo.InvariantCulture))
                    .AppendLine(" |");
            }
        }
        else
        {
            sb.AppendLine("（无匹配候选）");
        }

        string summary = Inline(input.InspectionSummary);
        var engines = input.DetectedEngines;
        if (summary.Length > 0 || engines is { Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("### 引擎识别摘要");
            sb.AppendLine();
            if (summary.Length > 0) sb.Append("- ").AppendLine(summary);
            if (engines is not null)
            {
                foreach (var item in engines.Take(MaxProbeCandidates))
                {
                    sb.Append("- ").Append(Inline(item.FormatId))
                        .Append("（").Append(Inline(item.EngineFamily)).Append("） · ")
                        .Append(item.Status.ToString())
                        .Append(" · 置信度 ").AppendLine(item.Confidence.ToString("0.##", CultureInfo.InvariantCulture));
                }
            }
        }

        sb.AppendLine();
        sb.Append("### 最近诊断信息（最多 ").Append(MaxDiagnosticMessages).AppendLine(" 条）");
        sb.AppendLine();
        var diagnostics = input.Diagnostics;
        if (diagnostics is { Count: > 0 })
        {
            foreach (var d in diagnostics.Take(MaxDiagnosticMessages))
            {
                sb.Append("- [").Append(d.Severity.ToString()).Append("][").Append(d.Code.ToString()).Append("] ");
                if (!string.IsNullOrEmpty(d.Source)) sb.Append(Inline(d.Source)).Append(": ");
                sb.AppendLine(Inline(d.Message));
                if (!string.IsNullOrEmpty(d.Detail)) sb.Append("  - ").AppendLine(Inline(d.Detail));
            }
        }
        else
        {
            sb.AppendLine("（暂无诊断信息）");
        }

        return sb.ToString();
    }

    private static string DescribeProbeKind(IFormatProbe probe) => probe switch
    {
        IArchiveFormat => "归档",
        IImageDecoder => "图像",
        IAudioDecoder => "音频",
        ISpriteMetadataReader => "立绘元数据",
        ITextDecoder => "文本/脚本",
        ISkeletonAnimationProvider => "骨骼动画",
        _ => "其他"
    };

    /// <summary>Redacts paths, strips line breaks and table/control characters, and caps the length.</summary>
    private static string Inline(string? text, string fallback = "")
    {
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        string redacted = RedactPaths(text);
        var sb = new StringBuilder(Math.Min(redacted.Length, MaxMessageChars));
        foreach (char ch in redacted)
        {
            if (sb.Length >= MaxMessageChars) break;
            if (ch is '\r' or '\n') sb.Append(' ');
            else if (ch == '|') sb.Append('/');
            else if (!char.IsControl(ch)) sb.Append(ch);
        }
        string result = sb.ToString().Trim();
        return result.Length > 0 ? result : fallback;
    }

    // UNC share paths: \\server\share\dir\file.bin (also tolerant of forward slashes).
    [GeneratedRegex(@"\\\\[^\s\\/]+[\\/][^\s""'<>|]*", RegexOptions.CultureInvariant)]
    private static partial Regex UncPathRegex();

    // Windows drive paths: C:\Users\Alice\Games\foo.xp3 or E:/Games/data.pak. The tail stops at
    // path punctuation so trailing sentence text (e.g. "（拒绝访问）") is preserved.
    [GeneratedRegex(@"[A-Za-z]:[\\/][^\s""'<>|，。；：（）()【】\[\]]*", RegexOptions.CultureInvariant)]
    private static partial Regex DrivePathRegex();

    // Backslash-separated remainders such as "Files\Game\data.xp3" left by a path containing
    // spaces. Segments may contain inner spaces but must end in a path character, so trailing
    // sentence spaces are never swallowed.
    [GeneratedRegex(@"[A-Za-z0-9._ -]*[A-Za-z0-9._-](?:\\[A-Za-z0-9._ -]*[A-Za-z0-9._-])+", RegexOptions.CultureInvariant)]
    private static partial Regex RelativeWindowsPathRegex();

    // Absolute Unix paths, including macOS /Users and Linux /home user directories.
    // The lookbehind keeps redaction idempotent for already-produced "<path>/name" tokens,
    // and the letter start avoids eating sentence-ending punctuation such as "failed./home/...".
    [GeneratedRegex(@"(?<!<path>)/[A-Za-z][A-Za-z0-9._-]*(?:/[^\s""'<>|]*)?", RegexOptions.CultureInvariant)]
    private static partial Regex UnixPathRegex();

    /// <summary>Presents the real file length to probes while only the captured header is readable.</summary>
    private sealed class HeaderOnlySource(MemoryBinarySource header, long length) : IBinarySource
    {
        public long Length => length;

        public int ReadAt(long offset, Span<byte> destination) => header.ReadAt(offset, destination);

        public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
            => header.ReadAtAsync(offset, destination, cancellationToken);

        public IBinarySource Slice(long offset, long sliceLength) => header.Slice(offset, sliceLength);
        public Stream OpenRead() => header.OpenRead();
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}