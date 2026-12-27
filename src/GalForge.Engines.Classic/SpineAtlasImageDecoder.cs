using System.Globalization;
using System.Runtime.InteropServices;
using GalForge.Infrastructure.Security;
using SkiaSharp;

namespace GalForge.Engines.Classic;

/// <summary>
/// Decodes Spine text <c>.atlas</c> files (both legacy pre-4.0 and Spine 4.x syntax) into a
/// static multi-image <see cref="DecodedImageSet"/>. Companion texture pages are loaded strictly
/// through <see cref="ICompanionResolver"/> after safe relative path validation, decoded via
/// SkiaSharp into straight-alpha RGBA8888, unrotated, cropped, and annotated with original canvas
/// dimensions and top-left placement offsets. No skeleton animation is performed.
/// </summary>
public sealed class SpineAtlasImageDecoder()
    : ClassicImage("image.spine.atlas", "Spine Texture Atlas", "Spine", ".atlas")
{
    private const int MaxProbeWindowBytes = 64 * 1024;
    private const int CancellationLineStride = 256;
    private const int CancellationRowStride = 64;

    private static readonly HashSet<string> ValidPageFormats = new(StringComparer.Ordinal)
    {
        "Alpha",
        "Intensity",
        "LuminanceAlpha",
        "RGB565",
        "RGBA4444",
        "RGB888",
        "RGBA8888"
    };

    private static readonly HashSet<string> ValidPageFilters = new(StringComparer.Ordinal)
    {
        "Nearest",
        "Linear",
        "MipMap",
        "MipMapNearestNearest",
        "MipMapLinearNearest",
        "MipMapNearestLinear",
        "MipMapLinearLinear"
    };

    private static readonly HashSet<string> ValidPageRepeats = new(StringComparer.Ordinal)
    {
        "x",
        "y",
        "xy",
        "none"
    };

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
    {
        if ((!Extension(name) && !name.EndsWith(".atlas.txt", StringComparison.OrdinalIgnoreCase)) ||
            source.Length <= 0 || limits.MaxProbeBytes <= 0)
            return false;

        int probeLength = (int)Math.Min(source.Length, Math.Min(limits.MaxProbeBytes, MaxProbeWindowBytes));
        byte[] prefix = source.ReadBytesAt(0, probeLength);
        bool truncated = probeLength < source.Length;

        int usableLength = prefix.Length;
        if (truncated)
        {
            int lastNewLine = prefix.AsSpan().LastIndexOfAny((byte)'\n', (byte)'\r');
            if (lastNewLine < 0)
                return false;
            usableLength = lastNewLine + 1;
        }

        ReadOnlySpan<byte> slice = prefix.AsSpan(0, usableLength);
        if (slice.IndexOf((byte)0) >= 0)
            return false;

        if (slice.StartsWith("\uFEFF"u8))
            slice = slice[3..];

        string text;
        try
        {
            text = Utf8.GetString(slice);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        return HasSpineAtlasStructure(text.AsSpan(), truncated);
    }

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        c.CancellationToken.ThrowIfCancellationRequested();

        if (c.CompanionResolver is null)
        {
            throw new FormatFailure(
                DiagnosticCode.MissingCompanion,
                "Decoding Spine .atlas requires a CompanionResolver to load referenced texture pages.");
        }

        byte[] rawBytes = Bytes(s, 0, s.Length, c.Limits.MaxMetadataBytes, c.CancellationToken);
        Require(rawBytes.Length > 0, "Spine atlas is empty.");
        Require(rawBytes.AsSpan().IndexOf((byte)0) < 0, "Spine atlas contains binary NUL bytes.");

        ReadOnlySpan<byte> textBytes = rawBytes.AsSpan();
        if (textBytes.StartsWith("\uFEFF"u8))
            textBytes = textBytes[3..];

        string text;
        try
        {
            text = Utf8.GetString(textBytes);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException($"Spine atlas is not valid UTF-8: {ex.Message}", ex);
        }

        ParsedAtlas atlas = ParseAtlas(text, c.Limits, c.CancellationToken);
        Require(atlas.Pages.Count > 0 && atlas.TotalRegions > 0, "Spine atlas contains no regions.");

        // Validate and normalize every companion page path before opening any file.
        var pageGroups = new List<TexturePageGroup>(atlas.Pages.Count);
        var groupIndexByPath = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < atlas.Pages.Count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            AtlasPage page = atlas.Pages[i];
            Result<string> normalized = SafePathValidator.NormalizeRelativePath(page.ImagePath);
            if (!normalized.IsSuccess)
            {
                throw new FormatFailure(
                    DiagnosticCode.PathValidationFailed,
                    $"Unsafe Spine atlas page path '{page.ImagePath}': {normalized.Error?.Message}");
            }

            if (!groupIndexByPath.TryGetValue(normalized.Value, out int groupIndex))
            {
                groupIndex = pageGroups.Count;
                groupIndexByPath[normalized.Value] = groupIndex;
                pageGroups.Add(new TexturePageGroup(normalized.Value));
            }

            pageGroups[groupIndex].Pages.Add(page);
            pageGroups[groupIndex].TotalRegions += page.Regions.Count;
        }

        var output = new DecodedImage?[atlas.TotalRegions];
        long usedOutputBytes = 0;

        try
        {
            foreach (TexturePageGroup group in pageGroups)
            {
                c.CancellationToken.ThrowIfCancellationRequested();

                byte[] encodedBytes = await ReadCompanionBytesAsync(group.NormalizedPath, c).ConfigureAwait(false);
                var decodedPage = DecodeTexturePage(group, encodedBytes, c.Limits, usedOutputBytes, c.CancellationToken);
                byte[]? pagePixels = decodedPage.Pixels;
                int pageWidth = decodedPage.Width;
                int pageHeight = decodedPage.Height;
                long currentPageBytes = pagePixels.LongLength;

                try
                {
                    foreach (AtlasPage page in group.Pages)
                    {
                        c.CancellationToken.ThrowIfCancellationRequested();

                        foreach (AtlasRegion region in page.Regions)
                        {
                            c.CancellationToken.ThrowIfCancellationRequested();

                            int packedWidth = region.RotateDegrees is 90 or 270 ? region.Height : region.Width;
                            int packedHeight = region.RotateDegrees is 90 or 270 ? region.Width : region.Height;
                            Require(
                                region.X >= 0 && region.Y >= 0 &&
                                packedWidth > 0 && packedHeight > 0 &&
                                (long)region.X + packedWidth <= pageWidth &&
                                (long)region.Y + packedHeight <= pageHeight,
                                $"Spine atlas region '{region.Name}' ({region.X},{region.Y} packed {packedWidth}x{packedHeight}) exceeds page '{group.NormalizedPath}' ({pageWidth}x{pageHeight}).");

                            bool canReuseFullPage =
                                group.TotalRegions == 1 &&
                                region.RotateDegrees == 0 &&
                                region.X == 0 &&
                                region.Y == 0 &&
                                region.Width == pageWidth &&
                                region.Height == pageHeight &&
                                pagePixels is not null;

                            byte[] regionPixels;
                            if (canReuseFullPage)
                            {
                                regionPixels = pagePixels!;
                                pagePixels = null;
                                currentPageBytes = 0;

                                if (page.PremultipliedAlpha)
                                    UnpremultiplyInPlace(regionPixels, c.CancellationToken);

                                usedOutputBytes = checked(usedOutputBytes + regionPixels.LongLength);
                            }
                            else
                            {
                                int regionBytes = Pixels(
                                    region.Width,
                                    region.Height,
                                    c.Limits,
                                    checked(usedOutputBytes + currentPageBytes));

                                regionPixels = new byte[regionBytes];
                                ExtractRegion(
                                    pagePixels!,
                                    pageWidth,
                                    region,
                                    page.PremultipliedAlpha,
                                    regionPixels,
                                    c.CancellationToken);

                                usedOutputBytes = checked(usedOutputBytes + regionPixels.LongLength);
                            }

                            int placedOffsetX = region.OffsetX;
                            int placedOffsetY = region.OrigHeight - region.Height - region.OffsetY;
                            string displayName = region.Index >= 0
                                ? string.Create(CultureInfo.InvariantCulture, $"{region.Name}_{region.Index}")
                                : region.Name;

                            output[region.OutputOrder] = new DecodedImage(region.Width, region.Height, regionPixels)
                            {
                                Name = displayName,
                                OffsetX = placedOffsetX,
                                OffsetY = placedOffsetY,
                                CanvasWidth = region.OrigWidth,
                                CanvasHeight = region.OrigHeight,
                                Metadata = BuildRegionMetadata(group.NormalizedPath, page, region)
                            };
                        }
                    }
                }
                finally
                {
                    pagePixels = null;
                }
            }

            var images = new DecodedImage[atlas.TotalRegions];
            for (int i = 0; i < atlas.TotalRegions; i++)
            {
                images[i] = output[i] ?? throw new InvalidDataException("Spine atlas region output was incomplete.");
            }

            int canvasWidth = images.Max(static image => image.CanvasWidth ?? image.Width);
            int canvasHeight = images.Max(static image => image.CanvasHeight ?? image.Height);

            var setMetadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["spine.pages"] = atlas.Pages.Count.ToString(CultureInfo.InvariantCulture),
                ["spine.regions"] = atlas.TotalRegions.ToString(CultureInfo.InvariantCulture),
                ["spine.syntax"] = atlas.SyntaxKind
            };

            return new DecodedImageSet(images, setMetadata)
            {
                CanvasWidth = canvasWidth,
                CanvasHeight = canvasHeight
            };
        }
        catch
        {
            foreach (DecodedImage? image in output)
                image?.Dispose();
            throw;
        }
    }

    private static async ValueTask<byte[]> ReadCompanionBytesAsync(string normalizedPath, OperationContext context)
    {
        Result<IBinarySource> opened = await context.CompanionResolver!
            .TryOpenCompanionAsync(normalizedPath, context)
            .ConfigureAwait(false);

        if (!opened.IsSuccess)
        {
            if (context.CancellationToken.IsCancellationRequested)
                context.CancellationToken.ThrowIfCancellationRequested();

            DiagnosticMessage error = opened.Error ?? DiagnosticMessage.Error(
                DiagnosticCode.MissingCompanion,
                $"Companion texture not found: {normalizedPath}",
                normalizedPath);
            throw new FormatFailure(error.Code, error.Message);
        }

        using IBinarySource textureSource = opened.Value;
        Require(textureSource.Length > 0, $"Spine atlas texture '{normalizedPath}' is empty.");
        return Bytes(textureSource, 0, textureSource.Length, context.Limits.MaxMemoryCacheBytes, context.CancellationToken);
    }

    private static (int Width, int Height, byte[] Pixels) DecodeTexturePage(
        TexturePageGroup group,
        byte[] encodedBytes,
        ResourceLimits limits,
        long usedOutputBytes,
        CancellationToken cancellationToken)
    {
        string normalizedPath = group.NormalizedPath;
        cancellationToken.ThrowIfCancellationRequested();

        // Some codecs accept missing IEND if the final scanline was already decoded.
        if (encodedBytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            Require(encodedBytes.AsSpan().EndsWith(new byte[] { 0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130 }),
                "Incomplete Spine PNG texture.");
        using var stream = new MemoryStream(encodedBytes, writable: false);
        using var codec = SKCodec.Create(stream);
        if (codec is null)
            throw new InvalidDataException($"Failed to decode Spine atlas texture '{normalizedPath}'.");

        if (codec.EncodedOrigin != SKEncodedOrigin.TopLeft)
        {
            throw new FormatFailure(
                DiagnosticCode.UnsupportedVariant,
                $"Spine atlas texture '{normalizedPath}' uses unsupported orientation '{codec.EncodedOrigin}'.");
        }

        int width = codec.Info.Width;
        int height = codec.Info.Height;
        Require(width > 0 && height > 0, $"Spine atlas texture '{normalizedPath}' has invalid dimensions {width}x{height}.");

        foreach (AtlasPage page in group.Pages)
        {
            if (page.DeclaredWidth is int declaredW && page.DeclaredHeight is int declaredH)
            {
                Require(
                    width == declaredW && height == declaredH,
                    $"Spine atlas page '{normalizedPath}' declares size {declaredW}x{declaredH}, but decoded texture is {width}x{height}.");
            }
        }

        int pixelBytes = Pixels(width, height, limits, usedOutputBytes);

        SKAlphaType targetAlpha = codec.Info.AlphaType == SKAlphaType.Opaque
            ? SKAlphaType.Opaque
            : SKAlphaType.Unpremul;
        var targetInfo = new SKImageInfo(width, height, SKColorType.Rgba8888, targetAlpha);

        byte[] pixels = new byte[pixelBytes];
        GCHandle pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            SKCodecResult result = codec.GetPixels(targetInfo, pin.AddrOfPinnedObject());
            Require(
                result == SKCodecResult.Success,
                $"SkiaSharp failed to fully decode Spine atlas texture '{normalizedPath}' ({result}).");
        }
        finally
        {
            pin.Free();
        }

        cancellationToken.ThrowIfCancellationRequested();
        return (width, height, pixels);
    }

    private static void ExtractRegion(
        byte[] pagePixels,
        int pageWidth,
        AtlasRegion region,
        bool unpremultiply,
        byte[] destination,
        CancellationToken cancellationToken)
    {
        int width = region.Width;
        int height = region.Height;
        int startX = region.X;
        int startY = region.Y;
        int rotate = region.RotateDegrees;

        for (int oy = 0; oy < height; oy++)
        {
            if ((oy & (CancellationRowStride - 1)) == 0 && oy > 0)
                cancellationToken.ThrowIfCancellationRequested();

            int dstRow = oy * width * 4;
            for (int ox = 0; ox < width; ox++)
            {
                int srcX, srcY;
                switch (rotate)
                {
                    case 0:
                        srcX = startX + ox;
                        srcY = startY + oy;
                        break;
                    case 90:
                        // Spine stores rotate:90 regions rotated 90 degrees counter-clockwise; restore 90 degrees clockwise.
                        srcX = startX + oy;
                        srcY = startY + (width - 1 - ox);
                        break;
                    case 180:
                        srcX = startX + (width - 1 - ox);
                        srcY = startY + (height - 1 - oy);
                        break;
                    case 270:
                        // Stored 270 degrees counter-clockwise (90 degrees clockwise); restore 90 degrees counter-clockwise.
                        srcX = startX + (height - 1 - oy);
                        srcY = startY + ox;
                        break;
                    default:
                        throw new FormatFailure(
                            DiagnosticCode.UnsupportedVariant,
                            $"Unsupported Spine atlas rotation '{rotate}'.");
                }

                int si = (srcY * pageWidth + srcX) * 4;
                int di = dstRow + ox * 4;
                byte r = pagePixels[si];
                byte g = pagePixels[si + 1];
                byte b = pagePixels[si + 2];
                byte a = pagePixels[si + 3];

                if (unpremultiply)
                {
                    destination[di] = UnpremultiplyChannel(r, a);
                    destination[di + 1] = UnpremultiplyChannel(g, a);
                    destination[di + 2] = UnpremultiplyChannel(b, a);
                    destination[di + 3] = a;
                }
                else
                {
                    destination[di] = r;
                    destination[di + 1] = g;
                    destination[di + 2] = b;
                    destination[di + 3] = a;
                }
            }
        }
    }

    private static void UnpremultiplyInPlace(byte[] pixels, CancellationToken cancellationToken)
    {
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if ((i & 0x3FFF) == 0 && i > 0)
                cancellationToken.ThrowIfCancellationRequested();

            byte a = pixels[i + 3];
            if (a == 255)
                continue;

            pixels[i] = UnpremultiplyChannel(pixels[i], a);
            pixels[i + 1] = UnpremultiplyChannel(pixels[i + 1], a);
            pixels[i + 2] = UnpremultiplyChannel(pixels[i + 2], a);
        }
    }

    private static byte UnpremultiplyChannel(byte value, byte alpha) =>
        alpha == 0
            ? (byte)0
            : alpha == 255
                ? value
                : (byte)Math.Min(255, (value * 255 + alpha / 2) / alpha);

    private static Dictionary<string, string> BuildRegionMetadata(string normalizedPath, AtlasPage page, AtlasRegion region)
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["spine.page"] = normalizedPath,
            ["spine.region"] = region.Name,
            ["spine.index"] = region.Index.ToString(CultureInfo.InvariantCulture),
            ["spine.bounds"] = string.Create(CultureInfo.InvariantCulture, $"{region.X},{region.Y},{region.Width},{region.Height}"),
            ["spine.rotate"] = region.RotateDegrees.ToString(CultureInfo.InvariantCulture),
            ["spine.orig"] = string.Create(CultureInfo.InvariantCulture, $"{region.OrigWidth},{region.OrigHeight}"),
            ["spine.offset"] = string.Create(CultureInfo.InvariantCulture, $"{region.OffsetX},{region.OffsetY}"),
            ["spine.pma"] = page.PremultipliedAlpha ? "true" : "false"
        };

        if (page.Format is not null) metadata["spine.format"] = page.Format;
        if (page.Filter is not null) metadata["spine.filter"] = page.Filter;
        if (page.Repeat is not null) metadata["spine.repeat"] = page.Repeat;
        if (page.Scale is not null) metadata["spine.scale"] = page.Scale;
        if (region.Split is not null) metadata["spine.split"] = region.Split;
        if (region.Pad is not null) metadata["spine.pad"] = region.Pad;
        return metadata;
    }

    private static bool HasSpineAtlasStructure(ReadOnlySpan<char> text, bool truncated)
    {
        int position = 0;
        bool inPage = false;
        bool inRegion = false;
        bool hasAnyPage = false;
        int recognizedPageFields = 0;
        bool regionHasBounds = false;
        bool regionHasXy = false;
        bool regionHasSize = false;
        int completeRegions = 0;

        while (TryReadNextLine(text, ref position, out ReadOnlySpan<char> rawLine))
        {
            foreach (char ch in rawLine)
            {
                if (ch < 0x20 && ch != '\t')
                    return false;
            }

            ReadOnlySpan<char> line = rawLine.Trim();
            if (line.IsEmpty)
            {
                if (inRegion)
                {
                    if (regionHasBounds || (regionHasXy && regionHasSize))
                        completeRegions++;
                    inRegion = false;
                    regionHasBounds = regionHasXy = regionHasSize = false;
                }
                inPage = false;
                continue;
            }

            int colon = line.IndexOf(':');
            if (!inPage)
            {
                if (colon >= 0)
                    return false;

                inPage = true;
                hasAnyPage = true;
                inRegion = false;
                continue;
            }

            if (colon < 0)
            {
                if (inRegion && (regionHasBounds || (regionHasXy && regionHasSize)))
                    completeRegions++;

                inRegion = true;
                regionHasBounds = regionHasXy = regionHasSize = false;
                continue;
            }

            ReadOnlySpan<char> key = line[..colon].Trim();
            ReadOnlySpan<char> value = line[(colon + 1)..].Trim();
            if (key.IsEmpty || value.IsEmpty)
                return false;

            if (!inRegion)
            {
                if (!IsRecognizedPageFieldShape(key, value))
                    return false;
                recognizedPageFields++;
            }
            else
            {
                if (key.SequenceEqual("bounds"))
                {
                    if (!HasExactIntegerTokens(value, 4)) return false;
                    regionHasBounds = true;
                }
                else if (key.SequenceEqual("xy"))
                {
                    if (!HasExactIntegerTokens(value, 2)) return false;
                    regionHasXy = true;
                }
                else if (key.SequenceEqual("size"))
                {
                    if (!HasExactIntegerTokens(value, 2)) return false;
                    regionHasSize = true;
                }
                else if (key.SequenceEqual("offsets") || key.SequenceEqual("split") || key.SequenceEqual("pad"))
                {
                    if (!HasExactIntegerTokens(value, 4)) return false;
                }
                else if (key.SequenceEqual("orig") || key.SequenceEqual("offset"))
                {
                    if (!HasExactIntegerTokens(value, 2)) return false;
                }
                else if (key.SequenceEqual("rotate"))
                {
                    if (!value.Equals("true", StringComparison.OrdinalIgnoreCase) &&
                        !value.Equals("false", StringComparison.OrdinalIgnoreCase) &&
                        !HasExactIntegerTokens(value, 1))
                    {
                        return false;
                    }
                }
                else if (key.SequenceEqual("index"))
                {
                    if (!HasExactIntegerTokens(value, 1)) return false;
                }
                else
                {
                    // Spine 4.x allows custom key/value region entries; ignore them when probing only after real fields exist.
                    continue;
                }
            }
        }

        if (inRegion && (regionHasBounds || (regionHasXy && regionHasSize)))
            completeRegions++;

        if (!hasAnyPage)
            return false;

        if (completeRegions > 0)
            return true;

        return truncated && recognizedPageFields >= 2;
    }

    private static bool IsRecognizedPageFieldShape(ReadOnlySpan<char> key, ReadOnlySpan<char> value)
    {
        if (key.SequenceEqual("size"))
            return HasExactIntegerTokens(value, 2);

        if (key.SequenceEqual("format"))
            return ValidPageFormats.Contains(value.ToString());

        if (key.SequenceEqual("filter"))
        {
            int comma = value.IndexOf(',');
            if (comma < 0) return false;
            ReadOnlySpan<char> min = value[..comma].Trim();
            ReadOnlySpan<char> rest = value[(comma + 1)..];
            if (rest.IndexOf(',') >= 0) return false;
            ReadOnlySpan<char> mag = rest.Trim();
            return ValidPageFilters.Contains(min.ToString()) && ValidPageFilters.Contains(mag.ToString());
        }

        if (key.SequenceEqual("repeat"))
            return ValidPageRepeats.Contains(value.ToString());

        if (key.SequenceEqual("pma"))
            return value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                   value.Equals("false", StringComparison.OrdinalIgnoreCase);

        if (key.SequenceEqual("scale"))
            return float.TryParse(
                value,
                NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
                CultureInfo.InvariantCulture,
                out float scale) && float.IsFinite(scale);

        return false;
    }

    private static ParsedAtlas ParseAtlas(string text, ResourceLimits limits, CancellationToken cancellationToken)
    {
        ReadOnlySpan<char> span = text.AsSpan();
        int position = 0;
        int lineNumber = 0;
        var pages = new List<AtlasPage>();
        AtlasPageBuilder? currentPage = null;
        AtlasRegionBuilder? currentRegion = null;
        int totalRegions = 0;
        bool usedLegacySyntax = false;
        bool usedModernSyntax = false;

        void FinalizeRegion()
        {
            if (currentRegion is null)
                return;

            AtlasRegion region = currentRegion.Build(totalRegions, limits, ref usedLegacySyntax, ref usedModernSyntax);
            currentPage!.Regions.Add(region);
            totalRegions++;
            Size(totalRegions, limits.MaxEntryCount);
            currentRegion = null;
        }

        void FinalizePage()
        {
            if (currentPage is null)
                return;

            FinalizeRegion();
            Require(currentPage.Regions.Count > 0, $"Spine atlas page '{currentPage.ImagePath}' contains no regions.");
            pages.Add(currentPage.Build());
            currentPage = null;
        }

        while (TryReadNextLine(span, ref position, out ReadOnlySpan<char> rawLine))
        {
            lineNumber++;
            if ((lineNumber & (CancellationLineStride - 1)) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            for (int i = 0; i < rawLine.Length; i++)
            {
                if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (rawLine[i] < 0x20 && rawLine[i] != '\t')
                    throw new InvalidDataException($"Invalid control character in Spine atlas line {lineNumber}.");
            }

            ReadOnlySpan<char> line = rawLine.Trim();
            if (line.IsEmpty)
            {
                FinalizePage();
                continue;
            }

            int colon = line.IndexOf(':');
            if (currentPage is null)
            {
                Require(colon < 0, $"Spine atlas line {lineNumber}: expected page texture name.");
                Size(pages.Count + 1L, limits.MaxEntryCount);
                currentPage = new AtlasPageBuilder(line.ToString());
                continue;
            }

            if (colon < 0)
            {
                FinalizeRegion();
                currentRegion = new AtlasRegionBuilder(line.ToString(), lineNumber);
                continue;
            }

            ReadOnlySpan<char> key = line[..colon].Trim();
            ReadOnlySpan<char> value = line[(colon + 1)..].Trim();
            Require(!key.IsEmpty && !value.IsEmpty, $"Spine atlas line {lineNumber}: invalid key/value entry.");

            if (currentRegion is null)
                ApplyPageField(currentPage, key, value, limits, lineNumber);
            else
                ApplyRegionField(currentRegion, key, value, lineNumber);
        }

        FinalizePage();

        string syntaxKind = (usedLegacySyntax, usedModernSyntax) switch
        {
            (true, true) => "mixed",
            (true, false) => "legacy",
            _ => "v4"
        };

        return new ParsedAtlas(pages, totalRegions, syntaxKind);
    }

    private static void ApplyPageField(
        AtlasPageBuilder page,
        ReadOnlySpan<char> key,
        ReadOnlySpan<char> value,
        ResourceLimits limits,
        int lineNumber)
    {
        if (key.SequenceEqual("size"))
        {
            Require(page.SeenFields.Add("size"), $"Spine atlas line {lineNumber}: duplicate page 'size' field.");
            var (w, h) = ParseExactInts2(value, lineNumber, "size");
            Require(w > 0 && h > 0, $"Spine atlas line {lineNumber}: page size must be positive.");
            Size(Math.Max(w, h), limits.MaxImageDimension);
            page.DeclaredWidth = w;
            page.DeclaredHeight = h;
        }
        else if (key.SequenceEqual("format"))
        {
            Require(page.SeenFields.Add("format"), $"Spine atlas line {lineNumber}: duplicate page 'format' field.");
            string format = value.ToString();
            Require(ValidPageFormats.Contains(format), $"Spine atlas line {lineNumber}: unknown page format '{format}'.");
            page.Format = format;
        }
        else if (key.SequenceEqual("filter"))
        {
            Require(page.SeenFields.Add("filter"), $"Spine atlas line {lineNumber}: duplicate page 'filter' field.");
            int comma = value.IndexOf(',');
            Require(comma >= 0, $"Spine atlas line {lineNumber}: invalid filter entry.");
            ReadOnlySpan<char> min = value[..comma].Trim();
            ReadOnlySpan<char> rest = value[(comma + 1)..];
            Require(rest.IndexOf(',') < 0, $"Spine atlas line {lineNumber}: invalid filter entry.");
            string minStr = min.ToString();
            string magStr = rest.Trim().ToString();
            Require(
                ValidPageFilters.Contains(minStr) && ValidPageFilters.Contains(magStr),
                $"Spine atlas line {lineNumber}: unknown filter '{minStr}, {magStr}'.");
            page.Filter = $"{minStr},{magStr}";
        }
        else if (key.SequenceEqual("repeat"))
        {
            Require(page.SeenFields.Add("repeat"), $"Spine atlas line {lineNumber}: duplicate page 'repeat' field.");
            string repeat = value.ToString();
            Require(ValidPageRepeats.Contains(repeat), $"Spine atlas line {lineNumber}: unknown repeat mode '{repeat}'.");
            page.Repeat = repeat;
        }
        else if (key.SequenceEqual("pma"))
        {
            Require(page.SeenFields.Add("pma"), $"Spine atlas line {lineNumber}: duplicate page 'pma' field.");
            if (value.Equals("true", StringComparison.OrdinalIgnoreCase))
                page.PremultipliedAlpha = true;
            else if (value.Equals("false", StringComparison.OrdinalIgnoreCase))
                page.PremultipliedAlpha = false;
            else
                throw new InvalidDataException($"Spine atlas line {lineNumber}: invalid 'pma' value '{value}'.");
        }
        else if (key.SequenceEqual("scale"))
        {
            Require(page.SeenFields.Add("scale"), $"Spine atlas line {lineNumber}: duplicate page 'scale' field.");
            Require(
                float.TryParse(
                    value,
                    NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
                    CultureInfo.InvariantCulture,
                    out float scale) && float.IsFinite(scale) && scale > 0f,
                $"Spine atlas line {lineNumber}: invalid page 'scale' value '{value}'.");
            page.Scale = scale.ToString("R", CultureInfo.InvariantCulture);
        }
        else
        {
            throw new InvalidDataException($"Spine atlas line {lineNumber}: unknown page field '{key}'.");
        }
    }

    private static void ApplyRegionField(
        AtlasRegionBuilder region,
        ReadOnlySpan<char> key,
        ReadOnlySpan<char> value,
        int lineNumber)
    {
        if (key.SequenceEqual("bounds"))
        {
            Require(region.SeenFields.Add("bounds"), $"Spine atlas line {lineNumber}: duplicate region 'bounds' field.");
            var (x, y, w, h) = ParseExactInts4(value, lineNumber, "bounds");
            Require(x >= 0 && y >= 0 && w > 0 && h > 0, $"Spine atlas line {lineNumber}: invalid region bounds.");
            region.HasBounds = true;
            region.X = x;
            region.Y = y;
            region.Width = w;
            region.Height = h;
        }
        else if (key.SequenceEqual("xy"))
        {
            Require(region.SeenFields.Add("xy"), $"Spine atlas line {lineNumber}: duplicate region 'xy' field.");
            var (x, y) = ParseExactInts2(value, lineNumber, "xy");
            Require(x >= 0 && y >= 0, $"Spine atlas line {lineNumber}: invalid region 'xy'.");
            region.HasXy = true;
            region.X = x;
            region.Y = y;
        }
        else if (key.SequenceEqual("size"))
        {
            Require(region.SeenFields.Add("size"), $"Spine atlas line {lineNumber}: duplicate region 'size' field.");
            var (w, h) = ParseExactInts2(value, lineNumber, "size");
            Require(w > 0 && h > 0, $"Spine atlas line {lineNumber}: invalid region 'size'.");
            region.HasSize = true;
            region.Width = w;
            region.Height = h;
        }
        else if (key.SequenceEqual("offsets"))
        {
            Require(region.SeenFields.Add("offsets"), $"Spine atlas line {lineNumber}: duplicate region 'offsets' field.");
            var (ox, oy, ow, oh) = ParseExactInts4(value, lineNumber, "offsets");
            region.HasOffsets = true;
            region.OffsetX = ox;
            region.OffsetY = oy;
            region.OrigWidth = ow;
            region.OrigHeight = oh;
        }
        else if (key.SequenceEqual("orig"))
        {
            Require(region.SeenFields.Add("orig"), $"Spine atlas line {lineNumber}: duplicate region 'orig' field.");
            var (ow, oh) = ParseExactInts2(value, lineNumber, "orig");
            region.HasOrig = true;
            region.OrigWidth = ow;
            region.OrigHeight = oh;
        }
        else if (key.SequenceEqual("offset"))
        {
            Require(region.SeenFields.Add("offset"), $"Spine atlas line {lineNumber}: duplicate region 'offset' field.");
            var (ox, oy) = ParseExactInts2(value, lineNumber, "offset");
            region.HasOffset = true;
            region.OffsetX = ox;
            region.OffsetY = oy;
        }
        else if (key.SequenceEqual("rotate"))
        {
            Require(region.SeenFields.Add("rotate"), $"Spine atlas line {lineNumber}: duplicate region 'rotate' field.");
            if (value.Equals("false", StringComparison.OrdinalIgnoreCase))
            {
                region.RotateDegrees = 0;
            }
            else if (value.Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                region.RotateDegrees = 90;
            }
            else
            {
                Require(
                    int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int degrees),
                    $"Spine atlas line {lineNumber}: invalid region 'rotate' value '{value}'.");
                if (degrees is not (0 or 90 or 180 or 270))
                {
                    throw new FormatFailure(
                        DiagnosticCode.UnsupportedVariant,
                        $"Spine atlas line {lineNumber}: unsupported region rotation angle {degrees}.");
                }
                region.RotateDegrees = degrees;
            }
        }
        else if (key.SequenceEqual("index"))
        {
            Require(region.SeenFields.Add("index"), $"Spine atlas line {lineNumber}: duplicate region 'index' field.");
            Require(
                int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int index) && index >= -1,
                $"Spine atlas line {lineNumber}: invalid region 'index' value '{value}'.");
            region.Index = index;
        }
        else if (key.SequenceEqual("split"))
        {
            Require(region.SeenFields.Add("split"), $"Spine atlas line {lineNumber}: duplicate region 'split' field.");
            var (left, right, top, bottom) = ParseExactInts4(value, lineNumber, "split");
            Require(
                left >= 0 && right >= 0 && top >= 0 && bottom >= 0,
                $"Spine atlas line {lineNumber}: 'split' values must be non-negative.");
            region.Split = string.Create(CultureInfo.InvariantCulture, $"{left},{right},{top},{bottom}");
        }
        else if (key.SequenceEqual("pad"))
        {
            Require(region.SeenFields.Add("pad"), $"Spine atlas line {lineNumber}: duplicate region 'pad' field.");
            var (left, right, top, bottom) = ParseExactInts4(value, lineNumber, "pad");
            region.Pad = string.Create(CultureInfo.InvariantCulture, $"{left},{right},{top},{bottom}");
        }
    }

    private static bool TryReadNextLine(ReadOnlySpan<char> text, ref int position, out ReadOnlySpan<char> line)
    {
        if (position >= text.Length)
        {
            line = default;
            return false;
        }

        int start = position;
        int relativeBreak = text[start..].IndexOfAny('\r', '\n');
        if (relativeBreak < 0)
        {
            line = text[start..];
            position = text.Length;
            return true;
        }

        line = text.Slice(start, relativeBreak);
        int next = start + relativeBreak;
        if (text[next] == '\r' && next + 1 < text.Length && text[next + 1] == '\n')
            position = next + 2;
        else
            position = next + 1;
        return true;
    }

    private static bool HasExactIntegerTokens(ReadOnlySpan<char> value, int expectedCount)
    {
        int count = 0;
        ReadOnlySpan<char> remaining = value;
        while (true)
        {
            int comma = remaining.IndexOf(',');
            ReadOnlySpan<char> part = (comma < 0 ? remaining : remaining[..comma]).Trim();
            if (part.IsEmpty || !int.TryParse(part, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
                return false;
            count++;
            if (comma < 0)
                return count == expectedCount;
            remaining = remaining[(comma + 1)..];
        }
    }

    private static (int A, int B) ParseExactInts2(ReadOnlySpan<char> value, int lineNumber, string fieldName)
    {
        Span<int> parsed = stackalloc int[2];
        ParseExactInts(value, parsed, lineNumber, fieldName);
        return (parsed[0], parsed[1]);
    }

    private static (int A, int B, int C, int D) ParseExactInts4(ReadOnlySpan<char> value, int lineNumber, string fieldName)
    {
        Span<int> parsed = stackalloc int[4];
        ParseExactInts(value, parsed, lineNumber, fieldName);
        return (parsed[0], parsed[1], parsed[2], parsed[3]);
    }

    private static void ParseExactInts(ReadOnlySpan<char> value, Span<int> output, int lineNumber, string fieldName)
    {
        int index = 0;
        ReadOnlySpan<char> remaining = value;
        while (true)
        {
            int comma = remaining.IndexOf(',');
            ReadOnlySpan<char> part = (comma < 0 ? remaining : remaining[..comma]).Trim();
            Require(
                index < output.Length &&
                !part.IsEmpty &&
                int.TryParse(part, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out output[index]),
                $"Spine atlas line {lineNumber}: invalid '{fieldName}' value '{value}'.");
            index++;
            if (comma < 0)
            {
                Require(
                    index == output.Length,
                    $"Spine atlas line {lineNumber}: '{fieldName}' expects {output.Length} integers.");
                return;
            }
            remaining = remaining[(comma + 1)..];
        }
    }

    private sealed class TexturePageGroup(string normalizedPath)
    {
        public string NormalizedPath { get; } = normalizedPath;
        public List<AtlasPage> Pages { get; } = [];
        public int TotalRegions { get; set; }
    }

    private sealed record ParsedAtlas(List<AtlasPage> Pages, int TotalRegions, string SyntaxKind);

    private sealed record AtlasPage(
        string ImagePath,
        int? DeclaredWidth,
        int? DeclaredHeight,
        string? Format,
        string? Filter,
        string? Repeat,
        bool PremultipliedAlpha,
        string? Scale,
        List<AtlasRegion> Regions);

    private sealed record AtlasRegion(
        int OutputOrder,
        string Name,
        int X,
        int Y,
        int Width,
        int Height,
        int OffsetX,
        int OffsetY,
        int OrigWidth,
        int OrigHeight,
        int RotateDegrees,
        int Index,
        string? Split,
        string? Pad);

    private sealed class AtlasPageBuilder(string imagePath)
    {
        public string ImagePath { get; } = imagePath;
        public HashSet<string> SeenFields { get; } = new(StringComparer.Ordinal);
        public int? DeclaredWidth { get; set; }
        public int? DeclaredHeight { get; set; }
        public string? Format { get; set; }
        public string? Filter { get; set; }
        public string? Repeat { get; set; }
        public bool PremultipliedAlpha { get; set; }
        public string? Scale { get; set; }
        public List<AtlasRegion> Regions { get; } = [];

        public AtlasPage Build() =>
            new(ImagePath, DeclaredWidth, DeclaredHeight, Format, Filter, Repeat, PremultipliedAlpha, Scale, Regions);
    }

    private sealed class AtlasRegionBuilder(string name, int startLine)
    {
        public string Name { get; } = name;
        public int StartLine { get; } = startLine;
        public HashSet<string> SeenFields { get; } = new(StringComparer.Ordinal);
        public bool HasBounds { get; set; }
        public bool HasXy { get; set; }
        public bool HasSize { get; set; }
        public bool HasOffsets { get; set; }
        public bool HasOrig { get; set; }
        public bool HasOffset { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int OffsetX { get; set; }
        public int OffsetY { get; set; }
        public int OrigWidth { get; set; }
        public int OrigHeight { get; set; }
        public int RotateDegrees { get; set; }
        public int Index { get; set; } = -1;
        public string? Split { get; set; }
        public string? Pad { get; set; }

        public AtlasRegion Build(
            int outputOrder,
            ResourceLimits limits,
            ref bool usedLegacySyntax,
            ref bool usedModernSyntax)
        {
            Require(
                !(HasBounds && (HasXy || HasSize)),
                $"Spine atlas region '{Name}' (line {StartLine}): cannot mix 'bounds' with 'xy'/'size'.");
            Require(
                !(HasOffsets && (HasOrig || HasOffset)),
                $"Spine atlas region '{Name}' (line {StartLine}): cannot mix 'offsets' with 'orig'/'offset'.");

            if (HasBounds)
            {
                usedModernSyntax = true;
            }
            else
            {
                Require(
                    HasXy && HasSize,
                    $"Spine atlas region '{Name}' (line {StartLine}): missing 'bounds' or legacy 'xy'+'size'.");
                usedLegacySyntax = true;
            }

            if (HasOffsets)
            {
                usedModernSyntax = true;
            }
            else if (HasOrig || HasOffset)
            {
                Require(
                    HasOrig,
                    $"Spine atlas region '{Name}' (line {StartLine}): legacy 'offset' requires 'orig'.");
                usedLegacySyntax = true;
                if (!HasOffset)
                {
                    OffsetX = 0;
                    OffsetY = 0;
                }
            }
            else
            {
                OffsetX = 0;
                OffsetY = 0;
                OrigWidth = Width;
                OrigHeight = Height;
            }

            Size(Math.Max(Width, Height), limits.MaxImageDimension);
            Size(Math.Max(OrigWidth, OrigHeight), limits.MaxImageDimension);

            Require(
                OrigWidth >= Width && OrigHeight >= Height &&
                OffsetX >= 0 && OffsetY >= 0 &&
                (long)OffsetX + Width <= OrigWidth &&
                (long)OffsetY + Height <= OrigHeight,
                $"Spine atlas region '{Name}' (line {StartLine}): invalid offsets ({OffsetX},{OffsetY},{OrigWidth},{OrigHeight}) for size {Width}x{Height}.");

            return new AtlasRegion(
                outputOrder,
                Name,
                X,
                Y,
                Width,
                Height,
                OffsetX,
                OffsetY,
                OrigWidth,
                OrigHeight,
                RotateDegrees,
                Index,
                Split,
                Pad);
        }
    }
}
