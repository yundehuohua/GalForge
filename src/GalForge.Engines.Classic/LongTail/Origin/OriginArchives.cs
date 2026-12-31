// Format references (MIT): GARbro-Mod ArcFormats/Origin/ArcDAT.cs & ArcGAF.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class OriginHedDatArchive()
    : ClassicFormat("archive.origin.heddat", "origin HED/DAT", "Origin", ".dat", ".hed"), IArchiveFormat
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        ((IFormatProbe)this).Probe(name, s, l).IsMatch;

    FormatProbeResult IFormatProbe.Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length <= 0 || limits.MaxProbeBytes <= 0 || !Extension(virtualName))
                return FormatProbeResult.NoMatch(FormatId);
            if (!LongTailProbe.Possible(source, limits, 6) || Wave7Batch1Helper.IsAllZeroOrStandardMagic(source, limits))
                return FormatProbeResult.NoMatch(FormatId);

            string ext = Path.GetExtension(virtualName);
            if (ext.Equals(".hed", StringComparison.OrdinalIgnoreCase))
            {
                if (source.Length <= limits.MaxIndexBytes &&
                    TryValidateHed(source, limits, CancellationToken.None))
                    return new FormatProbeResult(FormatId, 0.95, ["origin .hed archive index"]);
                return FormatProbeResult.NoMatch(FormatId);
            }

            string baseFile = Wave7Batch1Helper.BaseFileName(virtualName);
            if (baseFile.Equals("MASK.DAT", StringComparison.OrdinalIgnoreCase))
                return new FormatProbeResult(FormatId, 0.34, ["origin MASK.DAT candidate"]);
            return new FormatProbeResult(FormatId, 0.31, ["origin .dat companion archive candidate"]);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return FormatProbeResult.NoMatch(FormatId);
        }
    }

    private static bool TryValidateHed(IBinarySource hed, ResourceLimits limits, CancellationToken ct)
    {
        long pos = 0;
        long prevOff = -1;
        int count = 0;
        byte[] nameBuf = new byte[0x100];
        while (pos < hed.Length)
        {
            ct.ThrowIfCancellationRequested();
            if (++count > limits.MaxEntryCount) return false;
            int nameLen = hed.ReadUInt8(pos++);
            if (nameLen > 0)
            {
                if (pos + nameLen + 4 > hed.Length) return false;
                hed.ReadExactlyAt(pos, nameBuf.AsSpan(0, nameLen));
                pos += nameLen;
                for (int i = 0; i < nameLen; i++) nameBuf[i] ^= 0xFF;
                string decoded = Wave7Batch4Helper.ReadCString(nameBuf.AsSpan(0, nameLen));
                if (!Wave6Batch4Helper.TryNormalizeRelativePath(decoded, out _)) return false;
            }
            if (pos + 4 > hed.Length) return false;
            long off = hed.ReadUInt32LE(pos);
            pos += 4;
            if (off < prevOff) return false;
            prevOff = off;
        }
        return count > 0 && pos == hed.Length;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        IBinarySource? companion = null;
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (!Matches(virtualName, source, context.Limits))
                throw new FormatFailure(DiagnosticCode.MalformedData, "Invalid origin HED/DAT candidate.");
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, "origin HED/DAT requires companion .hed/.dat file.");

            string baseFile = Wave7Batch1Helper.BaseFileName(virtualName);
            bool openedHed = Path.GetExtension(baseFile).Equals(".hed", StringComparison.OrdinalIgnoreCase);
            string compName = Path.ChangeExtension(baseFile, openedHed ? ".DAT" : ".HED");
            companion = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(context.CompanionResolver, compName, context)
                .ConfigureAwait(false);
            if (companion is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing origin companion '{compName}'.");

            IBinarySource hedSrc = openedHed ? source : companion;
            IBinarySource datSrc = openedHed ? companion : source;
            byte[] hedBytes = Bytes(hedSrc, 0, hedSrc.Length, context.Limits.MaxIndexBytes, context.CancellationToken);

            string stem = Path.GetFileNameWithoutExtension(baseFile);
            bool isMask = stem.Equals("MASK", StringComparison.OrdinalIgnoreCase);
            var rawEntries = new List<(string Name, long Offset)>();
            int pos = 0;
            byte[] nameBuf = new byte[0x100];
            while (pos < hedBytes.Length)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                Size(rawEntries.Count + 1L, context.Limits.MaxEntryCount);
                int nameLen = hedBytes[pos++];
                string entryName;
                if (nameLen > 0)
                {
                    Bounds(pos, nameLen + 4L, hedBytes.Length);
                    for (int i = 0; i < nameLen; i++)
                        nameBuf[i] = (byte)(hedBytes[pos + i] ^ 0xFF);
                    pos += nameLen;
                    string decoded = Wave7Batch4Helper.ReadCString(nameBuf.AsSpan(0, nameLen));
                    Require(Wave6Batch4Helper.TryNormalizeRelativePath(decoded, out entryName),
                        "Invalid origin HED entry name.");
                }
                else
                {
                    entryName = $"{stem}#{rawEntries.Count:D4}";
                }
                Bounds(pos, 4, hedBytes.Length);
                long offset = U32(hedBytes, pos);
                pos += 4;
                Require(offset >= 0 && offset <= datSrc.Length, "Origin HED entry offset outside DAT.");
                rawEntries.Add((entryName, offset));
            }
            Require(rawEntries.Count > 0, "Empty origin HED archive.");

            var entries = new List<Wave6Batch4Helper.SessionEntry>(rawEntries.Count);
            byte[] head = new byte[0x11];
            for (int i = 0; i < rawEntries.Count; i++)
            {
                long offset = rawEntries[i].Offset;
                long end = i + 1 < rawEntries.Count ? rawEntries[i + 1].Offset : datSrc.Length;
                Require(end >= offset && end <= datSrc.Length, "Origin HED entry offsets are out of order.");
                long size = end - offset;
                string entryName = rawEntries[i].Name;

                int peek = (int)Math.Min(head.Length, size);
                if (peek > 0) datSrc.ReadExactlyAt(offset, head.AsSpan(0, peek));

                if (peek >= 0x11 && head.AsSpan(0x0D, 4).SequenceEqual("OggS"u8))
                {
                    entryName = Path.ChangeExtension(entryName, ".ogg");
                    entries.Add(new Wave6Batch4Helper.SessionEntry(entryName, offset + 0x0D, size - 0x0D, size - 0x0D));
                }
                else if (isMask && size >= 13)
                {
                    long capOff = offset, capSize = size;
                    entryName = Path.ChangeExtension(entryName, ".png");
                    entries.Add(new Wave6Batch4Helper.SessionEntry(entryName, capOff, capSize, capSize, ctx =>
                        DecodeOrgMaskPng(datSrc, capOff, capSize, ctx)));
                }
                else if (peek >= 6 && head[0] <= 1 && head[1] is >= 1 and <= 3 &&
                         U16(head, 2) > 0 && U16(head, 4) > 0)
                {
                    long capOff = offset, capSize = size;
                    entryName = Path.ChangeExtension(entryName, ".png");
                    entries.Add(new Wave6Batch4Helper.SessionEntry(entryName, capOff, capSize, capSize, ctx =>
                        DecodeOrgImagePng(datSrc, capOff, capSize, ctx)));
                }
                else
                {
                    entries.Add(new Wave6Batch4Helper.SessionEntry(entryName, offset, size, size));
                }
            }

            IBinarySource? ownedCompanion = openedHed ? companion : null;
            if (ownedCompanion is null)
                await companion.DisposeAsync().ConfigureAwait(false);
            companion = null;
            return Result<IArchiveSession>.Ok(
                new Wave6Batch4Helper.Batch4Session(this, virtualName, source, entries, ownedCompanion));
        }
        catch (OperationCanceledException)
        {
            if (companion is not null) await companion.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            if (companion is not null) await companion.DisposeAsync().ConfigureAwait(false);
            return Failure<IArchiveSession>(ex, virtualName);
        }
    }

    private static byte[] DecodeOrgMaskPng(IBinarySource s, long offset, long size, OperationContext c)
    {
        long max = Math.Min(c.Limits.MaxMemoryCacheBytes, c.Limits.MaxExtractionBytes);
        byte[] data = Bytes(s, offset, size, max, c.CancellationToken);
        Require(data.Length >= 13, "Truncated origin mask.");
        int w = Size(U32(data, 0), c.Limits.MaxImageDimension);
        int h = Size(U32(data, 4), c.Limits.MaxImageDimension);
        int rgbaLen = Pixels(w, h, c.Limits);
        int method = data[12];
        byte[] mask = new byte[checked(w * h)];
        int pos = 13;
        if (method == 1) UnpackRle(data, ref pos, mask, c.CancellationToken);
        else if (method == 2) UnpackAlphaV2(data, ref pos, mask, c.CancellationToken);
        else throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported origin mask method {method}.");

        byte[] rgba = new byte[rgbaLen];
        for (int i = 0; i < mask.Length; i++)
        {
            int d = i * 4;
            byte v = mask[i];
            rgba[d] = v;
            rgba[d + 1] = v;
            rgba[d + 2] = v;
            rgba[d + 3] = 255;
        }
        return Wave6Batch4Helper.EncodeRgbaPng(rgba, w, h, c.CancellationToken);
    }

    private static byte[] DecodeOrgImagePng(IBinarySource s, long offset, long size, OperationContext c)
    {
        long max = Math.Min(c.Limits.MaxMemoryCacheBytes, c.Limits.MaxExtractionBytes);
        byte[] data = Bytes(s, offset, size, max, c.CancellationToken);
        Require(data.Length >= 10, "Truncated origin image.");
        bool hasAlpha = data[0] != 0;
        byte method = data[1];
        int w = Size(U16(data, 2), c.Limits.MaxImageDimension);
        int h = Size(U16(data, 4), c.Limits.MaxImageDimension);
        int rgbaLen = Pixels(w, h, c.Limits);
        int pos = 6;
        int pixelSize;
        byte[] palette = [];
        if (method is 1 or 2)
        {
            Bounds(pos, 2, data.Length);
            int colors = U16(data, pos);
            pos += 2;
            Require(colors is > 0 and <= 256, "Invalid origin palette count.");
            Bounds(pos, colors * 3L, data.Length);
            palette = data.AsSpan(pos, colors * 3).ToArray();
            pos += colors * 3;
            pixelSize = 1;
        }
        else if (method == 3)
        {
            pixelSize = 3;
        }
        else
        {
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported origin image method {method}.");
        }

        byte[] symTable = [];
        if (method == 2)
        {
            symTable = new byte[256];
            for (int i = 0; i < 256; i++) symTable[i] = (byte)i;
        }
        else if (method == 3)
        {
            Bounds(pos, 256, data.Length);
            symTable = data.AsSpan(pos, 256).ToArray();
            pos += 256;
        }

        Bounds(pos, 4, data.Length);
        int packedLen = I32(data, pos);
        pos += 4;
        Require(packedLen >= 0 && pos + packedLen <= data.Length, "Invalid origin packed length.");
        int planeLen = checked(w * h);
        byte[] planes = new byte[Size(checked((long)planeLen * pixelSize), max)];
        int dataEnd = pos + packedLen;

        if (method > 1)
            UnpackHuffman(data.AsSpan(pos, packedLen), symTable, planes, c.CancellationToken);
        else
            UnpackLz(data.AsSpan(pos, packedLen), planes, c.CancellationToken);

        byte[]? alpha = null;
        if (hasAlpha && dataEnd + 9 <= data.Length)
        {
            int ap = dataEnd;
            int aw = I32(data, ap);
            int ah = I32(data, ap + 4);
            int am = data[ap + 8];
            ap += 9;
            if (aw == w && ah == h)
            {
                alpha = new byte[planeLen];
                if (am == 1) UnpackRle(data, ref ap, alpha, c.CancellationToken);
                else if (am == 2) UnpackAlphaV2(data, ref ap, alpha, c.CancellationToken);
                else
                {
                    ap--;
                    UnpackRle(data, ref ap, alpha, c.CancellationToken);
                    for (int i = 0; i < alpha.Length; i++)
                        alpha[i] = (byte)Math.Min(255, alpha[i] * 0xFF / 0x64);
                }
            }
        }

        byte[] rgba = new byte[rgbaLen];
        if (method == 3)
        {
            PaethFilter(planes, 0, w, h, c.CancellationToken);
            PaethFilter(planes, planeLen, w, h, c.CancellationToken);
            PaethFilter(planes, planeLen * 2, w, h, c.CancellationToken);
            for (int i = 0; i < planeLen; i++)
            {
                int d = i * 4;
                rgba[d] = planes[planeLen * 2 + i];
                rgba[d + 1] = planes[planeLen + i];
                rgba[d + 2] = planes[i];
                rgba[d + 3] = alpha is null ? (byte)255 : alpha[i];
            }
        }
        else
        {
            for (int i = 0; i < planeLen; i++)
            {
                int p = planes[i] * 3;
                Require(p + 2 < palette.Length, "Origin palette index out of range.");
                int d = i * 4;
                rgba[d] = palette[p + 2];
                rgba[d + 1] = palette[p + 1];
                rgba[d + 2] = palette[p];
                rgba[d + 3] = alpha is null ? (byte)255 : alpha[i];
            }
        }
        return Wave6Batch4Helper.EncodeRgbaPng(rgba, w, h, c.CancellationToken);
    }

    private static void UnpackLz(ReadOnlySpan<byte> input, byte[] output, CancellationToken ct)
    {
        int[] treeOff = new int[0x10000];
        int[] treeLen = new int[0x10000];
        int nodeCount = 0;
        int src = 0;
        int dst = 0;
        int ctl = 1;
        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (ctl == 1)
            {
                if (src >= input.Length) break;
                ctl = input[src++] | 0x100;
            }
            int count = 0;
            if ((ctl & 1) != 0)
            {
                int index;
                if (nodeCount < 0x100)
                {
                    Require(src < input.Length, "Truncated origin LZ node index.");
                    index = input[src++];
                }
                else
                {
                    Require(src + 2 <= input.Length, "Truncated origin LZ node index.");
                    index = U16(input, src);
                    src += 2;
                }
                Require(index < nodeCount, "Invalid origin LZ node index.");
                count = treeLen[index];
                Require(dst + count <= output.Length, "Origin LZ node overflow.");
                Buffer.BlockCopy(output, treeOff[index], output, dst, count);
            }
            if (src >= input.Length) break;
            byte symbol = input[src++];
            if (dst + count < output.Length)
                output[dst + count] = symbol;
            count++;
            if (nodeCount < treeOff.Length)
            {
                treeOff[nodeCount] = dst;
                treeLen[nodeCount] = count;
                nodeCount++;
            }
            dst += count;
            ctl >>= 1;
        }
    }

    private static void UnpackHuffman(ReadOnlySpan<byte> input, byte[] symTable, byte[] output, CancellationToken ct)
    {
        int[] parent = new int[0x10000];
        byte[] value = new byte[0x10000];
        byte[] buf = new byte[0x10000];
        int nodeCount = 0;
        int dst = 0;
        int srcPos = 0;
        int bitBuf = 0;
        int bitCount = 0;

        static int NextBit(ReadOnlySpan<byte> data, ref int srcPos, ref int bitBuf, ref int bitCount)
        {
            if (bitCount == 0)
            {
                if (srcPos >= data.Length) return -1;
                bitBuf = data[srcPos++];
                bitCount = 8;
            }
            int b = bitBuf & 1;
            bitBuf >>= 1;
            bitCount--;
            return b;
        }

        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int index = -1;
            int bit = NextBit(input, ref srcPos, ref bitBuf, ref bitCount);
            if (bit < 0) break;
            if (bit != 0)
            {
                int nodeBits = nodeCount == parent.Length ? nodeCount - 1 : nodeCount;
                int first = NextBit(input, ref srcPos, ref bitBuf, ref bitCount);
                if (first < 0) break;
                index = first;
                for (int shift = 1; nodeBits > 1; shift++)
                {
                    int nb = NextBit(input, ref srcPos, ref bitBuf, ref bitCount);
                    if (nb < 0) return;
                    index |= nb << shift;
                    nodeBits >>= 1;
                }
                Require(index >= 0 && index < nodeCount, "Invalid origin Huffman node index.");
                int chunkLen = 0;
                int cur = index;
                while (cur != -1)
                {
                    Require(chunkLen < buf.Length, "Origin Huffman chain overflow.");
                    buf[chunkLen++] = value[cur];
                    cur = parent[cur];
                }
                while (chunkLen-- > 0 && dst < output.Length)
                    output[dst++] = buf[chunkLen];
            }

            int bitsCount = 2;
            while (true)
            {
                int nb = NextBit(input, ref srcPos, ref bitBuf, ref bitCount);
                if (nb < 0) return;
                if (nb == 0) break;
                bitsCount++;
                Require(bitsCount <= 16, "Origin Huffman symbol length overflow.");
            }
            int c = 0;
            for (int bIdx = bitsCount - 1; bIdx >= 0; bIdx--)
            {
                int nb = NextBit(input, ref srcPos, ref bitBuf, ref bitCount);
                if (nb < 0) return;
                c |= nb << bIdx;
            }
            Require(c >= 0 && c < symTable.Length, "Origin Huffman symbol index out of range.");
            byte symbol = symTable[c];
            if (dst < output.Length)
                output[dst++] = symbol;
            if (nodeCount < parent.Length)
            {
                parent[nodeCount] = index;
                value[nodeCount] = symbol;
                nodeCount++;
            }
        }
    }

    private static void UnpackRle(ReadOnlySpan<byte> input, ref int pos, byte[] output, CancellationToken ct)
    {
        int dst = 0;
        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            Require(pos + 2 <= input.Length, "Truncated origin RLE stream.");
            byte sym = input[pos++];
            int count = Math.Min(input[pos++], output.Length - dst);
            output.AsSpan(dst, count).Fill(sym);
            dst += count;
        }
    }

    private static void UnpackAlphaV2(ReadOnlySpan<byte> input, ref int pos, byte[] output, CancellationToken ct)
    {
        Require(pos + 3 <= input.Length, "Truncated origin alpha v2 table.");
        Span<byte> table = stackalloc byte[4];
        table[0] = 0;
        table[1] = input[pos++];
        table[2] = input[pos++];
        table[3] = input[pos++];
        int dst = 0;
        int ctl = 1;
        byte prev = 0;
        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (ctl == 1)
            {
                Require(pos < input.Length, "Truncated origin alpha v2 control.");
                ctl = input[pos++] | 0x100;
            }
            int idx = ctl & 3;
            byte diff;
            if (idx == 0)
            {
                Require(pos < input.Length, "Truncated origin alpha v2 literal.");
                diff = input[pos++];
            }
            else
            {
                diff = table[idx];
            }
            prev = unchecked((byte)(prev - diff));
            output[dst++] = prev;
            ctl >>= 2;
        }
    }

    private static void PaethFilter(byte[] data, int pos, int w, int h, CancellationToken ct)
    {
        for (int x = 1; x < w; x++)
            data[pos + x] = unchecked((byte)(data[pos + x] + data[pos + x - 1]));
        int row = pos;
        for (int y = 1; y < h; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            int prev = row;
            row += w;
            data[row] = unchecked((byte)(data[row] + data[prev]));
            for (int x = 1; x < w; x++)
            {
                int a = data[row + x - 1];
                int b = data[prev + x];
                int c = data[prev + x - 1];
                int pa = Math.Abs(b - c);
                int pb = Math.Abs(a - c);
                int pc = Math.Abs(a + b - 2 * c);
                byte pred = (pc < pa && pc < pb) ? (byte)c : (pb < pa ? (byte)b : (byte)a);
                data[row + x] = unchecked((byte)(data[row + x] + pred));
            }
        }
    }
}

