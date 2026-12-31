namespace GalForge.Engines.Classic;

internal static class ClassicLongTailWave3Batch2Registration
{
    internal static void RegisterMagic(Action<IArchiveFormat> add)
    {
        add(new LambdaLaxArchive());
        add(new SlgSzsArchive());
        add(new AilLnk2Archive());
        add(new ArtdinkDatArchive());
        add(new DaiSystemPacArchive());
        add(new LiveMakerGalXArchive());
        add(new PalmTreeArArchive());
        add(new PandoraPbxArchive());
        add(new EmonEngineEmeArchive());
        add(new LittlewitchRepiPackArchive());
        add(new MicroVisionArc1Archive());
        add(new ScrPlayerPakArchive());
        add(new TanakaArcGArchive());
        add(new TanakaSmvArchive());
        add(new TanukiSoftTacArchive());
        add(new CsWareArc2Archive());
        add(new CsWarePcsArchive());
        add(new MnpMmaArchive());
        add(new MokoProNnnnArchive());
    }

    internal static void RegisterStructural(Action<IArchiveFormat> add)
    {
        add(new NekoSdkDatArchive());
        add(new UMeSoftPkArchive());
        add(new ValkyriaDatArchive());
        add(new AilDatArchive());
        add(new AnkhGrpArchive());
        add(new HeadlockDatArchive());
        add(new EternityMirisArchive());
        add(new SideBDatArchive());
        add(new FogDatArchive());
    }

    internal static void RegisterImages(Action<IImageDecoder> add)
    {
        add(new LambdaClsImage());
        add(new SlgAlbImage());
        add(new SlgTigImage());
        add(new SlgTicImage());
        add(new SlgTimImage());
        add(new ValkyriaMg2Image());
        add(new IceIbmImage());
        add(new LiveMakerGalXImage());
        add(new PandoraXl24Image());
        add(new EternitySgfImage());
        add(new IsmIsgImage());
        add(new ScrPlayerImg2Image());
        add(new ScrPlayerImgImage());
        add(new TanakaBcImage());
        add(new CsWareB5Image());
        add(new CsWareBpcImage());
        add(new CsWareGdtImage());
        add(new MokoProNnnnImage());
    }

    internal static void RegisterAudio(Action<IAudioDecoder>? add)
    {
        if (add is null) return;
        add(new MokoProNnnnAudio());
    }
}
