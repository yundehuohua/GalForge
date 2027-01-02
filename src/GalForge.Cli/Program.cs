using System.Text.Json;
using System.Text.Json.Serialization;
using GalForge.Application;
using GalForge.Cli;
using GalForge.Core.Archives;
using GalForge.Core.Catalog;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using GalForge.Core.Vfs;
using GalForge.Engines.Classic;
using GalForge.Infrastructure.Security;
using GalForge.Studio;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    PrintHelp();
    return 0;
}

string command = args[0].ToLowerInvariant();
string[] subArgs = args[1..];
bool schemePack = command == "schemes" && SchemePackCommand.CanHandle(args);
var parsed = CliArgs.Parse(subArgs, outputOnly: schemePack || command == "encode-script");
var output = new CliOutput(command, parsed);
if (command is not ("schemes" or "detect" or "list" or "extract" or "pack" or "convert-image" or
    "runtime-key" or "compose" or "render-anim" or "encode-script"))
    return output.Usage($"Unknown command '{command}'. Run 'galforge --help'.");

if (parsed.Errors.Count > 0)
{
    if (parsed.Json) return output.Usage(string.Join(" ", parsed.Errors));
    foreach (string error in parsed.Errors) Console.Error.WriteLine($"Argument error: {error}");
    Console.Error.WriteLine("Run 'galforge --help' for usage.");
    return 2;
}

using var cts = new CancellationTokenSource();
void Cancel(object? sender, ConsoleCancelEventArgs e)
{
    e.Cancel = true;
    cts.Cancel();
}

try
{
    // The standalone pack command owns its own console handler and never loads the catalog.
    if (schemePack) return RunSchemePack(args, output);

    Console.CancelKeyPress += Cancel;
    if (command == "encode-script")
    {
        GalForgeServices.EnsureCodePagesRegistered();
        var encoders = new List<ITextEncoder>();
        ClassicScriptEncoderRegistration.Register(encoders.Add);
        return await EncodeScriptCommand.RunAsync(subArgs, new ScriptWritebackService(encoders), output, cts.Token);
    }

    using var sp = GalForgeServices.BuildServiceProvider();
    var catalog = sp.GetRequiredService<ISchemeCatalog>();
    await catalog.ReloadAsync(cts.Token);
    cts.Token.ThrowIfCancellationRequested();
    if (catalog is ISchemeCatalogHealth { UserOverridesLoadError: { Length: > 0 } loadErr })
    {
        output.Diagnostics.Report(DiagnosticMessage.Warn(DiagnosticCode.MalformedData, loadErr));
        if (!output.Json) Console.Error.WriteLine($"Warning: {loadErr}");
    }
    var registry = sp.GetRequiredService<FormatRegistry>();
    var extraKeys = new DictionaryKeyMaterialProvider();
    foreach (var (k, v) in parsed.Keys)
    {
        int colon = k.IndexOf(':');
        if (colon > 0) extraKeys.SetForEngine(k[..colon], k[(colon + 1)..], v);
        else extraKeys.Set(k, v);
    }

    string? keySource = command == "pack" ? parsed.SchemeDir : null;
    var ctx = new OperationContext
    {
        CancellationToken = cts.Token,
        Diagnostics = output.Diagnostics,
        Keys = catalog.BuildKeyProvider(keySource ?? parsed.Positionals.FirstOrDefault(), extraKeys)
    };

    return command switch
    {
        "schemes" => RunSchemes(catalog, output),
        "detect" => await RunDetectAsync(parsed, sp.GetRequiredService<EngineDetector>(), ctx, output),
        "list" => await RunListAsync(parsed, registry, ctx, output),
        "extract" => await RunExtractAsync(parsed, registry, sp.GetRequiredService<ExtractionOrchestrator>(), ctx, output),
        "pack" => await RunPackAsync(parsed, registry, sp.GetRequiredService<ArchiveRepackService>(), ctx, output),
        "convert-image" => await RunConvertImageAsync(parsed, registry, sp.GetRequiredService<ImageConversionService>(), ctx, output),
        "runtime-key" => await RunRuntimeKeyAsync(parsed, sp.GetRequiredService<IRuntimeKeyExtractor>(), catalog, ctx, output),
        "compose" => await RunComposeAsync(parsed, registry, sp.GetRequiredService<ISpriteCompositor>(),
            sp.GetRequiredService<SpriteManifestLoader>(), sp.GetRequiredService<SpriteBatchQueueService>(),
            sp.GetRequiredService<IExtractionService>(), ctx, output),
        "render-anim" => await RunRenderAnimAsync(parsed, registry, sp.GetRequiredService<ISpriteCompositor>(),
            sp.GetRequiredService<IExtractionService>(), ctx, output),
        _ => throw new InvalidOperationException($"Unhandled command '{command}'.")
    };
}
catch (OperationCanceledException)
{
    string message = command switch
    {
        "pack" => "Packing cancelled.",
        "convert-image" => "Image conversion cancelled.",
        _ => "Operation cancelled."
    };
    return output.Error(DiagnosticMessage.Error(DiagnosticCode.Cancelled, message));
}
catch (Exception ex)
{
    return output.ExceptionError(ex);
}
finally
{
    if (!schemePack) Console.CancelKeyPress -= Cancel;
}

static int RunSchemePack(string[] args, CliOutput output)
{
    if (!output.JsonV2) return SchemePackCommand.RunStandalone(args);

    // Reuse the standalone parser and bridge its single legacy JSON response.
    using var stdout = new StringWriter();
    var legacyArgs = args.Select(a => a == "--json-v2" ? "--json" : a).ToArray();
    int exitCode = SchemePackCommand.RunStandalone(legacyArgs, null, stdout, Console.Error);
    using var doc = JsonDocument.Parse(stdout.ToString());
    if (exitCode == 0) output.WriteJson(doc.RootElement);
    else output.WriteJson<object?>(null, doc.RootElement.GetProperty("error"));
    return exitCode;
}

static int RunSchemes(ISchemeCatalog catalog, CliOutput output)
{
    if (output.Json)
    {
        output.WriteJson(catalog.BuiltIn);
        return 0;
    }

    Console.WriteLine($"GalForge Scheme Catalog v{catalog.BuiltIn.SchemaVersion} (updated {catalog.BuiltIn.UpdatedAt})");
    foreach (var s in catalog.BuiltIn.Schemes)
    {
        Console.WriteLine($"  [{s.DefaultStatus,-18}] {s.FormatId,-26} {s.DisplayName} ({string.Join(", ", s.Extensions)})");
    }
    return 0;
}

static async Task<int> RunDetectAsync(CliArgs cli, EngineDetector detector, OperationContext ctx, CliOutput output)
{
    if (cli.Positionals.Count < 1)
    {
        return output.Usage("Usage: galforge detect <game-folder-or-archive> [--json]");
    }

    var res = await detector.InspectDirectoryAsync(cli.Positionals[0], ctx);
    if (!res.IsSuccess)
    {
        return output.Error(res.Error!);
    }

    if (cli.Json)
    {
        output.WriteJson(res.Value, diagnostics: res.Value.Diagnostics);
        return 0;
    }

    var r = res.Value;
    Console.WriteLine($"Scanned {r.FilesScanned} files under: {r.RootPath}");
    foreach (var item in r.DetectedEngines)
    {
        Console.WriteLine($"  - {item.EngineFamily} ({item.FormatId}) [{item.Status}] conf={item.Confidence:F2}");
        foreach (var ev in item.Evidence) Console.WriteLine($"      evidence: {ev}");
    }
    if (r.SpriteMetadataPaths.Count > 0)
    {
        Console.WriteLine($"Sprite metadata candidates ({r.SpriteMetadataPaths.Count}):");
        foreach (var p in r.SpriteMetadataPaths.Take(20)) Console.WriteLine($"  * {p}");
    }
    foreach (var d in r.Diagnostics) Console.WriteLine($"[{d.Severity}/{d.Code}] {d.Message}");
    return 0;
}

static async Task<int> RunListAsync(CliArgs cli, FormatRegistry registry, OperationContext ctx, CliOutput output)
{
    if (cli.Positionals.Count < 1)
    {
        return output.Usage("Usage: galforge list <archive-or-folder> [--json] [--key k=v]");
    }

    var open = await VirtualFileSystem.OpenPathAsync(cli.Positionals[0], registry, ctx);
    if (!open.IsSuccess)
    {
        return output.Error(open.Error!);
    }

    await using var vfs = open.Value;
    var nodes = new List<VfsNode>();
    var res = await CollectNodesAsync(vfs, vfs.Root.Id, archiveDepth: 0, ctx, nodes);
    if (!res.IsSuccess)
    {
        return output.Error(res.Error!);
    }

    var diagnostics = output.Diagnostics.Snapshot();
    var error = diagnostics.FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
    if (cli.Json)
    {
        output.WriteJson(error is null ? (object)nodes : new { ok = false, items = nodes, diagnostics }, error, diagnostics);
        return error is null ? 0 : 1;
    }

    foreach (var n in nodes)
    {
        string sz = n.Size.HasValue ? $"{n.Size.Value,12}" : "           -";
        Console.WriteLine($"{sz}  {n.Kind,-12}  {n.DisplayPath}");
    }
    foreach (var d in diagnostics) Console.Error.WriteLine($"[{d.Severity}/{d.Code}] {d.Message}");
    return error is null ? 0 : 1;
}

