using GalForge.Core.Archives;
using GalForge.Core.Media;
using GalForge.Core.Studio;

namespace GalForge.Engines.Classic;

/// <summary>
/// Registration entry point for classic Japanese visual novel engines.
/// Track A1 (Codex gpt-6.3-astra) implements all codecs inside GalForge.Engines.Classic.
/// </summary>
public static class ClassicEngineRegistration
{
    public static void Register(
        Action<IArchiveFormat> addArchive,
        Action<IImageDecoder> addImage,
        Action<ISpriteMetadataReader> addSpriteMetadata)
    {
        _ = addArchive;
        _ = addImage;
        _ = addSpriteMetadata;
    }
}
