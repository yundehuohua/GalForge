namespace GalForge.Engines.Classic;

public static class ClassicImageEncoderRegistration
{
    public static void Register(Action<IImageEncoder> register)
    {
        register(new TlgImageEncoder());
        register(new Hg3ImageEncoder());
        register(new BgiCbgImageEncoder());
        register(new PnaImageEncoder());
        register(new WipImageEncoder());
        register(new G00ImageEncoder());
    }
}
