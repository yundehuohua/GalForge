using System.Text.Json;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;

namespace GalForge.Engines.Modern;

/// <summary>
/// Shared helper for RPG Maker MV/MZ header validation and System.json encryptionKey resolution.
/// </summary>
public static class RpgMakerHeaderHelper
{
    public const int HeaderLength = 16;
    private static readonly byte[] RpgMvSignature = "RPGMV\0\0\0"u8.ToArray();
    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] OggMagic = "OggS"u8.ToArray();

    public static bool HasRpgMvHeader(IBinarySource source)
    {
        if (source.Length < HeaderLength + 16) return false;
        Span<byte> sig = stackalloc byte[8];
        return source.ReadAt(0, sig) == 8 && sig.SequenceEqual(RpgMvSignature);
    }

    public static async ValueTask<Result<byte[]>> ResolveKeyBytesAsync(OperationContext context, string virtualName)
    {
        if (context.Keys.TryGetValue("media.rpgmaker", "encryptionKey", out var explicitHex) &&
            TryParseHexKey16(explicitHex, out var explicitKey))
        {
            return Result<byte[]>.Ok(explicitKey);
        }

        if (context.CompanionResolver is not null)
        {
            string[] candidates = ["System.json", "data/System.json", "../data/System.json", "../../data/System.json"];
            foreach (var rel in candidates)
            {
                var open = await context.CompanionResolver.TryOpenCompanionAsync(rel, context).ConfigureAwait(false);
                if (!open.IsSuccess) continue;
                await using var sysSrc = open.Value;
                if (sysSrc.Length > 16 * 1024 * 1024) continue;
                byte[] bytes = await sysSrc.ReadAllBytesBoundedAsync(16 * 1024 * 1024, context.CancellationToken).ConfigureAwait(false);
                try
                {
                    using var doc = JsonDocument.Parse(bytes);
                    if (doc.RootElement.TryGetProperty("encryptionKey", out var kp) &&
                        kp.ValueKind == JsonValueKind.String &&
                        TryParseHexKey16(kp.GetString(), out var key))
                    {
                        return Result<byte[]>.Ok(key);
                    }
                }
                catch (JsonException)
                {
                    // Continue checking remaining candidates.
                }
            }
        }

        return Result<byte[]>.Fail(
            DiagnosticCode.KeyRequired,
            $"RPG Maker MV/MZ encryptionKey is required to decode '{virtualName}'. Provide System.json or set encryptionKey in Keys & Schemes.",
            virtualName,
            requirement: new ProtectionRequirement(
                "media.rpgmaker",
                "RPG Maker MV/MZ",
                "Standard RPG Maker MV/MZ media XORs the first 16 bytes with the 16-byte encryptionKey from data/System.json.",
                [new ProtectionParameterSpec("encryptionKey", "System.json encryptionKey", "32-character hexadecimal key from data/System.json.", IsSecret: false, FormatHint: "32 hex chars")]));
    }

    public static byte[] DecryptPayload(byte[] encryptedWithHeader, byte[] key16)
    {
        if (encryptedWithHeader.Length < HeaderLength + 16)
        {
            throw new InvalidDataException("RPG Maker encrypted payload is truncated.");
        }

        byte[] output = new byte[encryptedWithHeader.Length - HeaderLength];
        Buffer.BlockCopy(encryptedWithHeader, HeaderLength, output, 0, output.Length);
        for (int i = 0; i < 16; i++)
        {
            output[i] ^= key16[i];
        }

        return output;
    }

    public static bool LooksLikePng(ReadOnlySpan<byte> data)
        => data.Length >= PngMagic.Length && data[..PngMagic.Length].SequenceEqual(PngMagic);

    public static bool LooksLikeOgg(ReadOnlySpan<byte> data)
        => data.Length >= OggMagic.Length && data[..OggMagic.Length].SequenceEqual(OggMagic);

    public static bool LooksLikeM4a(ReadOnlySpan<byte> data)
        => data.Length >= 8 && data[4..8].SequenceEqual("ftyp"u8);

    public static bool TryParseHexKey16(string? hex, out byte[] key)
    {
        key = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(hex)) return false;
        string cleaned = hex.Trim().Replace(" ", "").Replace("-", "");
        if (cleaned.Length != 32) return false;
        try
        {
            key = Convert.FromHexString(cleaned);
            return key.Length == 16;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

/// <summary>
/// Decodes RPG Maker MV/MZ encrypted audio files (.rpgmvo/.ogg_/.rpgmvm/.m4a_) using companion System.json or explicit encryptionKey.
/// </summary>
public sealed class RpgMakerAudioDecoder : IAudioDecoder, IFormatProbeHints
{
    public string FormatId => "media.rpgmaker.audio";
    public string DisplayName => "RPG Maker MV/MZ Audio";
    public string EngineFamily => "RPG Maker MV/MZ";
    public FormatProbeHints ProbeHints => new(RequiresKnownExtension: true, MinLength: RpgMakerHeaderHelper.HeaderLength + 16);
    public IReadOnlyList<string> KnownExtensions => [".rpgmvo", ".ogg_", ".rpgmvm", ".m4a_"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        string ext = Path.GetExtension(virtualName).ToLowerInvariant();
        if (ext is not (".rpgmvo" or ".ogg_" or ".rpgmvm" or ".m4a_")) return FormatProbeResult.NoMatch(FormatId);
        if (!RpgMakerHeaderHelper.HasRpgMvHeader(source)) return FormatProbeResult.NoMatch(FormatId);
        return new FormatProbeResult(FormatId, 0.94, ["RPGMV header with audio extension"], IsProtected: true);
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        if (!RpgMakerHeaderHelper.HasRpgMvHeader(source))
        {
            return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Missing RPGMV header.", virtualName);
        }

        var keyRes = await RpgMakerHeaderHelper.ResolveKeyBytesAsync(context, virtualName).ConfigureAwait(false);
        if (!keyRes.IsSuccess) return keyRes.MapFailure<DecodedAudio>();

        byte[] raw = await source.ReadAllBytesBoundedAsync(context.Limits.MaxExtractionBytes, context.CancellationToken).ConfigureAwait(false);
        byte[] decrypted = RpgMakerHeaderHelper.DecryptPayload(raw, keyRes.Value);

        string container;
        string ext;
        if (RpgMakerHeaderHelper.LooksLikeOgg(decrypted)) { container = "ogg"; ext = ".ogg"; }
        else if (RpgMakerHeaderHelper.LooksLikeM4a(decrypted)) { container = "m4a"; ext = ".m4a"; }
        else
        {
            return Result<DecodedAudio>.Fail(
                DiagnosticCode.KeyRequired,
                "Decrypted audio header did not match OGG or M4A signature; verify encryptionKey.",
                virtualName);
        }

        return Result<DecodedAudio>.Ok(new DecodedAudio(decrypted, container, SuggestedExtension: ext));
    }
}

/// <summary>
/// Exposes RPG Maker MV/MZ encrypted image files (.rpgmvp/.png_) as virtual single-entry archives yielding decrypted PNG bytes.
/// Keeping it as an IArchiveFormat avoids duplicating PNG decoding inside Engines.Modern; Avalonia/Skia render PNG natively.
/// </summary>
public sealed class RpgMakerImageContainerFormat : IArchiveFormat, IFormatProbeHints
{
    public string FormatId => "media.rpgmaker.image";
    public string DisplayName => "RPG Maker MV/MZ Image Container";
    public string EngineFamily => "RPG Maker MV/MZ";
    public FormatProbeHints ProbeHints => new(RequiresKnownExtension: true, MinLength: RpgMakerHeaderHelper.HeaderLength + 16);
    public IReadOnlyList<string> KnownExtensions => [".rpgmvp", ".png_"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        string ext = Path.GetExtension(virtualName).ToLowerInvariant();
        if (ext is not (".rpgmvp" or ".png_")) return FormatProbeResult.NoMatch(FormatId);
        if (!RpgMakerHeaderHelper.HasRpgMvHeader(source)) return FormatProbeResult.NoMatch(FormatId);
        return new FormatProbeResult(FormatId, 0.94, ["RPGMV header with image extension"], IsProtected: true);
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        if (!RpgMakerHeaderHelper.HasRpgMvHeader(source))
        {
            return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "Missing RPGMV header.", virtualName);
        }

        var keyRes = await RpgMakerHeaderHelper.ResolveKeyBytesAsync(context, virtualName).ConfigureAwait(false);
        if (!keyRes.IsSuccess) return keyRes.MapFailure<IArchiveSession>();

        byte[] raw = await source.ReadAllBytesBoundedAsync(context.Limits.MaxDecodedImageBytes, context.CancellationToken).ConfigureAwait(false);
        byte[] decrypted = RpgMakerHeaderHelper.DecryptPayload(raw, keyRes.Value);
        if (!RpgMakerHeaderHelper.LooksLikePng(decrypted))
        {
            return Result<IArchiveSession>.Fail(
                DiagnosticCode.KeyRequired,
                "Decrypted image header did not match PNG signature; verify encryptionKey.",
                virtualName);
        }

        string outName = Path.ChangeExtension(virtualName, ".png");
        return Result<IArchiveSession>.Ok(new SinglePngSession(virtualName, outName, decrypted, source));
    }

    private sealed class SinglePngSession(string sourceName, string entryName, byte[] pngBytes, IBinarySource owner) : IArchiveSession
    {
        public string FormatId => "media.rpgmaker.image";
        public string EngineFamily => "RPG Maker MV/MZ";
        public string SourceName => sourceName;
        public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>();

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            await Task.CompletedTask;
            yield return new ArchiveEntry(
                new ArchiveEntryId(1),
                entryName,
                entryName,
                owner.Length,
                pngBytes.Length,
                ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess | ArchiveEntryCapabilities.PreviewImage,
                "image/png");
        }

        public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
            => ValueTask.FromResult(Result<IBinarySource>.Ok(new InMemorySliceSource(pngBytes)));

        public ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
            => ValueTask.FromResult(Result<Stream>.Ok(new MemoryStream(pngBytes, writable: false)));

        public ValueTask DisposeAsync() => owner.DisposeAsync();
    }
}

internal sealed class InMemorySliceSource(ReadOnlyMemory<byte> data) : IBinarySource
{
    public long Length => data.Length;

    public int ReadAt(long offset, Span<byte> destination)
    {
        if (offset < 0 || offset >= data.Length || destination.Length == 0) return 0;
        int n = (int)Math.Min(data.Length - offset, destination.Length);
        data.Span.Slice((int)offset, n).CopyTo(destination);
        return n;
    }

    public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(ReadAt(offset, destination.Span));
    }

    public IBinarySource Slice(long offset, long length)
    {
        if (offset < 0 || length < 0 || checked(offset + length) > data.Length)
            throw new ArgumentOutOfRangeException(nameof(offset));
        return new InMemorySliceSource(data.Slice((int)offset, (int)length));
    }

    public Stream OpenRead() => new MemoryStream(data.ToArray(), writable: false);
    public void Dispose() { }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
