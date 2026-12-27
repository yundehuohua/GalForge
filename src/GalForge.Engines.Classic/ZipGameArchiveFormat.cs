using System.IO.Compression;

namespace GalForge.Engines.Classic;

/// <summary>ZIP32/64, including PKZIP split disks and byte-split .zip.001 sets.</summary>
public sealed partial class ZipGameArchiveFormat() : ClassicArchive("archive.zip", "ZIP / NW.js / LÖVE", "ZIP",
    ".zip", ".nw", ".love", ".apk", ".jar", ".obb", ".pak", ".dat", ".bin", ".z01", ".001")
{
    private static readonly Encoding Gbk = CodePagesEncodingProvider.Instance.GetEncoding(
        936,
        EncoderFallback.ExceptionFallback,
        DecoderFallback.ExceptionFallback)!;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 4 || limits.MaxProbeBytes < 4) return false;
        uint magic = s.ReadUInt32LE(0);
        if (magic == 0x04034b50) return s.Length >= 30 || IsNumbered(name);
        if (magic == 0x08074b50 && (s is ZipParts || IsFirstDisk(name))) return true;
        if (s is ZipParts || !IsLastDisk(name) || limits.MaxProbeBytes < 26 || s.Length < 22) return false;
        // The last part can start in the middle of a compressed file.
        long bytes = Math.Min(limits.MaxProbeBytes - 4, limits.MaxMemoryCacheBytes);
        return bytes >= 22 && DirectoryEnd(s, limits, bytes) >= 0;
    }

    private static long DirectoryEnd(IBinarySource s, ResourceLimits limits, long maxLength = 65557)
    {
        int length = (int)Math.Min(Math.Min(65557, maxLength), s.Length);
        var tail = Bytes(s, s.Length - length, length, limits.MaxMemoryCacheBytes);
        // Search forward: a comment may itself contain a plausible empty footer.
        for (int i = 0; i <= length - 22; i++)
        {
            if (tail[i] != 0x50 || U32(tail, i) != 0x06054b50 || i + 22 + U16(tail, i + 20) != length)
                continue;
            long end = s.Length - length + i;
            if (U16(tail, i + 10) == 0 || U16(tail, i + 6) > U16(tail, i + 4)) continue;
            if (U16(tail, i + 4) == 0 &&
                (long)U32(tail, i + 16) + U32(tail, i + 12) != end &&
                (i < 20 || U32(tail, i - 20) != Locator))
                continue;
            return end;
        }
        return -1;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        var (start, length, count) = ReadDirectory(s, c.Limits);
        var index = Bytes(s, start, length, c.Limits.MaxIndexBytes, c.CancellationToken);
        int p = 0;
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(U32(index, p) == 0x02014b50);
            int flags = U16(index, p + 8), method = U16(index, p + 10);
            uint crc = U32(index, p + 16);
            long size = U32(index, p + 20), unpacked = U32(index, p + 24);
            int n = U16(index, p + 28);
            long local = U32(index, p + 42), disk = U16(index, p + 34);
            Require(n > 0);
            string path = DecodePath(index, p + 46, n, flags);
            int next = checked(p + 46 + n + U16(index, p + 30) + U16(index, p + 32));
            Require(next <= index.Length);
            if (unpacked == uint.MaxValue || size == uint.MaxValue || local == uint.MaxValue || disk == ushort.MaxValue)
                ReadExtendedFields(index.AsSpan(p + 46 + n, U16(index, p + 30)), ref unpacked, ref size, ref local, ref disk);
            local = Absolute(s, disk, local);
            Bounds(local, 30L + n, start);
            var header = s.ReadBytesAt(local, 30 + n);
            Require(U32(header, 0) == 0x04034b50 && U16(header, 6) == flags && U16(header, 8) == method &&
                U16(header, 26) == n && header.AsSpan(30).SequenceEqual(index.AsSpan(p + 46, n)));
            p = next;
            long pos = local + 30 + n + U16(header, 28);
            Bounds(pos, size, start);
            if (path.EndsWith('/') || path.EndsWith('\\')) continue;
            if ((flags & 1) != 0 || method is not (0 or 8))
            {
                yield return new(path, pos, size, unpacked, UnavailableReason:
                    (flags & 1) != 0 ? "Encrypted ZIP entry." : $"Unsupported ZIP compression {method}.");
                continue;
            }
            Require(method != 0 || size == unpacked);
            yield return new(path, pos, size, unpacked, OpenSource: ctx =>
            {
                using var part = s.Slice(pos, size);
                using var raw = new BinarySourceReadStream(part);
                using var inflater = method == 8 ? new DeflateStream(raw, CompressionMode.Decompress) : null;
                Stream input = inflater is null ? raw : inflater;
                void Copy(Stream output)
                {
                    byte[] buffer = new byte[65536];
                    uint state = uint.MaxValue;
                    for (long offset = 0; offset < unpacked;)
                    {
                        ctx.CancellationToken.ThrowIfCancellationRequested();
                        int take = (int)Math.Min(unpacked - offset, buffer.Length);
                        input.ReadExactly(buffer.AsSpan(0, take));
                        for (int j = 0; j < take; j++)
                            state = (state >> 8) ^ CrcTable[(state ^ buffer[j]) & 255];
                        output.Write(buffer, 0, take);
                        offset += take;
                    }
                    Require(input.ReadByte() == -1 && ~state == crc, "Invalid ZIP length or CRC-32.");
                }
                if (unpacked <= ctx.Limits.MaxMemoryCacheBytes && unpacked <= Array.MaxLength)
                {
                    byte[] data = new byte[(int)unpacked];
                    using var output = new MemoryStream(data, writable: true);
                    Copy(output);
                    return new MemoryBinarySource(data);
                }
                if (unpacked > ctx.Limits.MaxTempDiskBytes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "ZIP entry exceeds temporary disk budget.");
                return FileBinarySource.CreateTemporary(ctx.TempDirectory, Copy);
            });
        }
        Require(p == index.Length);
    }

    private static string DecodePath(byte[] data, int offset, int count, int flags)
    {
        bool TryDecode(Encoding encoding, out string text)
        {
            try
            {
                text = encoding.GetString(data, offset, count);
                return true;
            }
            catch (DecoderFallbackException)
            {
                text = string.Empty;
                return false;
            }
        }

        if ((flags & 2048) != 0 && TryDecode(Utf8, out string flagged))
            return flagged;

        string? best = null;
        int bestScore = int.MinValue;
        int bestPriority = -1;
        foreach ((Encoding Encoding, int Priority) candidate in new[]
                 {
                     (Utf8, 3),
                     (Sjis, 2),
                     (Gbk, 1)
                 })
        {
            if (!TryDecode(candidate.Encoding, out string decoded)) continue;
            int score = PathScore(decoded);
            if (score > bestScore || (score == bestScore && candidate.Priority > bestPriority))
            {
                best = decoded;
                bestScore = score;
                bestPriority = candidate.Priority;
            }
        }
        if (best is not null) return best;
        return Encoding.Latin1.GetString(data, offset, count);
    }

    private static int PathScore(string text)
    {
        int score = 0;
        foreach (char value in text)
        {
            if (value < 0x20 || value == 0x7F) score -= 20;
            else if (value < 0x7F) score += 1;
            else if (value is >= '\u3040' and <= '\u30FF') score += 4;
            else if (value is >= '\u4E00' and <= '\u9FFF') score += 2;
            else if (value is >= '\uFF61' and <= '\uFF9F') score -= 3;
            else if (value is >= '\uFF01' and <= '\uFF60') score += 1;
            else if (value is >= '\u3400' and <= '\u4DBF') score += 1;
        }
        return score;
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(i =>
    {
        uint value = (uint)i;
        for (int j = 0; j < 8; j++) value = (value >> 1) ^ ((value & 1) != 0 ? 0xedb88320u : 0);
        return value;
    }).ToArray();
}