static async Task<int> RunExtractAsync(
    CliArgs cli,
    FormatRegistry registry,
    ExtractionOrchestrator orchestrator,
    OperationContext ctx,
    CliOutput output)
{
    if (cli.Positionals.Count < 1 || string.IsNullOrWhiteSpace(cli.Output))
    {
        return output.Usage("Usage: galforge extract <archive-or-folder> --output <dir> [--decode-images] [--decode-scripts] [--flat] [--overwrite] [--key k=v] [--json]");
    }

    var open = await VirtualFileSystem.OpenPathAsync(cli.Positionals[0], registry, ctx);
    if (!open.IsSuccess)
    {
        return output.Error(open.Error!);
    }

    await using var vfs = open.Value;
    var nodes = new List<VfsNode>();
    string? skipDirectory = null;
    if (vfs.Root.Kind == VfsNodeKind.Directory)
    {
        string relative = Path.GetRelativePath(cli.Positionals[0], cli.Output).Replace(Path.DirectorySeparatorChar, '/');
        if (SafePathValidator.PathIdentity.AreSamePath(cli.Positionals[0], cli.Output))
        {
            return output.Error(DiagnosticMessage.Error(DiagnosticCode.PathValidationFailed,
                "Choose an output directory different from the input directory."), 2);
        }
        // Re-running an export into a subfolder must not create out/out/... chains.
        if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith("../", StringComparison.Ordinal))
            skipDirectory = "/" + relative.TrimEnd('/');
    }
    var collected = await CollectNodesAsync(vfs, vfs.Root.Id, archiveDepth: 0, ctx, nodes, skipDirectory);
    if (!collected.IsSuccess)
    {
        return output.Error(collected.Error!);
    }

    var files = nodes.Where(n => n.Kind is VfsNodeKind.File or VfsNodeKind.ArchiveEntry || n.IsCompanionGroup).ToArray();
    var opts = new ExtractionOptions(
        DecodeImagesToPng: cli.DecodeImages,
        Overwrite: cli.Overwrite,
        PreserveDirectoryStructure: !cli.Flat,
        DecodeScriptsToText: cli.DecodeScripts || cli.DecodeImages);

    var summary = await orchestrator.ExtractNodesAsync(vfs, files, cli.Output!, opts, ctx);
    var traversalDiags = output.Diagnostics.Snapshot();
    var allDiags = traversalDiags.Concat(summary.Diagnostics).ToArray();
    int traversalFailures = traversalDiags.Count(d => d.Severity == DiagnosticSeverity.Error);
    int totalFailed = summary.Failed + traversalFailures;
    var combinedSummary = new ExtractionSummary(summary.Succeeded, totalFailed, allDiags);

    if (cli.Json)
    {
        output.WriteJson(combinedSummary, totalFailed == 0 ? null :
            allDiags.FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error) ??
            DiagnosticMessage.Error(DiagnosticCode.IoError, "Extraction failed."), allDiags);
    }
    else
    {
        Console.WriteLine($"Extracted {combinedSummary.Succeeded} item(s), {combinedSummary.Failed} failed -> {cli.Output}");
        foreach (var d in combinedSummary.Diagnostics) Console.WriteLine($"[{d.Severity}/{d.Code}] {d.Message}");
    }

    return totalFailed == 0 ? 0 : 1;
}

static async Task<int> RunPackAsync(CliArgs cli, FormatRegistry registry, ArchiveRepackService service,
    OperationContext context, CliOutput output)
{
    if (cli.ListFormats && cli.Positionals.Count == 0 && cli.Output is null)
    {
        if (cli.Json)
            output.WriteJson(registry.ArchiveWriters);
        else
            foreach (var writer in registry.ArchiveWriters)
            {
                var details = new List<string>();
                if (writer.SupportsCompression) details.Add("compression");
                if (writer.SupportsEncryption) details.Add($"encryption: {string.Join("/", writer.EncryptionKeyNames)}");
                if (writer.SupportedVariants.Count > 0) details.Add($"variants: {string.Join(", ", writer.SupportedVariants)}");
                string suffix = details.Count == 0 ? string.Empty : $" ({string.Join("; ", details)})";
                Console.WriteLine($"{writer.FormatId,-26} {string.Join(", ", writer.SupportedExtensions),-12} {writer.DisplayName}{suffix}");
            }
        return 0;
    }
    if (cli.ListFormats || cli.Positionals.Count != 1 || string.IsNullOrWhiteSpace(cli.Output))
    {
        return output.Error(DiagnosticMessage.Error(DiagnosticCode.MalformedData,
            "Usage: galforge pack --list-formats | galforge pack <input-dir> --output <archive-path> [--format <id>] [--variant <name>] [--key k=v] [--scheme-dir <dir>]"), 2);
    }

    var result = await service.RepackAsync(cli.Positionals[0], cli.Output, cli.Format,
        new ArchiveWriteOptions(cli.Compress ?? true, cli.Variant), cli.Overwrite, context);
    if (!result.IsSuccess) return output.Error(result.Error!);

    var summary = result.Value;
    if (cli.Json) output.WriteJson(summary);
    else Console.WriteLine($"Packed {summary.EntryCount} files into {summary.OutputPath} ({summary.FormatId}, {summary.OutputBytes:N0} bytes).");
    return 0;
}

static async Task<int> RunConvertImageAsync(
    CliArgs cli,
    FormatRegistry registry,
    ImageConversionService service,
    OperationContext context,
    CliOutput output)
{
    if (cli.ListFormats && cli.Positionals.Count == 0 && cli.Output is null)
    {
        if (cli.Json)
        {
            output.WriteJson(registry.ImageEncoders);
        }
        else
        {
            foreach (var encoder in registry.ImageEncoders)
            {
                var caps = new List<string>();
                if (encoder.SupportsCompression) caps.Add("compression");
                if (encoder.SupportsMultiFrame) caps.Add("multi-frame");
                if (encoder.SupportedVariants.Count > 0)
                    caps.Add($"variants={string.Join('|', encoder.SupportedVariants)}");
                string capText = caps.Count > 0 ? $" ({string.Join(", ", caps)})" : string.Empty;
                Console.WriteLine($"{encoder.FormatId,-26} {string.Join(", ", encoder.SupportedExtensions),-12} {encoder.DisplayName}{capText}");
            }
        }
        return 0;
    }

    if (cli.ListFormats || cli.Positionals.Count != 1 || string.IsNullOrWhiteSpace(cli.Output))
    {
        return output.Error(DiagnosticMessage.Error(DiagnosticCode.MalformedData,
            "Usage: galforge convert-image --list-formats | galforge convert-image <input-file|input-dir> --output <output-file|output-dir> [--format <id>] [--variant <name>] [--compress|--no-compress] [--multi-frame] [--offset-x <n>] [--offset-y <n>] [--canvas-width <n>] [--canvas-height <n>] [--overwrite] [--json]"), 2);
    }

    var options = new ImageEncodeOptions(
        Compress: cli.Compress ?? true,
        Variant: cli.Variant,
        OffsetX: cli.OffsetX,
        OffsetY: cli.OffsetY,
        CanvasWidth: cli.CanvasWidth,
        CanvasHeight: cli.CanvasHeight,
        ExtraOptions: cli.Keys.Count > 0 ? cli.Keys : null);

    string inputPath = cli.Positionals[0];
    if (Directory.Exists(inputPath))
    {
        var result = await service.ConvertDirectoryAsync(
            inputPath, cli.Output, cli.Format, options, cli.MultiFrame, cli.Overwrite, context);
        if (!result.IsSuccess)
        {
            return output.Error(result.Error!);
        }
        var summaries = result.Value;
        if (cli.Json)
        {
            output.WriteJson(summaries.Count == 1 && cli.MultiFrame ? (object)summaries[0] : summaries);
        }
        else if (cli.MultiFrame && summaries.Count == 1)
        {
            var s = summaries[0];
            Console.WriteLine($"Converted {s.FrameCount} frame(s) into {s.OutputPath} ({s.FormatId}, {s.Width}x{s.Height}, {s.OutputBytes:N0} bytes).");
        }
        else
        {
            long totalBytes = summaries.Sum(static s => s.OutputBytes);
            Console.WriteLine($"Converted {summaries.Count} image(s) -> {cli.Output} ({totalBytes:N0} bytes total).");
        }
        return 0;
    }
    else
    {
        var result = await service.ConvertFileAsync(
            inputPath, cli.Output, cli.Format, options, cli.Overwrite, context);
        if (!result.IsSuccess)
        {
            return output.Error(result.Error!);
        }
        var s = result.Value;
        if (cli.Json) output.WriteJson(s);
        else Console.WriteLine($"Converted {s.FrameCount} frame(s) into {s.OutputPath} ({s.FormatId}, {s.Width}x{s.Height}, {s.OutputBytes:N0} bytes).");
        return 0;
    }
}

