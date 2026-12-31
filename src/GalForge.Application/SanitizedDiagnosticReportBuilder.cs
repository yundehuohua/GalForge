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
/// probe candidates and redacted diagnostics. Paths are reduced to <c>&lt;path&gt;</c> or
/// <c>&lt;path&gt;/&lt;file name&gt;</c> so usernames, drive letters and directories never survive.
/// </summary>
public static partial class SanitizedDiagnosticReportBuilder
{
    /// <summary>Maximum number of header bytes included in the hex dump.</summary>
    public const int MaxHeaderBytes = 64;
    /// <summary>Maximum number of format probe candidates and detected engines included in a report.</summary>
    public const int MaxProbeCandidates = 10;
    /// <summary>Maximum number of diagnostic messages included in a report.</summary>
    public const int MaxDiagnosticMessages = 20;
    private const int MaxMessageChars = 500;
    private const int MaxSpacesPerInteriorSegment = 4;

    private const string RedactedPlaceholder = "<path>";

    private static readonly string[] UserContextPrefixes =
    [
        "user=", "username=", "owner=", "author=", "home=", "account="
    ];

    private static readonly string[] KnownUnixRoots =
    [
        "home", "Users", "users", "root", "tmp", "var", "opt", "mnt",
        "media", "srv", "Volumes", "private", "etc", "usr"
    ];

    private static readonly HashSet<string> UnixHomeParents = new(StringComparer.OrdinalIgnoreCase)
    {
        "home", "Users", "Volumes", "media", "mnt"
    };

    private static readonly HashSet<string> WindowsHomeParents = new(StringComparer.OrdinalIgnoreCase)
    {
        "Users", "Documents and Settings"
    };

    private static readonly HashSet<string> EnglishConnectors = new(StringComparer.OrdinalIgnoreCase)
    {
        "and", "or", "for", "to", "in", "at", "of", "with", "from", "by"
    };

    private enum PathKind
    {
        WindowsDrive,
        Unc,
        Unix,
        RelativeBackslash,
        RelativeForwardSlash
    }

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

    /// <summary>Reduces any path spelling to its safe bare file name; directory-only or ambiguous paths yield empty.</summary>
    public static string BareFileName(string? nameOrPath)
    {
        if (string.IsNullOrWhiteSpace(nameOrPath)) return string.Empty;
        string trimmed = StripMatchingOuterQuotes(nameOrPath.Trim());
        if (trimmed.Length == 0) return string.Empty;

        if (trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            string redacted = RedactFileUri(trimmed);
            return ExtractRetainedFileName(redacted);
        }

        if (TryClassifyWholePath(trimmed, allowRelativeForwardSlash: false, out var kind))
        {
            string redacted = FormatRedactedPath(trimmed, kind);
            return ExtractRetainedFileName(redacted);
        }

        int cut = trimmed.LastIndexOfAny(['/', '\\']);
        string bare = cut >= 0 ? trimmed[(cut + 1)..].Trim() : trimmed;
        return bare is "." or ".." ? string.Empty : bare;
    }

    /// <summary>
    /// Replaces <c>file://</c> URIs, stack-trace file locations, quoted paths, absolute Windows/UNC/Unix paths,
    /// and multi-segment relative backslash paths with <c>&lt;path&gt;</c> or <c>&lt;path&gt;/&lt;file name&gt;</c>.
    /// HTTP/HTTPS URLs keep their clean form while embedded credentials, query strings and fragments are
    /// stripped, and any surviving current-user profile or identity token is scrubbed. Already-redacted
    /// tokens are preserved, so the operation is idempotent.
    /// </summary>
    public static string RedactPaths(string? text) =>
        RedactPaths(
            text,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.UserName);

