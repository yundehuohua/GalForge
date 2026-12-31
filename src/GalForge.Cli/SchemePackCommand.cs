using System.Text.Json;
using System.Text.Json.Serialization;
using GalForge.Core.Catalog;
using GalForge.Core.Operations;
using GalForge.Infrastructure.Catalog;

namespace GalForge.Cli;

public static class SchemePackCommand
{
    private const string UsageText =
        "Usage: galforge schemes --list-packs [--json] | --import-pack <file> [--overwrite] [--json] | --remove-pack <packId> [--json]";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static bool CanHandle(string[] args)
    {
        if (args is null || args.Length == 0) return false;
        foreach (string arg in args)
        {
            if (arg is "--list-packs" or "--import-pack" or "--remove-pack")
                return true;
        }
        return false;
    }

    public static int Run(string[] args, ISchemePackCatalog catalog)
        => Run(args, catalog, Console.Out, Console.Error);

    public static int Run(string[] args, ISchemePackCatalog catalog, TextWriter stdout, TextWriter stderr)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        return RunCore(args, catalog, stdout, stderr, null, CancellationToken.None);
    }

    public static int RunStandalone(string[] args, string? schemePacksDir = null, CancellationToken cancellationToken = default)
        => RunStandalone(args, schemePacksDir, Console.Out, Console.Error, cancellationToken);

    public static int RunStandalone(string[] args, string? schemePacksDir, TextWriter stdout, TextWriter stderr,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        void Cancel(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            cancellation.Cancel();
        }

        Console.CancelKeyPress += Cancel;
        try
        {
            return RunCore(args, null, stdout, stderr, schemePacksDir, cancellation.Token);
        }
        finally
        {
            Console.CancelKeyPress -= Cancel;
        }
    }

    private static int RunCore(string[] args, ISchemePackCatalog? catalog, TextWriter stdout, TextWriter stderr,
        string? schemePacksDir, CancellationToken cancellationToken)
    {
        bool asJson = args.Contains("--json", StringComparer.Ordinal);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Execute(args, catalog, stdout, stderr, schemePacksDir, cancellationToken, asJson);
        }
        catch (OperationCanceledException)
        {
            WriteError(DiagnosticMessage.Error(DiagnosticCode.Cancelled, "Cancelled."), asJson, stdout, stderr, false);
            return 130;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                                   InvalidDataException or JsonException or FormatException or NotSupportedException or InvalidOperationException)
        {
            var code = ex is JsonException or FormatException ? DiagnosticCode.MalformedData : DiagnosticCode.IoError;
            WriteError(DiagnosticMessage.Error(code, ex.Message), asJson, stdout, stderr, false);
            return 1;
        }
    }

    private static int Execute(string[] args, ISchemePackCatalog? catalog, TextWriter stdout, TextWriter stderr,
        string? schemePacksDir, CancellationToken cancellationToken, bool asJson)
    {
        int start = args.Length > 0 && string.Equals(args[0], "schemes", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        bool listPacks = false;
        bool overwrite = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? importPath = null;
        string? removePackId = null;
        var errors = new List<string>();

        for (int i = start; i < args.Length; i++)
        {
            string a = args[i];
            if (!seen.Add(a)) errors.Add($"Duplicate option '{a}'.");
            switch (a)
            {
                case "--list-packs":
                    listPacks = true;
                    break;
                case "--overwrite":
                    overwrite = true;
                    break;
                case "--json":
                    break;
                case "--import-pack":
                    if (TryTakeValue(args, a, ref i, errors, out string pathVal))
                        importPath = pathVal;
                    break;
                case "--remove-pack":
                    if (TryTakeValue(args, a, ref i, errors, out string idVal))
                        removePackId = idVal;
                    break;
                default:
                    errors.Add(a.StartsWith('-') && a.Length > 1
                        ? $"Unknown option '{a}'."
                        : $"Unexpected argument '{a}'.");
                    break;
            }
        }

        int actionCount = (listPacks ? 1 : 0) + (importPath is not null ? 1 : 0) + (removePackId is not null ? 1 : 0);
        if (errors.Count == 0 && actionCount == 0)
        {
            errors.Add("Specify one of --list-packs, --import-pack <file>, or --remove-pack <packId>.");
        }
        else if (errors.Count == 0 && actionCount > 1)
        {
            errors.Add("Options --list-packs, --import-pack, and --remove-pack cannot be combined.");
        }

        if (overwrite && importPath is null) errors.Add("--overwrite requires --import-pack.");
        if (removePackId is not null && !JsonSchemePackStore.IsValidPackId(removePackId, out string? reason))
            errors.Add(reason!);
        if (errors.Count > 0)
        {
            var err = DiagnosticMessage.Error(DiagnosticCode.MalformedData, string.Join(" ", errors));
            WriteError(err, asJson, stdout, stderr, includeUsage: true);
            return 2;
        }

        cancellationToken.ThrowIfCancellationRequested();
        JsonSchemePackStore? store = catalog is not null ? null :
            schemePacksDir is null ? new JsonSchemePackStore() : JsonSchemePackStore.FromPacksDirectory(schemePacksDir);
        if (listPacks)
        {
            IReadOnlyList<SchemePackSummary> packs = catalog?.GetInstalledPacks() ?? store!.GetInstalledPacks(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (asJson)
            {
                stdout.WriteLine(JsonSerializer.Serialize(new
                {
                    ok = true,
                    count = packs.Count,
                    packs
                }, JsonOptions));
            }
            else if (packs.Count == 0)
            {
                stdout.WriteLine("No external community scheme packs installed.");
            }
            else
            {
                stdout.WriteLine($"Installed scheme packs ({packs.Count}):");
                foreach (SchemePackSummary p in packs)
                {
                    stdout.WriteLine(
                        $"  {p.PackId} v{p.Version} — {p.Name} (catalog: {p.CatalogSchemeCount}, overrides: {p.OverrideCount}, engine: {p.EngineSchemeCount}, {p.FileBytes} bytes)");
                }
            }
            return 0;
        }

        if (importPath is not null)
        {
            Result<SchemePackImportResult> res = catalog?.ImportPack(importPath, overwrite)
                ?? store!.ImportPack(importPath, overwrite, cancellationToken);
            if (!res.IsSuccess)
            {
                WriteError(res.Error!, asJson, stdout, stderr, includeUsage: false);
                return 1;
            }

            SchemePackImportResult imported = res.Value;
            if (asJson)
            {
                stdout.WriteLine(JsonSerializer.Serialize(new
                {
                    ok = true,
                    replacedExisting = imported.ReplacedExisting,
                    pack = imported.Summary
                }, JsonOptions));
            }
            else
            {
                string verb = imported.ReplacedExisting ? "Replaced" : "Imported";
                SchemePackSummary p = imported.Summary;
                stdout.WriteLine(
                    $"{verb} scheme pack '{p.PackId}' v{p.Version} ({p.Name}): catalog={p.CatalogSchemeCount}, overrides={p.OverrideCount}, engine={p.EngineSchemeCount}");
            }
            return 0;
        }

        Result<bool> removeRes = catalog?.RemovePack(removePackId!)
            ?? store!.RemovePack(removePackId!, cancellationToken);
        if (!removeRes.IsSuccess)
        {
            WriteError(removeRes.Error!, asJson, stdout, stderr, includeUsage: false);
            return 1;
        }

        if (!removeRes.Value)
        {
            var notFound = DiagnosticMessage.Error(
                DiagnosticCode.IoError,
                $"Scheme pack '{removePackId}' is not installed.",
                removePackId);
            if (asJson)
            {
                stdout.WriteLine(JsonSerializer.Serialize(new
                {
                    ok = false,
                    removed = false,
                    packId = removePackId,
                    error = notFound
                }, JsonOptions));
            }
            else
            {
                stderr.WriteLine(notFound.Message);
            }
            return 1;
        }

        if (asJson)
        {
            stdout.WriteLine(JsonSerializer.Serialize(new
            {
                ok = true,
                removed = true,
                packId = removePackId
            }, JsonOptions));
        }
        else
        {
            stdout.WriteLine($"Removed scheme pack '{removePackId}'.");
        }
        return 0;
    }

    private static bool TryTakeValue(string[] args, string option, ref int index, List<string> errors, out string value)
    {
        if (index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]) || args[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            errors.Add($"{option} requires a value.");
            value = string.Empty;
            return false;
        }
        value = args[++index];
        return true;
    }

    private static void WriteError(
        DiagnosticMessage err,
        bool asJson,
        TextWriter stdout,
        TextWriter stderr,
        bool includeUsage)
    {
        if (asJson)
        {
            stdout.WriteLine(JsonSerializer.Serialize(new { ok = false, error = err }, JsonOptions));
        }
        else
        {
            stderr.WriteLine($"[{err.Code}] {err.Message}");
            if (includeUsage)
                stderr.WriteLine(UsageText);
        }
    }
}
