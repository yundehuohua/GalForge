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
        add(new ElfHedArchive());
        add(new StackGpkArchive());
        add(new VnEngineAxrArchive());
        add(new AimsPackArchive());
        add(new DacDpkArchive());
        add(new MaikaMk2Archive());
        add(new PrimelPcfArchive());
        add(new TechGianBinArchive());
        add(new NekoSdkPakArchive());
        add(new LiveMakerVfArchive());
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
        add(new ElfAi5DatArchive());
        add(new ElfAi5ArcArchive());
        add(new BlackCycGpkArchive());
        add(new BlackCycVpkArchive());
        add(new UGosDetArchive());
        add(new BananaPkArchive());
        add(new AbogadoDskArchive());
        add(new KaasPdArchive());
        add(new GScripterDataArchive());
        add(new MaikaBkArchive());
        add(new TriangleCgfArchive());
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
        add(new ElfGccImage());
        add(new ElfGphImage());
        add(new BlackCycDwqImage());
        add(new UGosBmpImage());
        add(new AbogadoKgImage());
        add(new OtemotoMagImage());
        add(new MebiusMcgImage());
        add(new DacDgcImage());
        add(new PrimelGbcImage());
        add(new Ps1TimImage());
        add(new LiveMakerGalImage());
        add(new BananaGecImage());
        add(new BananaMagImage());
        add(new MacintoshPictImage());
        add(new KaasPicImage());
        add(new TriangleIafImage());
        add(new UGosTxtImage());
    }

    internal static void RegisterAudio(Action<IAudioDecoder>? add)
    {
        if (add is null) return;
        add(new MaikaWv5());
        add(new SlgVoi());
        add(new SviuKpv());
        add(new AnimePcm());
        add(new BlackCycVawAudio());
        add(new MebiusKoeAudio());
        add(new AbogadoAdpAudio());
    }
}
