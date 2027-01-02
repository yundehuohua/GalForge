using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Infrastructure.IO;
using GalForge.Infrastructure.Security;
using GalForge.Infrastructure.Vfs;

namespace GalForge.Application;

public enum GlobalSearchMode { FileName = 0, ScriptText = 1 }
public enum GlobalSearchScope { RootRecursive = 0, CurrentLocation = 1 }

public sealed record GlobalSearchOptions(
    string Query,
    GlobalSearchMode Mode = GlobalSearchMode.FileName,
    GlobalSearchScope Scope = GlobalSearchScope.RootRecursive,
    bool UseRegex = false,
    bool CaseSensitive = false,
    int MaxResults = 500,
    int MaxArchiveDepth = 3,
    long MaxScriptBytes = 4L * 1024 * 1024,
    int MaxFilesScanned = 200_000);

public sealed record GlobalSearchHit(
    IReadOnlyList<string> ContainerSegments,
    string TargetEntryPath,
    string EntryName,
    string DisplayLocation,
    long? Size,
    string KindLabel,
    int? LineNumber = null,
    int? MatchStartIndex = null,
    int? MatchLength = null,
    string? MatchSnippet = null,
    string? DecoderFormatName = null);

public sealed record GlobalSearchProgress(int ArchivesOpened, int FilesScanned, int MatchesFound, string CurrentLocation);
public sealed record GlobalSearchSummary(int ArchivesOpened, int FilesScanned, int MatchesFound, bool Truncated, int ProtectedArchivesSkipped);

