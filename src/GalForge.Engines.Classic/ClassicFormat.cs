global using System.Buffers.Binary;
global using System.Text;
global using System.Text.Json;
global using GalForge.Core.Archives;
global using GalForge.Core.IO;
global using GalForge.Core.Media;
global using GalForge.Core.Operations;
global using GalForge.Core.Studio;
global using GalForge.Infrastructure.IO;
global using static GalForge.Engines.Classic.Binary;
using System.IO.Compression;

namespace GalForge.Engines.Classic;

internal sealed class FormatFailure(DiagnosticCode code, string message, ProtectionRequirement? requirement = null)
    : Exception(message)
{
    public DiagnosticCode Code => code;
    public ProtectionRequirement? Requirement => requirement;
}

internal static class Binary
{
    internal static readonly Encoding Sjis = CodePagesEncodingProvider.Instance.GetEncoding(932,
        EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;
    internal static readonly Encoding Gbk = CodePagesEncodingProvider.Instance.GetEncoding(936,
        EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;
    internal static readonly Encoding Gb18030 = CodePagesEncodingProvider.Instance.GetEncoding(54936,
        EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;
    internal static readonly Encoding Wide = new UnicodeEncoding(false, false, true);
    internal static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    internal static bool BadInput(Exception ex) => ex is EndOfStreamException or InvalidDataException
        or ArgumentException or OverflowException or IndexOutOfRangeException or FormatException or JsonException;

    internal static Result<T> Failure<T>(Exception ex, string name) => ex switch
    {
        FormatFailure f => Result<T>.Fail(f.Code, f.Message, name, requirement: f.Requirement),
        IOException when ex is not EndOfStreamException => Result<T>.Fail(DiagnosticCode.IoError, ex.Message, name),
        _ => Result<T>.Fail(DiagnosticCode.MalformedData, ex.Message, name)
    };

    internal static void Require(bool valid, string message = "Invalid field or range.")
    {
        if (!valid) throw new InvalidDataException(message);
    }

    internal static int Size(long value, long limit)
    {
        Require(value >= 0);
        if (value > limit || value > Array.MaxLength)
            throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, $"Size {value} exceeds the configured limit.");
        return (int)value;
    }

    internal static int Pixels(int w, int h, ResourceLimits limits, long used = 0)
    {
        Require(w > 0 && h > 0);
        Size(Math.Max(w, h), limits.MaxImageDimension);
        return Size(checked((long)w * h * 4), checked(limits.MaxDecodedImageBytes - used));
    }

    internal static void Bounds(long offset, long size, long end) =>
        Require(offset >= 0 && size >= 0 && checked(offset + size) <= end, "Range outside container.");

    internal static byte[] Bytes(IBinarySource s, long offset, long size, long max)
    {
        Bounds(offset, size, s.Length);
        return s.ReadBytesAt(offset, Size(size, max));
    }

    internal static byte[] Bytes(IBinarySource s, long offset, long size, long max, CancellationToken cancellation)
    {
        Bounds(offset, size, s.Length);
        cancellation.ThrowIfCancellationRequested();
        var data = new byte[Size(size, max)];
        for (int p = 0; p < data.Length;)
        {
            int read = s.ReadAt(offset + p, data.AsSpan(p, Math.Min(65536, data.Length - p)));
            cancellation.ThrowIfCancellationRequested();
            if (read == 0) throw new EndOfStreamException();
            p += read;
        }
        return data;
    }

    internal static bool Magic(IBinarySource s, ReadOnlySpan<byte> magic, long offset = 0)
    {
        if (checked(offset + magic.Length) > s.Length) return false;
        Span<byte> buffer = stackalloc byte[magic.Length];
        s.ReadExactlyAt(offset, buffer);
        return buffer.SequenceEqual(magic);
    }

    internal static string Name(ReadOnlySpan<byte> bytes)
    {
        int end = bytes.IndexOf((byte)0);
        return Sjis.GetString(end < 0 ? bytes : bytes[..end]);
    }

    internal static string NameLenient(ReadOnlySpan<byte> bytes)
    {
        int end = bytes.IndexOf((byte)0);
        ReadOnlySpan<byte> raw = end < 0 ? bytes : bytes[..end];
        if (raw.IsEmpty) return string.Empty;
        bool hasNonAscii = false;
        foreach (byte value in raw)
        {
            if (value >= 0x80) { hasNonAscii = true; break; }
        }
        if (hasNonAscii)
        {
            try
            {
                string utf8 = Utf8.GetString(raw);
                if (utf8.Any(character => character >= 0x80)) return utf8;
            }
            catch (DecoderFallbackException)
            {
                // Fall through to legacy East Asian code pages.
            }
        }

        string? best = null;
        int bestScore = int.MinValue;
        int bestPriority = -1;
        foreach ((Encoding Encoding, int Priority) candidate in new[]
                 {
                     (Sjis, 4),
                     (Gbk, 3),
                     (Gb18030, 2)
                 })
        {
            string decoded;
            try { decoded = candidate.Encoding.GetString(raw); }
            catch (DecoderFallbackException) { continue; }
            int score = 0;
            foreach (char value in decoded)
            {
                if (value < 0x20 || value == 0x7F) score -= 20;
                else if (value < 0x7F) score += 1;
                else if (value is >= '\u3040' and <= '\u30FF') score += 4;
                else if (value is >= '\u4E00' and <= '\u9FFF') score += 2;
                else if (value is >= '\uFF61' and <= '\uFF9F') score -= 3;
                else if (value is >= '\uFF01' and <= '\uFF60') score += 1;
                else if (value is >= '\u3400' and <= '\u4DBF') score += 1;
            }
            if (score > bestScore || (score == bestScore && candidate.Priority > bestPriority))
            {
                best = decoded;
                bestScore = score;
                bestPriority = candidate.Priority;
            }
        }
        return best ?? Encoding.Latin1.GetString(raw);
    }

    internal static byte[] Inflate(byte[] packed, long length, long max, bool allowTrailingPadding = false)
    {
        int size = Size(length, max);
        Require(packed.Length >= 6);
        using var z = new ZLibStream(new MemoryStream(packed, false), CompressionMode.Decompress);
        var data = new byte[size];
        z.ReadExactly(data);
        // ZLibStream validates complete RFC 1950 streams; keep strict trailer check unless caller allows trailing padding.
        Require(z.ReadByte() == -1
            && (allowTrailingPadding || BinaryPrimitives.ReadUInt32BigEndian(packed.AsSpan(^4)) == Adler(data)),
            "Invalid zlib length or checksum.");
        return data;
    }

    internal static uint Adler(ReadOnlySpan<byte> data)
    {
        uint a = 1, b = 0;
        foreach (byte v in data) { a = (a + v) % 65521; b = (b + a) % 65521; }
        return (b << 16) | a;
    }

    internal static int I32(ReadOnlySpan<byte> b, int p) => BinaryPrimitives.ReadInt32LittleEndian(b[p..]);
    internal static int U16(ReadOnlySpan<byte> b, int p) => BinaryPrimitives.ReadUInt16LittleEndian(b[p..]);
    internal static uint U32(ReadOnlySpan<byte> b, int p) => BinaryPrimitives.ReadUInt32LittleEndian(b[p..]);

    internal static void Bgra(ReadOnlySpan<byte> input, Span<byte> output, int channels)
    {
        output[0] = input[2];
        output[1] = input[1];
        output[2] = input[0];
        output[3] = channels == 4 ? input[3] : (byte)255;
    }
}

public abstract class ClassicFormat(string id, string display, string family, params string[] extensions) : IFormatProbe, IFormatProbeHints
{
    private readonly FormatProbeResult _noMatch = FormatProbeResult.NoMatch(id);
    public string FormatId => id;
    public string DisplayName => display;
    public string EngineFamily => family;
    public IReadOnlyList<string> KnownExtensions => extensions;
    public virtual FormatProbeHints ProbeHints => FormatProbeHints.None;
    protected bool Extension(string name) => KnownExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase);
    protected abstract bool Matches(string name, IBinarySource source, ResourceLimits limits);

    protected virtual bool HasProtection(string name, IBinarySource source) => false;

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length > 0 && limits.MaxProbeBytes > 0 && Matches(virtualName, source, limits))
                return new(FormatId, 0.95, [$"{DisplayName} structure"], HasProtection(virtualName, source));
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException) { }
        return _noMatch;
    }

    protected string? Key(OperationContext c, string key) =>
        c.Keys.TryGetValue(FormatId, key, out var value) || c.Keys.TryGetValue(EngineFamily, key, out value) ? value : null;

    protected Exception Protected(bool missing, params string[] keys)
        => ProtectedVariant(missing, null, keys);

    protected Exception ProtectedVariant(bool missing, string? detail, params string[] keys)
    {
        const string defaultMessage = "This variant requires matching caller-supplied key material.";
        string message = string.IsNullOrWhiteSpace(detail) ? defaultMessage : detail;
        return new FormatFailure(missing ? DiagnosticCode.KeyRequired : DiagnosticCode.ProtectedResource, message,
            new(FormatId, DisplayName, message, keys.Select(k => new ProtectionParameterSpec(k, k, message)).ToArray()));
    }
}

public abstract class ClassicImage(string id, string display, string family, params string[] extensions)
    : ClassicFormat(id, display, family, extensions), IImageDecoder
{
    protected abstract ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c);

    public async ValueTask<Result<DecodedImageSet>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid image header.");
            return Result<DecodedImageSet>.Ok(await Decode(virtualName, source, context).ConfigureAwait(false));
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        { return Failure<DecodedImageSet>(e, virtualName); }
    }
}
