using GalForge.Application;
using GalForge.Core.Media;
using GalForge.Core.Operations;

namespace GalForge.Cli;

public static class EncodeScriptCommand
{
    private sealed class ConsoleDiagnostics : IDiagnosticSink
    {
        public void Report(DiagnosticMessage message) => Console.Error.WriteLine($"[{message.Code}] {message.Message}");
    }

    public static void PrintHelp() => Console.WriteLine("""
        galforge encode-script --list-formats [--json|--json-v2]
        galforge encode-script <input> <output> --format <id> [--original <path>]
            [--variant <name>] [--encoding <name>] [--compress|--no-compress]
            [--chs-tbl <path>] [--overwrite] [--json|--json-v2]

        Input is UTF-8 text or a directory of .txt files (also .json for BGI).
        Use matching relative paths under --original for directory writeback.
        Siglus, NeXAS and BGI v1 require a template. BSI always uses UTF-8.
        --chs-tbl selects a NeXAS GBK mapping table. CatScene always uses zlib framing.
        """);

    public static Task<int> RunAsync(string[] args, ScriptWritebackService service,
        CancellationToken cancellationToken = default)
    {
        var parsed = CliArgs.Parse(args, outputOnly: true);
        return RunAsync(args, service, new CliOutput("encode-script", parsed), cancellationToken);
    }

    internal static async Task<int> RunAsync(string[] args, ScriptWritebackService service,
        CliOutput output, CancellationToken cancellationToken)
    {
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
            else if (arg is "--list-formats" or "--json" or "--json-v2" or "--overwrite" or "--compress" or "--no-compress")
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
            if (paths.Count != 0 || values.Count != 0 || flags.Any(f => f is not ("--list-formats" or "--json" or "--json-v2")))
                return Usage("Only --json or --json-v2 may accompany --list-formats.");
            if (output.Json) output.WriteJson(service.Encoders);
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
        var context = new OperationContext
        {
            CancellationToken = cancellationToken,
            Diagnostics = output.JsonV2 ? output.Diagnostics : new ConsoleDiagnostics()
        };
        try
        {
            if (Directory.Exists(paths[0]))
            {
                var result = await service.EncodeDirectoryDetailedAsync(paths[0], paths[1], format, original, options, overwrite, context);
                if (!result.IsSuccess) return output.Error(result.Error!);
                var batch = result.Value;
                var error = batch.Failed.FirstOrDefault()?.Error;
                if (output.Json)
                {
                    // Preserve the original success array for existing --json clients.
                    if (!output.JsonV2 && error is null) output.WriteJson(batch.Succeeded);
                    else output.WriteJson(new
                    {
                        ok = error is null,
                        error,
                        succeededCount = batch.Succeeded.Count,
                        failedCount = batch.Failed.Count,
                        skippedCount = batch.Skipped.Count,
                        batch.Succeeded,
                        batch.Failed,
                        batch.Skipped
                    }, error);
                }
                else
                {
                    Console.WriteLine($"Scripts: {batch.Succeeded.Count} succeeded, {batch.Failed.Count} failed, {batch.Skipped.Count} skipped.");
                    foreach (var item in batch.Succeeded)
                        Console.WriteLine($"Wrote {item.OutputPath} ({item.OutputBytes:N0} bytes).");
                    foreach (var failure in batch.Failed)
                        Console.Error.WriteLine($"[{failure.Error.Code}] {failure.RelativePath}: {failure.Error.Message}");
                    foreach (string path in batch.Skipped) Console.Error.WriteLine($"Skipped {path}");
                }
                return error is null ? 0 : 1;
            }

            var single = await service.EncodeFileAsync(paths[0], paths[1], format, original, options, overwrite, context);
            if (!single.IsSuccess) return output.Error(single.Error!);
            var summary = single.Value;
            if (output.Json) output.WriteJson(summary);
            else Console.WriteLine($"Wrote {summary.EntryCount} entries to {summary.OutputPath} ({summary.FormatId}, {summary.OutputBytes:N0} bytes).");
            return 0;
        }
        catch (OperationCanceledException)
        {
            return output.Error(DiagnosticMessage.Error(DiagnosticCode.Cancelled, "Script writeback cancelled."));
        }

        int Usage(string message) => output.Error(DiagnosticMessage.Error(DiagnosticCode.MalformedData, message), 2);
    }
}
