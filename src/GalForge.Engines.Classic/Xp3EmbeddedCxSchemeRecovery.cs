using System.Buffers.Binary;
using System.IO.Compression;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Infrastructure.IO;
using GalForge.Infrastructure.Security;

namespace GalForge.Engines.Classic;

/// <summary>
/// Recovers Cxdec parameters from a plugin DLL compressed inside a companion executable.
/// The DLL stores its parameters and indirect table as plain plugin data; its order tables
/// are converted from DLL-local opcode ids into the GARbro/CxProgram ordering.
/// </summary>
internal static class Xp3EmbeddedCxSchemeRecovery
{
    private const long MaxExecutableBytes = 64L * 1024 * 1024;
    private const int MaxInflatedBytes = 2 * 1024 * 1024;
    private const int MaxExecutables = 8;
    private const int ControlWordCount = 0x400;

    internal static ReadOnlySpan<byte> ParamsMarker => "--data--PARAMS\0"u8;
    private static ReadOnlySpan<byte> TableMarker => "TABLE\0"u8;

    private static readonly byte[] CxEvenMap = [0, 2, 3, 1, 5, 6, 7, 4];
    private static readonly byte[] CxOddMap = [2, 5, 3, 4, 1, 0];

    private readonly record struct CandidateExecutable(string ReferencePath, long Length);

    public static IXp3Transform? TryCreateTransform(string archiveName, OperationContext context)
    {
        Xp3KnownCxScheme? scheme = TryRecoverScheme(archiveName, context);
        return scheme is null ? null : Xp3CryptoScheme.CreateKnownCxDec(scheme);
    }