static async Task<int> RunComposeAsync(
    CliArgs cli,
    FormatRegistry registry,
    ISpriteCompositor compositor,
    SpriteManifestLoader manifestLoader,
    SpriteBatchQueueService batchQueueService,
    IExtractionService extractionService,
    OperationContext ctx,
    CliOutput output)
{
    if (cli.Positionals.Count < 1 || string.IsNullOrWhiteSpace(cli.Output))
    {
        return output.Usage("Usage: galforge compose <project.json|metadata|folder|archive> --output <file|dir> [--format png|webp|psd] [--trim] [--trim-padding <n>] [--max-width <n>] [--max-height <n>] [--visible-only] [--rle] [--batch] [--batch-all] [--filter <axis=v1,v2>] [--template ...] [--auto-align] [--overwrite] [--json]");
    }

    string inputPath = Path.GetFullPath(cli.Positionals[0]);
    string fmt = (cli.Format ?? (cli.Batch || cli.BatchAll ? "png" : Path.GetExtension(cli.Output!).TrimStart('.'))).ToLowerInvariant();
    if ((cli.Batch || cli.BatchAll) && fmt is not ("png" or "webp"))
    {
        return output.Error(DiagnosticMessage.Error(
            DiagnosticCode.UnsupportedFormat,
            $"Batch compose supports only png and webp output, not '{fmt}'."));
    }
    var renderOpts = new SpriteRenderOptions(
        TrimTransparent: cli.Trim,
        TrimPadding: cli.Trim ? cli.TrimPadding : 0,
        MaxOutputWidth: cli.MaxWidth,
        MaxOutputHeight: cli.MaxHeight);
    SpriteVariantFilter? variantFilter = cli.VariantFilters.Count > 0
        ? new SpriteVariantFilter(cli.VariantFilters.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlySet<string>)new HashSet<string>(kv.Value, StringComparer.Ordinal),
            StringComparer.OrdinalIgnoreCase))
        : null;

    if (cli.BatchAll)
    {
        var openRes = await VirtualFileSystem.OpenForExplorerAsync(inputPath, registry, ctx);
        if (!openRes.IsSuccess) return output.Error(openRes.Error!);
        await using var vfs = openRes.Value;
        var listRes = await vfs.ListChildrenAsync(vfs.Root.Id, ctx);
        if (!listRes.IsSuccess) return output.Error(listRes.Error!);
        var metadataNodes = listRes.Value
            .Where(n => n.Metadata?.ContainsKey("unavailableReason") != true &&
                        (n.Capabilities & ArchiveEntryCapabilities.SpriteMetadata) != 0)
            .OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (metadataNodes.Length == 0)
            return output.Error(DiagnosticMessage.Error(DiagnosticCode.InvalidProject, $"No sprite metadata files found in {inputPath}."));

        string ext = fmt == "webp" ? "webp" : "png";
        string tpl = string.IsNullOrWhiteSpace(cli.Template) ? $"{{name}}_{{index:D4}}.{ext}" : cli.Template!;
        var queueOpts = new SpriteBatchQueueOptions(
            tpl, renderOpts, WebP: fmt == "webp", Overwrite: cli.Overwrite, CreateSubfolderPerCharacter: true, VariantFilter: variantFilter);
        var queueRes = await batchQueueService.RunAsync(vfs, metadataNodes, cli.Output!, queueOpts, ctx);
        if (queueRes.Cancelled) throw new OperationCanceledException(ctx.CancellationToken);

        bool ok = queueRes.TotalFailedImages == 0 && queueRes.SucceededCharacters > 0;
        if (cli.Json)
        {
            output.WriteJson(queueRes, ok ? null :
                queueRes.Diagnostics.FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error) ??
                DiagnosticMessage.Error(DiagnosticCode.IoError, "Batch sprite queue completed with failures or no exported characters."),
                queueRes.Diagnostics);
        }
        else
        {
            Console.WriteLine($"Batch queue exported {queueRes.TotalExportedImages} image(s) across {queueRes.SucceededCharacters}/{queueRes.TotalCharacters} character(s) ({queueRes.SkippedCharacters} skipped, {queueRes.TotalFailedImages} failed) -> {cli.Output}");
            foreach (var c in queueRes.Characters)
                Console.WriteLine(c.Skipped ? $"  [SKIP] {c.SourceName}: {c.SkipReason}" : $"  [OK] {c.SourceName} -> {c.OutputSubfolder}: {c.Succeeded}/{c.TotalCombinations} ({c.Failed} failed)");
        }
        return ok ? 0 : 1;
    }

    SpriteCompositionDefinition comp;
    string baseDir;
    bool isMetadataSource = false;
    StudioSessionManager? manifestSession = null;
    Dictionary<string, byte[]>? manifestSnapshot = null;
    var companionRefs = new List<string>();

    if (Directory.Exists(inputPath))
    {
        baseDir = inputPath;
        var imgFiles = Directory.EnumerateFiles(inputPath, "*", new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = FileAttributes.ReparsePoint })
            .Where(static f => !SafePathValidator.IsReparsePoint(f) &&
                               Path.GetExtension(f).ToLowerInvariant() is ".png" or ".webp" or ".bmp" or ".jpg" or ".jpeg")
            .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase)
            .Select(f =>
            {
                ctx.CancellationToken.ThrowIfCancellationRequested();
                using var info = SKCodec.Create(f);
                if (info is null || info.Info.Width <= 0 || info.Info.Height <= 0)
                    return (Rel: f, Name: Path.GetFileName(f), Width: 0, Height: 0, HasCoord: false, Coord: default(PngCoordinateInfo));
                bool hasCoord = false;
                PngCoordinateInfo coord = default;
                if (Path.GetExtension(f).Equals(".png", StringComparison.OrdinalIgnoreCase))
                {
                    using var fs = new GalForge.Infrastructure.IO.FileBinarySource(f);
                    hasCoord = PngCoordinateMetadata.TryRead(fs, ctx.Limits, out coord);
                }
                string rel = Path.GetRelativePath(inputPath, f).Replace('\\', '/');
                return (Rel: rel, Name: Path.GetFileName(f), Width: info.Info.Width, Height: info.Info.Height, HasCoord: hasCoord, Coord: coord);
            })
            .Where(static x => x.Width > 0 && x.Height > 0)
            .ToArray();

        if (imgFiles.Length == 0)
        {
            return output.Error(DiagnosticMessage.Error(DiagnosticCode.InvalidProject, $"No decodable images found in {inputPath}."));
        }

        string groupName = Path.GetFileName(inputPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        string safeGroupName = string.IsNullOrEmpty(groupName) ? "sprite" : groupName;
        bool sameCanvas = imgFiles.All(f => f.Width == imgFiles[0].Width && f.Height == imgFiles[0].Height);
        bool anyCoord = imgFiles.Any(f => f.HasCoord);
        if (!sameCanvas || anyCoord)
        {
            var diffInputs = imgFiles.Select(f => new SpriteDiffLayerInput(
                f.Rel, f.Name, f.Width, f.Height,
                f.HasCoord ? f.Coord.OffsetX : 0,
                f.HasCoord ? f.Coord.OffsetY : 0,
                0, 0, f.HasCoord,
                f.HasCoord && f.Coord.FrameCount > 1 && f.Coord.FrameWidth.HasValue && f.Coord.FrameHeight.HasValue
                    ? new SpriteSourceRect(0, 0, f.Coord.FrameWidth.Value, f.Coord.FrameHeight.Value) : null)).ToArray();
            if (!SpriteDiffSetAssembler.TryAssembleSelection(safeGroupName, diffInputs, requireStrongSignal: false, out var assembled) ||
                assembled is null)
            {
                return output.Error(DiagnosticMessage.Error(DiagnosticCode.InvalidProject, $"Could not assemble sprite/CG directory: {inputPath}."));
            }
            comp = assembled;
        }
        else
        {
            comp = SmartFilenameGrouper.GroupFiles(safeGroupName, imgFiles.Select(f => (f.Rel, f.Width, f.Height)).ToArray());
        }
    }
    else if (File.Exists(inputPath))
    {
        baseDir = Path.GetDirectoryName(inputPath) ?? Path.GetPathRoot(inputPath)!;
        Result<SpriteCompositionDefinition>? projectLoaded = null;
        if (Path.GetExtension(inputPath).Equals(".json", StringComparison.OrdinalIgnoreCase))
        {
            projectLoaded = await SpriteProjectSerializer.LoadFromFileAsync(inputPath, ctx.CancellationToken);
        }
        if (projectLoaded is { IsSuccess: true } okProject)
        {
            comp = okProject.Value;
        }
        else
        {
            var manifestRes = await manifestLoader.LoadLocalMetadataFileAsync(inputPath, ctx);
            if (!manifestRes.IsSuccess)
                return output.Error(projectLoaded?.Error ?? manifestRes.Error!);
            comp = manifestRes.Value.Composition;
            isMetadataSource = true;
            manifestSession = new StudioSessionManager();
            foreach (var (key, bytes) in manifestRes.Value.Assets)
            {
                manifestSession.ImageCache[key] = bytes;
            }
            companionRefs.AddRange(manifestRes.Value.ResolvedCompanionPaths);
            manifestSnapshot = manifestSession.CreateSnapshot();
            foreach (var d in manifestRes.Value.Diagnostics) output.Diagnostics.Report(d);
        }
    }
    else
    {
        return output.Error(DiagnosticMessage.Error(DiagnosticCode.InvalidProject, $"Input path not found: {inputPath}"));
    }

    static bool SameFullPath(string left, string right) =>
        SafePathValidator.PathIdentity.AreSamePath(left, right);

    HashSet<string> CollectProtectedInputPaths()
    {
        var protectedPaths = new HashSet<string>(SafePathValidator.PathIdentity.Comparer);
        if (File.Exists(inputPath)) protectedPaths.Add(Path.GetFullPath(inputPath));
        foreach (string inputRef in comp.Layers.Select(l => l.SourceRef).Concat(companionRefs))
        {
            if (SafePathValidator.ResolveSafeFullPath(baseDir, inputRef) is { IsSuccess: true } sourcePath)
                protectedPaths.Add(Path.GetFullPath(sourcePath.Value));
        }
        return protectedPaths;
    }

    // Strictly restrict ALL layer SourceRef paths inside baseDir (no absolute paths, no traversal, no symlinks).
    ValueTask<Result<DecodedImage>> ResolveLayer(SpriteLayerDefinition layer, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (manifestSession is not null && manifestSnapshot is not null)
            return manifestSession.ResolveLayerCachedAsync(layer, manifestSnapshot, null, ctx.Limits, ct);
        var safePath = SafePathValidator.ResolveSafeFullPath(baseDir, layer.SourceRef);
        if (!safePath.IsSuccess)
        {
            return ValueTask.FromResult(safePath.MapFailure<DecodedImage>());
        }

        return ValueTask.FromResult(StraightAlphaImageDecoder.DecodeFile(safePath.Value, ctx.Limits, layer.LayerId));
    }

    try
    {
        if (cli.AutoAlign && comp.Layers.Count > 1)
        {
            var ordered = comp.Layers.OrderBy(l => l.ZIndex).ToList();
            var baseRes = await ResolveLayer(ordered[0], ctx.CancellationToken);
            if (baseRes.IsSuccess)
            {
                using var baseImg = baseRes.Value;
                var updated = new List<SpriteLayerDefinition>(ordered.Count) { ordered[0] };
                for (int i = 1; i < ordered.Count; i++)
                {
                    var ovRes = await ResolveLayer(ordered[i], ctx.CancellationToken);
                    if (!ovRes.IsSuccess) { updated.Add(ordered[i]); continue; }
                    using var ovImg = ovRes.Value;
                    var align = AlphaEdgeAutoAligner.Align(baseImg, ovImg);
                    if (!align.IsAmbiguous)
                    {
                        updated.Add(ordered[i] with { OffsetX = align.OffsetX, OffsetY = align.OffsetY });
                    }
                    else
                    {
                        output.Diagnostics.Report(DiagnosticMessage.Warn(
                            DiagnosticCode.AmbiguousMatch,
                            $"Auto-align skipped ambiguous layer '{ordered[i].DisplayName}': {align.DiagnosticNote} (conf={align.Confidence:F2})",
                            ordered[i].LayerId));
                        updated.Add(ordered[i]);
                    }
                }
                comp = comp with { Layers = updated };
            }
        }

        if (cli.Batch)
        {
            string ext = fmt == "webp" ? "webp" : "png";
            string tpl = string.IsNullOrWhiteSpace(cli.Template) ? $"{{name}}_{{index:D4}}.{ext}" : cli.Template!;
            var plan = BatchSpriteExporter.BuildPlan(comp, tpl, ctx.Limits,
                inferGroups: isMetadataSource || comp.VariantAxes is { Count: > 0 }, filter: variantFilter);
            if (plan.TotalCombinations == 0)
            {
                return output.Error(DiagnosticMessage.Error(
                    DiagnosticCode.InvalidProject,
                    "Batch compose produced no combinations to export (check groups and --filter)."));
            }
            if (plan.ExceedsLimit || plan.CollisionPaths.Count > 0)
            {
                return output.Error(DiagnosticMessage.Error(
                    plan.ExceedsLimit ? DiagnosticCode.ResourceLimitExceeded : DiagnosticCode.CollisionDetected,
                    plan.ExceedsLimit
                        ? $"Batch combination count ({plan.TotalCombinations}) exceeds limit ({ctx.Limits.MaxBatchCombinations})."
                        : $"Batch output collisions detected: {string.Join(", ", plan.CollisionPaths)}"));
            }

            var protectedPaths = CollectProtectedInputPaths();
            foreach (var item in plan.Items)
            {
                ctx.CancellationToken.ThrowIfCancellationRequested();
                var destination = extractionService.ValidateDestinationPath(cli.Output!, item.RelativeOutputPath);
                if (!destination.IsSuccess)
                    return output.Error(destination.Error!);
                string destinationFull = Path.GetFullPath(destination.Value);
                if (protectedPaths.Contains(destinationFull))
                {
                    return output.Error(DiagnosticMessage.Error(
                        DiagnosticCode.CollisionDetected,
                        $"Batch output path must not overwrite an input or layer file: {destinationFull}",
                        item.RelativeOutputPath));
                }
            }

            var batchResult = await BatchSpriteExporter.ExecuteAsync(
                comp, plan, cli.Output!, ResolveLayer, compositor, extractionService, renderOpts,
                webp: fmt == "webp", context: ctx, overwrite: cli.Overwrite);
            if (batchResult.Cancelled) throw new OperationCanceledException(ctx.CancellationToken);

            if (cli.Json)
            {
                output.WriteJson(batchResult, batchResult.Failed == 0 ? null :
                    batchResult.Diagnostics.FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error) ??
                    DiagnosticMessage.Error(DiagnosticCode.IoError, "Batch export failed."), batchResult.Diagnostics);
            }
            else
            {
                Console.WriteLine($"Batch exported {batchResult.Succeeded}/{plan.TotalCombinations} ({batchResult.Failed} failed) -> {cli.Output}");
                foreach (var d in batchResult.Diagnostics) Console.WriteLine($"[{d.Severity}/{d.Code}] {d.Message}");
            }
            return batchResult.Failed == 0 ? 0 : 1;
        }

        string outFull = Path.GetFullPath(cli.Output!);
        string outDir = Path.GetDirectoryName(outFull) ?? Directory.GetCurrentDirectory();
        var protectedInputPaths = CollectProtectedInputPaths();
        if (File.Exists(inputPath) && SameFullPath(inputPath, outFull))
        {
            return output.Error(DiagnosticMessage.Error(
                DiagnosticCode.CollisionDetected,
                $"Output path must not overwrite the input file: {outFull}",
                outFull));
        }
        if (protectedInputPaths.Contains(outFull))
        {
            return output.Error(DiagnosticMessage.Error(
                DiagnosticCode.CollisionDetected,
                $"Output path must not overwrite an input layer file: {outFull}",
                outFull));
        }
        if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);

        if (fmt == "psd")
        {
            var psdComp = cli.VisibleOnly
                ? comp with { Layers = comp.Layers.Where(l => l.Visible).ToArray() }
                : comp;
            if (psdComp.Layers.Count == 0)
                return output.Error(DiagnosticMessage.Error(DiagnosticCode.InvalidProject, "No visible layers remain for PSD export."));

            var mergedRes = await compositor.RenderAsync(psdComp, ResolveLayer, new SpriteRenderOptions(TrimTransparent: false), ctx.CancellationToken);
            if (!mergedRes.IsSuccess)
            {
                return output.Error(mergedRes.Error!);
            }

            using var merged = mergedRes.Value;
            var resolved = new List<(SpriteLayerDefinition Layer, DecodedImage Image)>();
            try
            {
                foreach (var layer in psdComp.Layers)
                {
                    var r = await ResolveLayer(layer, ctx.CancellationToken);
                    if (!r.IsSuccess)
                    {
                        return output.Error(r.Error!);
                    }
                    resolved.Add((layer, r.Value));
                }

                var psdRes = PsdWriter.WritePsd(psdComp, resolved, merged, usePackBitsRle: cli.Rle);
                if (!psdRes.IsSuccess)
                {
                    return output.Error(psdRes.Error!);
                }

                var psdWrite = await extractionService.WriteBytesAtomicAsync(
                    outDir, Path.GetFileName(outFull), psdRes.Value, ctx, overwrite: cli.Overwrite);
                if (!psdWrite.IsSuccess)
                {
                    return output.Error(psdWrite.Error!);
                }
                if (cli.Json)
                    output.WriteJson(new { ok = true, output = outFull, format = "psd", layers = resolved.Count, bytes = psdRes.Value.Length });
                else
                    Console.WriteLine($"Composed PSD ({resolved.Count} layers, {psdRes.Value.Length} bytes, rle={cli.Rle}) -> {outFull}");
                return 0;
            }
            finally
            {
                foreach (var (_, img) in resolved) img.Dispose();
            }
        }

        var renderRes = await compositor.RenderAsync(comp, ResolveLayer, renderOpts, ctx.CancellationToken);
        if (!renderRes.IsSuccess)
        {
            return output.Error(renderRes.Error!);
        }

        using var rendered = renderRes.Value;
        var encoded = fmt == "webp" ? compositor.EncodeWebP(rendered) : compositor.EncodePng(rendered);
        if (!encoded.IsSuccess)
        {
            return output.Error(encoded.Error!);
        }

        var imageWrite = await extractionService.WriteBytesAtomicAsync(
            outDir, Path.GetFileName(outFull), encoded.Value, ctx, overwrite: cli.Overwrite);
        if (!imageWrite.IsSuccess)
        {
            return output.Error(imageWrite.Error!);
        }
        if (cli.Json)
        {
            output.WriteJson(new { ok = true, output = outFull, width = rendered.Width, height = rendered.Height, format = fmt });
        }
        else
        {
            Console.WriteLine($"Composed {rendered.Width}x{rendered.Height} -> {outFull}");
        }
        return 0;
    }
    finally
    {
        manifestSession?.Clear();
    }
}

