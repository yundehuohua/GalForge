using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;

namespace GalForge.Core.Media;

/// <summary>Describes a single skeletal animation clip exposed by a Live2D or Spine model.</summary>
public sealed record AnimationClipInfo(
    string Name,
    float DurationSeconds,
    float DefaultFps = 30f);

/// <summary>
/// Interactive skeletal animation session (Live2D Cubism 3/4/5 or Spine 3.x/4.x) capable of rendering
/// any animation frame at an arbitrary timestamp into straight-alpha RGBA8888 pixels.
/// </summary>
public interface ISkeletonAnimationSession : IDisposable
{
    string EngineFamily { get; }
    string FormatId { get; }
    string DisplayName { get; }
    int DefaultWidth { get; }
    int DefaultHeight { get; }
    IReadOnlyList<AnimationClipInfo> Animations { get; }
    IReadOnlyList<string> SkinsOrExpressions { get; }
    IReadOnlyDictionary<string, string> Metadata { get; }

    Result<DecodedImage> RenderFrame(
        string? animationName,
        string? skinOrExpression,
        float timeSeconds,
        int targetWidth = 0,
        int targetHeight = 0,
        CancellationToken cancellationToken = default);
}

/// <summary>Format provider capable of opening a Live2D or Spine skeletal model for animation rendering.</summary>
public interface ISkeletonAnimationProvider : IFormatProbe
{
    ValueTask<Result<ISkeletonAnimationSession>> OpenAnimationAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context);
}
