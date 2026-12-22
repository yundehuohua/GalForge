using System.Text.Json;
using GalForge.Core.Operations;
using GalForge.Infrastructure.Security;

namespace GalForge.Application;

public sealed record DiscoveredPlaintextKey(
    string SourceFilePath,
    string RelativePath,
    string EngineFamily,
    string EngineId,
    string KeyName,
    string KeyValue,
    string Label,
    string? MatchGameFolder);

/// <summary>
/// Safely detects plaintext key configuration files stored inside an opened game folder
/// (currently RPG Maker MV/MZ data/System.json and www/data/System.json).
/// Never launches executables, hooks processes, or reads process memory.
/// </summary>
public static class PlaintextConfigKeyDetector
{
    private const long MaxConfigBytes = 2L * 1024 * 1024;
    private static readonly string[] RpgMakerCandidates = ["data/System.json", "www/data/System.json"];

    public static DiscoveredPlaintextKey? TryScanGameFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var rootCheck = SafePathValidator.ValidateRootPath(path);
        if (!rootCheck.IsSuccess || !Directory.Exists(rootCheck.Value)) return null;

        string root = rootCheck.Value;
        foreach (string rel in RpgMakerCandidates)
        {
            var resolved = SafePathValidator.ResolveSafeFullPath(root, rel);
            if (!resolved.IsSuccess || !File.Exists(resolved.Value)) continue;

            var parsed = TryReadSystemJsonFile(resolved.Value, root);
            if (parsed.IsSuccess)
            {
                return parsed.Value;
            }
        }

        return null;
    }

    public static Result<DiscoveredPlaintextKey> TryReadSystemJsonFile(string filePath, string? gameFolderPath = null)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return Result<DiscoveredPlaintextKey>.Fail(DiagnosticCode.IoError, $"配置文件不存在: {filePath}", filePath);
        }

        var readRes = StudioSessionManager.ReadFileBounded(filePath, MaxConfigBytes);
        if (!readRes.IsSuccess)
        {
            return readRes.MapFailure<DiscoveredPlaintextKey>();
        }

        try
        {
            using var doc = JsonDocument.Parse(readRes.Value);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("encryptionKey", out var keyEl) ||
                keyEl.ValueKind != JsonValueKind.String)
            {
                return Result<DiscoveredPlaintextKey>.Fail(
                    DiagnosticCode.MalformedData,
                    "System.json 中未包含有效的 encryptionKey 字符串字段。",
                    filePath);
            }

            string rawKey = keyEl.GetString()?.Trim() ?? string.Empty;
            if (rawKey.Length != 32 || !rawKey.All(Uri.IsHexDigit))
            {
                return Result<DiscoveredPlaintextKey>.Fail(
                    DiagnosticCode.MalformedData,
                    "System.json 中的 encryptionKey 不是有效的 32 位十六进制字符串。",
                    filePath);
            }

            string fullFile = Path.GetFullPath(filePath);
            string? folder = DeriveGameFolderName(fullFile, gameFolderPath);
            string relPath = !string.IsNullOrWhiteSpace(gameFolderPath)
                ? Path.GetRelativePath(Path.GetFullPath(gameFolderPath), fullFile).Replace('\\', '/')
                : Path.GetFileName(fullFile);
            string label = string.IsNullOrWhiteSpace(folder)
                ? "RPG Maker MV/MZ (System.json)"
                : $"{folder} · RPG Maker MV/MZ";

            return Result<DiscoveredPlaintextKey>.Ok(new DiscoveredPlaintextKey(
                fullFile,
                relPath,
                "RPG Maker MV/MZ",
                "media.rpgmaker",
                "encryptionKey",
                rawKey,
                label,
                folder));
        }
        catch (JsonException ex)
        {
            return Result<DiscoveredPlaintextKey>.Fail(DiagnosticCode.MalformedData, $"System.json 解析失败: {ex.Message}", filePath);
        }
    }

    private static string? DeriveGameFolderName(string fullSystemJsonPath, string? gameFolderPath)
    {
        if (!string.IsNullOrWhiteSpace(gameFolderPath))
        {
            string name = Path.GetFileName(Path.GetFullPath(gameFolderPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }

        var dir = new DirectoryInfo(Path.GetDirectoryName(fullSystemJsonPath) ?? string.Empty);
        if (dir.Name.Equals("data", StringComparison.OrdinalIgnoreCase) && dir.Parent is { } parent)
        {
            if (parent.Name.Equals("www", StringComparison.OrdinalIgnoreCase) && parent.Parent is { } grandParent)
            {
                return grandParent.Name;
            }
            return parent.Name;
        }

        return null;
    }
}
