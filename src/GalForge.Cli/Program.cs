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

GalForgeServices.EnsureCodePagesRegistered();

var jsonOptions = new JsonSerializerOptions
{
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    WriteIndented = true,
    Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
};

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    PrintHelp();
    return 0;
}

string command = args[0].ToLowerInvariant();
if (command == "encode-script")
{
    string[] subArgs = args[1..];
    if (subArgs is ["-h" or "--help" or "help"])
    {
        EncodeScriptCommand.PrintHelp();
        return 0;
    }
    var encoders = new List<ITextEncoder>();
    ClassicScriptEncoderRegistration.Register(encoders.Add);
    return await EncodeScriptCommand.RunAsync(subArgs, new ScriptWritebackService(encoders));
}
if (command == "schemes" && SchemePackCommand.CanHandle(args))
{
    return SchemePackCommand.RunStandalone(args);
}

var parsed = CliArgs.Parse(args[1..]);
if (parsed.Errors.Count > 0)
{
    if (command is "pack" or "convert-image" && parsed.Json)
    {
        OutputError(DiagnosticMessage.Error(DiagnosticCode.MalformedData, string.Join(" ", parsed.Errors)), true, jsonOptions);
        return 2;
    }
    foreach (string error in parsed.Errors)
    {
        Console.Error.WriteLine($"Argument error: {error}");
    }
    Console.Error.WriteLine("Run 'galforge --help' for usage.");
    return 2;
}

using var sp = GalForgeServices.BuildServiceProvider();
var catalog = sp.GetRequiredService<ISchemeCatalog>();
await catalog.ReloadAsync();
var registry = sp.GetRequiredService<FormatRegistry>();
var detector = sp.GetRequiredService<EngineDetector>();
var extractor = sp.GetRequiredService<ExtractionOrchestrator>();
var extractionService = sp.GetRequiredService<IExtractionService>();
var compositor = sp.GetRequiredService<ISpriteCompositor>();
var runtimeKeyExtractor = sp.GetRequiredService<IRuntimeKeyExtractor>();

var extraKeys = new DictionaryKeyMaterialProvider();
foreach (var (k, v) in parsed.Keys)
{
    int colon = k.IndexOf(':');
    if (colon > 0) extraKeys.SetForEngine(k[..colon], k[(colon + 1)..], v);
    else extraKeys.Set(k, v);
}

var diagSink = new ListDiagnosticSink();
var ctx = new OperationContext
{
    Diagnostics = diagSink,
    Keys = catalog.BuildKeyProvider(parsed.Positionals.FirstOrDefault(), extraKeys)
};

try
{
    return command switch
    {
        "schemes" => RunSchemes(catalog, parsed.Json, jsonOptions),
        "detect" => await RunDetectAsync(parsed, detector, ctx, jsonOptions),
        "list" => await RunListAsync(parsed, registry, ctx, diagSink, jsonOptions),
        "extract" => await RunExtractAsync(parsed, registry, extractor, ctx, diagSink, jsonOptions),
        "pack" => await RunPackAsync(parsed, registry, sp.GetRequiredService<ArchiveRepackService>(), catalog, extraKeys, jsonOptions),
        "convert-image" => await RunConvertImageAsync(parsed, registry, sp.GetRequiredService<ImageConversionService>(), ctx, jsonOptions),
        "runtime-key" => await RunRuntimeKeyAsync(parsed, runtimeKeyExtractor, catalog, ctx, jsonOptions),
        "compose" => await RunComposeAsync(parsed, compositor, extractionService, ctx, diagSink, jsonOptions),
        "render-anim" => await RunRenderAnimAsync(parsed, registry, compositor, extractionService, ctx, jsonOptions),
        _ => UnknownCommand(command)
    };
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Operation cancelled.");
    return 130;
}
catch (Exception ex)
{
    if (parsed.Json)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { ok = false, error = ex.Message }, jsonOptions));
    }
    else
    {
        Console.Error.WriteLine($"Error: {ex.Message}");
    }
    return 1;
}

