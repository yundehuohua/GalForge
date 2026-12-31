using ZstdSharp;

namespace GalForge.Engines.Classic;

/// <summary>
/// Reads the XPCK container used by the Yuzusoft Limelight Lemonade Jam Chinese patch
/// (and compatible tools). Layout (little-endian):
///   0x00 "XPCK"; 0x04 u32 big-endian version (1); 0x08 u16 reserved; 0x0A u32 index offset.
/// At the index offset: u8 encoding (2 = Zstandard), u64 packed size, u64 unpacked size,
/// followed by the compressed index. The index is a sequence of chunks:
///   "File" + u64 chunk size, containing "info" (u32 flags, u32 unpacked size, u32 packed size,
///   u16 name length, UTF-8 name) and "segm" (16-byte records: u32 encoding, u32 offset,
///   u32 unpacked size, u32 packed size).
/// </summary>
public sealed class XpckArchiveFormat()
    : ClassicArchive("archive.xpck", "XPCK Archive", "XPCK", ".pck")
{
    private const int HeaderSize = 14;
    private const int IndexFooterSize = 17;
    private const int MaxPathChars = 4096;

    private readonly record struct Segment(uint Encoding, uint Offset, uint UnpackedSize, uint PackedSize);

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("XPCK"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < HeaderSize + IndexFooterSize || !Magic(s, "XPCK"u8)) return false;
        if (BinaryPrimitives.ReadUInt32BigEndian(s.ReadBytesAt(4, 4)) != 1) return false;
        long indexOffset = s.ReadUInt32LE(10);
        if (indexOffset < HeaderSize || indexOffset + IndexFooterSize > s.Length) return false;
        byte[] footer = s.ReadBytesAt(indexOffset, IndexFooterSize);
        if (footer[0] != 2) return false;
        ulong packed = BinaryPrimitives.ReadUInt64LittleEndian(footer.AsSpan(1));
        ulong unpacked = BinaryPrimitives.ReadUInt64LittleEndian(footer.AsSpan(9));
        if (packed != (ulong)(s.Length - indexOffset - IndexFooterSize) || packed == 0) return false;
        if (unpacked < 12 || unpacked > (ulong)limits.MaxIndexBytes) return false;
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long indexOffset = s.ReadUInt32LE(10);
        Bounds(indexOffset, IndexFooterSize, s.Length);
        byte[] footer = s.ReadBytesAt(indexOffset, IndexFooterSize);
        Require(footer[0] == 2, "Unsupported XPCK index encoding.");
        ulong packed = BinaryPrimitives.ReadUInt64LittleEndian(footer.AsSpan(1));
        ulong unpacked = BinaryPrimitives.ReadUInt64LittleEndian(footer.AsSpan(9));
        Require(packed == (ulong)(s.Length - indexOffset - IndexFooterSize),
            "XPCK index size does not match the archive footer.");
        Require(unpacked >= 12 && unpacked <= (ulong)c.Limits.MaxIndexBytes,
            "XPCK index exceeds the configured limit.");

        byte[] index = Decompress(s, indexOffset + IndexFooterSize, packed, (long)unpacked,
            c.Limits.MaxIndexBytes, c.CancellationToken);

        var items = new List<Item>();
        int pos = 0;
        long metadataBytes = 0;
        while (pos < index.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(index.Length - pos >= 12 && index.AsSpan(pos, 4).SequenceEqual("File"u8),
                "Expected an XPCK File chunk.");
            long chunkSize = BinaryPrimitives.ReadInt64LittleEndian(index.AsSpan(pos + 4));
            Require(chunkSize >= 24 && checked(pos + 12 + chunkSize) <= index.Length,
                "Invalid XPCK File chunk size.");
            int chunkEnd = (int)(pos + 12 + chunkSize);
            int p = pos + 12;
            uint flags = 0, totalUnpacked = 0, totalPacked = 0;
            string entryName = string.Empty;
            var segments = new List<Segment>();

            while (p < chunkEnd)
            {
                Require(chunkEnd - p >= 12, "Truncated XPCK sub-chunk.");
                ReadOnlySpan<byte> magic = index.AsSpan(p, 4);
                long size = BinaryPrimitives.ReadInt64LittleEndian(index.AsSpan(p + 4));
                Require(size >= 0 && p + 12 + size <= chunkEnd, "Invalid XPCK sub-chunk size.");
                int bodyStart = p + 12;
                int bodyLen = (int)size;
                if (magic.SequenceEqual("info"u8))
                {
                    Require(bodyLen >= 14, "Truncated XPCK info chunk.");
                    ReadOnlySpan<byte> body = index.AsSpan(bodyStart, bodyLen);
                    flags = U32(body, 0);
                    totalUnpacked = U32(body, 4);
                    totalPacked = U32(body, 8);
                    int nameLen = U16(body, 12);
                    Require(nameLen > 0 && 14 + nameLen <= bodyLen, "Invalid XPCK entry name length.");
                    try { entryName = Utf8.GetString(body.Slice(14, nameLen)); }
                    catch (DecoderFallbackException) { throw new InvalidDataException("Invalid XPCK entry name encoding."); }
                }
                else if (magic.SequenceEqual("segm"u8))
                {
                    Require(bodyLen > 0 && bodyLen % 16 == 0, "Invalid XPCK segment table size.");
                    for (int i = 0; i < bodyLen; i += 16)
                    {
                        segments.Add(new Segment(
                            U32(index, bodyStart + i),
                            U32(index, bodyStart + i + 4),
                            U32(index, bodyStart + i + 8),
                            U32(index, bodyStart + i + 12)));
                    }
                }
                p = bodyStart + bodyLen;
            }

            Require(p == chunkEnd, "XPCK sub-chunks did not fill the File chunk.");
            Require(entryName.Length > 0 && segments.Count > 0, "XPCK File chunk lacks info or segment data.");
            Require(flags == 0, $"Unsupported XPCK entry flags 0x{flags:X8}.");
            Require(totalUnpacked > 0 || segments.All(seg => seg.UnpackedSize == 0), "Invalid XPCK entry size.");

            ulong sumUnpacked = 0, sumPacked = 0;
            foreach (Segment seg in segments)
            {
                Require(seg.Encoding == 2, $"Unsupported XPCK segment encoding {seg.Encoding}.");
                Require(seg.Offset >= HeaderSize && seg.PackedSize > 0 &&
                        checked((ulong)seg.Offset + seg.PackedSize) <= (ulong)indexOffset,
                    "XPCK segment range is outside the data area.");
                Require(seg.UnpackedSize <= c.Limits.MaxMemoryCacheBytes,
                    "XPCK segment unpacked size exceeds the memory budget.");
                sumUnpacked += seg.UnpackedSize;
                sumPacked += seg.PackedSize;
            }
            Require(sumUnpacked == totalUnpacked && sumPacked == totalPacked,
                "XPCK segment sizes do not match the entry info.");

            string normalized = NormalizePath(entryName);
            Size(metadataBytes = checked(metadataBytes + normalized.Length * 2L), c.Limits.MaxMetadataBytes);
            Size(items.Count + 1L, c.Limits.MaxEntryCount);

            uint entryUnpacked = totalUnpacked;
            uint entryPacked = totalPacked;
            var entrySegments = segments.ToArray();
            items.Add(new Item(normalized, 0, entryPacked, entryUnpacked,
                ctx => ReadEntry(s, entrySegments, entryUnpacked, ctx)));

            pos = chunkEnd;
        }
        return items;
    }

    private static byte[] ReadEntry(IBinarySource s, Segment[] segments, uint totalUnpacked, OperationContext c)
    {
        int length = Size(totalUnpacked, c.Limits.MaxMemoryCacheBytes);
        byte[] output = new byte[length];
        int written = 0;
        foreach (Segment seg in segments)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            byte[] part = Decompress(s, seg.Offset, seg.PackedSize, seg.UnpackedSize,
                c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            if (written + part.Length > output.Length) throw new InvalidDataException("XPCK entry exceeds its declared size.");
            part.CopyTo(output, written);
            written += part.Length;
        }
        Require(written == output.Length, "XPCK entry did not produce its declared size.");
        return output;
    }

    private static byte[] Decompress(IBinarySource s, long offset, long packed, long unpacked,
        long limit, CancellationToken ct)
    {
        int length = Size(unpacked, limit);
        Require(packed > 0 && packed <= int.MaxValue);
        byte[] input = s.ReadBytesAt(offset, (int)packed);
        return Decompress(input, length, ct);
    }

    private static byte[] Decompress(IBinarySource s, long offset, ulong packed, long unpacked,
        long limit, CancellationToken ct) => Decompress(s, offset, checked((long)packed), unpacked, limit, ct);

    private static byte[] Decompress(byte[] packed, int length, CancellationToken ct)
    {
        try
        {
            using var input = new MemoryStream(packed, writable: false);
            using var zstd = new DecompressionStream(input);
            zstd.SetParameter(ZstdSharp.Unsafe.ZSTD_dParameter.ZSTD_d_windowLogMax, 30);
            byte[] output = new byte[length];
            for (int done = 0; done < length;)
            {
                ct.ThrowIfCancellationRequested();
                int read = zstd.Read(output, done, Math.Min(65536, length - done));
                if (read == 0) throw new EndOfStreamException("Truncated XPCK Zstandard data.");
                done += read;
            }
            Require(zstd.ReadByte() == -1, "XPCK Zstandard data has trailing output.");
            return output;
        }
        catch (ZstdException ex)
        {
            throw new InvalidDataException("Invalid XPCK Zstandard data.", ex);
        }
    }

    private static string NormalizePath(string raw)
    {
        Require(raw.Length > 0 && raw.Length <= MaxPathChars, "Invalid XPCK entry name.");
        string normalized = raw.Replace('\\', '/');
        Require(!normalized.StartsWith('/') && !normalized.EndsWith('/') && !Path.IsPathRooted(normalized),
            "XPCK entry path must be relative.");
        foreach (char ch in normalized)
            Require(!char.IsControl(ch) && ch != ':', "Invalid character in XPCK entry path.");
        foreach (string part in normalized.Split('/'))
            Require(part.Length > 0 && part is not ("." or ".."), "Unsafe XPCK entry path segment.");
        return normalized;
    }
}