static async Task<int> RunRuntimeKeyAsync(
    CliArgs cli,
    IRuntimeKeyExtractor extractor,
    ISchemeCatalog catalog,
    OperationContext ctx,
    CliOutput output)
{
    if (cli.Positionals.Count < 1)
    {
        return output.Usage("Usage: galforge runtime-key <game-folder> --exe <path> --format <formatId> --key-name <keyName> [--archive <path>] [--delay 8] [--mode auto|proxy|memory|inject|offline] [--save] [--show-secret] [--json]");
    }
    if (string.IsNullOrWhiteSpace(cli.Format) || string.IsNullOrWhiteSpace(cli.KeyName))
    {
        return output.Usage("runtime-key requires --format <formatId> and --key-name <keyName>.");
    }
    if (string.IsNullOrWhiteSpace(cli.Exe))
    {
        string message = "runtime-key requires --exe <path> so GalForge never launches an unintended program.";
        string? suggestion = GameExecutableLocator.TryFindPrimaryExecutable(cli.Positionals[0]);
        if (!string.IsNullOrWhiteSpace(suggestion))
        {
            message += $"{Environment.NewLine}Detected candidate (not launched): {suggestion}. Pass it explicitly with --exe <path>.";
        }
        return output.Usage(message);
    }

    string gameFolder = Path.GetFullPath(cli.Positionals[0]);
    if (!Directory.Exists(gameFolder) && !File.Exists(gameFolder))
    {
        return output.Error(DiagnosticMessage.Error(DiagnosticCode.IoError, $"Game path not found: {gameFolder}"));
    }

    string executable = Path.GetFullPath(cli.Exe);
    if (!File.Exists(executable))
    {
        return output.Error(DiagnosticMessage.Error(DiagnosticCode.IoError, $"Game executable not found: {executable}"));
    }

    RuntimeKeyExtractionMode extractionMode;
    switch ((cli.RuntimeMode ?? "auto").Trim().ToLowerInvariant())
    {
        case "auto":
            extractionMode = RuntimeKeyExtractionMode.Auto;
            break;
        case "memory":
        case "scan":
            extractionMode = RuntimeKeyExtractionMode.MemoryScan;
            break;
        case "inject":
        case "dll":
            extractionMode = RuntimeKeyExtractionMode.DllInjection;
            break;
        case "proxy":
        case "proxy-dll":
            extractionMode = RuntimeKeyExtractionMode.ProxyDll;
            break;
        case "offline":
        case "static":
            extractionMode = RuntimeKeyExtractionMode.Offline;
            break;
        default:
            return output.Usage($"Unknown --mode value '{cli.RuntimeMode}'. Use auto, proxy, memory, inject, or offline.");
    }

    string? probeDll = null;
    if (!string.IsNullOrWhiteSpace(cli.ProbeDll))
    {
        probeDll = Path.GetFullPath(cli.ProbeDll);
        if (!File.Exists(probeDll))
        {
            return output.Error(DiagnosticMessage.Error(DiagnosticCode.IoError, $"Probe DLL not found: {probeDll}"));
        }
    }

    var request = new RuntimeKeyExtractionRequest(
        gameFolder,
        executable,
        string.IsNullOrWhiteSpace(cli.Archive) ? null : Path.GetFullPath(cli.Archive),
        cli.Format,
        cli.KeyName,
        string.IsNullOrWhiteSpace(cli.Family) ? cli.Format : cli.Family,
        FormatHint: null,
        Arguments: cli.Arguments,
        StartupDelayMilliseconds: Math.Clamp(cli.DelaySeconds, 0, 60) * 1000,
        MaxScanBytes: Math.Clamp(cli.MaxScanMb, 16, 4096) * 1024L * 1024L,
        Mode: extractionMode,
        ProbeDllPath: probeDll);

    var res = await extractor.ExtractAsync(request, ctx);
    ctx.CancellationToken.ThrowIfCancellationRequested();
    if (!res.IsSuccess)
    {
        return output.Error(res.Error!);
    }

    var report = res.Value;
    bool hasVerified = report.Candidates.Any(c => c.Verified);
    bool saved = false;
    string? savedLabel = null;
    string? saveSkippedReason = null;
    bool manualConflict = false;
    if (cli.Save)
    {
        var strong = report.Candidates.FirstOrDefault(c => c.IsStronglyVerified);
        if (strong is null)
        {
            saveSkippedReason =
                $"Not saved: no strongly verified candidate (confidence >= {RuntimeKeyCandidate.StrongVerificationThreshold:P0}).";
        }
        else
        {
            var saveRes = await RuntimeKeyPersistence.SaveAsync(
                catalog, request, strong, requireStrongVerification: true, cancellationToken: ctx.CancellationToken);
            if (saveRes.IsSuccess)
            {
                saved = true;
                savedLabel = saveRes.Value.Override.Label;
                manualConflict = saveRes.Value.HasManualConfigConflict;
            }
            else
            {
                saveSkippedReason = saveRes.Error!.Message;
            }
        }

        if (saveSkippedReason is not null && !cli.Json)
        {
            Console.Error.WriteLine(saveSkippedReason);
        }
    }

    bool ok = hasVerified && (!cli.Save || saved);
    if (cli.Json)
    {
        var data = RuntimeKeyCliOutput.CreateResult(
            report, cli.ShowSecret, ok, saved, savedLabel, saveSkippedReason, manualConflict);
        output.WriteJson(data, ok ? null : DiagnosticMessage.Error(
            hasVerified ? DiagnosticCode.IoError : DiagnosticCode.VerificationRequired,
            saveSkippedReason ?? "No verified candidate found."), report.Diagnostics);
    }
    else
    {
        Console.WriteLine($"Process PID {report.ProcessId} ({(report.AttachedToExistingProcess ? "attached" : "launched")}), scanned {report.BytesScanned / (1024.0 * 1024.0):0.#} MiB.");
        foreach (string note in report.Diagnostics)
        {
            Console.WriteLine($"  · {note}");
        }
        if (report.Candidates.Count == 0)
        {
            Console.WriteLine("No candidate key passed validation.");
        }
        else
        {
            Console.WriteLine("Candidates:");
            foreach (var candidate in report.Candidates)
            {
                string display = cli.ShowSecret ? candidate.Value : RuntimeKeyCliOutput.MaskSecret(candidate.Value);
                string badge = candidate.IsStronglyVerified
                    ? "verified-strong"
                    : candidate.Verified ? "verified" : "unverified";
                Console.WriteLine($"  [{badge} {candidate.Confidence * 100:0}%] {display}  ({candidate.Source}) — {candidate.Evidence}");
            }
            if (!hasVerified) Console.WriteLine("Only unverified candidates were found; treat them with caution.");
        }
        if (saved) Console.WriteLine($"Saved to local schemes.user.json: {savedLabel}");
        if (manualConflict) Console.WriteLine("Note: an existing manual configuration takes priority over the auto-saved key.");
    }

    if (hasVerified) return cli.Save && !saved ? 1 : 0;
    return report.Candidates.Count > 0 ? 3 : 1;
}

