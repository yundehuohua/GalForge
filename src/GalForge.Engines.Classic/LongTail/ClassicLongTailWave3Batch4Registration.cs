namespace GalForge.Engines.Classic;

internal static class ClassicLongTailWave3Batch4Registration
{
    internal static void RegisterMagic(Action<IArchiveFormat> add)
    {
        add(new DjSystemDatArchive());
        add(new EmicPackArchive());
        add(new MaiArcArchive());
        add(new PatisserieOzArchive());
        add(new AdvScripterPakArchive());
        add(new WildBugWbpArchive());
        add(new AnimeGameSystemDatArchive());
        add(new GLibGmlArchive());
        add(new MoonhirFpkArchive());
        add(new SohfuSkaArchive());
    }

    internal static void RegisterStructural(Action<IArchiveFormat> add)
    {
        add(new HecateDatArchive());
        add(new ZyxBdfArchive());
        add(new GameSystemChrArchive());
        add(new GameSystemCmpArchive());
        add(new GameSystemDatArchive());
        add(new GameSystemPureMailArchive());
        add(new OriginHedDatArchive());
        add(new OriginGafArchive());
        add(new SpeedRecArchive());
        add(new ActiveSoftAdpackArchive());
        add(new AnimeGameSystemAniArchive());
        add(new JamCreationDatArchive());
        add(new ParsleyYanepackArchive());
        add(new ParsleyCgV1Archive());
        add(new ParsleyCgV2Archive());
        add(new ParsleyDesertCgArchive());
        add(new ParsleyUcgArchive());
    }

    internal static void RegisterImages(Action<IImageDecoder> add)
    {
        add(new MaiCmImage());
        add(new MaiAmImage());
        add(new MaiMaskImage());
        add(new ZyxMtlImage());
        add(new ZyxSplImage());
        add(new ZyxXmgImage());
        add(new GameSystemBgdImage());
        add(new GameSystemCgdImage());
        add(new GameSystemChrImage());
        add(new IpacIesImage());
        add(new IpacIesRawImage());
        add(new WildBugWbmImage());
        add(new ActiveSoftEdtImage());
        add(new ActiveSoftEd8Image());
        add(new AnimeGameSystemCgImage());
        add(new JamCreationDpoImage());
        add(new SohfuDtlImage());
        add(new SohfuDtlcImage());
    }

    internal static void RegisterAudio(Action<IAudioDecoder>? add)
    {
        if (add is null) return;
        add(new GameSystemAdp4Audio());
        add(new WildBugWwaAudio());
    }
}
