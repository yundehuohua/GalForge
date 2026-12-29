namespace GalForge.Engines.Classic;

internal static class ClassicLongTailRegistration
{
    internal static void RegisterMagic(Action<IArchiveFormat> add)
    {
        add(new MaikaMik(false));
        add(new MaikaMik(true));
        add(new UmeMgx());
        add(new DenDaf1());
        add(new AdsPog());
        add(new IsmIsa());
        add(new FfaM2());
        add(new TanakaPcmBank(false));
        add(new TanakaPcmBank(true));
        add(new TanakaWsm(false));
        add(new TanakaWsm(true));
        add(new NipponCasn());
        add(new NipponPsfs());
        add(new CromwellPack());
        add(new CromwellOpk());
    }

    internal static void RegisterStructural(Action<IArchiveFormat> add)
    {
        add(new AbogadoPak());
        add(new TriangleBmx());
        add(new SeraphVoice());
        add(new CsWareDat());
        add(new YoukaiDat(false));
        add(new YoukaiDat(true));
        add(new YoukaiSound());
    }

    internal static void RegisterImages(Action<IImageDecoder> add)
    {
        add(new ElfHiz(false));
        add(new ElfHiz(true));
        add(new TriangleTri());
        add(new BlueGaleBitmap(false));
        add(new BlueGaleBitmap(true));
        add(new UmeGrx("GRX"));
        add(new UmeGrx("MGX"));
        add(new UmeGrx("SGX"));
        add(new NipponNmt());
    }

    internal static void RegisterAudio(Action<IAudioDecoder>? add)
    {
        if (add is null) return;
        add(new MaikaWv5());
        add(new SlgVoi());
        add(new SviuKpv());
        add(new AnimePcm());
    }
}