static async Task<Result> CollectNodesAsync(
    IVirtualFileSystem vfs,
    VfsNodeId parentId,
    int archiveDepth,
    OperationContext ctx,
    List<VfsNode> target,
    string? skipDirectory = null)
{
    if (parentId == vfs.Root.Id && vfs.Root.Kind == VfsNodeKind.File)
    {
        ctx.CancellationToken.ThrowIfCancellationRequested();
        target.Add(vfs.Root);
        return Result.Ok();
    }
    var children = await vfs.ListChildrenAsync(parentId, ctx);
    if (!children.IsSuccess) return Result.Fail(children.Error!);

    foreach (var child in children.Value)
    {
        ctx.CancellationToken.ThrowIfCancellationRequested();
        if (child.Kind == VfsNodeKind.Directory && skipDirectory != null &&
            child.DisplayPath.Equals(skipDirectory, SafePathValidator.PathIdentity.Comparison))
            continue;
        target.Add(child);
        if (child.Kind == VfsNodeKind.Directory)
        {
            // Host directories are traversed fully (reparse points already skipped by VFS).
            var sub = await CollectNodesAsync(vfs, child.Id, archiveDepth, ctx, target, skipDirectory);
            if (!sub.IsSuccess)
            {
                ctx.Diagnostics.Report(sub.Error!);
            }
        }
        else if (child.Kind == VfsNodeKind.Archive && !child.IsCompanionGroup)
        {
            if (archiveDepth >= ctx.Limits.MaxNestingDepth)
            {
                ctx.Diagnostics.Report(DiagnosticMessage.Error(
                    DiagnosticCode.ResourceLimitExceeded,
                    $"Stopped descending nested archive beyond depth {ctx.Limits.MaxNestingDepth}: {child.DisplayPath}",
                    child.DisplayPath));
                continue;
            }

            var sub = await CollectNodesAsync(vfs, child.Id, archiveDepth + 1, ctx, target);
            if (!sub.IsSuccess)
            {
                ctx.Diagnostics.Report(sub.Error!);
            }
        }
    }

    return Result.Ok();
}

