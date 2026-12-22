using System.Text.Json;
using System.Text.Json.Serialization;
using GalForge.Application;
using GalForge.Core.Catalog;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using GalForge.Core.Vfs;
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
var parsed = CliArgs.Parse(args[1..]);

using var sp = GalForgeServices.BuildServiceProvider();
var catalog = sp.GetRequiredService<ISchemeCatalog>();
await catalog.ReloadAsync();
var registry = sp.GetRequiredService<FormatRegistry>();
var detector = sp.GetRequiredService<EngineDetector>();
var extractor = sp.GetRequiredService<ExtractionOrchestrator>();
var extractionService = sp.GetRequiredService<IExtractionService>();
var compositor = sp.GetRequiredService<ISpriteCompositor>();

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
        "compose" => await RunComposeAsync(parsed, compositor, extractionService, ctx, diagSink, jsonOptions),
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
        Console.Error.WriteLine("Usage: galforge extract <archive-or-folder> --output <dir> [--decode-images] [--flat] [--key k=v] [--json]");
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
    var collected = await CollectNodesAsync(vfs, vfs.Root.Id, archiveDepth: 0, ctx, nodes);
    if (!collected.IsSuccess)
    {
        OutputError(collected.Error!, cli.Json, jsonOptions);
        return 1;
    }

    var files = nodes.Where(n => n.Kind is VfsNodeKind.File or VfsNodeKind.ArchiveEntry).ToArray();
    var opts = new ExtractionOptions(
        DecodeImagesToPng: cli.DecodeImages,
        Overwrite: true,
        PreserveDirectoryStructure: !cli.Flat);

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

static async Task<Result> CollectNodesAsync(
    IVirtualFileSystem vfs,
    VfsNodeId parentId,
    int archiveDepth,
    OperationContext ctx,
    List<VfsNode> target)
{
    var children = await vfs.ListChildrenAsync(parentId, ctx);
    if (!children.IsSuccess) return Result.Fail(children.Error!);

    foreach (var child in children.Value)
    {
        target.Add(child);
        if (child.Kind == VfsNodeKind.Directory)
        {
            // Host directories are traversed fully (reparse points already skipped by VFS).
            var sub = await CollectNodesAsync(vfs, child.Id, archiveDepth, ctx, target);
            if (!sub.IsSuccess)
            {
                ctx.Diagnostics.Report(sub.Error!);
            }
        }
        else if (child.Kind == VfsNodeKind.Archive)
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
          detect <path> [--json]                            Inspect a game folder or archive
          list <path> [--json] [--key k=v]                  List files/entries via VFS
          extract <path> --output <dir> [options]           Extract files safely
          compose <project.json|folder> --output <out>      Render PNG/WebP/PSD or batch variants

        Options:
          --json                 Emit machine-readable JSON output
          --output, -o           Output file or directory
          --key, -k k=v          Repeatable key material (or engineId:keyName=value)
          --decode-images        Auto-decode supported images to PNG during extract
          --flat                 Do not preserve archive subdirectories
          --format, -f png|webp|psd  Output format for compose
          --trim                 Trim transparent margins on compose
          --rle                  Use PackBits RLE compression for PSD output
          --batch                Export all mutually-exclusive combinations
          --template <pattern>   Filename template for --batch (default: {name}_{index:D4}.png)
          --auto-align           Auto-align unambiguous overlay layers against layer 0
        """);
}

internal sealed class CliArgs
{
    public List<string> Positionals { get; } = [];
    public Dictionary<string, string> Keys { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string? Output { get; private set; }
    public string? Format { get; private set; }
    public string? Template { get; private set; }
    public bool Json { get; private set; }
    public bool DecodeImages { get; private set; }
    public bool Flat { get; private set; }
    public bool Trim { get; private set; }
    public bool Rle { get; private set; }
    public bool Batch { get; private set; }
    public bool AutoAlign { get; private set; }

    public static CliArgs Parse(string[] args)
    {
        var r = new CliArgs();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            switch (a)
            {
                case "--json": r.Json = true; break;
                case "--decode-images": r.DecodeImages = true; break;
                case "--flat": r.Flat = true; break;
                case "--trim": r.Trim = true; break;
                case "--rle": r.Rle = true; break;
                case "--batch": r.Batch = true; break;
                case "--auto-align": r.AutoAlign = true; break;
                case "--output" or "-o" when i + 1 < args.Length: r.Output = args[++i]; break;
                case "--format" or "-f" when i + 1 < args.Length: r.Format = args[++i]; break;
                case "--template" when i + 1 < args.Length: r.Template = args[++i]; break;
                case "--key" or "-k" when i + 1 < args.Length:
                {
                    string kv = args[++i];
                    int eq = kv.IndexOf('=');
                    if (eq > 0) r.Keys[kv[..eq]] = kv[(eq + 1)..];
                    break;
                }
                default:
                    if (!a.StartsWith('-')) r.Positionals.Add(a);
                    break;
            }
        }
        return r;
    }
}
