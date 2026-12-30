namespace GalForge.Engines.Classic;

public static class ClassicWriterRegistration
{
    public static void Register(Action<IArchiveWriter> register)
    {
        register(new Xp3ArchiveWriter());
        register(new ZipArchiveWriter());
        register(new ArtemisPfsArchiveWriter());
        register(new BgiArcArchiveWriter());
        register(new AdvHdArcArchiveWriter());
        register(new CatSystem2IntArchiveWriter());
        register(new NScripterNsaArchiveWriter());
        register(new EscudeArcArchiveWriter());
        register(new MajiroArcArchiveWriter());
        register(new SoftPalPacArchiveWriter());
        register(new YuRisYpfArchiveWriter());
        register(new YukaYkcArchiveWriter());
        register(new LiarXflArchiveWriter());
        register(new SilkysArcArchiveWriter());
        register(new GameDatArchiveWriter());
        register(new HunexHfaArchiveWriter());
        register(new MagesMpkArchiveWriter());
        register(new SiglusPckArchiveWriter());
    }
}