static async Task<int> RunRenderAnimAsync(
    CliArgs cli,
    FormatRegistry registry,
    ISpriteCompositor compositor,
    IExtractionService extractionService,
    OperationContext ctx,
    CliOutput output)
{
    if (cli.Positionals.Count < 1 || string.IsNullOrWhiteSpace(cli.Output))
    {
        return output.Usage("Usage: galforge render-anim <model-file> -o <out.png|out-dir> [--anim <name>] [--skin <name>] [--time <sec>] [--frames <n>] [--fps <n>] [--width <px>] [--height <px>] [--overwrite] [--json]");
    }

    if (cli.Frames > 1 && cli.Output.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
    {
        return output.Usage("Argument error: --frames > 1 requires an output directory, not a .png file path.");
    }

    string modelPath = Path.GetFullPath(cli.Positionals[0]);
    if (!File.Exists(modelPath))
    {
        return output.Error(DiagnosticMessage.Error(DiagnosticCode.IoError, $"Model file not found: {modelPath}", modelPath));
    }

    string fileName = Path.GetFileName(modelPath);
    string? parentDir = Path.GetDirectoryName(modelPath);
    using var source = new GalForge.Infrastructure.IO.FileBinarySource(modelPath);
    var animMatch = registry.MatchAnimation(fileName, source, ctx.Limits);
    if (animMatch is null)
    {
        return output.Error(DiagnosticMessage.Error(DiagnosticCode.UnsupportedFormat, $"Not a recognized Live2D (.moc3/.model3.json) or Spine (.skel/.json) animation file: {fileName}", modelPath));
    }

    var companionCtx = parentDir is not null
        ? ctx.WithCompanionResolver(new GalForge.Infrastructure.Vfs.HostCompanionResolver(parentDir))
        : ctx;

    var opened = await animMatch.Value.Provider.OpenAnimationAsync(fileName, source, companionCtx);
    if (!opened.IsSuccess)
    {
        return output.Error(opened.Error!);
    }

    using var session = opened.Value;
    string? clipName = cli.Anim ?? (session.Animations.Count > 0 ? session.Animations[0].Name : null);
    if (cli.Anim is not null && !session.Animations.Any(a => string.Equals(a.Name, cli.Anim, StringComparison.OrdinalIgnoreCase)))
    {
        string avail = string.Join(", ", session.Animations.Select(a => a.Name));
        return output.Usage($"Argument error: Unknown animation '{cli.Anim}'. Available: {avail}");
    }

    string? skinName = cli.Skin ?? (session.SkinsOrExpressions.Count > 0 ? session.SkinsOrExpressions[0] : null);
    if (cli.Skin is not null && !session.SkinsOrExpressions.Any(s => string.Equals(s, cli.Skin, StringComparison.OrdinalIgnoreCase)))
    {
        string avail = string.Join(", ", session.SkinsOrExpressions);
        return output.Usage($"Argument error: Unknown skin/expression '{cli.Skin}'. Available: {avail}");
    }

    var writtenFiles = new List<string>();

    if (cli.Frames == 1 && cli.Output.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
    {
        string outFull = Path.GetFullPath(cli.Output);
        if (!cli.Overwrite && File.Exists(outFull))
        {
            return output.Error(DiagnosticMessage.Error(DiagnosticCode.CollisionDetected, $"Output file already exists (pass --overwrite to replace): {outFull}", outFull));
        }
        var frameRes = session.RenderFrame(clipName, skinName, cli.TimeSeconds, cli.RenderWidth, cli.RenderHeight, ctx.CancellationToken);
        if (!frameRes.IsSuccess)
        {
            return output.Error(frameRes.Error!);
        }
        using var img = frameRes.Value;
        var png = compositor.EncodePng(img);
        if (!png.IsSuccess)
        {
            return output.Error(png.Error!);
        }
        string outDir = Path.GetDirectoryName(outFull) ?? Directory.GetCurrentDirectory();
        Directory.CreateDirectory(outDir);
        var wr = await extractionService.WriteBytesAtomicAsync(outDir, Path.GetFileName(outFull), png.Value, ctx, overwrite: cli.Overwrite);
        if (!wr.IsSuccess)
        {
            return output.Error(wr.Error!);
        }
        writtenFiles.Add(outFull);
    }
    else
    {
        string outDir = Path.GetFullPath(cli.Output);
        if (!cli.Overwrite)
        {
            for (int i = 0; i < cli.Frames; i++)
            {
                string existing = Path.Combine(outDir, $"frame_{i:D4}.png");
                if (File.Exists(existing))
                {
                    return output.Error(DiagnosticMessage.Error(DiagnosticCode.CollisionDetected, $"Output frame already exists (pass --overwrite to replace): {existing}", existing));
                }
            }
        }
        Directory.CreateDirectory(outDir);
        float dt = 1f / cli.Fps;
        for (int i = 0; i < cli.Frames; i++)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            float t = cli.TimeSeconds + i * dt;
            var frameRes = session.RenderFrame(clipName, skinName, t, cli.RenderWidth, cli.RenderHeight, ctx.CancellationToken);
            if (!frameRes.IsSuccess)
            {
                return output.Error(frameRes.Error!);
            }
            using var img = frameRes.Value;
            var png = compositor.EncodePng(img);
            if (!png.IsSuccess)
            {
                return output.Error(png.Error!);
            }
            string name = $"frame_{i:D4}.png";
            var wr = await extractionService.WriteBytesAtomicAsync(outDir, name, png.Value, ctx, overwrite: cli.Overwrite);
            if (!wr.IsSuccess)
            {
                return output.Error(wr.Error!);
            }
            writtenFiles.Add(Path.Combine(outDir, name));
        }
    }

    if (cli.Json)
    {
        output.WriteJson(new
        {
            ok = true,
            engineFamily = session.EngineFamily,
            formatId = session.FormatId,
            animation = clipName,
            skin = skinName,
            frames = writtenFiles.Count,
            outputs = writtenFiles,
            availableAnimations = session.Animations,
            availableSkins = session.SkinsOrExpressions,
            metadata = session.Metadata
        });
    }
    else
    {
        Console.WriteLine($"Rendered {writtenFiles.Count} {session.EngineFamily} animation frame(s) ({clipName ?? "setup"}): {string.Join(", ", writtenFiles.Take(5))}");
    }
    return 0;
}

static void PrintHelp()
{
    Console.WriteLine("""
        GalForge CLI — Universal Galgame Resource Unpacker & Sprite Compositor

        Commands:
          schemes                                           List built-in engine format schemes
          schemes --list-packs [--json]                     List installed community scheme packs
          schemes --import-pack <file> [--overwrite] [--json]
                                                            Import a declarative community scheme pack
          schemes --remove-pack <packId> [--json]           Remove an installed community scheme pack
          detect <path> [--json]                            Inspect a game folder or archive
          list <path> [--json] [--key k=v]                  List files/entries via VFS
          extract <path> --output <dir> [options]           Extract files safely
          pack --list-formats [--json]                      List writable archive formats
          pack <input-dir> --output <archive-path> [options]
                                                            Pack a directory into an archive
          convert-image --list-formats [--json]             List writable proprietary image formats
          convert-image <input> --output <out> [options]    Convert image(s) to a proprietary engine format
          encode-script --list-formats [--json]             List writable script encoders
          encode-script <input> <output> --format <id> [options]
                                                            Write translated script text back to engine script format
          runtime-key <game-folder> --exe <path> --format <id> --key-name <name>
                                                            Launch/attach, instrument archive reads, and scan memory for keys
          compose <project.json|metadata|folder|archive> --output <out>  Render PNG/WebP/PSD or batch variants

        Options:
          --json                 Emit machine-readable JSON output (runtime-key omits raw values by default)
          --json-v2              Emit a versioned envelope with data, error and diagnostics
          --output, -o           Output file or directory
          --key, -k k=v          Repeatable key material (or engineId:keyName=value)
          --decode-images        Auto-decode supported images to PNG during extract
          --decode-scripts       Decode BGI/Ethornell DSC scripts and script tables to readable TXT
          --flat                 Do not preserve archive subdirectories
          --overwrite            Allow pack, convert-image, extract, compose or render-anim to replace existing output files (input and layer source files are never overwritten)
          --format, -f <id>      Archive format for pack or image format for convert-image (inferred from extension when unique)
          --compress | --no-compress
                                 Enable (default) or disable compression for pack / convert-image
          --variant <name>       Format variant (pack: PFS v8/v6, BGI v1/arc20, Escu:de v2/v1, Majiro v2/v3/v1, YPF v500/v290, GAMEDAT pac2/pack, Siglus pck/ovk; convert-image: tlg5/tlg0, std/png, cbg1/raw/raw-delta, type0/type2)
          --scheme-dir <dir>     Game folder name source for matching saved key schemes during pack
          --multi-frame          Merge all images in input directory into one multi-frame output for convert-image
          --offset-x <n>         Override sprite X offset for convert-image
          --offset-y <n>         Override sprite Y offset for convert-image
          --canvas-width <n>     Override canvas width for convert-image
          --canvas-height <n>    Override canvas height for convert-image
          --format, -f png|webp|psd  Output format for compose
          --trim                 Trim transparent margins on compose
          --trim-padding <n>     Padding pixels preserved when --trim is enabled (0..256)
          --max-width <n>        Maximum output width in pixels for compose (16..16384)
          --max-height <n>       Maximum output height in pixels for compose (16..16384)
          --visible-only         Export only visible layers for compose --format psd
          --rle                  Use PackBits RLE compression for PSD output
          --batch                Export all mutually-exclusive combinations
          --batch-all            Batch-compose all sprite metadata files in a directory or archive
          --filter <axis=v1,v2>  Repeatable variant subset filter for compose --batch / --batch-all
          --template <pattern>   Filename template for --batch (default: {name}_{index:D4}.png)
          --auto-align           Auto-align unambiguous overlay layers against layer 0
          --exe <path>           Game executable for runtime-key (required; never auto-launched)
          --args <command-line>  Arguments passed to the launched executable (e.g. a launcher target)
          --archive <path>       Protected archive used to validate runtime-key candidates
          --key-name <name>      Key parameter name for runtime-key (e.g. siglus_key / v_code2)
          --family <name>        Engine family label for runtime-key
          --delay <seconds>      Seconds to wait after launching the game (default 8)
          --max-scan-mb <n>      Read-only memory scan budget in MiB (default 512)
          --mode <auto|proxy|memory|inject|offline>
                         auto prefers a launch-time proxy DLL, then runtime injection;
                         proxy requires launch-time loading; memory disables instrumentation;
                         offline performs static analysis only and never launches the game
          --probe-dll <path>     Load a user-supplied probe DLL instead of the built-in probe
          --save                 Save a strongly verified runtime-key candidate to schemes.user.json
          --show-secret          Show candidate values in runtime-key output (including JSON)

        render-anim command:
          galforge render-anim <model-file> -o <out.png|out-dir> [--anim <name>] [--skin <name>] [--time <sec>] [--frames <n>] [--fps <n>] [--width <px>] [--height <px>] [--json]

        runtime-key exit codes:
          0  verified candidate found (and saved if --save was requested)
          1  no candidate found, or the requested save failed
          2  usage or argument error
          3  only unverified candidates found (not saved)
        """);
}

internal sealed class CliOutput(string command, CliArgs args)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public bool Json => args.Json;
    public bool JsonV2 => args.JsonV2;
    public ListDiagnosticSink Diagnostics { get; } = new();

    public void WriteJson<T>(T data, object? error = null, object? diagnostics = null)
    {
        if (!JsonV2)
        {
            Console.WriteLine(JsonSerializer.Serialize(data, Options));
            return;
        }

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            ok = error is null,
            command,
            data,
            error,
            diagnostics = diagnostics ?? Diagnostics.Snapshot()
        }, Options));
    }

    public int Usage(string message)
    {
        if (Json) return Error(DiagnosticMessage.Error(DiagnosticCode.MalformedData, message), 2);
        Console.Error.WriteLine(message);
        return 2;
    }

    public int Error(DiagnosticMessage error, int exitCode = 1)
    {
        if (JsonV2) WriteJson<object?>(null, error);
        else if (Json) WriteJson(new { ok = false, error });
        else Console.Error.WriteLine($"[{error.Code}] {error.Message}");
        return error.Code == DiagnosticCode.Cancelled ? 130 : exitCode;
    }

    public int ExceptionError(Exception exception)
    {
        if (JsonV2)
        {
            var code = exception is JsonException or InvalidDataException ? DiagnosticCode.MalformedData : DiagnosticCode.IoError;
            return Error(DiagnosticMessage.Error(code, exception.Message));
        }
        if (Json) WriteJson(new { ok = false, error = exception.Message });
        else Console.Error.WriteLine($"Error: {exception.Message}");
        return 1;
    }
}