public sealed class GlobalSearchService(FormatRegistry registry)
{
    /// <summary>Callbacks run on the search worker. Cancellation propagates as OperationCanceledException.</summary>
    public Task<Result<GlobalSearchSummary>> SearchAsync(
        string rootPath, IReadOnlyList<string>? currentContainerSegments, GlobalSearchOptions options,
        OperationContext context, Action<GlobalSearchHit>? onHit = null, IProgress<GlobalSearchProgress>? progress = null)
    {
        string[] scope = options.Scope == GlobalSearchScope.CurrentLocation ? currentContainerSegments?.ToArray() ?? [] : [];
        return Task.Run(async () =>
        {
            if (string.IsNullOrWhiteSpace(options.Query))
                return Result<GlobalSearchSummary>.Fail(DiagnosticCode.InvalidInput, "请输入查找内容。");

            Regex? regex = null;
            if (options.UseRegex)
            {
                try
                {
                    var flags = RegexOptions.CultureInvariant | (options.CaseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
                    regex = new Regex(options.Query, flags, TimeSpan.FromSeconds(1));
                }
                catch (ArgumentException ex)
                {
                    return Result<GlobalSearchSummary>.Fail(DiagnosticCode.InvalidInput, $"正则表达式无效：{ex.Message}");
                }
            }

            var root = SafePathValidator.ValidateRootPath(rootPath);
            if (!root.IsSuccess) return root.MapFailure<GlobalSearchSummary>();
            GalForgeServices.EnsureCodePagesRegistered();
            var walk = new SearchWalk(registry, scope, options, context, regex, onHit, progress);
            try
            {
                return await walk.RunAsync(root.Value).ConfigureAwait(false);
            }
            catch (RegexMatchTimeoutException)
            {
                return Result<GlobalSearchSummary>.Fail(DiagnosticCode.InvalidInput, "正则表达式匹配超时，请简化表达式。");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                return Result<GlobalSearchSummary>.Fail(DiagnosticCode.IoError, ex.Message);
            }
        }, context.CancellationToken);
    }

    private sealed class SearchWalk(
        FormatRegistry registry, string[] scope, GlobalSearchOptions options, OperationContext context,
        Regex? regex, Action<GlobalSearchHit>? onHit, IProgress<GlobalSearchProgress>? progress)
    {
        private const long MaxNestedBytes = 64L * 1024 * 1024;
        private static readonly UTF8Encoding StrictUtf8 = new(false, true);
        private readonly HashSet<string> _archiveExtensions = registry.ArchiveFormats
            .Where(f => f is not ICompanionGroupFormat).SelectMany(f => f.KnownExtensions)
            .Where(ext => ext.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _scriptExtensions = registry.TextDecoders.SelectMany(d => d.KnownExtensions)
            .Concat(["", ".txt", ".ks", ".tjs", ".scn", ".ast", ".rpy", ".json", ".xml", ".ini", ".csv",
                ".s", ".scr", ".sinfo", ".mes", ".bsi", "._bsi", ".ybn", ".mjo", ".cst", ".wsc", ".ws2",
                ".snr", ".lua", ".nut"]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        private readonly StringComparison _comparison = options.CaseSensitive
            ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        private readonly Stopwatch _timer = Stopwatch.StartNew();
        private int _archives, _files, _matches, _protected;
        private bool Full => _matches >= options.MaxResults || _files >= options.MaxFilesScanned;
        private CancellationToken Token => context.CancellationToken;

        public async Task<Result<GlobalSearchSummary>> RunAsync(string root)
        {
            Token.ThrowIfCancellationRequested();
            string start = root;
            int consumed = 0;
            while (consumed < scope.Length && Directory.Exists(start))
            {
                string segment = scope[consumed++];
                if (segment.Contains('/') || segment.Contains('\\'))
                    return Result<GlobalSearchSummary>.Fail(DiagnosticCode.PathValidationFailed, "主机目录层级无效。");
                var resolved = SafePathValidator.ResolveSafeFullPath(start, segment);
                if (!resolved.IsSuccess) return resolved.MapFailure<GlobalSearchSummary>();
                start = resolved.Value;
            }

            if (Directory.Exists(start))
            {
                await WalkDirectoryAsync(root, start).ConfigureAwait(false);
            }
            else if (File.Exists(start))
            {
                string hostRoot = consumed == 0 ? Path.GetDirectoryName(root)! : root;
                var ctx = HostContext(hostRoot, start);
                if (!Full)
                {
                    string name = Path.GetFileName(start);
                    var info = new FileInfo(start);
                    string relative = Path.GetRelativePath(hostRoot, start).Replace('\\', '/');
                    var hit = new GlobalSearchHit(scope[..consumed], name, name, relative, info.Length, "文件");
                    bool script = IsScript(Path.GetExtension(name), info.Length);
                    await VisitSourceAsync(new FileBinarySource(start), name, scope[..consumed],
                        1, ctx, script ? hit : null, explicitOpen: true, rootHit: hit).ConfigureAwait(false);
                }
            }
            else
            {
                return Result<GlobalSearchSummary>.Fail(DiagnosticCode.IoError, "找不到要查找的目录或封包。");
            }

            Token.ThrowIfCancellationRequested();
            Report(start, force: true);
            return Result<GlobalSearchSummary>.Ok(new(_archives, _files, _matches, Full, _protected));
        }

        private OperationContext HostContext(string root, string file)
        {
            string dir = Path.GetDirectoryName(Path.GetRelativePath(root, file)) ?? "";
            return context.WithCompanionResolver(new HostCompanionResolver(root, dir.Replace('\\', '/')));
        }

        private async Task WalkDirectoryAsync(string root, string start)
        {
            var enumeration = new EnumerationOptions
            {
                RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint
            };
            foreach (var info in new DirectoryInfo(start).EnumerateFileSystemInfos("*", enumeration))
            {
                Token.ThrowIfCancellationRequested();
                if (Full) return;
                if (info is not FileInfo file) continue;
                string relative = Path.GetRelativePath(root, file.FullName).Replace('\\', '/');
                string[] segments = relative.Contains('/') ? relative[..relative.LastIndexOf('/')].Split('/') : [];
                bool archive = options.MaxArchiveDepth > 0 && IsArchiveName(file.Name);
                var hit = new GlobalSearchHit(segments, file.Name, file.Name, relative, file.Length, "文件");
                RecordFile(hit, relative);
                if (_matches >= options.MaxResults) return;
                bool script = IsScript(file.Extension, file.Length);
                if (!script && (!archive || Full)) continue;

                try
                {
                    var ctx = HostContext(root, file.FullName);
                    await VisitSourceAsync(new FileBinarySource(file.FullName), file.Name, [.. segments, file.Name],
                        1, ctx, script ? hit : null, tryArchive: archive && !Full).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsReadFailure(ex))
                {
                    context.Diagnostics.Report(DiagnosticMessage.Warn(DiagnosticCode.IoError, ex.Message, relative));
                }
            }
        }

        // A successful archive session owns its source. All other paths release it here.
        private async Task VisitSourceAsync(IBinarySource source, string name, string[] segments, int depth,
            OperationContext ctx, GlobalSearchHit? script, bool tryArchive = true, bool explicitOpen = false,
            GlobalSearchHit? rootHit = null)
        {
            bool transferred = false;
            bool matchedArchive = false;
            try
            {
                Token.ThrowIfCancellationRequested();
                if (tryArchive && (explicitOpen || depth == 1 || source.Length <= MaxNestedBytes) &&
                    registry.MatchArchive(name, source, ctx.Limits) is { } match &&
                    (explicitOpen || match.Format is not ICompanionGroupFormat))
                {
                    matchedArchive = true;
                    var result = await match.Format.OpenAsync(name, source, ctx).ConfigureAwait(false);
                    if (result.IsSuccess)
                    {
                        transferred = true;
                        await using var session = result.Value;
                        _archives++;
                        await WalkArchiveAsync(session, segments, depth, ctx).ConfigureAwait(false);
                        return;
                    }
                    if (result.Error?.Code is DiagnosticCode.ProtectedResource or DiagnosticCode.KeyRequired)
                    {
                        _protected++;
                        return;
                    }
                }

                if (rootHit is not null)
                {
                    if (matchedArchive) return;
                    RecordFile(rootHit, rootHit.DisplayLocation);
                    if (_matches >= options.MaxResults || script is null) return;
                }

                if (script is not null && source.Length <= options.MaxScriptBytes)
                    await SearchScriptAsync(script, source, ctx).ConfigureAwait(false);
            }
            finally
            {
                if (!transferred) await source.DisposeAsync().ConfigureAwait(false);
            }
        }

        private async Task WalkArchiveAsync(IArchiveSession session, string[] segments, int depth, OperationContext ctx)
        {
            bool resolving = segments.Length < scope.Length;
            string prefix = segments.Length == 0 ? session.SourceName : string.Join(" / ", segments);
            await foreach (var entry in session.EnumerateEntriesAsync(ctx).ConfigureAwait(false))
            {
                Token.ThrowIfCancellationRequested();
                if (Full) return;
                if (entry.Capabilities.HasFlag(ArchiveEntryCapabilities.Directory)) continue;
                string path = entry.NormalizedPath.Replace('\\', '/');
                if (resolving && !string.Equals(path, scope[segments.Length].Replace('\\', '/'), StringComparison.Ordinal))
                    continue;

                string name = Path.GetFileName(path);
                long? size = entry.UnpackedSize ?? entry.PackedSize;
                var hit = new GlobalSearchHit(segments, path, name, $"{prefix} / {path}", size, "封包条目");
                if (!resolving) RecordFile(hit, path);
                if (_matches >= options.MaxResults) return;
                string extension = Path.GetExtension(name);
                bool script = !resolving && IsScript(extension, size);
                bool nestedCandidate = entry.Capabilities.HasFlag(ArchiveEntryCapabilities.NestedArchive) ||
                    IsArchiveName(name);
                bool archive = !Full && depth < Math.Min(options.MaxArchiveDepth, ctx.Limits.MaxNestingDepth) &&
                    (resolving || (nestedCandidate && size is > 0 and <= MaxNestedBytes));
                if (!archive && !script) continue;

                try
                {
                    if (archive && !resolving && !script && session is IArchiveEntryProbeSession probe)
                    {
                        var header = await probe.OpenEntryProbeSourceAsync(entry.Id, ctx).ConfigureAwait(false);
                        if (!header.IsSuccess)
                        {
                            if (header.Error?.Code is DiagnosticCode.ProtectedResource or DiagnosticCode.KeyRequired)
                                _protected++;
                            continue;
                        }
                        await using var probeSource = header.Value;
                        if (registry.MatchArchive(name, probeSource, ctx.Limits) is null) continue;
                    }
                    var opened = await session.OpenEntrySourceAsync(entry.Id, ctx).ConfigureAwait(false);
                    if (!opened.IsSuccess)
                    {
                        if (opened.Error?.Code is DiagnosticCode.ProtectedResource or DiagnosticCode.KeyRequired)
                            _protected++;
                        continue;
                    }
                    await VisitSourceAsync(opened.Value, name, [.. segments, path], depth + 1, ctx,
                        script ? hit : null, archive, resolving).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsReadFailure(ex))
                {
                    context.Diagnostics.Report(DiagnosticMessage.Warn(DiagnosticCode.IoError, ex.Message, hit.DisplayLocation));
                }
                if (resolving) return;
            }
        }

        private static bool IsReadFailure(Exception ex) =>
            ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException or OverflowException;

        private bool IsScript(string extension, long? size) => options.Mode == GlobalSearchMode.ScriptText &&
            size is > 0 && size <= options.MaxScriptBytes && _scriptExtensions.Contains(extension);

        private bool IsArchiveName(string name)
        {
            string extension = Path.GetExtension(name);
            if (extension.Length == 0 || _archiveExtensions.Contains(extension)) return true;
            if (extension.Length is < 2 or > 4) return false;
            for (int i = 1; i < extension.Length; i++)
                if (!char.IsAsciiDigit(extension[i])) return false;
            return _archiveExtensions.Contains(Path.GetExtension(name[..^extension.Length]));
        }

        private void RecordFile(GlobalSearchHit hit, string path)
        {
            _files++;
            Report(hit.DisplayLocation);
            if (options.Mode == GlobalSearchMode.FileName &&
                (Matches(path) || (path != hit.EntryName && Matches(hit.EntryName)))) Emit(hit);
        }

        private bool Matches(string value) => regex?.IsMatch(value) ?? value.Contains(options.Query, _comparison);

        private void Emit(GlobalSearchHit hit)
        {
            Token.ThrowIfCancellationRequested();
            _matches++;
            onHit?.Invoke(hit);
            Token.ThrowIfCancellationRequested();
        }

        private void Report(string location, bool force = false)
        {
            if (progress is null || (!force && _files != 1 && _timer.ElapsedMilliseconds < 100)) return;
            _timer.Restart();
            progress.Report(new(_archives, _files, _matches, location));
        }

        private async Task SearchScriptAsync(GlobalSearchHit hit, IBinarySource source, OperationContext ctx)
        {
            Token.ThrowIfCancellationRequested();
            byte[] head = source.ReadBytesAt(0, (int)Math.Min(512, source.Length));
            if (IsMedia(head)) return;

            if (registry.MatchText(hit.EntryName, source, ctx.Limits) is { } match)
            {
                var decoded = await match.Decoder.DecodeAsync(hit.EntryName, source, ctx).ConfigureAwait(false);
                Token.ThrowIfCancellationRequested();
                if (decoded.IsSuccess)
                {
                    ScanLines(hit with { DecoderFormatName = match.Decoder.DisplayName }, decoded.Value.Text);
                    return;
                }
                if (decoded.Error?.Code is DiagnosticCode.ProtectedResource or DiagnosticCode.KeyRequired)
                    _protected++;
            }

            if (!head.AsSpan().StartsWith(Encoding.Unicode.Preamble) &&
                !head.AsSpan().StartsWith(Encoding.BigEndianUnicode.Preamble) && head.Contains((byte)0)) return;
            var raw = await source.ReadAllBytesBoundedAsync(options.MaxScriptBytes, Token).ConfigureAwait(false);
            ScanLines(hit, DecodePlain(raw));
        }

        private static bool IsMedia(ReadOnlySpan<byte> head) =>
            StandardImageSniffer.Detect(head) is not null || VideoFormatSniffer.TryMatchSignature(head, out _) ||
            head.StartsWith("OggS"u8) || head.StartsWith("RIFF"u8) || head.StartsWith("fLaC"u8) || head.StartsWith("ID3"u8);

        private static string DecodePlain(ReadOnlySpan<byte> raw)
        {
            if (raw.StartsWith(Encoding.UTF8.Preamble)) return Encoding.UTF8.GetString(raw[3..]);
            if (raw.StartsWith(Encoding.Unicode.Preamble)) return Encoding.Unicode.GetString(raw[2..]);
            if (raw.StartsWith(Encoding.BigEndianUnicode.Preamble)) return Encoding.BigEndianUnicode.GetString(raw[2..]);
            try { return StrictUtf8.GetString(raw); }
            catch (DecoderFallbackException) { return Encoding.GetEncoding(932).GetString(raw); }
        }

        private void ScanLines(GlobalSearchHit hit, string text)
        {
            int start = 0, number = 0, remaining = Math.Min(5, options.MaxResults - _matches);
            foreach (var line in text.AsSpan().EnumerateLines())
            {
                Token.ThrowIfCancellationRequested();
                number++;
                if (regex is not null)
                {
                    foreach (var match in regex.EnumerateMatches(line))
                    {
                        EmitText(hit, line, number, start, match.Index, match.Length);
                        if (--remaining == 0) return;
                    }
                }
                else
                {
                    int from = 0;
                    int offset;
                    while ((offset = line[from..].IndexOf(options.Query.AsSpan(), _comparison)) >= 0)
                    {
                        int index = from + offset;
                        EmitText(hit, line, number, start, index, options.Query.Length);
                        if (--remaining == 0) return;
                        from = index + options.Query.Length;
                    }
                }

                start += line.Length;
                if (start < text.Length && text[start] == '\r' && start + 1 < text.Length && text[start + 1] == '\n')
                    start++;
                if (start < text.Length) start++;
            }
        }

        private void EmitText(GlobalSearchHit hit, ReadOnlySpan<char> line, int number, int start, int index, int length)
        {
            int width = Math.Min(line.Length, 180);
            int left = Math.Clamp(index + length / 2 - width / 2, 0, line.Length - width);
            Emit(hit with
            {
                KindLabel = "脚本", LineNumber = number, MatchStartIndex = start + index, MatchLength = length,
                MatchSnippet = line.Slice(left, width).Trim().ToString()
            });
        }
    }
}