internal sealed class OriginGafArchive()
    : ClassicArchive("archive.origin.gaf", "origin GAF", "Origin", "")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Wave7Batch1Helper.BaseFileName(name).Equals("gaf", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!LongTailProbe.Possible(s, l, 14) || Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l))
            return false;
        uint w = s.ReadUInt32LE(0);
        uint h = s.ReadUInt32LE(4);
        int count = s.ReadInt32LE(8);
        if (w == 0 || w > 0x4000 || h == 0 || h > 0x4000) return false;
        if (w > l.MaxImageDimension || h > l.MaxImageDimension || (long)w * h * 4 > l.MaxDecodedImageBytes)
            return false;
        return count > 0 && count <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int w = Size(s.ReadUInt32LE(0), Math.Min(0x4000, c.Limits.MaxImageDimension));
        int h = Size(s.ReadUInt32LE(4), Math.Min(0x4000, c.Limits.MaxImageDimension));
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        Pixels(w, h, c.Limits);
        long imageSize = checked((long)w * h);

        long offset = 0x0C;
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            long start = offset;
            if (i + 1 < count)
            {
                long unpacked = 0;
                while (unpacked < imageSize && offset + 2 <= s.Length)
                {
                    if ((unpacked & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                    unpacked += s.ReadUInt8(offset + 1);
                    offset += 2;
                }
            }
            else
            {
                offset = s.Length;
            }
            Require(offset >= start && offset <= s.Length, "Invalid origin GAF frame range.");
            long capStart = start;
            long capSize = offset - start;
            items.Add(new Item($"gaf#{i:D4}.png", capStart, capSize, Decode: ctx =>
            {
                long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                byte[] packed = Bytes(s, capStart, capSize, max, ctx.CancellationToken);
                byte[] gray = new byte[Size(imageSize, max)];
                int src = 0;
                int dst = 0;
                while (dst < gray.Length && src + 2 <= packed.Length)
                {
                    if ((dst & 0xFFFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                    byte sym = packed[src++];
                    int run = Math.Min(packed[src++], gray.Length - dst);
                    gray.AsSpan(dst, run).Fill(sym);
                    dst += run;
                }
                byte[] rgba = ClassicWave4Helper.Gray8ToRgba(gray, w, h, w);
                return Wave6Batch4Helper.EncodeRgbaPng(rgba, w, h, ctx.CancellationToken);
            }));
        }
        return items;
    }
}
