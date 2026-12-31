using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room reader for CRIWARE <c>CPK </c> archives (<c>.cpk</c>).
/// Supports plaintext and XOR-LFSR (<c>0x655f</c>/<c>0x4115</c>) masked <c>@UTF</c> tables,
/// <c>TOC </c>, <c>ITOC</c>, <c>ETOC</c>, <c>GTOC</c> metadata packets, and <c>CRILAYLA</c> decompression.
/// </summary>
public sealed class CriwareCpkArchiveFormat()
    : ClassicArchive("archive.criware.cpk", "CRIWARE CPK", "CRIWARE", ".cpk")
{
    private const int PacketHeaderSize = 16;
    private const int CriHeaderSize = 0x10;
    private const int CriUncompressedHeaderSize = 0x100;
    private const int MaxUtfColumns = 4096;
    private static readonly int[] CrilaylaVleLengths = [2, 3, 5, 8];

    private enum UtfType : byte
    {
        UInt8 = 0,
        Int8 = 1,
        UInt16 = 2,
        Int16 = 3,
        UInt32 = 4,
        Int32 = 5,
        UInt64 = 6,
        Int64 = 7,
        Single = 8,
        Double = 9,
        String = 10,
        Data = 11
    }

    private sealed record UtfColumn(string Name, UtfType Type, byte Storage, object? Constant, int RowSlot);

    private sealed class UtfTable
    {
        public string Name { get; }
        public List<UtfColumn> Columns { get; }
        public Dictionary<string, int> ColumnIndex { get; }
        public Dictionary<string, object?> Constants { get; }
        public int RowCount { get; }
        public object?[][] Rows { get; }
        public bool WasEncrypted { get; }

        public UtfTable(
            string name,
            List<UtfColumn> columns,
            Dictionary<string, int> columnIndex,
            Dictionary<string, object?> constants,
            int rowCount,
            object?[][] rows,
            bool wasEncrypted)
        {
            Name = name;
            Columns = columns;
            ColumnIndex = columnIndex;
            Constants = constants;
            RowCount = rowCount;
            Rows = rows;
            WasEncrypted = wasEncrypted;
        }

        public bool TryGetValue(int rowIndex, string key, out object? value)
        {
            if ((uint)rowIndex < (uint)RowCount && ColumnIndex.TryGetValue(key, out int colIdx))
            {
                var col = Columns[colIdx];
                if (col.Storage == 0x50)
                {
                    value = Rows[rowIndex][col.RowSlot];
                    return true;
                }
                if (col.Storage == 0x30)
                {
                    value = Constants.TryGetValue(col.Name, out var cVal) ? cVal : col.Constant;
                    return true;
                }
                value = GetZeroValue(col.Type);
                return true;
            }
            value = null;
            return false;
        }
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("CPK "u8);

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 24 || source.Length < 24)
            return false;
        if (!Magic(source, "CPK "u8))
            return false;

        ulong packetSize = source.ReadUInt64LE(8);
        if (packetSize < 32 || packetSize > (ulong)limits.MaxIndexBytes || packetSize > (ulong)(source.Length - PacketHeaderSize))
            return false;

        Span<byte> utfMagic = stackalloc byte[4];
        source.ReadExactlyAt(PacketHeaderSize, utfMagic);
        if (utfMagic.SequenceEqual("@UTF"u8))
            return true;

        Span<byte> decrypted = stackalloc byte[4];
        DecryptUtfSpan(utfMagic, decrypted);
        return decrypted.SequenceEqual("@UTF"u8);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource source, OperationContext context)
    {
        var headerTable = ReadPacket(source, 0, "CPK "u8, context.Limits, context.CancellationToken);
        Require(headerTable.RowCount >= 1, "CPK header @UTF table is empty.");

        bool hasContent = TryGetOffset(headerTable, 0, "ContentOffset", allowZero: true, out ulong contentOffset);
        bool hasToc = TryGetOffset(headerTable, 0, "TocOffset", allowZero: false, out ulong tocOffset);
        bool hasItoc = TryGetOffset(headerTable, 0, "ItocOffset", allowZero: false, out ulong itocOffset);
        bool hasEtoc = TryGetOffset(headerTable, 0, "EtocOffset", allowZero: false, out ulong etocOffset);
        bool hasGtoc = TryGetOffset(headerTable, 0, "GtocOffset", allowZero: false, out ulong gtocOffset);
        ulong align = TryGetUInt64(headerTable, 0, "Align", out ulong rawAlign) ? rawAlign : 0;

        var items = new List<Item>();
        long metadataBytes = 0;

        if (hasToc)
        {
            Require(tocOffset <= long.MaxValue, "CPK TocOffset exceeds Int64 range.");
            var toc = ReadPacket(source, (long)tocOffset, "TOC "u8, context.Limits, context.CancellationToken);
            ulong baseOffset = ComputeTocBaseOffset(hasContent, contentOffset, tocOffset);

            for (int i = 0; i < toc.RowCount; i++)
            {
                if ((i & 255) == 0) context.CancellationToken.ThrowIfCancellationRequested();

                string dirName = GetString(toc, i, "DirName");
                if (dirName == "<NULL>") dirName = string.Empty;
                string fileName = GetString(toc, i, "FileName");
                Require(!string.IsNullOrEmpty(fileName), "CPK TOC entry has empty FileName.");

                string combined = string.IsNullOrEmpty(dirName) ? fileName : $"{dirName}/{fileName}";
                string safePath = NormalizeSafePath(combined);
                ChargeMetadata(ref metadataBytes, safePath.Length, context.Limits.MaxMetadataBytes);

                ulong relOffset = GetRequiredUInt64(toc, i, "FileOffset");
                ulong fileSizeU = GetRequiredUInt64(toc, i, "FileSize");
                ulong extractSizeU = TryGetUInt64(toc, i, "ExtractSize", out ulong es) ? es : fileSizeU;

                Require(baseOffset <= long.MaxValue && relOffset <= long.MaxValue && fileSizeU <= long.MaxValue && extractSizeU <= long.MaxValue,
                    "CPK TOC entry offset or size exceeds Int64 range.");
                long absOffset = checked((long)baseOffset + (long)relOffset);
                long fileSize = (long)fileSizeU;
                long extractSize = (long)extractSizeU;
                Bounds(absOffset, fileSize, source.Length);
                Size(items.Count + 1L, context.Limits.MaxEntryCount);

                var meta = new Dictionary<string, string>(StringComparer.Ordinal);
                if (TryGetUInt64(toc, i, "ID", out ulong idVal))
                    meta["cpk.id"] = idVal.ToString(CultureInfo.InvariantCulture);

                Func<OperationContext, byte[]>? decode = BuildDecodeDelegate(source, absOffset, fileSize, extractSize);
                items.Add(new Item(safePath, absOffset, fileSize, extractSize, decode, meta));
            }
        }
        else if (hasItoc)
        {
            Require(itocOffset <= long.MaxValue, "CPK ItocOffset exceeds Int64 range.");
            var itoc = ReadPacket(source, (long)itocOffset, "ITOC"u8, context.Limits, context.CancellationToken);
            Require(itoc.RowCount >= 1, "CPK ITOC table is empty.");

            var records = new SortedDictionary<uint, (long FileSize, long ExtractSize)>();
            ReadItocSubTable(itoc, 0, "DataL", records, context.Limits, context.CancellationToken);
            ReadItocSubTable(itoc, 0, "DataH", records, context.Limits, context.CancellationToken);
            Require(records.Count > 0, "CPK ITOC contains no entries.");

            ulong curOffset = hasContent ? contentOffset : 0x800UL;
            foreach (var (id, sizes) in records)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                Require(curOffset <= long.MaxValue, "CPK ITOC computed offset overflow.");
                long absOffset = (long)curOffset;
                Bounds(absOffset, sizes.FileSize, source.Length);

                string safePath = $"entry_{id:D5}.bin";
                Size(items.Count + 1L, context.Limits.MaxEntryCount);
                ChargeMetadata(ref metadataBytes, safePath.Length, context.Limits.MaxMetadataBytes);

                var meta = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["cpk.id"] = id.ToString(CultureInfo.InvariantCulture)
                };
                Func<OperationContext, byte[]>? decode = BuildDecodeDelegate(source, absOffset, sizes.FileSize, sizes.ExtractSize);
                items.Add(new Item(safePath, absOffset, sizes.FileSize, sizes.ExtractSize, decode, meta));

                ulong next = checked(curOffset + (ulong)sizes.FileSize);
                if (align > 1)
                {
                    ulong rem = next % align;
                    if (rem != 0)
                        next = checked(next + (align - rem));
                }
                curOffset = next;
            }
        }
        else if (hasGtoc)
        {
            Require(gtocOffset <= long.MaxValue, "CPK GtocOffset exceeds Int64 range.");
            _ = ReadPacket(source, (long)gtocOffset, "GTOC"u8, context.Limits, context.CancellationToken);
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant,
                "GTOC-only CPK archives without TOC or ITOC tables are not supported.");
        }
        else
        {
            throw new InvalidDataException("CPK archive contains no TOC, ITOC, or GTOC table.");
        }

        if (hasEtoc && etocOffset <= long.MaxValue)
        {
            var etoc = ReadPacket(source, (long)etocOffset, "ETOC"u8, context.Limits, context.CancellationToken);
            int attachCount = Math.Min(items.Count, etoc.RowCount);
            for (int i = 0; i < attachCount; i++)
            {
                if ((i & 255) == 0) context.CancellationToken.ThrowIfCancellationRequested();
                if (items[i].Metadata is Dictionary<string, string> meta)
                {
                    string localDir = GetString(etoc, i, "LocalDir");
                    if (!string.IsNullOrEmpty(localDir) && localDir != "<NULL>")
                    {
                        ChargeMetadata(ref metadataBytes, localDir.Length, context.Limits.MaxMetadataBytes);
                        meta["cpk.localDir"] = localDir;
                    }
                    if (TryGetUInt64(etoc, i, "UpdateDateTime", out ulong udt))
                        meta["cpk.updateDateTime"] = udt.ToString(CultureInfo.InvariantCulture);
                }
            }
        }

        if (hasGtoc && gtocOffset <= long.MaxValue)
        {
            // Validate GTOC packet structure cleanly when present alongside TOC/ITOC.
            _ = ReadPacket(source, (long)gtocOffset, "GTOC"u8, context.Limits, context.CancellationToken);
        }

        return items;
    }

    private static ulong ComputeTocBaseOffset(bool hasContent, ulong contentOffset, ulong tocOffset)
    {
        ulong clampedToc = tocOffset > 0x800UL ? 0x800UL : tocOffset;
        if (hasContent && contentOffset < clampedToc)
            return contentOffset;
        if (hasContent && tocOffset > contentOffset)
            return contentOffset;
        return clampedToc;
    }

    private static Func<OperationContext, byte[]>? BuildDecodeDelegate(
        IBinarySource source,
        long offset,
        long packedSize,
        long extractSize)
    {
        if (packedSize == extractSize)
            return null;

        return ctx =>
        {
            if (packedSize < CriHeaderSize + CriUncompressedHeaderSize)
                throw new FormatFailure(DiagnosticCode.UnsupportedVariant,
                    "CPK compressed entry is smaller than CRILAYLA header and uncompressed prefix.");

            long totalBudget = checked(packedSize + extractSize);
            if (totalBudget > ctx.Limits.MaxMemoryCacheBytes)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded,
                    $"CRILAYLA buffer budget {totalBudget} exceeds MaxMemoryCacheBytes ({ctx.Limits.MaxMemoryCacheBytes}).");

            byte[] packed = Bytes(source, offset, packedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
            if (!packed.AsSpan(0, 8).SequenceEqual("CRILAYLA"u8))
                throw new FormatFailure(DiagnosticCode.UnsupportedVariant,
                    "CPK entry uses unsupported compression (expected CRILAYLA).");

            return DecompressCrilayla(packed, extractSize, ctx.Limits, ctx.CancellationToken);
        };
    }

    /// <summary>
    /// Clean-room strict CRILAYLA decompressor (backward MSB-first bitstream, trailing 0x100 uncompressed header).
    /// </summary>
    internal static byte[] DecompressCrilayla(byte[] input, long expectedExtractSize, ResourceLimits limits, CancellationToken ct)
    {
        Require(input.Length >= CriHeaderSize + CriUncompressedHeaderSize, "Truncated CRILAYLA stream.");
        Require(input.AsSpan(0, 8).SequenceEqual("CRILAYLA"u8), "Invalid CRILAYLA signature.");

        uint bodyUncompressedU = U32(input, 8);
        uint headerOffsetU = U32(input, 12);
        long totalUnpacked = checked((long)bodyUncompressedU + CriUncompressedHeaderSize);
        Require(totalUnpacked == expectedExtractSize, "CRILAYLA uncompressed size does not match CPK ExtractSize.");

        long combined = checked((long)input.Length + totalUnpacked);
        if (combined > limits.MaxMemoryCacheBytes)
            throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded,
                $"CRILAYLA buffer budget {combined} exceeds MaxMemoryCacheBytes ({limits.MaxMemoryCacheBytes}).");

        long headerDataPos = checked(CriHeaderSize + (long)headerOffsetU);
        Bounds(headerDataPos, CriUncompressedHeaderSize, input.Length);

        int bodySize = Size(bodyUncompressedU, limits.MaxMemoryCacheBytes);
        byte[] output = new byte[Size(totalUnpacked, limits.MaxMemoryCacheBytes)];
        input.AsSpan((int)headerDataPos, CriUncompressedHeaderSize).CopyTo(output.AsSpan(0, CriUncompressedHeaderSize));

        int inputOffset = (int)headerDataPos - 1;
        int outputEnd = CriUncompressedHeaderSize + bodySize - 1;
        byte bitPool = 0;
        int bitsLeft = 0;
        int bytesOutput = 0;
        int iterations = 0;

        int ReadBits(int count)
        {
            int result = 0;
            int produced = 0;
            while (produced < count)
            {
                if (bitsLeft == 0)
                {
                    if (inputOffset < CriHeaderSize)
                        throw new EndOfStreamException("Truncated CRILAYLA bitstream.");
                    bitPool = input[inputOffset--];
                    bitsLeft = 8;
                }

                int take = Math.Min(bitsLeft, count - produced);
                int shift = bitsLeft - take;
                int chunk = (bitPool >> shift) & ((1 << take) - 1);
                result = (result << take) | chunk;
                bitsLeft -= take;
                produced += take;
            }
            return result;
        }

        while (bytesOutput < bodySize)
        {
            if ((iterations++ & 4095) == 0)
                ct.ThrowIfCancellationRequested();

            if (ReadBits(1) != 0)
            {
                int backOffset = outputEnd - bytesOutput + ReadBits(13) + 3;
                int matchLen = 3;
                int level = 0;
                for (; level < CrilaylaVleLengths.Length; level++)
                {
                    int lvBits = CrilaylaVleLengths[level];
                    int val = ReadBits(lvBits);
                    matchLen = checked(matchLen + val);
                    if (val != (1 << lvBits) - 1)
                        break;
                }

                if (level == CrilaylaVleLengths.Length)
                {
                    int val;
                    do
                    {
                        if ((++iterations & 4095) == 0)
                            ct.ThrowIfCancellationRequested();
                        val = ReadBits(8);
                        matchLen = checked(matchLen + val);
                    } while (val == 255);
                }

                Require(matchLen <= bodySize - bytesOutput, "CRILAYLA match overflows uncompressed output.");
                Require(backOffset >= 0 && backOffset < output.Length && backOffset - (matchLen - 1) >= 0,
                    "CRILAYLA backreference points outside output buffer.");

                for (int i = 0; i < matchLen; i++)
                {
                    if ((++iterations & 4095) == 0)
                        ct.ThrowIfCancellationRequested();
                    output[outputEnd - bytesOutput] = output[backOffset--];
                    bytesOutput++;
                }
            }
            else
            {
                output[outputEnd - bytesOutput] = (byte)ReadBits(8);
                bytesOutput++;
            }
        }

        Require(bytesOutput == bodySize, "CRILAYLA output ended prematurely.");
        return output;
    }

    private static void ReadItocSubTable(
        UtfTable itocTable,
        int rowIndex,
        string columnName,
        SortedDictionary<uint, (long FileSize, long ExtractSize)> target,
        ResourceLimits limits,
        CancellationToken ct)
    {
        if (!itocTable.TryGetValue(rowIndex, columnName, out var obj) || obj is not byte[] subBytes || subBytes.Length == 0)
            return;

        Size(subBytes.Length, limits.MaxIndexBytes);
        var subTable = ParseUtf(subBytes, limits, ct);
        for (int r = 0; r < subTable.RowCount; r++)
        {
            if ((r & 255) == 0) ct.ThrowIfCancellationRequested();
            uint id = checked((uint)GetRequiredUInt64(subTable, r, "ID"));
            long fileSize = checked((long)GetRequiredUInt64(subTable, r, "FileSize"));
            long extractSize = TryGetUInt64(subTable, r, "ExtractSize", out ulong es) ? checked((long)es) : fileSize;
            Require(fileSize >= 0 && extractSize >= 0, "Negative ITOC entry size.");
            Require(target.TryAdd(id, (fileSize, extractSize)), $"Duplicate ID {id} in CPK ITOC.");
            Size(target.Count, limits.MaxEntryCount);
        }
    }

    private static UtfTable ReadPacket(
        IBinarySource source,
        long offset,
        ReadOnlySpan<byte> expectedMagic,
        ResourceLimits limits,
        CancellationToken ct)
    {
        Bounds(offset, PacketHeaderSize, source.Length);
        byte[] pktHeader = Bytes(source, offset, PacketHeaderSize, PacketHeaderSize, ct);
        Require(pktHeader.AsSpan(0, 4).SequenceEqual(expectedMagic),
            $"Invalid CPK packet magic at offset {offset}.");

        ulong packetSizeU = BinaryPrimitives.ReadUInt64LittleEndian(pktHeader.AsSpan(8, 8));
        Require(packetSizeU <= long.MaxValue, "CPK packet size exceeds Int64 range.");
        int packetSize = Size((long)packetSizeU, limits.MaxIndexBytes);
        byte[] packet = Bytes(source, checked(offset + PacketHeaderSize), packetSize, limits.MaxIndexBytes, ct);
        return ParseUtf(packet, limits, ct);
    }

    internal static void DecryptUtfSpan(ReadOnlySpan<byte> input, Span<byte> output, CancellationToken ct = default)
    {
        ushort m = 0x655F;
        const ushort t = 0x4115;
        for (int i = 0; i < input.Length; i++)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            output[i] = (byte)(input[i] ^ (m & 0xFF));
            m = unchecked((ushort)(m * t));
        }
    }

    private static UtfTable ParseUtf(byte[] raw, ResourceLimits limits, CancellationToken ct)
    {
        Require(raw.Length >= 8, "Truncated @UTF packet.");
        bool encrypted = false;
        byte[] buf = raw;
        if (!raw.AsSpan(0, 4).SequenceEqual("@UTF"u8))
        {
            buf = new byte[raw.Length];
            DecryptUtfSpan(raw, buf, ct);
            Require(buf.AsSpan(0, 4).SequenceEqual("@UTF"u8), "Invalid @UTF table signature.");
            encrypted = true;
        }

        uint tableSizeU = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(4, 4));
        int tableSize = Size(tableSizeU, limits.MaxIndexBytes);
        Bounds(8, tableSize, buf.Length);
        var body = buf.AsSpan(8, tableSize);
        Require(body.Length >= 24, "Truncated @UTF header.");

        int rowsOffset = ReadI32BE(body, 0);
        int stringOffset = ReadI32BE(body, 4);
        int dataOffset = ReadI32BE(body, 8);
        int tableNameOffset = ReadI32BE(body, 12);
        int columnCount = BinaryPrimitives.ReadUInt16BigEndian(body.Slice(16, 2));
        int rowLength = BinaryPrimitives.ReadUInt16BigEndian(body.Slice(18, 2));
        uint rowCountU = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(20, 4));

        Require(columnCount <= MaxUtfColumns, "Too many @UTF columns.");
        Require(rowsOffset >= 24 && rowsOffset <= tableSize, "Invalid @UTF rowsOffset.");
        Require(stringOffset >= 0 && stringOffset <= tableSize, "Invalid @UTF stringOffset.");
        Require(dataOffset >= 0 && dataOffset <= tableSize, "Invalid @UTF dataOffset.");
        Require(rowCountU <= (ulong)limits.MaxEntryCount + 1UL, "CPK @UTF row count exceeds MaxEntryCount.");
        int rowCount = (int)rowCountU;
        Require(checked(rowsOffset + (long)rowCount * rowLength) <= tableSize, "@UTF rows exceed table bounds.");

        long metadataBytes = 0;
        string tableName = ReadUtfString(body, stringOffset, tableNameOffset, ref metadataBytes, limits.MaxMetadataBytes);

        int pos = 24;
        var columns = new List<UtfColumn>(columnCount);
        var columnIndex = new Dictionary<string, int>(columnCount, StringComparer.Ordinal);
        var constants = new Dictionary<string, object?>(StringComparer.Ordinal);
        int perRowCount = 0;
        for (int i = 0; i < columnCount; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            Bounds(pos, 5, rowsOffset);
            byte flag = body[pos++];
            int nameOff = ReadI32BE(body, pos);
            pos += 4;
            string colName = ReadUtfString(body, stringOffset, nameOff, ref metadataBytes, limits.MaxMetadataBytes);
            var colType = (UtfType)(flag & 0x0F);
            byte storage = (byte)(flag & 0xF0);
            Require((int)colType <= (int)UtfType.Data, $"Unsupported @UTF column type {(int)colType}.");
            Require(storage is 0x10 or 0x30 or 0x50, $"Unsupported @UTF storage flag 0x{storage:X2}.");

            object? constant = null;
            int rowSlot = -1;
            if (storage == 0x30)
            {
                constant = ReadUtfValue(body, colType, ref pos, rowsOffset, stringOffset, dataOffset, limits.MaxIndexBytes, ref metadataBytes, limits.MaxMetadataBytes);
                constants[colName] = constant;
            }
            else if (storage == 0x50)
            {
                rowSlot = perRowCount++;
            }
            columnIndex[colName] = i;
            columns.Add(new UtfColumn(colName, colType, storage, constant, rowSlot));
        }

        // Enforce checked aggregate cell budget before allocating per-row arrays.
        long cellBudget = Math.Min(limits.MaxIndexBytes, limits.MaxMemoryCacheBytes);
        if (perRowCount > 0)
        {
            long bytesPerRow = checked((long)perRowCount * 16L);
            if (rowCount > cellBudget / bytesPerRow)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded,
                    $"CPK @UTF table cell budget exceeds limit {cellBudget}.");
        }

        object?[][] rows = perRowCount == 0 || rowCount == 0 ? [] : new object?[rowCount][];
        if (perRowCount > 0)
        {
            for (int r = 0; r < rowCount; r++)
            {
                if ((r & 255) == 0) ct.ThrowIfCancellationRequested();
                int rp = checked(rowsOffset + r * rowLength);
                int rowEnd = checked(rp + rowLength);
                var rowValues = new object?[perRowCount];
                foreach (var col in columns)
                {
                    if (col.Storage == 0x50)
                    {
                        rowValues[col.RowSlot] = ReadUtfValue(
                            body, col.Type, ref rp, rowEnd, stringOffset, dataOffset,
                            limits.MaxIndexBytes, ref metadataBytes, limits.MaxMetadataBytes);
                    }
                }
                rows[r] = rowValues;
            }
        }

        return new UtfTable(tableName, columns, columnIndex, constants, rowCount, rows, encrypted);
    }

    private static object? ReadUtfValue(
        ReadOnlySpan<byte> body,
        UtfType type,
        ref int pos,
        int limitOffset,
        int stringOffset,
        int dataOffset,
        long maxDataBytes,
        ref long metadataBytes,
        long maxMetadataBytes)
    {
        switch (type)
        {
            case UtfType.UInt8:
                Bounds(pos, 1, limitOffset);
                return body[pos++];
            case UtfType.Int8:
                Bounds(pos, 1, limitOffset);
                return unchecked((sbyte)body[pos++]);
            case UtfType.UInt16:
                Bounds(pos, 2, limitOffset);
                var u16 = BinaryPrimitives.ReadUInt16BigEndian(body.Slice(pos, 2));
                pos += 2;
                return u16;
            case UtfType.Int16:
                Bounds(pos, 2, limitOffset);
                var i16 = BinaryPrimitives.ReadInt16BigEndian(body.Slice(pos, 2));
                pos += 2;
                return i16;
            case UtfType.UInt32:
                Bounds(pos, 4, limitOffset);
                var u32 = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(pos, 4));
                pos += 4;
                return u32;
            case UtfType.Int32:
                Bounds(pos, 4, limitOffset);
                var i32 = BinaryPrimitives.ReadInt32BigEndian(body.Slice(pos, 4));
                pos += 4;
                return i32;
            case UtfType.UInt64:
                Bounds(pos, 8, limitOffset);
                var u64 = BinaryPrimitives.ReadUInt64BigEndian(body.Slice(pos, 8));
                pos += 8;
                return u64;
            case UtfType.Int64:
                Bounds(pos, 8, limitOffset);
                var i64 = BinaryPrimitives.ReadInt64BigEndian(body.Slice(pos, 8));
                pos += 8;
                return i64;
            case UtfType.Single:
                Bounds(pos, 4, limitOffset);
                var f32 = BinaryPrimitives.ReadSingleBigEndian(body.Slice(pos, 4));
                pos += 4;
                return f32;
            case UtfType.Double:
                Bounds(pos, 8, limitOffset);
                var f64 = BinaryPrimitives.ReadDoubleBigEndian(body.Slice(pos, 8));
                pos += 8;
                return f64;
            case UtfType.String:
                Bounds(pos, 4, limitOffset);
                int strOff = ReadI32BE(body, pos);
                pos += 4;
                return ReadUtfString(body, stringOffset, strOff, ref metadataBytes, maxMetadataBytes);
            case UtfType.Data:
                Bounds(pos, 8, limitOffset);
                int blobOff = ReadI32BE(body, pos);
                uint blobSizeU = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(pos + 4, 4));
                pos += 8;
                int blobSize = Size(blobSizeU, maxDataBytes);
                long absBlob = checked((long)dataOffset + blobOff);
                Bounds(absBlob, blobSize, body.Length);
                long nextMeta = checked(metadataBytes + blobSize);
                if (nextMeta > maxMetadataBytes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded,
                        $"Metadata size {nextMeta} exceeds limit {maxMetadataBytes}.");
                metadataBytes = nextMeta;
                return body.Slice((int)absBlob, blobSize).ToArray();
            default:
                throw new InvalidDataException($"Unknown @UTF type {(int)type}.");
        }
    }

    private static string ReadUtfString(
        ReadOnlySpan<byte> body,
        int stringBase,
        int relOffset,
        ref long metadataBytes,
        long maxMetadataBytes)
    {
        Require(relOffset >= 0, "Negative @UTF string offset.");
        int start = checked(stringBase + relOffset);
        Require(start >= stringBase && start < body.Length, "@UTF string offset outside pool.");
        var tail = body[start..];
        int nul = tail.IndexOf((byte)0);
        Require(nul >= 0, "Unterminated @UTF string.");
        var span = tail[..nul];
        // Pre-check raw byte length before allocating decoded string, then charge exact UTF-16 bytes.
        if (checked(metadataBytes + span.Length) > maxMetadataBytes)
            throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded,
                $"Metadata size exceeds limit {maxMetadataBytes}.");
        string decoded;
        try
        {
            decoded = Utf8.GetString(span);
        }
        catch (DecoderFallbackException)
        {
            decoded = Sjis.GetString(span);
        }
        ChargeMetadata(ref metadataBytes, decoded.Length, maxMetadataBytes);
        return decoded;
    }

    private static int ReadI32BE(ReadOnlySpan<byte> span, int pos)
        => BinaryPrimitives.ReadInt32BigEndian(span.Slice(pos, 4));

    private static string GetString(UtfTable table, int rowIndex, string key)
        => table.TryGetValue(rowIndex, key, out var val) && val is string s ? s : string.Empty;

    private static object GetZeroValue(UtfType type) => type switch
    {
        UtfType.UInt8 => (byte)0,
        UtfType.Int8 => (sbyte)0,
        UtfType.UInt16 => (ushort)0,
        UtfType.Int16 => (short)0,
        UtfType.UInt32 => 0u,
        UtfType.Int32 => 0,
        UtfType.UInt64 => 0UL,
        UtfType.Int64 => 0L,
        UtfType.Single => 0f,
        UtfType.Double => 0d,
        UtfType.String => string.Empty,
        UtfType.Data => Array.Empty<byte>(),
        _ => 0u
    };

    private static bool TryGetOffset(UtfTable table, int rowIndex, string key, bool allowZero, out ulong value)
    {
        if (TryGetUInt64(table, rowIndex, key, out value) && value != ulong.MaxValue && (allowZero || value != 0))
            return true;
        value = 0;
        return false;
    }

    private static bool TryGetUInt64(UtfTable table, int rowIndex, string key, out ulong value)
    {
        if (table.TryGetValue(rowIndex, key, out var obj) && obj is not null)
        {
            switch (obj)
            {
                case byte b: value = b; return true;
                case ushort us: value = us; return true;
                case uint u: value = u; return true;
                case ulong ul: value = ul; return true;
                case sbyte sb when sb >= 0: value = (ulong)sb; return true;
                case short s when s >= 0: value = (ulong)s; return true;
                case int i when i >= 0: value = (ulong)i; return true;
                case long l when l >= 0: value = (ulong)l; return true;
            }
        }
        value = 0;
        return false;
    }

    private static ulong GetRequiredUInt64(UtfTable table, int rowIndex, string key)
    {
        Require(TryGetUInt64(table, rowIndex, key, out ulong value), $"Missing or invalid CPK @UTF numeric column '{key}'.");
        return value;
    }

    private static string NormalizeSafePath(string raw)
    {
        Require(!string.IsNullOrWhiteSpace(raw), "CPK entry path is empty.");
        foreach (char ch in raw)
            Require(!char.IsControl(ch) && ch != ':', "CPK entry path contains invalid characters.");

        string normalized = raw.Replace('\\', '/');
        Require(!normalized.StartsWith('/') && !Path.IsPathRooted(normalized), "CPK entry path must be relative.");
        string[] parts = normalized.Split('/');
        foreach (string part in parts)
            Require(part.Length > 0 && part != "." && part != "..", "CPK entry path contains invalid segment.");
        return string.Join('/', parts);
    }

    private static void ChargeMetadata(ref long used, long chars, long limit)
    {
        long next = checked(used + checked(chars * 2L));
        if (next > limit)
            throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, $"Metadata size {next} exceeds limit {limit}.");
        used = next;
    }
}
