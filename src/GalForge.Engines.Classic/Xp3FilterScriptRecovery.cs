using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Infrastructure.IO;

namespace GalForge.Engines.Classic;

/// <summary>
/// Recovers Cxdec parameters from the xp3filter.tjs script that ships with many Chinese
/// translation patches. The script embeds the indirect table, boundary expression and the
/// three branch-order switches that build each seed's decoder program.
/// </summary>
internal static class Xp3FilterScriptRecovery
{
    private const long MaxScriptBytes = 2L * 1024 * 1024;
    private const int ControlWordCount = 0x400;
    private const int ControlByteCount = ControlWordCount * 4;

    private static readonly Regex TempBlockRegex = new(
        @"tempBlock\s*=\s*\[(.*?)\]",
        RegexOptions.Singleline | RegexOptions.CultureInvariant);
    private static readonly Regex HexByteRegex = new(
        @"0x([0-9A-Fa-f]{1,2})",
        RegexOptions.CultureInvariant);
    private static readonly Regex BoundaryRegex = new(
        @"bondary\s*=\s*\(\s*hash\s*&\s*0x([0-9A-Fa-f]+)\s*\)\s*\+\s*0x([0-9A-Fa-f]+)",
        RegexOptions.CultureInvariant);
    private static readonly Regex PrologSwitchRegex = new(
        @"switch\s*\(\s*xcode_rand\s*\(\s*\)\s*%\s*3\s*\)",
        RegexOptions.CultureInvariant);
    private static readonly Regex EvenSwitchRegex = new(
        @"switch\s*\(\s*xcode_rand\s*\(\s*\)\s*&\s*7\s*\)",
        RegexOptions.CultureInvariant);
    private static readonly Regex OddSwitchRegex = new(
        @"switch\s*\(\s*xcode_rand\s*\(\s*\)\s*%\s*6\s*\)",
        RegexOptions.CultureInvariant);
    private static readonly Regex CaseRegex = new(
        @"(?:case\s+(\d+)\s*:|default\s*:)",
        RegexOptions.CultureInvariant);

    private readonly record struct ScriptLocation(bool IsReference, string Path);

