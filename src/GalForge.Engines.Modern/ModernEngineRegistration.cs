using GalForge.Core.Archives;
using GalForge.Core.Media;

namespace GalForge.Engines.Modern;

/// <summary>
/// Registration entry point for modern cross-platform visual novel engines.
/// </summary>
public static class ModernEngineRegistration
{
    public static void Register(
        Action<IArchiveFormat> addArchive,
        Action<IImageDecoder> addImage,
        Action<IAudioDecoder> addAudio)
    {
        ArgumentNullException.ThrowIfNull(addArchive);
        ArgumentNullException.ThrowIfNull(addImage);
        ArgumentNullException.ThrowIfNull(addAudio);

        addArchive(new UnityBundleArchiveFormat());
        addArchive(new UnityAssetsArchiveFormat());
        addArchive(new UnityResourceArchiveFormat());
        addArchive(new UnityStreamingTexturesFormat());
        addArchive(new AsarArchiveFormat());
        addArchive(new RpgMakerImageContainerFormat());
        addArchive(new RgssadArchiveFormat());
        addArchive(new RenPyRpaArchiveFormat());
        addArchive(new GodotPckArchiveFormat());

        addAudio(new RpgMakerAudioDecoder());
        addAudio(new Fsb5AudioDecoder());
    }
}
