using System.Text.Json;
using System.Text.Json.Serialization;
using GalForge.Application;
using GalForge.Core.Media;
using GalForge.Core.Operations;

namespace GalForge.Cli;

public static class EncodeScriptCommand
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private sealed class ConsoleDiagnostics : IDiagnosticSink
    {
        public void Report(DiagnosticMessage message) => Console.Error.WriteLine($"[{message.Code}] {message.Message}");
    }

    public static void PrintHelp() => Console.WriteLine("""
        galforge encode-script --list-formats [--json]
        galforge encode-script <input> <output> --format <id> [--original <path>]
            [--variant <name>] [--encoding <name>] [--compress|--no-compress]
            [--chs-tbl <path>] [--overwrite] [--json]

        Input is UTF-8 text or a directory of .txt files (also .json for BGI).
        Use matching relative paths under --original for directory writeback.
        Siglus, NeXAS and BGI v1 require a template. BSI always uses UTF-8.
        --chs-tbl selects a NeXAS GBK mapping table. CatScene always uses zlib framing.
        """);

    public static async Task<int> RunAsync(string[] args, ScriptWritebackService service,
        CancellationToken cancellationToken = default)
    {
        bool json = args.Contains("--json");
        if (args is ["-h" or "--help" or "help"])
        {
            PrintHelp();
            return 0;
        }
        var paths = new List<string>();
        var flags = new HashSet<string>();
        var values = new Dictionary<string, string>();
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (!arg.StartsWith('-')) paths.Add(arg);
            else if (arg is "--list-formats" or "--json" or "--overwrite" or "--compress" or "--no-compress")
                flags.Add(arg);
            else if (arg is "--original" or "--format" or "--variant" or "--encoding" or "--chs-tbl")
            {
                if (++i == args.Length || args[i].StartsWith("--", StringComparison.Ordinal) ||
                    string.IsNullOrWhiteSpace(args[i]) || !values.TryAdd(arg, args[i]))
                    return Usage($"Expected one value for {arg}.");
            }
            else return Usage($"Unknown option '{arg}'.");
        }

        if (flags.Contains("--list-formats"))
        {
            if (paths.Count != 0 || values.Count != 0 || flags.Any(f => f is not ("--list-formats" or "--json")))
                return Usage("Only --json may accompany --list-formats.");
            if (json) Console.WriteLine(JsonSerializer.Serialize(service.Encoders, Json));
            else foreach (var e in service.Encoders)
                Console.WriteLine($"{e.FormatId,-24} {e.DisplayName} ({string.Join(", ", e.SupportedExtensions)}) " +
                    $"variants={string.Join('|', e.SupportedVariants)} encodings={string.Join('|', e.SupportedEncodings)}" +
                    (e.RequiresOriginalTemplate ? " template required" : e.FormatId == "text.bgi" ? " v1 template required" : "") +
                    (e.SupportsCompression ? " compression" : ""));
            return 0;
        }
        if (paths.Count != 2 || !values.TryGetValue("--format", out string? format))
            return Usage("Expected <input> <output> --format <id>. Run 'galforge encode-script --help' for usage.");
        if (flags.Contains("--compress") && flags.Contains("--no-compress"))
            return Usage("Choose only one compression option.");
        var encoder = service.FindEncoder(format);
        if (values.ContainsKey("--chs-tbl") && encoder?.FormatId != "text.nexas.bin")
            return Usage("--chs-tbl requires the NeXAS format ID.");

        var options = new ScriptEncodeOptions(values.GetValueOrDefault("--variant"), values.GetValueOrDefault("--encoding"),
            flags.Contains("--compress"), values.TryGetValue("--chs-tbl", out string? table)
                ? new Dictionary<string, string> { ["chs_tbl"] = table } : null);
        string? original = values.GetValueOrDefault("--original");
        bool overwrite = flags.Contains("--overwrite");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        void Cancel(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            cts.Cancel();
        }
        Console.CancelKeyPress += Cancel;
        try
        {
            var context = new OperationContext { CancellationToken = cts.Token, Diagnostics = new ConsoleDiagnostics() };
            if (Directory.Exists(paths[0]))
            {
                var result = await service.EncodeDirectoryAsync(paths[0], paths[1], format, original, options, overwrite, context);
                if (!result.IsSuccess) return Error(result.Error!);
                Console.WriteLine(json ? JsonSerializer.Serialize(result.Value, Json) :
                    $"Wrote {result.Value.Count} scripts to {paths[1]} ({result.Value.Sum(s => s.OutputBytes):N0} bytes).");
            }
            else
            {
                var result = await service.EncodeFileAsync(paths[0], paths[1], format, original, options, overwrite, context);
                if (!result.IsSuccess) return Error(result.Error!);
                var item = result.Value;
                Console.WriteLine(json ? JsonSerializer.Serialize(item, Json) :
                    $"Wrote {item.EntryCount} entries to {item.OutputPath} ({item.FormatId}, {item.OutputBytes:N0} bytes).");
            }
            return 0;
        }
        catch (OperationCanceledException)
        {
            return Error(DiagnosticMessage.Error(DiagnosticCode.Cancelled, "Script writeback cancelled."), 130);
        }
        finally { Console.CancelKeyPress -= Cancel; }

        int Usage(string message) => Error(DiagnosticMessage.Error(DiagnosticCode.MalformedData, message), 2);

        int Error(DiagnosticMessage error, int exitCode = 1)
        {
            if (json) Console.WriteLine(JsonSerializer.Serialize(new { ok = false, error }, Json));
            else Console.Error.WriteLine($"[{error.Code}] {error.Message} {error.Source}");
            return exitCode;
        }
    }
}
