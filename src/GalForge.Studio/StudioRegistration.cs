using GalForge.Core.Studio;

namespace GalForge.Studio;

/// <summary>Registration entry point for the headless sprite engine.</summary>
public static class StudioRegistration
{
    public static ISpriteCompositor CreateCompositor() => new SkiaSpriteCompositor();
}
