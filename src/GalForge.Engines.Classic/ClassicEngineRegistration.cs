namespace GalForge.Engines.Classic;

public static class ClassicEngineRegistration
{
    public static void Register(
        Action<IArchiveFormat> addArchive,
        Action<IImageDecoder> addImage,
        Action<ISpriteMetadataReader> addSpriteMetadata,
        Action<IAudioDecoder>? addAudio = null)
    {
        addArchive(new Xp3ArchiveFormat());
        addArchive(new SiglusPckArchiveFormat());
        addArchive(new ArtemisPfsArchiveFormat());
        addArchive(new BgiArcArchiveFormat());
        addArchive(new AdvHdArcArchiveFormat());
        addArchive(new CatSystem2IntArchiveFormat());
        addArchive(new LucifenLpkArchiveFormat());

        addImage(new TlgImageDecoder());
        addImage(new G00ImageDecoder());
        addImage(new BgiImageDecoder());
        addImage(new WipImageDecoder());
        addImage(new PnaImageDecoder());
        addImage(new Hg3ImageDecoder());
        addImage(new ElgImageDecoder());

        addSpriteMetadata(new KrkrFgimageMetadataReader());
        addSpriteMetadata(new G00SpriteMetadataReader());
        addSpriteMetadata(new ArtemisSpriteMetadataReader());
        addSpriteMetadata(new PnaSpriteMetadataReader());
        addSpriteMetadata(new Hg3SpriteMetadataReader());
        addSpriteMetadata(new PimgSpriteMetadataReader());

        addAudio?.Invoke(new SiglusOwpAudioDecoder());
    }
}
