using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;

namespace GalForge.Core.Studio;

public enum SpriteBlendMode
{
    Normal = 0,
    Multiply = 1,
    Screen = 2,
    Add = 3,
    Overlay = 4,
    Darken = 5,
    Lighten = 6
}

public readonly record struct SpriteSourceRect(int X, int Y, int Width, int Height);

public sealed record SpriteLayerDefinition(
    string LayerId,
    string DisplayName,
    string SourceRef,
    int OffsetX = 0,
    int OffsetY = 0,
    int ZIndex = 0,
    bool Visible = true,
    float Opacity = 1.0f,
    SpriteBlendMode BlendMode = SpriteBlendMode.Normal,
    string? GroupId = null,
    SpriteSourceRect? SourceRect = null,
    int? SubImageIndex = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

public sealed record SpriteGroupDefinition(
    string GroupId,
    string DisplayName,
    bool MutuallyExclusive = false,
    bool Required = false,
    int SortOrder = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? ParentGroupId = null);

/// <summary>A complete bundle of layers, or a named empty choice for an optional overlay.</summary>
public sealed record SpriteVariantChoice(string Name, IReadOnlyList<string> LayerIds)
{
    /// <summary>Links poses and expressions for tables with outfit-specific faces.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Outfit { get; init; }
}

public sealed record SpriteVariantAxis(string Id, string DisplayName, IReadOnlyList<SpriteVariantChoice> Choices);

public sealed record SpriteCompositionDefinition(
    string Id,
    string Name,
    int CanvasWidth,
    int CanvasHeight,
    IReadOnlyList<SpriteGroupDefinition> Groups,
    IReadOnlyList<SpriteLayerDefinition> Layers,
    int SchemaVersion = 1,
    string? SourceFormatId = null,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SpriteVariantAxis>? VariantAxes { get; init; }
}

public interface ISpriteMetadataReader : IFormatProbe
{
    ValueTask<Result<IReadOnlyList<SpriteCompositionDefinition>>> ReadAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context);
}

/// <summary>Streams the original layers, independent of any flattened or capped preview frames.
/// The caller owns each returned image.</summary>
public interface IEmbeddedSpriteLayerReader
{
    IEnumerable<(string LayerId, DecodedImage Image)> ReadEmbeddedLayers(
        IBinarySource source, SpriteCompositionDefinition definition, OperationContext context);
}

public sealed record SpriteRenderOptions(
    bool TrimTransparent = false,
    int TrimPadding = 0,
    int? MaxOutputWidth = null,
    int? MaxOutputHeight = null);

public interface ISpriteCompositor
{
    ValueTask<Result<DecodedImage>> RenderAsync(
        SpriteCompositionDefinition composition,
        Func<SpriteLayerDefinition, CancellationToken, ValueTask<Result<DecodedImage>>> imageResolver,
        SpriteRenderOptions? options = null,
        CancellationToken cancellationToken = default);

    Result<byte[]> EncodePng(DecodedImage image);

    Result<byte[]> EncodeWebP(DecodedImage image, float quality = 90f, bool lossless = true);
}

public sealed record AutoAlignResult(
    int OffsetX,
    int OffsetY,
    double Confidence,
    bool IsAmbiguous,
    string DiagnosticNote);

public sealed record BatchExportItem(
    string RelativeOutputPath,
    IReadOnlyList<string> ActiveLayerIds);

public sealed record BatchExportPlan(
    int TotalCombinations,
    IReadOnlyList<BatchExportItem> Items,
    IReadOnlyList<string> CollisionPaths,
    bool ExceedsLimit);

public sealed record SpriteVariantFilter(
    IReadOnlyDictionary<string, IReadOnlySet<string>> AllowedChoicesByAxisId);

public sealed record SpriteVariantOptionInfo(
    string Key,
    string DisplayName,
    IReadOnlyList<string> LayerIds,
    string? Outfit = null,
    bool IsEmpty = false);

public sealed record SpriteVariantAxisInfo(
    string Id,
    string TokenName,
    string DisplayName,
    bool IsOptional,
    bool ScopedByOutfit,
    IReadOnlyList<SpriteVariantOptionInfo> Options);

public sealed record SpriteVariantInspection(
    IReadOnlyList<SpriteVariantAxisInfo> Axes,
    IReadOnlyList<string> FixedLayerIds,
    IReadOnlySet<string> ManagedLayerIds,
    IReadOnlyList<string> AvailableTokens);

public sealed record BatchExportSummary(
    int TotalCombinations,
    int CollisionCount,
    bool ExceedsLimit,
    string Groups,
    string? SampleFileName);
