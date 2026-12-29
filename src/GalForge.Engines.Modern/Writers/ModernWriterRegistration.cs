using GalForge.Core.Archives;

namespace GalForge.Engines.Modern;

public static class ModernWriterRegistration
{
    public static void Register(Action<IArchiveWriter> register)
    {
        register(new RenPyRpaArchiveWriter());
        register(new GodotPckArchiveWriter());
    }
}
