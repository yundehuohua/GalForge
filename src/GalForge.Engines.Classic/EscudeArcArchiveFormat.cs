namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room MIT-referenced implementation of the Escu:de ESC-ARC1 / ESC-ARC2 archive formats
/// (with automatic decompression of acp\0 variable-width MSB-first LZW entries).
/// </summary>
public sealed class EscudeArcArchiveFormat()
    : ClassicArchive("archive.escude.bin", "Escu:de ESC-ARC", "Escu:de", ".bin")
{
    private const int V1HeaderSize = 16;
    private const int V1RecordSize = 0x88;
    private const int V1NameSize = 0x80;
    private const int V2HeaderSize = 20;
    private const int V2RecordSize = 12;
    private const int AcpHeaderSize = 8;
    private const int AcpCodeEof = 0x100;
    private const int AcpCodeIncBits = 0x101;
    private const int AcpCodeReset = 0x102;
    private const int AcpFirstDictCode = 0x103;
    private const int AcpInitialCodeBits = 9;
    private const int AcpMaxCodeBits = 24;
    private const int MaxEntryNameBytes = 1024;

    private static readonly Encoding Gb18030 = CodePagesEncodingProvider.Instance.GetEncoding(
        54936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("ESC-ARC"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < V1HeaderSize || !Magic(s, "ESC-ARC"u8))
            return false;

        byte version = s.ReadUInt8(7);
        return version == '1' || (version == '2' && s.Length >= V2HeaderSize);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        byte version = s.ReadUInt8(7);
        uint seed = s.ReadUInt32LE(8);
        int count = Size(s.ReadUInt32LE(12) ^ NextKey(ref seed), c.Limits.MaxEntryCount);
        Require(count > 0, "Empty Escu:de archive.");

        return version switch
        {
            (byte)'1' => ReadIndexV1(s, ref seed, count, c),
            (byte)'2' => ReadIndexV2(s, ref seed, count, c),
            _ => throw new InvalidDataException("Unsupported Escu:de ESC-ARC version.")
        };
    }

    private static List<Item> ReadIndexV1(IBinarySource s, ref uint seed, int count, OperationContext c)
    {
        long indexSize = checked((long)count * V1RecordSize);
        byte[] index = Bytes(s, V1HeaderSize, indexSize, c.Limits.MaxIndexBytes);
        DecryptDwords(index, ref seed);

        long dataStart = checked(V1HeaderSize + indexSize);
        long metadataBytes = 0;
        var items = new List<Item>(count);

        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();

            int recordPos = i * V1RecordSize;
            (string entryName, _) = DecodeCStringWithLength(
                index.AsSpan(recordPos, V1NameSize),
                ref metadataBytes,
                c.Limits.MaxMetadataBytes);
            long offset = U32(index, recordPos + V1NameSize);
            long size = U32(index, recordPos + V1NameSize + 4);
            Bounds(offset, size, s.Length);
            Require(size == 0 || offset >= dataStart, "Escu:de entry overlaps archive index.");

            items.Add(CreateItem(s, entryName, offset, size));
        }

        return items;
    }

    private static List<Item> ReadIndexV2(IBinarySource s, ref uint seed, int count, OperationContext c)
    {
        int namesSize = Size(s.ReadUInt32LE(16) ^ NextKey(ref seed), c.Limits.MaxIndexBytes);
        long indexSize = checked((long)count * V2RecordSize);
        Size(checked(indexSize + namesSize), c.Limits.MaxIndexBytes);

        byte[] index = Bytes(s, V2HeaderSize, indexSize, c.Limits.MaxIndexBytes);
        long namesBase = checked(V2HeaderSize + indexSize);
        byte[] names = Bytes(s, namesBase, namesSize, c.Limits.MaxIndexBytes);
        DecryptDwords(index, ref seed);

        long dataStart = checked(namesBase + namesSize);
        long metadataBytes = 0;
        var nameCache = new Dictionary<int, (string Name, int ByteLength)>();
        var items = new List<Item>(count);

        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();

            int recordPos = i * V2RecordSize;
            int nameOffset = I32(index, recordPos);
            Require(nameOffset >= 0 && nameOffset < names.Length, "Invalid Escu:de name table offset.");

            string entryName;
            if (nameCache.TryGetValue(nameOffset, out var cached))
            {
                ChargeMetadata(ref metadataBytes, cached.ByteLength, c.Limits.MaxMetadataBytes);
                entryName = cached.Name;
            }
            else
            {
                (entryName, int byteLen) = DecodeCStringWithLength(
                    names.AsSpan(nameOffset),
                    ref metadataBytes,
                    c.Limits.MaxMetadataBytes);
                nameCache[nameOffset] = (entryName, byteLen);
            }

            long offset = U32(index, recordPos + 4);
            long size = U32(index, recordPos + 8);
            Bounds(offset, size, s.Length);
            Require(size == 0 || offset >= dataStart, "Escu:de entry overlaps archive index.");

            items.Add(CreateItem(s, entryName, offset, size));
        }

        return items;
    }

    private static Item CreateItem(IBinarySource source, string entryName, long offset, long size)
    {
        if (size >= AcpHeaderSize)
        {
            Span<byte> header = stackalloc byte[AcpHeaderSize];
            source.ReadExactlyAt(offset, header);
            if (header[..4].SequenceEqual("acp\0"u8))
            {
                uint unpackedSize = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
                return new Item(
                    entryName,
                    offset,
                    size,
                    unpackedSize,
                    ctx => DecompressAcpEntry(source, offset, size, unpackedSize, ctx.Limits, ctx.CancellationToken),
                    new Dictionary<string, string>(1) { ["escude.compression"] = "acp-lzw" });
            }
        }

        return new Item(entryName, offset, size, size);
    }

    internal static uint NextKey(ref uint seed)
    {
        seed ^= 0x65AC9365u;
        seed ^= (((seed >> 1) ^ seed) >> 3) ^ (((seed << 1) ^ seed) << 3);
        return seed;
    }

    private static void DecryptDwords(byte[] data, ref uint seed)
    {
        for (int i = 0; i + 4 <= data.Length; i += 4)
        {
            uint decrypted = U32(data, i) ^ NextKey(ref seed);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i, 4), decrypted);
        }
    }

    private static (string Name, int ByteLength) DecodeCStringWithLength(
        ReadOnlySpan<byte> buffer,
        ref long metadataBytes,
        long maxMetadataBytes)
    {
        int scanLen = Math.Min(buffer.Length, MaxEntryNameBytes + 1);
        int end = buffer[..scanLen].IndexOf((byte)0);
        if (end < 0)
        {
            if (buffer.Length > MaxEntryNameBytes)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Escu:de entry name exceeds maximum length.");
            end = buffer.Length;
        }

        ReadOnlySpan<byte> slice = buffer[..end];
        Require(!slice.IsEmpty, "Empty Escu:de entry name.");
        ChargeMetadata(ref metadataBytes, slice.Length, maxMetadataBytes);

        string decoded;
        try
        {
            decoded = Sjis.GetString(slice);
        }
        catch (DecoderFallbackException)
        {
            decoded = Gb18030.GetString(slice);
        }

        return (decoded, slice.Length);
    }

    private static void ChargeMetadata(ref long used, long bytes, long limit)
    {
        long next = checked(used + bytes);
        if (next > limit)
            throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, $"Metadata size {next} exceeds the configured limit {limit}.");
        used = next;
    }

    private static byte[] DecompressAcpEntry(
        IBinarySource source,
        long offset,
        long packedSize,
        uint unpackedSize,
        ResourceLimits limits,
        CancellationToken cancellationToken)
    {
        int expected = Size(unpackedSize, limits.MaxExtractionBytes);
        if (expected == 0)
            return [];

        Size(packedSize, limits.MaxMemoryCacheBytes);
        Size(checked(packedSize + expected), limits.MaxMemoryCacheBytes);
        byte[] packed = Bytes(source, offset, packedSize, limits.MaxMemoryCacheBytes);
        return DecompressAcpLzw(packed, expected, cancellationToken);
    }

    private static byte[] DecompressAcpLzw(byte[] packed, int unpackedSize, CancellationToken cancellationToken)
    {
        Require(packed.Length >= AcpHeaderSize && packed.AsSpan(0, 4).SequenceEqual("acp\0"u8),
            "Invalid Escu:de acp header.");

        byte[] output = new byte[unpackedSize];
        var prefixes = new List<int>(512);
        var suffixes = new List<byte>(512);
        var firstBytes = new List<byte>(512);
        var depths = new List<int>(512);
        byte[] stack = new byte[256];

        void ResetDictionary()
        {
            prefixes.Clear();
            suffixes.Clear();
            firstBytes.Clear();
            depths.Clear();
            for (int i = 0; i < 256; i++)
            {
                prefixes.Add(-1);
                suffixes.Add((byte)i);
                firstBytes.Add((byte)i);
                depths.Add(1);
            }

            // Reserve control codes 0x100 (EOF), 0x101 (increase bit width), 0x102 (reset dictionary).
            for (int i = 256; i < AcpFirstDictCode; i++)
            {
                prefixes.Add(-1);
                suffixes.Add(0);
                firstBytes.Add(0);
                depths.Add(0);
            }
        }

        ResetDictionary();
        int codeBits = AcpInitialCodeBits;
        int prevCode = -1;
        int outPos = 0;
        int srcPos = AcpHeaderSize;
        ulong bitBuffer = 0;
        int bitCount = 0;
        int iter = 0;

        while (outPos < unpackedSize)
        {
            if ((iter++ & 0x3FFF) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            while (bitCount < codeBits && srcPos < packed.Length)
            {
                bitBuffer = (bitBuffer << 8) | packed[srcPos++];
                bitCount += 8;
            }

            if (bitCount < codeBits)
                break;

            bitCount -= codeBits;
            int code = (int)((bitBuffer >> bitCount) & ((1UL << codeBits) - 1));

            if (code == AcpCodeEof)
                break;

            if (code == AcpCodeIncBits)
            {
                codeBits++;
                Require(codeBits <= AcpMaxCodeBits, "Escu:de acp LZW bit width exceeds limit.");
                continue;
            }

            if (code == AcpCodeReset)
            {
                ResetDictionary();
                codeBits = AcpInitialCodeBits;
                prevCode = -1;
                continue;
            }

            int dictCount = prefixes.Count;
            byte entryFirst;
            int phraseLen;

            if (code < dictCount)
            {
                Require(code < 256 || code >= AcpFirstDictCode, "Invalid Escu:de acp LZW control code.");
                entryFirst = firstBytes[code];
                phraseLen = depths[code];
                Require(phraseLen > 0 && outPos + phraseLen <= unpackedSize, "Escu:de acp LZW output overflow.");

                if (stack.Length < phraseLen)
                    stack = new byte[phraseLen];

                int cur = code;
                for (int k = phraseLen - 1; k >= 0; k--)
                {
                    if ((k & 0x3FFF) == 0 && k > 0)
                        cancellationToken.ThrowIfCancellationRequested();
                    stack[k] = suffixes[cur];
                    cur = prefixes[cur];
                }

                Buffer.BlockCopy(stack, 0, output, outPos, phraseLen);
                outPos += phraseLen;
            }
            else if (code == dictCount && prevCode >= 0)
            {
                entryFirst = firstBytes[prevCode];
                phraseLen = depths[prevCode] + 1;
                Require(outPos + phraseLen <= unpackedSize, "Escu:de acp LZW output overflow.");

                if (stack.Length < phraseLen)
                    stack = new byte[phraseLen];

                stack[phraseLen - 1] = entryFirst;
                int cur = prevCode;
                for (int k = phraseLen - 2; k >= 0; k--)
                {
                    if ((k & 0x3FFF) == 0 && k > 0)
                        cancellationToken.ThrowIfCancellationRequested();
                    stack[k] = suffixes[cur];
                    cur = prefixes[cur];
                }

                Buffer.BlockCopy(stack, 0, output, outPos, phraseLen);
                outPos += phraseLen;
            }
            else
            {
                throw new InvalidDataException($"Invalid Escu:de acp LZW code {code}.");
            }

            if (prevCode >= 0 && dictCount < (1 << AcpMaxCodeBits))
            {
                prefixes.Add(prevCode);
                suffixes.Add(entryFirst);
                firstBytes.Add(firstBytes[prevCode]);
                depths.Add(depths[prevCode] + 1);
            }

            prevCode = code;
        }

        Require(outPos == unpackedSize, "Truncated Escu:de acp LZW stream.");
        return output;
    }
}
