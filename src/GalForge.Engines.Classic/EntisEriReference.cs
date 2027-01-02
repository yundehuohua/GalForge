using System.Globalization;
using GalForge.Infrastructure.Security;

namespace GalForge.Engines.Classic;

/// <summary>
/// Helpers for Entis ERI <c>descript</c> <c>#reference-file</c> parsing, safe relative path
/// resolution, additive reference compositing, and cumulative decode budgets.
/// </summary>
internal static class EntisEriReference
{
    private const string ReferenceTag = "reference-file";
    private const string HotSpotTag = "hot-spot";
    private const int CancellationLineStride = 256;
    private const int CancellationPixelStrideBytes = 0x10000;

    internal sealed class DecodeBudget(ResourceLimits limits)
    {
        private long _sections;
        private long _metadataBytes;
        private long _decodedOutputBytes;
        private long _decodedBlockBytes;
        private long _memoryBytes;

        public ResourceLimits Limits { get; } = limits;

        public void ChargeSection()
        {
            if (Limits.MaxEntryCount < 0 || _sections >= Limits.MaxEntryCount)
            {
                throw new FormatFailure(
                    DiagnosticCode.ResourceLimitExceeded,
                    $"ERI section count exceeds the configured limit ({Limits.MaxEntryCount}).");
            }
            _sections++;
        }

        public void ChargeMetadata(long bytes) =>
            Charge(ref _metadataBytes, bytes, Limits.MaxMetadataBytes, "metadata");

        public void CheckReferenceDepth(int depth)
        {
            int maxDepth = Limits.MaxNestingDepth;
            if (maxDepth < 0 || depth > maxDepth)
            {
                throw new FormatFailure(
                    DiagnosticCode.ResourceLimitExceeded,
                    $"ERI #reference-file depth {depth} exceeds the configured limit ({maxDepth}).");
            }
        }

        public int ChargeDecodedFrame(int width, int height, long blockBytes)
        {
            int outputBytes = Pixels(width, height, Limits, _decodedOutputBytes);
            Charge(ref _decodedOutputBytes, outputBytes, Limits.MaxDecodedImageBytes, "decoded image");
            Charge(ref _decodedBlockBytes, blockBytes, Limits.MaxDecodedImageBytes, "decoded block");
            return outputBytes;
        }

        public void ChargeMemory(long primaryBytes, long secondaryBytes)
        {
            Charge(ref _memoryBytes, primaryBytes, Limits.MaxMemoryCacheBytes, "memory cache");
            Charge(ref _memoryBytes, secondaryBytes, Limits.MaxMemoryCacheBytes, "memory cache");
        }

        private static int Charge(ref long used, long amount, long limit, string kind)
        {
            Require(amount >= 0);
            if (limit < 0 || used > limit - amount)
            {
                throw new FormatFailure(
                    DiagnosticCode.ResourceLimitExceeded,
                    $"Cumulative ERI {kind} size ({amount} + {used}) exceeds the configured limit ({limit}).");
            }
            used += amount;
            return Size(amount, limit);
        }
    }

    internal static string DecodeDescription(ReadOnlySpan<byte> raw)
    {
        if (raw.IsEmpty)
            return string.Empty;

        string text;
        if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE)
        {
            ReadOnlySpan<byte> payload = raw[2..];
            Require((payload.Length & 1) == 0, "Invalid UTF-16LE ERI descript length.");
            text = Wide.GetString(payload);
        }
        else if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
        {
            text = Utf8.GetString(raw[3..]);
        }
        else
        {
            try
            {
                text = Utf8.GetString(raw);
            }
            catch (DecoderFallbackException)
            {
                text = Sjis.GetString(raw);
            }
        }

