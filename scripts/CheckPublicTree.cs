// Run with .NET 10 at the repository root. Does not print matched secrets or edit files.
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

if (!File.Exists("GalForge.sln")) throw new InvalidOperationException("Run from the GalForge repository root.");
var paths = Git("ls-files -z --cached --others --exclude-standard").Split('\0', StringSplitOptions.RemoveEmptyEntries);
if (paths.Length == 0) throw new InvalidOperationException("No files found.");
var blocked = new Regex(
    @"(^|/)(\.env(\..*)?|settings\.json|recent\.json|schemes\.user\.json|PROJECT_STATUS\.md)$" +
    @"|(^|/)(artifacts|bin|obj|TestResults|corpus|samples-private|plugins/local)/" +
    @"|^scripts/(scheme_extra_.*\.json|catsystem2_int_probe\.py)$" +
    @"|\.(pfx|p12|key|pem|dmp|mdmp|exe|dll|pdb|user\.json|local\.md|log|trx)$",
    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
var credentials = new Regex(
    @"-----BEGIN (RSA |EC |OPENSSH |DSA )?PRIVATE KEY-----" +
    @"|\b(github_pat_[A-Za-z0-9_]{30,}|gh[pousr]_[a-zA-Z0-9]{30,}|AKIA[A-Z0-9]{16}|sk-[A-Za-z0-9_-]{32,})",
    RegexOptions.NonBacktracking);
var issues = 0;
foreach (var path in paths)
{
    var file = new FileInfo(path);
    string? issue = null;
    if (blocked.IsMatch(path) && path != ".env.example") issue = "Private or generated file";
    else if (!file.Exists) issue = "Missing working-tree file";
    else if (file.Attributes.HasFlag(FileAttributes.ReparsePoint)) issue = "Review linked file";
    else if (file.Length > 50 * 1024 * 1024) issue = "File exceeds 50 MiB";
    else if (file.Extension.ToLowerInvariant() is not (".ico" or ".png" or ".bin" or ".idx" or ".dat")
             && File.ReadLines(path).Any(line => credentials.IsMatch(line))) issue = "Possible credential";
    if (issue == null) continue;
    Console.Error.WriteLine($"{issue}: {path.ReplaceLineEndings(" ")}");
    issues++;
}
Console.WriteLine($"Checked {paths.Length} source candidates, {issues} need review.");
return issues == 0 ? 0 : 1;

static string Git(string arguments)
{
    using var git = Process.Start(new ProcessStartInfo("git", arguments)
    {
        UseShellExecute = false, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8
    }) ?? throw new InvalidOperationException("Git is required.");
    string result = git.StandardOutput.ReadToEnd();
    git.WaitForExit();
    if (git.ExitCode != 0) throw new InvalidOperationException("Could not enumerate Git files.");
    return result;
}