static int RunSchemes(ISchemeCatalog catalog, bool asJson, JsonSerializerOptions jsonOptions)
{
    if (asJson)
    {
        Console.WriteLine(JsonSerializer.Serialize(catalog.BuiltIn, jsonOptions));
        return 0;
    }

    Console.WriteLine($"GalForge Scheme Catalog v{catalog.BuiltIn.SchemaVersion} (updated {catalog.BuiltIn.UpdatedAt})");
    foreach (var s in catalog.BuiltIn.Schemes)
    {
        Console.WriteLine($"  [{s.DefaultStatus,-18}] {s.FormatId,-26} {s.DisplayName} ({string.Join(", ", s.Extensions)})");
    }
    return 0;
}

static async Task<int> RunDetectAsync(CliArgs cli, EngineDetector detector, OperationContext ctx, JsonSerializerOptions jsonOptions)
{
    if (cli.Positionals.Count < 1)
    {
        Console.Error.WriteLine("Usage: galforge detect <game-folder-or-archive> [--json]");
        return 2;
    }

    var res = await detector.InspectDirectoryAsync(cli.Positionals[0], ctx);
    if (!res.IsSuccess)
    {
        OutputError(res.Error!, cli.Json, jsonOptions);
        return 1;
    }

    if (cli.Json)
    {
        Console.WriteLine(JsonSerializer.Serialize(res.Value, jsonOptions));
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

static async Task<int> RunListAsync(CliArgs cli, FormatRegistry registry, OperationContext ctx, ListDiagnosticSink diagSink, JsonSerializerOptions jsonOptions)
{
    if (cli.Positionals.Count < 1)
    {
        Console.Error.WriteLine("Usage: galforge list <archive-or-folder> [--json] [--key k=v]");
        return 2;
    }

    var open = await VirtualFileSystem.OpenPathAsync(cli.Positionals[0], registry, ctx);
    if (!open.IsSuccess)
    {
        OutputError(open.Error!, cli.Json, jsonOptions);
        return 1;
    }

    await using var vfs = open.Value;
    var nodes = new List<VfsNode>();
    var res = await CollectNodesAsync(vfs, vfs.Root.Id, archiveDepth: 0, ctx, nodes);
    if (!res.IsSuccess)
    {
        OutputError(res.Error!, cli.Json, jsonOptions);
        return 1;
    }

    var errors = diagSink.Snapshot().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
    if (cli.Json)
    {
        Console.WriteLine(JsonSerializer.Serialize(errors.Length == 0 ? (object)nodes : new { ok = false, items = nodes, diagnostics = diagSink.Snapshot() }, jsonOptions));
        return errors.Length == 0 ? 0 : 1;
    }

    foreach (var n in nodes)
    {
        string sz = n.Size.HasValue ? $"{n.Size.Value,12}" : "           -";
        Console.WriteLine($"{sz}  {n.Kind,-12}  {n.DisplayPath}");
    }
    foreach (var d in diagSink.Snapshot()) Console.Error.WriteLine($"[{d.Severity}/{d.Code}] {d.Message}");
    return errors.Length == 0 ? 0 : 1;
}

static async Task<int> RunExtractAsync(
    CliArgs cli,
    FormatRegistry registry,
    ExtractionOrchestrator orchestrator,
    OperationContext ctx,
    ListDiagnosticSink diagSink,
    JsonSerializerOptions jsonOptions)
{
    if (cli.Positionals.Count < 1 || string.IsNullOrWhiteSpace(cli.Output))
    {
        Console.Error.WriteLine("Usage: galforge extract <archive-or-folder> --output <dir> [--decode-images] [--decode-scripts] [--flat] [--overwrite] [--key k=v] [--json]");
        return 2;
    }

    var open = await VirtualFileSystem.OpenPathAsync(cli.Positionals[0], registry, ctx);
    if (!open.IsSuccess)
    {
        OutputError(open.Error!, cli.Json, jsonOptions);
        return 1;
    }

    await using var vfs = open.Value;
    var nodes = new List<VfsNode>();
    string? skipDirectory = null;
    if (vfs.Root.Kind == VfsNodeKind.Directory)
    {
        string relative = Path.GetRelativePath(cli.Positionals[0], cli.Output).Replace(Path.DirectorySeparatorChar, '/');
        if (relative == ".")
        {
            OutputError(DiagnosticMessage.Error(DiagnosticCode.PathValidationFailed,
                "Choose an output directory different from the input directory."), cli.Json, jsonOptions);
            return 2;
        }
        // Re-running an export into a subfolder must not create out/out/... chains.
        if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith("../", StringComparison.Ordinal))
            skipDirectory = "/" + relative.TrimEnd('/');
    }
    var collected = await CollectNodesAsync(vfs, vfs.Root.Id, archiveDepth: 0, ctx, nodes, skipDirectory);
    if (!collected.IsSuccess)
    {
        OutputError(collected.Error!, cli.Json, jsonOptions);
        return 1;
    }

    var files = nodes.Where(n => n.Kind is VfsNodeKind.File or VfsNodeKind.ArchiveEntry || n.IsCompanionGroup).ToArray();
    var opts = new ExtractionOptions(
        DecodeImagesToPng: cli.DecodeImages,
        Overwrite: cli.Overwrite,
        PreserveDirectoryStructure: !cli.Flat,
        DecodeScriptsToText: cli.DecodeScripts || cli.DecodeImages);

    var summary = await orchestrator.ExtractNodesAsync(vfs, files, cli.Output!, opts, ctx);
    var traversalDiags = diagSink.Snapshot();
    var allDiags = traversalDiags.Concat(summary.Diagnostics).ToArray();
    int traversalFailures = traversalDiags.Count(d => d.Severity == DiagnosticSeverity.Error);
    int totalFailed = summary.Failed + traversalFailures;
    var combinedSummary = new ExtractionSummary(summary.Succeeded, totalFailed, allDiags);

    if (cli.Json)
    {
        Console.WriteLine(JsonSerializer.Serialize(combinedSummary, jsonOptions));
    }
    else
    {
        Console.WriteLine($"Extracted {combinedSummary.Succeeded} item(s), {combinedSummary.Failed} failed -> {cli.Output}");
        foreach (var d in combinedSummary.Diagnostics) Console.WriteLine($"[{d.Severity}/{d.Code}] {d.Message}");
    }

    return totalFailed == 0 ? 0 : 1;
}

static async Task<int> RunPackAsync(CliArgs cli, FormatRegistry registry, ArchiveRepackService service,
    ISchemeCatalog catalog, IKeyMaterialProvider extraKeys, JsonSerializerOptions jsonOptions)
{
    if (cli.ListFormats && cli.Positionals.Count == 0 && cli.Output is null)
    {
        if (cli.Json)
            Console.WriteLine(JsonSerializer.Serialize(registry.ArchiveWriters, jsonOptions));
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
        OutputError(DiagnosticMessage.Error(DiagnosticCode.MalformedData,
            "Usage: galforge pack --list-formats | galforge pack <input-dir> --output <archive-path> [--format <id>] [--variant <name>] [--key k=v] [--scheme-dir <dir>]"),
            cli.Json, jsonOptions);
        return 2;
    }

    using var cancellation = new CancellationTokenSource();
    void Cancel(object? sender, ConsoleCancelEventArgs e)
    {
        e.Cancel = true;
        cancellation.Cancel();
    }
    Console.CancelKeyPress += Cancel;
    try
    {
        var keys = catalog.BuildKeyProvider(cli.SchemeDir ?? cli.Positionals[0], extraKeys);
        var result = await service.RepackAsync(cli.Positionals[0], cli.Output, cli.Format,
            new ArchiveWriteOptions(cli.Compress ?? true, cli.Variant), cli.Overwrite,
            new OperationContext { CancellationToken = cancellation.Token, Keys = keys });
        if (!result.IsSuccess)
        {
            OutputError(result.Error!, cli.Json, jsonOptions);
            return 1;
        }
        var summary = result.Value;
        Console.WriteLine(cli.Json ? JsonSerializer.Serialize(summary, jsonOptions)
            : $"Packed {summary.EntryCount} files into {summary.OutputPath} ({summary.FormatId}, {summary.OutputBytes:N0} bytes).");
        return 0;
    }
    catch (OperationCanceledException)
    {
        OutputError(DiagnosticMessage.Error(DiagnosticCode.Cancelled, "Packing cancelled."), cli.Json, jsonOptions);
        return 130;
    }
    finally { Console.CancelKeyPress -= Cancel; }
}

static async Task<int> RunConvertImageAsync(
    CliArgs cli,
    FormatRegistry registry,
    ImageConversionService service,
    OperationContext baseContext,
    JsonSerializerOptions jsonOptions)
{
    if (cli.ListFormats && cli.Positionals.Count == 0 && cli.Output is null)
    {
        if (cli.Json)
        {
            Console.WriteLine(JsonSerializer.Serialize(registry.ImageEncoders, jsonOptions));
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
        OutputError(DiagnosticMessage.Error(DiagnosticCode.MalformedData,
            "Usage: galforge convert-image --list-formats | galforge convert-image <input-file|input-dir> --output <output-file|output-dir> [--format <id>] [--variant <name>] [--compress|--no-compress] [--multi-frame] [--offset-x <n>] [--offset-y <n>] [--canvas-width <n>] [--canvas-height <n>] [--overwrite] [--json]"),
            cli.Json, jsonOptions);
        return 2;
    }

    using var cancellation = new CancellationTokenSource();
    void Cancel(object? sender, ConsoleCancelEventArgs e)
    {
        e.Cancel = true;
        cancellation.Cancel();
    }
    Console.CancelKeyPress += Cancel;
    try
    {
        var options = new ImageEncodeOptions(
            Compress: cli.Compress ?? true,
            Variant: cli.Variant,
            OffsetX: cli.OffsetX,
            OffsetY: cli.OffsetY,
            CanvasWidth: cli.CanvasWidth,
            CanvasHeight: cli.CanvasHeight,
            ExtraOptions: cli.Keys.Count > 0 ? cli.Keys : null);
        var context = new OperationContext
        {
            CancellationToken = cancellation.Token,
            Diagnostics = baseContext.Diagnostics,
            Keys = baseContext.Keys
        };

        string inputPath = cli.Positionals[0];
        if (Directory.Exists(inputPath))
        {
            var result = await service.ConvertDirectoryAsync(
                inputPath, cli.Output, cli.Format, options, cli.MultiFrame, cli.Overwrite, context);
            if (!result.IsSuccess)
            {
                OutputError(result.Error!, cli.Json, jsonOptions);
                return 1;
            }
            var summaries = result.Value;
            if (cli.Json)
            {
                Console.WriteLine(JsonSerializer.Serialize(summaries.Count == 1 && cli.MultiFrame ? (object)summaries[0] : summaries, jsonOptions));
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
                OutputError(result.Error!, cli.Json, jsonOptions);
                return 1;
            }
            var s = result.Value;
            Console.WriteLine(cli.Json
                ? JsonSerializer.Serialize(s, jsonOptions)
                : $"Converted {s.FrameCount} frame(s) into {s.OutputPath} ({s.FormatId}, {s.Width}x{s.Height}, {s.OutputBytes:N0} bytes).");
            return 0;
        }
    }
    catch (OperationCanceledException)
    {
        OutputError(DiagnosticMessage.Error(DiagnosticCode.Cancelled, "Image conversion cancelled."), cli.Json, jsonOptions);
        return 130;
    }
    finally { Console.CancelKeyPress -= Cancel; }
}

static async Task<int> RunComposeAsync(
    CliArgs cli,
    ISpriteCompositor compositor,
    IExtractionService extractionService,
    OperationContext ctx,
    ListDiagnosticSink diagSink,
    JsonSerializerOptions jsonOptions)
{
    if (cli.Positionals.Count < 1 || string.IsNullOrWhiteSpace(cli.Output))
    {
        Console.Error.WriteLine("Usage: galforge compose <project.json|folder> --output <file|dir> [--format png|webp|psd] [--trim] [--rle] [--batch] [--template ...] [--auto-align] [--json]");
        return 2;
    }

    string inputPath = Path.GetFullPath(cli.Positionals[0]);
    SpriteCompositionDefinition comp;
    string baseDir;

    if (Directory.Exists(inputPath))
    {
        baseDir = inputPath;
        var imgFiles = Directory.EnumerateFiles(inputPath, "*", new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = FileAttributes.ReparsePoint })
            .Where(static f => !SafePathValidator.IsReparsePoint(f) &&
                               Path.GetExtension(f).ToLowerInvariant() is ".png" or ".webp" or ".bmp" or ".jpg" or ".jpeg")
            .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase)
            .Select(f =>
            {
                using var info = SKCodec.Create(f);
                return info is null ? (FilePath: f, Width: 0, Height: 0) : (FilePath: f, info.Info.Width, info.Info.Height);
            })
            .Where(static x => x.Width > 0 && x.Height > 0)
            .Select(x => (FilePath: Path.GetRelativePath(inputPath, x.FilePath).Replace('\\', '/'), x.Width, x.Height))
            .ToArray();

        if (imgFiles.Length == 0)
        {
            OutputError(DiagnosticMessage.Error(DiagnosticCode.InvalidProject, $"No decodable images found in {inputPath}."), cli.Json, jsonOptions);
            return 1;
        }

        string groupName = Path.GetFileName(inputPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        comp = SmartFilenameGrouper.GroupFiles(string.IsNullOrEmpty(groupName) ? "sprite" : groupName, imgFiles);
    }
    else if (File.Exists(inputPath))
    {
        baseDir = Path.GetDirectoryName(inputPath) ?? Path.GetPathRoot(inputPath)!;
        var loaded = await SpriteProjectSerializer.LoadFromFileAsync(inputPath, ctx.CancellationToken);
        if (!loaded.IsSuccess)
        {
            OutputError(loaded.Error!, cli.Json, jsonOptions);
            return 1;
        }
        comp = loaded.Value;
    }
    else
    {
        OutputError(DiagnosticMessage.Error(DiagnosticCode.InvalidProject, $"Input path not found: {inputPath}"), cli.Json, jsonOptions);
        return 1;
    }

    // Strictly restrict ALL layer SourceRef paths inside baseDir (no absolute paths, no traversal, no symlinks).
    ValueTask<Result<DecodedImage>> ResolveLayer(SpriteLayerDefinition layer, CancellationToken ct)
    {
        var safePath = SafePathValidator.ResolveSafeFullPath(baseDir, layer.SourceRef);
        if (!safePath.IsSuccess)
        {
            return ValueTask.FromResult(safePath.MapFailure<DecodedImage>());
        }

        return ValueTask.FromResult(StraightAlphaImageDecoder.DecodeFile(safePath.Value, ctx.Limits, layer.LayerId));
    }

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
                    diagSink.Report(DiagnosticMessage.Warn(
                        DiagnosticCode.AmbiguousMatch,
                        $"Auto-align skipped ambiguous layer '{ordered[i].DisplayName}': {align.DiagnosticNote} (conf={align.Confidence:F2})",
                        ordered[i].LayerId));
                    updated.Add(ordered[i]);
                }
            }
            comp = comp with { Layers = updated };
        }
    }

    string fmt = (cli.Format ?? (cli.Batch ? "png" : Path.GetExtension(cli.Output!).TrimStart('.'))).ToLowerInvariant();
    var renderOpts = new SpriteRenderOptions(TrimTransparent: cli.Trim);

    if (cli.Batch)
    {
        string ext = fmt == "webp" ? "webp" : "png";
        string tpl = string.IsNullOrWhiteSpace(cli.Template) ? $"{{name}}_{{index:D4}}.{ext}" : cli.Template!;
        var plan = BatchSpriteExporter.BuildPlan(comp, tpl, ctx.Limits);
        if (plan.ExceedsLimit || plan.CollisionPaths.Count > 0)
        {
            OutputError(DiagnosticMessage.Error(
                plan.ExceedsLimit ? DiagnosticCode.ResourceLimitExceeded : DiagnosticCode.CollisionDetected,
                plan.ExceedsLimit
                    ? $"Batch combination count ({plan.TotalCombinations}) exceeds limit ({ctx.Limits.MaxBatchCombinations})."
                    : $"Batch output collisions detected: {string.Join(", ", plan.CollisionPaths)}"),
                cli.Json, jsonOptions);
            return 1;
        }

        var batchResult = await BatchSpriteExporter.ExecuteAsync(
            comp, plan, cli.Output!, ResolveLayer, compositor, extractionService, renderOpts, webp: fmt == "webp", context: ctx);

        if (cli.Json)
        {
            Console.WriteLine(JsonSerializer.Serialize(batchResult, jsonOptions));
        }
        else
        {
            Console.WriteLine($"Batch exported {batchResult.Succeeded}/{plan.TotalCombinations} ({batchResult.Failed} failed) -> {cli.Output}");
            foreach (var d in batchResult.Diagnostics) Console.WriteLine($"[{d.Severity}/{d.Code}] {d.Message}");
        }
        return batchResult.Failed == 0 && !batchResult.Cancelled ? 0 : 1;
    }

    string outFull = Path.GetFullPath(cli.Output!);
    string? outDir = Path.GetDirectoryName(outFull);
    if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);

    if (fmt == "psd")
    {
        var mergedRes = await compositor.RenderAsync(comp, ResolveLayer, new SpriteRenderOptions(TrimTransparent: false), ctx.CancellationToken);
        if (!mergedRes.IsSuccess)
        {
            OutputError(mergedRes.Error!, cli.Json, jsonOptions);
            return 1;
        }

        using var merged = mergedRes.Value;
        var resolved = new List<(SpriteLayerDefinition Layer, DecodedImage Image)>();
        try
        {
            foreach (var layer in comp.Layers)
            {
                var r = await ResolveLayer(layer, ctx.CancellationToken);
                if (!r.IsSuccess)
                {
                    OutputError(r.Error!, cli.Json, jsonOptions);
                    return 1;
                }
                resolved.Add((layer, r.Value));
            }

            var psdRes = PsdWriter.WritePsd(comp, resolved, merged, usePackBitsRle: cli.Rle);
            if (!psdRes.IsSuccess)
            {
                OutputError(psdRes.Error!, cli.Json, jsonOptions);
                return 1;
            }

            await File.WriteAllBytesAsync(outFull, psdRes.Value, ctx.CancellationToken);
            if (cli.Json)
                Console.WriteLine(JsonSerializer.Serialize(new { ok = true, output = outFull, format = "psd", layers = resolved.Count, bytes = psdRes.Value.Length }, jsonOptions));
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
        OutputError(renderRes.Error!, cli.Json, jsonOptions);
        return 1;
    }

    using var rendered = renderRes.Value;
    var encoded = fmt == "webp" ? compositor.EncodeWebP(rendered) : compositor.EncodePng(rendered);
    if (!encoded.IsSuccess)
    {
        OutputError(encoded.Error!, cli.Json, jsonOptions);
        return 1;
    }

    await File.WriteAllBytesAsync(outFull, encoded.Value, ctx.CancellationToken);
    if (cli.Json)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, output = outFull, width = rendered.Width, height = rendered.Height, format = fmt }, jsonOptions));
    }
    else
    {
        Console.WriteLine($"Composed {rendered.Width}x{rendered.Height} -> {outFull}");
    }
    return 0;
}

