using System.IO.Compression;
using System.Runtime.InteropServices;
using Aliphaticus.KrakenDecoder;
using ZstdSharp;

namespace GalForge.Engines.Classic;

/// <summary>
/// Shared clean-room block decompression helpers for Unreal Engine PAK and IoStore containers:
/// RFC 1950 zlib, RFC 1952 gzip, raw LZ4 block, Zstandard (ZstdSharp.Port), and Oodle Kraken
/// (pure managed MIT via Aliphaticus.KrakenDecoder, with optional opt-in native oo2core fallback
/// for non-Kraken Oodle sub-codecs).
/// </summary>
internal static class UnrealCompression
{
    private const byte OodleDecoderKraken = 6;
    private const byte OodleDecoderMermaid = 10;
    private const byte OodleDecoderLeviathan = 12;
    private const byte OodleDecoderBitKnit = 4;
    private const byte OodleDecoderLzna = 5;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint OodleLzDecompressDelegate(
        ref byte compBuf,
        nint compBufSize,
        ref byte rawBuf,
        nint rawLen,
        int fuzzSafe,
        int checkCrc,
        int verbosity,
        nint decBufBase,
        nint decBufSize,
        nint fpCallback,
        nint callbackUserData,
        nint decoderMemory,
        nint decoderMemorySize,
        int threadPhase);

    public static void DecompressZlibBlock(
        byte[] packedBuffer,
        int packedLength,
        Span<byte> destination,
        string entryPath,
        int blockIndex,
        CancellationToken cancellationToken)
    {
        Require(packedLength >= 6, $"Zlib block {blockIndex} in Unreal entry '{entryPath}' is shorter than minimum RFC 1950 size.");

        using var input = new MemoryStream(packedBuffer, 0, packedLength, writable: false);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);

        byte[] scratch = new byte[Math.Min(65536, Math.Max(1, destination.Length))];
        int copied = 0;
        while (copied < destination.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int toRead = Math.Min(scratch.Length, destination.Length - copied);
            int read = zlib.Read(scratch, 0, toRead);
            if (read <= 0)
                throw new InvalidDataException($"Truncated zlib block {blockIndex} in Unreal entry '{entryPath}'.");
            scratch.AsSpan(0, read).CopyTo(destination.Slice(copied, read));
            copied += read;
        }

        Require(
            zlib.ReadByte() == -1,
            $"Zlib block {blockIndex} in Unreal entry '{entryPath}' expands beyond expected size {destination.Length}.");

