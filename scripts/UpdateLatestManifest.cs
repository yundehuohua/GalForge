// Run with .NET 10:
// dotnet run --file scripts/UpdateLatestManifest.cs -- --version 1.2.0 --zip artifacts/release/GalForge-v1.2.0-win-x64.zip [--tag v1.2.0] [--output latest.json] [--repo yundehuohua/GalForge] [--note "..."]...
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

string? version = null;
string? zipPath = null;
string? tag = null;
string outputPath = "latest.json";
string repo = "yundehuohua/GalForge";
List<string> notes = [];

for (int i = 0; i < args.Length; i++)
{
    string arg = args[i];
    string NextValue()
    {
        if (i + 1 >= args.Length) throw new ArgumentException($"Missing value for {arg}.");
        return args[++i];
    }

    switch (arg)
    {
        case "--version": version = NextValue().Trim().TrimStart('v', 'V'); break;
        case "--zip": zipPath = NextValue(); break;
        case "--tag": tag = NextValue().Trim(); break;
        case "--output": outputPath = NextValue(); break;
        case "--repo": repo = NextValue().Trim().Trim('/'); break;
        case "--note":
            string note = NextValue().Trim();
            if (note.Length > 0) notes.Add(note);
            break;
        default:
            throw new ArgumentException($"Unknown option: {arg}");
    }
}

if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(zipPath))
{
    Console.Error.WriteLine(
        "Usage: dotnet run --file scripts/UpdateLatestManifest.cs -- --version <ver> --zip <path> [--tag v<ver>] [--output latest.json] [--repo owner/repo] [--note \"...\"]");
    return 1;
}

if (repo.Count(c => c == '/') != 1)
    throw new ArgumentException("--repo must use owner/name format.");

var zipInfo = new FileInfo(zipPath);
if (!zipInfo.Exists)
    throw new FileNotFoundException("Release zip not found.", zipInfo.FullName);

string resolvedTag = string.IsNullOrWhiteSpace(tag) ? $"v{version}" : tag;
string sha256;
using (var stream = zipInfo.OpenRead())
    sha256 = Convert.ToHexString(SHA256.HashData(stream));

using var jsonStream = new MemoryStream();
using (var writer = new Utf8JsonWriter(jsonStream, new JsonWriterOptions
{
    Indented = true,
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
}))
{
    writer.WriteStartObject();
    writer.WriteNumber("schemaVersion", 1);
    writer.WriteString("version", version);
    writer.WriteString("tag", resolvedTag);
    writer.WriteString("publishedAt", DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"));
    writer.WriteString("releasePageUrl", $"https://github.com/{repo}/releases/tag/{Uri.EscapeDataString(resolvedTag)}");
    writer.WritePropertyName("notes");
    writer.WriteStartArray();
    foreach (string note in notes)
        writer.WriteStringValue(note);
    writer.WriteEndArray();
    writer.WritePropertyName("winX64");
    writer.WriteStartObject();
    writer.WriteString("fileName", zipInfo.Name);
    writer.WriteString("downloadUrl", $"https://github.com/{repo}/releases/download/{Uri.EscapeDataString(resolvedTag)}/{Uri.EscapeDataString(zipInfo.Name)}");
    writer.WriteString("sha256", sha256);
    writer.WriteNumber("sizeBytes", zipInfo.Length);
    writer.WriteEndObject();
    writer.WriteEndObject();
}

string json = Encoding.UTF8.GetString(jsonStream.ToArray()) + "\n";

string fullOut = Path.GetFullPath(outputPath);
Directory.CreateDirectory(Path.GetDirectoryName(fullOut)!);
File.WriteAllText(fullOut, json, new UTF8Encoding(false));
Console.WriteLine($"Wrote {fullOut} for {resolvedTag} ({zipInfo.Name}, {zipInfo.Length} bytes, SHA-256 {sha256}).");
return 0;