    internal static Xp3KnownCxScheme? TryRecoverScheme(string archiveName, OperationContext context)
    {
        CancellationToken cancellationToken = context.CancellationToken;
        try
        {
            foreach (CandidateExecutable executable in EnumerateExecutables(archiveName, context))
            {
                cancellationToken.ThrowIfCancellationRequested();
                byte[]? bytes = TryReadExecutable(executable, context);
                if (bytes is null) continue;
                Xp3KnownCxScheme? scheme = TryParseExecutable(bytes, cancellationToken);
                if (scheme is not null) return scheme;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or InvalidDataException or ArgumentException)
        {
        }
        return null;
    }

    private static List<CandidateExecutable> EnumerateExecutables(string archiveName, OperationContext context)
    {
        var result = new List<CandidateExecutable>();
        ICompanionResolver? resolver = context.CompanionResolver;
        if (resolver is not null)
        {
            foreach (string directory in new[] { "", ".." })
            {
                IReadOnlyList<string> names;
                try
                {
                    names = Task.Run(
                            async () => await resolver.ListSiblingsAsync(directory, context.CancellationToken),
                            context.CancellationToken)
                        .GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    continue;
                }
                foreach (string name in names)
                {
                    if (!IsExecutableName(name)) continue;
                    string reference = string.IsNullOrEmpty(directory) ? name : $"{directory}/{name}";
                    result.Add(new CandidateExecutable(reference, -1));
                }
            }
        }
        else if (Path.IsPathRooted(archiveName))
        {
            string? directory = Path.GetDirectoryName(archiveName);
            if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory) &&
                !SafePathValidator.IsReparsePoint(directory))
            {
                try
                {
                    foreach (string path in Directory.EnumerateFiles(directory, "*.exe"))
                    {
                        string name = Path.GetFileName(path);
                        if (!IsExecutableName(name) || SafePathValidator.IsReparsePoint(path)) continue;
                        long length;
                        try
                        {
                            length = new FileInfo(path).Length;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            continue;
                        }
                        result.Add(new CandidateExecutable(path, length));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        if (result.Count == 0) return result;
        if (result.All(item => item.Length >= 0))
            result.Sort(static (left, right) => right.Length.CompareTo(left.Length));
        return result.Take(MaxExecutables).ToList();
    }

    private static bool IsExecutableName(string name)
    {
        if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
        return !name.Contains("unins", StringComparison.OrdinalIgnoreCase) &&
               !name.Contains("setup", StringComparison.OrdinalIgnoreCase) &&
               !name.Contains("install", StringComparison.OrdinalIgnoreCase) &&
               !name.Contains("crash", StringComparison.OrdinalIgnoreCase);
    }

    private static byte[]? TryReadExecutable(CandidateExecutable executable, OperationContext context)
    {
        CancellationToken cancellationToken = context.CancellationToken;
        try
        {
            if (context.CompanionResolver is not null && Path.IsPathRooted(executable.ReferencePath))
            {
                if (SafePathValidator.IsReparsePoint(executable.ReferencePath)) return null;
                using IBinarySource source = new FileBinarySource(executable.ReferencePath);
                return TryReadBounded(source, MaxExecutableBytes, cancellationToken);
            }

            if (context.CompanionResolver is not null)
            {
                Result<IBinarySource> opened = Task.Run(
                        async () => await context.CompanionResolver.TryOpenCompanionAsync(
                            executable.ReferencePath,
                            context),
                        cancellationToken)
                    .GetAwaiter().GetResult();
                if (!opened.IsSuccess) return null;
                using IBinarySource source = opened.Value;
                return TryReadBounded(source, MaxExecutableBytes, cancellationToken);
            }

            if (SafePathValidator.IsReparsePoint(executable.ReferencePath)) return null;
            using IBinarySource fileSource = new FileBinarySource(executable.ReferencePath);
            return TryReadBounded(fileSource, MaxExecutableBytes, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or ArgumentException or InvalidDataException)
        {
            return null;
        }
    }

    private static byte[]? TryReadBounded(IBinarySource source, long maxBytes, CancellationToken cancellationToken)
    {
        if (source.Length < 64 || source.Length > maxBytes || source.Length > Array.MaxLength) return null;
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

    private static Xp3KnownCxScheme? TryParseExecutable(byte[] executable, CancellationToken cancellationToken)
    {
        ReadOnlySpan<byte> span = executable;
        for (int index = 0; index + 2 <= span.Length; index++)
        {
            if ((index & 0xFFFF) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (span[index] != 0x78) continue;
            byte second = span[index + 1];
            if (second is not (0x01 or 0x5E or 0x9C or 0xDA)) continue;
            byte[]? dll = TryInflateBounded(executable, index, MaxInflatedBytes, cancellationToken);
            if (dll is null || dll.Length < 2 || dll[0] != (byte)'M' || dll[1] != (byte)'Z') continue;
            if (TryParseDll(dll, out Xp3KnownCxScheme? scheme)) return scheme;
        }
        return null;
    }

    private static byte[]? TryInflateBounded(
        byte[] buffer,
        int offset,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        try
        {
            using var input = new MemoryStream(buffer, offset, buffer.Length - offset, writable: false);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            byte[] chunk = new byte[32 * 1024];
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read;
                try
                {
                    read = zlib.Read(chunk, 0, chunk.Length);
                }
                catch (InvalidDataException)
                {
                    break;
                }
                if (read <= 0) break;
                if (output.Length + read > maxBytes) return null;
                output.Write(chunk, 0, read);
            }
            return output.Length >= 0x100 ? output.ToArray() : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException
                                       or NotSupportedException or OverflowException)
        {
            return null;
        }
    }

    internal static bool TryParseDll(byte[] dll, out Xp3KnownCxScheme? scheme)
    {
        scheme = null;
        ReadOnlySpan<byte> span = dll;
        int paramsIndex = span.IndexOf(ParamsMarker);
        if (paramsIndex < 0) return false;
        int lengthOffset = paramsIndex + ParamsMarker.Length;
        if (lengthOffset + 2 > span.Length) return false;
        int paramsLength = BinaryPrimitives.ReadUInt16LittleEndian(span[lengthOffset..]);
        if (paramsLength < 22 || lengthOffset + 2 + paramsLength > span.Length) return false;
        ReadOnlySpan<byte> parameters = span.Slice(lengthOffset + 2, paramsLength);
        // Bit 7 selects an MT19937 generator variant that this decoder does not implement.
        if (parameters[17] != 0) return false;
        uint mask = BinaryPrimitives.ReadUInt16LittleEndian(parameters[18..]);
        uint schemeOffset = BinaryPrimitives.ReadUInt16LittleEndian(parameters[20..]);

        if (!TryConvertOrder(parameters[..8], CxEvenMap, 8, out byte[]? even) ||
            !TryConvertOrder(parameters.Slice(8, 6), CxOddMap, 6, out byte[]? odd) ||
            !TryConvertOrder(parameters.Slice(14, 3), null, 3, out byte[]? prolog))
        {
            return false;
        }
        if (even is null || odd is null || prolog is null) return false;

        int tableIndex = span.IndexOf(TableMarker);
        if (tableIndex < 0) return false;
        int tableLengthOffset = tableIndex + TableMarker.Length;
        if (tableLengthOffset + 2 > span.Length) return false;
        int tableBytes = BinaryPrimitives.ReadUInt16LittleEndian(span[tableLengthOffset..]);
        int tableStart = tableLengthOffset + 2;
        if (tableBytes < ControlWordCount * 4 || tableStart + tableBytes > span.Length) return false;

        var controlBlock = new uint[ControlWordCount];
        for (int word = 0; word < controlBlock.Length; word++)
        {
            uint raw = BinaryPrimitives.ReadUInt32LittleEndian(span[(tableStart + word * 4)..]);
            controlBlock[word] = ~raw;
        }

        scheme = new Xp3KnownCxScheme(
            $"embedded-0x{mask:x}-0x{schemeOffset:x}",
            mask,
            schemeOffset,
            prolog,
            odd,
            even,
            StartupTjsNotEncrypted: false,
            ObfuscatedIndex: false,
            ControlBlock: controlBlock,
            TpmFileName: string.Empty);
        return true;
    }

    private static bool TryConvertOrder(
        ReadOnlySpan<byte> rawOrder,
        byte[]? opcodeMap,
        int length,
        out byte[]? converted)
    {
        converted = null;
        if (rawOrder.Length != length) return false;
        Span<int> inverse = stackalloc int[length];
        inverse.Fill(-1);
        for (int index = 0; index < length; index++)
        {
            int value = rawOrder[index];
            if (value >= length || inverse[value] >= 0) return false;
            inverse[value] = index;
        }
        byte[] result = new byte[length];
        for (int selector = 0; selector < length; selector++)
        {
            int dllOpcode = inverse[selector];
            result[selector] = opcodeMap is null ? (byte)dllOpcode : opcodeMap[dllOpcode];
        }
        converted = result;
        return true;
    }
}