internal sealed class CliArgs
{
    public List<string> Positionals { get; } = [];
    public List<string> Errors { get; } = [];
    public Dictionary<string, string> Keys { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string? Output { get; private set; }
    public string? Format { get; private set; }
    public string? Template { get; private set; }
    public string? Exe { get; private set; }
    public string? Archive { get; private set; }
    public string? Family { get; private set; }
    public string? KeyName { get; private set; }
    public string? RuntimeMode { get; private set; } = "auto";
    public string? Arguments { get; private set; }
    public string? ProbeDll { get; private set; }
    public string? Anim { get; private set; }
    public string? Skin { get; private set; }
    public float TimeSeconds { get; private set; }
    public int Frames { get; private set; } = 1;
    public float Fps { get; private set; } = 30f;
    public int RenderWidth { get; private set; }
    public int RenderHeight { get; private set; }
    public int DelaySeconds { get; private set; } = 8;
    public int MaxScanMb { get; private set; } = 512;
    public bool Json { get; private set; }
    public bool JsonV2 { get; private set; }
    public bool DecodeImages { get; private set; }
    public bool DecodeScripts { get; private set; }
    public bool Flat { get; private set; }
    public bool Trim { get; private set; }
    public int TrimPadding { get; private set; }
    public int? MaxWidth { get; private set; }
    public int? MaxHeight { get; private set; }
    public bool VisibleOnly { get; private set; }
    public bool Rle { get; private set; }
    public bool Batch { get; private set; }
    public bool BatchAll { get; private set; }
    public Dictionary<string, HashSet<string>> VariantFilters { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool AutoAlign { get; private set; }
    public bool Save { get; private set; }
    public bool ShowSecret { get; private set; }
    public bool Overwrite { get; private set; }
    public bool ListFormats { get; private set; }
    public bool MultiFrame { get; private set; }
    public bool? Compress { get; private set; }
    public string? Variant { get; private set; }
    public string? SchemeDir { get; private set; }
    public int? OffsetX { get; private set; }
    public int? OffsetY { get; private set; }
    public int? CanvasWidth { get; private set; }
    public int? CanvasHeight { get; private set; }

    public static CliArgs Parse(string[] args, bool outputOnly = false)
    {
        var r = new CliArgs
        {
            Json = args.Contains("--json") || args.Contains("--json-v2"),
            JsonV2 = args.Contains("--json-v2")
        };
        if (outputOnly) return r;

        bool TryTakeValue(string option, ref int index, out string value)
        {
            if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
            {
                r.Errors.Add($"{option} requires a value.");
                value = string.Empty;
                return false;
            }
            value = args[++index];
            return true;
        }

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            switch (a)
            {
                case "--json" or "--json-v2": break;
                case "--list-formats": r.ListFormats = true; break;
                case "--multi-frame": r.MultiFrame = true; break;
                case "--compress" or "--no-compress":
                    bool compress = a == "--compress";
                    if (r.Compress.HasValue && r.Compress != compress)
                        r.Errors.Add("--compress and --no-compress cannot be combined.");
                    r.Compress = compress;
                    break;
                case "--variant":
                    if (TryTakeValue(a, ref i, out string variant)) r.Variant = variant;
                    break;
                case "--scheme-dir":
                    if (TryTakeValue(a, ref i, out string schemeDir)) r.SchemeDir = schemeDir;
                    break;
                case "--offset-x":
                    if (TryTakeValue(a, ref i, out string oxRaw))
                    {
                        if (int.TryParse(oxRaw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int ox)) r.OffsetX = ox;
                        else r.Errors.Add($"{a} requires an integer, got '{oxRaw}'.");
                    }
                    break;
                case "--offset-y":
                    if (TryTakeValue(a, ref i, out string oyRaw))
                    {
                        if (int.TryParse(oyRaw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int oy)) r.OffsetY = oy;
                        else r.Errors.Add($"{a} requires an integer, got '{oyRaw}'.");
                    }
                    break;
                case "--canvas-width":
                    if (TryTakeValue(a, ref i, out string cwRaw))
                    {
                        if (int.TryParse(cwRaw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int cw) && cw > 0) r.CanvasWidth = cw;
                        else r.Errors.Add($"{a} requires a positive integer, got '{cwRaw}'.");
                    }
                    break;
                case "--canvas-height":
                    if (TryTakeValue(a, ref i, out string chRaw))
                    {
                        if (int.TryParse(chRaw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int ch) && ch > 0) r.CanvasHeight = ch;
                        else r.Errors.Add($"{a} requires a positive integer, got '{chRaw}'.");
                    }
                    break;
                case "--decode-images": r.DecodeImages = true; break;
                case "--decode-scripts": r.DecodeScripts = true; break;
                case "--flat": r.Flat = true; break;
                case "--trim": r.Trim = true; break;
                case "--trim-padding":
                    if (TryTakeValue(a, ref i, out string tpRaw))
                    {
                        if (int.TryParse(tpRaw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int tp) && tp is >= 0 and <= 256) r.TrimPadding = tp;
                        else r.Errors.Add($"{a} requires an integer in 0..256, got '{tpRaw}'.");
                    }
                    break;
                case "--max-width":
                    if (TryTakeValue(a, ref i, out string mwRaw))
                    {
                        if (int.TryParse(mwRaw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int mw) && mw is >= 16 and <= 16384) r.MaxWidth = mw;
                        else r.Errors.Add($"{a} requires an integer in 16..16384, got '{mwRaw}'.");
                    }
                    break;
                case "--max-height":
                    if (TryTakeValue(a, ref i, out string mhRaw))
                    {
                        if (int.TryParse(mhRaw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int mh) && mh is >= 16 and <= 16384) r.MaxHeight = mh;
                        else r.Errors.Add($"{a} requires an integer in 16..16384, got '{mhRaw}'.");
                    }
                    break;
                case "--visible-only": r.VisibleOnly = true; break;
                case "--rle": r.Rle = true; break;
                case "--batch": r.Batch = true; break;
                case "--batch-all": r.BatchAll = true; break;
                case "--filter":
                {
                    if (!TryTakeValue(a, ref i, out string spec)) break;
                    int eq = spec.IndexOf('=');
                    if (eq <= 0) { r.Errors.Add($"{a} requires axis=val1,val2, got '{spec}'."); break; }
                    string axis = spec[..eq].Trim();
                    string rawValues = spec[(eq + 1)..];
                    if (!r.VariantFilters.TryGetValue(axis, out var set))
                        r.VariantFilters[axis] = set = new HashSet<string>(StringComparer.Ordinal);
                    if (rawValues.Length > 0)
                        foreach (string part in rawValues.Split(',')) set.Add(part);
                    break;
                }
                case "--auto-align": r.AutoAlign = true; break;
                case "--save": r.Save = true; break;
                case "--show-secret": r.ShowSecret = true; break;
                case "--output" or "-o":
                    if (TryTakeValue(a, ref i, out string output)) r.Output = output;
                    break;
                case "--format" or "-f":
                    if (TryTakeValue(a, ref i, out string format)) r.Format = format;
                    break;
                case "--template":
                    if (TryTakeValue(a, ref i, out string template)) r.Template = template;
                    break;
                case "--exe":
                    if (TryTakeValue(a, ref i, out string exe)) r.Exe = exe;
                    break;
                case "--archive":
                    if (TryTakeValue(a, ref i, out string archive)) r.Archive = archive;
                    break;
                case "--family":
                    if (TryTakeValue(a, ref i, out string family)) r.Family = family;
                    break;
                case "--key-name":
                    if (TryTakeValue(a, ref i, out string keyName)) r.KeyName = keyName;
                    break;
                case "--mode":
                    if (TryTakeValue(a, ref i, out string runtimeMode)) r.RuntimeMode = runtimeMode;
                    break;
                case "--args":
                    if (TryTakeValue(a, ref i, out string gameArguments)) r.Arguments = gameArguments;
                    break;
                case "--probe-dll":
                    if (TryTakeValue(a, ref i, out string probeDll)) r.ProbeDll = probeDll;
                    break;
                case "--anim":
                    if (TryTakeValue(a, ref i, out string animName)) r.Anim = animName;
                    break;
                case "--skin":
                    if (TryTakeValue(a, ref i, out string skinName)) r.Skin = skinName;
                    break;
                case "--time":
                    if (TryTakeValue(a, ref i, out string timeRaw))
                    {
                        if (float.TryParse(timeRaw, System.Globalization.CultureInfo.InvariantCulture, out float ts) && float.IsFinite(ts) && ts >= 0f) r.TimeSeconds = ts;
                        else r.Errors.Add($"{a} requires a finite non-negative number, got '{timeRaw}'.");
                    }
                    break;
                case "--frames":
                    if (TryTakeValue(a, ref i, out string framesRaw))
                    {
                        if (int.TryParse(framesRaw, out int fr) && fr is >= 1 and <= 600) r.Frames = fr;
                        else r.Errors.Add($"{a} requires an integer in 1..600, got '{framesRaw}'.");
                    }
                    break;
                case "--fps":
                    if (TryTakeValue(a, ref i, out string fpsRaw))
                    {
                        if (float.TryParse(fpsRaw, System.Globalization.CultureInfo.InvariantCulture, out float fps) && float.IsFinite(fps) && fps is > 0f and <= 240f) r.Fps = fps;
                        else r.Errors.Add($"{a} requires a finite number in (0, 240], got '{fpsRaw}'.");
                    }
                    break;
                case "--width":
                    if (TryTakeValue(a, ref i, out string wRaw))
                    {
                        if (int.TryParse(wRaw, out int w) && w is >= 16 and <= 4096) r.RenderWidth = w;
                        else r.Errors.Add($"{a} requires an integer in 16..4096, got '{wRaw}'.");
                    }
                    break;
                case "--height":
                    if (TryTakeValue(a, ref i, out string hRaw))
                    {
                        if (int.TryParse(hRaw, out int h) && h is >= 16 and <= 4096) r.RenderHeight = h;
                        else r.Errors.Add($"{a} requires an integer in 16..4096, got '{hRaw}'.");
                    }
                    break;
                case "--overwrite":
                    r.Overwrite = true;
                    break;
                case "--delay":
                    if (TryTakeValue(a, ref i, out string delayRaw))
                    {
                        if (int.TryParse(delayRaw, out int delay)) r.DelaySeconds = delay;
                        else r.Errors.Add($"{a} requires an integer, got '{delayRaw}'.");
                    }
                    break;
                case "--max-scan-mb":
                    if (TryTakeValue(a, ref i, out string scanRaw))
                    {
                        if (int.TryParse(scanRaw, out int scanMb)) r.MaxScanMb = scanMb;
                        else r.Errors.Add($"{a} requires an integer, got '{scanRaw}'.");
                    }
                    break;
                case "--key" or "-k":
                {
                    if (!TryTakeValue(a, ref i, out string kv)) break;
                    int eq = kv.IndexOf('=');
                    if (eq > 0) r.Keys[kv[..eq]] = kv[(eq + 1)..];
                    else r.Errors.Add($"{a} requires key=value, got '{kv}'.");
                    break;
                }
                default:
                    if (a.StartsWith('-') && a.Length > 1) r.Errors.Add($"Unknown option '{a}'.");
                    else r.Positionals.Add(a);
                    break;
            }
        }
        return r;
    }
}

internal static class RuntimeKeyCliOutput
{
    public static string MaskSecret(string value) => SecretMasking.Mask(value);