static async Task<int> RunRuntimeKeyAsync(
    CliArgs cli,
    IRuntimeKeyExtractor extractor,
    ISchemeCatalog catalog,
    OperationContext ctx,
    JsonSerializerOptions jsonOptions)
{
    if (cli.Positionals.Count < 1)
    {
        Console.Error.WriteLine(
            "Usage: galforge runtime-key <game-folder> --exe <path> --format <formatId> --key-name <keyName> [--archive <path>] [--delay 8] [--mode auto|proxy|memory|inject|offline] [--save] [--show-secret] [--json]");
        return 2;
    }
    if (string.IsNullOrWhiteSpace(cli.Format) || string.IsNullOrWhiteSpace(cli.KeyName))
    {
        Console.Error.WriteLine("runtime-key requires --format <formatId> and --key-name <keyName>.");
        return 2;
    }
    if (string.IsNullOrWhiteSpace(cli.Exe))
    {
        Console.Error.WriteLine("runtime-key requires --exe <path> so GalForge never launches an unintended program.");
        string? suggestion = GameExecutableLocator.TryFindPrimaryExecutable(cli.Positionals[0]);
        if (!string.IsNullOrWhiteSpace(suggestion))
        {
            Console.Error.WriteLine($"Detected candidate (not launched): {suggestion}. Pass it explicitly with --exe <path>.");
        }
        return 2;
    }

    string gameFolder = Path.GetFullPath(cli.Positionals[0]);
    if (!Directory.Exists(gameFolder) && !File.Exists(gameFolder))
    {
        Console.Error.WriteLine($"Game path not found: {gameFolder}");
        return 1;
    }

    string executable = Path.GetFullPath(cli.Exe);
    if (!File.Exists(executable))
    {
        Console.Error.WriteLine($"Game executable not found: {executable}");
        return 1;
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
            Console.Error.WriteLine($"Unknown --mode value '{cli.RuntimeMode}'. Use auto, proxy, memory, inject, or offline.");
            return 2;
    }

    string? probeDll = null;
    if (!string.IsNullOrWhiteSpace(cli.ProbeDll))
    {
        probeDll = Path.GetFullPath(cli.ProbeDll);
        if (!File.Exists(probeDll))
        {
            Console.Error.WriteLine($"Probe DLL not found: {probeDll}");
            return 1;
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
    if (!res.IsSuccess)
    {
        OutputError(res.Error!, cli.Json, jsonOptions);
        return 1;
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
        Console.WriteLine(RuntimeKeyCliOutput.SerializeResult(
            report, cli.ShowSecret, ok, saved, savedLabel, saveSkippedReason, manualConflict, jsonOptions));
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
            child.DisplayPath.Equals(skipDirectory, OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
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
    JsonSerializerOptions jsonOptions)
{
    if (cli.Positionals.Count < 1 || string.IsNullOrWhiteSpace(cli.Output))
    {
        Console.Error.WriteLine("Usage: galforge render-anim <model-file> -o <out.png|out-dir> [--anim <name>] [--skin <name>] [--time <sec>] [--frames <n>] [--fps <n>] [--width <px>] [--height <px>] [--overwrite] [--json]");
        return 2;
    }

    if (cli.Frames > 1 && cli.Output.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
    {
        Console.Error.WriteLine("Argument error: --frames > 1 requires an output directory, not a .png file path.");
        return 2;
    }

    string modelPath = Path.GetFullPath(cli.Positionals[0]);
    if (!File.Exists(modelPath))
    {
        OutputError(DiagnosticMessage.Error(DiagnosticCode.IoError, $"Model file not found: {modelPath}", modelPath), cli.Json, jsonOptions);
        return 1;
    }

    string fileName = Path.GetFileName(modelPath);
    string? parentDir = Path.GetDirectoryName(modelPath);
    using var source = new GalForge.Infrastructure.IO.FileBinarySource(modelPath);
    var animMatch = registry.MatchAnimation(fileName, source, ctx.Limits);
    if (animMatch is null)
    {
        OutputError(DiagnosticMessage.Error(DiagnosticCode.UnsupportedFormat, $"Not a recognized Live2D (.moc3/.model3.json) or Spine (.skel/.json) animation file: {fileName}", modelPath), cli.Json, jsonOptions);
        return 1;
    }

    var companionCtx = parentDir is not null
        ? ctx.WithCompanionResolver(new GalForge.Infrastructure.Vfs.HostCompanionResolver(parentDir))
        : ctx;

    var opened = await animMatch.Value.Provider.OpenAnimationAsync(fileName, source, companionCtx);
    if (!opened.IsSuccess)
    {
        OutputError(opened.Error!, cli.Json, jsonOptions);
        return 1;
    }

    using var session = opened.Value;
    string? clipName = cli.Anim ?? (session.Animations.Count > 0 ? session.Animations[0].Name : null);
    if (cli.Anim is not null && !session.Animations.Any(a => string.Equals(a.Name, cli.Anim, StringComparison.OrdinalIgnoreCase)))
    {
        string avail = string.Join(", ", session.Animations.Select(a => a.Name));
        Console.Error.WriteLine($"Argument error: Unknown animation '{cli.Anim}'. Available: {avail}");
        return 2;
    }

    string? skinName = cli.Skin ?? (session.SkinsOrExpressions.Count > 0 ? session.SkinsOrExpressions[0] : null);
    if (cli.Skin is not null && !session.SkinsOrExpressions.Any(s => string.Equals(s, cli.Skin, StringComparison.OrdinalIgnoreCase)))
    {
        string avail = string.Join(", ", session.SkinsOrExpressions);
        Console.Error.WriteLine($"Argument error: Unknown skin/expression '{cli.Skin}'. Available: {avail}");
        return 2;
    }

    var writtenFiles = new List<string>();

    if (cli.Frames == 1 && cli.Output.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
    {
        string outFull = Path.GetFullPath(cli.Output);
        if (!cli.Overwrite && File.Exists(outFull))
        {
            OutputError(DiagnosticMessage.Error(DiagnosticCode.CollisionDetected, $"Output file already exists (pass --overwrite to replace): {outFull}", outFull), cli.Json, jsonOptions);
            return 1;
        }
        var frameRes = session.RenderFrame(clipName, skinName, cli.TimeSeconds, cli.RenderWidth, cli.RenderHeight, ctx.CancellationToken);
        if (!frameRes.IsSuccess)
        {
            OutputError(frameRes.Error!, cli.Json, jsonOptions);
            return 1;
        }
        using var img = frameRes.Value;
        var png = compositor.EncodePng(img);
        if (!png.IsSuccess)
        {
            OutputError(png.Error!, cli.Json, jsonOptions);
            return 1;
        }
        string outDir = Path.GetDirectoryName(outFull) ?? Directory.GetCurrentDirectory();
        Directory.CreateDirectory(outDir);
        var wr = await extractionService.WriteBytesAtomicAsync(outDir, Path.GetFileName(outFull), png.Value, ctx, overwrite: cli.Overwrite);
        if (!wr.IsSuccess)
        {
            OutputError(wr.Error!, cli.Json, jsonOptions);
            return 1;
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
                    OutputError(DiagnosticMessage.Error(DiagnosticCode.CollisionDetected, $"Output frame already exists (pass --overwrite to replace): {existing}", existing), cli.Json, jsonOptions);
                    return 1;
                }
            }
        }
        Directory.CreateDirectory(outDir);
        float dt = 1f / cli.Fps;
        for (int i = 0; i < cli.Frames; i++)
        {
            float t = cli.TimeSeconds + i * dt;
            var frameRes = session.RenderFrame(clipName, skinName, t, cli.RenderWidth, cli.RenderHeight, ctx.CancellationToken);
            if (!frameRes.IsSuccess)
            {
                OutputError(frameRes.Error!, cli.Json, jsonOptions);
                return 1;
            }
            using var img = frameRes.Value;
            var png = compositor.EncodePng(img);
            if (!png.IsSuccess)
            {
                OutputError(png.Error!, cli.Json, jsonOptions);
                return 1;
            }
            string name = $"frame_{i:D4}.png";
            var wr = await extractionService.WriteBytesAtomicAsync(outDir, name, png.Value, ctx, overwrite: cli.Overwrite);
            if (!wr.IsSuccess)
            {
                OutputError(wr.Error!, cli.Json, jsonOptions);
                return 1;
            }
            writtenFiles.Add(Path.Combine(outDir, name));
        }
    }

    if (cli.Json)
    {
        Console.WriteLine(JsonSerializer.Serialize(new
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
        }, jsonOptions));
    }
    else
    {
        Console.WriteLine($"Rendered {writtenFiles.Count} {session.EngineFamily} animation frame(s) ({clipName ?? "setup"}): {string.Join(", ", writtenFiles.Take(5))}");
    }
    return 0;
}

static void OutputError(DiagnosticMessage err, bool asJson, JsonSerializerOptions jsonOptions)
{
    if (asJson) Console.WriteLine(JsonSerializer.Serialize(new { ok = false, error = err }, jsonOptions));
    else Console.Error.WriteLine($"[{err.Code}] {err.Message}");
}

static int UnknownCommand(string cmd)
{
    Console.Error.WriteLine($"Unknown command '{cmd}'. Run 'galforge --help'.");
    return 2;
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
          compose <project.json|folder> --output <out>      Render PNG/WebP/PSD or batch variants

        Options:
          --json                 Emit machine-readable JSON output (runtime-key omits raw values by default)
          --output, -o           Output file or directory
          --key, -k k=v          Repeatable key material (or engineId:keyName=value)
          --decode-images        Auto-decode supported images to PNG during extract
          --decode-scripts       Decode BGI/Ethornell DSC scripts and script tables to readable TXT
          --flat                 Do not preserve archive subdirectories
          --overwrite            Allow pack, convert-image, extract or render-anim to replace existing output files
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
          --rle                  Use PackBits RLE compression for PSD output
          --batch                Export all mutually-exclusive combinations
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
    public bool DecodeImages { get; private set; }
    public bool DecodeScripts { get; private set; }
    public bool Flat { get; private set; }
    public bool Trim { get; private set; }
    public bool Rle { get; private set; }
    public bool Batch { get; private set; }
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

    public static CliArgs Parse(string[] args)
    {
        var r = new CliArgs();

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
                case "--json": r.Json = true; break;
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
                case "--rle": r.Rle = true; break;
                case "--batch": r.Batch = true; break;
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

    public static string SerializeResult(
        RuntimeKeyExtractionReport report,
        bool showSecret,
        bool ok,
        bool saved,
        string? savedLabel,
        string? saveSkippedReason,
        bool manualConfigConflict,
        JsonSerializerOptions jsonOptions)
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

        return JsonSerializer.Serialize(new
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
        }, jsonOptions);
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