        return text.TrimEnd('\0');
    }

    /// <summary>
    /// Parses ERI <c>descript</c> tags following Entis <c>ERIFile::ETagInfo::CreateTagInfo</c>:
    /// plain descriptions not starting with <c>'#'</c> are comments; escaped <c>##</c> lines stay
    /// inside the active tag value; duplicate <c>#reference-file</c> tags are rejected.
    /// </summary>
    internal static bool TryExtractReferenceFile(
        ReadOnlySpan<byte> raw,
        CancellationToken cancellationToken,
        out string? referenceFile)
    {
        referenceFile = null;
        if (raw.IsEmpty)
            return false;

        cancellationToken.ThrowIfCancellationRequested();
        string desc = DecodeDescription(raw);
        if (desc.Length == 0 || desc[0] != '#')
            return false;

        ReadOnlySpan<char> span = desc.AsSpan();
        int position = 0;
        int lineCount = 0;
        bool seenReferenceTag = false;
        var valueBuilder = new StringBuilder();

        if (!TryReadLine(span, ref position, out ReadOnlySpan<char> line))
            return false;

        while (true)
        {
            if ((++lineCount & (CancellationLineStride - 1)) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            if (line.IsEmpty || line[0] != '#')
                break;

            int i = 1;
            while (i < line.Length && (line[i] == ' ' || line[i] == '\t'))
                i++;

            int tagStart = i;
            while (i < line.Length && !char.IsWhiteSpace(line[i]))
                i++;

            if (i == tagStart)
                break;

            ReadOnlySpan<char> tag = line[tagStart..i];
            bool isReference = tag.SequenceEqual(ReferenceTag);
            if (isReference)
            {
                Require(!seenReferenceTag, "Duplicate ERI #reference-file tag.");
                seenReferenceTag = true;
                valueBuilder.Clear();
            }

            bool hasNext = false;
            while (TryReadLine(span, ref position, out ReadOnlySpan<char> contentLine))
            {
                if ((++lineCount & (CancellationLineStride - 1)) == 0)
                    cancellationToken.ThrowIfCancellationRequested();

                if (contentLine.Length > 0 && contentLine[0] == '#')
                {
                    if (contentLine.Length < 2 || contentLine[1] != '#')
                    {
                        line = contentLine;
                        hasNext = true;
                        break;
                    }
                    contentLine = contentLine[1..];
                }

                if (isReference)
                {
                    if (valueBuilder.Length > 0)
                        valueBuilder.Append('\n');
                    valueBuilder.Append(contentLine);
                }
            }

            if (isReference)
            {
                string trimmed = valueBuilder.ToString().TrimEnd();
                if (trimmed.Length > 0)
                    referenceFile = trimmed;
            }

            if (!hasNext)
                break;
        }

        return referenceFile is not null;
    }

    internal static bool TryExtractHotSpot(
        ReadOnlySpan<byte> raw,
        CancellationToken cancellationToken,
        out int hotX,
        out int hotY)
    {
        hotX = 0;
        hotY = 0;
        if (raw.IsEmpty) return false;

        cancellationToken.ThrowIfCancellationRequested();
        string desc = DecodeDescription(raw);
        if (desc.Length == 0 || desc[0] != '#') return false;

        ReadOnlySpan<char> span = desc.AsSpan();
        int position = 0;
        int lineCount = 0;
        if (!TryReadLine(span, ref position, out ReadOnlySpan<char> line)) return false;

        while (true)
        {
            if ((++lineCount & (CancellationLineStride - 1)) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            if (line.IsEmpty || line[0] != '#') break;

            int i = 1;
            while (i < line.Length && (line[i] == ' ' || line[i] == '\t')) i++;
            int tagStart = i;
            while (i < line.Length && !char.IsWhiteSpace(line[i])) i++;
            if (i == tagStart) break;

            bool isHotSpot = line[tagStart..i].SequenceEqual(HotSpotTag);
            string? firstValue = null;
            bool hasNext = false;
            while (TryReadLine(span, ref position, out ReadOnlySpan<char> contentLine))
            {
                if ((++lineCount & (CancellationLineStride - 1)) == 0)
                    cancellationToken.ThrowIfCancellationRequested();
                if (contentLine.Length > 0 && contentLine[0] == '#')
                {
                    if (contentLine.Length < 2 || contentLine[1] != '#')
                    {
                        line = contentLine;
                        hasNext = true;
                        break;
                    }
                    contentLine = contentLine[1..];
                }
                if (isHotSpot && firstValue is null)
                {
                    string trimmed = contentLine.ToString().Trim();
                    if (trimmed.Length > 0) firstValue = trimmed;
                }
            }

            if (isHotSpot && firstValue is not null)
            {
                string[] parts = firstValue.Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 &&
                    int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out hotX) &&
                    int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out hotY))
                {
                    return true;
                }
            }
            if (!hasNext) break;
        }
        return false;
    }

    internal static HashSet<string> SeedVisited(string rootName)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string unified = rootName.Replace('\\', '/');
        string fileName = Path.GetFileName(unified);
        if (!string.IsNullOrEmpty(fileName))
            visited.Add(fileName);

        Result<string> normalizedRoot = SafePathValidator.NormalizeRelativePath(rootName);
        if (normalizedRoot.IsSuccess)
            visited.Add(normalizedRoot.Value);

        return visited;
    }

    internal static string ResolveRelativeReferencePath(string currentDirectory, string rawReference)
    {
        Result<string> normalized = SafePathValidator.NormalizeRelativePath(rawReference);
        if (!normalized.IsSuccess)
        {
            throw new FormatFailure(
                DiagnosticCode.PathValidationFailed,
                $"Unsafe ERI #reference-file path '{rawReference}': {normalized.Error?.Message}");
        }

        string combined = string.IsNullOrEmpty(currentDirectory)
            ? normalized.Value
            : $"{currentDirectory}/{normalized.Value}";

        Result<string> validated = SafePathValidator.NormalizeRelativePath(combined);
        if (!validated.IsSuccess)
        {
            throw new FormatFailure(
                DiagnosticCode.PathValidationFailed,
                $"Unsafe resolved ERI #reference-file path '{combined}': {validated.Error?.Message}");
        }

        return validated.Value;
    }

    internal static string GetParentDirectory(string normalizedPath)
    {
        int slash = normalizedPath.LastIndexOf('/');
        return slash >= 0 ? normalizedPath[..slash] : string.Empty;
    }

    /// <summary>
    /// Adds a decoded top-down RGBA8888 delta frame onto its decoded top-down RGBA8888 base image
    /// modulo 256 per channel, matching Entis ERI additive <c>#reference-file</c> semantics.
    /// Alpha is summed only when both frames carry a real alpha channel (format <c>0x04000001</c>).
    /// </summary>
    internal static void CompositeAdditive(
        byte[] accumulator,
        bool baseHasAlpha,
        byte[] delta,
        bool deltaHasAlpha,
        CancellationToken cancellationToken)
    {
        Require(accumulator.Length == delta.Length && (accumulator.Length & 3) == 0,
            "ERI reference buffer size mismatch.");

        bool addAlpha = baseHasAlpha && deltaHasAlpha;
        for (int p = 0; p < accumulator.Length; p += 4)
        {
            if ((p & (CancellationPixelStrideBytes - 1)) == 0 && p > 0)
                cancellationToken.ThrowIfCancellationRequested();

            accumulator[p] = unchecked((byte)(accumulator[p] + delta[p]));
            accumulator[p + 1] = unchecked((byte)(accumulator[p + 1] + delta[p + 1]));
            accumulator[p + 2] = unchecked((byte)(accumulator[p + 2] + delta[p + 2]));
            accumulator[p + 3] = addAlpha
                ? unchecked((byte)(accumulator[p + 3] + delta[p + 3]))
                : deltaHasAlpha
                    ? delta[p + 3]
                    : (byte)255;
        }
    }

    internal static IReadOnlyDictionary<string, string> BuildReferenceMetadata(int referenceCount) =>
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["eri.referenceCount"] = referenceCount.ToString(CultureInfo.InvariantCulture)
        };

    private static bool TryReadLine(ReadOnlySpan<char> text, ref int position, out ReadOnlySpan<char> line)
    {
        if (position >= text.Length)
        {
            line = default;
            return false;
        }

        int start = position;
        int offset = text[start..].IndexOfAny('\r', '\n');
        if (offset < 0)
        {
            line = text[start..];
            position = text.Length;
            return true;
        }

        line = text.Slice(start, offset);
        position = start + offset + 1;
        if (text[start + offset] == '\r' && position < text.Length && text[position] == '\n')
            position++;
        return true;
    }
}