        uint expectedAdler = BinaryPrimitives.ReadUInt32BigEndian(packedBuffer.AsSpan(packedLength - 4, 4));
        Require(
            Adler(destination) == expectedAdler,
            $"Zlib block {blockIndex} Adler-32 checksum or trailer mismatch in Unreal entry '{entryPath}'.");
    }

    public static void DecompressGzipBlock(
        byte[] packedBuffer,
        int packedLength,
        Span<byte> destination,
        string entryPath,
        int blockIndex,
        CancellationToken cancellationToken)
    {
        Require(packedLength >= 18, $"Gzip block {blockIndex} in Unreal entry '{entryPath}' is shorter than minimum RFC 1952 size.");

        using var input = new MemoryStream(packedBuffer, 0, packedLength, writable: false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);

        byte[] scratch = new byte[Math.Min(65536, Math.Max(1, destination.Length))];
        int copied = 0;
        while (copied < destination.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int toRead = Math.Min(scratch.Length, destination.Length - copied);
            int read = gzip.Read(scratch, 0, toRead);
            if (read <= 0)
                throw new InvalidDataException($"Truncated gzip block {blockIndex} in Unreal entry '{entryPath}'.");
            scratch.AsSpan(0, read).CopyTo(destination.Slice(copied, read));
            copied += read;
        }

        Require(
            gzip.ReadByte() == -1,
            $"Gzip block {blockIndex} in Unreal entry '{entryPath}' expands beyond expected size {destination.Length}.");
    }

    public static void DecompressZstdBlock(
        byte[] packedBuffer,
        int packedLength,
        Span<byte> destination,
        string entryPath,
        int blockIndex,
        CancellationToken cancellationToken)
    {
        Require(packedLength >= 4, $"Zstd block {blockIndex} in Unreal entry '{entryPath}' is truncated.");
        try
        {
            using var input = new MemoryStream(packedBuffer, 0, packedLength, writable: false);
            using var zstd = new DecompressionStream(input);
            byte[] scratch = new byte[Math.Min(65536, Math.Max(1, destination.Length))];
            int copied = 0;
            while (copied < destination.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int toRead = Math.Min(scratch.Length, destination.Length - copied);
                int read = zstd.Read(scratch, 0, toRead);
                if (read <= 0)
                    throw new InvalidDataException($"Truncated zstd block {blockIndex} in Unreal entry '{entryPath}'.");
                scratch.AsSpan(0, read).CopyTo(destination.Slice(copied, read));
                copied += read;
            }

            Require(
                zstd.ReadByte() == -1,
                $"Zstd block {blockIndex} in Unreal entry '{entryPath}' expands beyond expected size {destination.Length}.");
        }
        catch (ZstdException ex)
        {
            throw new InvalidDataException($"Zstd block {blockIndex} decode failed in Unreal entry '{entryPath}': {ex.Message}", ex);
        }
    }

    public static void DecompressLz4Block(
        ReadOnlySpan<byte> src,
        Span<byte> dst,
        string entryPath,
        int blockIndex,
        CancellationToken cancellationToken)
    {
        if (dst.Length == 0)
        {
            Require(src.Length == 0, $"Non-empty LZ4 block {blockIndex} for zero-length output in '{entryPath}'.");
            return;
        }

        Require(src.Length > 0, $"Empty LZ4 block {blockIndex} in Unreal entry '{entryPath}'.");

        int srcPos = 0;
        int dstPos = 0;
        int sequences = 0;
        bool endedOnLiterals = false;

        while (srcPos < src.Length)
        {
            if ((++sequences & 4095) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            byte token = src[srcPos++];
            int literalLength = token >> 4;
            int remainingDst = dst.Length - dstPos;
            Require(literalLength <= remainingDst, $"LZ4 literal length exceeds output block {blockIndex} in '{entryPath}'.");

            if (literalLength == 15)
            {
                byte add;
                do
                {
                    Require(srcPos < src.Length, $"Truncated LZ4 literal length in block {blockIndex} of '{entryPath}'.");
                    add = src[srcPos++];
                    Require(add <= remainingDst - literalLength, $"LZ4 literal length exceeds output block {blockIndex} in '{entryPath}'.");
                    literalLength += add;
                } while (add == 255);
            }

            Require(literalLength <= src.Length - srcPos, $"Truncated LZ4 literals in block {blockIndex} of '{entryPath}'.");
            if (literalLength > 0)
            {
                src.Slice(srcPos, literalLength).CopyTo(dst.Slice(dstPos, literalLength));
                srcPos += literalLength;
                dstPos += literalLength;
            }

            if (srcPos == src.Length)
            {
                endedOnLiterals = true;
                break;
            }

            Require(src.Length - srcPos >= 2, $"Truncated LZ4 match offset in block {blockIndex} of '{entryPath}'.");
            int offset = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(srcPos, 2));
            srcPos += 2;
            Require(offset > 0 && offset <= dstPos, $"Invalid LZ4 match offset {offset} in block {blockIndex} of '{entryPath}'.");

            int matchLength = (token & 0x0F) + 4;
            remainingDst = dst.Length - dstPos;
            Require(matchLength <= remainingDst, $"LZ4 match length exceeds output block {blockIndex} in '{entryPath}'.");

            if ((token & 0x0F) == 15)
            {
                byte add;
                do
                {
                    Require(srcPos < src.Length, $"Truncated LZ4 match length in block {blockIndex} of '{entryPath}'.");
                    add = src[srcPos++];
                    Require(add <= remainingDst - matchLength, $"LZ4 match length exceeds output block {blockIndex} in '{entryPath}'.");
                    matchLength += add;
                } while (add == 255);
            }

            int matchPos = dstPos - offset;
            if (offset >= matchLength)
            {
                dst.Slice(matchPos, matchLength).CopyTo(dst.Slice(dstPos, matchLength));
                dstPos += matchLength;
            }
            else
            {
                for (int m = 0; m < matchLength; m++)
                    dst[dstPos++] = dst[matchPos + m];
            }
        }

        Require(endedOnLiterals, $"LZ4 block {blockIndex} in '{entryPath}' did not terminate on a literal sequence.");
        Require(srcPos == src.Length && dstPos == dst.Length, $"LZ4 block {blockIndex} decompressed size mismatch in '{entryPath}'.");
    }

    public static void DecompressOodleBlock(
        ReadOnlySpan<byte> src,
        Span<byte> dst,
        string entryPath,
        int blockIndex,
        OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();

        if (dst.Length == 0)
        {
            Require(src.Length == 0, $"Non-empty Oodle block {blockIndex} for zero-length output in '{entryPath}'.");
            return;
        }

        Require(src.Length >= 2, $"Truncated Oodle block {blockIndex} header in Unreal entry '{entryPath}'.");

        // Oodle chunk header: low nibble of byte 0 is 0x0C; byte 1 low 7 bits is decoder type.
        byte b0 = src[0];
        byte decoderType = (byte)(src[1] & 0x7F);

        if ((b0 & 0x0F) == 0x0C && decoderType == OodleDecoderKraken)
        {
            try
            {
                var kraken = new ManagedKrakenDecoder();
                byte[] decoded = kraken.Decompress(src, dst.Length);
                Require(decoded.Length == dst.Length, $"Oodle Kraken block {blockIndex} decompressed size mismatch in '{entryPath}'.");
                decoded.CopyTo(dst);
                return;
            }
            catch (Exception ex) when (ex is not FormatFailure and not OperationCanceledException)
            {
                throw new InvalidDataException($"Oodle Kraken block {blockIndex} decode failed in Unreal entry '{entryPath}': {ex.Message}", ex);
            }
        }

        // Uncompressed Oodle chunk fallback for non-Kraken codecs (bit 6 = 0x40 indicates raw uncompressed chunk).
        if ((b0 & 0x0F) == 0x0C && (b0 & 0x40) != 0 && src.Length == dst.Length + 2)
        {
            src[2..].CopyTo(dst);
            return;
        }

        // Optional explicit process-level environment variable for non-Kraken Oodle codecs
        // (Mermaid/Selkie/Leviathan/LZNA/BitKnit). Intentionally NEVER read from imported scheme JSON.
        string? dllPath = ResolveExplicitNativeOodleDll();
        if (dllPath is not null)
        {
            DecompressViaNativeOodle(dllPath, src, dst, entryPath, blockIndex);
            return;
        }

        string codecName = decoderType switch
        {
            OodleDecoderMermaid => "Mermaid/Selkie",
            OodleDecoderLeviathan => "Leviathan",
            OodleDecoderBitKnit => "BitKnit",
            OodleDecoderLzna => "LZNA",
            _ => $"type {decoderType}"
        };

        throw new FormatFailure(
            DiagnosticCode.UnsupportedVariant,
            $"Unreal Oodle 块 {blockIndex}（'{entryPath}'）使用 {codecName} 子算法；内置纯托管解码器支持 Oodle Kraken，其余子算法仅支持用户在本机通过绝对路径环境变量 GALFORGE_OODLE_DLL 显式指定自备 oo2core 动态库。");
    }

    private static string? ResolveExplicitNativeOodleDll()
    {
        string? raw = Environment.GetEnvironmentVariable("GALFORGE_OODLE_DLL");
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        string trimmed = raw.Trim();
        if (!Path.IsPathFullyQualified(trimmed))
        {
            throw new FormatFailure(
                DiagnosticCode.UnsupportedVariant,
                "环境变量 GALFORGE_OODLE_DLL 必须为本机绝对路径，拒绝加载相对路径动态库。");
        }

        string canonical = Path.GetFullPath(trimmed);
        if (!File.Exists(canonical))
        {
            throw new FormatFailure(
                DiagnosticCode.UnsupportedVariant,
                $"环境变量 GALFORGE_OODLE_DLL 指向的动态库不存在：{canonical}");
        }

        return canonical;
    }

    private static void DecompressViaNativeOodle(
        string dllPath,
        ReadOnlySpan<byte> src,
        Span<byte> dst,
        string entryPath,
        int blockIndex)
    {
        nint handle;
        try
        {
            handle = NativeLibrary.Load(dllPath, typeof(UnrealCompression).Assembly, DllImportSearchPath.SafeDirectories);
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or IOException or UnauthorizedAccessException)
        {
            throw new FormatFailure(
                DiagnosticCode.UnsupportedVariant,
                $"无法加载 GALFORGE_OODLE_DLL 指定的动态库（'{dllPath}'）：{ex.Message}");
        }

        try
        {
            if (!NativeLibrary.TryGetExport(handle, "OodleLZ_Decompress", out nint export))
            {
                throw new FormatFailure(
                    DiagnosticCode.UnsupportedVariant,
                    $"GALFORGE_OODLE_DLL 指定的动态库未导出 OodleLZ_Decompress：{dllPath}");
            }

            var fn = Marshal.GetDelegateForFunctionPointer<OodleLzDecompressDelegate>(export);
            byte[] srcCopy = src.ToArray();
            byte[] dstCopy = new byte[dst.Length];
            nint result = fn(
                ref srcCopy[0],
                srcCopy.Length,
                ref dstCopy[0],
                dstCopy.Length,
                fuzzSafe: 1,
                checkCrc: 0,
                verbosity: 0,
                decBufBase: 0,
                decBufSize: 0,
                fpCallback: 0,
                callbackUserData: 0,
                decoderMemory: 0,
                decoderMemorySize: 0,
                threadPhase: 0);
            Require(result == dst.Length, $"Native OodleLZ_Decompress returned {result} instead of {dst.Length} for block {blockIndex} in '{entryPath}'.");
            dstCopy.CopyTo(dst);
        }
        finally
        {
            NativeLibrary.Free(handle);
        }
    }
}
