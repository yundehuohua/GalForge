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
    }
}