    public static IEnumerable<IXp3Transform> EnumerateCandidates(string archiveName, OperationContext context)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ScriptLocation location in EnumerateLocations(archiveName, context))
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            string key = (location.IsReference ? "ref:" : "path:") + location.Path;
            if (!seen.Add(key)) continue;
            string? text = TryReadScript(location, context);
            if (text is null) continue;
            if (TryParse(text, out Xp3KnownCxScheme? scheme) && scheme is not null)
                yield return Xp3CryptoScheme.CreateKnownCxDec(scheme);
        }
    }

    private static IEnumerable<ScriptLocation> EnumerateLocations(string archiveName, OperationContext context)
    {
        ICompanionResolver? resolver = context.CompanionResolver;
        if (resolver is not null)
        {
            foreach (string relative in EnumerateReferencePaths())
                yield return new ScriptLocation(true, relative);
            yield break;
        }

        if (!Path.IsPathRooted(archiveName)) yield break;
        string? archiveDirectory = Path.GetDirectoryName(archiveName);
        if (string.IsNullOrWhiteSpace(archiveDirectory)) yield break;
        string fullArchiveDirectory;
        try
        {
            fullArchiveDirectory = Path.GetFullPath(archiveDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            yield break;
        }

        var baseDirectories = new List<string>();
        string? current = fullArchiveDirectory;
        for (int depth = 0; depth < 3 && !string.IsNullOrEmpty(current); depth++)
        {
            baseDirectories.Add(current);
            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                break;
            current = parent;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string baseDirectory in baseDirectories)
        {
            foreach (string suffix in EnumerateDirectorySuffixes())
            {
                string directory = suffix.Length == 0
                    ? baseDirectory
                    : Path.Combine(baseDirectory, suffix.Replace('/', Path.DirectorySeparatorChar));
                if (!seen.Add(directory)) continue;
                string scriptPath = Path.Combine(directory, "xp3filter.tjs");
                if (FileExistsSafe(scriptPath))
                    yield return new ScriptLocation(false, scriptPath);
            }
        }
    }

    private static bool FileExistsSafe(string path)
    {
        try
        {
            return File.Exists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static IEnumerable<string> EnumerateReferencePaths()
    {
        yield return "xp3filter.tjs";
        yield return "补丁/解密补丁/xp3filter.tjs";
        yield return "补丁/xp3filter.tjs";
        yield return "解密补丁/xp3filter.tjs";
        yield return "../xp3filter.tjs";
        yield return "../补丁/解密补丁/xp3filter.tjs";
        yield return "../补丁/xp3filter.tjs";
        yield return "../解密补丁/xp3filter.tjs";
        yield return "../../补丁/解密补丁/xp3filter.tjs";
        yield return "../../补丁/xp3filter.tjs";
    }

    private static IEnumerable<string> EnumerateDirectorySuffixes()
    {
        yield return "";
        yield return "补丁/解密补丁";
        yield return "补丁";
        yield return "解密补丁";
    }

    private static string? TryReadScript(ScriptLocation location, OperationContext context)
    {
        CancellationToken cancellationToken = context.CancellationToken;
        try
        {
            if (location.IsReference)
            {
                ICompanionResolver? resolver = context.CompanionResolver;
                if (resolver is null) return null;
                Result<IBinarySource> opened = Task.Run(
                        async () => await resolver.TryOpenCompanionAsync(location.Path, context),
                        cancellationToken)
                    .GetAwaiter().GetResult();
                if (!opened.IsSuccess) return null;
                using IBinarySource source = opened.Value;
                byte[]? bytes = TryReadBounded(source, cancellationToken);
                return bytes is null ? null : DecodeText(bytes);
            }

            var info = new FileInfo(location.Path);
            if (!info.Exists || info.Length <= 0 || info.Length > MaxScriptBytes) return null;
            using IBinarySource fileSource = new FileBinarySource(location.Path);
            byte[]? fileBytes = TryReadBounded(fileSource, cancellationToken);
            return fileBytes is null ? null : DecodeText(fileBytes);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or ArgumentException or InvalidDataException
                                       or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static byte[]? TryReadBounded(IBinarySource source, CancellationToken cancellationToken)
    {
        if (source.Length <= 0 || source.Length > MaxScriptBytes || source.Length > Array.MaxLength) return null;
        byte[] data = new byte[(int)source.Length];
        int offset = 0;
        while (offset < data.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = source.ReadAt(offset, data.AsSpan(offset));
            if (read <= 0) return null;
            offset += read;
        }
        return data;
    }

    private static string DecodeText(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        int start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        return Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
    }

    internal static bool TryParse(string text, out Xp3KnownCxScheme? scheme)
    {
        scheme = null;
        Match block = TempBlockRegex.Match(text);
        if (!block.Success) return false;
        var bytes = new List<byte>(ControlByteCount);
        foreach (Match match in HexByteRegex.Matches(block.Groups[1].Value))
        {
            if (!byte.TryParse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte value))
                return false;
            bytes.Add(value);
            if (bytes.Count > ControlByteCount) return false;
        }
        if (bytes.Count != ControlByteCount) return false;
        var controlBlock = new uint[ControlWordCount];
        for (int word = 0; word < controlBlock.Length; word++)
        {
            int offset = word * 4;
            uint raw = (uint)(bytes[offset] |
                              bytes[offset + 1] << 8 |
                              bytes[offset + 2] << 16 |
                              bytes[offset + 3] << 24);
            controlBlock[word] = ~raw;
        }

        Match boundary = BoundaryRegex.Match(text);
        if (!boundary.Success) return false;
        if (!uint.TryParse(boundary.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint mask) ||
            !uint.TryParse(boundary.Groups[2].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint boundaryOffset))
        {
            return false;
        }

        if (!TryBuildOrder(text, "xcode_building_first_stage", PrologSwitchRegex, 3, ClassifyProlog, out byte[]? prolog) ||
            !TryBuildOrder(text, "xcode_building_stage1", OddSwitchRegex, 6, ClassifyOdd, out byte[]? odd) ||
            !TryBuildOrder(text, "xcode_building_stage0", EvenSwitchRegex, 8, ClassifyEven, out byte[]? even) ||
            prolog is null || odd is null || even is null)
        {
            return false;
        }

        scheme = new Xp3KnownCxScheme(
            $"xp3filter-0x{mask:x}-0x{boundaryOffset:x}",
            mask,
            boundaryOffset,
            prolog,
            odd,
            even,
            StartupTjsNotEncrypted: false,
            ObfuscatedIndex: false,
            ControlBlock: controlBlock,
            TpmFileName: string.Empty);
        return true;
    }

    private static bool TryBuildOrder(
        string text,
        string functionName,
        Regex switchRegex,
        int length,
        Func<string, int?> classify,
        out byte[]? order)
    {
        order = null;
        if (!TryExtractSwitchCases(text, functionName, switchRegex, out Dictionary<int, string> cases))
            return false;
        var result = new byte[length];
        var seen = new bool[length];
        foreach (var (label, body) in cases)
        {
            if (label < 0 || label >= length) return false;
            int? value = classify(body);
            if (value is null || value < 0 || value >= length || seen[label]) return false;
            result[label] = (byte)value.Value;
            seen[label] = true;
        }
        if (seen.Any(static item => !item)) return false;
        order = result;
        return true;
    }

    private static bool TryExtractSwitchCases(
        string text,
        string functionName,
        Regex switchRegex,
        out Dictionary<int, string> cases)
    {
        cases = new Dictionary<int, string>();
        Match function = Regex.Match(
            text,
            @"\bfunction\s+" + Regex.Escape(functionName) + @"\b",
            RegexOptions.CultureInvariant);
        if (!function.Success) return false;
        Match switchMatch = switchRegex.Match(text, function.Index);
        if (!switchMatch.Success) return false;
        int brace = text.IndexOf('{', switchMatch.Index + switchMatch.Length);
        if (brace < 0) return false;
        int depth = 0;
        int end = -1;
        for (int index = brace; index < text.Length; index++)
        {
            if (text[index] == '{') depth++;
            else if (text[index] == '}')
            {
                depth--;
                if (depth == 0)
                {
                    end = index;
                    break;
                }
            }
        }
        if (end <= brace) return false;

        string body = text[(brace + 1)..end];
        MatchCollection matches = CaseRegex.Matches(body);
        for (int index = 0; index < matches.Count; index++)
        {
            Match match = matches[index];
            if (!match.Groups[1].Success ||
                !int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int label))
            {
                continue;
            }
            int start = match.Index + match.Length;
            int endIndex = index + 1 < matches.Count ? matches[index + 1].Index : body.Length;
            if (endIndex < start) continue;
            cases.TryAdd(label, body[start..endIndex]);
        }
        return cases.Count > 0;
    }

    private static int? ClassifyProlog(string body)
    {
        if (Regex.IsMatch(body, @"EncryptionControlBlock\s*\[", RegexOptions.CultureInvariant)) return 2;
        if (body.Contains("xcode_op_load_arg", StringComparison.Ordinal) ||
            body.Contains("MOV EAX, EDI", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }
        if (body.Contains("xcode_rand()", StringComparison.Ordinal) ||
            Regex.IsMatch(body, @"xcode_rand\s*\(\s*\)", RegexOptions.CultureInvariant))
            return 0;
        return null;
    }

    private static int? ClassifyEven(string body)
    {
        if (body.Contains("xcode_op_interlace", StringComparison.Ordinal)) return 5;
        if (body.Contains("xcode_op_table_ECB", StringComparison.Ordinal)) return 4;
        if (body.Contains("xcode_op_xor_val", StringComparison.Ordinal)) return 6;
        if (body.Contains("xcode_op_not", StringComparison.Ordinal) ||
            body.Contains("NOT EAX", StringComparison.OrdinalIgnoreCase))
            return 0;
        if (body.Contains("xcode_op_neg", StringComparison.Ordinal) ||
            body.Contains("NEG EAX", StringComparison.OrdinalIgnoreCase))
            return 2;
        if (body.Contains("xcode_op_inc", StringComparison.Ordinal) ||
            body.Contains("INC EAX", StringComparison.OrdinalIgnoreCase))
            return 3;
        if (body.Contains("xcode_op_dec", StringComparison.Ordinal) ||
            body.Contains("DEC EAX", StringComparison.OrdinalIgnoreCase))
            return 1;
        if (body.Contains("xcode_op_add_val", StringComparison.Ordinal) ||
            body.Contains("xcode_op_sub_val", StringComparison.Ordinal))
            return 7;
        return null;
    }

    private static int? ClassifyOdd(string body)
    {
        if (body.Contains("xcode_op_neg", StringComparison.Ordinal)) return 3;
        if (body.Contains("xcode_op_sub_reg", StringComparison.Ordinal)) return 5;
        if (body.Contains("xcode_op_add_reg", StringComparison.Ordinal)) return 2;
        if (body.Contains("xcode_op_imul_reg", StringComparison.Ordinal)) return 4;
        if (body.Contains("xcode_op_shl_reg", StringComparison.Ordinal)) return 1;
        if (body.Contains("xcode_op_shr_reg", StringComparison.Ordinal)) return 0;
        return null;
    }
}
