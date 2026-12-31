namespace GalForge.Engines.Classic;

internal static class ClassicLongTailWave3Batch5Registration
{
    internal static void RegisterMagic(Action<IArchiveFormat> add)
    {
        add(new MacromediaDxrArchive());
        add(new MacromediaSwfArchive());
        add(new AirNovelAirArchive());
        add(new HypatiaHyPackArchive());
        add(new NononoNpfArchive());
        add(new TacticsArcArchive());
        add(new TacticsArc2Archive());
        add(new DvnArchive());
        add(new IllusionPpArchive());
        add(new TamaSoftEpkArchive());
    }

    internal static void RegisterStructural(Action<IArchiveFormat> add)
    {
        add(new GuyzwareGdpArchive());
        add(new NagsNfsArchive());
        add(new ScenePlayerPmaArchive());
        add(new ScenePlayerPmxArchive());
        add(new TacticsLstArchive());
        add(new TacticsYuArchive());
        add(new UcomDataArchive());
        add(new FfaBlackPackageArchive());
        add(new FfaJDatArchive());
        add(new RpmArcArchive());
    }

    internal static void RegisterImages(Action<IImageDecoder> add)
    {
        add(new VitaminMfcImage());
        add(new VitaminSbiImage());
        add(new C4GdImage());
        add(new C4XexGdImage());
        add(new ScenePlayerPmpImage());
        add(new TacticsTgfImage());
        add(new UcomGpcImage());
        add(new AdvSysGr2Image());
        add(new AdvSysPolaImage());
        add(new AdvSysGwdImage());
        add(new AntiqueGpdImage());
        add(new FfaPt1Image());
        add(new IllusionEmaBmpImage());
        add(new IllusionEmaTgaImage());
    }

    internal static void RegisterAudio(Action<IAudioDecoder>? add)
    {
        if (add is null) return;
        add(new MacromediaEdimAudio());
        add(new MacromediaSndAudio());
        add(new C4VmdAudio());
        add(new HypatiaAdpAudio());
        add(new ScenePlayerPmwAudio());
        add(new FfaWa1Audio());
        add(new FfaWa2Audio());
    }
}
