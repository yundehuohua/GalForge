using System.IO.Compression;

namespace GalForge.Engines.Classic;

internal abstract class LongTailArchive(string engine, string tag, params string[] extensions)
    : ClassicArchive($"archive.{engine.ToLowerInvariant()}.{tag.ToLowerInvariant()}",
        $"{engine} {tag}", engine, extensions)
{
    protected static long Table(IBinarySource s, ResourceLimits limits, long start, int count, int stride)
    {
        Require(count > 0);
        Size(count, limits.MaxEntryCount);
        long bytes = Size((long)count * stride, limits.MaxIndexBytes);
        Bounds(start, bytes, s.Length);
        return start + bytes;
    }

    protected static string PathAt(IBinarySource s, long p, int length)
    {
        Require(length is > 0 and <= 4096);
        string path = Name(s.ReadBytesAt(p, length));
        Require(!string.IsNullOrWhiteSpace(path) && !path.Any(char.IsControl));
        return path;
    }

    protected static Item FileAt(string path, long offset, long length, long floor, long end)
    {
        Require(offset >= floor && length > 0);
        Bounds(offset, length, end);
        return new(path, offset, length);
    }

    // These containers store only the compressed size. Count tokens first
    // so malformed input cannot force an unbounded growing output stream.
    protected static byte[] ExpandLzss(IBinarySource s, long offset, long length, OperationContext c)
    {
        long max = c.Limits.MaxMemoryCacheBytes;
        var token = c.CancellationToken;
        byte[] input = Bytes(s, offset, length, max, token);
        long size = 0;
        for (int p = 0; p < input.Length;)
        {
            token.ThrowIfCancellationRequested();
            int flags = input[p++];
            Require(p < input.Length);
            for (int mask = 1; mask < 256 && p < input.Length; mask <<= 1)
            {
                if ((flags & mask) != 0)
                {
                    p++;
                    size++;
                }
                else
                {
                    Require(p + 1 < input.Length);
                    size += (input[p + 1] & 15) + 3;
                    p += 2;
                }
            }
            Size(size, Math.Min(max - length, c.Limits.MaxExtractionBytes));
        }
        return Wave2.Lzss(input, (int)size, cancellationToken: token);
    }

    protected static byte[] Zlib(IBinarySource s, long offset, long packed, long length,
        OperationContext c, long limit)
    {
        var token = c.CancellationToken;
        long max = Math.Min(limit, c.Limits.MaxMemoryCacheBytes);
        Size(checked(packed + length), max);
        byte[] input = Bytes(s, offset, packed, max, token);
        Require(input.Length >= 6);
        using var z = new ZLibStream(new MemoryStream(input, false), CompressionMode.Decompress);
        var output = new byte[Size(length, max)];
        for (int p = 0; p < output.Length;)
        {
            token.ThrowIfCancellationRequested();
            int n = Math.Min(output.Length - p, 65536);
            z.ReadExactly(output, p, n);
            p += n;
        }
        Require(z.ReadByte() < 0 && BinaryPrimitives.ReadUInt32BigEndian(input.AsSpan(^4)) == Adler(output));
        return output;
    }
}

internal static class LongTailProbe
{
    // Signatureless readers must also validate their own directory or payload.
    internal static bool Possible(IBinarySource s, ResourceLimits l, int minimum)
    {
        if (l.MaxProbeBytes < minimum || s.Length < minimum) return false;
        Span<byte> b = stackalloc byte[4];
        s.ReadExactlyAt(0, b);
        return !(b.SequenceEqual("\u007fELF"u8) || b.SequenceEqual("RIFF"u8) ||
            b.SequenceEqual("OggS"u8) || b.StartsWith("GIF"u8) || b.StartsWith("ID3"u8) ||
            b.StartsWith("MZ"u8) || b.StartsWith("BM"u8) || b.StartsWith("PK"u8) ||
            (b[0] == 0x89 && b[1..].SequenceEqual("PNG"u8)) ||
            (b[0] == 0xff && (b[1] == 0xd8 || b[1] >= 0xe0)));
    }
}