    /// <summary>
    /// Redacts paths and URLs with explicit current-user values so callers and tests can scrub deterministic
    /// profile and user names without reading the host environment.
    /// </summary>
    public static string RedactPaths(string? text, string? currentUserProfile, string? currentUserName)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        string redacted = RedactPathsCore(text);
        return ScrubCurrentUserTokens(redacted, currentUserProfile, currentUserName);
    }

    private static string RedactPathsCore(string text)
    {
        var matches = HttpUrlRegex().Matches(text);
        if (matches.Count == 0)
            return RedactSegment(text);

        var sb = new StringBuilder(text.Length);
        int cursor = 0;
        foreach (Match match in matches)
        {
            if (match.Index > cursor)
                sb.Append(RedactSegment(text[cursor..match.Index]));
            sb.Append(SanitizeHttpUrl(match.Value));
            cursor = match.Index + match.Length;
        }
        if (cursor < text.Length)
            sb.Append(RedactSegment(text[cursor..]));
        return sb.ToString();
    }

    private static string SanitizeHttpUrl(string url)
    {
        if (string.IsNullOrEmpty(url)) return url;

        int end = url.Length;
        while (end > 0 && url[end - 1] is '.' or ',' or ';' or ':' or '!' or '?' or ')' or ']' or '}')
        {
            if (!CanStripTrailingPunctuation(url, end))
                break;
            end--;
        }
        if (end == 0) return url;

        string core = url[..end];
        string trailing = url[end..];

        if (!Uri.TryCreate(core, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return url;

        bool hasQueryOrFragment = core.Contains('?') || core.Contains('#');
        if (uri.UserInfo.Length == 0 && !hasQueryOrFragment)
            return url;

        string host = uri.HostNameType == UriHostNameType.IPv6
            ? "[" + uri.IdnHost.Trim('[', ']') + "]"
            : uri.Host;
        string authority = uri.IsDefaultPort ? host : $"{host}:{uri.Port}";
        return $"{uri.Scheme}://{authority}{uri.AbsolutePath}{trailing}";
    }

    private static bool CanStripTrailingPunctuation(string url, int end)
    {
        if (url[end - 1] != ']')
            return true;

        int opens = 0;
        int closes = 0;
        for (int i = 0; i < end; i++)
        {
            if (url[i] == '[') opens++;
            else if (url[i] == ']') closes++;
        }
        return closes > opens;
    }

    private static string ScrubCurrentUserTokens(string text, string? currentUserProfile, string? currentUserName)
    {
        string result = text;

        if (!string.IsNullOrWhiteSpace(currentUserProfile))
        {
            string profile = currentUserProfile.Trim().TrimEnd('\\', '/');
            if (profile.Length >= 3)
            {
                result = ReplaceIgnoreCase(result, profile, RedactedPlaceholder);
                string forward = profile.Replace('\\', '/');
                if (!string.Equals(forward, profile, StringComparison.Ordinal))
                    result = ReplaceIgnoreCase(result, forward, RedactedPlaceholder);
                string backward = profile.Replace('/', '\\');
                if (!string.Equals(backward, profile, StringComparison.Ordinal) &&
                    !string.Equals(backward, forward, StringComparison.Ordinal))
                    result = ReplaceIgnoreCase(result, backward, RedactedPlaceholder);
            }
        }

        string userName = currentUserName?.Trim() ?? string.Empty;
        if (userName.Length >= 3)
            result = ScrubUserName(result, userName);

        return result;
    }

    private static string ScrubUserName(string text, string userName)
    {
        StringBuilder? sb = null;
        int cursor = 0;
        int searchFrom = 0;

        while (searchFrom <= text.Length - userName.Length)
        {
            int index = text.IndexOf(userName, searchFrom, StringComparison.OrdinalIgnoreCase);
            if (index < 0) break;

            int after = index + userName.Length;
            if (IsUserNameContext(text, index, after))
            {
                sb ??= new StringBuilder(text.Length);
                sb.Append(text, cursor, index - cursor);
                sb.Append(RedactedPlaceholder);
                cursor = after;
            }
            searchFrom = after;
        }

        if (sb is null)
            return text;

        sb.Append(text, cursor, text.Length - cursor);
        return sb.ToString();
    }

    private static bool IsUserNameContext(string text, int start, int after)
    {
        if (after < text.Length && !IsUserNameBoundary(text[after]))
            return false;

        if (HasUserContextPrefix(text, start))
            return true;

        bool precededBySeparator = start > 0 && text[start - 1] is '\\' or '/';
        if (!precededBySeparator)
            return false;

        return after >= text.Length || text[after] is '\\' or '/' || IsUserNameBoundary(text[after]);
    }

    private static bool HasUserContextPrefix(string text, int start)
    {
        int prefixEnd = start;
        if (prefixEnd > 0 && text[prefixEnd - 1] is '"' or '\'')
            prefixEnd--;
        if (prefixEnd == 0 || text[prefixEnd - 1] != '=')
            return false;

        foreach (string prefix in UserContextPrefixes)
        {
            int prefixStart = prefixEnd - prefix.Length;
            if (prefixStart < 0)
                continue;
            if (!text.AsSpan(prefixStart, prefix.Length).Equals(prefix, StringComparison.OrdinalIgnoreCase))
                continue;
            if (prefixStart > 0 && IsAsciiWordChar(text[prefixStart - 1]))
                continue;
            return true;
        }
        return false;
    }

    private static bool IsAsciiWordChar(char ch) =>
        char.IsAsciiLetterOrDigit(ch) || ch == '_';

    private static bool IsUserNameBoundary(char ch) =>
        char.IsWhiteSpace(ch) ||
        ch is '"' or '\'' or '`' or '<' or '>' or '|' or ',' or ';' or ':' or '!' or '?' or ')' or ']' or '}' or
            '(' or '[' or '{' or '\\' or '/' or '&' or '#' or '=' ||
        ch is '，' or '。' or '；' or '：' or '（' or '）' or '【' or '】' or '《' or '》' or '「' or '」' or '『' or '』' or '、' or '！' or '？';

    private static string ReplaceIgnoreCase(string text, string search, string replacement)
    {
        if (string.IsNullOrEmpty(search) || text.Length < search.Length)
            return text;

        StringBuilder? sb = null;
        int cursor = 0;
        while (cursor <= text.Length - search.Length)
        {
            int index = text.IndexOf(search, cursor, StringComparison.OrdinalIgnoreCase);
            if (index < 0) break;
            sb ??= new StringBuilder(text.Length);
            sb.Append(text, cursor, index - cursor);
            sb.Append(replacement);
            cursor = index + search.Length;
        }

        if (sb is null)
            return text;

        sb.Append(text, cursor, text.Length - cursor);
        return sb.ToString();
    }

    private static string RedactSegment(string text)
    {
        string result = RedactFileUris(text);
        result = RedactStackTraceLocations(result);
        result = RedactQuotedPaths(result);
        result = RedactUnquotedAbsolutePaths(result);
        result = RedactUnquotedRelativeBackslashPaths(result);
        return result;
    }

    private static string RedactFileUris(string text)
    {
        if (!text.Contains("file://", StringComparison.OrdinalIgnoreCase))
            return text;

        return FileUriRegex().Replace(text, static match =>
        {
            if (match.Groups[1].Success)
                return "\"" + RedactFileUri(match.Groups[1].Value) + "\"";
            if (match.Groups[2].Success)
                return "'" + RedactFileUri(match.Groups[2].Value) + "'";

            string raw = match.Groups[3].Value;
            int end = raw.Length;
            while (end > 0 && raw[end - 1] is '.' or ',' or ';' or ':' or '!' or '?')
                end--;
            string uri = raw[..end];
            string trailing = raw[end..];
            return RedactFileUri(uri) + trailing;
        });
    }

    private static string RedactFileUri(string uri)
    {
        if (!uri.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            return RedactedPlaceholder;

        string rest = uri["file://".Length..];
        int cut = rest.IndexOfAny(['?', '#']);
        if (cut >= 0) rest = rest[..cut];

        if (rest.StartsWith("localhost/", StringComparison.OrdinalIgnoreCase))
            rest = rest["localhost".Length..];

        if (rest.Length == 0 || rest == "/")
            return RedactedPlaceholder;

        if (TryNormalizeFileUriWindowsDrive(rest, out string drivePath))
            return FormatRedactedPath(drivePath, PathKind.WindowsDrive, isFileUri: true);

        if (rest.StartsWith('/'))
            return FormatRedactedPath(rest, PathKind.Unix, isFileUri: true);

        int slash = rest.IndexOf('/');
        if (slash > 0)
            return FormatRedactedPath(@"\\" + rest.Replace('/', '\\'), PathKind.Unc, isFileUri: true);

        return RedactedPlaceholder;
    }

    private static bool TryNormalizeFileUriWindowsDrive(string rest, out string drivePath)
    {
        int start = rest.StartsWith('/') ? 1 : 0;
        if (start + 2 < rest.Length && char.IsAsciiLetter(rest[start]))
        {
            if (rest[start + 1] == ':' && rest[start + 2] is '/' or '\\')
            {
                drivePath = rest[start..];
                return true;
            }
            if (start + 4 < rest.Length &&
                rest.AsSpan(start + 1, 3).Equals("%3A", StringComparison.OrdinalIgnoreCase) &&
                rest[start + 4] is '/' or '\\')
            {
                drivePath = string.Concat(rest.AsSpan(start, 1), ":", rest.AsSpan(start + 4));
                return true;
            }
        }
        drivePath = string.Empty;
        return false;
    }

    private static string RedactStackTraceLocations(string text)
    {
        if (!text.Contains(":line", StringComparison.OrdinalIgnoreCase) &&
            !text.Contains(":行号", StringComparison.Ordinal))
            return text;

        var matches = StackTraceLineMarkerRegex().Matches(text);
        if (matches.Count == 0)
            return text;

        StringBuilder? sb = null;
        int cursor = 0;

        foreach (Match match in matches)
        {
            int prevBreak = match.Index > cursor
                ? text.AsSpan(cursor, match.Index - cursor).LastIndexOfAny('\r', '\n')
                : -1;
            int searchStart = prevBreak >= 0 ? cursor + prevBreak + 1 : cursor;
            ReadOnlySpan<char> linePrefix = text.AsSpan(searchStart, match.Index - searchStart);

            int pathStart = FindStackTracePathStart(linePrefix, searchStart);
            if (pathStart < 0 || pathStart >= match.Index)
                continue;

            string candidate = text[pathStart..match.Index];
            if (candidate.Length == 0 || IsRedactedToken(candidate))
                continue;

            if (!TryClassifyStackTracePath(candidate, out var kind))
                continue;

            sb ??= new StringBuilder(text.Length);
            sb.Append(text, cursor, pathStart - cursor);
            sb.Append(FormatRedactedPath(candidate, kind));
            sb.Append(match.Value);
            cursor = match.Index + match.Length;
        }

        if (sb is null)
            return text;

        sb.Append(text, cursor, text.Length - cursor);
        return sb.ToString();
    }

    private static int FindStackTracePathStart(ReadOnlySpan<char> linePrefix, int searchStart)
    {
        int best = -1;

        int inSpaced = linePrefix.LastIndexOf(" in ", StringComparison.OrdinalIgnoreCase);
        if (inSpaced >= 0)
            best = Math.Max(best, SkipHorizontalWhitespace(linePrefix, inSpaced + 4));

        if (linePrefix.StartsWith("in ", StringComparison.OrdinalIgnoreCase))
            best = Math.Max(best, SkipHorizontalWhitespace(linePrefix, 3));

        int zhIdx = linePrefix.LastIndexOf("位置", StringComparison.Ordinal);
        if (zhIdx >= 0 && zhIdx + 2 < linePrefix.Length && IsHorizontalWhitespace(linePrefix[zhIdx + 2]))
            best = Math.Max(best, SkipHorizontalWhitespace(linePrefix, zhIdx + 2));

        return best >= 0 ? searchStart + best : -1;
    }

    private static bool TryClassifyStackTracePath(string candidate, out PathKind kind)
    {
        if (candidate.Length >= 3 && char.IsAsciiLetter(candidate[0]) && candidate[1] == ':' && candidate[2] is '\\' or '/')
        {
            kind = PathKind.WindowsDrive;
            return true;
        }
        if (candidate.StartsWith(@"\\", StringComparison.Ordinal))
        {
            kind = PathKind.Unc;
            return true;
        }
        if (candidate.StartsWith('/'))
        {
            kind = PathKind.Unix;
            return true;
        }
        if (candidate.Contains('\\'))
        {
            kind = PathKind.RelativeBackslash;
            return true;
        }
        kind = default;
        return false;
    }

    private static string RedactQuotedPaths(string text)
    {
        if (!text.Contains('"') && !text.Contains('\''))
            return text;

        StringBuilder? sb = null;
        int i = 0;
        int lastCopied = 0;

        while (i < text.Length)
        {
            char quote = text[i];
            bool isOpeningQuote = quote == '"' ||
                                  (quote == '\'' && (i == 0 || !char.IsAsciiLetter(text[i - 1])));
            if (!isOpeningQuote)
            {
                i++;
                continue;
            }

            int close = text.IndexOfAny([quote, '\r', '\n'], i + 1);
            if (close > i + 1 && text[close] == quote)
            {
                string inner = text[(i + 1)..close];
                if (!IsRedactedToken(inner) &&
                    inner.IndexOfAny(['<', '>', '|']) < 0 &&
                    TryClassifyWholePath(inner, allowRelativeForwardSlash: false, out var kind))
                {
                    sb ??= new StringBuilder(text.Length);
                    sb.Append(text, lastCopied, i - lastCopied);
                    sb.Append(quote);
                    sb.Append(FormatRedactedPath(inner, kind));
                    sb.Append(quote);
                    i = close + 1;
                    lastCopied = i;
                    continue;
                }
            }

            i++;
        }

        if (sb is null)
            return text;

        sb.Append(text, lastCopied, text.Length - lastCopied);
        return sb.ToString();
    }

    private static string RedactUnquotedAbsolutePaths(string text)
    {
        if (!text.Contains('\\') && !text.Contains('/'))
            return text;

        StringBuilder? sb = null;
        int i = 0;
        int lastCopied = 0;

        while (i < text.Length)
        {
            if (TrySkipRedactedToken(text, i, out int afterRedacted))
            {
                i = afterRedacted;
                continue;
            }

            if (TryGetUncShareStart(text, i, out int shareStart))
            {
                int end = ScanUnquotedPathEnd(text, shareStart, isUnix: false, allowForwardSlash: true, allowBackslash: true);
                AppendReplacement(text, ref sb, ref lastCopied, i, end, PathKind.Unc);
                i = end;
                continue;
            }

            if (LooksLikeWindowsDriveAt(text, i) && (i == 0 || !char.IsAsciiLetterOrDigit(text[i - 1])))
            {
                int end = ScanUnquotedPathEnd(text, i + 3, isUnix: false, allowForwardSlash: true, allowBackslash: true);
                AppendReplacement(text, ref sb, ref lastCopied, i, end, PathKind.WindowsDrive);
                i = end;
                continue;
            }

            if (text[i] == '/' &&
                (i == 0 || !IsUnixPrefixBlocker(text[i - 1])) &&
                TryGetKnownUnixRootAfterSlash(text, i, out int contentStart))
            {
                int end = ScanUnquotedPathEnd(text, contentStart, isUnix: true, allowForwardSlash: true, allowBackslash: false);
                AppendReplacement(text, ref sb, ref lastCopied, i, end, PathKind.Unix);
                i = end;
                continue;
            }

            i++;
        }

        if (sb is null)
            return text;

        sb.Append(text, lastCopied, text.Length - lastCopied);
        return sb.ToString();
    }

    private static string RedactUnquotedRelativeBackslashPaths(string text)
    {
        if (!text.Contains('\\'))
            return text;

        StringBuilder? sb = null;
        int i = 0;
        int lastCopied = 0;

        while (i < text.Length)
        {
            if (TrySkipRedactedToken(text, i, out int afterRedacted))
            {
                i = afterRedacted;
                continue;
            }

            if ((i == 0 || IsRelativePathBoundary(text[i - 1])) && IsRelativeSegmentStart(text[i]))
            {
                int pos = i;
                while (pos < text.Length &&
                       text[pos] != '\\' &&
                       text[pos] != '/' &&
                       text[pos] != ':' &&
                       text[pos] != ' ' &&
                       text[pos] is not ('(' or ')') &&
                       !IsHardStop(text[pos], isUnix: false, allowBackslash: true))
                {
                    pos++;
                }

                if (pos > i &&
                    pos < text.Length &&
                    text[pos] == '\\' &&
                    (pos + 1 >= text.Length || text[pos + 1] != '\\'))
                {
                    int end = ScanUnquotedPathEnd(text, pos + 1, isUnix: false, allowForwardSlash: false, allowBackslash: true);
                    ReadOnlySpan<char> slice = text.AsSpan(i, end - i);
                    int backslashes = CountChar(slice, '\\');
                    int lastSlash = slice.LastIndexOf('\\');
                    ReadOnlySpan<char> tail = lastSlash >= 0 ? slice[(lastSlash + 1)..] : [];
                    if (backslashes >= 2 || (backslashes == 1 && IsSafeRetainedFileName(tail)))
                    {
                        AppendReplacement(text, ref sb, ref lastCopied, i, end, PathKind.RelativeBackslash);
                        i = end;
                        continue;
                    }
                }
            }

            i++;
        }

        if (sb is null)
            return text;

        sb.Append(text, lastCopied, text.Length - lastCopied);
        return sb.ToString();
    }

    private static void AppendReplacement(
        string text,
        ref StringBuilder? sb,
        ref int lastCopied,
        int start,
        int end,
        PathKind kind)
    {
        sb ??= new StringBuilder(text.Length);
        sb.Append(text, lastCopied, start - lastCopied);
        sb.Append(FormatRedactedPath(text[start..end], kind));
        lastCopied = end;
    }

    private static int ScanUnquotedPathEnd(
        string text,
        int start,
        bool isUnix,
        bool allowForwardSlash,
        bool allowBackslash)
    {
        int i = start;
        int lastEnd = start;
        int spaceCountInSegment = 0;
        int currentTokenStart = start;

        while (i < text.Length)
        {
            char ch = text[i];
            if (IsHardStop(ch, isUnix, allowBackslash))
                break;

            if (IsAllowedSeparator(ch, allowForwardSlash, allowBackslash))
            {
                if (i + 1 < text.Length && IsAllowedSeparator(text[i + 1], allowForwardSlash, allowBackslash))
                    break;
                i++;
                lastEnd = i;
                currentTokenStart = i;
                spaceCountInSegment = 0;
                continue;
            }

            if (ch == ' ')
            {
                ReadOnlySpan<char> currentToken = text.AsSpan(currentTokenStart, i - currentTokenStart);
                if (EndsWithLikelyFileExtension(currentToken) || spaceCountInSegment >= MaxSpacesPerInteriorSegment)
                    break;

                int probe = i + 1;
                while (probe < text.Length && text[probe] == ' ')
                    probe++;
                if (probe >= text.Length)
                    break;

                if (LooksLikeWindowsDriveAt(text, probe) ||
                    TryGetUncShareStart(text, probe, out _) ||
                    TryGetKnownUnixRootAfterSlash(text, probe, out _))
                    break;

                int nextSep = FindNextInteriorSeparator(
                    text, probe, isUnix, allowForwardSlash, allowBackslash, spaceCountInSegment + 1, out int spacesAhead);
                if (nextSep < 0)
                    break;

                spaceCountInSegment = spacesAhead - 1;
                i = nextSep;
                lastEnd = i;
                currentTokenStart = probe;
                continue;
            }

            if (ch is '(' or ')')
            {
                if (isUnix || EndsWithLikelyFileExtension(text.AsSpan(currentTokenStart, i - currentTokenStart)))
                    break;
                int sep = FindNextSeparatorForWindowsParen(text, i, allowForwardSlash, allowBackslash);
                if (sep < 0)
                    break;
                i = sep;
                lastEnd = i;
                continue;
            }

            if ((ch == '/' && !allowForwardSlash) || (ch == '\\' && !allowBackslash))
                break;

            i++;
            lastEnd = i;
        }

        while (lastEnd > start && text[lastEnd - 1] is '.' or ',' or ';' or ':' or '!' or '?')
            lastEnd--;

        return lastEnd;
    }

    private static int FindNextInteriorSeparator(
        string text,
        int probe,
        bool isUnix,
        bool allowForwardSlash,
        bool allowBackslash,
        int spacesUsed,
        out int spacesAhead)
    {
        spacesAhead = spacesUsed;
        int tokenStart = probe;
        int k = probe;

        while (k < text.Length)
        {
            char look = text[k];
            if (IsHardStop(look, isUnix, allowBackslash))
                return -1;

            if (IsAllowedSeparator(look, allowForwardSlash, allowBackslash))
            {
                if (k + 1 < text.Length && IsAllowedSeparator(text[k + 1], allowForwardSlash, allowBackslash))
                    return -1;
                ReadOnlySpan<char> token = text.AsSpan(tokenStart, k - tokenStart);
                if (isUnix && IsEnglishConnector(token))
                    return -1;
                return k;
            }

            if (look == ' ')
            {
                ReadOnlySpan<char> token = text.AsSpan(tokenStart, k - tokenStart);
                if (token.IsEmpty || EndsWithLikelyFileExtension(token) || (isUnix && IsEnglishConnector(token)))
                    return -1;
                if (++spacesAhead > MaxSpacesPerInteriorSegment)
                    return -1;
                int nextWord = k + 1;
                if (nextWord < text.Length &&
                    (LooksLikeWindowsDriveAt(text, nextWord) ||
                     TryGetUncShareStart(text, nextWord, out _) ||
                     TryGetKnownUnixRootAfterSlash(text, nextWord, out _)))
                    return -1;
                tokenStart = nextWord;
            }
            else if ((look == '/' && !allowForwardSlash) || (look == '\\' && !allowBackslash))
            {
                return -1;
            }
            else if (isUnix && look is '(' or ')')
            {
                return -1;
            }

            k++;
        }

        return -1;
    }

    private static int FindNextSeparatorForWindowsParen(
        string text,
        int start,
        bool allowForwardSlash,
        bool allowBackslash)
    {
        for (int k = start; k < text.Length; k++)
        {
            char look = text[k];
            if (IsHardStop(look, isUnix: false, allowBackslash))
                return -1;
            if (IsAllowedSeparator(look, allowForwardSlash, allowBackslash))
            {
                if (k + 1 < text.Length && IsAllowedSeparator(text[k + 1], allowForwardSlash, allowBackslash))
                    return -1;
                return k;
            }
            if ((look == '/' && !allowForwardSlash) || (look == '\\' && !allowBackslash))
                return -1;
            if (look == ' ')
            {
                int nextWord = k + 1;
                if (nextWord < text.Length &&
                    (LooksLikeWindowsDriveAt(text, nextWord) ||
                     TryGetUncShareStart(text, nextWord, out _) ||
                     TryGetKnownUnixRootAfterSlash(text, nextWord, out _)))
                    return -1;
            }
        }
        return -1;
    }

    private static bool TryClassifyWholePath(string text, bool allowRelativeForwardSlash, out PathKind kind)
    {
        kind = default;
        if (string.IsNullOrWhiteSpace(text) ||
            text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return false;

        if (LooksLikeWindowsDriveAt(text, 0) && text.IndexOf(':', 2) < 0)
        {
            kind = PathKind.WindowsDrive;
            return true;
        }

        if (TryGetUncShareStart(text, 0, out _) &&
            !text.AsSpan(2).Contains(@"\\", StringComparison.Ordinal) &&
            !text.AsSpan(2).Contains("//", StringComparison.Ordinal))
        {
            kind = PathKind.Unc;
            return true;
        }

        if (text.StartsWith('/') &&
            TryGetKnownUnixRootAfterSlash(text, 0, out _) &&
            !text.Contains("//", StringComparison.Ordinal))
        {
            kind = PathKind.Unix;
            return true;
        }

        if (!text.StartsWith('\\') &&
            !text.Contains(':') &&
            !text.Contains(@"\\", StringComparison.Ordinal) &&
            !text.Contains("//", StringComparison.Ordinal))
        {
            if (text.Contains('\\'))
            {
                if (!HasWhitespaceAdjacentToSeparator(text, '\\'))
                {
                    int count = CountChar(text, '\\');
                    int lastSep = text.LastIndexOf('\\');
                    if (count >= 2 || (count == 1 && IsSafeRetainedFileName(text.AsSpan(lastSep + 1))))
                    {
                        kind = PathKind.RelativeBackslash;
                        return true;
                    }
                }
            }
            else if (allowRelativeForwardSlash &&
                     !text.StartsWith('/') &&
                     text.Contains('/') &&
                     !HasWhitespaceAdjacentToSeparator(text, '/'))
            {
                int count = CountChar(text, '/');
                int lastSep = text.LastIndexOf('/');
                if (count >= 2 || (count == 1 && IsSafeRetainedFileName(text.AsSpan(lastSep + 1))))
                {
                    kind = PathKind.RelativeForwardSlash;
                    return true;
                }
            }
        }

        return false;
    }

    private static string FormatRedactedPath(string rawPath, PathKind kind, bool isFileUri = false)
    {
        if (string.IsNullOrEmpty(rawPath) || rawPath.EndsWith('\\') || rawPath.EndsWith('/'))
            return RedactedPlaceholder;

        string normalized = rawPath;
        if (kind == PathKind.WindowsDrive && normalized.Length >= 2 && normalized[1] == ':')
            normalized = normalized[2..];
        else if (kind == PathKind.Unc && normalized.StartsWith(@"\\", StringComparison.Ordinal))
            normalized = normalized[2..];
        else if (kind == PathKind.Unix && normalized.StartsWith('/'))
            normalized = normalized[1..];

        string[] segments = normalized.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (IsUserHomeOrRootDirectory(segments, kind))
            return RedactedPlaceholder;

        string tail = segments[^1];
        if (isFileUri)
        {
            if (tail.Contains('%'))
                return RedactedPlaceholder;
            string decoded;
            try
            {
                decoded = Uri.UnescapeDataString(tail);
            }
            catch (UriFormatException)
            {
                return RedactedPlaceholder;
            }
            return IsSafeRetainedFileName(decoded) ? RedactedPlaceholder + "/" + decoded : RedactedPlaceholder;
        }

        return IsSafeRetainedFileName(tail) ? RedactedPlaceholder + "/" + tail : RedactedPlaceholder;
    }

    private static bool IsUserHomeOrRootDirectory(string[] segments, PathKind kind) => kind switch
    {
        PathKind.Unc => segments.Length <= 2,
        PathKind.WindowsDrive => segments.Length == 0 ||
                                 (segments.Length == 2 && WindowsHomeParents.Contains(segments[0])),
        PathKind.Unix => segments.Length <= 1 ||
                         (segments.Length == 2 && UnixHomeParents.Contains(segments[0])),
        _ => segments.Length == 0
    };

    private static bool IsSafeRetainedFileName(ReadOnlySpan<char> segment)
    {
        if (segment.IsEmpty || segment is "." or ".." || segment[0] == '.')
            return false;

        foreach (char ch in segment)
        {
            if (char.IsWhiteSpace(ch) ||
                char.IsControl(ch) ||
                ch is '/' or '\\' or ':' or '"' or '\'' or '<' or '>' or '|' or '*' or '?' or '%' or '`' or '[' or ']' or '(' or ')' or '{' or '}')
                return false;
        }

        int dot = segment.LastIndexOf('.');
        if (dot <= 0 || dot == segment.Length - 1)
            return false;

        ReadOnlySpan<char> ext = segment[(dot + 1)..];
        if (ext.Length > 10)
            return false;

        foreach (char ch in ext)
        {
            if (!char.IsAsciiLetterOrDigit(ch))
                return false;
        }

        return true;
    }

    private static bool EndsWithLikelyFileExtension(ReadOnlySpan<char> token)
    {
        int dot = token.LastIndexOf('.');
        if (dot <= 0 || dot == token.Length - 1)
            return false;

        ReadOnlySpan<char> ext = token[(dot + 1)..];
        if (ext.Length is < 1 or > 10)
            return false;

        bool hasLetter = false;
        foreach (char ch in ext)
        {
            if (char.IsAsciiLetter(ch)) hasLetter = true;
            else if (!char.IsAsciiDigit(ch)) return false;
        }
        return hasLetter;
    }

    private static bool LooksLikeWindowsDriveAt(string text, int index) =>
        index + 2 < text.Length &&
        char.IsAsciiLetter(text[index]) &&
        text[index + 1] == ':' &&
        text[index + 2] is '\\' or '/';

    private static bool TryGetUncShareStart(string text, int index, out int shareStart)
    {
        shareStart = -1;
        if (index + 4 >= text.Length ||
            text[index] != '\\' ||
            text[index + 1] != '\\' ||
            (index > 0 && text[index - 1] == '\\'))
            return false;

        int pos = index + 2;
        if (IsUncDelimiter(text[pos]))
            return false;
        while (pos < text.Length && !IsUncDelimiter(text[pos]) && text[pos] is not ('\\' or '/'))
            pos++;

        if (pos >= text.Length || text[pos] is not ('\\' or '/'))
            return false;

        int share = pos + 1;
        if (share >= text.Length || IsUncDelimiter(text[share]) || text[share] is '\\' or '/')
            return false;

        shareStart = share;
        return true;
    }

    private static bool IsUncDelimiter(char ch) =>
        char.IsWhiteSpace(ch) || ch is '"' or '\'' or '<' or '>' or '|' or '?' or '*' or ';' or ':' or '[' or ']' or '{' or '}' or '，' or '。' or '；' or '：' or '（' or '）' or '【' or '】';

    private static bool TryGetKnownUnixRootAfterSlash(string text, int index, out int contentStart)
    {
        contentStart = -1;
        if (index >= text.Length || text[index] != '/')
            return false;

        ReadOnlySpan<char> after = text.AsSpan(index + 1);
        foreach (string root in KnownUnixRoots)
        {
            if (after.Length > root.Length &&
                after.StartsWith(root, StringComparison.Ordinal) &&
                after[root.Length] == '/')
            {
                contentStart = index + 1 + root.Length + 1;
                return true;
            }
        }
        return false;
    }

    private static bool IsUnixPrefixBlocker(char ch) =>
        char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.' or ':' or '/' or '-';

    private static bool IsRelativePathBoundary(char ch) =>
        char.IsWhiteSpace(ch) ||
        ch is '"' or '\'' or '(' or ')' or '<' or '>' or '|' or '?' or '*' or ';' or ':' or '[' or ']' or '{' or '}' or '，' or '。' or '；' or '：' or '（' or '）' or '【' or '】' or '《' or '》' or '「' or '」' or '『' or '』' or '、' or '！' or '？';

    private static bool IsRelativeSegmentStart(char ch) =>
        !char.IsWhiteSpace(ch) &&
        ch is not ('\\' or '/' or '(' or ')') &&
        !IsHardStop(ch, isUnix: false, allowBackslash: true);

    private static bool IsHardStop(char ch, bool isUnix, bool allowBackslash) =>
        ch is '\r' or '\n' or '\t' or '"' or '\'' or '<' or '>' or '|' or '?' or '*' or ';' or ':' or '[' or ']' or '{' or '}' or
            '，' or '。' or '；' or '：' or '（' or '）' or '【' or '】' or '《' or '》' or '「' or '」' or '『' or '』' or '、' or '！' or '？' ||
        (isUnix && !allowBackslash && ch == '\\');

    private static bool IsAllowedSeparator(char ch, bool allowForwardSlash, bool allowBackslash) =>
        (allowForwardSlash && ch == '/') || (allowBackslash && ch == '\\');

    private static bool IsHorizontalWhitespace(char ch) => ch is ' ' or '\t';

    private static int SkipHorizontalWhitespace(ReadOnlySpan<char> span, int index)
    {
        while (index < span.Length && IsHorizontalWhitespace(span[index]))
            index++;
        return index;
    }

    private static bool IsEnglishConnector(ReadOnlySpan<char> token)
    {
        if (token.IsEmpty) return false;
        return EnglishConnectors.GetAlternateLookup<ReadOnlySpan<char>>().Contains(token);
    }

    private static bool HasWhitespaceAdjacentToSeparator(string text, char separator)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != separator) continue;
            if ((i > 0 && char.IsWhiteSpace(text[i - 1])) ||
                (i + 1 < text.Length && char.IsWhiteSpace(text[i + 1])))
                return true;
        }
        return false;
    }

    private static int CountChar(ReadOnlySpan<char> span, char value)
    {
        int count = 0;
        foreach (char ch in span)
            if (ch == value) count++;
        return count;
    }

    private static bool IsRedactedToken(string value) =>
        value == RedactedPlaceholder || value.StartsWith(RedactedPlaceholder + "/", StringComparison.Ordinal);

    private static bool TrySkipRedactedToken(string text, int index, out int nextIndex)
    {
        if (text.AsSpan(index).StartsWith(RedactedPlaceholder, StringComparison.Ordinal))
        {
            int pos = index + RedactedPlaceholder.Length;
            if (pos < text.Length && text[pos] == '/')
            {
                pos++;
                while (pos < text.Length &&
                       !char.IsWhiteSpace(text[pos]) &&
                       text[pos] is not ('/' or '\\' or '"' or '\'' or '<' or '>' or '|' or '(' or ')' or '[' or ']' or '{' or '}' or '，' or '。' or '；' or '：' or '（' or '）' or '【' or '】'))
                {
                    pos++;
                }
            }
            nextIndex = pos;
            return true;
        }
        nextIndex = index;
        return false;
    }

    private static string StripMatchingOuterQuotes(string text)
    {
        if (text.Length >= 2 && text[0] == text[^1] && text[0] is '"' or '\'')
            return text[1..^1].Trim();
        return text;
    }

    private static string ExtractRetainedFileName(string redacted) =>
        redacted.StartsWith(RedactedPlaceholder + "/", StringComparison.Ordinal)
            ? redacted[(RedactedPlaceholder.Length + 1)..]
            : string.Empty;

    private static string SanitizeSource(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return string.Empty;
        string trimmed = source.Trim();

        if (trimmed.Length >= 2 && trimmed[0] == trimmed[^1] && trimmed[0] is '"' or '\'')
        {
            char quote = trimmed[0];
            string inner = trimmed[1..^1].Trim();
            if (inner.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
                return Inline(quote + RedactFileUri(inner) + quote);
            if (TryClassifyWholePath(inner, allowRelativeForwardSlash: true, out var quotedKind))
                return Inline(quote + FormatRedactedPath(inner, quotedKind) + quote);
        }

        if (trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            return Inline(RedactFileUri(trimmed));
        if (TryClassifyWholePath(trimmed, allowRelativeForwardSlash: true, out var kind))
            return Inline(FormatRedactedPath(trimmed, kind));
        return Inline(trimmed);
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

        string bare = Inline(BareFileName(input.FileName)).Replace("`", string.Empty, StringComparison.Ordinal);
        if (bare.Length > 0)
        {
            sb.Append("- 文件名：`").Append(bare).AppendLine("`");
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
                string source = SanitizeSource(d.Source);
                if (source.Length > 0) sb.Append(source).Append(": ");
                sb.AppendLine(Inline(d.Message));
                string detail = Inline(d.Detail);
                if (detail.Length > 0) sb.Append("  - ").AppendLine(detail);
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

    [GeneratedRegex(@"https?://(?:[^\s""'<>|，。；：（）()【】\[\]]|\[[0-9A-Fa-f]*:[0-9A-Fa-f:.]*\])+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HttpUrlRegex();

    [GeneratedRegex(@"""(file://[^""\r\n]+)""|'(file://[^'\r\n]+)'|(file://[^\s""'<>|，。；：（）()【】\[\]{}]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FileUriRegex();

    [GeneratedRegex(@":(?:line|行号)\s+\d+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StackTraceLineMarkerRegex();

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
