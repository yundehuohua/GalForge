using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GalForge.Core.Catalog;
using GalForge.Core.Operations;

namespace GalForge.Application;

public sealed record RuntimeKeySaveOutcome(UserKeyOverride Override, bool HasManualConfigConflict);

public static class RuntimeKeyPersistence
{
    public static async ValueTask<Result<RuntimeKeySaveOutcome>> SaveAsync(
        ISchemeCatalog catalog,
        RuntimeKeyExtractionRequest request,
        RuntimeKeyCandidate candidate,
        bool requireStrongVerification = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(candidate);

        if (requireStrongVerification && !candidate.IsStronglyVerified)
        {
            return Result<RuntimeKeySaveOutcome>.Fail(
                DiagnosticCode.VerificationRequired,
                $"未达到自动保存标准：需要强校验通过（置信度 ≥ {RuntimeKeyCandidate.StrongVerificationThreshold:P0}）。");
        }

        string folder = GameFolderName.FromPath(request.GameFolder) ?? string.Empty;
        try
        {
            var existing = catalog.UserOverrides.FirstOrDefault(item =>
                item.ExactFolderMatch &&
                string.Equals(item.EngineId, request.FormatId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.MatchGameFolder ?? string.Empty, folder, StringComparison.OrdinalIgnoreCase));

            var parameters = existing?.Parameters is { } existingParameters
                ? new Dictionary<string, string>(existingParameters, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string keyName = request.FormatId.Equals("archive.xp3", StringComparison.OrdinalIgnoreCase) &&
                             candidate.Value.TrimStart().StartsWith('{')
                ? "xp3_cxdec_scheme"
                : request.KeyName;
            parameters[keyName] = candidate.Value;

            string id = existing?.Id ?? BuildAutoId(request.FormatId, folder);
            string label = string.IsNullOrEmpty(folder)
                ? request.EngineFamily
                : $"{folder} · {request.EngineFamily}";
            var keyOverride = new UserKeyOverride(
                id,
                label,
                request.FormatId,
                string.IsNullOrEmpty(folder) ? null : folder,
                parameters,
                ExactFolderMatch: !string.IsNullOrEmpty(folder));

            await catalog.SaveUserOverrideAsync(keyOverride, cancellationToken).ConfigureAwait(false);

            bool conflict = catalog.UserOverrides.Any(item =>
                !item.ExactFolderMatch &&
                string.Equals(item.EngineId, request.FormatId, StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrWhiteSpace(item.MatchGameFolder) ||
                 folder.Contains(item.MatchGameFolder.Trim(), StringComparison.OrdinalIgnoreCase)) &&
                item.Parameters is not null &&
                item.Parameters.ContainsKey(keyName));

            return Result<RuntimeKeySaveOutcome>.Ok(new RuntimeKeySaveOutcome(keyOverride, conflict));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or JsonException or NotSupportedException)
        {
            return Result<RuntimeKeySaveOutcome>.Fail(
                DiagnosticCode.IoError,
                $"保存密钥配置失败：{ex.Message}");
        }
    }

    private static string BuildAutoId(string formatId, string folder)
    {
        string input = $"{formatId.Trim().ToLowerInvariant()}|{folder.Trim().ToLowerInvariant()}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return "auto-" + Convert.ToHexString(hash.AsSpan(0, 6)).ToLowerInvariant();
    }
}
