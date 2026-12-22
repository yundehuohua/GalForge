using System.Text.Json;
using System.Text.Json.Serialization;
using GalForge.Application;
using GalForge.Core.Catalog;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using GalForge.Core.Vfs;
using Microsoft.Extensions.DependencyInjection;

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
        "list" => await RunListAsync(parsed, registry, ctx, jsonOptions),
        "extract" => await RunExtractAsync(parsed, registry, extractor, ctx, jsonOptions),
        "compose" => await RunComposeAsync(parsed, compositor, jsonOptions),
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

static async Task<int> RunListAsync(CliArgs cli, FormatRegistry registry, OperationContext ctx, JsonSerializerOptions jsonOptions)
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
    var res = await CollectNodesAsync(vfs, vfs.Root.Id, recursive: true, maxDepth: 2, ctx, nodes);
    if (!res.IsSuccess)
    {
        OutputError(res.Error!, cli.Json, jsonOptions);
        return 1;
    }

    if (cli.Json)
    {
        Console.WriteLine(JsonSerializer.Serialize(nodes, jsonOptions));
        return 0;
    }

    foreach (var n in nodes)
    {
        string sz = n.Size.HasValue ? $"{n.Size.Value,12}" : "           -";
        Console.WriteLine($"{sz}  {n.Kind,-12}  {n.DisplayPath}");
    }
    return 0;
}

static async Task<int> RunExtractAsync(
    CliArgs cli,
    FormatRegistry registry,
    ExtractionOrchestrator orchestrator,
    OperationContext ctx,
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
    var collected = await CollectNodesAsync(vfs, vfs.Root.Id, recursive: true, maxDepth: 2, ctx, nodes);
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
    if (cli.Json)
    {
        Console.WriteLine(JsonSerializer.Serialize(summary, jsonOptions));
    }
    else
    {
        Console.WriteLine($"Extracted {summary.Succeeded} item(s), {summary.Failed} failed -> {cli.Output}");
        foreach (var d in summary.Diagnostics) Console.WriteLine($"[{d.Severity}/{d.Code}] {d.Message}");
    }

    return summary.Failed == 0 ? 0 : 1;
}

static async Task<int> RunComposeAsync(CliArgs cli, ISpriteCompositor compositor, JsonSerializerOptions jsonOptions)
{
    if (cli.Positionals.Count < 1 || string.IsNullOrWhiteSpace(cli.Output))
    {
        Console.Error.WriteLine("Usage: galforge compose <project.json> --output <out.png|out.webp> [--format png|webp] [--trim] [--json]");
        return 2;
    }

    string projPath = Path.GetFullPath(cli.Positionals[0]);
    if (!File.Exists(projPath))
    {
        OutputError(DiagnosticMessage.Error(DiagnosticCode.InvalidProject, $"Project file not found: {projPath}"), cli.Json, jsonOptions);
        return 1;
    }

    string json = await File.ReadAllTextAsync(projPath);
    var comp = JsonSerializer.Deserialize<SpriteCompositionDefinition>(json, jsonOptions);
    if (comp is null)
    {
        OutputError(DiagnosticMessage.Error(DiagnosticCode.InvalidProject, "Failed to deserialize sprite composition JSON."), cli.Json, jsonOptions);
        return 1;
    }

    string baseDir = Path.GetDirectoryName(projPath) ?? Environment.CurrentDirectory;
    var renderRes = await compositor.RenderAsync(
        comp,
        (layer, ct) =>
        {
            string full = Path.IsPathRooted(layer.SourceRef)
                ? layer.SourceRef
                : Path.Combine(baseDir, layer.SourceRef);
            if (!File.Exists(full))
            {
                return ValueTask.FromResult(Result<GalForge.Core.Media.DecodedImage>.Fail(
                    DiagnosticCode.MissingCompanion, $"Layer image not found: {full}", layer.LayerId));
            }

            using var bmp = SkiaSharp.SKBitmap.Decode(full);
            if (bmp is null)
            {
                return ValueTask.FromResult(Result<GalForge.Core.Media.DecodedImage>.Fail(
                    DiagnosticCode.MalformedData, $"Failed to decode image: {full}", layer.LayerId));
            }

            using var rgba = bmp.ColorType == SkiaSharp.SKColorType.Rgba8888 && bmp.AlphaType == SkiaSharp.SKAlphaType.Unpremul
                ? null
                : bmp.Copy(SkiaSharp.SKColorType.Rgba8888);
            var srcBmp = rgba ?? bmp;
            byte[] pixels = new byte[srcBmp.ByteCount];
            System.Runtime.InteropServices.Marshal.Copy(srcBmp.GetPixels(), pixels, 0, pixels.Length);
            return ValueTask.FromResult(Result<GalForge.Core.Media.DecodedImage>.Ok(
                new GalForge.Core.Media.DecodedImage(srcBmp.Width, srcBmp.Height, pixels, srcBmp.RowBytes)));
        },
        new SpriteRenderOptions(TrimTransparent: cli.Trim));

    if (!renderRes.IsSuccess)
    {
        OutputError(renderRes.Error!, cli.Json, jsonOptions);
        return 1;
    }

    using var rendered = renderRes.Value;
    string fmt = (cli.Format ?? Path.GetExtension(cli.Output!).TrimStart('.')).ToLowerInvariant();
    var encoded = fmt == "webp" ? compositor.EncodeWebP(rendered) : compositor.EncodePng(rendered);
    if (!encoded.IsSuccess)
    {
        OutputError(encoded.Error!, cli.Json, jsonOptions);
        return 1;
    }

    string outFull = Path.GetFullPath(cli.Output!);
    string? outDir = Path.GetDirectoryName(outFull);
    if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
    await File.WriteAllBytesAsync(outFull, encoded.Value);

    if (cli.Json)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, output = outFull, width = rendered.Width, height = rendered.Height }, jsonOptions));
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
    bool recursive,
    int maxDepth,
    OperationContext ctx,
    List<VfsNode> target)
{
    var children = await vfs.ListChildrenAsync(parentId, ctx);
    if (!children.IsSuccess) return Result.Fail(children.Error!);

    foreach (var child in children.Value)
    {
        target.Add(child);
        if (recursive && maxDepth > 0 && child.Kind is VfsNodeKind.Directory or VfsNodeKind.Archive)
        {
            var sub = await CollectNodesAsync(vfs, child.Id, recursive, maxDepth - 1, ctx, target);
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
          schemes                                  List built-in engine format schemes
          detect <path> [--json]                   Inspect a game folder or archive
          list <path> [--json] [--key k=v]         List files/entries via VFS
          extract <path> --output <dir> [options]  Extract files safely
          compose <project.json> --output <file>   Render a sprite composition JSON

        Options:
          --json            Emit machine-readable JSON output
          --output, -o      Output file or directory
          --key k=v         Repeatable key material (or engineId:keyName=value)
          --decode-images   Auto-decode supported images to PNG during extract
          --flat            Do not preserve archive subdirectories
          --format png|webp Output image format for compose
          --trim            Trim transparent margins on compose
        """);
}

internal sealed class CliArgs
{
    public List<string> Positionals { get; } = [];
    public Dictionary<string, string> Keys { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string? Output { get; private set; }
    public string? Format { get; private set; }
    public bool Json { get; private set; }
    public bool DecodeImages { get; private set; }
    public bool Flat { get; private set; }
    public bool Trim { get; private set; }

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
                case "--output" or "-o" when i + 1 < args.Length: r.Output = args[++i]; break;
                case "--format" or "-f" when i + 1 < args.Length: r.Format = args[++i]; break;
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