    public static object CreateResult(
        RuntimeKeyExtractionReport report,
        bool showSecret,
        bool ok,
        bool saved,
        string? savedLabel,
        string? saveSkippedReason,
        bool manualConfigConflict)
    {
        var candidates = report.Candidates.Select(candidate => new RuntimeKeyCandidateJson(
            showSecret ? candidate.Value : null,
            MaskSecret(candidate.Value),
            candidate.Verified,
            candidate.IsStronglyVerified,
            candidate.Confidence,
            candidate.Source,
            candidate.Evidence,
            candidate.Occurrences)).ToArray();

        return new
        {
            ok,
            verified = report.Candidates.Any(candidate => candidate.Verified),
            saved,
            savedLabel,
            saveSkippedReason,
            manualConfigConflict,
            processId = report.ProcessId,
            attachedToExistingProcess = report.AttachedToExistingProcess,
            bytesScanned = report.BytesScanned,
            scanBudgetReached = report.ScanBudgetReached,
            strategy = report.Strategy,
            instrumentationEvents = report.InstrumentationEvents,
            candidates,
            diagnostics = report.Diagnostics
        };
    }
}

internal sealed record RuntimeKeyCandidateJson(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Value,
    string MaskedValue,
    bool Verified,
    bool StronglyVerified,
    double Confidence,
    string Source,
    string Evidence,
    int Occurrences);
