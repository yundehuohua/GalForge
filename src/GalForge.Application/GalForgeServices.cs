using System.Text;
using GalForge.Core.Catalog;
using GalForge.Core.Studio;
using GalForge.Engines.Classic;
using GalForge.Engines.Modern;
using GalForge.Infrastructure.Catalog;
using GalForge.Infrastructure.Extraction;
using GalForge.Infrastructure.Tools;
using GalForge.Studio;
using Microsoft.Extensions.DependencyInjection;

namespace GalForge.Application;

public static class GalForgeServices
{
    private static int _encodingRegistered;

    public static void EnsureCodePagesRegistered()
    {
        if (Interlocked.Exchange(ref _encodingRegistered, 1) == 0)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }
    }

    public static IServiceCollection AddGalForge(this IServiceCollection services)
    {
        EnsureCodePagesRegistered();

        services.AddSingleton<JsonSchemeCatalog>(_ =>
        {
            var catalog = new JsonSchemeCatalog();
            catalog.EngineSchemesChanged += ExternalSchemeOverlay.ApplyPacks;
            return catalog;
        });
        services.AddSingleton<ISchemeCatalog>(sp => sp.GetRequiredService<JsonSchemeCatalog>());
        services.AddSingleton<ISchemePackCatalog>(sp => sp.GetRequiredService<JsonSchemeCatalog>());
        services.AddSingleton<IRuntimeKeyExtractor, RuntimeKeyExtractor>();
        services.AddSingleton<IExtractionService, AtomicFileExtractionService>();
        services.AddSingleton<IExternalToolRunner, ExternalToolRunner>();
        services.AddSingleton<FormatRegistry>(_ =>
        {
            var registry = new FormatRegistry();
            ClassicEngineRegistration.Register(
                f => registry.AddArchiveFormat(f),
                d => registry.AddImageDecoder(d),
                m => registry.AddSpriteMetadataReader(m),
                a => registry.AddAudioDecoder(a),
                t => registry.AddTextDecoder(t),
                an => registry.AddAnimationProvider(an));
            ModernEngineRegistration.Register(
                f => registry.AddArchiveFormat(f),
                d => registry.AddImageDecoder(d),
                a => registry.AddAudioDecoder(a));
            ClassicWriterRegistration.Register(w => registry.AddArchiveWriter(w));
            ModernWriterRegistration.Register(w => registry.AddArchiveWriter(w));
            ClassicImageEncoderRegistration.Register(e => registry.AddImageEncoder(e));
            ClassicScriptEncoderRegistration.Register(e => registry.AddTextEncoder(e));
            return registry;
        });
        services.AddSingleton<EngineDetector>();
        services.AddSingleton<GlobalSearchService>();
        services.AddSingleton<ISpriteCompositor>(_ => StudioRegistration.CreateCompositor());
        services.AddSingleton<SpriteManifestLoader>();
        services.AddSingleton<SpriteBatchQueueService>();
        services.AddSingleton<ExtractionOrchestrator>();
        services.AddSingleton<ArchiveRepackService>();
        services.AddSingleton<ImageConversionService>();
        services.AddSingleton<ScriptWritebackService>(sp =>
            new ScriptWritebackService(sp.GetRequiredService<FormatRegistry>().TextEncoders));
        return services;
    }

    public static ServiceProvider BuildServiceProvider()
    {
        var services = new ServiceCollection();
        services.AddGalForge();
        return services.BuildServiceProvider();
    }
}
